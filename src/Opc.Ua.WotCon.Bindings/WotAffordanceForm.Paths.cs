// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Bindings
{
    /// <summary>
    /// An immutable description of a single WoT interaction-affordance form. It
    /// carries the affordance metadata and a reflection-free snapshot of the form
    /// and affordance JSON (cloned, so it is safe to retain on the immutable
    /// registry snapshot) together with the RFC 6901 JSON Pointer that locates the
    /// form in the originating document. Binders read protocol vocabulary terms
    /// from <see cref="FormElement"/>; the object performs no transport I/O.
    /// </summary>
    public sealed partial class WotAffordanceForm
    {
        /// <summary>
        /// Gets the captured original source Object identity.
        /// </summary>
        internal string? SourceCallReceiver { get; private init; }

        /// <summary>
        /// Gets the unambiguous endpoint that supplied the source Object identity.
        /// </summary>
        internal string? SourceCallEndpoint { get; private init; }

        /// <summary>
        /// Gets the diagnostic when source receiver authority cannot be captured.
        /// </summary>
        internal string? SourceCallError { get; private init; }

        /// <summary>
        /// Gets original action component ownership evidence retained before document detachment.
        /// </summary>
        internal string? SourceComponentOf { get; private init; }

        /// <summary>
        /// Gets the mode used to capture target identities from the original document.
        /// </summary>
        internal WotBindingProcessingMode? TargetCaptureMode { get; private init; }

        /// <summary>
        /// Gets the canonical form-level Call receiver captured for published processing.
        /// </summary>
        internal string? PublishedCallObjectId { get; private init; }

        /// <summary>
        /// Gets the published Call receiver capture error, if any.
        /// </summary>
        internal string? PublishedCallObjectIdError { get; private init; }

        /// <summary>
        /// Gets the form-level target NodeId resolved through the original document.
        /// </summary>
        internal string? CapturedFormNodeId { get; private init; }

        /// <summary>
        /// Gets the href target NodeId resolved through the original document.
        /// </summary>
        internal string? CapturedHrefNodeId { get; private init; }

        /// <summary>
        /// Gets whether the href target came from its path rather than an id query.
        /// </summary>
        internal bool CapturedHrefNodeIdInPath { get; private init; }

        /// <summary>
        /// Gets the target capture diagnostic, if any.
        /// </summary>
        internal WotBindingDiagnostic? TargetCaptureError { get; private init; }

        private WotBrowsePathTarget? BrowsePathTarget { get; init; }

        private string? BrowsePathError { get; init; }

        private bool HasBrowsePathCapture { get; init; }

        /// <summary>
        /// Returns a copy of the form that carries the captured browse path target or error.
        /// </summary>
        /// <param name="document">The WoT document.</param>
        /// <param name="allowNumericNamespacePrefixes">Whether the selected interpretation permits numeric prefixes.</param>
        internal WotAffordanceForm WithBrowsePathCapture(
            WotDocument document,
            bool allowNumericNamespacePrefixes = false)
        {
            Capture(
                document,
                JsonPointer,
                out WotBrowsePathTarget? target,
                out string? error,
                allowNumericNamespacePrefixes);
            string receiver = string.Empty;
            string endpoint = string.Empty;
            string receiverError = string.Empty;
            JsonElement originalAffordance = AffordanceElement;
            if (Kind == WotAffordanceKind.Action &&
                document.RootElement.TryGetProperty("actions", out JsonElement actions) &&
                actions.ValueKind == JsonValueKind.Object &&
                actions.TryGetProperty(AffordanceName, out JsonElement original))
            {
                originalAffordance = original;
            }
            bool hasReceiver = Kind == WotAffordanceKind.Action &&
                WotCallReceiver.TryCaptureSourceObject(
                    document, originalAffordance, out receiver, out endpoint, out receiverError);
            string? componentOf = null;
            if (Kind == WotAffordanceKind.Action &&
                WotCallReceiver.TryCaptureActionComponentOf(
                    document, originalAffordance, out string capturedComponentOf))
            {
                componentOf = capturedComponentOf;
            }
            CaptureTargets(
                document,
                allowNumericNamespacePrefixes,
                out string? nodeId,
                out string? hrefNodeId,
                out bool hrefNodeIdInPath,
                out WotBindingDiagnostic? targetError,
                out string? publishedCallObjectId,
                out string? publishedCallObjectIdError);
            return new WotAffordanceForm(
                Kind, AffordanceName, Operations, Href, ContentType, Subprotocol, SecuritySchemes,
                JsonPointer, FormElement, AffordanceElement, TargetMapping)
            {
                PayloadSchema = PayloadSchema,
                UsesDefaultOperations = UsesDefaultOperations,
                AdvertisedEngineeringRange = AdvertisedEngineeringRange,
                BrowsePathTarget = target,
                BrowsePathError = error,
                HasBrowsePathCapture = true,
                SourceCallReceiver = hasReceiver ? receiver : null,
                SourceCallEndpoint = hasReceiver ? endpoint : null,
                SourceCallError = hasReceiver ? null : receiverError,
                SourceComponentOf = componentOf,
                TargetCaptureMode = allowNumericNamespacePrefixes
                    ? WotBindingProcessingMode.PublishedOneZero : WotBindingProcessingMode.Current,
                PublishedCallObjectId = publishedCallObjectId,
                PublishedCallObjectIdError = publishedCallObjectIdError,
                CapturedFormNodeId = nodeId,
                CapturedHrefNodeId = hrefNodeId,
                CapturedHrefNodeIdInPath = hrefNodeIdInPath,
                TargetCaptureError = targetError
            };
        }

        private void CaptureTargets(
            WotDocument document,
            bool legacy,
            out string? nodeId,
            out string? hrefNodeId,
            out bool hrefNodeIdInPath,
            out WotBindingDiagnostic? error,
            out string? callObjectId,
            out string? callObjectIdError)
        {
            nodeId = null;
            hrefNodeId = null;
            hrefNodeIdInPath = false;
            error = null;
            callObjectId = null;
            callObjectIdError = null;
            if (!document.TryEvaluatePointer(JsonPointer, out JsonElement sourceForm) ||
                sourceForm.ValueKind != JsonValueKind.Object)
            {
                error = InvalidTarget("The original form context is unavailable for NodeId resolution.", "uav:id");
                return;
            }
            if (legacy && Kind == WotAffordanceKind.Action &&
                sourceForm.TryGetProperty("uav:callObjectId", out JsonElement receiver))
            {
                if (receiver.ValueKind != JsonValueKind.String ||
                    receiver.GetString() is not { } value ||
                    !TryCanonicalTargetNodeId(
                        document, sourceForm, value, out callObjectId, out callObjectIdError))
                {
                    callObjectIdError ??= "The form uav:callObjectId must be a resolvable published NodeId.";
                }
            }
            if (!TryResolveOpcUaAddress(document, Href, out string? href))
            {
                return;
            }
            if (sourceForm.TryGetProperty("uav:id", out JsonElement identity))
            {
                string? value = identity.ValueKind == JsonValueKind.String ? identity.GetString() : null;
                if (legacy && value is null)
                {
                    error = InvalidTarget("The form uav:id must be a resolvable published NodeId.", "uav:id");
                    return;
                }
                if (value is not null &&
                    !TryResolveTargetIdentity(document, sourceForm, value, legacy, out nodeId, out string? reason))
                {
                    error = InvalidTarget(reason!, "uav:id");
                    return;
                }
            }
            if (href is null)
            {
                return;
            }
            try
            {
                string? target = ReadOpcUaTargetQuery(href, legacy, out _);
                if (target is null && TryReadHrefPathNodeId(href, out string pathTarget))
                {
                    target = pathTarget;
                    hrefNodeIdInPath = true;
                }
                if (target is not null &&
                    !TryResolveTargetIdentity(document, sourceForm, target, legacy, out hrefNodeId, out string? reason))
                {
                    error = InvalidTarget(reason!, "href");
                    return;
                }
            }
            catch (FormatException exception)
            {
                error = InvalidTarget(exception.Message, "href");
                return;
            }
            if (legacy && nodeId is not null && hrefNodeId is not null &&
                !string.Equals(nodeId, hrefNodeId, StringComparison.Ordinal))
            {
                error = InvalidTarget("The form uav:id and href target identify different NodeIds.", "uav:id");
            }
        }

        /// <summary>
        /// Reads an OPC UA form query using the caller-selected URI grammar.
        /// </summary>
        internal static string? ReadOpcUaTargetQuery(string href, bool legacy, out string endpoint)
        {
            if (legacy)
            {
                return WotPortableIdentity.ReadUriTargetNodeId(href, out endpoint);
            }
            if (href.Contains('#', StringComparison.Ordinal))
            {
                throw new FormatException("An OPC UA form URI cannot contain a fragment.");
            }
            int query = href.IndexOf('?', StringComparison.Ordinal);
            endpoint = query < 0 ? href : href[..query];
            if (query < 0)
            {
                return null;
            }
            string component = href[(query + 1)..];
            int separator = component.IndexOf('=', StringComparison.Ordinal);
            if (separator < 0 || component.Contains('&', StringComparison.Ordinal) ||
                !string.Equals(Uri.UnescapeDataString(component[..separator]), "id", StringComparison.Ordinal))
            {
                throw new FormatException("An OPC UA form URI can contain only one id query parameter.");
            }
            return Uri.UnescapeDataString(component[(separator + 1)..]);
        }

        private WotBindingDiagnostic InvalidTarget(string message, string field)
        {
            return WotBindingDiagnostic.Error(
                WotBindingDiagnosticCode.InvalidFieldValue, message, Pointer(field), field);
        }

        private static bool TryResolveTargetIdentity(
            WotDocument document, JsonElement scope, string value, bool legacy, out string? identity, out string? error)
        {
            if (!legacy && !WotPortableIdentity.IsSessionLocalNodeId(value))
            {
                identity = value.Length == 0 ? null : value;
                error = null;
                return true;
            }
            return TryCanonicalTargetNodeId(document, scope, value, out identity, out error, requireAbsolute: !legacy);
        }

        private static bool TryResolveOpcUaAddress(WotDocument document, string? href, out string? effectiveHref)
        {
            effectiveHref = null;
            string? baseAddress = document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("base", out JsonElement baseElement) &&
                baseElement.ValueKind == JsonValueKind.String
                ? baseElement.GetString()
                : null;
            if (href is null)
            {
                return Uri.TryCreate(baseAddress, UriKind.Absolute, out Uri? baseUri) &&
                    IsOpcUaScheme(baseUri.Scheme);
            }
            // Treat a leading slash as a URI reference, not an implicit file URI on Unix.
            if (!Uri.TryCreate(href, UriKind.RelativeOrAbsolute, out Uri? reference))
            {
                return false;
            }
            if (reference.IsAbsoluteUri)
            {
                effectiveHref = reference.AbsoluteUri;
                return IsOpcUaScheme(reference.Scheme);
            }
            if (Uri.TryCreate(baseAddress, UriKind.Absolute, out Uri? source) &&
                Uri.TryCreate(source, reference, out Uri? resolved) &&
                IsOpcUaScheme(resolved.Scheme))
            {
                effectiveHref = resolved.AbsoluteUri;
                return true;
            }
            return false;
        }

        private static bool IsOpcUaScheme(string scheme)
        {
            return scheme is "opc.tcp" or "opc.https" or "opc.wss";
        }

        private static bool TryReadHrefPathNodeId(string href, out string nodeId)
        {
            nodeId = string.Empty;
            string path;
            if (Uri.TryCreate(href, UriKind.Absolute, out Uri? absolute))
            {
                path = absolute.AbsolutePath.Trim('/');
            }
            else
            {
                int query = href.IndexOf('?', StringComparison.Ordinal);
                int fragment = href.IndexOf('#', StringComparison.Ordinal);
                int end = query < 0 ? href.Length : query;
                if (fragment >= 0 && fragment < end)
                {
                    end = fragment;
                }
                path = href[..end].Trim('/');
            }
            if (path.Length == 0)
            {
                return false;
            }
            string decoded = Uri.UnescapeDataString(path);
            if (!ExpandedNodeId.TryParse(decoded, out _))
            {
                return false;
            }
            nodeId = decoded;
            return true;
        }

        private static bool TryCanonicalTargetNodeId(
            WotDocument document,
            JsonElement carryingNode,
            string value,
            out string? canonical,
            out string? error,
            bool requireAbsolute = false)
        {
            canonical = null;
            error = null;
            if (WotPortableIdentity.IsPortableNodeId(value) &&
                ExpandedNodeId.TryParse(value, out ExpandedNodeId expanded) &&
                !expanded.IsNull)
            {
                canonical = WotPortableIdentity.CanonicalNodeId(value);
                return true;
            }
            if (!value.StartsWith("ns=", StringComparison.Ordinal))
            {
                error = "A target NodeId must use portable syntax or a mapped ns=<index> form.";
                return false;
            }
            int separator = value.IndexOf(';', StringComparison.Ordinal);
            ushort namespaceIndex = 0;
#if NETFRAMEWORK || NETSTANDARD2_0
            bool parsedNamespace = separator >= 3 &&
                ushort.TryParse(
                    value.Substring(3, separator - 3),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out namespaceIndex);
#else
            bool parsedNamespace = separator >= 3 &&
                ushort.TryParse(
                    value.AsSpan(3, separator - 3),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out namespaceIndex);
#endif
            if (separator < 3 ||
                !parsedNamespace ||
                !NodeId.TryParse(value[(separator + 1)..], out NodeId nodeId) ||
                nodeId.NamespaceIndex != 0 ||
                nodeId.IsNull)
            {
                error = "A numeric target NodeId is malformed or null.";
                return false;
            }
            if (namespaceIndex == 0)
            {
                canonical = nodeId.ToString();
                return true;
            }
            if (!document.TryGetContextPrefix(
                namespaceIndex.ToString(CultureInfo.InvariantCulture),
                out string namespaceUri,
                carryingNode) || (requireAbsolute && !Uri.TryCreate(namespaceUri, UriKind.Absolute, out _)))
            {
                error = $"The original document context does not map namespace index {namespaceIndex}.";
                return false;
            }
            canonical = WotPortableIdentity.CanonicalNodeId(
                "nsu=" + CoreUtils.EscapeUri(namespaceUri) + ";" + nodeId);
            return true;
        }

        /// <summary>
        /// Tries to get the captured browse path target for the form.
        /// </summary>
        /// <param name="context">The WoT binding plan context.</param>
        /// <param name="target">The WoT browse path target.</param>
        /// <param name="error">The error message when no target is available.</param>
        internal bool TryGetBrowsePath(
            WotBindingPlanContext context, out WotBrowsePathTarget? target, out string? error)
        {
            target = BrowsePathTarget;
            error = BrowsePathError;
            if (HasBrowsePathCapture)
            {
                return error is null;
            }
            if (FormElement.ValueKind != JsonValueKind.Object ||
                (!FormElement.TryGetProperty(WotBrowsePathTarget.PathTerm, out _) &&
                    (AffordanceElement.ValueKind != JsonValueKind.Object ||
                        !AffordanceElement.TryGetProperty(WotBrowsePathTarget.PathTerm, out _))))
            {
                return true;
            }
            string collection = Kind switch
            {
                WotAffordanceKind.Action => "actions",
                WotAffordanceKind.Event => "events",
                _ => "properties"
            };
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteStartObject("@context");
                foreach (KeyValuePair<string, string> prefix in context.NamespacePrefixes)
                {
                    writer.WriteString(prefix.Key, prefix.Value);
                }
                writer.WriteEndObject();
                writer.WriteStartObject(collection);
                writer.WriteStartObject("target");
                if (AffordanceElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty property in AffordanceElement.EnumerateObject())
                    {
                        if (property.Name != "forms")
                        {
                            property.WriteTo(writer);
                        }
                    }
                }
                writer.WriteStartArray("forms");
                FormElement.WriteTo(writer);
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            using var document = WotDocument.Parse(stream.ToArray());
            Capture(
                document,
                "/" + collection + "/target/forms/0",
                out target,
                out error,
                context.ProcessingMode == WotBindingProcessingMode.PublishedOneZero);
            return error is null;
        }

        private static void Capture(
            WotDocument document,
            string pointer,
            out WotBrowsePathTarget? target,
            out string? error,
            bool allowNumericNamespacePrefixes = false)
        {
            try
            {
                target = WotBrowsePathTarget.FromForm(
                    document, pointer, allowNumericNamespacePrefixes: allowNumericNamespacePrefixes);
                error = null;
            }
            catch (ServiceResultException exception)
            {
                target = null;
                error = exception.Message;
            }
        }
    }
}
