// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Opc.Ua.Export;
using Opc.Ua.Wot;
using static Opc.Ua.Types.Tests.Wot.WotPureTestInputs;
using static Opc.Ua.Types.Tests.Wot.WotTypeModelTestInputs;

namespace Opc.Ua.Aot.Tests
{
    /// <summary>
    /// Tests WoT type model identity and captured composition under NativeAOT.
    /// </summary>
    public sealed class WotTypesAotTests
    {
        /// <summary>
        /// Uses the type's direct owner for the portable ID and its first nonempty revision attribute.
        /// </summary>
        [Test]
        [Arguments("  release A  ", "1.2.3", "  release A  ")]
        [Arguments("", "1.2.3", "1.2.3")]
        [Arguments(null, null, "2026-01-01T00:00:00Z")]
        public async Task StandaloneTypeUsesOwningModelIdentityAndRevisionAsync(
            string? version,
            string? modelVersion,
            string expectedVersion)
        {
            UANodeSet source = CreateNodeSet("ns=2;i=0001001");
            ModelTableEntry owner = source.Models![1];
            owner.Version = version;
            owner.ModelVersion = modelVersion;
            owner.PublicationDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            owner.PublicationDateSpecified = true;

            WotConversionResult<WotDocument> result = WotNodeSetConverter.FromNodeSetTypeModel(source);
            using WotDocument? model = result.Value;

            await Assert.That(result.Success).IsTrue();
            await Assert.That(model!.Id).IsEqualTo("urn:opcua:wot:model:urn%3Aexample%3Apump:i=1001");
            await Assert.That(model.RootElement.GetProperty("version").GetProperty("model").GetString())
                .IsEqualTo(expectedVersion);
        }

        /// <summary>
        /// Refuses to substitute an imported Model or an explicit legacy hint for a direct owner.
        /// </summary>
        [Test]
        public async Task StandaloneTypeRejectsDependencyOnlyOwnershipAsync()
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            ModelTableEntry[] models = source.Models!;
            source.Models = [models[0]];

            WotConversionResult<WotDocument> result =
                WotNodeSetConverter.FromNodeSetTypeModel(source, legacyOwner: models[1]);
            using WotDocument? model = result.Value;

            await Assert.That(result.Success).IsFalse();
            await Assert.That(model).IsNull();
            WotDiagnostic failure = result.Diagnostics.Single(diagnostic => diagnostic.Code ==
                WotDiagnosticCode.InvalidTypeBinding);
            await Assert.That(failure.Location?.JsonPointer).IsEqualTo("/id");
        }

        /// <summary>
        /// Resolves the original escaped pointer while pinning the exact captured TD, without acquisition.
        /// </summary>
        [Test]
        public async Task CapturedDirectProjectionPreservesOriginalPointerAndBytePinAsync()
        {
            (byte[] bytes, byte[] planBytes, string digest, WotCapturedThingPin pin) = CreatePinnedCapture();
            using var plan = WotDocument.Parse(planBytes);
            var providers = new ProjectionProbeProviders();
            var resolver = new WotProjectionResolver(
                providers, new WotNodeSetConverterOptions { ProjectionFormProvider = providers });

            var capture = new WotCapturedProjectionSource(
                SourceLocation, pin, pin, WotResolverResult.FromBytes(bytes, "application/td+json"));
            WotConversionResult<WotDocument> result = await resolver.ResolveCapturedCompositionAsync(
                plan, ArrayOf.Wrapped(capture))
                .ConfigureAwait(false);
            using WotDocument? view = result.Value;

            await Assert.That(result.Success).IsTrue();
            JsonElement member = view!.Properties["snapshot"].GetProperty("properties").GetProperty("state");
            await Assert.That(member.GetProperty("uav:resolvedFrom").GetString())
                .IsEqualTo(SourceLocation + "#/properties/original~1state~0%25");
            await Assert.That(member.GetProperty("type").GetString()).IsEqualTo("string");
            await Assert.That(member.TryGetProperty("const", out _)).IsFalse();
            JsonElement links = view.RootElement.GetProperty("links");
            await Assert.That(links.GetArrayLength()).IsEqualTo(1);
            await Assert.That(links[0].GetProperty("rel").GetString()).IsEqualTo("uav:resolvedSource");
            await Assert.That(links[0].GetProperty("href").GetString()).IsEqualTo(SourceLocation);
            await Assert.That(links[0].GetProperty("uav:sourceDigest").GetString()).IsEqualTo(digest);
            await Assert.That(plan.Utf8Json.Span.SequenceEqual(planBytes)).IsTrue();
            await Assert.That(providers.Calls).IsEqualTo(0);
        }

