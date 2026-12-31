// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.SpecTraceability;
using Opc.Ua.Wot;
using static Opc.Ua.Wot.WotDeclarationCorrespondence;

namespace Opc.Ua.WotCon.Tests.Materialization
{
    /// <summary>
    /// Exercises the available managed consumers of the shared WoT and OpenUSD Binding corpus.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class WotMetaverseBoundaryContractTests
    {
        /// <summary>
        /// Selects the frozen editions explicitly and keeps newer managed vectors out of Binding.
        /// </summary>
        [Test]
        public void CorpusKeepsEditionTuplesSeparate()
        {
            JsonElement current = Edition(k_current);
            JsonElement binding = Edition(k_binding);
            Assert.That(Text(current, "wotCommit"), Is.EqualTo("6d9d1af97816c60a9ddd0030afd70af4b8b42d20"));
            Assert.That(Text(binding, "wotCommit"), Is.EqualTo("7c84d94d49b3fad11312734158e63504dab38e4f"));
            JsonElement currentCe = current.GetProperty("cloudEvents");
            JsonElement bindingCe = binding.GetProperty("cloudEvents");
            foreach (string extension in new[] { "descriptor", "opcua", "wot" })
            {
                Assert.That(Text(bindingCe.GetProperty(extension), "commit"),
                    Is.EqualTo("6ac67d40c38e63621d32f29c9f1a0d69c2d583da"));
                Assert.That(Text(currentCe.GetProperty(extension), "sha256"),
                    Is.Not.EqualTo(Text(bindingCe.GetProperty(extension), "sha256")));
            }
            Assert.That(current.TryGetProperty("managed", out _), Is.True);
            Assert.That(binding.TryGetProperty("managed", out _), Is.False);
        }

        /// <summary>
        /// Rejects requests that cannot name the exact corpus and edition.
        /// </summary>
        [Test]
        public void CorpusRejectsUnknownRevisionHashAndEdition()
        {
            Assert.That(() => WotSpecVectors.MetaverseBoundaryEdition(k_revision, new string('0', 64), k_current),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("SHA-256 mismatch"));
            Assert.That(() => WotSpecVectors.MetaverseBoundaryEdition("2.0.0", k_sha256, k_current),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("revision '2.0.0'"));
            Assert.That(() => Edition("wot-current/openusd-binding-normative"),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("edition"));
        }

        /// <summary>
        /// Checks the exact captured tuple and terminal outcomes against the frozen vectors.
        /// </summary>
        [TestCaseSource(nameof(CapturedCases))]
        public void CapturedSourceUsesExactPin(JsonElement vector)
        {
            JsonElement capture = Managed("capture");
            WotCapturedThingPin? captured = Pin(capture, vector.GetProperty("captured").GetString());
            WotCapturedThingPin? supplied = Pin(capture, vector.GetProperty("supplied").GetString());
            byte[] original = Received(capture);
            string contentType = Text(capture, "contentType");
            byte[] acquired = vector.TryGetProperty("append", out JsonElement append)
                ? Encoding.UTF8.GetBytes(Text(capture, "received") + append.GetString()) : original;
            WotConversionResult<WotResolverResult> result = AdmitCapture(
                captured, supplied, WotResolverResult.FromBytes(acquired, contentType),
                OptionalText(vector, "requiredLine"), OptionalText(vector, "floor"));

            if (vector.TryGetProperty("code", out JsonElement code))
            {
                AssertTerminal(result, ParseEnum<WotDiagnosticCode>(code.GetString()!), Text(vector, "token") + ":");
                return;
            }
            AssertOriginal(result, original, contentType);
        }

        /// <summary>
        /// Raw replay verifies bytes but does not waive the captured revision's line or floor.
        /// </summary>
        [TestCase("incremental", "71", null)]
        [TestCase("incremental", "72", "unsatisfied")]
        [TestCase("higher", "72", null)]
        [TestCase("noLine", "71", "closure-incomplete")]
        [TestCase("semver", "3.3.0", null)]
        [TestCase("otherMajor", "3.3.0", "unsatisfied")]
        public void RawReplayDoesNotWaiveCapturedCompatibility(string pinKey, string floor, string? failureToken)
        {
            JsonElement capture = Managed("capture");
            WotCapturedThingPin exact = Pin(capture, pinKey)!;
            byte[] original = Received(capture);
            string contentType = Text(capture, "contentType");
            WotConversionResult<WotResolverResult> replay = WotResolverResult.AdmitRawExactReplay(
                RawPin(exact), RawPin(exact), WotResolverResult.FromBytes(original, contentType), authorized: true);
            AssertOriginal(replay, original, contentType);

            string? line = exact.Profile == WotSourceVersionProfile.Incremental
                ? Pin(capture, "incremental")!.CompatibilityLine : null;
            WotConversionResult<WotResolverResult> composition =
                AdmitCapture(exact, exact, replay.Value!, line, floor);
            if (failureToken is null)
            {
                AssertOriginal(composition, original, contentType);
                return;
            }
            AssertTerminal(composition, failureToken == "closure-incomplete"
                ? WotDiagnosticCode.ResolverNotFound : WotDiagnosticCode.ValidationError, failureToken + ":");
        }

        /// <summary>
        /// Raw replay rejects a newer revision with the same digest and a changed representation of the retained one.
        /// </summary>
        [Test]
        public void RawReplayRejectsAReplacementAndChangedBytes()
        {
            JsonElement capture = Managed("capture");
            WotRawReplayPin retained = RawPin(Pin(capture, "incremental")!);
            WotRawReplayPin newer = RawPin(Pin(capture, "higher")!);
            var acquired = WotResolverResult.FromBytes(Received(capture), Text(capture, "contentType"));

            AssertTerminal(WotResolverResult.AdmitRawExactReplay(retained, newer, acquired, authorized: true),
                WotDiagnosticCode.ResolverNotFound, "Raw exact replay could not verify an authorized source revision");
            AssertTerminal(WotResolverResult.AdmitRawExactReplay(retained, retained,
                    WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(Text(capture, "received") + "\n")),
                    authorized: true),
                WotDiagnosticCode.DigestMismatch, "pin-mismatch:");
        }

