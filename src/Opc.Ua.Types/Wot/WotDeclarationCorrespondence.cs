// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// Verifies declaration correspondence for direct TD occurrences against supplied offline evidence.
    /// </summary>
    public static class WotDeclarationCorrespondence
    {
        /// <summary>
        /// An exact document representation identified by location and a SHA-256 digest of its received bytes.
        /// </summary>
        /// <param name="Location">The absolute document location without a fragment.</param>
        /// <param name="Sha256">The SHA-256 digest as hexadecimal text.</param>
        public sealed record DocumentPin(Uri Location, string Sha256)
        {
            /// <summary>
            /// Compares pins by complete location and SHA-256 digest, not the weaker URI object equality.
            /// </summary>
            public bool Equals(DocumentPin? other)
            {
                return other is not null &&
                    string.Equals(LocationIdentity, other.LocationIdentity, StringComparison.Ordinal) &&
                    string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase);
            }

            /// <inheritdoc/>
            public override int GetHashCode()
            {
                return HashCode.Combine(
                    StringComparer.Ordinal.GetHashCode(LocationIdentity ?? string.Empty),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(Sha256 ?? string.Empty));
            }

            /// <summary>
            /// Gets the complete location spelling used by the verifier.
            /// </summary>
            private string? LocationIdentity => Location is { IsAbsoluteUri: true }
                ? Location.AbsoluteUri
                : Location?.OriginalString;
        }

        /// <summary>
        /// Authority for one occurrence and its applicable direct parent model.
        /// </summary>
        /// <remarks>
        /// The caller establishes the applicable parent and assignment after evaluating the effective model and
        /// native constraints. This verifier does not establish that authority from compatible types, names,
        /// links, or an empty lookup. It accepts only declarations stored directly in this parent representation.
        /// </remarks>
        /// <param name="Occurrence">The admitted TD representation the authority evaluated.</param>
        /// <param name="OccurrencePointer">The canonical pointer to the evaluated direct TD affordance.</param>
        /// <param name="Parent">The exact applicable parent model.</param>
        /// <param name="ParentUtf8">The received bytes of the parent model.</param>
        /// <param name="ApplicableDeclarationPointers">
        /// The complete established set, including an explicit empty array for an allowed unassigned occurrence.
        /// A null array is unresolved and cannot authorize any assertion.
        /// </param>
        public sealed record ParentAuthority(
            DocumentPin Occurrence,
            string OccurrencePointer,
            DocumentPin Parent,
            ByteString ParentUtf8,
            ArrayOf<string> ApplicableDeclarationPointers);

        /// <summary>
        /// Evidence for the concrete Object reached by an authored forward component link.
        /// </summary>
        /// <param name="Component">The exact admitted child TD representing the Object occurrence.</param>
        /// <param name="ComponentUtf8">The received bytes of the child TD.</param>
        /// <param name="Parent">The applicable parent model and assignment for an authored assertion.</param>
        public sealed record ComponentAuthority(
            DocumentPin Component, ByteString ComponentUtf8, ParentAuthority? Parent = null);

        /// <summary>
        /// The disposition of an occurrence's correspondence assertion.
        /// </summary>
        public enum Assertion
        {
            /// <summary>
            /// No assertion was authored. No assignment was verified.
            /// </summary>
            Omitted,

            /// <summary>
            /// The explicit assertion of no assignment was verified against the supplied authority.
            /// </summary>
            Empty,

            /// <summary>
            /// The authored assignment was verified against the supplied authority.
            /// </summary>
            Represented
        }

        /// <summary>
        /// An immutable occurrence fact, independent of the input JSON documents and byte buffers.
        /// </summary>
        public sealed class Fact
        {
            /// <summary>
            /// Creates a result after correspondence verification.
            /// </summary>
            internal Fact(
                DocumentPin occurrence, string occurrencePointer, DocumentPin? parent, ArrayOf<string> pointers,
                DocumentPin? component)
            {
                Occurrence = occurrence;
                OccurrencePointer = occurrencePointer;
                Parent = parent;
                DeclarationPointers = pointers;
                Component = component;
            }

            /// <summary>
            /// The exact occurrence document consumed by the verifier.
            /// </summary>
            public DocumentPin Occurrence { get; }

            /// <summary>
            /// The pointer to the occurrence within that document.
            /// </summary>
            public string OccurrencePointer { get; }

            /// <summary>
            /// The exact applicable parent model, or null when the assertion is omitted.
            /// </summary>
            public DocumentPin? Parent { get; }

            /// <summary>
            /// The exact child TD reached by a verified forward component link, or null for a direct affordance.
            /// </summary>
            public DocumentPin? Component { get; }

            /// <summary>
            /// Canonical declaration pointers in the parent, in ordinal order with no priority.
            /// A null array denotes omission, not a verified empty assignment.
            /// </summary>
            public ArrayOf<string> DeclarationPointers { get; }

            /// <summary>
            /// Distinguishes omission from a verified empty or represented assignment.
            /// </summary>
            public Assertion State => DeclarationPointers.IsNull
                ? Assertion.Omitted
                : DeclarationPointers.IsEmpty ? Assertion.Empty : Assertion.Represented;
        }

        /// <summary>
        /// Reads and verifies the assertion on a direct TD property, action, or event.
        /// </summary>
        /// <param name="occurrence">The admitted occurrence document.</param>
        /// <param name="occurrenceLocation">The occurrence location and base for relative document references.</param>
        /// <param name="occurrencePointer">The canonical pointer to the direct affordance.</param>
        /// <param name="authority">The applicable parent evidence, required for any authored assertion.</param>
        /// <param name="limits">The limits for parsing the supplied parent model.</param>
        /// <returns>The occurrence fact, or diagnostics without a fact when verification fails.</returns>
        public static WotConversionResult<Fact> VerifyDirectAffordance(
            WotDocument occurrence,
            Uri occurrenceLocation,
            string occurrencePointer,
            ParentAuthority? authority = null,
            WotNodeSetConverterOptions? limits = null)
        {
            _ = occurrence ?? throw new ArgumentNullException(nameof(occurrence));
            _ = occurrenceLocation ?? throw new ArgumentNullException(nameof(occurrenceLocation));
            _ = occurrencePointer ?? throw new ArgumentNullException(nameof(occurrencePointer));

            if (!IsOccurrenceDocument(occurrence, occurrenceLocation) ||
                !TryReadDirectAffordance(occurrence, occurrencePointer, out string kind, out JsonElement affordance))
            {
                return Fail("The occurrence must be a direct TD affordance at an absolute document location.",
                    occurrencePointer);
            }

            return VerifyOccurrence(occurrence, occurrenceLocation, occurrencePointer, affordance,
                kind, authority, limits, component: null);
        }

        /// <summary>
        /// Verifies a direct forward component link to a supplied Object TD and its correspondence assertion.
        /// </summary>
        /// <remarks>
        /// This verifies standard HasComponent relations and supported concrete standard subtypes only.
        /// The caller supplies the admitted child Object and the result of evaluating its applicable
        /// parent model; this method does not infer or resolve types, traverse links, or open documents.
        /// </remarks>
        /// <param name="occurrence">The admitted source TD hosting the link.</param>
        /// <param name="occurrenceLocation">The source location and base for relative document references.</param>
        /// <param name="occurrencePointer">
        /// The canonical pointer to an entry in the source TD's root links array.
        /// </param>
        /// <param name="authority">Evidence for the child and, if asserted, its declaration correspondence.</param>
        /// <param name="limits">The limits for parsing the supplied documents.</param>
        /// <returns>The same immutable occurrence fact used for direct affordances, including the child pin.</returns>
        public static WotConversionResult<Fact> VerifyForwardComponent(
            WotDocument occurrence,
            Uri occurrenceLocation,
            string occurrencePointer,
            ComponentAuthority authority,
            WotNodeSetConverterOptions? limits = null)
        {
            _ = occurrence ?? throw new ArgumentNullException(nameof(occurrence));
            _ = occurrenceLocation ?? throw new ArgumentNullException(nameof(occurrenceLocation));
            _ = occurrencePointer ?? throw new ArgumentNullException(nameof(occurrencePointer));
            _ = authority ?? throw new ArgumentNullException(nameof(authority));

            if (!IsOccurrenceDocument(occurrence, occurrenceLocation) ||
                !TryReadRootLink(occurrence, occurrencePointer, out JsonElement link) ||
                !IsForwardComponentLink(occurrence, link, out string href) ||
                CountMember(link, DeclarationMember) != 0 ||
                !TryResolveDocumentRoot(occurrenceLocation, href, out Uri? linkedLocation))
            {
                return Fail("The occurrence must be a forward component link to a TD root.", occurrencePointer);
            }
            if (authority.Component is not { } supplied ||
                !IsDocumentLocation(supplied.Location) ||
                SameLocation(occurrenceLocation, supplied.Location) ||
                !SameLocation(linkedLocation, supplied.Location))
            {
                return Fail("The link does not name the supplied child TD at its exact location.",
                    occurrencePointer + "/href", WotDiagnosticCode.UnresolvedTypeBinding);
            }

            limits ??= new WotNodeSetConverterOptions();
            limits.Validate();
            using WotDocument? child = ReadPinnedDocument(supplied, authority.ComponentUtf8, limits,
                out DocumentPin? pin, out WotDiagnosticCode code, out string error);
            if (child is null)
            {
                return Fail("Child " + error, occurrencePointer + "/href", code);
            }
            if (!IsOrdinaryDocument(child, WotDocumentKind.ThingDescription) ||
                HasNonObjectAnnotation(child) ||
                CountMember(child.RootElement, Term) != 0)
            {
                return Fail("The supplied child must be an Object TD with correspondence on the parent link.",
                    occurrencePointer + "/href");
            }
            return VerifyOccurrence(occurrence, occurrenceLocation, occurrencePointer, link,
                ComponentKind, authority.Parent, limits, pin);
        }

        /// <summary>
        /// Checks the source document role and location common to supported occurrence kinds.
        /// </summary>
        private static bool IsOccurrenceDocument(WotDocument occurrence, Uri location)
        {
            return IsDocumentLocation(location) && IsOrdinaryDocument(occurrence, WotDocumentKind.ThingDescription);
        }

        /// <summary>
        /// Verifies one assertion against the supplied applicable parent, independently of its carrier kind.
        /// </summary>
        private static WotConversionResult<Fact> VerifyOccurrence(
            WotDocument occurrence,
            Uri occurrenceLocation,
            string occurrencePointer,
            JsonElement carrier,
            string kind,
            ParentAuthority? authority,
            WotNodeSetConverterOptions? limits,
            DocumentPin? component)
        {
            string annotationPointer = occurrencePointer + "/" + Term;
            int annotations = CountMember(carrier, Term);
            var occurrencePin = new DocumentPin(occurrenceLocation, Digest(occurrence.Utf8Json.ToArray()));
            if (annotations == 0)
            {
                return new(new Fact(occurrencePin, occurrencePointer, null, default, component), []);
            }
            if (annotations != 1 || carrier.GetProperty(Term) is not { ValueKind: JsonValueKind.Array } authored)
            {
                return Fail("Declaration correspondence must be one array of reference strings.", annotationPointer);
            }
            if (authority is null ||
                authority.ApplicableDeclarationPointers.IsNull ||
                authority.Parent is null ||
                authority.Occurrence is null ||
                !IsDocumentLocation(authority.Parent.Location) ||
                !IsDocumentLocation(authority.Occurrence.Location) ||
                !SameLocation(authority.Occurrence.Location, occurrencePin.Location) ||
                !SameDigest(authority.Occurrence.Sha256, occurrencePin.Sha256) ||
                !string.Equals(occurrencePointer, authority.OccurrencePointer, StringComparison.Ordinal))
            {
                return Fail("Applicable parent and assignment evidence for this exact occurrence are required.",
                    annotationPointer, WotDiagnosticCode.UnresolvedTypeBinding);
            }

            limits ??= new WotNodeSetConverterOptions();
            limits.Validate();
            using WotDocument? model = ReadPinnedDocument(authority.Parent, authority.ParentUtf8, limits,
                out DocumentPin? parentPin, out WotDiagnosticCode code, out string error);
            if (model is null)
            {
                return Fail("Parent " + error, annotationPointer, code);
            }
            if (!IsOrdinaryDocument(model, WotDocumentKind.ThingModel))
            {
                return Fail("The pinned parent must be a Thing Model, not a Thing Description or projection.",
                    annotationPointer);
            }

            var pointers = new HashSet<string>(StringComparer.Ordinal);
            int index = 0;
            foreach (JsonElement reference in authored.EnumerateArray())
            {
                string itemPointer = annotationPointer + "/" + index.ToString(CultureInfo.InvariantCulture);
                if (reference.ValueKind != JsonValueKind.String ||
                    !TryResolveReference(occurrenceLocation, reference.GetString()!, out Uri? location,
                        out string pointer) ||
                    !SameLocation(location, authority.Parent.Location) ||
                    !IsDeclaration(model, pointer, kind))
                {
                    return Fail("The reference must select a unique declaration for this occurrence " +
                        "in the pinned parent.", itemPointer);
                }
                if (!pointers.Add(pointer))
                {
                    return Fail("Declaration correspondence contains a duplicate resolved reference.", itemPointer);
                }
                index++;
            }

            var applicable = new HashSet<string>(StringComparer.Ordinal);
            foreach (string pointer in authority.ApplicableDeclarationPointers)
            {
                if (pointer is null ||
                    !IsDeclaration(model, pointer, kind) ||
                    !applicable.Add(pointer))
                {
                    return Fail("The supplied assignment evidence contains an invalid or duplicate declaration.",
                        annotationPointer);
                }
            }
            if (!applicable.SetEquals(pointers))
            {
                return Fail("The assertion conflicts with the established assignment in the applicable model.",
                    annotationPointer);
            }

            return new(new Fact(occurrencePin, occurrencePointer, parentPin,
                pointers.OrderBy(pointer => pointer, StringComparer.Ordinal).ToArrayOf(), component), []);
        }

        /// <summary>
        /// Checks the exact bytes before parsing and returns a canonical pin for the checked representation.
        /// </summary>
        private static WotDocument? ReadPinnedDocument(
            DocumentPin supplied,
            ByteString utf8,
            WotNodeSetConverterOptions limits,
            out DocumentPin? pin,
            out WotDiagnosticCode code,
            out string error)
        {
            pin = null;
            if (utf8.Length > limits.MaxJsonDocumentSize)
            {
                code = WotDiagnosticCode.JsonDocumentTooLarge;
                error = "document exceeds the configured JSON byte limit.";
                return null;
            }
            byte[] bytes = utf8.Span.ToArray();
            string digest = Digest(bytes);
            if (!SameDigest(supplied.Sha256, digest))
            {
                code = WotDiagnosticCode.DigestMismatch;
                error = "document bytes do not match their SHA-256 pin.";
                return null;
            }
            try
            {
                pin = new DocumentPin(supplied.Location, digest);
                code = WotDiagnosticCode.None;
                error = string.Empty;
                return WotDocument.FromOwnedBytes(bytes, limits);
            }
            catch (Exception exception) when (exception is JsonException or FormatException)
            {
                pin = null;
                code = WotDiagnosticCode.MalformedJson;
                error = "document is not readable: " + exception.Message;
                return null;
            }
        }

        /// <summary>
        /// Resolves a document location and decodes its URI fragment once, before interpreting pointer escapes.
        /// </summary>
        private static bool TryResolveReference(
            Uri basis, string reference, [NotNullWhen(true)] out Uri? location, out string pointer)
        {
            location = null;
            pointer = string.Empty;
            int separator = reference.IndexOf('#', StringComparison.Ordinal);
            if (separator <= 0 || separator == reference.Length - 1)
            {
                return false;
            }
            ReadOnlySpan<char> fragment = reference.AsSpan(separator + 1);
            if (!TryResolveDocumentLocation(basis, reference[..separator], out location) ||
                !IsUriFragment(fragment) ||
                !CoreUtils.TryUnescapeUri(fragment, out string? decoded))
            {
                return false;
            }
            pointer = decoded;
            return true;
        }

        /// <summary>
        /// Resolves a link that identifies the root of a document, not a native NodeId or a nested item.
        /// </summary>
        private static bool TryResolveDocumentRoot(Uri basis, string href, [NotNullWhen(true)] out Uri? location)
        {
            location = null;
            int fragment = href.IndexOf('#', StringComparison.Ordinal);
            if (fragment >= 0 && fragment != href.Length - 1)
            {
                return false;
            }
            string documentLocation = fragment < 0 ? href : href[..fragment];
            return !WotPortableIdentity.IsPortableNodeId(documentLocation) &&
                TryResolveDocumentLocation(basis, documentLocation, out location);
        }

        /// <summary>
        /// Resolves against the supplied document base without using the Thing's interaction base.
        /// </summary>
        private static bool TryResolveDocumentLocation(
            Uri basis, string value, [NotNullWhen(true)] out Uri? location)
        {
            location = null;
            return value.Length != 0 &&
                Uri.IsWellFormedUriString(value, UriKind.RelativeOrAbsolute) &&
                Uri.TryCreate(basis, value, out location) &&
                IsDocumentLocation(location);
        }

        /// <summary>
        /// Checks RFC 3986 fragment characters before the shared strict UTF-8 percent decoder runs.
        /// </summary>
        private static bool IsUriFragment(ReadOnlySpan<char> fragment)
        {
            foreach (char character in fragment)
            {
                if (character is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')) &&
                    "-._~!$&'()*+,;=:@/?%".IndexOf(character, StringComparison.Ordinal) < 0)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Looks up a direct, unambiguous affordance using the original document and the shared pointer evaluator.
        /// </summary>
        private static bool TryReadDirectAffordance(
            WotDocument document, string pointer, out string kind, out JsonElement affordance)
        {
            kind = string.Empty;
            affordance = default;
            if (pointer.Length < 3 || pointer[0] != '/')
            {
                return false;
            }
            int separator = pointer.IndexOf('/', 1, StringComparison.Ordinal);
            if (separator < 0 || pointer.IndexOf('/', separator + 1, StringComparison.Ordinal) >= 0)
            {
                return false;
            }
            kind = pointer[1..separator];
            if (kind is not ("properties" or "actions" or "events") ||
                !document.RootElement.TryGetProperty(kind, out JsonElement map) ||
                map.ValueKind != JsonValueKind.Object ||
                CountMember(document.RootElement, kind) != 1)
            {
                return false;
            }
            string token = pointer[(separator + 1)..];
            string name = token.Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal);
            return string.Equals(token,
                    name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal),
                    StringComparison.Ordinal) &&
                CountMember(map, name) == 1 &&
                document.TryEvaluatePointer(pointer, out affordance) &&
                affordance.ValueKind == JsonValueKind.Object;
        }

        /// <summary>
        /// Selects a declaration of the carrier's kind in the exact applicable model.
        /// </summary>
        private static bool IsDeclaration(WotDocument model, string pointer, string kind)
        {
            if (kind != ComponentKind)
            {
                return TryReadDirectAffordance(model, pointer, out string declarationKind, out _) &&
                    kind == declarationKind;
            }
            const string suffix = "/" + DeclarationMember;
            return pointer.EndsWith(suffix, StringComparison.Ordinal) &&
                TryReadRootLink(model, pointer[..^suffix.Length], out JsonElement link) &&
                IsForwardComponentLink(model, link, out _) &&
                CountMember(link, DeclarationMember) == 1 &&
                link.TryGetProperty(DeclarationMember, out JsonElement declaration) &&
                WotNodeSetConverter.MapsComponentDeclaration(declaration) &&
                CountMember(declaration, "uav:browseName") == 1 &&
                CountMember(declaration, "uav:id") <= 1 &&
                CountMember(declaration, "uav:modellingRule") <= 1 &&
                WotPortableIdentity.TryResolveQualifiedName(
                    declaration.GetProperty("uav:browseName").GetString(), model, declaration, out _);
        }

        /// <summary>
        /// Selects an object at a canonical index of the root links array.
        /// </summary>
        private static bool TryReadRootLink(WotDocument document, string pointer, out JsonElement link)
        {
            link = default;
            const string prefix = "/links/";
            if (!pointer.StartsWith(prefix, StringComparison.Ordinal) ||
                !int.TryParse(pointer[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture,
                    out int index) ||
                pointer != prefix + index.ToString(CultureInfo.InvariantCulture) ||
                CountMember(document.RootElement, "links") != 1 ||
                document.RootElement.GetProperty("links").ValueKind != JsonValueKind.Array)
            {
                return false;
            }
            return document.TryEvaluatePointer(pointer, out link) && link.ValueKind == JsonValueKind.Object;
        }

        /// <summary>
        /// Checks the expanded forward relation and any accompanying portable ReferenceType identity.
        /// </summary>
        private static bool IsForwardComponentLink(WotDocument document, JsonElement link, out string href)
        {
            href = string.Empty;
            if (CountMember(link, "rel") != 1 ||
                CountMember(link, "href") != 1 ||
                CountMember(link, "uav:refId") > 1 ||
                link.GetProperty("rel") is not { ValueKind: JsonValueKind.String } rel ||
                link.GetProperty("href") is not { ValueKind: JsonValueKind.String } target ||
                target.GetString() is not { Length: > 0 } targetText ||
                !WotProjectionResolver.TryExpandSemanticIdentity(rel.GetString()!, document, link, string.Empty,
                    vocabulary: true, out string relation) ||
                !relation.StartsWith(WotVocabulary.OpcUaNamespace, StringComparison.Ordinal))
            {
                return false;
            }
            string name = relation[WotVocabulary.OpcUaNamespace.Length..];
            string referenceType = WotVocabulary.HasComponent;
            if (name != "HasComponent" && !WotVocabulary.TryGetHasComponentSubtype(name, out referenceType))
            {
                return false;
            }
            if (link.TryGetProperty("uav:refId", out JsonElement refId) &&
                (refId.ValueKind != JsonValueKind.String ||
                    !WotPortableIdentity.IsPortableNodeId(refId.GetString()) ||
                    !ExpandedNodeId.TryParse(refId.GetString()!, out ExpandedNodeId authored) ||
                    authored.NamespaceUri is not (null or WotVocabulary.OpcUaNamespace) ||
                    authored.InnerNodeId.ToString() != referenceType))
            {
                return false;
            }
            href = targetText;
            return true;
        }

        /// <summary>
        /// Detects an explicit non-Object native node-class annotation on a proposed child TD.
        /// </summary>
        private static bool HasNonObjectAnnotation(WotDocument document)
        {
            foreach (string token in document.TypeTokens)
            {
                if (WotProjectionResolver.TryExpandSemanticIdentity(token, document, document.RootElement,
                        string.Empty, vocabulary: true, out string identity) &&
                    identity.StartsWith(WotVocabulary.VocabularyNamespace, StringComparison.Ordinal) &&
                    identity != WotVocabulary.VocabularyNamespace + "object" &&
                    WotNodeSetConverter.IsNodeClassAnnotation(
                        "uav:" + identity[WotVocabulary.VocabularyNamespace.Length..]))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Requires an unambiguous document role and excludes unresolved projections.
        /// </summary>
        private static bool IsOrdinaryDocument(WotDocument document, WotDocumentKind kind)
        {
            if (document.Kind != kind || CountMember(document.RootElement, "@type") != 1)
            {
                return false;
            }
            foreach (string token in document.TypeTokens)
            {
                if (WotProjectionResolver.TryExpandSemanticIdentity(token, document, document.RootElement,
                        string.Empty, vocabulary: true, out string identity) &&
                    identity == WotVocabulary.CommonNamespace + "projection")
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Counts exact matches so duplicate JSON members are not taken as authoritative evidence.
        /// </summary>
        private static int CountMember(JsonElement owner, string name)
        {
            int count = 0;
            foreach (JsonProperty member in owner.EnumerateObject())
            {
                if (member.NameEquals(name))
                {
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Checks that the URI identifies an absolute document location rather than a member.
        /// </summary>
        private static bool IsDocumentLocation([NotNullWhen(true)] Uri? location)
        {
            return location is { IsAbsoluteUri: true } &&
                location.IsWellFormedOriginalString() &&
                location.Fragment.Length == 0;
        }

        /// <summary>
        /// Compares the full location, including the query, without consulting same-content documents.
        /// </summary>
        private static bool SameLocation(Uri left, Uri right)
        {
            return string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.Ordinal);
        }

        /// <summary>
        /// Compares hexadecimal digests independently of the case of their spelling.
        /// </summary>
        private static bool SameDigest(string? expected, string actual)
        {
            return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Hashes the original UTF-8 representation, not a canonicalized JSON serialization.
        /// </summary>
        private static string Digest(byte[] bytes)
        {
#if NET6_0_OR_GREATER
            byte[] hash = SHA256.HashData(bytes);
#else
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(bytes);
#endif
            return CoreUtils.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>
        /// Reports the pointer to a failed assertion without emitting a verified fact.
        /// </summary>
        private static WotConversionResult<Fact> Fail(
            string message, string pointer, WotDiagnosticCode code = WotDiagnosticCode.ValidationError)
        {
            return new(null,
                [new WotDiagnostic(WotDiagnosticSeverity.Error, code, message, WotLocation.FromPointer(pointer))]);
        }

        private const string Term = "uav:instanceOfDeclaration";
        private const string DeclarationMember = "uav:declaration";
        private const string ComponentKind = "component";
    }
}
