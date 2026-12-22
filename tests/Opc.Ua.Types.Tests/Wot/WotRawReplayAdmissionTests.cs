// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Checks raw replay using only the retained pin, authenticated facts and supplied bytes.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public sealed class WotRawReplayAdmissionTests
    {
        /// <summary>
        /// An opaque exact Version, digest, or both can identify the authorized bytes.
        /// </summary>
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void RawReplayPreservesExactBytesForEachPinForm(bool pinVersion, bool pinDigest)
        {
            byte[] transport = "{}"u8.ToArray();
            byte[] digest = s_digest.Span.ToArray();
            var retained = new WotRawReplayPin(k_source, k_thing, pinVersion ? "opaque/build-01" : null,
                pinDigest ? ByteString.From(digest) : default);
            WotRawReplayPin authenticated = Revision("opaque/build-01");
            digest[0] ^= 0xFF;

            WotConversionResult<WotResolverResult> replay = WotResolverResult.AdmitRawExactReplay(
                retained, authenticated, WotResolverResult.FromBytes(transport, "application/td+json"),
                authorized: true);
            transport[0] = 0;

            Assert.That(replay.Success, Is.True);
            WotResolverResult verified = replay.Value!;
            Assert.That(verified.Found, Is.True);
            Assert.That(verified.Content.ToArray(), Is.EqualTo("{}"u8.ToArray()));
            Assert.That(verified.ContentType, Is.EqualTo("application/td+json"));
        }

        /// <summary>
        /// Byte verification does not imply a valid document, even for an authenticated empty payload.
        /// </summary>
        [Test]
        public void RawReplayVerifiesEmptyBytesWithoutValidatingTheDocument()
        {
            ByteString digest = ByteString.FromHexString(
                "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
            var revision = new WotRawReplayPin(k_source, k_thing, "opaque", digest);
            WotConversionResult<WotResolverResult> replay = WotResolverResult.AdmitRawExactReplay(
                revision, revision, WotResolverResult.FromBytes(ReadOnlyMemory<byte>.Empty), authorized: true);

            Assert.That(replay.Success, Is.True);
            WotResolverResult verified = replay.Value!;
            Assert.That(verified.Found, Is.True);
            Assert.That(verified.Content.IsEmpty, Is.True);
        }

        /// <summary>
        /// A successful raw replay does not waive Incremental composition's line and floor requirements.
        /// </summary>
        [TestCase(null, "41", "closure-incomplete")]
        [TestCase("urn:fixture:line", "42", "unsatisfied")]
        [TestCase("urn:fixture:other-line", "41", "unsatisfied")]
        [TestCase("urn:fixture:line", "41", null)]
        public void ExactReplayDoesNotWaiveCapturedIncrementalAcceptance(
            string? capturedLine, string floor, string? failureToken)
        {
            WotRawReplayPin authenticated = Revision("41");
            WotConversionResult<WotResolverResult> replay = WotResolverResult.AdmitRawExactReplay(
                new WotRawReplayPin(k_source, k_thing, "41"), authenticated, Acquired(), authorized: true);
            Assert.That(replay.Success, Is.True);

            var capture = new WotCapturedThingPin(k_source, k_thing, "41",
                WotSourceVersionProfile.Incremental, capturedLine, s_digest);
            WotConversionResult<WotResolverResult> composition = WotResolverResult.AdmitCapturedIncrementalThing(
                capture, capture, replay.Value!, "urn:fixture:line", floor);
            if (failureToken is null)
            {
                Assert.That(composition.Success, Is.True);
                Assert.That(composition.Value!.Content.ToArray(), Is.EqualTo(replay.Value!.Content.ToArray()));
            }
            else
            {
                AssertTerminal(composition, failureToken == "unsatisfied"
                    ? WotDiagnosticCode.ValidationError
                    : WotDiagnosticCode.ResolverNotFound);
                Assert.That(composition.Diagnostics[0].Message, Does.StartWith(failureToken + ":"));
            }
        }

        /// <summary>
        /// A replayed SemVer prerelease still has to meet the captured TD major cap.
        /// </summary>
        [Test]
        public void ExactReplayDoesNotWaiveCapturedSemVerCap()
        {
            const string version = "2.0.0-rc.1";
            WotConversionResult<WotResolverResult> replay = WotResolverResult.AdmitRawExactReplay(
                new WotRawReplayPin(k_source, k_thing, version), Revision(version), Acquired(), authorized: true);
            Assert.That(replay.Success, Is.True);

            var capture = new WotCapturedThingPin(k_source, k_thing, version,
                WotSourceVersionProfile.SemVer, null, s_digest);
            WotConversionResult<WotResolverResult> composition = WotResolverResult.AdmitCapturedSemVerThing(
                capture, capture, replay.Value!, WotDocumentKind.ThingDescription, "1.2.0");
            AssertTerminal(composition, WotDiagnosticCode.ValidationError);
            Assert.That(composition.Diagnostics[0].Message, Does.StartWith("unsatisfied:"));
        }

        /// <summary>
        /// A replacement, missing fact or denied authorization must not be used, even with identical bytes.
        /// </summary>
        [TestCase("not-authorized")]
        [TestCase("not-authenticated")]
        [TestCase("missing-pin")]
        [TestCase("no-version-or-digest")]
        [TestCase("missing-body")]
        [TestCase("missing-authenticated-version")]
        [TestCase("missing-authenticated-digest")]
        [TestCase("malformed-retained-digest")]
        [TestCase("different-source")]
        [TestCase("different-thing")]
        [TestCase("different-version-same-digest")]
        public void RawReplayRejectsUnverifiableOrUnauthorizedInputsWithoutSubstitution(string fault)
        {
            WotRawReplayPin? retained = fault switch
            {
                "missing-pin" => null,
                "no-version-or-digest" => new WotRawReplayPin(k_source, k_thing, null),
                "malformed-retained-digest" => new WotRawReplayPin(k_source, k_thing, "41", ByteString.Empty),
                _ => new WotRawReplayPin(k_source, k_thing, "41", s_digest)
            };
            WotRawReplayPin? authenticated = fault switch
            {
                "not-authenticated" => null,
                "missing-authenticated-version" => new WotRawReplayPin(k_source, k_thing, null, s_digest),
                "missing-authenticated-digest" => new WotRawReplayPin(k_source, k_thing, "41"),
                "different-source" => new WotRawReplayPin("another-authority", k_thing, "41", s_digest),
                "different-thing" => new WotRawReplayPin(k_source, "urn:fixture:another-thing", "41", s_digest),
                "different-version-same-digest" => Revision("42"),
                _ => Revision("41")
            };
            WotResolverResult acquired = fault == "missing-body" ? WotResolverResult.NotFound : Acquired();

            AssertTerminal(WotResolverResult.AdmitRawExactReplay(
                retained, authenticated, acquired, fault != "not-authorized"), WotDiagnosticCode.ResolverNotFound);
        }

        /// <summary>
        /// Original bytes must match the independent source digest and any additional retained digest.
        /// </summary>
        [TestCase("changed-bytes")]
        [TestCase("wrong-authenticated-digest")]
        [TestCase("wrong-retained-digest")]
        public void RawReplayRejectsBytesThatFailEitherDigest(string fault)
        {
            ByteString wrongDigest = ByteString.From(new byte[32]);
            var retained = new WotRawReplayPin(k_source, k_thing, "41",
                fault == "wrong-retained-digest" ? wrongDigest : s_digest);
            var authenticated = new WotRawReplayPin(k_source, k_thing, "41",
                fault == "wrong-authenticated-digest" ? wrongDigest : s_digest);
            WotResolverResult acquired = fault == "changed-bytes"
                ? WotResolverResult.FromBytes("{ }"u8.ToArray())
                : Acquired();

            AssertTerminal(WotResolverResult.AdmitRawExactReplay(
                retained, authenticated, acquired, authorized: true), WotDiagnosticCode.DigestMismatch);
        }

        private static void AssertTerminal(WotConversionResult<WotResolverResult> result, WotDiagnosticCode code)
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics, Has.Count.EqualTo(1));
            Assert.That(result.Diagnostics[0].Code, Is.EqualTo(code));
            Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(WotDiagnosticSeverity.Error));
        }

        private static WotRawReplayPin Revision(string version)
        {
            return new WotRawReplayPin(k_source, k_thing, version, s_digest);
        }

        private static WotResolverResult Acquired()
        {
            return WotResolverResult.FromBytes("{}"u8.ToArray());
        }

        private const string k_source = "publisher-a";
        private const string k_thing = "urn:fixture:thing";

        private static readonly ByteString s_digest = ByteString.FromHexString(
            "44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a");
    }
}