        /// <summary>
        /// Verifies the pinned declaration of the actual admitted occurrence, not a same-typed sibling.
        /// </summary>
        [Test]
        public void AdmittedSourceVerifiesOnlyItsAuthorizedDeclaration()
        {
            JsonElement capture = Managed("capture");
            JsonElement mapping = Managed("mapping");
            WotCapturedThingPin pin = Pin(capture, "incremental")!;
            var location = new Uri(Text(capture, "thingId"));
            string pointer = Text(mapping, "occurrencePointer");
            string declaration = Text(mapping, "declarationPointer");
            var sourcePin = new DocumentPin(location, Text(capture, "sha256"));
            var parentPin = new DocumentPin(new Uri(Text(mapping, "parentUri")), Text(mapping, "parentSha256"));
            var authority = new ParentAuthority(
                sourcePin, pointer, parentPin,
                ByteString.From(Encoding.UTF8.GetBytes(Text(mapping, "parentReceived"))), [declaration]);
            WotConversionResult<WotResolverResult> admitted = AdmitCapture(pin, pin,
                WotResolverResult.FromBytes(Received(capture)), pin.CompatibilityLine, pin.VersionId);
            Assert.That(admitted.Success, Is.True, string.Join("; ", admitted.Diagnostics));

            using var document = WotDocument.Parse(admitted.Value!.Content);
            WotConversionResult<Fact> verified = VerifyDirectAffordance(document, location, pointer, authority);
            Assert.That(verified.Success, Is.True, string.Join("; ", verified.Diagnostics));
            Fact fact = verified.Value!;
            Assert.That(fact.State, Is.EqualTo(Assertion.Represented));
            Assert.That(fact.Occurrence, Is.EqualTo(sourcePin));
            Assert.That(fact.Parent, Is.EqualTo(parentPin));
            Assert.That(fact.OccurrencePointer, Is.EqualTo(pointer));
            Assert.That(fact.DeclarationPointers.ToArray(), Is.EqualTo(new[] { declaration }));

            ParentAuthority differentAssignment = authority with
            {
                ApplicableDeclarationPointers = [Text(mapping, "unrelatedPointer")]
            };
            WotConversionResult<Fact> rejected = VerifyDirectAffordance(
                document, location, pointer, differentAssignment);
            Assert.That(rejected.Success, Is.False);
            Assert.That(rejected.Value, Is.Null);
            Assert.That(rejected.Diagnostics, Has.Count.EqualTo(1));
            Assert.That(rejected.Diagnostics[0].Code, Is.EqualTo(WotDiagnosticCode.ValidationError));
            Assert.That(rejected.Diagnostics[0].Location?.JsonPointer,
                Is.EqualTo(pointer + "/uav:instanceOfDeclaration"));
        }

