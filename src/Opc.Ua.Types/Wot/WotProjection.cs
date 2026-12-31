// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// A projection document: a Thing Description or Thing Model assembled
    /// from manifest-source selections and locally defined affordances.
    /// </summary>
    /// <remarks>
    /// See OPC 10101-2. A projection document names one or more source
    /// documents and states which of their affordances the view is assembled
    /// from, while also allowing complete affordance definitions owned by the
    /// projection itself.
    /// </remarks>
    public sealed class WotProjection
    {
        /// <summary>
        /// Gets the declared kind of the resolved document.
        /// </summary>
        public WotDocumentKind ResultKind { get; private set; }

        /// <summary>
        /// Gets the machine-readable purpose the view serves.
        /// </summary>
        /// <remarks>
        /// An absolute IRI. A projection document shall declare one: a view
        /// whose purpose is not machine-readable is not reusable, because a
        /// consumer cannot tell whether the view it found is the view it needs.
        /// </remarks>
        public string Scenario { get; private set; } = string.Empty;

        /// <summary>
        /// Gets the source manifest, in authored order.
        /// </summary>
        /// <remarks>
        /// Selection order follows this order, so it is significant.
        /// </remarks>
        public ArrayOf<WotProjectionManifestSource> Sources { get; private set; }

        /// <summary>
        /// Gets the enumerated selections, in the projection document's own
        /// member order within each affordance kind.
        /// </summary>
        public ArrayOf<WotProjectionReference> References { get; private set; }

        /// <summary>
        /// Gets the complete affordances defined by this projection document.
        /// </summary>
        public ArrayOf<WotProjectionLocalAffordance> LocalAffordances { get; private set; }

        /// <summary>
        /// Gets the <c>ua:Organizes</c> links, in authored order, that name the
        /// groups this view is shaped from.
        /// </summary>
        /// <remarks>
        /// See OPC 10101-2. Organizing is not selecting: these links carry
        /// through to the resolved view unchanged and their affordances stay
        /// in the groups that organize them.
        /// </remarks>
        public ArrayOf<WotOrganizingLink> OrganizingLinks { get; private set; }

        /// <summary>
        /// Determines whether a document is a projection document.
        /// </summary>
        /// <param name="document">The document to test.</param>
        /// <returns>
        /// <c>true</c> when the document carries <c>wot:projection</c> in its
        /// <c>@type</c>.
        /// </returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="document"/> is <c>null</c>.
        /// </exception>
        public static bool IsProjection(WotDocument document)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("@type", out JsonElement type) &&
                IsProjectionType(type);
        }

        /// <summary>
        /// Determines whether a JSON <c>@type</c> value carries the projection role.
        /// </summary>
        /// <param name="type">The string or array from the document's <c>@type</c> member.</param>
        /// <returns><c>true</c> when the value contains <c>wot:projection</c>.</returns>
        public static bool IsProjectionType(JsonElement type)
        {
            if (type.ValueKind == JsonValueKind.String)
            {
                return IsProjectionMarker(type.GetString());
            }
            if (type.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement token in type.EnumerateArray())
                {
                    if (token.ValueKind == JsonValueKind.String &&
                        IsProjectionMarker(token.GetString()))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Recognizes the compact and expanded spellings of the common projection role.
        /// </summary>
        internal static bool IsProjectionMarker(string? token)
        {
            return token == WotVocabulary.ProjectionAnnotation || token == WotVocabulary.CommonNamespace + "projection";
        }

        /// <summary>
        /// Reads the projection declared by a document, reporting every rule
        /// the document breaks.
        /// </summary>
        /// <param name="document">The projection document.</param>
        /// <param name="diagnostics">Receives the diagnostics.</param>
        /// <returns>
        /// The parsed projection, or <c>null</c> when the document is not a
        /// projection document or is too malformed to interpret.
        /// </returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="document"/> or <paramref name="diagnostics"/> is
        /// <c>null</c>.
        /// </exception>
        public static WotProjection? Parse(
            WotDocument document,
            List<WotDiagnostic> diagnostics)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (diagnostics is null)
            {
                throw new ArgumentNullException(nameof(diagnostics));
            }
            if (!IsProjection(document))
            {
                return null;
            }
            if (HasRetiredControls(document))
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error, WotDiagnosticCode.ProjectionManifestInvalid,
                    "A projection plan cannot carry retired projection controls."));
            }

            ArrayOf<WotProjectionManifestSource> sources = ReadSources(document, diagnostics);
            ArrayOf<WotProjectionReference> references = ReadReferences(
                document, diagnostics, out ArrayOf<WotProjectionLocalAffordance> locals);
            return new WotProjection
            {
                ResultKind = ReadResultKind(document, diagnostics),
                Scenario = ReadScenario(document, diagnostics),
                Sources = sources,
                References = references,
                LocalAffordances = locals,
                OrganizingLinks = ReadOrganizingLinks(document)
            };
        }

        /// <summary>
        /// Identifies obsolete plan controls for rejection, never for plan detection or kind inference.
        /// </summary>
        internal static bool HasRetiredControls(WotDocument document)
        {
            return document.TryGetUav("projectionKind", out _) || document.TryGetUav("projects", out _);
        }

        private static WotDocumentKind ReadResultKind(
            WotDocument document,
            List<WotDiagnostic> diagnostics)
        {
            var tokens = new List<string>();
            if (!document.RootElement.TryGetProperty("@type", out JsonElement types) ||
                !TryAppendTypeTokens(types, tokens))
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error, WotDiagnosticCode.ProjectionManifestInvalid,
                    "A projection plan's @type must be a non-empty string or an array of non-empty strings.",
                    new WotLocation(reference: "@type")));
                return WotDocumentKind.Unknown;
            }
            foreach (string token in tokens)
            {
                if (WotNodeSetConverter.IsNodeClassAnnotation(token))
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error, WotDiagnosticCode.ProjectionManifestInvalid,
                        "A projection plan must not claim another OPC UA NodeClass role.",
                        new WotLocation(reference: "@type")));
                    return WotDocumentKind.Unknown;
                }
            }
            bool isThingDescription = tokens.Contains("Thing");
            bool isThingModel = tokens.Contains("tm:ThingModel");
            if (isThingDescription == isThingModel)
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error, WotDiagnosticCode.ProjectionManifestInvalid,
                    "A projection plan's @type shall carry exactly one of the Thing or tm:ThingModel root roles.",
                    new WotLocation(reference: "@type")));
                return WotDocumentKind.Unknown;
            }
            return isThingModel ? WotDocumentKind.ThingModel : WotDocumentKind.ThingDescription;
        }

        private static string ReadScenario(
            WotDocument document,
            List<WotDiagnostic> diagnostics)
        {
            if (!document.RootElement.TryGetProperty("wot:scenario", out JsonElement scenario) ||
                scenario.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionScenarioMissing,
                    "A projection document shall declare wot:scenario as an " +
                    "absolute IRI naming the purpose the view serves."));
                return string.Empty;
            }
            string value = scenario.GetString() ?? string.Empty;
            if (!IsAbsoluteIri(value))
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionScenarioMissing,
                    $"The wot:scenario '{value}' is not an absolute IRI.",
                    new WotLocation(reference: value)));
            }
            return value;
        }

        private static ArrayOf<WotProjectionManifestSource> ReadSources(
            WotDocument document,
            List<WotDiagnostic> diagnostics)
        {
            if (!document.RootElement.TryGetProperty("wot:projects", out JsonElement projects) ||
                projects.ValueKind != JsonValueKind.Array ||
                projects.GetArrayLength() == 0)
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionManifestInvalid,
                    "A projection document shall declare a non-empty " +
                    "wot:projects manifest naming the documents it projects."));
                return default;
            }

            var sources = new List<WotProjectionManifestSource>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement entry in projects.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.ProjectionManifestInvalid,
                        "Every wot:projects entry shall be an object."));
                    continue;
                }
                WotProjectionManifestSource? source = ReadSource(entry, diagnostics);
                if (source is null)
                {
                    continue;
                }
                if (!names.Add(source.SourceName))
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.ProjectionManifestInvalid,
                        $"The wot:sourceName '{source.SourceName}' is declared " +
                        "more than once; it shall be unique in the manifest.",
                        new WotLocation(reference: source.SourceName)));
                    continue;
                }
                sources.Add(source);
            }
            return new ArrayOf<WotProjectionManifestSource>([.. sources]);
        }

        private static WotProjectionManifestSource? ReadSource(
            JsonElement entry,
            List<WotDiagnostic> diagnostics)
        {
            string? sourceName = GetString(entry, "wot:sourceName");
            string? href = GetString(entry, "href");
            string? mediaType = GetString(entry, "type");
            if (string.IsNullOrEmpty(sourceName) ||
                string.IsNullOrEmpty(href) ||
                string.IsNullOrEmpty(mediaType))
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionManifestInvalid,
                    "A wot:projects entry shall declare wot:sourceName, href " +
                    "and type."));
                return null;
            }
            if (!string.Equals(mediaType, ThingDescriptionMediaType, StringComparison.Ordinal) &&
                !string.Equals(mediaType, ThingModelMediaType, StringComparison.Ordinal))
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionManifestInvalid,
                    $"The source type '{mediaType}' shall be " +
                    $"'{ThingDescriptionMediaType}' or '{ThingModelMediaType}'.",
                    new WotLocation(reference: sourceName)));
                return null;
            }
            foreach (JsonProperty member in entry.EnumerateObject())
            {
                if (member.Name is "uav:sourceName" or "uav:routing" or "uav:selectAll" or "uav:select" or
                    "uav:namePrefix" or "uav:sourceDigest" or "uav:compatibilityLine" or "uav:minVersion" or
                    "tm:minVersion" or "td:minVersion")
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error, WotDiagnosticCode.ProjectionManifestInvalid,
                        $"The source manifest does not admit '{member.Name}'.",
                        new WotLocation(reference: sourceName)));
                }
            }

            WotProjectionRouting routing = WotProjectionRouting.Source;
            string? routingValue = ReadOptionalString(entry, "wot:routing", sourceName!, diagnostics);
            if (routingValue is not null)
            {
                if (string.Equals(routingValue, "projection", StringComparison.Ordinal))
                {
                    routing = WotProjectionRouting.Projection;
                }
                else if (!string.Equals(routingValue, "source", StringComparison.Ordinal))
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.ProjectionManifestInvalid,
                        $"The wot:routing '{routingValue}' shall be 'source' " +
                        "or 'projection'.",
                        new WotLocation(reference: sourceName)));
                }
            }

            string? digest = ReadOptionalString(entry, "wot:sourceDigest", sourceName!, diagnostics);
            if (digest is not null && !IsSha256Digest(digest))
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionManifestInvalid,
                    $"The wot:sourceDigest '{digest}' shall have the form " +
                    "sha-256:<hex>.",
                    new WotLocation(reference: sourceName)));
            }

            bool selectAll = false;
            if (entry.TryGetProperty("wot:selectAll", out JsonElement selectAllValue))
            {
                if (selectAllValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    selectAll = selectAllValue.ValueKind == JsonValueKind.True;
                }
                else
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.ProjectionSelectorInvalid,
                        "wot:selectAll shall be a boolean.",
                        new WotLocation(reference: sourceName)));
                }
            }

            return new WotProjectionManifestSource
            {
                SourceName = sourceName!,
                Href = href!,
                MediaType = mediaType!,
                Routing = routing,
                SourceDigest = digest,
                NamePrefix = ReadOptionalString(entry, "wot:namePrefix", sourceName!, diagnostics),
                SelectAll = selectAll,
                Filters = ReadFilters(entry, sourceName!, diagnostics)
            };
        }

        private static ArrayOf<WotProjectionFilter> ReadFilters(
            JsonElement entry,
            string sourceName,
            List<WotDiagnostic> diagnostics)
        {
            if (!entry.TryGetProperty("wot:select", out JsonElement select))
            {
                return default;
            }
            if (select.ValueKind != JsonValueKind.Array || select.GetArrayLength() == 0)
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionSelectorInvalid,
                    "wot:select shall be a non-empty array of filter objects.",
                    new WotLocation(reference: sourceName)));
                return default;
            }

            var filters = new List<WotProjectionFilter>();
            foreach (JsonElement filter in select.EnumerateArray())
            {
                if (filter.ValueKind != JsonValueKind.Object)
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.ProjectionSelectorInvalid,
                        "Every wot:select entry shall be an object.",
                        new WotLocation(reference: sourceName)));
                    continue;
                }
                WotProjectionFilter? parsed = ReadFilter(filter, sourceName, diagnostics);
                if (parsed is not null)
                {
                    filters.Add(parsed);
                }
            }
            return new ArrayOf<WotProjectionFilter>([.. filters]);
        }

        private static WotProjectionFilter? ReadFilter(
            JsonElement filter,
            string sourceName,
            List<WotDiagnostic> diagnostics)
        {
            WotAffordanceKind kind = WotAffordanceKind.Any;
            var typeTokens = new List<string>();
            bool valid = true;
            bool hasPredicate = false;

            foreach (JsonProperty member in filter.EnumerateObject())
            {
                hasPredicate = true;
                switch (member.Name)
                {
                    case "wot:affordanceKind":
                        if (!TryReadAffordanceKind(member.Value, out kind))
                        {
                            valid = false;
                            diagnostics.Add(new WotDiagnostic(
                                WotDiagnosticSeverity.Error,
                                WotDiagnosticCode.ProjectionSelectorInvalid,
                                "wot:affordanceKind shall be 'property', " +
                                "'action' or 'event'.",
                                new WotLocation(reference: sourceName)));
                        }
                        break;
                    case "@type":
                        if (!TryAppendTypeTokens(member.Value, typeTokens))
                        {
                            valid = false;
                            diagnostics.Add(new WotDiagnostic(
                                WotDiagnosticSeverity.Error,
                                WotDiagnosticCode.ProjectionSelectorInvalid,
                                "@type in a filter shall be a non-empty string or a non-empty array " +
                                "containing only non-empty strings.",
                                new WotLocation(reference: sourceName)));
                        }
                        break;
                    default:
                        // The predicate set is closed: a filter admits no key
                        // beyond the two above, so that it stays decidable by
                        // inspection.
                        valid = false;
                        diagnostics.Add(new WotDiagnostic(
                            WotDiagnosticSeverity.Error,
                            WotDiagnosticCode.ProjectionSelectorInvalid,
                            $"A wot:select filter shall not carry '{member.Name}'; " +
                            "only wot:affordanceKind and @type are admitted.",
                            new WotLocation(reference: sourceName)));
                        break;
                }
            }
            if (!hasPredicate)
            {
                valid = false;
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionSelectorInvalid,
                    "A wot:select filter shall declare at least one predicate.",
                    new WotLocation(reference: sourceName)));
            }

            return valid
                ? new WotProjectionFilter
                {
                    AffordanceKind = kind,
                    TypeTokens = new ArrayOf<string>([.. typeTokens]),
                    ContextOwner = filter
                }
                : null;
        }

        private static ArrayOf<WotProjectionReference> ReadReferences(
            WotDocument document,
            List<WotDiagnostic> diagnostics,
            out ArrayOf<WotProjectionLocalAffordance> localAffordances)
        {
            var references = new List<WotProjectionReference>();
            var locals = new List<WotProjectionLocalAffordance>();
            ReadReferences(document, document.Properties, WotAffordanceKind.Property,
                references, locals, diagnostics);
            ReadReferences(document, document.Actions, WotAffordanceKind.Action,
                references, locals, diagnostics);
            ReadReferences(document, document.Events, WotAffordanceKind.Event,
                references, locals, diagnostics);
            localAffordances = new ArrayOf<WotProjectionLocalAffordance>([.. locals]);
            return new ArrayOf<WotProjectionReference>([.. references]);
        }

        private static void ReadReferences(
            WotDocument document,
            IReadOnlyDictionary<string, JsonElement> affordances,
            WotAffordanceKind kind,
            List<WotProjectionReference> references,
            List<WotProjectionLocalAffordance> locals,
            List<WotDiagnostic> diagnostics)
        {
            foreach (KeyValuePair<string, JsonElement> affordance in affordances)
            {
                if (affordance.Value.ValueKind != JsonValueKind.Object)
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.ProjectionManifestInvalid,
                        $"The affordance '{affordance.Key}' shall be an object.",
                        new WotLocation(reference: affordance.Key)));
                    continue;
                }
                if (!affordance.Value.TryGetProperty("wot:ref", out JsonElement reference))
                {
                    locals.Add(new WotProjectionLocalAffordance
                    {
                        AffordanceKind = kind,
                        Name = affordance.Key,
                        Definition = affordance.Value
                    });
                    continue;
                }
                if (reference.ValueKind != JsonValueKind.String ||
                    !TryReadSelectorPointer(kind, reference.GetString()!, out string pointer))
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.ProjectionSelectorInvalid,
                        $"The wot:ref on '{affordance.Key}' must name a source document and a direct " +
                        $"/{MapName(kind)}/<name> pointer.",
                        new WotLocation(reference: affordance.Key)));
                    continue;
                }
                references.Add(new WotProjectionReference
                {
                    AffordanceKind = kind,
                    Name = affordance.Key,
                    Reference = reference.GetString()!,
                    Pointer = pointer,
                    Annotations = affordance.Value
                });
                ValidateAnnotations(document, kind, affordance.Key, affordance.Value, diagnostics);
            }
        }

        private static bool TryReadSelectorPointer(WotAffordanceKind kind, string reference, out string pointer)
        {
            pointer = string.Empty;
            int hash = reference.IndexOf('#', StringComparison.Ordinal);
            if (hash <= 0 || !Uri.IsWellFormedUriString(reference[..hash], UriKind.RelativeOrAbsolute))
            {
                return false;
            }
            ReadOnlySpan<char> fragment = reference.AsSpan(hash + 1);
            foreach (char ch in fragment)
            {
                if (ch is '#' or '\\' or '"' or '<' or '>' or '{' or '}' or '|' or '^' or '`' or '[' or ']' ||
                    char.IsWhiteSpace(ch) ||
                    char.IsControl(ch))
                {
                    return false;
                }
            }
            // RFC 6901 section 6: decode the URI fragment before splitting and unescaping tokens.
            string prefix = "/" + MapName(kind) + "/";
            if (!CoreUtils.TryUnescapeUri(fragment, out string? decoded) ||
                !decoded.StartsWith(prefix, StringComparison.Ordinal) ||
                decoded.Length == prefix.Length)
            {
                return false;
            }
            for (int i = prefix.Length; i < decoded.Length; i++)
            {
                if (decoded[i] == '/' ||
                    (decoded[i] == '~' && (++i == decoded.Length || decoded[i] is not ('0' or '1'))))
                {
                    return false;
                }
            }
            pointer = decoded;
            return true;
        }

        private static string MapName(WotAffordanceKind kind)
        {
            return kind switch
            {
                WotAffordanceKind.Action => "actions",
                WotAffordanceKind.Event => "events",
                _ => "properties"
            };
        }

        /// <summary>
        /// Checks standard and context-bound vendor annotations on an enumerated selector.
        /// </summary>
        /// <remarks>
        /// The closed set applies to imports only. A local affordance owns its schema.
        /// </remarks>
        private static void ValidateAnnotations(
            WotDocument document,
            WotAffordanceKind kind,
            string name,
            JsonElement affordance,
            List<WotDiagnostic> diagnostics)
        {
            bool hasSelector = false;
            foreach (JsonProperty member in affordance.EnumerateObject())
            {
                if (member.Name == "wot:ref")
                {
                    if (hasSelector)
                    {
                        diagnostics.Add(new WotDiagnostic(
                            WotDiagnosticSeverity.Error, WotDiagnosticCode.ProjectionSelectorInvalid,
                            $"The affordance '{name}' repeats its wot:ref selector.",
                            new WotLocation(reference: name)));
                    }
                    hasSelector = true;
                    continue;
                }
                if (member.Name == "uav:eventIdentityMode")
                {
                    if (kind != WotAffordanceKind.Event ||
                        member.Value.ValueKind != JsonValueKind.String ||
                        member.Value.GetString() is not ("local-re-emission" or "transparent-forwarding"))
                    {
                        diagnostics.Add(new WotDiagnostic(
                            WotDiagnosticSeverity.Error, WotDiagnosticCode.ProjectionAnnotationNotPermitted,
                            "Only an event selector may specify local-re-emission or transparent-forwarding.",
                            new WotLocation(reference: name)));
                    }
                    continue;
                }
                if (IsPermittedAnnotation(member.Name) ||
                    WotProjectionResolver.TryReadVendorAnnotation(document, affordance, member.Name, out _, out _))
                {
                    continue;
                }
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ProjectionAnnotationNotPermitted,
                    $"The projected affordance '{name}' shall not annotate " +
                    $"'{member.Name}'; a projection may restate only title, " +
                    "titles, description, descriptions, @type, " +
                    "eligible context-bound vendor keys and - under projection routing - forms, " +
                    "security and event identity mode.",
                    new WotLocation(reference: name)));
            }
        }

        /// <summary>
        /// Gets whether a member may appear beside <c>wot:ref</c> on a declared
        /// affordance.
        /// </summary>
        internal static bool IsPermittedAnnotation(string name)
        {
            return name is "uav:eventIdentityMode"
                or "title"
                or "titles"
                or "description"
                or "descriptions"
                or "@type"
                or "forms"
                or "security";
        }

        private static ArrayOf<WotOrganizingLink> ReadOrganizingLinks(WotDocument document)
        {
            var links = new List<WotOrganizingLink>();
            foreach (JsonElement link in document.Links)
            {
                if (link.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                string? rel = GetString(link, "rel");
                if (!string.Equals(rel, WotVocabulary.OrganizesRel, StringComparison.Ordinal))
                {
                    continue;
                }
                string? href = GetString(link, "href");
                if (string.IsNullOrEmpty(href))
                {
                    continue;
                }
                links.Add(new WotOrganizingLink
                {
                    Href = href!,
                    RefName = GetString(link, WotVocabulary.RefNameAnnotation) ?? string.Empty,
                    MediaType = GetString(link, "type") ?? string.Empty
                });
            }
            return new ArrayOf<WotOrganizingLink>([.. links]);
        }

        private static bool TryReadAffordanceKind(
            JsonElement value,
            out WotAffordanceKind kind)
        {
            kind = WotAffordanceKind.Any;
            if (value.ValueKind != JsonValueKind.String)
            {
                return false;
            }
            switch (value.GetString())
            {
                case "property":
                    kind = WotAffordanceKind.Property;
                    return true;
                case "action":
                    kind = WotAffordanceKind.Action;
                    return true;
                case "event":
                    kind = WotAffordanceKind.Event;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryAppendTypeTokens(JsonElement value, List<string> tokens)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                string? token = value.GetString();
                if (!string.IsNullOrEmpty(token))
                {
                    tokens.Add(token!);
                    return true;
                }
                return false;
            }
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            {
                return false;
            }
            foreach (JsonElement item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(item.GetString()))
                {
                    return false;
                }
                tokens.Add(item.GetString()!);
            }
            return true;
        }

        private static string? GetString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static string? ReadOptionalString(
            JsonElement element,
            string name,
            string sourceName,
            List<WotDiagnostic> diagnostics)
        {
            if (!element.TryGetProperty(name, out JsonElement value))
            {
                return null;
            }
            if (value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString()))
            {
                return value.GetString();
            }
            diagnostics.Add(new WotDiagnostic(
                WotDiagnosticSeverity.Error,
                WotDiagnosticCode.ProjectionManifestInvalid,
                $"{name} shall be a non-empty string when present.",
                new WotLocation(reference: sourceName)));
            return null;
        }

        /// <summary>
        /// Checks whether a value is a well-formed absolute IRI.
        /// </summary>
        internal static bool IsAbsoluteIri(string value)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out Uri? iri) && iri.IsWellFormedOriginalString();
        }

        /// <summary>
        /// Checks the syntax of a projection SHA-256 pin.
        /// </summary>
        internal static bool IsSha256Digest(string value)
        {
            const string prefix = "sha-256:";
            if (!value.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }
            int digits = value.Length - prefix.Length;
            if (digits != 64)
            {
                return false;
            }
            for (int ii = prefix.Length; ii < value.Length; ii++)
            {
                if (value[ii] is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// The conformance unit defined by OPC 10101-2 for projection-plan resolution.
        /// </summary>
        public const string ConformanceUnitName = "WoT-Projection";

        private const string ThingDescriptionMediaType = "application/td+json";
        private const string ThingModelMediaType = "application/tm+json";
    }
}
