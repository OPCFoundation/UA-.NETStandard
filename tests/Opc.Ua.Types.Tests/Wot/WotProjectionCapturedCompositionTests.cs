// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Verifies document-only bindings from authenticated exact captures.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotProjectionCapturedCompositionTests
    {
        /// <summary>
        /// Recovers the admitted capture boundary without consulting source or Form providers.
        /// </summary>
        [TestCase("incremental")]
        [TestCase("semver")]
        [TestCase("changedBytes")]
        [TestCase("wrongManifestPin")]
        [TestCase("foreignOrigin")]
        [TestCase("wrongType")]
        [TestCase("escapedHostForm")]
        [TestCase("ordinary")]
        public async Task CapturedDirectBindingRequiresExactAuthorizedScalarEvidence(string scenario)
        {
            const string location = "https://capture.invalid/td/sensor.json";
            const string identity = "urn:fixture:sensor";
            const string line = "urn:fixture:incremental";
            const string pointer = "/properties/original~1reading~0%25";
            string version = scenario == "semver" ? "1.5.0" : "7";
            var source = new JsonObject
            {
                ["@context"] = Context(),
                ["@type"] = "Thing",
                ["id"] = identity,
                ["title"] = "Sensor",
                ["security"] = "anonymous",
                ["securityDefinitions"] = Security(),
                ["version"] = new JsonObject { ["instance"] = version },
                ["properties"] = new JsonObject
                {
                    ["reading"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["const"] = "OK",
                        ["wot:resolvedFrom"] = scenario == "foreignOrigin" ? "https://other.invalid/td#" + pointer
                            : "#" + pointer
                    },
                    ["original/reading~%"] = new JsonObject { ["type"] = "string", ["const"] = "OK" }
                }
            };
            byte[] original = Encoding.UTF8.GetBytes(source.ToJsonString() + "\t");
            byte[] hash = Hash(original);
            string pinned = "sha-256:" + ByteString.From(hash.AsSpan()).ToHexString().ToLowerInvariant();
            WotSourceVersionProfile profile = scenario == "semver"
                ? WotSourceVersionProfile.SemVer : WotSourceVersionProfile.Incremental;
            string? requiredLine = scenario == "semver" ? null : line;
            var pin = new WotCapturedThingPin(identity + ":authority", identity, version, profile, requiredLine,
                ByteString.From(hash.AsSpan()));
            byte[] supplied = original.ToArray();
            if (scenario == "changedBytes")
            {
                supplied[^1] = (byte)' ';
            }
            var capture = new WotCapturedProjectionSource(
                location, pin, pin, WotResolverResult.FromBytes(supplied, "application/td+json"));
            var entry = new JsonObject
            {
                ["wot:sourceName"] = "sensor",
                ["href"] = location,
                ["type"] = "application/td+json",
                ["wot:sourceDigest"] = scenario == "wrongManifestPin" ? "sha-256:" + new string('0', 64) : pinned,
                ["wot:minVersion"] = scenario == "semver" ? "1.2.0" : "6"
            };
            if (requiredLine is not null)
            {
                entry["wot:compatibilityLine"] = requiredLine;
            }
            JsonObject plan = DirectPlan(entry);
            if (scenario == "wrongType")
            {
                plan["properties"]!["snapshot"]!["properties"]!["state"]!["type"] = "boolean";
            }
            if (scenario == "escapedHostForm")
            {
                plan["properties"]!["snapshot"]!["forms"]![0]!["href"] = "../read";
            }
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(plan.ToJsonString()));
            var sources = new Mock<IWotThingResolver>(MockBehavior.Strict);
            var forms = new Mock<IWotProjectionFormProvider>(MockBehavior.Strict);
            var resolver = new WotProjectionResolver(sources.Object,
                new WotNodeSetConverterOptions { ProjectionFormProvider = forms.Object });

            WotConversionResult<WotDocument> result = scenario == "ordinary"
                ? await resolver.ResolveAsync(document).ConfigureAwait(false)
                : await resolver.ResolveCapturedCompositionAsync(document, ArrayOf.Wrapped(capture))
                    .ConfigureAwait(false);
            using WotDocument? view = result.Value;
            sources.VerifyNoOtherCalls();
            forms.VerifyNoOtherCalls();

            if (scenario is not ("incremental" or "semver"))
            {
                Assert.That(result.Success, Is.False);
                Assert.That(view, Is.Null);
                WotDiagnostic diagnostic = result.Diagnostics.Single();
                Assert.That(diagnostic.Code, Is.EqualTo(scenario switch
                {
                    "changedBytes" => WotDiagnosticCode.DigestMismatch,
                    "wrongManifestPin" => WotDiagnosticCode.ProjectionDigestMismatch,
                    "foreignOrigin" => WotDiagnosticCode.ProjectionSourceUnresolved,
                    _ => WotDiagnosticCode.UnsupportedSchema
                }));
                if (scenario is "changedBytes" or "wrongManifestPin" or "foreignOrigin")
                {
                    Assert.That(diagnostic.Location?.Reference, Is.EqualTo(location));
                }
                else if (scenario == "ordinary")
                {
                    Assert.That(diagnostic.Location?.Reference, Is.EqualTo("/properties/snapshot/properties/state"));
                }
                return;
            }

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            WotDocument resolved = view.Required();
            Assert.That(resolved.RootElement.TryGetProperty("wot:projects", out _), Is.False);
            Assert.That(resolved.TypeTokens, Does.Not.Contain("wot:projection"));
            JsonElement snapshot = resolved.Properties["snapshot"];
            JsonElement member = snapshot.GetProperty("properties").GetProperty("state");
            Assert.That(member.TryGetProperty("wot:sourceProperty", out _), Is.False);
            Assert.That(member.GetProperty("wot:resolvedFrom").GetString(), Is.EqualTo(location + "#" + pointer));
            Assert.That(snapshot.GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo("https://host.invalid/views/snapshot"));
            JsonElement link = resolved.Links.Single();
            Assert.That(link.GetProperty("rel").GetString(), Is.EqualTo("wot:resolvedSource"));
            Assert.That(link.GetProperty("href").GetString(), Is.EqualTo(location));
            Assert.That(link.GetProperty("wot:sourceDigest").GetString(), Is.EqualTo(pinned));
        }

        /// <summary>
        /// Verifies the selected nested closure independently of the outer member subset and live providers.
        /// </summary>
        [TestCase("verified", null)]
        [TestCase("selectedCycle", WotDiagnosticCode.ProjectionCycle)]
        [TestCase("limitedDepth", WotDiagnosticCode.ResolverDepthExceeded)]
        [TestCase("staleUnbound", WotDiagnosticCode.DigestMismatch)]
        [TestCase("missingRetained", WotDiagnosticCode.ProjectionSourceUnresolved)]
        [TestCase("unauthorizedRetained", WotDiagnosticCode.ResolverNotFound)]
        [TestCase("staleRetained", WotDiagnosticCode.DigestMismatch)]
        [TestCase("wrongRetainedPin", WotDiagnosticCode.ProjectionDigestMismatch)]
        [TestCase("wrongRetainedRevision", WotDiagnosticCode.ResolverNotFound)]
        public async Task CapturedNestedBindingVerifiesOriginalRetainedClosure(
            string scenario, WotDiagnosticCode? expected)
        {
            const string nestedUri = "https://capture.invalid/plans/selected.json";
            const string leafUri = "https://capture.invalid/catalog/leaf.json";
            const string otherUri = "https://capture.invalid/catalog/other.json";
            const string retainedUri = "https://capture.invalid/archive/revision.json";
            const string dormantUri = "https://capture.invalid/plans/dormant.json";
            const string unusedUri = "https://capture.invalid/catalog/unused.json";
            const string pointer = "/properties/original~1reading~0%25";

            var captures = new List<WotCapturedProjectionSource>();
            JsonObject retained = ScalarThing("urn:fixture:retained", reading: "Archive");
            WotCapturedProjectionSource replay = Capture(
                retainedUri, retained, out string replayDigest, scenario != "unauthorizedRetained",
                scenario == "staleRetained", scenario == "wrongRetainedRevision");
            if (scenario != "missingRetained")
            {
                captures.Add(replay);
            }
            JsonObject leaf = ScalarThing("urn:fixture:nested-leaf");
            leaf["base"] = "https://not-the-document-base.invalid/live/";
            leaf["properties"]!["reading"]!["wot:resolvedFrom"] = "#" + pointer;
            leaf["properties"]!["original/reading~%"] = leaf["properties"]!["reading"]!.DeepClone();
            leaf["properties"]!["original/reading~%"]!.AsObject().Remove("wot:resolvedFrom");
            leaf["links"] = new JsonArray(new JsonObject
            {
                ["rel"] = "wot:resolvedSource",
                ["href"] = "../archive/./revision.json",
                ["wot:sourceDigest"] = scenario == "wrongRetainedPin"
                    ? "sha-256:" + new string('0', 64) : replayDigest
            });
            captures.Add(Capture(leafUri, leaf, out string leafDigest));

            JsonObject other = ScalarThing("urn:fixture:trimmed", reading: "Trimmed");
            captures.Add(Capture(otherUri, other, out string otherDigest, stale: scenario == "staleUnbound"));
            JsonObject unused = ScalarThing("urn:fixture:unused");
            unused["links"] = new JsonArray(new JsonObject
            {
                ["rel"] = "wot:resolvedSource",
                ["href"] = "./unavailable.json",
                ["wot:sourceDigest"] = replayDigest
            });
            captures.Add(Capture(unusedUri, unused, out string unusedDigest));
            const string cycleHref = "./selected.json";
            bool cycle = scenario == "selectedCycle";
            string selectedHref = cycle ? cycleHref : "../catalog/leaf.json";
            JsonObject nested = ScalarThing("urn:fixture:nested");
            nested["@type"] = new JsonArray("Thing", "wot:projection");
            nested["wot:scenario"] = "urn:fixture:nested";
            nested["wot:projects"] = new JsonArray(
                Manifest("leaf", selectedHref, leafDigest),
                Manifest("other", "../catalog/other.json", otherDigest),
                Manifest("unusedSelf", cycleHref, null),
                Manifest("unused", "../catalog/unused.json", unusedDigest));
            if (cycle)
            {
                ((JsonArray)nested["wot:projects"]!).RemoveAt(2);
                captures.RemoveAt(captures.FindIndex(capture => capture.Location == leafUri));
            }
            nested["properties"] = new JsonObject
            {
                ["reading"] = new JsonObject { ["wot:ref"] = selectedHref + "#/properties/reading" },
                ["trimmed"] = new JsonObject { ["wot:ref"] = "../catalog/other.json#/properties/reading" }
            };
            captures.Add(Capture(nestedUri, nested, out string nestedDigest));

            var dormant = (JsonObject)nested.DeepClone();
            dormant["id"] = "urn:fixture:dormant";
            dormant["wot:projects"] = new JsonArray(Manifest("cycle", "./dormant.json", null));
            dormant["properties"] = new JsonObject
            {
                ["reading"] = new JsonObject { ["wot:ref"] = "./dormant.json#/properties/reading" }
            };
            captures.Add(Capture(dormantUri, dormant, out string dormantDigest));
            JsonObject plan = DirectPlan(Manifest("sensor", nestedUri, nestedDigest));
            ((JsonArray)plan["wot:projects"]!).Add(Manifest("unused", dormantUri, dormantDigest));
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(plan.ToJsonString()));
            var sources = new Mock<IWotThingResolver>(MockBehavior.Strict);
            var forms = new Mock<IWotProjectionFormProvider>(MockBehavior.Strict);
            var resolver = new WotProjectionResolver(sources.Object,
                new WotNodeSetConverterOptions
                {
                    ProjectionFormProvider = forms.Object,
                    MaxResolverDepth = scenario == "limitedDepth" ? 1 : 16
                });

            WotConversionResult<WotDocument> result = await resolver
                .ResolveCapturedCompositionAsync(document, captures.ToArrayOf()).ConfigureAwait(false);
            using WotDocument? view = result.Value;
            sources.VerifyNoOtherCalls();
            forms.VerifyNoOtherCalls();

            if (expected is WotDiagnosticCode code)
            {
                Assert.That(result.Success, Is.False);
                Assert.That(view, Is.Null);
                WotDiagnostic diagnostic = result.Diagnostics.Single();
                Assert.That(diagnostic.Code, Is.EqualTo(code), diagnostic.ToString());
                Assert.That(diagnostic.Location?.Reference, Is.EqualTo(scenario switch
                {
                    "selectedCycle" or "limitedDepth" => nestedUri,
                    "staleUnbound" => otherUri,
                    _ => retainedUri
                }));
                return;
            }
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            WotDocument resolved = view.Required();
            JsonElement fields = resolved.Properties["snapshot"].GetProperty("properties");
            JsonProperty member = fields.EnumerateObject().Single();
            Assert.That(member.Name, Is.EqualTo("state"));
            Assert.That(member.Value.GetProperty("wot:resolvedFrom").GetString(), Is.EqualTo(leafUri + "#" + pointer));
            Assert.That(resolved.Links.Select(link =>
                (link.GetProperty("rel").GetString(), link.GetProperty("href").GetString(),
                    link.GetProperty("wot:sourceDigest").GetString())), Is.EquivalentTo(new[]
                {
                    ("wot:resolvedSource", nestedUri, nestedDigest),
                    ("wot:resolvedSource", leafUri, leafDigest),
                    ("wot:resolvedSource", otherUri, otherDigest),
                    ("wot:resolvedSource", retainedUri, replayDigest)
                }));
        }

        private static JsonObject DirectPlan(JsonObject entry)
        {
            return new JsonObject
            {
                ["@context"] = Context(),
                ["@type"] = new JsonArray("Thing", "wot:projection"),
                ["title"] = "Captured view",
                ["base"] = "https://host.invalid/views/",
                ["security"] = "anonymous",
                ["securityDefinitions"] = Security(),
                ["wot:scenario"] = "urn:fixture:direct",
                ["wot:projects"] = new JsonArray(entry),
                ["properties"] = new JsonObject
                {
                    ["snapshot"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["readOnly"] = true,
                        ["wot:sourceName"] = "sensor",
                        ["required"] = new JsonArray("state"),
                        ["properties"] = new JsonObject
                        {
                            ["state"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["wot:sourceProperty"] = "/properties/reading"
                            }
                        },
                        ["forms"] = new JsonArray(new JsonObject
                        {
                            ["href"] = "snapshot",
                            ["op"] = "readproperty",
                            ["contentType"] = "application/json"
                        })
                    }
                }
            };
        }

        private static JsonObject ScalarThing(string id, string reading = "OK")
        {
            return new JsonObject
            {
                ["@context"] = Context(),
                ["@type"] = "Thing",
                ["id"] = id,
                ["title"] = "Captured sensor",
                ["version"] = new JsonObject { ["instance"] = "7" },
                ["security"] = "anonymous",
                ["securityDefinitions"] = Security(),
                ["properties"] = new JsonObject
                {
                    ["reading"] = new JsonObject { ["type"] = "string", ["const"] = reading }
                }
            };
        }

        private static JsonObject Manifest(string alias, string href, string? digest)
        {
            var entry = new JsonObject
            {
                ["wot:sourceName"] = alias,
                ["href"] = href,
                ["type"] = "application/td+json",
                ["wot:compatibilityLine"] = CaptureLine
            };
            if (digest is not null)
            {
                entry["wot:sourceDigest"] = digest;
            }
            return entry;
        }

        private static WotCapturedProjectionSource Capture(
            string uri, JsonObject source, out string digest, bool authorizeReplay = false, bool stale = false,
            bool differentRevision = false)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(source.ToJsonString() + "\t");
            var hash = ByteString.From(Hash(bytes).AsSpan());
            digest = "sha-256:" + hash.ToHexString().ToLowerInvariant();
            string id = source["id"]!.GetValue<string>();
            var pin = new WotCapturedThingPin(id + ":authority", id, "7", WotSourceVersionProfile.Incremental,
                CaptureLine, hash);
            var supplied = new WotCapturedThingPin(id + ":authority", id, differentRevision ? "8" : "7",
                WotSourceVersionProfile.Incremental, CaptureLine, hash);
            if (stale)
            {
                bytes[^1] = (byte)' ';
            }
            return new WotCapturedProjectionSource(
                uri, pin, supplied, WotResolverResult.FromBytes(bytes, "application/td+json"))
            {
                AuthorizeRetainedPinVerification = authorizeReplay
            };
        }

        private static JsonArray Context()
        {
            return new JsonArray(WotVocabulary.WotContext,
                new JsonObject { ["wot"] = WotVocabulary.CommonNamespace });
        }

        private static JsonObject Security()
        {
            return new JsonObject { ["anonymous"] = new JsonObject { ["scheme"] = "nosec" } };
        }

        private static byte[] Hash(byte[] bytes)
        {
#if NET9_0_OR_GREATER
            return SHA256.HashData(bytes);
#else
            using SHA256 algorithm = SHA256.Create();
            return algorithm.ComputeHash(bytes);
#endif
        }

        private const string CaptureLine = "urn:fixture:incremental";
    }
}