        /// <summary>
        /// Captures the annotated native type in its owning scope and rejects a detached schema.
        /// </summary>
        [Test]
        public void SourceSchemaUsesItsOwnTypedAnnotations()
        {
            JsonElement mapping = Managed("mapping");
            using var document = WotDocument.Parse(Received(Managed("capture")));
            JsonElement property = document.Properties[Text(mapping, "affordance")];
            WotPayloadSchema schema = WotNodeSetConverter.CapturePayloadSchema(
                document, WotAffordanceKind.Property, property);
            Assert.That(schema.Diagnostics, Is.Empty);
            Assert.That(schema.TryGetTypeBinding(string.Empty, out WotPayloadTypeBinding? type), Is.True);
            var dataTypeId = new ExpandedNodeId(mapping.GetProperty("dataTypeId").GetUInt32());
            BuiltInType builtInType = ParseEnum<BuiltInType>(Text(mapping, "builtInType"));
            Assert.That(type!.DataTypeId, Is.EqualTo(dataTypeId));
            var expected = TypeInfo.Create(builtInType, mapping.GetProperty("valueRank").GetInt32());
            Assert.That(type.TypeInfo, Is.EqualTo(expected));
            Assert.That(type.ResolvedBrowseName, Is.EqualTo(Text(mapping, "expandedBrowseName")));
            Assert.That(() => WotNodeSetConverter.CapturePayloadSchema(
                    document, WotAffordanceKind.Property, property.Clone()),
                Throws.ArgumentException.With.Property("ParamName").EqualTo("affordance"));
        }