        /// <summary>
        /// Denies semantically equivalent bytes that no longer match the captured digest, without falling back.
        /// </summary>
        [Test]
        public async Task CapturedDirectProjectionRejectsChangedBytesWithoutFallbackAsync()
        {
            (byte[] bytes, byte[] planBytes, _, WotCapturedThingPin pin) = CreatePinnedCapture();
            bytes[^1] = (byte)' ';
            using var plan = WotDocument.Parse(planBytes);
            var providers = new ProjectionProbeProviders();
            var resolver = new WotProjectionResolver(
                providers, new WotNodeSetConverterOptions { ProjectionFormProvider = providers });

            var capture = new WotCapturedProjectionSource(
                SourceLocation, pin, pin, WotResolverResult.FromBytes(bytes, "application/td+json"));
            WotConversionResult<WotDocument> result = await resolver.ResolveCapturedCompositionAsync(
                plan, ArrayOf.Wrapped(capture))
                .ConfigureAwait(false);
            using WotDocument? view = result.Value;

            await Assert.That(result.Success).IsFalse();
            await Assert.That(view).IsNull();
            await Assert.That(result.Diagnostics.Count).IsEqualTo(1);
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo(WotDiagnosticCode.DigestMismatch);
            await Assert.That(providers.Calls).IsEqualTo(0);
        }

        /// <summary>
        /// Resolves a selected nested property to its original leaf location and both independent capture pins.
        /// </summary>
        [Test]
        public async Task SelectedNestedCapturePreservesLeafOriginAndIndependentPinsAsync()
        {
            var capture = CreateNestedCapture();
            using var plan = WotDocument.Parse(capture.Plan);
            var providers = new ProjectionProbeProviders(capture.Leaf.Acquired);
            var resolver = new WotProjectionResolver(providers, new WotNodeSetConverterOptions
            {
                MaxResolverDepth = 2,
                ProjectionFormProvider = providers
            });

            WotConversionResult<WotDocument> result = await resolver.ResolveCapturedCompositionAsync(
                plan, ArrayOf.Wrapped(capture.Leaf, capture.Intermediate)).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            await Assert.That(result.Success).IsTrue();
            JsonElement snapshot = view!.Properties["snapshot"];
            JsonElement field = snapshot.GetProperty("properties").GetProperty("state");
            await Assert.That(field.GetProperty("uav:resolvedFrom").GetString())
                .IsEqualTo(NestedLeafLocation + "#/properties/original~1state~0%25");
            await Assert.That(field.TryGetProperty("tm:ref", out _)).IsFalse();
            await Assert.That(field.TryGetProperty("uav:sourceProperty", out _)).IsFalse();
            await Assert.That(snapshot.GetProperty("forms")[0].GetProperty("href").GetString())
                .IsEqualTo("https://host.invalid/views/snapshot");
            JsonElement links = view.RootElement.GetProperty("links");
            await Assert.That(links.GetArrayLength()).IsEqualTo(2);
            await Assert.That(links[0].GetProperty("href").GetString()).IsEqualTo(SourceLocation);
            await Assert.That(links[0].GetProperty("uav:sourceDigest").GetString())
                .IsEqualTo(capture.IntermediateDigest);
            await Assert.That(links[1].GetProperty("href").GetString()).IsEqualTo(NestedLeafLocation);
            await Assert.That(links[1].GetProperty("uav:sourceDigest").GetString()).IsEqualTo(capture.LeafDigest);
            await Assert.That(providers.Calls).IsEqualTo(0);
        }

