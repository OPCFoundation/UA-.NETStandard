// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

namespace Opc.Ua.Wot
{
    public sealed partial class WotProjectionResolver
    {
        private bool TrySelectCapturedScalar(
            CapturedScalarClosure closure,
            CapturedScalarImage image,
            string name,
            string destination,
            List<WotDiagnostic> diagnostics,
            CancellationToken cancellationToken,
            out CapturedScalar scalar)
        {
            if (!image.IsPlan)
            {
                return TrySelectCapturedLeaf(closure, image, name, destination, diagnostics, cancellationToken,
                    out scalar);
            }
            scalar = default;
            if (!closure.NestedMembers.TryGetValue(image.Location, out Dictionary<string, CapturedScalar>? members))
            {
                if (!TryResolveCapturedNestedPlan(closure, image, diagnostics, cancellationToken, out members))
                {
                    return false;
                }
                closure.NestedMembers.Add(image.Location, members);
            }
            if (!members.TryGetValue(name, out scalar))
            {
                AddError(diagnostics, WotDiagnosticCode.ProjectionSourceUnresolved,
                    "The selected property is absent from the captured nested result.", destination);
                return false;
            }
            return TryRetainCapturedLink(closure, image.Location, image.Digest, diagnostics);
        }

        private bool TryResolveCapturedNestedPlan(
            CapturedScalarClosure closure,
            CapturedScalarImage image,
            List<WotDiagnostic> diagnostics,
            CancellationToken cancellationToken,
            out Dictionary<string, CapturedScalar> members)
        {
            members = new Dictionary<string, CapturedScalar>(StringComparer.Ordinal);
            if (image.Location == closure.RootLocation)
            {
                return Fail(WotDiagnosticCode.ProjectionCycle, "The selected capture revisits the outer plan.");
            }
            if (m_options.MaxResolverDepth < 2)
            {
                return Fail(WotDiagnosticCode.ResolverDepthExceeded,
                    "The selected nested capture exceeds the configured depth.");
            }
            using var document = WotDocument.Parse(image.PlanBytes, m_options);
            int errors = CountErrors(diagnostics);
            var nested = WotProjection.Parse(document, diagnostics);
            if (nested is null || CountErrors(diagnostics) != errors)
            {
                return false;
            }
            if (nested.ResultKind != WotDocumentKind.ThingDescription ||
                nested.LocalAffordances.Count != 0 ||
                nested.References.Count == 0 ||
                !image.Root.TryGetProperty("wot:projects", out JsonElement manifest) ||
                manifest.ValueKind != JsonValueKind.Array ||
                manifest.GetArrayLength() != nested.Sources.Count)
            {
                return Fail(WotDiagnosticCode.UnsupportedSchema,
                    "A nested capture must enumerate properties from its exact captured manifest.");
            }
            if (nested.References.Count > closure.RemainingSelections)
            {
                return Fail(WotDiagnosticCode.TraversalBudgetExhausted,
                    "The captured graph exceeds the nested selection limit.");
            }
            closure.RemainingSelections -= nested.References.Count;
            var selection = new Dictionary<string, List<(string Name, string Property)>>(StringComparer.Ordinal);
            foreach (WotProjectionReference reference in nested.References)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reference.AffordanceKind != WotAffordanceKind.Property ||
                    !HasOnlyCapturedMembers(reference.Annotations, s_capturedNestedSelectorTerms) ||
                    !TryReadCapturedPropertyPointer(reference.Pointer, out string property))
                {
                    return Fail(WotDiagnosticCode.UnsupportedSchema,
                        "A nested captured selector must name a direct property without annotations.");
                }
                string location = ResolveHref(image.Location, SplitDocumentPart(reference.Reference));
                if (!selection.TryGetValue(location, out List<(string Name, string Property)>? bindings))
                {
                    bindings = [];
                    selection.Add(location, bindings);
                }
                bindings.Add((reference.Name, property));
            }