        /// <summary>
        /// A current plan checks the frozen source's exact pin without accepting obsolete provenance.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ImportedProjectionRequiresExactBytesAndRetainsOrigin(bool changedBytes)
        {
            JsonElement capture = Managed("capture");
            JsonElement vector = Managed("importedProjection");
            string sourceHref = Text(capture, "thingId");
            string received = Text(capture, "received");
            string representation = changedBytes ? received + Text(vector, "transformedSourceSuffix") : received;
            var source = WotResolverResult.FromBytes(
                Encoding.UTF8.GetBytes(representation), Text(capture, "contentType"));
            var sources = new Mock<IWotThingResolver>(MockBehavior.Strict);
            sources.Setup(r => r.ResolveThingAsync(
                sourceHref, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(source);
            using var retired = WotDocument.Parse(Received(vector));
            Assert.That(WotProjection.IsProjection(retired), Is.False);
            string pointer = Text(Managed("mapping"), "occurrencePointer");
            string currentPlan = $$$"""
                {
                  "@type":["Thing","wot:projection"],"wot:scenario":"urn:fixture:valve",
                  "wot:projects":[{
                    "wot:sourceName":"{{{Text(vector, "sourceName")}}}","href":"{{{sourceHref}}}",
                    "type":"application/td+json","wot:sourceDigest":"sha-256:{{{Text(capture, "sha256")}}}"
                  }],
                  "properties":{
                    "{{{Text(vector, "importedAffordance")}}}":{"wot:ref":"{{{sourceHref}}}#{{{pointer}}}"},
                    "{{{Text(vector, "localAffordance")}}}":{"type":"string","const":"fixture"}
                  }
                }
                """;
            using var plan = WotDocument.Parse(Encoding.UTF8.GetBytes(currentPlan));
            var resolver = new WotProjectionResolver(sources.Object);
            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(plan).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            if (changedBytes)
            {
                WotDiagnosticCode code = ParseEnum<WotDiagnosticCode>(Text(vector, "mismatchCode"));
                Assert.That(result.Success, Is.False);
                Assert.That(view, Is.Null);
                Assert.That(result.Diagnostics, Has.Some.Matches<WotDiagnostic>(d => d is not null &&
                    d.Code == code &&
                    d.Message?.Contains(
                        "'" + Text(vector, "sourceName") + "'", StringComparison.Ordinal) == true));
            }
            else
            {
                Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
                JsonElement imported = view!.Properties[Text(vector, "importedAffordance")];
                Assert.That(Text(imported, "type"), Is.EqualTo("integer"));
                Assert.That(Text(imported, "wot:resolvedFrom"), Is.EqualTo(sourceHref + "#" + pointer));
                JsonElement local = view.Properties[Text(vector, "localAffordance")];
                Assert.That(local.TryGetProperty("wot:resolvedFrom", out _), Is.False);
            }
            sources.Verify(r => r.ResolveThingAsync(
                sourceHref, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
            sources.VerifyNoOtherCalls();
        }

        private static IEnumerable<TestCaseData> CapturedCases()
        {
            foreach (JsonElement vector in Managed("capture").GetProperty("cases").EnumerateArray())
            {
                yield return new TestCaseData(vector)
                    .SetName($"{nameof(CapturedSourceUsesExactPin)}({Text(vector, "id")})");
            }
        }

        private static WotCapturedThingPin? Pin(JsonElement capture, string? key)
        {
            if (key is null)
            {
                return null;
            }
            JsonElement pin = capture.GetProperty("pins").GetProperty(key);
            return new WotCapturedThingPin(
                OptionalText(pin, "source") ?? Text(capture, "source"),
                OptionalText(pin, "thingId") ?? Text(capture, "thingId"),
                Text(pin, "version"),
                ParseEnum<WotSourceVersionProfile>(Text(pin, "profile")),
                OptionalText(pin, "line"),
                ByteString.FromHexString(Text(capture, "sha256")));
        }

        private static WotRawReplayPin RawPin(WotCapturedThingPin pin)
        {
            return new WotRawReplayPin(pin.Source!, pin.ThingId!, pin.VersionId, pin.ContentDigest);
        }

        private static WotConversionResult<WotResolverResult> AdmitCapture(
            WotCapturedThingPin? captured, WotCapturedThingPin? supplied, WotResolverResult acquired,
            string? requiredLine, string? floor)
        {
            return requiredLine is null
                ? WotResolverResult.AdmitCapturedSemVerThing(
                    captured, supplied, acquired, WotDocumentKind.ThingDescription, floor)
                : WotResolverResult.AdmitCapturedIncrementalThing(captured, supplied, acquired, requiredLine, floor);
        }

        private static void AssertOriginal(
            WotConversionResult<WotResolverResult> result, byte[] original, string contentType)
        {
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(result.Value!.Found, Is.True);
            Assert.That(result.Value.Content.ToArray(), Is.EqualTo(original));
            Assert.That(result.Value.ContentType, Is.EqualTo(contentType));
        }

        private static void AssertTerminal(
            WotConversionResult<WotResolverResult> result, WotDiagnosticCode code, string prefix)
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics, Has.Count.EqualTo(1));
            Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(WotDiagnosticSeverity.Error));
            Assert.That(result.Diagnostics[0].Code, Is.EqualTo(code));
            Assert.That(result.Diagnostics[0].Message, Does.StartWith(prefix));
        }

        private static TEnum ParseEnum<TEnum>(string value)
            where TEnum : struct, Enum
        {
            return (TEnum)Enum.Parse(typeof(TEnum), value);
        }

        private static string? OptionalText(JsonElement element, string property)
        {
            return element.TryGetProperty(property, out JsonElement value) ? value.GetString() : null;
        }

        private static byte[] Received(JsonElement group)
        {
            return Encoding.UTF8.GetBytes(Text(group, "received"));
        }

        private static JsonElement Managed(string group)
        {
            return Edition(k_current).GetProperty("managed").GetProperty(group);
        }

        private static JsonElement Edition(string edition)
        {
            return WotSpecVectors.MetaverseBoundaryEdition(k_revision, k_sha256, edition);
        }

        private static string Text(JsonElement element, string property)
        {
            return element.GetProperty(property).GetString()!;
        }

        private const string k_revision = "1.0.0";
        private const string k_sha256 = "308b24ff894086c2fe9157f91c753584d5458fc0cc4d12186549aced74d8db76";
        private const string k_current = "wot-current";
        private const string k_binding = "openusd-binding-normative";
    }
}
