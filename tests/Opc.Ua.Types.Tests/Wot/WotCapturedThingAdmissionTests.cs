// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Checks exact source admission using caller-supplied captured facts, without a provider.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public sealed class WotCapturedThingAdmissionTests
    {
        /// <summary>
        /// Admission keeps the original bytes and does not narrow revisions to machine integers.
        /// </summary>
        [TestCase("10", null)]
        [TestCase("10", "9")]
        [TestCase("10", "10")]
        [TestCase("184467440737095516160", "184467440737095516159")]
        public void AdmitsOnlyOwnedBytesOfTheExactRevision(string revision, string? floor)
        {
            byte[] transport = "{}"u8.ToArray();
            byte[] digest = ValidDigest().Span.ToArray();
            WotCapturedThingPin captured = Pin(revision: revision, digest: ByteString.From(digest));
            WotCapturedThingPin supplied = Pin(revision: revision);
            digest[0] ^= 0xFF;

            WotConversionResult<WotResolverResult> result = WotResolverResult.AdmitCapturedIncrementalThing(
                captured, supplied, WotResolverResult.FromBytes(transport, "application/td+json"), k_line, floor);
            transport[0] = 0;

            Assert.That(result.Success, Is.True);
            Assert.That(result.Value!.Found, Is.True);
            Assert.That(result.Value!.Content.ToArray(), Is.EqualTo("{}"u8.ToArray()));
            Assert.That(result.Value!.ContentType, Is.EqualTo("application/td+json"));
        }

        /// <summary>
        /// A known alternative cannot replace an absent binding or available-but-incomplete exact source.
        /// </summary>
        [TestCase("binding")]
        [TestCase("supplied")]
        [TestCase("body")]
        [TestCase("empty-body")]
        [TestCase("authority")]
        [TestCase("id")]
        [TestCase("version")]
        [TestCase("alternate-authority")]
        [TestCase("alternate-id")]
        [TestCase("alternate-version")]
        [TestCase("noncanonical-version")]
        [TestCase("profile")]
        [TestCase("unsupported-profile")]
        [TestCase("line")]
        [TestCase("malformed-line")]
        [TestCase("absent-digest")]
        [TestCase("short-digest")]
        public void MissingOrDifferentExactFactsAreTerminal(string fault)
        {
            WotCapturedThingPin? captured = fault switch
            {
                "binding" => null,
                "noncanonical-version" => Pin(revision: "010"),
                "unsupported-profile" => Pin(profile: WotSourceVersionProfile.SemVer),
                _ => Pin()
            };
            WotCapturedThingPin? supplied = fault switch
            {
                "supplied" => null,
                "authority" => Pin(source: null),
                "id" => Pin(thingId: null),
                "version" => Pin(revision: null),
                "alternate-authority" => Pin(source: "publisher-b"),
                "alternate-id" => Pin(thingId: "urn:fixture:alternate"),
                "alternate-version" => Pin(revision: "11"),
                "noncanonical-version" => Pin(revision: "010"),
                "profile" => Pin(profile: WotSourceVersionProfile.Unknown),
                "line" => Pin(line: null),
                "malformed-line" => Pin(line: "relative"),
                "absent-digest" => Pin(digest: ByteString.Empty),
                "short-digest" => Pin(digest: ByteString.From([1])),
                _ => Pin()
            };
            WotResolverResult body = fault switch
            {
                "body" => WotResolverResult.NotFound,
                "empty-body" => WotResolverResult.FromBytes(ReadOnlyMemory<byte>.Empty),
                _ => Acquired()
            };
            AssertFailure(WotResolverResult.AdmitCapturedIncrementalThing(captured, supplied, body, k_line, "1"),
                "closure-incomplete", WotDiagnosticCode.ResolverNotFound);
        }

        /// <summary>
        /// A source digest error takes precedence over an otherwise valid but unmet floor or line.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void RejectsDigestMismatchBeforeCompatibility(bool corruptBytes)
        {
            WotResolverResult body = corruptBytes
                ? WotResolverResult.FromBytes("{ }"u8.ToArray())
                : Acquired();
            WotCapturedThingPin supplied = corruptBytes ? Pin() : Pin(digest: ByteString.From(new byte[32]));
            AssertFailure(WotResolverResult.AdmitCapturedIncrementalThing(
                Pin(), supplied, body, "urn:fixture:other-line", "11"), "pin-mismatch",
                WotDiagnosticCode.DigestMismatch);
        }

        /// <summary>
        /// Contradictory trusted metadata is not interpreted as an ordinary ineligible binding.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void RejectsConflictingTrustedFactsForTheSameRevision(bool changeProfile)
        {
            WotCapturedThingPin supplied = changeProfile
                ? Pin(profile: WotSourceVersionProfile.SemVer)
                : Pin(line: "urn:fixture:other-line");
            AssertFailure(WotResolverResult.AdmitCapturedIncrementalThing(Pin(), supplied, Acquired(), k_line, "11"),
                "inconsistent-publication", WotDiagnosticCode.ValidationError);
        }

        /// <summary>
        /// The verifier does not treat an exact matching pin as permission to waive acceptance.
        /// </summary>
        [TestCase("11", k_line)]
        [TestCase("10", "urn:fixture:LINE")]
        public void ExactPinDoesNotWaiveFloorOrLine(string floor, string line)
        {
            AssertFailure(WotResolverResult.AdmitCapturedIncrementalThing(Pin(), Pin(), Acquired(), line, floor),
                "unsatisfied", WotDiagnosticCode.ValidationError);
        }

        /// <summary>
        /// A comparison cannot proceed until the caller supplies the mandatory line and a valid optional floor.
        /// </summary>
        [TestCase(null, null, "requiredLine")]
        [TestCase("relative", null, "requiredLine")]
        [TestCase(k_line, "01", "minimumRevision")]
        [TestCase(k_line, "0", "minimumRevision")]
        public void RejectsUnadmittedOccurrenceRequirements(string? line, string? floor, string parameter)
        {
            ArgumentException? error = Assert.Throws<ArgumentException>(() =>
                WotResolverResult.AdmitCapturedIncrementalThing(Pin(), Pin(), Acquired(), line!, floor));
            Assert.That(error!.ParamName, Is.EqualTo(parameter));
        }

        /// <summary>
        /// Applies floor and TD cap to the exact captured revision, not a selected alternative.
        /// </summary>
        [TestCase("1.2.0", "1.2.0", WotDocumentKind.ThingDescription, true)]
        [TestCase("1.9.0", "1.2.0", WotDocumentKind.ThingDescription, true)]
        [TestCase("1.1.9", "1.2.0", WotDocumentKind.ThingDescription, false)]
        [TestCase("2.0.0-rc.1", "1.2.0", WotDocumentKind.ThingDescription, false)]
        [TestCase("1.0.0-rc.1", "0.2.0", WotDocumentKind.ThingDescription, false)]
        [TestCase("0.3.0", "0.2.0", WotDocumentKind.ThingDescription, true)]
        [TestCase("2.0.0", null, WotDocumentKind.ThingDescription, true)]
        [TestCase("2.0.0-rc.1", "1.2.0", WotDocumentKind.ThingModel, true)]
        [TestCase("184467440737095516160.2.0", "184467440737095516159.2.0", WotDocumentKind.ThingModel, true)]
        public void CapturedSemVerUsesEffectiveFloorAndOnlyCapsTd(
            string version, string? floor, WotDocumentKind kind, bool accepted)
        {
            WotCapturedThingPin pin = SemVerPin(version);
            WotConversionResult<WotResolverResult> result = WotResolverResult.AdmitCapturedSemVerThing(
                pin, pin, Acquired(), kind, floor);
            if (accepted)
            {
                Assert.That(result.Success, Is.True);
                Assert.That(result.Value!.Content.ToArray(), Is.EqualTo("{}"u8.ToArray()));
            }
            else
            {
                AssertFailure(result, "unsatisfied", WotDiagnosticCode.ValidationError);
            }
        }

        /// <summary>
        /// Checks SemVer prerelease precedence and a separate captured acceptance constraint.
        /// </summary>
        [TestCase("1.3.0-rc.10", "1.3.0-rc.2", false, true)]
        [TestCase("1.3.0-rc.2", "1.3.0-rc.10", false, false)]
        [TestCase("1.3.0-rc.1", "1.3.0", false, false)]
        [TestCase("1.3.0-rc.1", "1.2.0", false, true)]
        [TestCase("1.3.0-rc.1", "1.2.0", true, false)]
        [TestCase("1.3.0-rc.10", "1.3.0-rc.2", true, false)]
        [TestCase("1.3.0", "1.3.0-rc.10", true, true)]
        public void CapturedPrereleaseFollowsPrecedenceAndExplicitCallerAcceptance(
            string version, string floor, bool rejectPrerelease, bool accepted)
        {
            WotCapturedThingPin pin = SemVerPin(version);
            WotConversionResult<WotResolverResult> result = WotResolverResult.AdmitCapturedSemVerThing(
                pin, pin, Acquired(), WotDocumentKind.ThingDescription, floor, rejectPrerelease);
            if (accepted)
            {
                Assert.That(result.Success, Is.True);
            }
            else
            {
                AssertFailure(result, "unsatisfied", WotDiagnosticCode.ValidationError);
            }
        }

        /// <summary>
        /// Neither normalized, malformed, nor generated bookkeeping values may become effective floors.
        /// </summary>
        [TestCase("")]
        [TestCase("v1.2.0")]
        [TestCase("1.02.0")]
        [TestCase("1.2")]
        [TestCase("1.2.0+build.7")]
        [TestCase("1.2.0-rc.01")]
        [TestCase("1.2.0-rc.")]
        [TestCase("0.0.0-1")]
        public void RejectsMalformedOrGeneratedSemVerFloor(string floor)
        {
            WotCapturedThingPin pin = SemVerPin("1.2.0");
            AssertFailure(WotResolverResult.AdmitCapturedSemVerThing(
                pin, pin, Acquired(), WotDocumentKind.ThingDescription, floor),
                "invalid-version", WotDiagnosticCode.ValidationError);
        }

        /// <summary>
        /// SemVer composition uses the same pinned identity, bytes, and source profile checks.
        /// </summary>
        [TestCase("alternate", "closure-incomplete", WotDiagnosticCode.ResolverNotFound)]
        [TestCase("invalid-revision", "closure-incomplete", WotDiagnosticCode.ResolverNotFound)]
        [TestCase("missing-facts", "closure-incomplete", WotDiagnosticCode.ResolverNotFound)]
        [TestCase("wrong-digest", "pin-mismatch", WotDiagnosticCode.DigestMismatch)]
        [TestCase("conflicting-profile", "inconsistent-publication", WotDiagnosticCode.ValidationError)]
        [TestCase("line", "invalid-line", WotDiagnosticCode.ValidationError)]
        public void RejectsUnverifiedSemVerCaptureWithoutSubstitution(
            string fault, string token, WotDiagnosticCode diagnostic)
        {
            string version = fault == "invalid-revision" ? "1.2.0+build" : "1.2.0";
            WotCapturedThingPin captured = SemVerPin(version);
            WotCapturedThingPin? supplied = fault switch
            {
                "alternate" => SemVerPin("1.9.0"),
                "missing-facts" => null,
                "wrong-digest" => Pin(revision: version, profile: WotSourceVersionProfile.SemVer,
                    line: null, digest: ByteString.From(new byte[32])),
                "conflicting-profile" => Pin(revision: version),
                "line" => Pin(revision: version, profile: WotSourceVersionProfile.SemVer),
                _ => captured
            };
            AssertFailure(WotResolverResult.AdmitCapturedSemVerThing(
                captured, supplied, Acquired(), WotDocumentKind.ThingDescription, "1.2.1"),
                token, diagnostic);
        }

        private static WotCapturedThingPin SemVerPin(string version)
        {
            return Pin(revision: version, profile: WotSourceVersionProfile.SemVer, line: null);
        }

        private static void AssertFailure(
            WotConversionResult<WotResolverResult> result, string token, WotDiagnosticCode code)
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics, Has.Count.EqualTo(1));
            WotDiagnostic diagnostic = result.Diagnostics[0];
            Assert.That(diagnostic.Severity, Is.EqualTo(WotDiagnosticSeverity.Error));
            Assert.That(diagnostic.Code, Is.EqualTo(code));
            Assert.That(diagnostic.Message, Does.StartWith(token + ":"));
        }

        private static WotCapturedThingPin Pin(
            string? source = "publisher-a",
            string? thingId = "urn:fixture:thing",
            string? revision = "10",
            WotSourceVersionProfile profile = WotSourceVersionProfile.Incremental,
            string? line = k_line,
            ByteString digest = default)
        {
            return new WotCapturedThingPin(source, thingId, revision, profile, line,
                digest.IsNull ? ValidDigest() : digest);
        }

        private static WotResolverResult Acquired()
        {
            return WotResolverResult.FromBytes("{}"u8.ToArray());
        }

        private static ByteString ValidDigest()
        {
            return ByteString.From(
            [
                0x44, 0x13, 0x6F, 0xA3, 0x55, 0xB3, 0x67, 0x8A, 0x11, 0x46, 0xAD, 0x16, 0xF7, 0xE8, 0x64, 0x9E,
                0x94, 0xFB, 0x4F, 0xC2, 0x1F, 0xE7, 0x7E, 0x83, 0x10, 0xC0, 0x60, 0xF6, 0x1C, 0xAA, 0xFF, 0x8A
            ]);
        }

        private const string k_line = "urn:fixture:line";
    }
}