            var manifestLocations = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < nested.Sources.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WotProjectionManifestSource source = nested.Sources[i];
                JsonElement entry = manifest[i];
                string location = ResolveHref(image.Location, source.Href);
                if (!HasOnlyCapturedMembers(entry, s_capturedManifestTerms) ||
                    source.MediaType != "application/td+json" ||
                    !manifestLocations.Add(location))
                {
                    return Fail(WotDiagnosticCode.UnsupportedSchema,
                        "A nested captured manifest must name distinct TDs and only supported manifest fields.");
                }
                selection.TryGetValue(location, out List<(string Name, string Property)>? bindings);
                if (bindings is not null && (location == image.Location || location == closure.RootLocation))
                {
                    AddError(diagnostics, WotDiagnosticCode.ProjectionCycle,
                        "A selected nested source revisits a captured plan.", location);
                    return false;
                }
                if (bindings is null && source.SourceDigest is null)
                {
                    continue;
                }
                if (source.SourceDigest is not string digest ||
                    !closure.Captures.TryGetValue(location, out WotCapturedProjectionSource? capture))
                {
                    AddError(diagnostics, WotDiagnosticCode.ProjectionSourceUnresolved,
                        "A nested manifest pin must match an exact supplied capture.", location);
                    return false;
                }
                if (!TryReadCapturedScalarImage(capture, entry, digest, diagnostics, out CapturedScalarImage child))
                {
                    return false;
                }
                closure.UsedLocations.Add(location);
                if (bindings is null)
                {
                    continue;
                }
                if (child.IsPlan)
                {
                    AddError(diagnostics, WotDiagnosticCode.UnsupportedSchema,
                        "This captured scalar path supports one nested plan layer.", location);
                    return false;
                }
                foreach ((string name, string property) in bindings)
                {
                    if (!TrySelectCapturedLeaf(closure, child, property, "/properties/" + EscapePointer(name),
                        diagnostics, cancellationToken, out CapturedScalar scalar))
                    {
                        return false;
                    }
                    members.Add(name, scalar);
                }
                selection.Remove(location);
            }
            return selection.Count == 0 ||
                Fail(WotDiagnosticCode.ProjectionSourceUnresolved,
                    "A nested captured selector must target exactly one manifest source.");

            bool Fail(WotDiagnosticCode code, string message)
            {
                AddError(diagnostics, code, message, image.Location);
                return false;
            }
        }

        private bool TrySelectCapturedLeaf(
            CapturedScalarClosure closure,
            CapturedScalarImage image,
            string name,
            string destination,
            List<WotDiagnostic> diagnostics,
            CancellationToken cancellationToken,
            out CapturedScalar scalar)
        {
            scalar = default;
            if (!image.Properties.TryGetProperty(name, out JsonElement definition))
            {
                AddError(diagnostics, WotDiagnosticCode.ProjectionSourceUnresolved,
                    "The selected property is absent from the admitted captured TD.", destination);
                return false;
            }
            if (!IsCapturedScalar(definition, out string type, out JsonElement constant))
            {
                AddError(diagnostics, WotDiagnosticCode.UnsupportedSchema,
                    "A captured source property must be a boolean or string constant.", destination);
                return false;
            }
            string originalName = name;
            if (definition.TryGetProperty("wot:resolvedFrom", out JsonElement provenance))
            {
                string? reference = provenance.ValueKind == JsonValueKind.String ? provenance.GetString() : null;
                string fragment = reference is null ? string.Empty : SplitPointer(reference);
                if (reference is null ||
                    ResolveHref(image.Location, SplitDocumentPart(reference)) != image.Location ||
                    !IsProvenancePointer(fragment) ||
                    !TryReadCapturedPropertyPointer(Uri.UnescapeDataString(fragment), out originalName) ||
                    !image.Properties.TryGetProperty(originalName, out JsonElement original) ||
                    !IsCapturedScalar(original, out _, out JsonElement originalValue) ||
                    !SameCapturedConstant(constant, originalValue))
                {
                    AddError(diagnostics, WotDiagnosticCode.ProjectionSourceUnresolved,
                        "A captured origin must identify an equivalent property in the same bytes.", image.Location);
                    return false;
                }
            }
            if (!TryRetainCapturedLink(closure, image.Location, image.Digest, diagnostics) ||
                (!closure.VerifiedOwners.Contains(image.Location) &&
                    !TryVerifyInheritedScalarLinks(closure, image, diagnostics, cancellationToken)))
            {
                return false;
            }
            closure.VerifiedOwners.Add(image.Location);
            string origin = image.Location + "#/properties/" + EncodeUriComponent(EscapePointer(originalName));
            scalar = new CapturedScalar(type, constant, origin);
            return true;
        }

        private bool TryVerifyInheritedScalarLinks(
            CapturedScalarClosure closure, CapturedScalarImage image, List<WotDiagnostic> diagnostics,
            CancellationToken cancellationToken)
        {
            if (!image.Root.TryGetProperty("links", out JsonElement links))
            {
                return true;
            }
            foreach (JsonElement link in links.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!HasOnlyCapturedMembers(link, s_capturedRetainedLinkTerms) ||
                    !HasCapturedValue(link, "rel", "wot:resolvedSource") ||
                    !HasCapturedString(link, "href", out string href) ||
                    !HasCapturedString(link, "wot:sourceDigest", out string digest) ||
                    !WotProjection.IsSha256Digest(digest))
                {
                    AddError(diagnostics, WotDiagnosticCode.UnsupportedSchema,
                        "A captured source can contribute only simple inherited SHA-256 links.", image.Location);
                    return false;
                }
                string location = ResolveHref(image.Location, href);
                if (location == image.Location || location == closure.RootLocation)
                {
                    AddError(diagnostics, WotDiagnosticCode.ProjectionCycle,
                        "An inherited pin revisits a captured document.", location);
                    return false;
                }
                if (!WotProjection.IsAbsoluteIri(location) ||
                    location.Contains('#', StringComparison.Ordinal) ||
                    !closure.Captures.TryGetValue(location, out WotCapturedProjectionSource? capture))
                {
                    AddError(diagnostics, WotDiagnosticCode.ProjectionSourceUnresolved,
                        "An inherited pin requires an exact supplied capture at its absolute URI.", location);
                    return false;
                }
                digest = digest.ToLowerInvariant();
                if (!closure.VerifiedReplay.Contains((location, digest)))
                {
                    if (!TryReplayInheritedScalar(capture, digest, diagnostics))
                    {
                        return false;
                    }
                    closure.VerifiedReplay.Add((location, digest));
                }
                closure.UsedLocations.Add(location);
                if (!TryRetainCapturedLink(closure, location, digest, diagnostics))
                {
                    return false;
                }
            }
            return true;
        }

        private bool TryReplayInheritedScalar(
            WotCapturedProjectionSource capture, string digest, List<WotDiagnostic> diagnostics)
        {
            WotCapturedThingPin expected = capture.Captured;
            WotCapturedThingPin supplied = capture.Supplied;
            if (expected.Source is not string source ||
                expected.ThingId is not string identity ||
                expected.VersionId is not string revision ||
                string.IsNullOrWhiteSpace(revision) ||
                expected.ContentDigest.Length != 32 ||
                supplied.Source is not string suppliedSource ||
                supplied.ThingId is not string suppliedIdentity)
            {
                return Fail(WotDiagnosticCode.ProjectionSourceUnresolved,
                    "The inherited capture does not identify an independently authenticated revision.");
            }
            var retained = new WotRawReplayPin(source, identity, revision, expected.ContentDigest);
            var authenticated = new WotRawReplayPin(
                suppliedSource, suppliedIdentity, supplied.VersionId, supplied.ContentDigest);
            WotConversionResult<WotResolverResult> replay = WotResolverResult.AdmitRawExactReplay(
                retained, authenticated, capture.Acquired, capture.AuthorizeRetainedPinVerification);
            if (!replay.Success || replay.Value is not WotResolverResult result)
            {
                foreach (WotDiagnostic diagnostic in replay.Diagnostics)
                {
                    diagnostics.Add(new WotDiagnostic(diagnostic.Severity, diagnostic.Code, diagnostic.Message,
                        diagnostic.Location ?? new WotLocation(reference: capture.Location)));
                }
                return false;
            }
            if (!VerifyDigest(result.Content, digest))
            {
                return Fail(WotDiagnosticCode.ProjectionDigestMismatch,
                    "The inherited link digest does not match the authorized replay bytes.");
            }
            try
            {
                using var document = WotDocument.Parse(result.Content, m_options);
                if (!IsCapturedImage(document, capture, result, false))
                {
                    return Fail(WotDiagnosticCode.ProjectionSourceUnresolved,
                        "The inherited replay bytes must identify the captured ordinary TD and revision.");
                }
                return !document.RootElement.TryGetProperty("links", out JsonElement links) ||
                    links.GetArrayLength() == 0 ||
                    Fail(WotDiagnosticCode.UnsupportedSchema, "Only one level of inherited links is supported.");
            }
            catch (Exception exception) when (exception is JsonException or FormatException)
            {
                return Fail(WotDiagnosticCode.MalformedJson, "The inherited TD is invalid: " + exception.Message);
            }

            bool Fail(WotDiagnosticCode code, string message)
            {
                AddError(diagnostics, code, message, capture.Location);
                return false;
            }
        }

        private static bool IsCapturedImage(
            WotDocument document, WotCapturedProjectionSource capture, WotResolverResult result, bool nested)
        {
            JsonElement root = document.RootElement;
            return document.Kind == WotDocumentKind.ThingDescription &&
                (nested ? HasCapturedPlanType(root) : HasCapturedValue(root, "@type", "Thing")) &&
                HasOnlyCapturedMembers(root, nested ? s_capturedNestedTerms : s_capturedImageTerms) &&
                HasCapturedContext(root) &&
                HasCapturedSecurity(root) &&
                HasCapturedString(root, "title", out _) &&
                result.ContentType is null or "application/td+json" &&
                HasCapturedValue(root, "id", capture.Captured.ThingId) &&
                root.TryGetProperty("version", out JsonElement version) &&
                HasOnlyCapturedMembers(version, s_capturedVersionTerms) &&
                HasCapturedValue(version, "instance", capture.Captured.VersionId) &&
                root.TryGetProperty("properties", out JsonElement properties) &&
                HasOnlyCapturedMembers(properties) &&
                (!root.TryGetProperty("links", out JsonElement links) || links.ValueKind == JsonValueKind.Array);
        }

        private static bool HasCapturedPlanType(JsonElement root)
        {
            return root.TryGetProperty("@type", out JsonElement types) &&
                types.ValueKind == JsonValueKind.Array &&
                types.GetArrayLength() == 2 &&
                types[0].ValueKind == JsonValueKind.String &&
                types[1].ValueKind == JsonValueKind.String &&
                ((types[0].GetString() == "Thing" && WotProjection.IsProjectionType(types[1])) ||
                    (WotProjection.IsProjectionType(types[0]) && types[1].GetString() == "Thing"));
        }

        private static bool TryRetainCapturedLink(
            CapturedScalarClosure closure, string location, string digest, List<WotDiagnostic> diagnostics)
        {
            if (!closure.Links.TryGetValue(location, out string? previous))
            {
                closure.Links.Add(location, digest);
                return true;
            }
            if (previous == digest)
            {
                return true;
            }
            AddError(diagnostics, WotDiagnosticCode.ProjectionDigestMismatch,
                "Two contributing pins name the same document URI with different digests.", location);
            return false;
        }

        private readonly record struct CapturedScalar(string Type, JsonElement Constant, string Origin);

        private sealed class CapturedScalarClosure(
            Dictionary<string, WotCapturedProjectionSource> captures, string? rootLocation, int maximumSelections)
        {
            public Dictionary<string, WotCapturedProjectionSource> Captures { get; } = captures;
            public string? RootLocation { get; } = rootLocation;
            public int RemainingSelections { get; set; } = maximumSelections;
            public HashSet<string> UsedLocations { get; } = new(StringComparer.Ordinal);
            public HashSet<string> VerifiedOwners { get; } = new(StringComparer.Ordinal);
            public HashSet<(string Location, string Digest)> VerifiedReplay { get; } = [];

            public Dictionary<string, Dictionary<string, CapturedScalar>> NestedMembers { get; } =
                new(StringComparer.Ordinal);

            public SortedDictionary<string, string> Links { get; } = new(WotCodePointComparer.Instance);
        }

        private static readonly string[] s_capturedNestedSelectorTerms = ["wot:ref"];
        private static readonly string[] s_capturedRetainedLinkTerms = ["rel", "href", "wot:sourceDigest"];
    }
}
