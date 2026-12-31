// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Wot
{
    public sealed partial class WotProjectionResolver
    {
        /// <summary>
        /// Resolves direct read-only HTTP(S) scalar bindings from already acquired exact captures.
        /// </summary>
        /// <remarks>
        /// The caller supplies authorized publication facts. This method does not retrieve sources or forms.
        /// </remarks>
        public ValueTask<WotConversionResult<WotDocument>> ResolveCapturedCompositionAsync(
            WotDocument document,
            ArrayOf<WotCapturedProjectionSource> sources,
            CancellationToken cancellationToken = default)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            return new ValueTask<WotConversionResult<WotDocument>>(
                ResolveCapturedComposition(document, sources, cancellationToken));
        }

        private WotConversionResult<WotDocument> ResolveCapturedComposition(
            WotDocument document, ArrayOf<WotCapturedProjectionSource> captures, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var diagnostics = new List<WotDiagnostic>();
            JsonElement root = document.RootElement;
            if (!WotProjection.IsProjection(document) ||
                !HasOnlyCapturedMembers(root, s_capturedPlanTerms) ||
                !HasCapturedContext(root) ||
                !HasCapturedSecurity(root) ||
                !HasCapturedPlanType(root))
            {
                return Fail(WotDiagnosticCode.UnsupportedSchema, "Captured composition requires a canonical TD plan.");
            }
            var projection = WotProjection.Parse(document, diagnostics);
            if (projection is null || HasErrors(diagnostics))
            {
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
            if (projection.ResultKind != WotDocumentKind.ThingDescription ||
                projection.References.Count != 0 ||
                projection.LocalAffordances.Count != 1 ||
                projection.LocalAffordances[0].AffordanceKind != WotAffordanceKind.Property ||
                !HasCapturedString(root, "base", out string hostBase) ||
                !Uri.TryCreate(hostBase, UriKind.Absolute, out Uri? host) ||
                host.Scheme is not ("http" or "https") ||
                !string.IsNullOrEmpty(host.UserInfo) ||
                !root.TryGetProperty("wot:projects", out JsonElement manifest) ||
                manifest.ValueKind != JsonValueKind.Array ||
                manifest.GetArrayLength() != projection.Sources.Count)
            {
                return Fail(WotDiagnosticCode.UnsupportedSchema,
                    "Captured composition requires one read-only object and a declared HTTP(S) host base.");
            }
            WotProjectionLocalAffordance owner = projection.LocalAffordances[0];
            JsonElement schema = owner.Definition;
            if (!HasOnlyCapturedMembers(schema, s_capturedObjectTerms) ||
                !HasCapturedValue(schema, "type", "object") ||
                !schema.TryGetProperty("readOnly", out JsonElement readOnly) ||
                readOnly.ValueKind != JsonValueKind.True ||
                !schema.TryGetProperty("properties", out JsonElement fields) ||
                !HasOnlyCapturedMembers(fields) ||
                !schema.TryGetProperty("forms", out JsonElement forms) ||
                forms.ValueKind != JsonValueKind.Array ||
                forms.GetArrayLength() != 1 ||
                !HasOnlyCapturedMembers(forms[0], s_capturedFormTerms) ||
                !HasCapturedString(forms[0], "href", out string formPath) ||
                !formPath.All(value =>
                    value is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_') ||
                !HasCapturedValue(forms[0], "op", "readproperty") ||
                !HasCapturedValue(forms[0], "contentType", "application/json") ||
                !ValidateHostForm(forms[0], hostBase))
            {
                return Fail(WotDiagnosticCode.UnsupportedSchema,
                    "Captured composition needs a read-only object with one host readproperty JSON Form.");
            }
            if (captures.Count > m_options.MaxResolverDocuments ||
                fields.EnumerateObject().Count() > m_options.MaxNodeCount)
            {
                return Fail(WotDiagnosticCode.TraversalBudgetExhausted, "Captured composition exceeds its limits.");
            }
            var byUri = new Dictionary<string, WotCapturedProjectionSource>(StringComparer.Ordinal);
            var identities = new HashSet<string>(StringComparer.Ordinal);
            long remainingBytes = m_options.MaxResolverTotalBytes;
            foreach (WotCapturedProjectionSource capture in captures)
            {
                if (capture is null ||
                    !WotProjection.IsAbsoluteIri(capture.Location) ||
                    capture.Location.Contains('#', StringComparison.Ordinal) ||
                    capture.Captured.ThingId is not string identity ||
                    !identities.Add(identity) ||
                    !byUri.TryAdd(capture.Location, capture))
                {
                    return Fail(WotDiagnosticCode.ProjectionSourceUnresolved,
                        "A capture must have a unique absolute URI without a fragment and a unique Thing identity.",
                        capture?.Location);
                }
                remainingBytes -= capture.Acquired.Content.Length;
                if (remainingBytes < 0 || capture.Acquired.Content.Length > m_options.MaxJsonDocumentSize)
                {
                    return Fail(WotDiagnosticCode.TraversalBudgetExhausted,
                        "Captured source bytes exceed the configured size limit.", capture.Location);
                }
            }

            var closure = new CapturedScalarClosure(byUri, document.Id, m_options.MaxNodeCount);
            var sources = new Dictionary<string, CapturedScalarImage>(StringComparer.Ordinal);
            var manifestLocations = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < projection.Sources.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WotProjectionManifestSource source = projection.Sources[index];
                JsonElement entry = manifest[index];
                if (!HasOnlyCapturedMembers(entry, s_capturedManifestTerms) ||
                    source.MediaType != "application/td+json" ||
                    source.SourceDigest is not string digest ||
                    !manifestLocations.Add(source.Href) ||
                    !byUri.TryGetValue(source.Href, out WotCapturedProjectionSource? capture))
                {
                    return Fail(WotDiagnosticCode.ProjectionSourceUnresolved,
                        "Each manifest entry must identify an exact captured TD and declare its pin.", source.Href);
                }
                if (!TryReadCapturedScalarImage(capture, entry, digest, diagnostics, out CapturedScalarImage image))
                {
                    return new WotConversionResult<WotDocument>(null, diagnostics);
                }
                closure.UsedLocations.Add(source.Href);
                sources.Add(source.SourceName, image);
            }

            JsonObject view = CloneObject(root);
            var outputOwner = (JsonObject)view["properties"]![owner.Name]!;
            var outputFields = (JsonObject)outputOwner["properties"]!;
            foreach (JsonProperty field in fields.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                JsonElement binding = field.Value;
                string destination = "/properties/" +
                    EscapePointer(owner.Name) +
                    "/properties/" +
                    EscapePointer(field.Name);
                if (!HasOnlyCapturedMembers(binding, s_capturedBindingTerms))
                {
                    return Fail(WotDiagnosticCode.UnsupportedSchema,
                        "A captured binding contains an unsupported or duplicate member.", destination);
                }
                JsonElement aliasOwner = binding.TryGetProperty("wot:sourceName", out _) ? binding : schema;
                if (!HasCapturedString(binding, "wot:sourceProperty", out string pointer) ||
                    !TryReadCapturedPropertyPointer(pointer, out string name) ||
                    !HasCapturedString(aliasOwner, "wot:sourceName", out string alias) ||
                    !sources.TryGetValue(alias, out CapturedScalarImage source))
                {
                    return Fail(WotDiagnosticCode.ProjectionSourceUnresolved,
                        "A binding must select an exact captured property by alias and direct pointer.", destination);
                }
                if (!TrySelectCapturedScalar(closure, source, name, destination, diagnostics, cancellationToken,
                    out CapturedScalar definition))
                {
                    return new WotConversionResult<WotDocument>(null, diagnostics);
                }
                if (!HasCapturedValue(binding, "type", definition.Type) ||
                    (binding.TryGetProperty("const", out JsonElement authored) &&
                        !SameCapturedConstant(definition.Constant, authored)))
                {
                    return Fail(WotDiagnosticCode.UnsupportedSchema,
                        "A binding must agree with the captured boolean or string constant.", destination);
                }
                var target = (JsonObject)outputFields[field.Name]!;
                target.Remove("wot:sourceName");
                target.Remove("wot:sourceProperty");
                target["wot:resolvedFrom"] = definition.Origin;
            }
            if (closure.Links.Count == 0 || !CapturedRequiredMembersExist(schema, fields))
            {
                return Fail(WotDiagnosticCode.UnsupportedSchema,
                    "Captured composition needs direct bindings for its declared required fields.");
            }
            if (closure.UsedLocations.Count != byUri.Count)
            {
                return Fail(WotDiagnosticCode.ProjectionSourceUnresolved,
                    "A supplied capture is not in the exact selected or pinned closure.");
            }
            view["@type"] = "Thing";
            view.Remove("wot:projects");
            outputOwner.Remove("wot:sourceName");
            outputOwner["forms"]![0]!["href"] = ResolveHref(hostBase, forms[0].GetProperty("href").GetString()!);
            var links = new JsonArray();
            foreach ((string location, string digest) in closure.Links)
            {
                links.Add(new JsonObject
                {
                    ["rel"] = "wot:resolvedSource",
                    ["href"] = location,
                    ["wot:sourceDigest"] = digest
                });
            }
            view["links"] = links;
            try
            {
#pragma warning disable CA2000 // The returned result transfers document ownership to the caller.
                return new WotConversionResult<WotDocument>(WotDocument.Parse(Serialize(view), m_options), diagnostics);
#pragma warning restore CA2000
            }
            catch (Exception exception) when (exception is JsonException or FormatException)
            {
                return Fail(WotDiagnosticCode.ValidationError, "The captured view is invalid: " + exception.Message);
            }

            WotConversionResult<WotDocument> Fail(WotDiagnosticCode code, string message, string? location = null)
            {
                AddError(diagnostics, code, message, location);
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
        }

        private bool TryReadCapturedScalarImage(WotCapturedProjectionSource capture, JsonElement entry, string digest,
            List<WotDiagnostic> diagnostics, out CapturedScalarImage image)
        {
            image = default;
            if (entry.TryGetProperty("wot:minVersion", out JsonElement floorTerm) &&
                floorTerm.ValueKind != JsonValueKind.String)
            {
                return Fail(WotDiagnosticCode.ProjectionManifestInvalid,
                    "The capture revision floor must be a string.");
            }
            string? floor = floorTerm.ValueKind == JsonValueKind.String ? floorTerm.GetString() : null;
            WotConversionResult<WotResolverResult> admitted;
            try
            {
                if (capture.Captured.Profile == WotSourceVersionProfile.Incremental &&
                    HasCapturedString(entry, "wot:compatibilityLine", out string line))
                {
                    admitted = WotResolverResult.AdmitCapturedIncrementalThing(
                        capture.Captured, capture.Supplied, capture.Acquired, line, floor);
                }
                else if (capture.Captured.Profile == WotSourceVersionProfile.SemVer &&
                    !entry.TryGetProperty("wot:compatibilityLine", out _))
                {
                    admitted = WotResolverResult.AdmitCapturedSemVerThing(
                        capture.Captured, capture.Supplied, capture.Acquired, WotDocumentKind.ThingDescription,
                        floor, capture.RejectSemVerPrerelease);
                }
                else
                {
                    return Fail(WotDiagnosticCode.ProjectionManifestInvalid,
                        "The compatibility line must be declared for Incremental captures and omitted for SemVer.");
                }
            }
            catch (ArgumentException exception) when (exception.ParamName is "requiredLine" or "minimumRevision")
            {
                return Fail(WotDiagnosticCode.ProjectionManifestInvalid, exception.Message);
            }
            if (!admitted.Success || admitted.Value is not WotResolverResult result)
            {
                foreach (WotDiagnostic diagnostic in admitted.Diagnostics)
                {
                    diagnostics.Add(new WotDiagnostic(diagnostic.Severity, diagnostic.Code, diagnostic.Message,
                        diagnostic.Location ?? new WotLocation(reference: capture.Location)));
                }
                return false;
            }
            if (!VerifyDigest(result.Content, digest))
            {
                return Fail(WotDiagnosticCode.ProjectionDigestMismatch,
                    "The manifest pin does not match the admitted captured TD bytes.");
            }
            try
            {
                using var document = WotDocument.Parse(result.Content, m_options);
                bool nestedPlan = WotProjection.IsProjection(document);
                if (!IsCapturedImage(document, capture, result, nestedPlan))
                {
                    return Fail(WotDiagnosticCode.ProjectionSourceUnresolved,
                        "The admitted bytes must identify the captured TD and revision.");
                }
                image = new CapturedScalarImage(
                    capture.Location, digest.ToLowerInvariant(), document.RootElement.Clone(), nestedPlan,
                    nestedPlan ? result.Content : default);
                return true;
            }
            catch (Exception exception) when (exception is JsonException or FormatException)
            {
                return Fail(WotDiagnosticCode.MalformedJson, "The captured TD is invalid: " + exception.Message);
            }

            bool Fail(WotDiagnosticCode code, string message)
            {
                AddError(diagnostics, code, message, capture.Location);
                return false;
            }
        }

        private static bool RejectUncapturedMemberBindings(
            WotProjection projection, List<WotDiagnostic> diagnostics, CancellationToken cancellationToken)
        {
            var pending = new Stack<(JsonElement Schema, string Pointer)>();
            foreach (WotProjectionLocalAffordance property in projection.LocalAffordances)
            {
                if (property.AffordanceKind == WotAffordanceKind.Property)
                {
                    pending.Push((property.Definition, "/properties/" + EscapePointer(property.Name)));
                }
            }
            while (pending.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (JsonElement Schema, string Pointer) current = pending.Pop();
                if (current.Schema.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                if (current.Schema.TryGetProperty("wot:sourceProperty", out _) ||
                    current.Schema.TryGetProperty("wot:repeatByDeclaration", out _))
                {
                    AddError(diagnostics, WotDiagnosticCode.UnsupportedSchema,
                        "A composed member requires verified captured source inputs.", current.Pointer);
                    return false;
                }
                if (current.Schema.TryGetProperty("properties", out JsonElement members) &&
                    members.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty member in members.EnumerateObject())
                    {
                        pending.Push((member.Value, current.Pointer + "/properties/" + EscapePointer(member.Name)));
                    }
                }
                if (current.Schema.TryGetProperty("items", out JsonElement items))
                {
                    pending.Push((items, current.Pointer + "/items"));
                }
            }
            return true;
        }

        private static bool HasCapturedContext(JsonElement root)
        {
            return root.TryGetProperty("@context", out JsonElement context) &&
                ((context.ValueKind == JsonValueKind.String && context.GetString() == WotVocabulary.CommonContext) ||
                    (context.ValueKind == JsonValueKind.Array &&
                        context.GetArrayLength() == 2 &&
                        context[0].ValueKind == JsonValueKind.String &&
                        context[0].GetString() == WotVocabulary.WotContext &&
                        HasOnlyCapturedMembers(context[1], s_capturedContextTerms) &&
                        HasCapturedValue(context[1], "wot", WotVocabulary.CommonNamespace) &&
                        (!context[1].TryGetProperty("uav", out _) ||
                            HasCapturedValue(context[1], "uav", WotVocabulary.VocabularyNamespace))));
        }

        private static bool HasCapturedSecurity(JsonElement root)
        {
            return HasCapturedString(root, "security", out string name) &&
                root.TryGetProperty("securityDefinitions", out JsonElement definitions) &&
                HasOnlyCapturedMembers(definitions) &&
                definitions.EnumerateObject().Count() == 1 &&
                definitions.TryGetProperty(name, out JsonElement scheme) &&
                HasOnlyCapturedMembers(scheme, s_capturedSchemeTerms) &&
                HasCapturedValue(scheme, "scheme", "nosec");
        }

        private static bool HasOnlyCapturedMembers(JsonElement value, string[]? allowed = null)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty member in value.EnumerateObject())
            {
                if (!names.Add(member.Name) || (allowed is not null && Array.IndexOf(allowed, member.Name) < 0))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool HasCapturedString(JsonElement owner, string term, out string text)
        {
            text = string.Empty;
            if (owner.TryGetProperty(term, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String &&
                value.GetString() is { Length: > 0 } candidate)
            {
                text = candidate;
                return true;
            }
            return false;
        }

        private static bool HasCapturedValue(JsonElement owner, string term, string? expected)
        {
            return HasCapturedString(owner, term, out string text) && text == expected;
        }

        private static bool TryReadCapturedPropertyPointer(string pointer, out string name)
        {
            const string prefix = "/properties/";
            name = string.Empty;
            if (!pointer.StartsWith(prefix, StringComparison.Ordinal) || pointer.Length == prefix.Length)
            {
                return false;
            }
            for (int index = prefix.Length; index < pointer.Length; index++)
            {
                if (pointer[index] == '/' ||
                    (pointer[index] == '~' && (++index >= pointer.Length || pointer[index] is not ('0' or '1'))))
                {
                    return false;
                }
            }
            name = UnescapeAffordanceName(pointer[prefix.Length..]);
            return true;
        }

        private static bool CapturedRequiredMembersExist(JsonElement schema, JsonElement fields)
        {
            if (!schema.TryGetProperty("required", out JsonElement required))
            {
                return true;
            }
            if (required.ValueKind != JsonValueKind.Array)
            {
                return false;
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement element in required.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String ||
                    element.GetString() is not string name ||
                    !names.Add(name) ||
                    !fields.TryGetProperty(name, out _))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsCapturedScalar(JsonElement definition, out string type, out JsonElement value)
        {
            type = string.Empty;
            value = default;
            if (!HasOnlyCapturedMembers(definition, s_capturedScalarTerms) ||
                !definition.TryGetProperty("const", out value) ||
                (definition.TryGetProperty("readOnly", out JsonElement readOnly) &&
                    readOnly.ValueKind != JsonValueKind.True))
            {
                return false;
            }
            type = value.ValueKind switch
            {
                JsonValueKind.String => "string",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                _ => string.Empty
            };
            return type.Length != 0 && HasCapturedValue(definition, "type", type);
        }

        private static bool SameCapturedConstant(JsonElement left, JsonElement right)
        {
            return left.ValueKind == right.ValueKind &&
                (left.ValueKind != JsonValueKind.String || left.GetString() == right.GetString());
        }

        private readonly record struct CapturedScalarImage(
            string Location, string Digest, JsonElement Root, bool IsPlan, ReadOnlyMemory<byte> PlanBytes)
        {
            public JsonElement Properties => Root.GetProperty("properties");
        }

        private static readonly string[] s_capturedPlanTerms =
            ["@context", "@type", "id", "title", "description", "base", "security", "securityDefinitions", "properties",
                "wot:projects", "wot:scenario"];

        private static readonly string[] s_capturedManifestTerms =
            ["wot:sourceName", "href", "type", "wot:sourceDigest", "wot:compatibilityLine", "wot:minVersion"];

        private static readonly string[] s_capturedImageTerms =
            ["@context", "@type", "id", "title", "description", "base", "version", "properties",
                "security", "securityDefinitions", "links"];

        private static readonly string[] s_capturedNestedTerms =
            ["@context", "@type", "id", "title", "description", "base", "version", "properties",
                "security", "securityDefinitions", "wot:projects", "wot:scenario"];

        private static readonly string[] s_capturedObjectTerms =
            ["type", "readOnly", "properties", "required", "forms", "wot:sourceName", "title", "description"];

        private static readonly string[] s_capturedBindingTerms =
            ["type", "const", "wot:sourceName", "wot:sourceProperty", "title", "description"];

        private static readonly string[] s_capturedScalarTerms =
            ["type", "const", "readOnly", "title", "description", "wot:resolvedFrom"];

        private static readonly string[] s_capturedFormTerms = ["href", "op", "contentType"];
        private static readonly string[] s_capturedContextTerms = ["wot", "uav"];
        private static readonly string[] s_capturedSchemeTerms = ["scheme"];
        private static readonly string[] s_capturedVersionTerms = ["instance"];
    }
}