        /// <summary>
        /// Rejects changed bytes at the selected descendant without substituting a live copy of the original.
        /// </summary>
        [Test]
        public async Task SelectedNestedCaptureRejectsChangedLeafWithoutSubstitutionAsync()
        {
            var capture = CreateNestedCapture();
            byte[] changed = capture.Leaf.Acquired.Content.ToArray();
            changed[^1] = (byte)' ';
            var tampered = new WotCapturedProjectionSource(
                capture.Leaf.Location, capture.Leaf.Captured, capture.Leaf.Supplied,
                WotResolverResult.FromBytes(changed, capture.Leaf.Acquired.ContentType));
            using var plan = WotDocument.Parse(capture.Plan);
            var providers = new ProjectionProbeProviders(capture.Leaf.Acquired);
            var resolver = new WotProjectionResolver(providers, new WotNodeSetConverterOptions
            {
                MaxResolverDepth = 2,
                ProjectionFormProvider = providers
            });

            WotConversionResult<WotDocument> result = await resolver.ResolveCapturedCompositionAsync(
                plan, ArrayOf.Wrapped(capture.Intermediate, tampered)).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            await Assert.That(result.Success).IsFalse();
            await Assert.That(view).IsNull();
            await Assert.That(result.Diagnostics.Count).IsEqualTo(1);
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo(WotDiagnosticCode.DigestMismatch);
            await Assert.That(result.Diagnostics[0].Location?.Reference).IsEqualTo(NestedLeafLocation);
            await Assert.That(providers.Calls).IsEqualTo(0);
        }

        private static (byte[] Plan, WotCapturedProjectionSource Intermediate, WotCapturedProjectionSource Leaf,
            string IntermediateDigest, string LeafDigest) CreateNestedCapture()
        {
            JsonObject source = CreateCapturedThing();
            WotCapturedProjectionSource leaf = CreateCapture(
                CreateNestedCapturedLeaf(source), NestedLeafLocation, out string leafDigest);
            WotCapturedProjectionSource intermediate = CreateCapture(
                CreateNestedCapturedPlan(source, leafDigest), SourceLocation, out string intermediateDigest);
            JsonObject projection = CreateCapturedProjection();
            projection["uav:projects"]![0]!["uav:sourceDigest"] = intermediateDigest;
            return (Encoding.UTF8.GetBytes(projection.ToJsonString()), intermediate, leaf,
                intermediateDigest, leafDigest);
        }

        private static WotCapturedProjectionSource CreateCapture(JsonObject source, string location, out string digest)
        {
            byte[] bytes = CapturedThingBytes(source);
            byte[] hash = SHA256.HashData(bytes);
            digest = "sha-256:" + Convert.ToHexStringLower(hash);
            var pin = new WotCapturedThingPin("fixture-authority", source["id"]!.GetValue<string>(),
                source["version"]!["instance"]!.GetValue<string>(), WotSourceVersionProfile.Incremental,
                Line, ByteString.From(hash.AsSpan()));
            return new WotCapturedProjectionSource(
                location, pin, pin, WotResolverResult.FromBytes(bytes, "application/td+json"));
        }

        private static (byte[] Source, byte[] Plan, string Digest, WotCapturedThingPin Pin) CreatePinnedCapture()
        {
            JsonObject source = CreateCapturedThing();
            source["properties"]![SelectedName]!["uav:resolvedFrom"] =
                "./source.td.json#/properties/original~1state~0%25";
            byte[] bytes = CapturedThingBytes(source);
            byte[] hash = SHA256.HashData(bytes);
            string digest = "sha-256:" + Convert.ToHexStringLower(hash);
            JsonObject projection = CreateCapturedProjection();
            projection["uav:projects"]![0]!["uav:sourceDigest"] = digest;
            var pin = new WotCapturedThingPin(
                "fixture-authority", SourceThingId, "7", WotSourceVersionProfile.Incremental,
                Line, ByteString.From(hash.AsSpan()));
            return (bytes, Encoding.UTF8.GetBytes(projection.ToJsonString()), digest, pin);
        }

        private sealed class ProjectionProbeProviders(WotResolverResult? fallback = null)
            : IWotThingResolver, IWotProjectionFormProvider
        {
            /// <summary>
            /// Counts attempts to use live source acquisition or delegated Form generation.
            /// </summary>
            public int Calls { get; private set; }

            /// <inheritdoc/>
            public ValueTask<WotResolverResult> ResolveThingAsync(
                string reference,
                WotResolutionContext context,
                CancellationToken cancellationToken)
            {
                Calls++;
                return ValueTask.FromResult(fallback ?? WotResolverResult.NotFound);
            }

            /// <inheritdoc/>
            public ValueTask<ArrayOf<JsonElement>> GetFormsAsync(
                WotProjectionFormContext context,
                CancellationToken cancellationToken)
            {
                Calls++;
                return ValueTask.FromResult(ArrayOf<JsonElement>.Empty);
            }
        }
    }
}
