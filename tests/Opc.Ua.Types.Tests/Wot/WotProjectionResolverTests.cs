// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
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
    /// Exercises <see cref="WotProjectionResolver"/> against the worked
    /// examples of OPC 10101-2 and each of the selection, merge and
    /// carriage rules positively and negatively.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public class WotProjectionResolverTests
    {
        /// <summary>
        /// Verifies that resolves predictive maintenance projection to expected view.
        /// </summary>
        [Test]
        public async Task ResolvesPredictiveMaintenanceProjectionToExpectedView()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            using WotDocument view = result.Value!;
            Assert.That(view, Is.Not.Null);
            AssertResolvedExample(PredictiveResolvedJson, PreparePredictiveProjection(), view,
                ("q:s:pump:", "./01-opcua-td-pump.jsonld", PumpSourceJson),
                ("q:s:identity:", "./06-anchored-paths-and-device-identity.jsonld", IdentitySourceJson));
        }

        /// <summary>
        /// Verifies that unacquired worked example context cannot establish host annotations.
        /// </summary>
        [Test]
        public async Task UnacquiredWorkedExampleContextCannotEstablishHostAnnotations()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync(
                declareAnnotationContext: false).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionContextConflict), Is.True);
        }

        /// <summary>
        /// Verifies that resolves asset instance projection to expected view.
        /// </summary>
        [Test]
        public async Task ResolvesAssetInstanceProjectionToExpectedView()
        {
            WotProjectionResolver resolver = Resolver(
                ("./06-anchored-paths-and-device-identity.jsonld", IdentitySourceJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(AssetProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True);
            using WotDocument view = result.Value!;
            Assert.That(view, Is.Not.Null);
            AssertResolvedExample(AssetResolvedJson, AssetProjectionJson, view,
                ("q:s:identity:", "./06-anchored-paths-and-device-identity.jsonld", IdentitySourceJson));
        }

        /// <summary>
        /// Verifies that selects enumerated affordance.
        /// </summary>
        [Test]
        public async Task SelectsEnumeratedAffordance()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            JsonElement speed = Property(result.Value!, "pumpSpeed");
            Assert.That(
                speed.GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo("./01-opcua-td-pump.jsonld#/properties/pumpSpeed"));
        }

        /// <summary>
        /// Verifies that local definitions replace imported selections and
        /// retain ordinary Thing Model references.
        /// </summary>
        [Test]
        public async Task LocalAffordancesOverrideSelectionsAndRetainOrdinaryReferencesAsync()
        {
            WotProjectionResolver resolver = Resolver(
                ("urn:local-source", LocalAffordanceSourceJson));
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(LocalAffordanceProjectionJson));

            WotConversionResult<WotDocument> result =
                await resolver.ResolveAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            using WotDocument view = result.Value!;
            JsonElement properties = view.RootElement.GetProperty("properties");
            JsonElement overridden = properties.GetProperty("sourceValue");
            JsonElement ordinaryReference = properties.GetProperty("externalAlias");
            Assert.Multiple(() =>
            {
                Assert.That(overridden.GetProperty("type").GetString(), Is.EqualTo("integer"));
                Assert.That(overridden.GetProperty("title").GetString(), Is.EqualTo("Local definition"));
                Assert.That(overridden.TryGetProperty("wot:resolvedFrom", out _), Is.False);
                Assert.That(
                    overridden.GetProperty("forms")[0].GetProperty("href").GetString(),
                    Is.EqualTo("https://projection.example/views/local"));
                Assert.That(
                    ordinaryReference.GetProperty("tm:ref").GetString(),
                    Is.EqualTo("urn:local-source#/schemaDefinitions/Shared"));
                Assert.That(
                    ordinaryReference.TryGetProperty("wot:resolvedFrom", out _),
                    Is.False);
            });
        }

        /// <summary>
        /// Verifies that selects whole document with select all.
        /// </summary>
        [Test]
        public async Task SelectsWholeDocumentWithSelectAll()
        {
            WotProjectionResolver resolver = Resolver(
                ("./06-anchored-paths-and-device-identity.jsonld", IdentitySourceJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(AssetProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            JsonElement properties = result.Value!.RootElement.GetProperty("properties");
            Assert.That(
                PropertyNames(properties),
                Is.EquivalentTo(s_identityMembers));
        }

        /// <summary>
        /// Verifies that selects by predicate affordance kind.
        /// </summary>
        [Test]
        public async Task SelectsByPredicateAffordanceKind()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            JsonElement root = result.Value!.RootElement;
            Assert.That(root.TryGetProperty("actions", out _), Is.False);
            Assert.That(root.TryGetProperty("events", out _), Is.False);
            Assert.That(
                PropertyNames(root.GetProperty("properties")),
                Contains.Item("pumpSpeed"));
        }

        /// <summary>
        /// Verifies that predicate requires every type token.
        /// </summary>
        [Test]
        public async Task PredicateRequiresEveryTypeToken()
        {
            WotProjectionResolver resolver = Resolver(("urn:sensors", TwoTypedPropertiesJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(TypeTokenProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True);
            Assert.That(
                PropertyNames(result.Value!.RootElement.GetProperty("properties")),
                Is.EqualTo(s_sensorMembers));
        }

        /// <summary>
        /// Verifies that enumerated selection wins over bulk and reports drop.
        /// </summary>
        [Test]
        public async Task EnumeratedSelectionWinsOverBulkAndReportsDrop()
        {
            WotProjectionResolver resolver = Resolver(("urn:pump", MinimalPumpJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(FirstWinsProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True);
            JsonElement speed = Property(result.Value!, "pumpSpeed");
            Assert.That(
                speed.GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo("urn:pump#/properties/pumpSpeed"));
            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.ProjectionSelectionDropped &&
                    d.Severity == WotDiagnosticSeverity.Warning),
                Is.True);
        }

        /// <summary>
        /// Verifies that annotations override source presentation and the resolver consumes the selector.
        /// </summary>
        [Test]
        public async Task AnnotationOverridesSourceMembersAndConsumesSelector()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            JsonElement speed = Property(result.Value!, "pumpSpeed");
            Assert.That(
                speed.GetProperty("title").GetString(),
                Is.EqualTo("Pump speed (condition signal)"));
            Assert.That(
                speed.GetProperty("uav:browseName").GetString(),
                Is.EqualTo("pump:PumpSpeed"));
            Assert.That(speed.TryGetProperty("wot:ref", out _), Is.False);
        }

        /// <summary>
        /// Verifies that name prefix upper cases source name.
        /// </summary>
        [Test]
        public async Task NamePrefixUpperCasesSourceName()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            Assert.That(
                PropertyNames(result.Value!.RootElement.GetProperty("properties")),
                Contains.Item("deviceSerialNumber"));
        }

        /// <summary>
        /// Verifies that without name prefix names are unchanged.
        /// </summary>
        [Test]
        public async Task WithoutNamePrefixNamesAreUnchanged()
        {
            WotProjectionResolver resolver = Resolver(
                ("./06-anchored-paths-and-device-identity.jsonld", IdentitySourceJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(AssetProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(
                PropertyNames(result.Value!.RootElement.GetProperty("properties")),
                Contains.Item("serialNumber"));
        }

        /// <summary>
        /// Verifies that self referential projection source reports cycle.
        /// </summary>
        [Test]
        public async Task SelfReferentialProjectionSourceReportsCycle()
        {
            WotProjectionResolver resolver = Resolver(("urn:self", SelfProjectionJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(SelfProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Value, Is.Null);
            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.ProjectionCycle),
                Is.True);
        }

        /// <summary>
        /// A group two organized branches both reach is one group, and the
        /// acyclicity walk visits it once. Meeting a group that has already
        /// been walked is not a cycle - a cycle is meeting one that is still
        /// on the current path - so a diamond resolves rather than being
        /// refused.
        /// </summary>
        [Test]
        public async Task AGroupReachedByTwoBranchesIsNotACycleAsync()
        {
            WotProjectionResolver resolver = Resolver(
                ("urn:pump", MinimalPumpJson),
                ("urn:group-a", Group("urn:group-a", "urn:group-c")),
                ("urn:group-b", Group("urn:group-b", "urn:group-c")),
                ("urn:group-c", Group("urn:group-c", string.Empty)));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(DiamondProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.Value, Is.Not.Null, Reasons(result));
                Assert.That(
                    result.Diagnostics.Any(d => d.Code == WotDiagnosticCode.ProjectionCycle),
                    Is.False,
                    Reasons(result));
            });
        }

        /// <summary>
        /// A group that organizes itself through another group is a cycle, and
        /// the same walk that tolerates a diamond refuses it.
        /// </summary>
        [Test]
        public async Task AGroupThatOrganizesItsOwnOrganizerIsACycleAsync()
        {
            WotProjectionResolver resolver = Resolver(
                ("urn:pump", MinimalPumpJson),
                ("urn:group-a", Group("urn:group-a", "urn:group-c")),
                ("urn:group-b", Group("urn:group-b", "urn:group-c")),
                ("urn:group-c", Group("urn:group-c", "urn:group-a")));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(DiamondProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(
                result.Diagnostics.Any(d => d.Code == WotDiagnosticCode.ProjectionCycle),
                Is.True,
                Reasons(result));
        }

        private static string Reasons(WotConversionResult<WotDocument> result)
        {
            return string.Join("; ", result.Diagnostics.Select(d => d.Message));
        }

        /// <summary>
        /// A Thing that organizes at most one other group, used to build an
        /// <c>ua:Organizes</c> graph a walk has to traverse.
        /// </summary>
        private static string Group(string id, string organizes)
        {
            string links = organizes.Length == 0
                ? string.Empty
                : ",\"links\":[{\"rel\":\"ua:Organizes\",\"href\":\"" +
                    organizes +
                    "\",\"type\":\"application/td+json\"}]";
            return "{\"@context\":[\"https://www.w3.org/2022/wot/td/v1.1\"," +
                "{\"uav\":\"http://opcfoundation.org/UA/WoT-Binding/\"," +
                "\"ua\":\"http://opcfoundation.org/UA/\"}]," +
                "\"@type\":\"uav:object\",\"id\":\"" +
                id +
                "\",\"title\":\"Group\"," +
                "\"securityDefinitions\":{\"nosec_sc\":{\"scheme\":\"nosec\"}}," +
                "\"security\":\"nosec_sc\"" +
                links +
                "}";
        }

        private const string DiamondProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "ua": "http://opcfoundation.org/UA/",
              "tm": "https://www.w3.org/2019/wot/tm#"
            }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:diamond",
          "title": "Diamond",
          "wot:scenario": "http://example.com/scenario/Diamond",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "pump",
              "href": "urn:pump",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            }
          ],
          "links": [
            {
              "rel": "ua:Organizes",
              "href": "urn:group-a",
              "uav:refName": "GroupA",
              "type": "application/td+json"
            },
            {
              "rel": "ua:Organizes",
              "href": "urn:group-b",
              "uav:refName": "GroupB",
              "type": "application/td+json"
            }
          ]
        }
        """;

        /// <summary>
        /// Verifies that digest mismatch reports error.
        /// </summary>
        [Test]
        public async Task DigestMismatchReportsError()
        {
            WotProjectionResolver resolver = Resolver(("urn:pump", MinimalPumpJson));
            string projection = DigestProjection("sha-256:" + new string('0', 64));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(projection));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Value, Is.Null);
            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.ProjectionDigestMismatch),
                Is.True);
        }

        /// <summary>
        /// Verifies that matching digest resolves.
        /// </summary>
        [Test]
        public async Task MatchingDigestResolves()
        {
            WotProjectionResolver resolver = Resolver(("urn:pump", MinimalPumpJson));
            string digest = "sha-256:" + Sha256Hex(MinimalPumpJson);
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(DigestProjection(digest)));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True);
            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.ProjectionDigestMismatch),
                Is.False);
        }

        /// <summary>
        /// Exercises frozen CTT-WOTP-MERGE-001 with independently observed predicate identities.
        /// </summary>
        [TestCase("additive")]
        [TestCase("conflict")]
        [TestCase("separate")]
        [TestCase("unbound")]
        [TestCase("reserved")]
        [TestCase("common")]
        [TestCase("tm2019")]
        [TestCase("tm2022")]
        public async Task ResolvesFrozenProjectionAnnotationMerge(string scenario)
        {
            const string location = "https://source.example/sensor.td.jsonld";
            const string pointer = location + "#/properties/original";
            const string sourceNamespace = "https://source.example/vocab#";
            const string otherNamespace = "https://plan.example/vocab#";
            const string sourceJson = """
                {
                  "@context": [
                    "https://www.w3.org/2022/wot/td/v1.1",
                    { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "ext": "https://source.example/vocab#" }
                  ],
                  "title": "Source",
                  "properties": {
                    "original": {
                      "@type": ["urn:merge:SourceClass", "uav:variable"],
                      "type": "integer",
                      "forms": [{ "href": "https://source.example/read", "op": "readproperty" }],
                      "ext:sourceTag": 17
                    }
                  }
                }
                """;
            string digest = "sha-256:" + Sha256Hex(sourceJson);
            string? planNamespace = scenario switch
            {
                "additive" => sourceNamespace,
                "reserved" => "https://www.w3.org/2019/wot/json-schema#",
                "common" => "http://opcfoundation.org/UA/WoT#",
                "tm2019" => "https://www.w3.org/2019/wot/tm#",
                "tm2022" => "https://www.w3.org/2022/wot/tm#",
                "unbound" => null,
                _ => otherNamespace
            };
            string binding = planNamespace is null ? string.Empty : $", \"ext\": \"{planNamespace}\"";
            bool separate = scenario == "separate";
            const string reviewTag = "\"ext:reviewTag\": { \"note\": \"reviewed\", \"rank\": 2 }";
            string planJson = $$"""
                {
                  "@context": [
                    "https://www.w3.org/2022/wot/td/v1.1",
                    { "uav": "http://opcfoundation.org/UA/WoT-Binding/"{{binding}} }
                  ],
                  "@type": ["Thing", "wot:projection"],
                  "title": "View",
                  {{(separate ? reviewTag + "," : string.Empty)}}
                  "wot:scenario": "urn:merge:scenario",
                  "wot:projects": [{
                    "wot:sourceName": "sensor", "href": "{{location}}",
                    "type": "application/td+json", "wot:sourceDigest": "{{digest}}"
                  }],
                  "properties": {
                    "reading": {
                      {{(separate ? string.Empty : reviewTag + ",")}}
                      "wot:ref": "{{pointer}}", "@type": "urn:merge:AddedClass"
                    }
                  }
                }
                """;
            using var plan = WotDocument.Parse(Encoding.UTF8.GetBytes(planJson));
            WotConversionResult<WotDocument> result = await Resolver((location, sourceJson))
                .ResolveAsync(plan).ConfigureAwait(false);
            using WotDocument? resolved = result.Value;

            if (scenario is "conflict" or "unbound" or "reserved" or "common" or "tm2019" or "tm2022")
            {
                Assert.That(result.Success, Is.False);
                Assert.That(resolved, Is.Null);
                WotDiagnostic diagnostic = result.Diagnostics.Single();
                Assert.That(diagnostic.Severity, Is.EqualTo(WotDiagnosticSeverity.Error));
                Assert.That(diagnostic.Code, Is.EqualTo(scenario == "conflict"
                    ? WotDiagnosticCode.ProjectionContextConflict
                    : WotDiagnosticCode.ProjectionAnnotationNotPermitted), diagnostic.ToString());
                if (scenario == "conflict")
                {
                    Assert.That(diagnostic.Location?.Reference, Is.EqualTo("/properties/reading/ext:reviewTag"));
                }
                return;
            }

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            WotDocument view = resolved.Required();
            JsonElement property = view.Properties["reading"];
            Assert.That(property.GetProperty("wot:resolvedFrom").GetString(), Is.EqualTo(pointer));
            Assert.That(property.TryGetProperty("wot:ref", out _), Is.False);
            Assert.That(property.GetProperty("@type").EnumerateArray()
                .Select(token => ExpandMergeTerm(view, property, token.GetString()!)),
                Is.EquivalentTo(s_mergeTypes));
            Assert.That(ExpandMergeTerm(view, property, "ext:sourceTag"), Is.EqualTo(sourceNamespace + "sourceTag"));
            Assert.That(property.GetProperty("ext:sourceTag").GetInt32(), Is.EqualTo(17));
            JsonElement reviewOwner = separate ? view.RootElement : property;
            JsonElement otherOwner = separate ? property : view.RootElement;
            Assert.That(otherOwner.TryGetProperty("ext:reviewTag", out _), Is.False);
            Assert.That(ExpandMergeTerm(view, reviewOwner, "ext:reviewTag"),
                Is.EqualTo(planNamespace + "reviewTag"));
            JsonElement review = reviewOwner.GetProperty("ext:reviewTag");
            Assert.That(review.EnumerateObject().Count(), Is.EqualTo(2));
            Assert.That(review.GetProperty("note").GetString(), Is.EqualTo("reviewed"));
            Assert.That(review.GetProperty("rank").GetInt32(), Is.EqualTo(2));
        }

        private static string ExpandMergeTerm(WotDocument view, JsonElement owner, string term)
        {
            if (term.StartsWith("urn:", StringComparison.Ordinal) ||
                term.StartsWith("https://", StringComparison.Ordinal) ||
                term.StartsWith("http://", StringComparison.Ordinal))
            {
                return term;
            }
            int colon = term.IndexOf(':', StringComparison.Ordinal);
            Assert.That(colon, Is.GreaterThan(0), term);
            Assert.That(view.TryGetContextPrefix(term[..colon], out string prefix, owner), Is.True, term);
            return prefix + term[(colon + 1)..];
        }

        /// <summary>
        /// Exercises frozen CTT-WOTP-PIN-002 over original, noncanonical manifest source bytes.
        /// </summary>
        [Test]
        public async Task ResolvesFrozenProjectionPinFromOriginalBytes()
        {
            const string location = "https://source.example/catalog/pump.td.json";
            const string pointer = location + "#/properties/pumpSpeed";
            const string documentation = "https://source.example/catalog/pump-manual";
            const string mediaType = "application/td+json";
            string originalText = MinimalPumpJson + " ";
            byte[] originalBytes = Encoding.UTF8.GetBytes(originalText);
            byte[] changedBytes = originalBytes.ToArray();
            changedBytes[^1] = (byte)'\t';
            using var original = WotDocument.Parse(originalBytes);
            using var changed = WotDocument.Parse(changedBytes);
            byte[] canonical = original.ToCanonicalUtf8();
            Assert.That(canonical, Is.Not.EqualTo(originalBytes));
            Assert.That(changed.ToCanonicalUtf8(), Is.EqualTo(canonical));
            string pin = "sha-256:" + Sha256Hex(originalText);

            var projection = (JsonObject)JsonNode.Parse(DigestProjection(pin))!;
            var entry = (JsonObject)projection["wot:projects"]![0]!;
            entry["href"] = location;
            entry.Remove("wot:selectAll");
            projection["properties"] = new JsonObject
            {
                ["speed"] = new JsonObject { ["wot:ref"] = pointer }
            };
            projection["links"] = new JsonArray(new JsonObject { ["rel"] = "describedby", ["href"] = documentation });
            using var plan = WotDocument.Parse(Encoding.UTF8.GetBytes(projection.ToJsonString()));
            var source = new Mock<IWotThingResolver>(MockBehavior.Strict);
            source.SetupSequence(resolver => resolver.ResolveThingAsync(
                    location, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(originalBytes, mediaType))
                .ReturnsAsync(WotResolverResult.FromBytes(changedBytes, mediaType))
                .ReturnsAsync(WotResolverResult.FromBytes(canonical, mediaType))
                .ReturnsAsync(WotResolverResult.FromBytes(originalBytes, mediaType));
            var resolver = new WotProjectionResolver(source.Object);

            WotConversionResult<WotDocument> matching = await resolver.ResolveAsync(plan).ConfigureAwait(false);
            using WotDocument? resolved = matching.Value;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                WotConversionResult<WotDocument> mismatch = await resolver.ResolveAsync(plan).ConfigureAwait(false);
                using WotDocument? rejected = mismatch.Value;
                Assert.That(mismatch.Success, Is.False);
                Assert.That(rejected, Is.Null);
                WotDiagnostic diagnostic = mismatch.Diagnostics.Single();
                Assert.That(diagnostic.Severity, Is.EqualTo(WotDiagnosticSeverity.Error));
                Assert.That(diagnostic.Code, Is.EqualTo(WotDiagnosticCode.ProjectionDigestMismatch));
                Assert.That(diagnostic.Location?.Reference, Is.EqualTo(location));
            }
            Assert.That(matching.Success, Is.True, string.Join("; ", matching.Diagnostics));
            WotDocument view = resolved.Required();
            Assert.That(view.Properties.Keys.Single(), Is.EqualTo("speed"));
            JsonElement selected = view.Properties["speed"];
            Assert.That(selected.GetProperty("type").GetString(), Is.EqualTo("number"));
            Assert.That(selected.GetProperty("wot:resolvedFrom").GetString(), Is.EqualTo(pointer));
            Assert.That(selected.TryGetProperty("wot:ref", out _), Is.False);
            Assert.That(view.RootElement.TryGetProperty("wot:projects", out _), Is.False);
            Assert.That(view.TypeTokens, Does.Not.Contain("wot:projection"));
            JsonElement retained = view.Links.Single(link =>
                link.GetProperty("rel").GetString() == "wot:resolvedSource");
            Assert.That(retained.GetProperty("href").GetString(), Is.EqualTo(location));
            Assert.That(retained.GetProperty("wot:sourceDigest").GetString(), Is.EqualTo(pin));
            JsonElement manual = view.Links.Single(link => link.GetProperty("rel").GetString() == "describedby");
            Assert.That(manual.GetProperty("href").GetString(), Is.EqualTo(documentation));

            ((JsonArray)projection["links"]!).Add(new JsonObject
            {
                ["rel"] = "wot:resolvedSource",
                ["href"] = location,
                ["wot:sourceDigest"] = pin
            });
            using var planWithAuthoredLink = WotDocument.Parse(Encoding.UTF8.GetBytes(projection.ToJsonString()));
            WotConversionResult<WotDocument> authored = await resolver.ResolveAsync(planWithAuthoredLink)
                .ConfigureAwait(false);
            using WotDocument? rejectedAuthoredLink = authored.Value;
            Assert.That(authored.Success, Is.False);
            Assert.That(rejectedAuthoredLink, Is.Null);
            WotDiagnostic authoredLinkDiagnostic = authored.Diagnostics.Single();
            Assert.That(authoredLinkDiagnostic.Code, Is.EqualTo(WotDiagnosticCode.ProjectionManifestInvalid));
            Assert.That(authoredLinkDiagnostic.Location?.Reference, Is.EqualTo("/links"));
            source.Verify(value => value.ResolveThingAsync(
                location, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
            source.VerifyNoOtherCalls();
        }

        /// <summary>
        /// Exercises PIN-005 step 2 with a contributing unpinned source and two distinct verified pins.
        /// </summary>
        [Test]
        public async Task ContributingUnpinnedSourceDoesNotAcquireARetainedDigest()
        {
            const string mediaType = "application/td+json";
            const string pointer = "#/properties/pumpSpeed";
            (string Name, string Uri, bool Pinned)[] entries =
            [
                ("first", "https://sources.invalid/first.td.json", true),
                ("unpinned", "https://sources.invalid/unpinned.td.json", false),
                ("second", "https://sources.invalid/second.td.json", true)
            ];
            var projection = (JsonObject)JsonNode.Parse(DigestProjection(string.Empty))!;
            var manifest = new JsonArray();
            var properties = new JsonObject();
            var expectedPins = new List<(string, string, string)>();
            var source = new Mock<IWotThingResolver>(MockBehavior.Strict);
            foreach ((string name, string uri, bool pinned) in entries)
            {
                string text = MinimalPumpJson.Replace("urn:pump", uri, StringComparison.Ordinal) + "\t";
                var entry = new JsonObject { ["wot:sourceName"] = name, ["href"] = uri, ["type"] = mediaType };
                if (pinned)
                {
                    string digest = "sha-256:" + Sha256Hex(text);
                    entry["wot:sourceDigest"] = digest;
                    expectedPins.Add(("wot:resolvedSource", uri, digest));
                }
                manifest.Add(entry);
                properties.Add(name, new JsonObject { ["wot:ref"] = uri + pointer });
                source.Setup(resolver => resolver.ResolveThingAsync(
                        uri, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(text), mediaType));
            }
            projection["wot:projects"] = manifest;
            projection["properties"] = properties;
            using var plan = WotDocument.Parse(Encoding.UTF8.GetBytes(projection.ToJsonString()));

            WotConversionResult<WotDocument> result = await new WotProjectionResolver(source.Object)
                .ResolveAsync(plan).ConfigureAwait(false);

            using WotDocument? resolved = result.Value;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            WotDocument view = resolved.Required();
            Assert.That(view.Properties, Has.Count.EqualTo(entries.Length));
            foreach ((string name, string uri, bool _) in entries)
            {
                JsonElement selected = view.Properties[name];
                Assert.That(selected.GetProperty("wot:resolvedFrom").GetString(), Is.EqualTo(uri + pointer));
                Assert.That(selected.TryGetProperty("wot:sourceDigest", out _), Is.False);
                source.Verify(provider => provider.ResolveThingAsync(
                    uri, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
            }
            Assert.That(view.Links.Select(link =>
                (link.GetProperty("rel").GetString(), link.GetProperty("href").GetString(),
                    link.GetProperty("wot:sourceDigest").GetString())), Is.EquivalentTo(expectedPins));
            source.VerifyNoOtherCalls();
        }

        /// <summary>
        /// Verifies that conflicting context prefixes remain in their source scopes.
        /// </summary>
        [Test]
        public async Task ConflictingContextPrefixesRemainInTheirSourceScopes()
        {
            WotProjectionResolver resolver = Resolver(
                ("urn:a", ContextSource("ex", "http://example.com/a", "first")),
                ("urn:b", ContextSource("ex", "http://example.com/b", "second")));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(TwoSourceProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            using WotDocument view = result.Value!;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.TryGetContextPrefix("ex", out _), Is.False);
            Assert.That(view.TryGetContextPrefix("ex", out string first, view.Properties["first"]), Is.True);
            Assert.That(first, Is.EqualTo("http://example.com/a"));
            Assert.That(view.TryGetContextPrefix("ex", out string second, view.Properties["second"]), Is.True);
            Assert.That(second, Is.EqualTo("http://example.com/b"));
        }

        /// <summary>
        /// Verifies that compatible context prefix does not leak into host scope.
        /// </summary>
        [Test]
        public async Task CompatibleContextPrefixDoesNotLeakIntoHostScope()
        {
            WotProjectionResolver resolver = Resolver(
                ("urn:a", ContextSource("ex", "http://example.com/shared", "first")),
                ("urn:b", ContextSource("ex", "http://example.com/shared", "second")));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(TwoSourceProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True);
            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.ProjectionContextConflict),
                Is.False);
            using WotDocument view = result.Value!;
            Assert.That(view.TryGetContextPrefix("ex", out _), Is.False);
            foreach (string name in new[] { "first", "second" })
            {
                Assert.That(view.TryGetContextPrefix("ex", out string prefix, view.Properties[name]), Is.True);
                Assert.That(prefix, Is.EqualTo("http://example.com/shared"));
            }
        }

        /// <summary>
        /// Verifies that source routing absolutizes form and copies security closure.
        /// </summary>
        [Test]
        public async Task SourceRoutingAbsolutizesFormAndCopiesSecurityClosure()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            JsonElement speed = Property(result.Value!, "pumpSpeed");
            JsonElement form = speed.GetProperty("forms")[0];
            Assert.That(
                form.GetProperty("href").GetString(),
                Is.EqualTo(
                    "opc.tcp://opcuademo.com:4840/?id=nsu=" +
                    "http://example.com/demo/pump;s=PumpSpeed"));
            Assert.That(
                form.GetProperty("security")[0].GetString(),
                Is.EqualTo("q:s:pump:opcua_sc"));

            JsonElement definitions =
                result.Value!.RootElement.GetProperty("securityDefinitions");
            JsonElement combo = definitions.GetProperty("q:s:pump:opcua_sc");
            Assert.That(
                combo.GetProperty("allOf").EnumerateArray()
                    .Select(e => e.GetString()),
                Is.EqualTo(s_pumpComboAllOf));
            Assert.That(
                definitions.TryGetProperty("q:s:pump:opcua_channel_sc", out _), Is.True);
            Assert.That(
                definitions.TryGetProperty("q:s:pump:opcua_authentication_sc", out _),
                Is.True);
        }

        /// <summary>
        /// Verifies that projection routing keeps projection forms.
        /// </summary>
        [Test]
        public async Task ProjectionRoutingKeepsProjectionForms()
        {
            WotProjectionResolver resolver = Resolver(("urn:pump", MinimalPumpJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(ProjectionRoutedJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True);
            JsonElement speed = Property(result.Value!, "speed");
            Assert.That(
                speed.GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo("https://gateway.example/pump/speed"));
            JsonElement definitions =
                result.Value!.RootElement.GetProperty("securityDefinitions");
            Assert.That(
                PropertyNames(definitions), Is.EqualTo(s_nosecOnly));
        }

        /// <summary>
        /// Verifies that source-routed imported actions retain the original source
        /// Object receiver rather than adopting the projection's identity.
        /// </summary>
        [Test]
        public async Task SourceRoutedImportedActionCarriesOriginalSourceObjectReceiver()
        {
            WotProjectionResolver resolver = Resolver(("urn:receiver-source", ReceiverSourceJson));
            using var doc = WotDocument.Parse(Encoding.UTF8.GetBytes(ReceiverProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            using WotDocument view = result.Value!;
            JsonElement action = view.RootElement.GetProperty("actions").GetProperty("run");
            JsonElement form = action.GetProperty("forms")[0];
            Assert.Multiple(() =>
            {
                Assert.That(view.RootElement.GetProperty("uav:id").GetString(),
                    Is.EqualTo("nsu=urn:projection;s=View"));
                Assert.That(form.GetProperty("href").GetString(),
                    Is.EqualTo("opc.tcp://source.example:4840"));
                Assert.That(form.TryGetProperty("uav:callObjectId", out _), Is.False);
                Assert.That(WotCallReceiver.TryCaptureSourceObject(
                    view, action, out string receiver, out string endpoint, out string error), Is.True, error);
                Assert.That(receiver, Is.EqualTo("nsu=urn:source;s=Owner"));
                Assert.That(endpoint, Is.EqualTo("opc.tcp://source.example:4840"));
                Assert.That(action.GetProperty("wot:resolvedFrom").GetString(),
                    Is.EqualTo("urn:receiver-source#/actions/run"));
            });
        }

        /// <summary>
        /// Verifies that a source action's explicit receiver is not overwritten by root capture.
        /// </summary>
        [TestCase("\"nsu=urn:source;s=ExplicitOwner\"")]
        [TestCase("null")]
        [TestCase("\"\"")]
        public async Task SourceRoutedImportedActionPreservesExplicitCallObjectId(string receiverJson)
        {
            string source = ReceiverSourceJson.Replace(
                "\"op\": [\"invokeaction\"]",
                "\"uav:callObjectId\":" + receiverJson + ",\"op\": [\"invokeaction\"]",
                StringComparison.Ordinal);
            WotProjectionResolver resolver = Resolver(("urn:receiver-source", source));
            using var doc = WotDocument.Parse(Encoding.UTF8.GetBytes(ReceiverProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            using WotDocument view = result.Value!;
            JsonElement action = view.RootElement.GetProperty("actions").GetProperty("run");
            JsonElement form = action.GetProperty("forms")[0];
            Assert.That(form.GetProperty("uav:callObjectId").GetRawText(), Is.EqualTo(receiverJson));
            Assert.That(form.GetProperty("href").GetString(),
                Is.EqualTo("opc.tcp://source.example:4840"));
        }

        /// <summary>
        /// Verifies that a second projection cannot replace the original source receiver.
        /// </summary>
        [Test]
        public async Task NestedSourceRoutedProjectionRetainsOriginalCallReceiver()
        {
            WotProjectionResolver resolver = Resolver(
                ("urn:receiver-source", ReceiverSourceJson),
                ("urn:receiver-intermediate", ReceiverProjectionJson));
            string outer = ReceiverProjectionJson
                .Replace("\"urn:receiver-source\"", "\"urn:receiver-intermediate\"", StringComparison.Ordinal)
                .Replace("nsu=urn:projection;s=View", "nsu=urn:outer;s=View", StringComparison.Ordinal);
            using var doc = WotDocument.Parse(Encoding.UTF8.GetBytes(outer));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            using WotDocument view = result.Value!;
            JsonElement action = view.RootElement.GetProperty("actions").GetProperty("run");
            JsonElement form = action.GetProperty("forms")[0];
            Assert.Multiple(() =>
            {
                Assert.That(view.RootElement.GetProperty("uav:id").GetString(),
                    Is.EqualTo("nsu=urn:outer;s=View"));
                Assert.That(form.TryGetProperty("uav:callObjectId", out _), Is.False);
                Assert.That(WotCallReceiver.TryCaptureSourceObject(
                    view, action, out string receiver, out string endpoint, out string error), Is.True, error);
                Assert.That(receiver, Is.EqualTo("nsu=urn:source;s=Owner"));
                Assert.That(endpoint, Is.EqualTo("opc.tcp://source.example:4840"));
                Assert.That(form.GetProperty("href").GetString(),
                    Is.EqualTo("opc.tcp://source.example:4840"));
                Assert.That(form.GetProperty("uav:id").GetString(),
                    Is.EqualTo("nsu=urn:source;s=Run"));
            });
        }

        /// <summary>
        /// Verifies that form without effective security declares none.
        /// </summary>
        [Test]
        public async Task FormWithoutEffectiveSecurityDeclaresNone()
        {
            WotProjectionResolver resolver = Resolver(("urn:pump", NoSecurityPumpJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(NoSecurityProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True);
            JsonElement speed = Property(result.Value!, "pumpSpeed");
            Assert.That(speed.GetProperty("forms")[0].TryGetProperty("security", out _),
                Is.False);
        }

        /// <summary>
        /// Verifies that bulk provenance is href plus pointer.
        /// </summary>
        [Test]
        public async Task BulkProvenanceIsHrefPlusPointer()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            JsonElement setpoint = Property(result.Value!, "speedSetpoint");
            Assert.That(
                setpoint.GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo(
                    "./01-opcua-td-pump.jsonld#/properties/speedSetpoint"));
        }

        /// <summary>
        /// Verifies that relative browse path inherits source anchor.
        /// </summary>
        [Test]
        public async Task RelativeBrowsePathInheritsSourceAnchor()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            JsonElement serial = Property(result.Value!, "deviceSerialNumber");
            Assert.That(
                serial.GetProperty("uav:browsePathAnchor").GetString(),
                Is.EqualTo("nsu=http://example.com/demo/pump;s=Pump07"));
        }

        /// <summary>
        /// Verifies that absolute browse path does not inherit anchor.
        /// </summary>
        [Test]
        public async Task AbsoluteBrowsePathDoesNotInheritAnchor()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            JsonElement speed = Property(result.Value!, "pumpSpeed");
            Assert.That(speed.TryGetProperty("uav:browsePathAnchor", out _), Is.False);
        }

        /// <summary>
        /// OPC 10101-2 carries the source's <em>effective</em> anchor, which
        /// Section 5.1.4 defines as the nearest enclosing
        /// <c>uav:browsePathAnchor</c> and, failing that, the nearest enclosing
        /// <c>uav:id</c>. A source that identifies the Node it describes
        /// therefore anchors its carried paths just as one that states an
        /// anchor does - and it has to be written down, because the view's own
        /// root identifies a different Node.
        /// </summary>
        [Test]
        public async Task ASourceIdentityBecomesTheCarriedAnchorAsync()
        {
            JsonElement speed = await CarryAsync(
                rootTerms: "\"uav:id\": \"nsu=urn:anchor;s=Source\",",
                affordanceTerms: string.Empty).ConfigureAwait(false);

            Assert.That(
                speed.GetProperty("uav:browsePathAnchor").GetString(),
                Is.EqualTo("nsu=urn:anchor;s=Source"));
        }

        /// <summary>
        /// The two sources are ordered by kind, not by depth, so an anchor at
        /// the source root outranks an identity the affordance states and is
        /// the value that has to be carried. Carrying the affordance's own
        /// identity instead would resolve the path beneath a different Node
        /// than the one it resolved beneath in the source.
        /// </summary>
        [Test]
        public async Task ARootAnchorOutranksTheAffordancesOwnIdentityAsync()
        {
            JsonElement speed = await CarryAsync(
                rootTerms:
                    "\"uav:id\": \"nsu=urn:anchor;s=Source\"," +
                    "\"uav:browsePathAnchor\": \"nsu=urn:anchor;s=Anchor\",",
                affordanceTerms: "\"uav:id\": \"nsu=urn:anchor;s=Member\",")
                .ConfigureAwait(false);

            Assert.That(
                speed.GetProperty("uav:browsePathAnchor").GetString(),
                Is.EqualTo("nsu=urn:anchor;s=Anchor"));
        }

        /// <summary>
        /// Where the source states no anchor, the affordance's own identity is
        /// what its relative path resolved against, and that identity travels
        /// with the affordance. Writing an anchor as well would state a second
        /// answer to a question the carried document already answers.
        /// </summary>
        [Test]
        public async Task AnAffordanceThatCarriesItsOwnIdentityNeedsNoAnchorAsync()
        {
            JsonElement speed = await CarryAsync(
                rootTerms: "\"uav:id\": \"nsu=urn:anchor;s=Source\",",
                affordanceTerms: "\"uav:id\": \"nsu=urn:anchor;s=Member\",")
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(speed.TryGetProperty("uav:browsePathAnchor", out _), Is.False);
                Assert.That(
                    speed.GetProperty("uav:id").GetString(),
                    Is.EqualTo("nsu=urn:anchor;s=Member"));
            });
        }

        /// <summary>
        /// An anchor the affordance stated itself is already the nearest one,
        /// so it is carried unchanged rather than replaced by the source root's.
        /// </summary>
        [Test]
        public async Task AnAffordancesOwnAnchorIsKeptAsync()
        {
            JsonElement speed = await CarryAsync(
                rootTerms: "\"uav:browsePathAnchor\": \"nsu=urn:anchor;s=Anchor\",",
                affordanceTerms: "\"uav:browsePathAnchor\": \"nsu=urn:anchor;s=Own\",")
                .ConfigureAwait(false);

            Assert.That(
                speed.GetProperty("uav:browsePathAnchor").GetString(),
                Is.EqualTo("nsu=urn:anchor;s=Own"));
        }

        /// <summary>
        /// A source that anchors nothing has nothing to carry: the path did not
        /// resolve there either, and inventing an anchor for the view would
        /// make it resolve against a Node the source never named.
        /// </summary>
        [Test]
        public async Task ASourceThatAnchorsNothingCarriesNothingAsync()
        {
            JsonElement speed = await CarryAsync(
                rootTerms: string.Empty, affordanceTerms: string.Empty)
                .ConfigureAwait(false);

            Assert.That(speed.TryGetProperty("uav:browsePathAnchor", out _), Is.False);
        }

        private static async Task<JsonElement> CarryAsync(
            string rootTerms, string affordanceTerms)
        {
            WotProjectionResolver resolver = Resolver(
                ("urn:anchor-source", AnchorSourceJson(rootTerms, affordanceTerms)));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(AnchorProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(
                result.Value,
                Is.Not.Null,
                string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            return Property(result.Value!, "speed");
        }

        private static string AnchorSourceJson(string rootTerms, string affordanceTerms)
        {
            return "{\"@context\":[\"https://www.w3.org/2022/wot/td/v1.1\"," +
                "{\"uav\":\"http://opcfoundation.org/UA/WoT-Binding/\"," +
                "\"pump\":\"http://example.com/demo/pump\"}]," +
                "\"@type\":[\"Thing\",\"uav:object\"],\"id\":\"urn:anchor-source\"," +
                "\"title\":\"Source\"," +
                rootTerms +
                "\"securityDefinitions\":{\"nosec_sc\":{\"scheme\":\"nosec\"}}," +
                "\"security\":\"nosec_sc\",\"base\":\"opc.tcp://opcuademo.com:4840\"," +
                "\"properties\":{\"speed\":{\"@type\":\"uav:variable\"," +
                "\"title\":\"Speed\",\"type\":\"number\"," +
                affordanceTerms +
                "\"uav:browsePath\":\"pump:Speed\"," +
                "\"forms\":[{\"href\":\"/?id=nsu=urn:anchor;s=Speed\"," +
                "\"contentType\":\"application/octet-stream\"," +
                "\"op\":[\"readproperty\"]}]}}}";
        }

        private const string AnchorProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "tm": "https://www.w3.org/2019/wot/tm#"
            }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:anchor-view",
          "title": "Anchor view",
          "wot:scenario": "http://example.com/scenario/Anchors",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "source",
              "href": "urn:anchor-source",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            }
          ]
        }
        """;

        /// <summary>
        /// Verifies that source without base uses source URI as base.
        /// </summary>
        [Test]
        public async Task SourceWithoutBaseUsesSourceUriAsBase()
        {
            WotProjectionResolver resolver = Resolver(
                ("https://things.example/pump.td.jsonld", NoBasePumpJson));
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(NoBaseProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Success, Is.True);
            JsonElement speed = Property(result.Value!, "pumpSpeed");
            Assert.That(
                speed.GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo("https://things.example/read/pumpSpeed"));
        }

        /// <summary>
        /// Verifies that resolved view carries no projection marker.
        /// </summary>
        [Test]
        public async Task ResolvedViewCarriesNoProjectionMarker()
        {
            WotConversionResult<WotDocument> result = await ResolvePredictiveAsync().ConfigureAwait(false);

            using WotDocument view = result.Value!;
            Assert.That(WotProjection.IsProjection(view!), Is.False);
            Assert.That(view!.RootElement.TryGetProperty("wot:projects", out _),
                Is.False);
            Assert.That(view.TypeTokens, Does.Not.Contain("wot:projection"));
        }

        /// <summary>
        /// Verifies that non projection document is rejected.
        /// </summary>
        [Test]
        public async Task NonProjectionDocumentIsRejected()
        {
            WotProjectionResolver resolver = Resolver();
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(MinimalPumpJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Value, Is.Null);
            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Severity == WotDiagnosticSeverity.Error),
                Is.True);
        }

        /// <summary>
        /// Verifies that unresolvable source reports error.
        /// </summary>
        [Test]
        public async Task UnresolvableSourceReportsError()
        {
            WotProjectionResolver resolver = Resolver();
            using var doc =
                WotDocument.Parse(Encoding.UTF8.GetBytes(TwoSourceProjectionJson));

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(doc).ConfigureAwait(false);

            Assert.That(result.Value, Is.Null);
            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.ProjectionSourceUnresolved),
                Is.True);
        }

        /// <summary>
        /// Verifies that null document throws.
        /// </summary>
        [Test]
        public void NullDocumentThrows()
        {
            WotProjectionResolver resolver = Resolver();
            Assert.That(
                async () => await resolver.ResolveAsync(null!).ConfigureAwait(false),
                Throws.ArgumentNullException);
        }

        [Test]
        public void NullResolverThrows()
        {
            Assert.That(
                () => new WotProjectionResolver(null!),
                Throws.ArgumentNullException);
        }

        private static async Task<WotConversionResult<WotDocument>> ResolvePredictiveAsync(
            bool declareAnnotationContext = true)
        {
            WotProjectionResolver resolver = Resolver(
                ("./01-opcua-td-pump.jsonld", PumpSourceJson),
                ("./06-anchored-paths-and-device-identity.jsonld", IdentitySourceJson));
            using var doc = WotDocument.Parse(Encoding.UTF8.GetBytes(
                PreparePredictiveProjection(declareAnnotationContext)));
            return await resolver.ResolveAsync(doc).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates the current plan for the retained predictive-maintenance source documents.
        /// </summary>
        internal static string PreparePredictiveProjection(bool declareAnnotationContext = true)
        {
            var projection = (JsonObject)JsonNode.Parse(PredictiveProjectionJson)!;
            if (declareAnnotationContext)
            {
                // The in-memory fixture does not acquire the example's relative binding context.
                projection["@context"]!.AsArray().Add(new JsonObject
                {
                    ["properties"] = new JsonObject
                    {
                        ["@id"] = "https://www.w3.org/2019/wot/td#hasPropertyAffordance",
                        ["@type"] = "@id",
                        ["@container"] = "@index",
                        ["@index"] = "name",
                        ["@context"] = new JsonObject
                        {
                            ["title"] = new JsonObject
                            {
                                ["@id"] = "https://www.w3.org/2019/wot/td#title",
                                ["@language"] = "en"
                            },
                            ["description"] = new JsonObject
                            {
                                ["@id"] = "https://www.w3.org/2019/wot/td#description",
                                ["@language"] = "en"
                            }
                        }
                    }
                });
            }
            return projection.ToJsonString();
        }

        private static WotProjectionResolver Resolver(
            params (string Href, string Json)[] map)
        {
            var dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int ii = 0; ii < map.Length; ii++)
            {
                dictionary[map[ii].Href] = map[ii].Json;
            }
            return new WotProjectionResolver(new MapResolver(dictionary));
        }

        private static JsonElement Property(WotDocument view, string name)
        {
            return view.RootElement.GetProperty("properties").GetProperty(name);
        }

        private static IEnumerable<string> PropertyNames(JsonElement map)
        {
            foreach (JsonProperty member in map.EnumerateObject())
            {
                yield return member.Name;
            }
        }

        private static string Sha256Hex(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
#if NET6_0_OR_GREATER
            byte[] hash = SHA256.HashData(bytes);
#else
            byte[] hash;
            using (var sha = SHA256.Create())
            {
                hash = sha.ComputeHash(bytes);
            }
#endif
            var builder = new StringBuilder(hash.Length * 2);
            for (int ii = 0; ii < hash.Length; ii++)
            {
                builder.Append(hash[ii].ToString("x2", CultureInfo.InvariantCulture));
            }
            return builder.ToString();
        }

        private static string DigestProjection(string digest)
        {
            return /*lang=json,strict*/ """
            {
              "@context": [
                "https://www.w3.org/2022/wot/td/v1.1",
                { "uav": "http://opcfoundation.org/UA/WoT-Binding/" }
              ],
              "@type": ["Thing", "wot:projection"],
              "id": "urn:view:digest",
              "title": "Digest view",
              "wot:scenario": "http://example.com/scenario/Digest",
              "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
              "security": "nosec_sc",
              "wot:projects": [
                {
                  "wot:sourceName": "pump",
                  "href": "urn:pump",
                  "type": "application/td+json",
                  "wot:sourceDigest": "$DIGEST$",
                  "wot:selectAll": true
                }
              ]
            }
            """.Replace("$DIGEST$", digest, StringComparison.Ordinal);
        }

        private static string ContextSource(string prefix, string uri, string name = "value")
        {
            return /*lang=json,strict*/ """
            {
              "@context": [
                "https://www.w3.org/2022/wot/td/v1.1",
                { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "$PREFIX$": "$URI$" }
              ],
              "@type": "uav:object",
              "id": "urn:src",
              "title": "Source",
              "security": "nosec_sc",
              "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
              "properties": {
                "$NAME$": {
                  "@type": "uav:variable",
                  "title": "Value",
                  "type": "number",
                  "forms": [{ "href": "urn:x", "op": ["readproperty"] }]
                }
              }
            }
            """
                .Replace("$PREFIX$", prefix, StringComparison.Ordinal)
                .Replace("$NAME$", name, StringComparison.Ordinal)
                .Replace("$URI$", uri, StringComparison.Ordinal);
        }

        private static void AssertResolvedExample(
            string expected, string projection, WotDocument actual,
            params (string SecurityScope, string Href, string Json)[] sources)
        {
            var wanted = (JsonObject)JsonNode.Parse(expected)!;
            var host = (JsonObject)JsonNode.Parse(projection)!;
            wanted["@context"] = host["@context"]!.DeepClone();
            foreach (KeyValuePair<string, JsonNode?> entry in wanted["properties"]!.AsObject())
            {
                JsonNode property = entry.Value!;
                string provenance = property["wot:resolvedFrom"]!.GetValue<string>();
                (string _, string href, string json) = sources.Single(source =>
                    provenance.StartsWith(source.Href + "#", StringComparison.Ordinal));
                var original = (JsonObject)JsonNode.Parse(json)!;
                JsonArray context = ExpectedOwnerContext(original, href, schema: true);
                var formContext = (JsonArray)context.DeepClone();
                formContext.Add(JsonNode.Parse(
                    """
                    {
                      "@vocab": "https://www.w3.org/2019/wot/hypermedia#",
                      "td": "https://www.w3.org/2019/wot/td#",
                      "jsonschema": "https://www.w3.org/2019/wot/json-schema#",
                      "wotsec": "https://www.w3.org/2019/wot/security#",
                      "hctl": "https://www.w3.org/2019/wot/hypermedia#",
                      "rdf": "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
                      "rdfs": "http://www.w3.org/2000/01/rdf-schema#",
                      "xsd": "http://www.w3.org/2001/XMLSchema#"
                    }
                    """));
                JsonNode? annotations = host["properties"]?[entry.Key];
                foreach (string term in new[] { "title", "description" })
                {
                    if (annotations?[term] is not null)
                    {
                        context.Add(new JsonObject
                        {
                            [term] = new JsonObject
                            {
                                ["@id"] = "https://www.w3.org/2019/wot/td#" + term,
                                ["@language"] = "en"
                            }
                        });
                    }
                }
                property["@context"] = context;
                foreach (JsonNode? form in property["forms"]!.AsArray())
                {
                    form!["@context"] = formContext.DeepClone();
                }
            }
            foreach (KeyValuePair<string, JsonNode?> entry in wanted["securityDefinitions"]!.AsObject())
            {
                if (entry.Key.StartsWith("q:p:", StringComparison.Ordinal))
                {
                    entry.Value!["@context"] = ExpectedOwnerContext(
                        host, host["id"]!.GetValue<string>(), schema: false);
                }
                else
                {
                    (string _, string href, string json) = sources.Single(source =>
                        entry.Key.StartsWith(source.SecurityScope, StringComparison.Ordinal));
                    entry.Value!["@context"] = ExpectedOwnerContext(
                        (JsonObject)JsonNode.Parse(json)!, href, schema: false);
                }
            }
            AssertJsonEqual(wanted.ToJsonString(), actual.RootElement);

            static JsonArray ExpectedOwnerContext(JsonObject owner, string origin, bool schema)
            {
                var context = new JsonArray
                {
                    null,
                    new JsonObject
                    {
                        ["ua"] = "http://opcfoundation.org/UA/",
                        ["uav"] = "http://opcfoundation.org/UA/WoT-Binding/",
                        ["wot"] = "http://opcfoundation.org/UA/WoT#",
                        ["@base"] = origin
                    }
                };
                foreach (JsonNode? entry in owner["@context"]!.AsArray())
                {
                    context.Add(entry?.DeepClone());
                }
                if (schema)
                {
                    context.Add(JsonNode.Parse(
                        """
                        {
                          "@vocab": "https://www.w3.org/2019/wot/json-schema#",
                          "td": "https://www.w3.org/2019/wot/td#",
                          "jsonschema": "https://www.w3.org/2019/wot/json-schema#",
                          "wotsec": "https://www.w3.org/2019/wot/security#",
                          "hctl": "https://www.w3.org/2019/wot/hypermedia#",
                          "dct": "http://purl.org/dc/terms/",
                          "schema": "http://schema.org/",
                          "rdf": "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
                          "title": {"@id":"https://www.w3.org/2019/wot/td#title","@language":"en"},
                          "description": {"@id":"https://www.w3.org/2019/wot/td#description","@language":"en"},
                          "titles": {"@container":"@language"},
                          "descriptions": {"@container":"@language"},
                          "properties": {"@container":"@index"}
                        }
                        """));
                }
                else
                {
                    context.Add(JsonNode.Parse(
                        """
                        {
                          "@vocab": "https://www.w3.org/2019/wot/security#",
                          "td": "https://www.w3.org/2019/wot/td#",
                          "jsonschema": "https://www.w3.org/2019/wot/json-schema#",
                          "wotsec": "https://www.w3.org/2019/wot/security#",
                          "hctl": "https://www.w3.org/2019/wot/hypermedia#",
                          "dct": "http://purl.org/dc/terms/",
                          "rdf": "http://www.w3.org/1999/02/22-rdf-syntax-ns#"
                        }
                        """));
                }
                return context;
            }
        }

        private static void AssertJsonEqual(string expected, JsonElement actual)
        {
            using var expectedDocument = JsonDocument.Parse(expected);
            Assert.That(
                JsonEquals(expectedDocument.RootElement, actual),
                Is.True,
                () =>
                    "Expected:\n" +
                    Canonical(expectedDocument.RootElement) +
                    "\n\nActual:\n" +
                    Canonical(actual));
        }

        private static bool JsonEquals(JsonElement expected, JsonElement actual)
        {
            if (expected.ValueKind != actual.ValueKind)
            {
                return false;
            }
            switch (expected.ValueKind)
            {
                case JsonValueKind.Object:
                    var members = new Dictionary<string, JsonElement>(
                        StringComparer.Ordinal);
                    foreach (JsonProperty member in actual.EnumerateObject())
                    {
                        members[member.Name] = member.Value;
                    }
                    int count = 0;
                    foreach (JsonProperty member in expected.EnumerateObject())
                    {
                        count++;
                        if (!members.TryGetValue(member.Name, out JsonElement value) ||
                            !JsonEquals(member.Value, value))
                        {
                            return false;
                        }
                    }
                    return count == members.Count;
                case JsonValueKind.Array:
                    if (expected.GetArrayLength() != actual.GetArrayLength())
                    {
                        return false;
                    }
                    JsonElement.ArrayEnumerator left = expected.EnumerateArray();
                    JsonElement.ArrayEnumerator right = actual.EnumerateArray();
                    while (left.MoveNext() && right.MoveNext())
                    {
                        if (!JsonEquals(left.Current, right.Current))
                        {
                            return false;
                        }
                    }
                    return true;
                case JsonValueKind.String:
                    return string.Equals(
                        expected.GetString(), actual.GetString(), StringComparison.Ordinal);
                case JsonValueKind.Number:
                    return string.Equals(
                        expected.GetRawText(), actual.GetRawText(), StringComparison.Ordinal);
                default:
                    return true;
            }
        }

        private static string Canonical(JsonElement element)
        {
            return JsonSerializer.Serialize(element, s_indented);
        }

        private sealed class MapResolver : IWotThingResolver
        {
            public MapResolver(Dictionary<string, string> map)
            {
                m_map = map;
            }

            public ValueTask<WotResolverResult> ResolveThingAsync(
                string reference,
                WotResolutionContext context,
                CancellationToken cancellationToken)
            {
                WotResolverResult result = m_map.TryGetValue(reference, out string? json)
                    ? WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(json))
                    : WotResolverResult.NotFound;
                return new ValueTask<WotResolverResult>(result);
            }

            private readonly Dictionary<string, string> m_map;
        }

        private static readonly JsonSerializerOptions s_indented =
            new() { WriteIndented = true };

        private static readonly string[] s_identityMembers =
            ["serialNumber", "manufacturer", "manual"];

        private static readonly string[] s_sensorMembers = ["sensor"];
        private static readonly string[] s_nosecOnly = ["q:p:nosec_sc"];

        private static readonly string[] s_pumpComboAllOf =
            ["q:s:pump:opcua_channel_sc", "q:s:pump:opcua_authentication_sc"];

        private const string PredictiveProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "wot": "http://opcfoundation.org/UA/WoT#",
              "tm": "https://www.w3.org/2019/wot/tm#"
            },
            "../opc-ua-wot-binding.context.jsonld"
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:dev:opcua:view:pump-predictive-maintenance",
          "title": "Pump condition view",
          "description": "A predictive-maintenance projection view.",
          "wot:scenario": "http://example.com/scenario/PredictiveMaintenance",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "pump",
              "href": "./01-opcua-td-pump.jsonld",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:select": [
                { "wot:affordanceKind": "property" }
              ]
            },
            {
              "wot:sourceName": "identity",
              "href": "./06-anchored-paths-and-device-identity.jsonld",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true,
              "wot:namePrefix": "device"
            }
          ],
          "properties": {
            "pumpSpeed": {
              "wot:ref": "./01-opcua-td-pump.jsonld#/properties/pumpSpeed",
              "title": "Pump speed (condition signal)",
              "description": "The speed reading as a condition signal.",
              "@type": "http://example.com/ontology/maintenance/ConditionSignal"
            }
          }
        }
        """;

        private const string PredictiveResolvedJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "tm": "https://www.w3.org/2019/wot/tm#"
            },
            "../opc-ua-wot-binding.context.jsonld"
          ],
          "@type": ["Thing"],
          "id": "urn:dev:opcua:view:pump-predictive-maintenance",
          "title": "Pump condition view",
          "description": "A predictive-maintenance projection view.",
          "wot:scenario": "http://example.com/scenario/PredictiveMaintenance",
          "securityDefinitions": {
            "q:p:nosec_sc": { "scheme": "nosec" },
            "q:s:pump:opcua_sc": {
              "scheme": "combo",
              "allOf": ["q:s:pump:opcua_channel_sc", "q:s:pump:opcua_authentication_sc"]
            },
            "q:s:pump:opcua_channel_sc": {
              "scheme": "uav:channelsec",
              "uav:securityMode": "SignAndEncrypt",
              "uav:securityPolicy": "Aes256_Sha256_RsaPss"
            },
            "q:s:pump:opcua_authentication_sc": {
              "scheme": "uav:authentication",
              "uav:userIdentityToken": "UserName"
            },
            "q:s:identity:opcua_channel_sc": {
              "scheme": "uav:channelsec",
              "uav:securityMode": "SignAndEncrypt",
              "uav:securityPolicy": "Aes256_Sha256_RsaPss"
            }
          },
          "security": "q:p:nosec_sc",
          "properties": {
            "pumpSpeed": {
              "@type": ["uav:variable", "http://example.com/ontology/maintenance/ConditionSignal"],
              "title": "Pump speed (condition signal)",
              "description": "The speed reading as a condition signal.",
              "uav:browseName": "pump:PumpSpeed",
              "uav:browsePath": "/Objects/pump:Pump/pump:PumpSpeed",
              "type": "number",
              "unit": "rpm",
              "readOnly": true,
              "observable": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=PumpSpeed",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty", "observeproperty"],
                  "security": ["q:s:pump:opcua_sc"]
                }
              ],
              "wot:resolvedFrom": "./01-opcua-td-pump.jsonld#/properties/pumpSpeed"
            },
            "speedSetpoint": {
              "@type": "uav:variable",
              "title": "Speed Setpoint",
              "uav:browseName": "pump:SpeedSetpoint",
              "uav:browsePath": "/Objects/pump:Pump/pump:SpeedSetpoint",
              "type": "number",
              "unit": "rpm",
              "readOnly": false,
              "observable": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=SpeedSetpoint",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty", "writeproperty", "observeproperty"],
                  "security": ["q:s:pump:opcua_sc"]
                }
              ],
              "wot:resolvedFrom": "./01-opcua-td-pump.jsonld#/properties/speedSetpoint"
            },
            "dischargePressure": {
              "@type": "uav:variable",
              "title": "Discharge Pressure",
              "uav:browseName": "pump:DischargePressure",
              "uav:browsePath": "/Objects/pump:Pump/pump:DischargePressure",
              "type": "number",
              "unit": "bar",
              "readOnly": true,
              "observable": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=DischargePressure",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty", "observeproperty"],
                  "security": ["q:s:pump:opcua_sc"]
                }
              ],
              "wot:resolvedFrom": "./01-opcua-td-pump.jsonld#/properties/dischargePressure"
            },
            "motorTemperature": {
              "@type": "uav:variable",
              "title": "Motor Temperature",
              "uav:browseName": "pump:MotorTemperature",
              "uav:browsePath": "/Objects/pump:Pump/pump:MotorTemperature",
              "type": "number",
              "unit": "Cel",
              "readOnly": true,
              "observable": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=MotorTemperature",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty", "observeproperty"],
                  "security": ["q:s:pump:opcua_sc"]
                }
              ],
              "wot:resolvedFrom": "./01-opcua-td-pump.jsonld#/properties/motorTemperature"
            },
            "deviceSerialNumber": {
              "@type": "uav:variable",
              "title": "Serial Number",
              "uav:browseName": "di:SerialNumber",
              "uav:browsePath": "di:Identification/di:SerialNumber",
              "uav:browsePathAnchor": "nsu=http://example.com/demo/pump;s=Pump07",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=Pump07.SerialNumber",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"],
                  "security": ["q:s:identity:opcua_channel_sc"]
                }
              ],
              "wot:resolvedFrom": "./06-anchored-paths-and-device-identity.jsonld#/properties/serialNumber"
            },
            "deviceManufacturer": {
              "@type": "uav:variable",
              "title": "Manufacturer",
              "uav:browseName": "di:Manufacturer",
              "uav:browsePath": "di:Identification/di:Manufacturer",
              "uav:browsePathAnchor": "nsu=http://example.com/demo/pump;s=Pump07",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=Pump07.Manufacturer",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"],
                  "security": ["q:s:identity:opcua_channel_sc"]
                }
              ],
              "wot:resolvedFrom": "./06-anchored-paths-and-device-identity.jsonld#/properties/manufacturer"
            },
            "deviceManual": {
              "@type": "uav:variable",
              "title": "Device Manual",
              "uav:browseName": "di:DeviceManual",
              "uav:browsePath": "di:Identification/di:DeviceManual",
              "uav:browsePathAnchor": "nsu=http://example.com/demo/pump;s=Pump07",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=Pump07.DeviceManual",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"],
                  "security": ["q:s:identity:opcua_channel_sc"]
                }
              ],
              "wot:resolvedFrom": "./06-anchored-paths-and-device-identity.jsonld#/properties/manual"
            }
          }
        }
        """;

        private const string PumpSourceJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "pump": "http://example.com/demo/pump"
            },
            "../opc-ua-wot-binding.context.jsonld"
          ],
          "@type": "uav:object",
          "id": "urn:dev:opcua:pump-01",
          "title": "Pump 01",
          "description": "Pump source.",
          "uav:browseName": "pump:Pump",
          "uav:id": "nsu=http://example.com/demo/pump;s=Pump",
          "securityDefinitions": {
            "opcua_channel_sc": {
              "scheme": "uav:channelsec",
              "uav:securityMode": "SignAndEncrypt",
              "uav:securityPolicy": "Aes256_Sha256_RsaPss"
            },
            "opcua_authentication_sc": {
              "scheme": "uav:authentication",
              "uav:userIdentityToken": "UserName"
            },
            "opcua_sc": {
              "scheme": "combo",
              "allOf": ["opcua_channel_sc", "opcua_authentication_sc"]
            }
          },
          "security": "opcua_sc",
          "base": "opc.tcp://opcuademo.com:4840",
          "properties": {
            "pumpSpeed": {
              "@type": "uav:variable",
              "title": "Pump Speed",
              "uav:browseName": "pump:PumpSpeed",
              "uav:browsePath": "/Objects/pump:Pump/pump:PumpSpeed",
              "type": "number",
              "unit": "rpm",
              "readOnly": true,
              "observable": true,
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=PumpSpeed",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty", "observeproperty"]
                }
              ]
            },
            "speedSetpoint": {
              "@type": "uav:variable",
              "title": "Speed Setpoint",
              "uav:browseName": "pump:SpeedSetpoint",
              "uav:browsePath": "/Objects/pump:Pump/pump:SpeedSetpoint",
              "type": "number",
              "unit": "rpm",
              "readOnly": false,
              "observable": true,
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=SpeedSetpoint",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty", "writeproperty", "observeproperty"]
                }
              ]
            },
            "dischargePressure": {
              "@type": "uav:variable",
              "title": "Discharge Pressure",
              "uav:browseName": "pump:DischargePressure",
              "uav:browsePath": "/Objects/pump:Pump/pump:DischargePressure",
              "type": "number",
              "unit": "bar",
              "readOnly": true,
              "observable": true,
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=DischargePressure",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty", "observeproperty"]
                }
              ]
            },
            "motorTemperature": {
              "@type": "uav:variable",
              "title": "Motor Temperature",
              "uav:browseName": "pump:MotorTemperature",
              "uav:browsePath": "/Objects/pump:Pump/pump:MotorTemperature",
              "type": "number",
              "unit": "Cel",
              "readOnly": true,
              "observable": true,
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=MotorTemperature",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty", "observeproperty"]
                }
              ]
            }
          },
          "actions": {
            "reset": {
              "@type": "uav:method",
              "title": "Reset",
              "uav:browseName": "pump:Reset",
              "uav:browsePath": "/Objects/pump:Pump/pump:Reset",
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=Reset",
                  "contentType": "application/octet-stream",
                  "op": ["invokeaction"]
                }
              ]
            }
          },
          "events": {
            "overTemperature": {
              "@type": "uav:eventType",
              "title": "Over Temperature",
              "uav:browseName": "pump:OverTemperatureEventType",
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=Pump",
                  "contentType": "application/octet-stream",
                  "op": ["subscribeevent"]
                }
              ]
            }
          }
        }
        """;

        private const string IdentitySourceJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "di": "http://opcfoundation.org/UA/DI/",
              "pump": "http://example.com/demo/pump"
            },
            "../opc-ua-wot-binding.context.jsonld"
          ],
          "@type": ["Thing", "uav:object"],
          "id": "urn:dev:opcua:pump-07",
          "title": "Pump 07",
          "description": "Identity source.",
          "uav:browseName": "pump:Pump",
          "uav:id": "nsu=http://example.com/demo/pump;s=Pump07",
          "uav:browsePathAnchor": "nsu=http://example.com/demo/pump;s=Pump07",
          "securityDefinitions": {
            "opcua_channel_sc": {
              "scheme": "uav:channelsec",
              "uav:securityMode": "SignAndEncrypt",
              "uav:securityPolicy": "Aes256_Sha256_RsaPss"
            }
          },
          "security": "opcua_channel_sc",
          "base": "opc.tcp://opcuademo.com:4840",
          "properties": {
            "serialNumber": {
              "@type": "uav:variable",
              "title": "Serial Number",
              "uav:browseName": "di:SerialNumber",
              "uav:browsePath": "di:Identification/di:SerialNumber",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=Pump07.SerialNumber",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"]
                }
              ]
            },
            "manufacturer": {
              "@type": "uav:variable",
              "title": "Manufacturer",
              "uav:browseName": "di:Manufacturer",
              "uav:browsePath": "di:Identification/di:Manufacturer",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=Pump07.Manufacturer",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"]
                }
              ]
            },
            "manual": {
              "@type": "uav:variable",
              "title": "Device Manual",
              "uav:browseName": "di:DeviceManual",
              "uav:browsePath": "di:Identification/di:DeviceManual",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "/?id=nsu=http://example.com/demo/pump;s=Pump07.DeviceManual",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"]
                }
              ]
            }
          }
        }
        """;

        private const string AssetProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "ua": "http://opcfoundation.org/UA/",
              "tm": "https://www.w3.org/2019/wot/tm#"
            },
            "../opc-ua-wot-binding.context.jsonld"
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:dev:opcua:asset:pump-01",
          "title": "Pump 01 asset",
          "description": "An asset instance projection.",
          "wot:scenario": "http://example.com/scenario/AssetManagement",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "identity",
              "href": "./06-anchored-paths-and-device-identity.jsonld",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            }
          ],
          "links": [
            {
              "rel": "ua:Organizes",
              "href": "./10-group-process-data.jsonld",
              "uav:refName": "ProcessData",
              "type": "application/td+json"
            },
            {
              "rel": "ua:Organizes",
              "href": "./11-group-condition-data.jsonld",
              "uav:refName": "ConditionData",
              "type": "application/td+json"
            }
          ]
        }
        """;

        private const string AssetResolvedJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "ua": "http://opcfoundation.org/UA/",
              "tm": "https://www.w3.org/2019/wot/tm#"
            },
            "../opc-ua-wot-binding.context.jsonld"
          ],
          "@type": ["Thing"],
          "id": "urn:dev:opcua:asset:pump-01",
          "title": "Pump 01 asset",
          "description": "An asset instance projection.",
          "wot:scenario": "http://example.com/scenario/AssetManagement",
          "security": "q:p:nosec_sc",
          "links": [
            {
              "rel": "ua:Organizes",
              "href": "./10-group-process-data.jsonld",
              "uav:refName": "ProcessData",
              "type": "application/td+json"
            },
            {
              "rel": "ua:Organizes",
              "href": "./11-group-condition-data.jsonld",
              "uav:refName": "ConditionData",
              "type": "application/td+json"
            }
          ],
          "securityDefinitions": {
            "q:p:nosec_sc": { "scheme": "nosec" },
            "q:s:identity:opcua_channel_sc": {
              "scheme": "uav:channelsec",
              "uav:securityMode": "SignAndEncrypt",
              "uav:securityPolicy": "Aes256_Sha256_RsaPss"
            }
          },
          "properties": {
            "serialNumber": {
              "@type": "uav:variable",
              "title": "Serial Number",
              "uav:browseName": "di:SerialNumber",
              "uav:browsePath": "di:Identification/di:SerialNumber",
              "uav:browsePathAnchor": "nsu=http://example.com/demo/pump;s=Pump07",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=Pump07.SerialNumber",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"],
                  "security": ["q:s:identity:opcua_channel_sc"]
                }
              ],
              "wot:resolvedFrom": "./06-anchored-paths-and-device-identity.jsonld#/properties/serialNumber"
            },
            "manufacturer": {
              "@type": "uav:variable",
              "title": "Manufacturer",
              "uav:browseName": "di:Manufacturer",
              "uav:browsePath": "di:Identification/di:Manufacturer",
              "uav:browsePathAnchor": "nsu=http://example.com/demo/pump;s=Pump07",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=Pump07.Manufacturer",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"],
                  "security": ["q:s:identity:opcua_channel_sc"]
                }
              ],
              "wot:resolvedFrom": "./06-anchored-paths-and-device-identity.jsonld#/properties/manufacturer"
            },
            "manual": {
              "@type": "uav:variable",
              "title": "Device Manual",
              "uav:browseName": "di:DeviceManual",
              "uav:browsePath": "di:Identification/di:DeviceManual",
              "uav:browsePathAnchor": "nsu=http://example.com/demo/pump;s=Pump07",
              "type": "string",
              "readOnly": true,
              "forms": [
                {
                  "href": "opc.tcp://opcuademo.com:4840/?id=nsu=http://example.com/demo/pump;s=Pump07.DeviceManual",
                  "contentType": "application/octet-stream",
                  "op": ["readproperty"],
                  "security": ["q:s:identity:opcua_channel_sc"]
                }
              ],
              "wot:resolvedFrom": "./06-anchored-paths-and-device-identity.jsonld#/properties/manual"
            }
          }
        }
        """;

        private static readonly string[] s_mergeTypes =
            ["urn:merge:SourceClass", "http://opcfoundation.org/UA/WoT-Binding/variable", "urn:merge:AddedClass"];

        private const string MinimalPumpJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/" }
          ],
          "@type": "uav:object",
          "id": "urn:pump",
          "title": "Pump",
          "securityDefinitions": {
            "opcua_channel_sc": {
              "scheme": "uav:channelsec",
              "uav:securityMode": "SignAndEncrypt",
              "uav:securityPolicy": "Aes256_Sha256_RsaPss"
            }
          },
          "security": "opcua_channel_sc",
          "base": "opc.tcp://opcuademo.com:4840",
          "properties": {
            "pumpSpeed": {
              "@type": "uav:variable",
              "title": "Pump Speed",
              "uav:browseName": "pump:PumpSpeed",
              "type": "number",
              "forms": [
                {
                  "href": "/?id=nsu=urn:pump;s=PumpSpeed",
                  "op": ["readproperty"]
                }
              ]
            }
          }
        }
        """;

        private const string FirstWinsProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "tm": "https://www.w3.org/2019/wot/tm#" }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:view:firstwins",
          "title": "First wins",
          "wot:scenario": "http://example.com/scenario/FirstWins",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "pump",
              "href": "urn:pump",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            }
          ],
          "properties": {
            "pumpSpeed": {
              "wot:ref": "urn:pump#/properties/pumpSpeed",
              "title": "Enumerated wins"
            }
          }
        }
        """;

        private const string LocalAffordanceProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "tm": "https://www.w3.org/2019/wot/tm#" }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:view:local-affordances",
          "base": "https://projection.example/views/current.jsonld",
          "title": "Local affordances",
          "wot:scenario": "http://example.com/scenario/LocalAffordances",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "source",
              "href": "urn:local-source",
              "type": "application/td+json",
              "wot:selectAll": true
            }
          ],
          "properties": {
            "sourceValue": {
              "title": "Local definition",
              "type": "integer",
              "forms": [{ "href": "./local", "op": ["readproperty"] }]
            },
            "externalAlias": {
              "tm:ref": "urn:local-source#/schemaDefinitions/Shared",
              "title": "Ordinary reference",
              "type": "string",
              "forms": [{ "href": "https://projection.example/external", "op": ["readproperty"] }]
            }
          }
        }
        """;

        private const string LocalAffordanceSourceJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/" }
          ],
          "@type": "uav:object",
          "id": "urn:local-source",
          "title": "Source",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "schemaDefinitions": {
            "Shared": { "type": "string" }
          },
          "properties": {
            "sourceValue": {
              "@type": "uav:variable",
              "type": "number",
              "forms": [{ "href": "https://source.example/value", "op": ["readproperty"] }]
            }
          }
        }
        """;

        private const string TwoTypedPropertiesJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "ex": "http://example.com/ont/"
            }
          ],
          "@type": "uav:object",
          "id": "urn:sensors",
          "title": "Sensors",
          "security": "nosec_sc",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "properties": {
            "sensor": {
              "@type": ["uav:variable", "ex:Sensor"],
              "title": "Sensor",
              "type": "number",
              "forms": [{ "href": "urn:x", "op": ["readproperty"] }]
            },
            "plain": {
              "@type": ["uav:variable"],
              "title": "Plain",
              "type": "number",
              "forms": [{ "href": "urn:y", "op": ["readproperty"] }]
            }
          }
        }
        """;

        private const string TypeTokenProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "ex": "http://example.com/ont/",
              "tm": "https://www.w3.org/2019/wot/tm#"
            }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:view:typed",
          "title": "Typed",
          "wot:scenario": "http://example.com/scenario/Typed",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "sensors",
              "href": "urn:sensors",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:select": [
                { "@type": ["uav:variable", "ex:Sensor"] }
              ]
            }
          ]
        }
        """;

        private const string ProjectionRoutedJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "tm": "https://www.w3.org/2019/wot/tm#" }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:view:projrouted",
          "title": "Projection routed",
          "wot:scenario": "http://example.com/scenario/ProjectionRouted",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "pump",
              "href": "urn:pump",
              "type": "application/td+json",
              "wot:routing": "projection"
            }
          ],
          "properties": {
            "speed": {
              "wot:ref": "urn:pump#/properties/pumpSpeed",
              "title": "Gateway speed",
              "forms": [
                { "href": "https://gateway.example/pump/speed", "op": ["readproperty"] }
              ]
            }
          }
        }
        """;

        private const string ReceiverSourceJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/" }
          ],
          "@type": ["Thing", "uav:object"],
          "uav:id": "nsu=urn:source;s=Owner",
          "base": "opc.tcp://source.example:4840",
          "actions": {
            "run": {
              "forms": [{
                "href": "opc.tcp://source.example:4840",
                "uav:id": "nsu=urn:source;s=Run",
                "op": ["invokeaction"]
              }]
            }
          }
        }
        """;

        private const string ReceiverProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            {
              "uav": "http://opcfoundation.org/UA/WoT-Binding/",
              "tm": "https://www.w3.org/2019/wot/tm#"
            }
          ],
          "@type": ["Thing", "wot:projection"],
          "uav:id": "nsu=urn:projection;s=View",
          "title": "Source Call receiver projection",
          "wot:scenario": "urn:scenario:CallReceiver",
          "wot:projects": [{
            "wot:sourceName": "source",
            "href": "urn:receiver-source",
            "type": "application/td+json",
            "wot:routing": "source",
            "wot:select": [{ "wot:affordanceKind": "action" }]
          }]
        }
        """;

        private const string NoSecurityPumpJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/" }
          ],
          "@type": "uav:object",
          "id": "urn:pump",
          "title": "Pump",
          "base": "opc.tcp://opcuademo.com:4840",
          "properties": {
            "pumpSpeed": {
              "@type": "uav:variable",
              "title": "Pump Speed",
              "type": "number",
              "forms": [
                { "href": "/?id=nsu=urn:pump;s=PumpSpeed", "op": ["readproperty"] }
              ]
            }
          }
        }
        """;

        private const string NoSecurityProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "tm": "https://www.w3.org/2019/wot/tm#" }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:view:nosec",
          "title": "No security",
          "wot:scenario": "http://example.com/scenario/NoSecurity",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "pump",
              "href": "urn:pump",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            }
          ]
        }
        """;

        private const string NoBasePumpJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/" }
          ],
          "@type": "uav:object",
          "id": "urn:pump",
          "title": "Pump",
          "security": "nosec_sc",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "properties": {
            "pumpSpeed": {
              "@type": "uav:variable",
              "title": "Pump Speed",
              "type": "number",
              "forms": [
                { "href": "/read/pumpSpeed", "op": ["readproperty"] }
              ]
            }
          }
        }
        """;

        private const string NoBaseProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "tm": "https://www.w3.org/2019/wot/tm#" }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:view:nobase",
          "title": "No base",
          "wot:scenario": "http://example.com/scenario/NoBase",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "pump",
              "href": "https://things.example/pump.td.jsonld",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            }
          ]
        }
        """;

        private const string TwoSourceProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "tm": "https://www.w3.org/2019/wot/tm#" }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:view:twosource",
          "title": "Two source",
          "wot:scenario": "http://example.com/scenario/TwoSource",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "a",
              "href": "urn:a",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            },
            {
              "wot:sourceName": "b",
              "href": "urn:b",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            }
          ]
        }
        """;

        private const string SelfProjectionJson = /*lang=json,strict*/ """
        {
          "@context": [
            "https://www.w3.org/2022/wot/td/v1.1",
            { "uav": "http://opcfoundation.org/UA/WoT-Binding/", "tm": "https://www.w3.org/2019/wot/tm#" }
          ],
          "@type": ["Thing", "wot:projection"],
          "id": "urn:self",
          "title": "Self",
          "wot:scenario": "http://example.com/scenario/Loop",
          "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
          "security": "nosec_sc",
          "wot:projects": [
            {
              "wot:sourceName": "self",
              "href": "urn:self",
              "type": "application/td+json",
              "wot:routing": "source",
              "wot:selectAll": true
            }
          ]
        }
        """;

        [Test]
        public async Task RejectsMissingRootRoleBeforeResolvingSourcesAsync()
        {
            JsonObject root = (JsonObject)JsonNode.Parse(SelfProjectionJson)!;
            root["@type"] = new JsonArray("wot:projection");
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(root.ToJsonString()));
            var source = new Moq.Mock<IWotThingResolver>(Moq.MockBehavior.Strict);
            var resolver = new WotProjectionResolver(source.Object);

            WotConversionResult<WotDocument> result =
                await resolver.ResolveAsync(document).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.Success, Is.False);
                Assert.That(result.Value, Is.Null);
                Assert.That(result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.ProjectionManifestInvalid &&
                    diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True,
                    string.Join("; ", result.Diagnostics));
            });
            source.VerifyNoOtherCalls();
        }

        [Test]
        public async Task ResolvesCurrentWorkedExampleWithStrictDefaultsAsync()
        {
            var source = new MapResolver(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["./01-opcua-td-pump.jsonld"] = PumpSourceJson,
                ["./06-anchored-paths-and-device-identity.jsonld"] = IdentitySourceJson
            });
            var resolver = new WotProjectionResolver(source);
            string projection = PreparePredictiveProjection();
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(projection));

            WotConversionResult<WotDocument> result =
                await resolver.ResolveAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            using WotDocument view = result.Value!;
            Assert.That(WotProjection.IsProjection(view), Is.False);
            AssertResolvedExample(PredictiveResolvedJson, projection, view,
                ("q:s:pump:", "./01-opcua-td-pump.jsonld", PumpSourceJson),
                ("q:s:identity:", "./06-anchored-paths-and-device-identity.jsonld", IdentitySourceJson));
        }
    }
}
