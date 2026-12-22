// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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
                        ["uav:resolvedFrom"] = scenario == "foreignOrigin" ? "https://other.invalid/td#" + pointer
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
                ["uav:sourceName"] = "sensor",
                ["href"] = location,
                ["type"] = "application/td+json",
                ["uav:sourceDigest"] = scenario == "wrongManifestPin" ? "sha-256:" + new string('0', 64) : pinned,
                ["uav:minVersion"] = scenario == "semver" ? "1.2.0" : "6"
            };
            if (requiredLine is not null)
            {
                entry["uav:compatibilityLine"] = requiredLine;
            }
            var plan = new JsonObject
            {
                ["@context"] = Context(),
                ["@type"] = new JsonArray("Thing", "uav:projection"),
                ["title"] = "Captured view",
                ["base"] = "https://host.invalid/views/",
                ["security"] = "anonymous",
                ["securityDefinitions"] = Security(),
                ["uav:scenario"] = "urn:fixture:direct",
                ["uav:projects"] = new JsonArray(entry),
                ["properties"] = new JsonObject
                {
                    ["snapshot"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["readOnly"] = true,
                        ["uav:sourceName"] = "sensor",
                        ["required"] = new JsonArray("state"),
                        ["properties"] = new JsonObject
                        {
                            ["state"] = new JsonObject
                            {
                                ["type"] = scenario == "wrongType" ? "boolean" : "string",
                                ["uav:sourceProperty"] = "/properties/reading"
                            }
                        },
                        ["forms"] = new JsonArray(new JsonObject
                        {
                            ["href"] = scenario == "escapedHostForm" ? "../read" : "snapshot",
                            ["op"] = "readproperty",
                            ["contentType"] = "application/json"
                        })
                    }
                }
            };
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
            Assert.That(resolved.RootElement.TryGetProperty("uav:projects", out _), Is.False);
            Assert.That(resolved.TypeTokens, Does.Not.Contain("uav:projection"));
            JsonElement snapshot = resolved.Properties["snapshot"];
            JsonElement member = snapshot.GetProperty("properties").GetProperty("state");
            Assert.That(member.TryGetProperty("uav:sourceProperty", out _), Is.False);
            Assert.That(member.GetProperty("uav:resolvedFrom").GetString(), Is.EqualTo(location + "#" + pointer));
            Assert.That(snapshot.GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo("https://host.invalid/views/snapshot"));
            JsonElement link = resolved.Links.Single();
            Assert.That(link.GetProperty("rel").GetString(), Is.EqualTo("uav:resolvedSource"));
            Assert.That(link.GetProperty("href").GetString(), Is.EqualTo(location));
            Assert.That(link.GetProperty("uav:sourceDigest").GetString(), Is.EqualTo(pinned));
        }

        private static JsonArray Context()
        {
            return new JsonArray(WotVocabulary.WotContext,
                new JsonObject { ["uav"] = WotVocabulary.VocabularyNamespace });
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
    }
}
