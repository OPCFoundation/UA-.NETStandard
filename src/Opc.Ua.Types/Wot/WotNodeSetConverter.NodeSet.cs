// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;
using Opc.Ua.Export;
using Opc.Ua.Types;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// Native readable mapping (NodeSet2 to WoT affordances) and WoT to
    /// NodeSet2 synthesis for the <see cref="WotNodeSetConverter"/>.
    /// </summary>
    public static partial class WotNodeSetConverter
    {
        private const uint AccessLevelCurrentRead = 1;
        private const uint AccessLevelCurrentWrite = 2;

        /// <summary>
        /// The default explicit unit mapping for callers without an injected provider.
        /// </summary>
        private static readonly IWotUnitMappingProvider s_unitMappingProvider = new WotQudtUnitMappingProvider();

        /// <summary>
        /// Verified declaration-specific quantity kinds used outside dependency injection.
        /// </summary>
        private static readonly IWotQuantityKindMappingProvider s_quantityKindMappingProvider =
            new WotCompanionQuantityKindMappingProvider();

        private static readonly Dictionary<string, string> s_dataTypeToJsonType =
            new(StringComparer.Ordinal)
            {
                ["i=1"] = "boolean",
                ["Boolean"] = "boolean",
                ["i=2"] = "integer",
                ["SByte"] = "integer",
                ["i=3"] = "integer",
                ["Byte"] = "integer",
                ["i=4"] = "integer",
                ["Int16"] = "integer",
                ["i=5"] = "integer",
                ["UInt16"] = "integer",
                ["i=6"] = "integer",
                ["Int32"] = "integer",
                ["i=7"] = "integer",
                ["UInt32"] = "integer",
                ["i=8"] = "integer",
                ["Int64"] = "integer",
                ["i=9"] = "integer",
                ["UInt64"] = "integer",
                ["i=10"] = "number",
                ["Float"] = "number",
                ["i=11"] = "number",
                ["Double"] = "number",
                ["i=12"] = "string",
                ["String"] = "string"
            };

        /// <summary>
        /// Creates a deterministic WoT Thing Model/Thing Description with
        /// readable affordances and an exceptional complete
        /// <c>uav:nodes</c> projection when required. The preservation envelope is governed by
        /// <see cref="WotNodeSetConverterOptions.PreservationMode"/>.
        /// </summary>
        /// <param name="nodeSet">The NodeSet2 document to convert.</param>
        /// <param name="title">An optional document title.</param>
        /// <param name="options">Resource limits; defaults are used when omitted.</param>
        /// <returns>The generated, byte-preserving WoT document.</returns>
        /// <exception cref="FormatException">
        /// Thrown when the NodeSet could not be converted.
        /// </exception>
        public static WotDocument FromNodeSet(
            UANodeSet nodeSet,
            string? title = null,
            WotNodeSetConverterOptions? options = null)
        {
            WotConversionResult<WotDocument> result = FromNodeSetResult(nodeSet, title, options);
            ThrowIfErrors(result.Diagnostics);
            return result.Value
                ?? throw new FormatException("The NodeSet could not be converted to a WoT document.");
        }

        /// <summary>
        /// Creates a WoT document from a NodeSet2 document, returning structured
        /// diagnostics together with the result.
        /// </summary>
        /// <param name="nodeSet">The NodeSet2 document to convert.</param>
        /// <param name="title">An optional document title.</param>
        /// <param name="options">Resource limits; defaults are used when omitted.</param>
        /// <returns>The conversion result and its diagnostics.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="nodeSet"/> is <c>null</c>.
        /// </exception>
        public static WotConversionResult<WotDocument> FromNodeSetResult(
            UANodeSet nodeSet,
            string? title = null,
            WotNodeSetConverterOptions? options = null)
        {
            return FromNodeSetResult(nodeSet, title, options, generateTypeId: false, legacyOwner: null);
        }

        /// <summary>
        /// Converts the selected type root into a standalone Thing Model with logical identity and revision metadata.
        /// </summary>
        /// <remarks>
        /// Generation uses the unique direct Model entry that owns the resolved type namespace.
        /// A legacy owner is accepted only when the NodeSet has no Models table.
        /// For a typed input, a PublicationDate fallback uses its NodeSet2 serialization. To retain an
        /// original PublicationDate spelling, supply the original NodeSet2 bytes instead.
        /// The logical ID neither qualifies a revision nor authorizes publishing.
        /// </remarks>
        /// <param name="nodeSet">The source NodeSet.</param>
        /// <param name="title">An optional display title.</param>
        /// <param name="options">The conversion limits and preservation settings.</param>
        /// <param name="legacyOwner">The explicitly supplied owner for a NodeSet without a Models table.</param>
        /// <returns>The standalone Thing Model or diagnostics if its type identity cannot be established.</returns>
        public static WotConversionResult<WotDocument> FromNodeSetTypeModel(
            UANodeSet nodeSet,
            string? title = null,
            WotNodeSetConverterOptions? options = null,
            ModelTableEntry? legacyOwner = null)
        {
            return FromNodeSetResult(nodeSet, title, options, generateTypeId: true, legacyOwner);
        }

        /// <summary>
        /// Converts the original NodeSet2 bytes with their owning model's exact revision attribute values.
        /// </summary>
        /// <param name="nodeSetXml">The original NodeSet2 bytes.</param>
        /// <param name="title">An optional display title.</param>
        /// <param name="options">The conversion limits and preservation settings.</param>
        /// <param name="legacyOwner">The explicitly supplied owner for a NodeSet without a Models table.</param>
        /// <returns>The standalone Thing Model or diagnostics if its source cannot be established.</returns>
        public static WotConversionResult<WotDocument> FromNodeSetTypeModel(
            ByteString nodeSetXml,
            string? title = null,
            WotNodeSetConverterOptions? options = null,
            ModelTableEntry? legacyOwner = null)
        {
            options ??= new WotNodeSetConverterOptions();
            options.Validate();
            var diagnostics = new List<WotDiagnostic>();
            if (nodeSetXml.Length > options.MaxNodeSetSize)
            {
                diagnostics.Add(new WotDiagnostic(WotDiagnosticSeverity.Error, WotDiagnosticCode.NodeSetTooLarge,
                    $"NodeSet exceeds the configured {options.MaxNodeSetSize} byte limit."));
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
            byte[] bytes = nodeSetXml.ToArray();
            if (!ValidateNodeSetXmlDepth(bytes, options, diagnostics))
            {
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
            UANodeSet? nodeSet;
            try
            {
                using var input = new MemoryStream(bytes, writable: false);
                nodeSet = UANodeSet.Read(input);
            }
            catch (Exception exception) when (exception is InvalidOperationException or XmlException)
            {
                diagnostics.Add(new WotDiagnostic(WotDiagnosticSeverity.Error, WotDiagnosticCode.MalformedNodeSet,
                    "The source could not be read as NodeSet2."));
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
            if (nodeSet is null)
            {
                diagnostics.Add(new WotDiagnostic(WotDiagnosticSeverity.Error, WotDiagnosticCode.MalformedNodeSet,
                    "The source does not contain a NodeSet2 document."));
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
            return FromNodeSetResult(nodeSet, title, options, generateTypeId: true, legacyOwner, bytes);
        }

        /// <summary>
        /// Converts one document using the selected standalone generation policy.
        /// </summary>
        private static WotConversionResult<WotDocument> FromNodeSetResult(
            UANodeSet nodeSet,
            string? title,
            WotNodeSetConverterOptions? options,
            bool generateTypeId,
            ModelTableEntry? legacyOwner,
            byte[]? checkedSourceXml = null)
        {
            if (nodeSet is null)
            {
                throw new ArgumentNullException(nameof(nodeSet));
            }
            options ??= new WotNodeSetConverterOptions();
            options.Validate();

            var diagnostics = new List<WotDiagnostic>();

            byte[] nodeSetBytes;
            if (checkedSourceXml is not null)
            {
                nodeSetBytes = checkedSourceXml;
            }
            else
            {
                using var nodeSetStream = new MemoryStream();
                nodeSet.Write(nodeSetStream);
                if (nodeSetStream.Length > options.MaxNodeSetSize)
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.NodeSetTooLarge,
                        $"NodeSet exceeds the configured {options.MaxNodeSetSize} byte limit."));
                    return new WotConversionResult<WotDocument>(null, diagnostics);
                }
                nodeSetBytes = nodeSetStream.ToArray();
                if (!ValidateNodeSetXmlDepth(nodeSetBytes, options, diagnostics))
                {
                    return new WotConversionResult<WotDocument>(null, diagnostics);
                }
            }

            UANode? root = SelectRootNode(nodeSet);
            if (generateTypeId && root is not UAType)
            {
                diagnostics.Add(new WotDiagnostic(WotDiagnosticSeverity.Error, WotDiagnosticCode.InvalidTypeBinding,
                    "A standalone type Thing Model requires a native type root."));
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
            string resolvedTitle = title
                ?? FirstText(root?.DisplayName)
                ?? (nodeSet.Models is { Length: > 0 } &&
                    !string.IsNullOrEmpty(nodeSet.Models[0].ModelUri)
                    ? nodeSet.Models[0].ModelUri!
                    : "OPC UA NodeSet");

            byte[] json = WriteReadableDocument(
                nodeSet,
                root,
                resolvedTitle,
                title is not null,
                nodeSetBytes,
                null,
                emitEnvelope: false,
                options,
                diagnostics);
            if (json.Length == 0)
            {
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
            json = WotJsonResidue.Apply(json, nodeSet, options, diagnostics);
            if (json.Length > options.MaxJsonDocumentSize)
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.JsonDocumentTooLarge,
                    "Generated WoT document exceeds the configured " +
                    $"{options.MaxJsonDocumentSize} byte limit."));
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }

            // Checked before the readable document is parsed back below, which
            // would throw for it; every later form only adds to it.
            if (IsTooLarge(json, options, diagnostics))
            {
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }

            if (!IsReadableMappingComplete(json, nodeSet, options))
            {
                var nativeDiagnostics = new List<WotDiagnostic>();
                byte[] nativeProjection = WotNativeProjection.Write(
                    nodeSet,
                    options,
                    nativeDiagnostics);
                bool nativeComplete = false;
                string? nativeDifference = null;
                if (!HasErrors(nativeDiagnostics))
                {
                    using var nativeDocument = JsonDocument.Parse(nativeProjection);
                    var reconstructionDiagnostics = new List<WotDiagnostic>();
                    UANodeSet? reconstructed = WotNativeProjection.Read(
                        nativeDocument.RootElement,
                        options,
                        reconstructionDiagnostics);
                    if (reconstructed is not null && !HasErrors(reconstructionDiagnostics))
                    {
                        NodeSetComparisonResult comparison =
                            NodeSetComparer.Compare(
                                nodeSet, reconstructed, options.ToComparisonOptions());
                        nativeComplete = comparison.AreEquivalent;
                        if (!nativeComplete && comparison.Differences.Count > 0)
                        {
                            nativeDifference = comparison.Differences[0];
                        }
                    }
                    else
                    {
                        nativeDifference = FirstDiagnosticMessage(reconstructionDiagnostics);
                    }
                }
                else
                {
                    nativeDifference = FirstDiagnosticMessage(nativeDiagnostics);
                }

                bool emitEnvelope = options.PreservationMode ==
                    WotNodeSetPreservationMode.Always;
                if (!nativeComplete)
                {
                    string reason = nativeDifference ??
                        "The structured native projection did not reproduce the source NodeSet.";
                    if (options.PreservationMode == WotNodeSetPreservationMode.Never)
                    {
                        diagnostics.Add(new WotDiagnostic(
                            WotDiagnosticSeverity.Error,
                            WotDiagnosticCode.NativeProjectionIncomplete,
                            reason));
                        return new WotConversionResult<WotDocument>(null, diagnostics);
                    }
                    emitEnvelope = true;
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Warning,
                        WotDiagnosticCode.NativeProjectionIncomplete,
                        reason + " The uav:nodeSet fallback was emitted."));
                }

                json = WriteReadableDocument(
                    nodeSet,
                    root,
                    resolvedTitle,
                    title is not null,
                    nodeSetBytes,
                    nativeComplete ? nativeProjection : null,
                    emitEnvelope,
                    options,
                    diagnostics,
                    reportUnruledTypeAffordances: false);
                if (json.Length == 0)
                {
                    return new WotConversionResult<WotDocument>(null, diagnostics);
                }
                json = WotJsonResidue.Apply(json, nodeSet, options, diagnostics);
            }
            else if (options.PreservationMode == WotNodeSetPreservationMode.Always)
            {
                json = WriteReadableDocument(
                    nodeSet,
                    root,
                    resolvedTitle,
                    title is not null,
                    nodeSetBytes,
                    null,
                    emitEnvelope: true,
                    options,
                    diagnostics,
                    reportUnruledTypeAffordances: false);
                if (json.Length == 0)
                {
                    return new WotConversionResult<WotDocument>(null, diagnostics);
                }
                json = WotJsonResidue.Apply(json, nodeSet, options, diagnostics);
            }

            if (IsTooLarge(json, options, diagnostics))
            {
                return new WotConversionResult<WotDocument>(null, diagnostics);
            }
            if (generateTypeId)
            {
                json = WriteStandaloneTypeMetadata(json, root!, nodeSet, nodeSetBytes,
                    legacyOwner is null ? default : [legacyOwner], options, diagnostics);
                if (json.Length == 0 || IsTooLarge(json, options, diagnostics))
                {
                    return new WotConversionResult<WotDocument>(null, diagnostics);
                }
            }
#pragma warning disable CA2000 // Ownership of the returned WotDocument transfers to the caller through the result.
            var document = WotDocument.FromOwnedBytes(json, options);
#pragma warning restore CA2000
            return new WotConversionResult<WotDocument>(document, diagnostics);
        }

        /// <summary>
        /// Adds missing logical identity and revision only after authored residue has been restored.
        /// </summary>
        private static byte[] WriteStandaloneTypeMetadata(
            byte[] json,
            UANode root,
            UANodeSet nodeSet,
            byte[]? nodeSetBytes,
            ArrayOf<ModelTableEntry> legacyOwners,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics)
        {
            using var document = WotDocument.FromOwnedBytes(json, options);
            string? portableId = ToPortableNodeId(root.NodeId, nodeSet.NamespaceUris);
            if (portableId is null ||
                !ExpandedNodeId.TryParse(portableId, out ExpandedNodeId identity) ||
                identity.ServerIndex != 0 || identity.InnerNodeId.NamespaceIndex != 0 || identity.InnerNodeId.IsNull)
            {
                return Fail("The native type does not have a resolved portable NodeId.");
            }

            string modelUri = identity.NamespaceUri ?? WotVocabulary.OpcUaNamespace;
            ModelTableEntry? owner = null;
            ArrayOf<ModelTableEntry> candidates = nodeSet.Models is { } models ? new(models) : legacyOwners;
            foreach (ModelTableEntry candidate in candidates)
            {
                if (candidate?.ModelUri != modelUri)
                {
                    continue;
                }
                if (owner is not null)
                {
                    return Fail($"More than one direct owning Model matches the type namespace '{modelUri}'.");
                }
                owner = candidate;
            }
            if (owner is null)
            {
                return Fail($"No direct owning Model matches the type namespace '{modelUri}'.");
            }

            JsonElement authored = document.RootElement;
            bool generateId = !authored.TryGetProperty("id", out _);
            bool hasVersion = authored.TryGetProperty("version", out JsonElement version);
            string? modelVersion = null;
            if (!hasVersion || (version.ValueKind == JsonValueKind.Object && !version.TryGetProperty("model", out _)))
            {
                modelVersion = ReadStandaloneModelVersion(owner, nodeSet.Models is null ? null : nodeSetBytes);
                if (modelVersion is null)
                {
                    diagnostics.Add(new WotDiagnostic(WotDiagnosticSeverity.Warning, WotDiagnosticCode.ValidationError,
                        $"The owning Model '{modelUri}' has no revision metadata; version.model was omitted.",
                        new WotLocation(jsonPointer: "/version/model", nodeId: root.NodeId)));
                }
            }
            if (!generateId && modelVersion is null)
            {
                return json;
            }

            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output,
                new JsonWriterOptions { Indented = true, MaxDepth = options.MaxJsonDepth }))
            {
                writer.WriteStartObject();
                if (generateId)
                {
                    writer.WriteString("id", WotPortableIdentity.CreateTypeModelId(modelUri, identity.InnerNodeId));
                }
                if (modelVersion is not null)
                {
                    writer.WriteStartObject("version");
                    writer.WriteString("model", modelVersion);
                    if (hasVersion)
                    {
                        foreach (JsonProperty property in version.EnumerateObject())
                        {
                            WriteAuthoredProperty(writer, property);
                        }
                    }
                    writer.WriteEndObject();
                }
                foreach (JsonProperty property in authored.EnumerateObject())
                {
                    if (modelVersion is null || !property.NameEquals("version"))
                    {
                        WriteAuthoredProperty(writer, property);
                    }
                }
                writer.WriteEndObject();
            }
            return output.ToArray();

            byte[] Fail(string message)
            {
                diagnostics.Add(new WotDiagnostic(WotDiagnosticSeverity.Error, WotDiagnosticCode.InvalidTypeBinding,
                    message, new WotLocation(jsonPointer: "/id", nodeId: root.NodeId)));
                return [];
            }

            static void WriteAuthoredProperty(Utf8JsonWriter writer, JsonProperty property)
            {
                writer.WritePropertyName(property.Name);
                writer.WriteRawValue(property.Value.GetRawText(), skipInputValidation: true);
            }
        }

        /// <summary>
        /// Selects the first non-empty revision value from the established owner only.
        /// </summary>
        private static string? ReadStandaloneModelVersion(ModelTableEntry owner, byte[]? nodeSetBytes)
        {
            if (owner.Version is { Length: > 0 } version)
            {
                return version;
            }
            if (owner.ModelVersion is { Length: > 0 } modelVersion)
            {
                return modelVersion;
            }
            if (!owner.PublicationDateSpecified)
            {
                return null;
            }
            if (nodeSetBytes is null)
            {
                return XmlConvert.ToString(owner.PublicationDate, XmlDateTimeSerializationMode.RoundtripKind);
            }

            const string ns = WotVocabulary.NodeSetXmlNamespace;
            using var stream = new MemoryStream(nodeSetBytes, writable: false);
            using var reader = XmlReader.Create(stream, CoreUtils.DefaultXmlReaderSettings());
            bool inModels = false;
            while (reader.Read())
            {
                if (reader.Depth == 1)
                {
                    inModels = reader.NodeType == XmlNodeType.Element &&
                        reader.LocalName == "Models" && reader.NamespaceURI == ns;
                }
                else if (inModels && reader.Depth == 2 && reader.NodeType == XmlNodeType.Element &&
                    reader.LocalName == "Model" && reader.NamespaceURI == ns &&
                    reader.GetAttribute("ModelUri") == owner.ModelUri)
                {
                    return reader.GetAttribute("PublicationDate");
                }
            }
            return null;
        }

        private static bool IsTooLarge(
            byte[] json,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics)
        {
            if (json.Length <= options.MaxJsonDocumentSize)
            {
                return false;
            }
            diagnostics.Add(new WotDiagnostic(
                WotDiagnosticSeverity.Error,
                WotDiagnosticCode.JsonDocumentTooLarge,
                "Generated WoT document exceeds the configured " +
                $"{options.MaxJsonDocumentSize} byte limit."));
            return true;
        }

        private static byte[] WriteReadableDocument(
            UANodeSet nodeSet,
            UANode? root,
            string resolvedTitle,
            bool explicitTitle,
            byte[] nodeSetBytes,
            byte[]? nativeProjection,
            bool emitEnvelope,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics,
            string? parentHref = null,
            IReadOnlyDictionary<string, string>? eventTypeHrefs = null,
            string? documentHref = null,
            HashSet<string>? projectedNodeIds = null,
            bool foldEventSourceType = true,
            WotReferenceTypeNames? referenceTypes = null,
            IReadOnlyDictionary<string, WotArgumentProperty>? resolvedArgumentProperties = null,
            string? resolvedEventAncestor = null,
            bool reportUnruledTypeAffordances = true)
        {
            byte[]? digest = emitEnvelope ? ComputeSha256(nodeSetBytes) : null;
            using var output = new MemoryStream();
            using var writer = new Utf8JsonWriter(
                output,
                new JsonWriterOptions
                {
                    Indented = true,
                    SkipValidation = false,
                    MaxDepth = options.MaxJsonDepth
                });
            try
            {
                writer.WriteStartObject();
                string? documentLocale = WotJsonResidue.TryGetDocumentLocale(
                    nodeSet, options, diagnostics, out string? preservedLocale)
                    ? preservedLocale : SelectDocumentLocale(root);
                string defaultLocale = EffectiveLocale(documentLocale);
                WriteContext(writer, nodeSet, documentLocale, root);
                bool rootIsEventType = eventTypeHrefs?.ContainsKey(root?.NodeId ?? string.Empty) == true ||
                    IsEventTypeRoot(root, nodeSet);
                WriteRootType(writer, root, rootIsEventType);

                // Section 4.1: a tool that generates a document against
                // this revision shall state which revision it emitted. A
                // generator, unlike a hand author, always knows.
                writer.WriteString(
                    WotBindingConformance.BindingVersionTerm,
                    WotBindingConformance.CurrentRevision);
                if (explicitTitle)
                {
                    writer.WriteString("title", resolvedTitle);
                }
                else
                {
                    WriteLocalizedTitle(
                        writer, root?.DisplayName, defaultLocale, resolvedTitle);
                }
                if (!string.IsNullOrEmpty(root?.BrowseName))
                {
                    writer.WriteString(
                        "uav:browseName",
                        ToPortableQualifiedName(
                            root!.BrowseName,
                            nodeSet.NamespaceUris));
                }
                if (!string.IsNullOrEmpty(root?.NodeId))
                {
                    string? portableId = ToPortableNodeId(root!.NodeId, nodeSet.NamespaceUris);
                    if (!string.IsNullOrEmpty(portableId))
                    {
                        writer.WriteString("uav:id", portableId);
                    }
                }
                WriteReferenceTypeNames(writer, root, defaultLocale);
                if (root is UAType { IsAbstract: true })
                {
                    writer.WriteBoolean("uav:isAbstract", true);
                }
                WriteLocalizedDescription(writer, root?.Description, defaultLocale);
                if (rootIsEventType &&
                    root is not null &&
                    (projectedNodeIds is null || projectedNodeIds.Contains(root.NodeId ?? string.Empty)))
                {
                    // The root projects an EventType Node, so this document
                    // is the EventType definition an event affordance links
                    // to with tm:ref: it states the complete effective field
                    // set, in the order uav:fieldOrder gives, and a consumer
                    // derives one select clause per leaf of it
                    // (WoT Binding Section 6.1).
                    WriteEventTypeDefinitionData(
                        writer,
                        root,
                        nodeSet.NamespaceUris,
                        nodeSet,
                        BuildIndex(nodeSet),
                        defaultLocale,
                        resolvedEventAncestor);
                }
                referenceTypes ??= WotReferenceTypeNames.Build(nodeSet);
                WriteDataTypeDefinitions(
                    writer, nodeSet, referenceTypes, defaultLocale, documentHref is null ? null : root);
                // A preservation payload keeps the actual type definition, so its readable
                // binding must not substitute the event carrier's supertype.
                WriteAffordances(
                    writer, nodeSet, referenceTypes, root, diagnostics, options, defaultLocale, parentHref,
                    foldEventSourceType && nativeProjection is null && !emitEnvelope
                        ? FoldedTypeDefinitionHref(root, nodeSet)
                        : TypeDefinitionHref(root, nodeSet),
                    eventTypeHrefs, documentHref, projectedNodeIds, documentLocale, resolvedArgumentProperties,
                    reportUnruledTypeAffordances);

                if (emitEnvelope)
                {
                    writer.WritePropertyName("uav:nodeSet");
                    writer.WriteStartObject();
                    writer.WriteString("@type", WotVocabulary.EnvelopeType);
                    writer.WriteString("contentType", WotVocabulary.NodeSetContentType);
                    writer.WriteString("encoding", WotVocabulary.Base64Encoding);
                    writer.WriteString("sha256", CoreUtils.ToHexString(digest!).ToLowerInvariant());
                    writer.WriteString("data", Convert.ToBase64String(nodeSetBytes));
                    writer.WriteString("profileVersion", WotVocabulary.ProfileVersion);
                    writer.WriteEndObject();
                }

                if (nativeProjection is not null)
                {
                    writer.WritePropertyName("uav:nodes");
                    using var nativeDocument = JsonDocument.Parse(nativeProjection);
                    nativeDocument.RootElement.WriteTo(writer);
                }

                writer.WriteEndObject();
                writer.Flush();
            }
            catch (InvalidOperationException exception) when (writer.CurrentDepth >= options.MaxJsonDepth)
            {
                throw new JsonException("The readable projection exceeds the configured JSON depth.", exception);
            }
            catch (ServiceResultException exception) when (exception.StatusCode == StatusCodes.BadEncodingLimitsExceeded)
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error, WotDiagnosticCode.JsonDocumentTooLarge, exception.Message));
                return [];
            }
            return output.ToArray();
        }

        private static bool IsReadableMappingComplete(
            byte[] json,
            UANodeSet source,
            WotNodeSetConverterOptions options)
        {
            using var candidate = WotDocument.Parse(json, options);
            bool unsupportedProjection = candidate.TryGetNativeProjection(out JsonElement projection) &&
                WotNativeProjection.HasUnsupportedProfile(projection);
            byte[] readable = unsupportedProjection
                ? RemoveRootMembers(json, options, "uav:nodeSet")
                : RemoveRootMembers(json, options, "uav:nodes", "uav:nodeSet");
            using var document = WotDocument.Parse(readable, options);
            WotConversionResult<UANodeSet> result =
                ToNodeSetResult(document, options);
            // §9.2 asks whether the readable document reproduces an equivalent
            // NodeSet, not an identically spelled one, so the comparison
            // resolves each side's own aliases first and reads what neither
            // declared through the WoT Binding's alias policy, which the
            // options carry.
            return result.Success &&
                NodeSetComparer.CompareEquivalent(
                    source, result.Value!, options.ToComparisonOptions()).AreEquivalent;
        }

        private static byte[] RemoveRootMembers(
            byte[] json,
            WotNodeSetConverterOptions options,
            params string[] names)
        {
            using var document = WotDocument.Parse(json, options);
            var excluded = new HashSet<string>(names, StringComparer.Ordinal);
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(
                output,
                new JsonWriterOptions { Indented = true, SkipValidation = false }))
            {
                writer.WriteStartObject();
                foreach (JsonProperty member in document.RootElement.EnumerateObject())
                {
                    if (!excluded.Contains(member.Name))
                    {
                        writer.WritePropertyName(member.Name);
                        // The document was parsed with the caller's depth limit, not the raw writer's default.
                        writer.WriteRawValue(member.Value.GetRawText(), skipInputValidation: true);
                    }
                }
                writer.WriteEndObject();
            }
            return output.ToArray();
        }

        /// <summary>
        /// Selects the root node of a projected NodeSet2 - the ObjectType or
        /// VariableType a Thing Model materializes, or the top-level Object a
        /// Thing Description projects - and returns it as an absolute
        /// <see cref="ExpandedNodeId"/> whose <see cref="ExpandedNodeId.NamespaceUri"/>
        /// is resolved from the NodeSet's own namespace table. Returns
        /// <c>ExpandedNodeId.Null</c> when the NodeSet carries no nodes or the
        /// root NodeId cannot be parsed.
        /// </summary>
        /// <param name="nodeSet">The projected NodeSet2 document.</param>
        /// <returns>
        /// The root node as an absolute ExpandedNodeId, or
        /// <c>ExpandedNodeId.Null</c> when the NodeSet has no identifiable root.
        /// </returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="nodeSet"/> is <c>null</c>.
        /// </exception>
        public static ExpandedNodeId TrySelectProjectionRoot(UANodeSet nodeSet)
        {
            if (nodeSet is null)
            {
                throw new ArgumentNullException(nameof(nodeSet));
            }
            UANode? root = SelectRootNode(nodeSet);
            if (root?.NodeId is not { Length: > 0 } rawNodeId)
            {
                return ExpandedNodeId.Null;
            }
            NodeId parsed;
            try
            {
                parsed = NodeId.Parse(rawNodeId);
            }
            catch (ServiceResultException)
            {
                return ExpandedNodeId.Null;
            }
            ushort localIndex = parsed.NamespaceIndex;
            string namespaceUri;
            if (localIndex == 0)
            {
                namespaceUri = Types.Namespaces.OpcUa;
            }
            else if (nodeSet.NamespaceUris is { Length: > 0 } uris &&
                localIndex - 1 < uris.Length)
            {
                namespaceUri = uris[localIndex - 1];
            }
            else
            {
                return ExpandedNodeId.Null;
            }
            return new ExpandedNodeId(parsed, namespaceUri);
        }

        private static void WriteContext(
            Utf8JsonWriter writer,
            UANodeSet nodeSet,
            string? documentLocale,
            UANode? root)
        {
            writer.WritePropertyName("@context");
            writer.WriteStartArray();
            writer.WriteStringValue(WotVocabulary.WotContext);
            writer.WriteStartObject();
            writer.WriteString("uav", WotVocabulary.VocabularyNamespace);
            writer.WriteString("ua", WotVocabulary.OpcUaNamespace);
            writer.WriteString("qudt", "http://qudt.org/schema/qudt/");
            if (nodeSet.NamespaceUris is not null)
            {
                for (int ii = 0; ii < nodeSet.NamespaceUris.Length; ii++)
                {
                    writer.WriteString(
                        "ns" +
                        (ii + 1).ToString(
                            CultureInfo.InvariantCulture),
                        nodeSet.NamespaceUris[ii]);
                }
            }

            // Section 9.1.1 makes the @language of the context the default
            // locale of the document, and every localized member is read
            // against it. It is declared only where the source states one, so
            // a NodeSet that names no language does not gain a claim it never
            // made.
            if (!string.IsNullOrEmpty(documentLocale))
            {
                writer.WriteString("@language", documentLocale);
            }
            writer.WriteEndObject();

            // The Binding mints several terms as short members under a
            // type-scoped context, so a document that names the uav prefix but
            // not the context expands those members to nothing. Naming the
            // context is what makes them terms.
            writer.WriteStringValue(WotVocabulary.BindingContext);

            string defaultLocale = EffectiveLocale(documentLocale);
            bool titleOverride = NeedsLocalizedTextOverride(root?.DisplayName, defaultLocale, FallbackLocale);
            bool descriptionOverride = NeedsLocalizedTextOverride(root?.Description, defaultLocale, FallbackLocale);
            if (titleOverride || descriptionOverride)
            {
                WriteLocalizedTextOverride(
                    writer, titleOverride, descriptionOverride,
                    ProjectedTextLocale(root?.DisplayName, defaultLocale),
                    ProjectedTextLocale(root?.Description, defaultLocale));
            }
            writer.WriteEndArray();
        }

        /// <summary>
        /// Writes explicit languages for localized terms, including neutral fallbacks.
        /// </summary>
        private static void WriteLocalizedTextOverride(
            Utf8JsonWriter writer,
            bool titleOverride,
            bool descriptionOverride,
            string? titleLanguage,
            string? descriptionLanguage)
        {
            writer.WriteStartObject();
            foreach ((string member, string iri) in s_localizedTextOverrides)
            {
                if ((member == TitleMember && !titleOverride) ||
                    (member == DescriptionMember && !descriptionOverride))
                {
                    continue;
                }
                writer.WritePropertyName(member);
                writer.WriteStartObject();
                writer.WriteString("@id", iri);
                writer.WriteString("@language", member == TitleMember ? titleLanguage : descriptionLanguage);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        /// <summary>
        /// The two W3C Thing Description terms whose language tag an
        /// unqualified document text must not inherit.
        /// </summary>
        private static readonly (string Member, string Iri)[] s_localizedTextOverrides =
        [
            (TitleMember, "https://www.w3.org/2019/wot/td#title"),
            (DescriptionMember, "https://www.w3.org/2019/wot/td#description")
        ];

        /// <summary>
        /// Gets whether a context entry has the generated localized-term override shape.
        /// </summary>
        /// <remarks>
        /// Other IRIs or additional keywords are preserved rather than treated
        /// as re-derivable native localized metadata.
        /// </remarks>
        /// <param name="item">The JSON element.</param>
        internal static bool IsGeneratedLocalizedTextOverride(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            int matched = 0;
            foreach (JsonProperty member in item.EnumerateObject())
            {
                string? iri = null;
                foreach ((string name, string candidate) in s_localizedTextOverrides)
                {
                    if (string.Equals(member.Name, name, StringComparison.Ordinal))
                    {
                        iri = candidate;
                        break;
                    }
                }
                if (iri is null || !IsLocalizedTextAlias(member.Value, iri))
                {
                    return false;
                }
                matched++;
            }
            return matched > 0 && matched <= s_localizedTextOverrides.Length;
        }

        /// <summary>
        /// Gets whether a term definition is exactly
        /// <c>{ "@id": iri, "@language": null }</c>.
        /// </summary>
        /// <param name="definition">The JSON element.</param>
        /// <param name="iri">The IRI the term definition must name.</param>
        internal static bool IsLanguageFreeAlias(JsonElement definition, string iri)
        {
            return IsLocalizedTextAlias(definition, iri) &&
                definition.GetProperty("@language").ValueKind == JsonValueKind.Null;
        }

        /// <summary>
        /// Determines whether a term definition is an alias of the LocalizedText IRI.
        /// </summary>
        /// <param name="definition">The JSON element.</param>
        /// <param name="iri">The IRI the term definition must name.</param>
        internal static bool IsLocalizedTextAlias(JsonElement definition, string iri)
        {
            if (definition.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            bool hasId = false;
            bool hasLanguage = false;
            foreach (JsonProperty member in definition.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "@id":
                        if (member.Value.ValueKind != JsonValueKind.String ||
                            !string.Equals(
                                member.Value.GetString(), iri, StringComparison.Ordinal))
                        {
                            return false;
                        }
                        hasId = true;
                        break;
                    case "@language":
                        if (member.Value.ValueKind != JsonValueKind.Null &&
                            (member.Value.ValueKind != JsonValueKind.String ||
                                string.IsNullOrEmpty(member.Value.GetString())))
                        {
                            return false;
                        }
                        hasLanguage = true;
                        break;
                    default:
                        return false;
                }
            }
            return hasId && hasLanguage;
        }

        private static void WriteRootType(Utf8JsonWriter writer, UANode? root, bool isEventType)
        {
            switch (root)
            {
                case UAObjectType when isEventType:
                    // An ObjectType derived from BaseEventType projects a UA
                    // EventType, annotated with uav:eventType (WoT Binding
                    // Section 5.2) rather than the generic uav:objectType.
                    writer.WritePropertyName("@type");
                    writer.WriteStartArray();
                    writer.WriteStringValue(WotVocabulary.ThingModelType);
                    writer.WriteStringValue(WotVocabulary.EventTypeAnnotation);
                    writer.WriteEndArray();
                    break;
                case UAObjectType:
                    writer.WritePropertyName("@type");
                    writer.WriteStartArray();
                    writer.WriteStringValue(WotVocabulary.ThingModelType);
                    writer.WriteStringValue("uav:objectType");
                    writer.WriteEndArray();
                    break;
                case UAVariableType:
                    writer.WritePropertyName("@type");
                    writer.WriteStartArray();
                    writer.WriteStringValue(WotVocabulary.ThingModelType);
                    writer.WriteStringValue("uav:variableType");
                    writer.WriteEndArray();
                    break;
                case UAReferenceType:
                    writer.WritePropertyName("@type");
                    writer.WriteStartArray();
                    writer.WriteStringValue(WotVocabulary.ThingModelType);
                    writer.WriteStringValue("uav:referenceType");
                    writer.WriteEndArray();
                    break;
                case UADataType:
                    // The definition itself travels in uav:dataTypeDefinitions
                    // (§6.11). The annotation is still needed so the way back
                    // knows what NodeClass this document projects, or the
                    // DataType returns as an ObjectType.
                    writer.WritePropertyName("@type");
                    writer.WriteStartArray();
                    writer.WriteStringValue(WotVocabulary.ThingModelType);
                    writer.WriteStringValue("uav:dataType");
                    writer.WriteEndArray();
                    break;
                case UAObject:
                    writer.WriteString("@type", "uav:object");
                    break;
                case UAVariable:
                    writer.WriteString("@type", "uav:variable");
                    break;
                default:
                    writer.WriteString("@type", WotVocabulary.ThingModelType);
                    break;
            }
        }

        private static void WriteAffordances(
            Utf8JsonWriter writer,
            UANodeSet nodeSet,
            WotReferenceTypeNames referenceTypeNames,
            UANode? root,
            List<WotDiagnostic> diagnostics,
            WotNodeSetConverterOptions options,
            string defaultLocale,
            string? parentHref = null,
            string? typeDefinitionHref = null,
            IReadOnlyDictionary<string, string>? eventTypeHrefs = null,
            string? documentHref = null,
            HashSet<string>? projectedNodeIds = null,
            string? documentLocale = null,
            IReadOnlyDictionary<string, WotArgumentProperty>? resolvedArgumentProperties = null,
            bool reportUnruledTypeAffordances = true)
        {
            if (root is null)
            {
                WriteTypedComponentLinks(writer, [], parentHref, typeDefinitionHref);
                return;
            }

            Dictionary<string, UANode> index = BuildIndex(nodeSet);
            var scalarContext = new ReadableScalarContext(
                nodeSet, index, options.MaxJsonDepth, options.MaxJsonDocumentSize);
            string[]? namespaceUris = nodeSet.NamespaceUris;
            var properties = new List<UAVariable>();
            var actions = new List<UAMethod>();
            var events = new List<UANode>();
            var nestedParents = new Dictionary<string, string>(StringComparer.Ordinal);

            // HasComponent subtypes (for example HasOrderedComponent) are
            // surfaced for discovery under uav:hasComponent / uav:componentOf and
            // additionally pinned by a link whose rel is the semantic
            // ReferenceType model name and whose uav:refId is the definitive
            // ExpandedNodeId (WoT Binding Sections 5.1.2 and 5.3). Every other
            // reference the readable mapping does not carry structurally - a
            // companion model's own ReferenceType, ua:HasInterface, ua:Organizes
            // - is written as the same kind of typed link, in the direction the
            // source states it.
            var componentChildren = new List<string>();
            var componentParents = new List<string>();
            var typedComponentLinks = new List<TypedComponentLink>();
            ArrayOf<Reference> rootReferences = referenceTypeNames.GetReferences(root);
            var affordanceIds = new HashSet<string>(StringComparer.Ordinal);
            var multipleOwnershipTargets = new HashSet<string>(StringComparer.Ordinal);
            foreach (Reference reference in rootReferences)
            {
                if (reference.IsForward &&
                    reference.Value is not null &&
                    referenceTypeNames.IsOwnershipReference(reference.ReferenceType) &&
                    index.TryGetValue(reference.Value, out UANode? target) &&
                    target is UAVariable or UAMethod &&
                    !affordanceIds.Add(reference.Value))
                {
                    multipleOwnershipTargets.Add(reference.Value);
                }
            }
            affordanceIds.Clear();

            foreach (Reference reference in rootReferences)
            {
                if (reference.Value is null)
                {
                    continue;
                }
                if (referenceTypeNames.IsOwnershipReference(reference.ReferenceType))
                {
                    bool componentSubtype = referenceTypeNames.IsHasComponentReference(reference.ReferenceType) &&
                        !IsReferenceTypeNamed(reference.ReferenceType, "HasComponent", WotVocabulary.HasComponent);
                    index.TryGetValue(reference.Value, out UANode? component);
                    if (reference.IsForward &&
                        root is UAObjectType &&
                        component is UAObject &&
                        referenceTypeNames.IsHasComponentReference(reference.ReferenceType) &&
                        TypeDefinitionHref(component, nodeSet) is { } componentType &&
                        ToPortableNodeId(component.NodeId, namespaceUris) is { } declarationId &&
                        ToPortableQualifiedName(component.BrowseName, namespaceUris) is { } declarationName &&
                        referenceTypeNames.TryGetRelation(
                            reference.ReferenceType, true, out string templateRel, out string templateRefId))
                    {
                        typedComponentLinks.Add(new TypedComponentLink(
                            componentType, templateRel, templateRefId, string.Empty)
                        {
                            Declaration =
                                (declarationId, declarationName, GetBaselineModellingRule(component, nodeSet))
                        });
                        continue;
                    }
                    // An affordance's implicit ownership cannot represent several distinct ReferenceTypes.
                    if (componentSubtype || multipleOwnershipTargets.Contains(reference.Value))
                    {
                        WriteArbitraryTypedLink(
                            reference, root, index, namespaceUris, referenceTypeNames,
                            typedComponentLinks, diagnostics);
                    }
                    if (reference.IsForward && index.TryGetValue(reference.Value, out UANode? target))
                    {
                        if (target is UAVariable variable)
                        {
                            if (affordanceIds.Add(reference.Value))
                            {
                                properties.Add(variable);
                            }
                            continue;
                        }
                        else if (target is UAMethod method)
                        {
                            if (affordanceIds.Add(reference.Value))
                            {
                                actions.Add(method);
                            }
                            continue;
                        }
                    }
                    if (ToPortableNodeId(reference.Value, namespaceUris) is { } targetId)
                    {
                        (reference.IsForward ? componentChildren : componentParents).Add(targetId);
                        if (!IsReferenceTypeNamed(
                            reference.ReferenceType, "HasComponent", WotVocabulary.HasComponent) &&
                            !componentSubtype)
                        {
                            WriteArbitraryTypedLink(
                                reference, root, index, namespaceUris, referenceTypeNames,
                                typedComponentLinks, diagnostics);
                        }
                    }
                }
                else if (reference.IsForward &&
                    IsGeneratesEventReference(reference.ReferenceType) &&
                    index.TryGetValue(reference.Value, out UANode? eventType))
                {
                    events.Add(eventType);
                }
                else if (!IsStructuralReference(reference))
                {
                    WriteArbitraryTypedLink(
                        reference,
                        root,
                        index,
                        namespaceUris,
                        referenceTypeNames,
                        typedComponentLinks,
                        diagnostics);
                }
            }

            // OPC 10000-3 §7.15 lets only a type (or a Method) be the source of
            // GeneratesEvent, so the events an instance raises are the ones its
            // type definition and that type's supertypes declare. The
            // instance's own forward GeneratesEvent References read above are
            // kept as a lenient fallback for NodeSets that still state them.
            if (root is UAInstance)
            {
                foreach (UANode eventType in CollectTypeGeneratedEvents(root, nodeSet))
                {
                    if (!events.Contains(eventType))
                    {
                        events.Add(eventType);
                    }
                }
            }

            int affordanceCount = 0;

            // The event affordance names have to be settled before the actions
            // are written: Section 13.4 ties a Condition Method to the event
            // affordance it acts on *by name*, and the actions come first in
            // the object being written. Naming them here, once, is also what
            // keeps the name an action states and the name the event is written
            // under from ever drifting apart.
            var eventKeys = new List<string>(events.Count);
            var eventProjections = new List<WotConditionProjection>(events.Count);
            var eventNames = new HashSet<string>(StringComparer.Ordinal);
            for (int ii = 0; ii < events.Count; ii++)
            {
                eventKeys.Add(UniqueKey(LocalName(events[ii].BrowseName), eventNames));
                eventProjections.Add(ResolveConditionProjection(events[ii], index));
            }

            // A Condition Method OPC 10000-9 declares is a component of the
            // ConditionType, so it hangs off the EventType rather than off the
            // Thing. Collecting it here is what surfaces it as an action at
            // all, and the type that owns it is what names the event the action
            // acts on - definitely, and for any number of Condition events.
            var conditionActions = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int ii = 0; ii < events.Count; ii++)
            {
                foreach (Reference reference in events[ii].References ?? [])
                {
                    if (!reference.IsForward ||
                        reference.Value is null ||
                        !IsComponentReference(reference.ReferenceType) ||
                        !index.TryGetValue(reference.Value, out UANode? owned) ||
                        owned is not UAMethod ownedMethod ||
                        ownedMethod.NodeId is null ||
                        ConditionActionOf(ownedMethod) is null ||
                        conditionActions.ContainsKey(ownedMethod.NodeId))
                    {
                        continue;
                    }
                    actions.Add(ownedMethod);
                    conditionActions[ownedMethod.NodeId] = eventKeys[ii];
                }
            }

            int propertyCount = projectedNodeIds is null
                ? properties.Count
                : properties.Count(node => projectedNodeIds.Contains(node.NodeId ?? string.Empty));
            int actionCount = projectedNodeIds is null
                ? actions.Count
                : actions.Count(node => projectedNodeIds.Contains(node.NodeId ?? string.Empty));
            int eventBudget = Math.Max(0, options.MaxAffordanceCount - propertyCount - actionCount);
            var conditionEventKeys = new List<string>();
            // Selective output does not remove native events from the Method's pairing context.
            for (int ii = 0; ii < events.Count && (projectedNodeIds is not null || ii < eventBudget); ii++)
            {
                if (eventProjections[ii].IsCondition)
                {
                    conditionEventKeys.Add(eventKeys[ii]);
                }
            }

            // §9.1 maps a Method's arguments to the action's input and output
            // DataSchemas, so an argument Variable the schemas fully represent
            // is not also emitted as a sibling property: the same Node would
            // then be stated twice, once as an argument and once as a property
            // of the Thing.
            var representedArguments = new HashSet<string>(StringComparer.Ordinal);
            Dictionary<string, WotMethodArguments> methodArguments =
                CollectMethodArguments(
                    actions, index, representedArguments, referenceTypeNames, resolvedArgumentProperties);

            // A Variable may itself hold Variables — EURange and
            // EngineeringUnits sit below an analog Variable, two levels under
            // the Node that roots this document. An argument Variable whose
            // value this direction cannot decode is held the same way. Walking
            // only the root's references leaves all of them unreachable, so they
            // are collected here and stated as properties of the same Thing,
            // each retaining its typed ownership Reference to its parent.
            CollectOwnedVariables(
                actions, properties, index, nestedParents, namespaceUris, representedArguments,
                affordanceIds, referenceTypeNames);
            CollectNestedVariables(properties, index, nestedParents, namespaceUris, referenceTypeNames);

            WriteComponentArray(writer, "uav:hasComponent", componentChildren);
            WriteComponentArray(writer, "uav:componentOf", componentParents);

            // Section 6.4 makes the unit of a Variable a pointer to the
            // affordance its EngineeringUnits Property projects to, so the
            // affordance names have to be settled before anything is written -
            // a pointer at a name chosen later would name nothing.
            var propertyNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var propertyKeys = new List<string>(properties.Count);
            var usedPropertyNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (UAVariable variable in properties)
            {
                string key = UniqueKey(LocalName(variable.BrowseName), usedPropertyNames);
                propertyKeys.Add(key);
                if (variable.NodeId is { Length: > 0 } propertyNodeId)
                {
                    propertyNames[propertyNodeId] = key;
                }
            }
            Dictionary<string, WotAnalogFacets> analogFacets =
                CollectAnalogFacets(properties, index, propertyNames);
            List<string>? optionalAffordances = root is UAObject or UAVariable ? null : [];

            if (properties.Count > 0)
            {
                writer.WritePropertyName("properties");
                writer.WriteStartObject();
                for (int ii = 0; ii < properties.Count; ii++)
                {
                    UAVariable variable = properties[ii];
                    if (projectedNodeIds is not null &&
                        !projectedNodeIds.Contains(variable.NodeId ?? string.Empty))
                    {
                        continue;
                    }
                    if (!CheckAffordanceBudget(ref affordanceCount, options, diagnostics))
                    {
                        break;
                    }
                    writer.WritePropertyName(propertyKeys[ii]);
                    nestedParents.TryGetValue(variable.NodeId ?? string.Empty, out string? owner);
                    analogFacets.TryGetValue(
                        variable.NodeId ?? string.Empty, out WotAnalogFacets? facets);
                    if (facets?.Units is { } units)
                    {
                        ResolveQudtMapping(
                            units, ToPortableNodeId(variable.NodeId, namespaceUris),
                            options.UnitMappingProvider, options.QuantityKindMappingProvider,
                            out string? unitIri, out string? quantityKindIri, out WotQuantityKindMapping? mapping);
                        facets.UnitIri = unitIri;
                        facets.QuantityKindIri = quantityKindIri;
                        if (mapping is not null)
                        {
                            ReportQuantityKindMapping(mapping, variable.NodeId, diagnostics);
                        }
                    }
                    WriteVariableAffordance(
                        writer, variable, namespaceUris, nodeSet, defaultLocale,
                        facets, owner, referenceTypeNames, documentLocale, scalarContext);
                    AddOptionalAffordance(optionalAffordances, "properties", propertyKeys[ii], variable, nodeSet);
                    if (reportUnruledTypeAffordances && root is (UAObjectType or UAVariableType))
                    {
                        ReportUnruledTypeAffordance(
                            diagnostics, "properties", propertyKeys[ii], variable, nodeSet, documentHref);
                    }
                }
                writer.WriteEndObject();
            }

            if (actions.Count > 0)
            {
                writer.WritePropertyName("actions");
                writer.WriteStartObject();
                var used = new HashSet<string>(StringComparer.Ordinal);
                foreach (UAMethod method in actions)
                {
                    string key = UniqueKey(LocalName(method.BrowseName), used);
                    if (projectedNodeIds is not null &&
                        !projectedNodeIds.Contains(method.NodeId ?? string.Empty))
                    {
                        continue;
                    }
                    if (!CheckAffordanceBudget(ref affordanceCount, options, diagnostics))
                    {
                        break;
                    }
                    writer.WritePropertyName(key);
                    methodArguments.TryGetValue(
                        method.NodeId ?? string.Empty, out WotMethodArguments arguments);
                    conditionActions.TryGetValue(
                        method.NodeId ?? string.Empty, out string? owningEventKey);
                    (string, string)? condition = TryResolveConditionAffordance(
                        method, owningEventKey, conditionEventKeys, ref arguments,
                        diagnostics, out string conditionAction, out string actsOn)
                        ? (conditionAction, actsOn)
                        : null;
                    WriteMethodAffordance(
                        writer, method, namespaceUris, nodeSet, defaultLocale, root, arguments,
                        condition, referenceTypeNames, scalarContext);
                    AddOptionalAffordance(optionalAffordances, "actions", key, method, nodeSet);
                    if (reportUnruledTypeAffordances && root is (UAObjectType or UAVariableType))
                    {
                        ReportUnruledTypeAffordance(diagnostics, "actions", key, method, nodeSet, documentHref);
                    }
                }
                writer.WriteEndObject();
            }

            if (events.Count > 0)
            {
                writer.WritePropertyName("events");
                writer.WriteStartObject();
                for (int ii = 0; ii < events.Count; ii++)
                {
                    if (projectedNodeIds is not null &&
                        !projectedNodeIds.Contains(events[ii].NodeId ?? string.Empty))
                    {
                        continue;
                    }
                    if (!CheckAffordanceBudget(ref affordanceCount, options, diagnostics))
                    {
                        break;
                    }
                    writer.WritePropertyName(eventKeys[ii]);
                    WriteEventAffordance(
                        writer, events[ii], namespaceUris, nodeSet, index, defaultLocale, root,
                        eventProjections[ii],
                        ResolveEventTypeHref(events[ii], eventTypeHrefs, documentHref), scalarContext);
                    AddOptionalAffordance(optionalAffordances, "events", eventKeys[ii], events[ii], nodeSet);
                }
                writer.WriteEndObject();
            }

            if (optionalAffordances is not null)
            {
                WriteComponentArray(writer, "tm:optional", optionalAffordances);
            }
            WriteTypedComponentLinks(
                writer, typedComponentLinks, parentHref, typeDefinitionHref);
        }

        /// <summary>
        /// Records the W3C optionality of an emitted Thing Model affordance without replacing its UA modelling rule.
        /// </summary>
        private static void AddOptionalAffordance(
            List<string>? optionalAffordances,
            string collection,
            string key,
            UANode node,
            UANodeSet nodeSet)
        {
            if (optionalAffordances is not null &&
                GetBaselineModellingRule(node, nodeSet) is "Optional" or "OptionalPlaceholder" or "MandatoryPlaceholder")
            {
                optionalAffordances.Add("/" + collection + "/" + EscapePointerToken(key));
            }
        }

        /// <summary>
        /// Reports type affordances whose instance optionality is not stated by a supported modelling rule.
        /// </summary>
        private static void ReportUnruledTypeAffordance(
            List<WotDiagnostic> diagnostics,
            string collection,
            string key,
            UANode node,
            UANodeSet nodeSet,
            string? documentHref)
        {
            if (GetBaselineModellingRule(node, nodeSet) is not null)
            {
                return;
            }
            diagnostics.Add(new WotDiagnostic(
                WotDiagnosticSeverity.Warning,
                WotDiagnosticCode.UnruledTypeAffordance,
                "The type member has no supported local modelling rule. The exporter cannot infer a tm:optional " +
                    "entry from this member; check the effective declaration.",
                new WotLocation(
                    jsonPointer: "/" + collection + "/" + EscapePointerToken(key),
                    nodeId: node.NodeId,
                    reference: documentHref)));
        }

        /// <summary>
        /// Writes a Variable's initial <c>Value</c> as the property's <c>default</c>.
        /// </summary>
        /// <remarks>
        /// A NodeSet <c>Value</c> is a UA-XML fragment. Only the scalar shapes
        /// this converter can rebuild exactly are carried, because a value the
        /// forward direction could not reconstruct would turn a gap the
        /// completeness check reports into a value that is quietly wrong.
        /// </remarks>
        private static void WriteVariableValue(
            Utf8JsonWriter writer,
            UAVariable variable,
            UANodeSet? nodeSet = null,
            string member = "default")
        {
            System.Xml.XmlElement? value = variable.Value;
            if (value is null || value.NamespaceURI != UaXmlNamespace)
            {
                return;
            }
            if (nodeSet is not null &&
                VariableValueElementName(ResolveArchivedAlias(
                    variable.DataType,
                    NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance))) is null)
            {
                return;
            }
            switch (value.LocalName)
            {
                case "Boolean":
                    if (bool.TryParse(value.InnerText, out bool flag))
                    {
                        writer.WriteBoolean(member, flag);
                    }
                    return;
                case "String":
                    writer.WriteString(member, value.InnerText);
                    return;
                case "SByte":
                case "Int16":
                case "Int32":
                case "Int64":
                    if (long.TryParse(
                        value.InnerText,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out long signed))
                    {
                        writer.WriteNumber(member, signed);
                    }
                    return;
                case "Byte":
                case "UInt16":
                case "UInt32":
                case "UInt64":
                    if (ulong.TryParse(
                        value.InnerText,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out ulong unsigned))
                    {
                        writer.WriteNumber(member, unsigned);
                    }
                    return;
                case "Float":
                    if (float.TryParse(
                        value.InnerText,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out float single) &&
                        !float.IsNaN(single) &&
                        !float.IsInfinity(single))
                    {
                        writer.WriteNumber(member, single);
                    }
                    return;
                case "Double":
                    if (double.TryParse(
                        value.InnerText,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double number) &&
                        !double.IsNaN(number) &&
                        !double.IsInfinity(number))
                    {
                        WotJsonCanonicalizer.WriteNumber(writer, member, number);
                    }
                    return;
                case "LocalizedText":
                    // A LocalizedText carries an optional Locale. Only the
                    // Locale-free form maps onto a plain string, so one that
                    // states a Locale is left to the projection.
                    if (value.ChildNodes.Count == 1 &&
                        string.Equals(
                            value.FirstChild?.LocalName, "Text", StringComparison.Ordinal))
                    {
                        writer.WriteString(member, value.FirstChild!.InnerText);
                    }
                    return;
                default:
                    return;
            }
        }

        /// <summary>
        /// Resolves a Variable's <c>DataType</c> attribute — which a NodeSet may
        /// write as an alias such as <c>Boolean</c> — to a portable
        /// ExpandedNodeId, or <c>null</c> when it states no identifier.
        /// </summary>
        /// <remarks>
        /// A <c>DataType</c> attribute is free text in the schema, so one that
        /// names an alias no <c>Aliases</c> table declares, or that starts like
        /// an identifier and is not one, states nothing definitive. The
        /// DataSchema's json type stays the only claim rather than the
        /// conversion failing over a value it was only trying to enrich.
        /// </remarks>
        /// <param name="dataType">The data type.</param>
        /// <param name="nodeSet">The node set.</param>
        internal static string? ToPortableDataTypeId(string? dataType, UANodeSet nodeSet)
        {
            if (string.IsNullOrEmpty(dataType))
            {
                return null;
            }
            if (!NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance).TryResolve(
                dataType!, out string resolved))
            {
                resolved = dataType!;
            }
            if (!LooksLikeNodeId(resolved))
            {
                return null;
            }
            try
            {
                return ToPortableNodeId(resolved, nodeSet.NamespaceUris);
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (ServiceResultException)
            {
                return null;
            }
        }

        private static bool LooksLikeNodeId(string value)
        {
            return value.StartsWith("i=", StringComparison.Ordinal) ||
                value.StartsWith("ns=", StringComparison.Ordinal) ||
                value.StartsWith("nsu=", StringComparison.Ordinal) ||
                value.StartsWith("s=", StringComparison.Ordinal) ||
                value.StartsWith("g=", StringComparison.Ordinal) ||
                value.StartsWith("b=", StringComparison.Ordinal);
        }

        private static void WriteAffordanceLinks(
            Utf8JsonWriter writer,
            UANode node,
            UANodeSet nodeSet,
            WotReferenceTypeNames? referenceTypeNames)
        {
            string? typeDefinition = TypeDefinitionHref(node, nodeSet);
            INodeSetAliasResolver aliases = NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance);
            var links = new List<TypedComponentLink>();
            ArrayOf<Reference> references = referenceTypeNames?.GetReferences(node) ??
                new ArrayOf<Reference>(node.References ?? []);
            int ownershipCount = 0;
            foreach (Reference reference in references)
            {
                if (!reference.IsForward &&
                    (referenceTypeNames?.IsOwnershipReference(reference.ReferenceType) ??
                        IsComponentReference(reference.ReferenceType)))
                {
                    ownershipCount++;
                }
            }
            foreach (Reference reference in references)
            {
                string type = ResolveArchivedAlias(reference.ReferenceType, aliases);
                if (reference.IsForward ||
                    !(referenceTypeNames?.IsOwnershipReference(type) ?? IsComponentReference(type)) ||
                    (type == WotVocabulary.HasComponent &&
                        typeDefinition != WotVocabulary.PropertyType &&
                        ownershipCount == 1) ||
                    referenceTypeNames is null ||
                    !referenceTypeNames.TryGetRelation(
                        reference.ReferenceType, isForward: false, out string rel, out string refId) ||
                    ToPortableNodeId(
                        ResolveArchivedAlias(reference.Value, aliases), nodeSet.NamespaceUris) is not { } target)
                {
                    continue;
                }
                links.Add(new TypedComponentLink(target, rel, refId, string.Empty));
            }
            WriteTypedComponentLinks(writer, links, typeDefinitionHref: typeDefinition);
        }

        /// <summary>
        /// Reads the portable ExpandedNodeId of a Node's <c>HasTypeDefinition</c>
        /// target, or <c>null</c> when it declares none.
        /// </summary>
        private static string? TypeDefinitionHref(UANode? node, UANodeSet nodeSet)
        {
            INodeSetAliasResolver aliases = NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance);
            foreach (Reference reference in node?.References ?? [])
            {
                if (reference.IsForward &&
                    string.Equals(
                        ResolveArchivedAlias(reference.ReferenceType, aliases), "i=40", StringComparison.Ordinal) &&
                    reference.Value is { Length: > 0 })
                {
                    return ToPortableNodeId(ResolveArchivedAlias(reference.Value, aliases), nodeSet.NamespaceUris);
                }
            }
            return null;
        }

        private static void WriteComponentArray(
            Utf8JsonWriter writer,
            string name,
            List<string> targets)
        {
            if (targets.Count == 0)
            {
                return;
            }
            writer.WritePropertyName(name);
            writer.WriteStartArray();
            foreach (string target in targets)
            {
                writer.WriteStringValue(target);
            }
            writer.WriteEndArray();
        }

        /// <summary>
        /// Writes the document's <c>links</c> array: the typed component links a
        /// Node carries, the <c>uav:componentOf</c> link naming the document that
        /// owns its parent when this document describes a nested Object of a
        /// document set, and the definitive <c>ua:HasTypeDefinition</c> link of
        /// §5.2.1. They share one array because a JSON object cannot carry
        /// <c>links</c> twice.
        /// </summary>
        private static void WriteTypedComponentLinks(
            Utf8JsonWriter writer,
            List<TypedComponentLink> links,
            string? parentHref = null,
            string? typeDefinitionHref = null)
        {
            if (links.Count == 0 &&
                string.IsNullOrEmpty(parentHref) &&
                string.IsNullOrEmpty(typeDefinitionHref))
            {
                return;
            }
            writer.WritePropertyName("links");
            writer.WriteStartArray();
            if (!string.IsNullOrEmpty(typeDefinitionHref))
            {
                writer.WriteStartObject();
                writer.WriteString("rel", "ua:HasTypeDefinition");
                writer.WriteString("href", typeDefinitionHref);
                writer.WriteEndObject();
            }
            if (!string.IsNullOrEmpty(parentHref))
            {
                writer.WriteStartObject();
                writer.WriteString("rel", "uav:componentOf");
                writer.WriteString("href", parentHref);
                writer.WriteString("type", "application/td+json");
                writer.WriteEndObject();
            }
            foreach (TypedComponentLink link in links)
            {
                writer.WriteStartObject();
                writer.WriteString("rel", link.Rel);
                writer.WriteString("href", link.Target);
                writer.WriteString("uav:refId", link.RefType);

                // refName is link metadata. Only a declaration's browseName names a newly created Node.
                if (link.RefName.Length != 0)
                {
                    writer.WriteString("uav:refName", link.RefName);
                }
                if (link.Declaration is { } declaration)
                {
                    writer.WritePropertyName("uav:declaration");
                    writer.WriteStartObject();
                    writer.WriteString("uav:id", declaration.NodeId);
                    writer.WriteString("uav:browseName", declaration.BrowseName);
                    WriteOptional(writer, "uav:modellingRule", declaration.ModellingRule);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        /// <summary>
        /// Adds the Variables a Method holds that its action's schemas do not
        /// already represent, as properties naming the Method.
        /// </summary>
        /// <remarks>
        /// §9.1 maps a Method to an action, and its arguments belong in that
        /// action's input and output schemas, which
        /// <see cref="CollectMethodArguments"/> derives from the
        /// <c>Argument</c> structures the argument Variables hold. A Variable
        /// those schemas represent is therefore skipped here. Anything else the
        /// Method holds - an argument list whose value this direction cannot
        /// decode, or a Property of its own - is still carried readably in its
        /// own right, with the Method it belongs to stated, so no Node is lost
        /// and none is re-parented.
        /// </remarks>
        private static void CollectOwnedVariables(
            List<UAMethod> actions,
            List<UAVariable> properties,
            Dictionary<string, UANode> index,
            Dictionary<string, string> nestedParents,
            string[]? namespaceUris,
            HashSet<string> representedArguments,
            HashSet<string> affordanceIds,
            WotReferenceTypeNames? referenceTypeNames = null)
        {
            foreach (UAMethod method in actions)
            {
                if (method.NodeId is null)
                {
                    continue;
                }
                string? portableOwner = ToPortableNodeId(method.NodeId, namespaceUris);
                ArrayOf<Reference> references = referenceTypeNames?.GetReferences(method) ??
                    new ArrayOf<Reference>(method.References ?? []);
                foreach (Reference reference in references)
                {
                    if (reference.Value is null ||
                        !reference.IsForward ||
                        !(referenceTypeNames?.IsOwnershipReference(reference.ReferenceType) ??
                            IsComponentReference(reference.ReferenceType)) ||
                        !index.TryGetValue(reference.Value, out UANode? target) ||
                        target is not UAVariable argument ||
                        argument.NodeId is null ||
                        representedArguments.Contains(argument.NodeId) ||
                        !affordanceIds.Add(argument.NodeId))
                    {
                        continue;
                    }
                    properties.Add(argument);
                    if (!string.IsNullOrEmpty(portableOwner))
                    {
                        nestedParents[argument.NodeId] = portableOwner!;
                    }
                }
            }
        }

        /// <summary>
        /// Adds the Variables held by Variables already collected, to any depth.
        /// </summary>
        /// <remarks>
        /// The walk is breadth-first over the list being built, so a child
        /// discovered here is itself examined for children. Each addition
        /// records the Variable it belongs to, which is what lets the reverse
        /// direction re-parent it rather than hanging it off the Thing.
        /// </remarks>
        private static void CollectNestedVariables(
            List<UAVariable> properties,
            Dictionary<string, UANode> index,
            Dictionary<string, string> nestedParents,
            string[]? namespaceUris,
            WotReferenceTypeNames? referenceTypeNames = null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (UAVariable variable in properties)
            {
                if (variable.NodeId is not null)
                {
                    seen.Add(variable.NodeId);
                }
            }
            for (int ii = 0; ii < properties.Count; ii++)
            {
                UAVariable parent = properties[ii];
                if (parent.NodeId is null)
                {
                    continue;
                }
                string? portableParent = ToPortableNodeId(parent.NodeId, namespaceUris);
                ArrayOf<Reference> references = referenceTypeNames?.GetReferences(parent) ??
                    new ArrayOf<Reference>(parent.References ?? []);
                foreach (Reference reference in references)
                {
                    if (reference.Value is null ||
                        !reference.IsForward ||
                        !(referenceTypeNames?.IsOwnershipReference(reference.ReferenceType) ??
                            IsComponentReference(reference.ReferenceType)) ||
                        !index.TryGetValue(reference.Value, out UANode? target) ||
                        target is not UAVariable child ||
                        child.NodeId is null ||
                        !seen.Add(child.NodeId))
                    {
                        continue;
                    }
                    properties.Add(child);
                    if (!string.IsNullOrEmpty(portableParent))
                    {
                        nestedParents[child.NodeId] = portableParent!;
                    }
                }
            }
        }

        private static void WriteVariableAffordance(
            Utf8JsonWriter writer,
            UAVariable variable,
            string[]? namespaceUris,
            UANodeSet nodeSet,
            string defaultLocale,
            WotAnalogFacets? analogFacets = null,
            string? componentOf = null,
            WotReferenceTypeNames? referenceTypeNames = null,
            string? documentLocale = null,
            ReadableScalarContext? scalarContext = null)
        {
            writer.WriteStartObject();
            writer.WriteString("@type", "uav:variable");
            if (componentOf is not null)
            {
                ArrayOf<Reference> references = referenceTypeNames?.GetReferences(variable) ??
                    new ArrayOf<Reference>(variable.References ?? []);
                foreach (Reference reference in references)
                {
                    if (!reference.IsForward &&
                        ((referenceTypeNames?.IsHasComponentReference(reference.ReferenceType) ??
                            IsHasComponentReference(reference.ReferenceType, nodeSet, null)) ||
                            (IsBaseNamespaceBrowseName(variable.BrowseName, EuRangeBrowseName) &&
                                IsReferenceTypeNamed(reference.ReferenceType, "HasProperty",
                                    WotVocabulary.HasProperty))) &&
                        ToPortableNodeId(reference.Value, namespaceUris) == componentOf)
                    {
                        writer.WritePropertyName("uav:componentOf");
                        writer.WriteStartArray();
                        writer.WriteStringValue(componentOf);
                        writer.WriteEndArray();
                        break;
                    }
                }
            }
            WriteLocalizedTextContext(writer, variable.DisplayName, variable.Description, defaultLocale);
            WriteLocalizedTitle(writer, variable.DisplayName, defaultLocale);
            WriteLocalizedDescription(writer, variable.Description, defaultLocale);
            WriteOptional(
                writer,
                "uav:browseName",
                ToPortableQualifiedName(variable.BrowseName, namespaceUris));
            WriteOptional(writer, "uav:id", ToPortableNodeId(variable.NodeId, namespaceUris));

            // Section 5.2.1 puts the definitive type-binding link on an
            // affordance as well as on the Thing. Without it every Variable
            // converts back as a BaseDataVariableType, and a Client browsing for
            // AnalogUnitType, PropertyType or TwoStateDiscreteType finds none.
            WriteAffordanceLinks(writer, variable, nodeSet, referenceTypeNames);

            // Section 6.4 makes the affordance a EngineeringUnits Property
            // projects a string-valued one: what a client reads there at run
            // time is the unit string, and the EUInformation structure behind
            // it travels under uav:engineeringUnits with the definitive
            // DataType of Section 5.4 alongside.
            bool isUnitAffordance = IsUnitAffordance(variable);
            string? dataType = isUnitAffordance
                ? WotVocabulary.String
                : variable.DataType;
            if (scalarContext is null)
            {
                WriteRankedJsonType(writer, dataType, variable.ValueRank);
            }
            else
            {
                WriteArgumentValueType(
                    writer, dataType, variable.ValueRank, nodeSet, defaultLocale, scalarContext,
                    new HashSet<string>(StringComparer.Ordinal), writeElementMetadata: false);
            }

            // §9.1 gives a DataType one readable channel, the DataSchema's json
            // type, and that channel carries six types — so a LocalizedText and
            // a String come back the same. §5.4 states the definitive DataType
            // at property level, and the reverse direction prefers it.
            WriteOptional(
                writer,
                "uav:mapToType",
                ToPortableDataTypeId(variable.DataType, nodeSet));

            // §9.1 maps a Variable's DataType together with its ValueRank and
            // ArrayDimensions. The json type says only whether the value is an
            // array, so the rank is what separates a scalar from a
            // one-dimensional array of the same type, and from the three ranks
            // that fix neither.
            WriteVariableRank(writer, variable.ValueRank, variable.ArrayDimensions);

            // §9.1 maps a Variable's Value onto the property's value. Only the
            // shapes this converter can rebuild exactly are written: emitting a
            // value it could not reconstruct would trade a reported gap for a
            // silent corruption.
            WriteVariableValue(writer, variable, nodeSet);

            // Sections 6.4 and 6.4.1: the engineering unit, its authority and
            // identity, and the two ranges that say what the value means.
            WriteAnalogFacets(writer, analogFacets, defaultLocale);
            WriteEngineeringUnits(writer, variable, defaultLocale, documentLocale);

            bool readable = (variable.AccessLevel & AccessLevelCurrentRead) != 0;
            bool writable = (variable.AccessLevel & AccessLevelCurrentWrite) != 0;
            if (readable && !writable)
            {
                writer.WriteBoolean("readOnly", true);
            }
            else if (writable && !readable)
            {
                writer.WriteBoolean("writeOnly", true);
            }
            if (readable)
            {
                // This advertises observation through the WoT binding. It does
                // not define core UA monitorability; any Variable may be a
                // MonitoredItem when the Server grants access.
                writer.WriteBoolean("observable", true);
            }

            WriteModellingRule(writer, variable, nodeSet);
            writer.WriteEndObject();
        }

        private static void WriteMethodAffordance(
            Utf8JsonWriter writer,
            UAMethod method,
            string[]? namespaceUris,
            UANodeSet nodeSet,
            string defaultLocale,
            UANode contextRoot,
            WotMethodArguments arguments,
            (string Action, string ActsOn)? condition,
            WotReferenceTypeNames? referenceTypeNames = null,
            ReadableScalarContext? scalarContext = null)
        {
            writer.WriteStartObject();
            writer.WriteString("@type", "uav:method");
            WriteLocalizedTextContext(
                writer, method.DisplayName, method.Description, defaultLocale,
                inheritedTitleLanguage: GetGeneratedTermLanguage(contextRoot.DisplayName, defaultLocale),
                inheritedDescriptionLanguage: GetGeneratedTermLanguage(contextRoot.Description, defaultLocale));
            WriteLocalizedTitle(writer, method.DisplayName, defaultLocale);
            WriteLocalizedDescription(writer, method.Description, defaultLocale);
            WriteOptional(
                writer,
                "uav:browseName",
                ToPortableQualifiedName(method.BrowseName, namespaceUris));
            WriteOptional(writer, "uav:id", ToPortableNodeId(method.NodeId, namespaceUris));
            WriteAffordanceLinks(writer, method, nodeSet, referenceTypeNames);

            // Section 13.4: a Method OPC 10000-9 declares on a ConditionType is
            // invoked through the ordinary WoT action, and the two terms are
            // what say which Method it is and which Condition it acts on.
            if (condition is { } pairing)
            {
                writer.WriteString(ConditionActionTerm, pairing.Action);
                writer.WriteString(ActsOnTerm, pairing.ActsOn);
            }

            // §9.1: the Method's input and output arguments are the action's
            // input and output DataSchemas.
            scalarContext ??= new ReadableScalarContext(nodeSet);
            WriteArgumentSchema(writer, InputMember, arguments.Input, nodeSet, defaultLocale, scalarContext);
            WriteArgumentSchema(writer, OutputMember, arguments.Output, nodeSet, defaultLocale, scalarContext);
            WriteModellingRule(writer, method, nodeSet);
            writer.WriteEndObject();
        }

        private static void WriteEventAffordance(
            Utf8JsonWriter writer,
            UANode eventType,
            string[]? namespaceUris,
            UANodeSet nodeSet,
            Dictionary<string, UANode> index,
            string defaultLocale,
            UANode contextRoot,
            WotConditionProjection projection,
            string? eventTypeHref = null,
            ReadableScalarContext? scalarContext = null)
        {
            writer.WriteStartObject();
            // Section 5.2: @type uav:eventType is the sole annotation that
            // records an EventType projection. OPC 10101-1 defines no
            // parallel boolean flag, so nothing else states event identity.
            writer.WriteString("@type", WotVocabulary.EventTypeAnnotation);
            WriteLocalizedTextContext(
                writer, eventType.DisplayName, eventType.Description, defaultLocale,
                inheritedTitleLanguage: GetGeneratedTermLanguage(contextRoot.DisplayName, defaultLocale),
                inheritedDescriptionLanguage: GetGeneratedTermLanguage(contextRoot.Description, defaultLocale));
            WriteLocalizedTitle(writer, eventType.DisplayName, defaultLocale);
            WriteLocalizedDescription(writer, eventType.Description, defaultLocale);
            WriteOptional(
                writer,
                "uav:browseName",
                ToPortableQualifiedName(eventType.BrowseName, namespaceUris));
            WriteOptional(writer, "uav:id", ToPortableNodeId(eventType.NodeId, namespaceUris));

            // Section 6.1: where the set carries a Thing Model of the EventType
            // Node itself, the affordance names it and a consumer derives every
            // select clause from that definition's data. The link is written
            // only where the definition is a document a consumer can reach: a
            // reference to a document the set does not hold would state a fast
            // path nothing can follow.
            if (!string.IsNullOrEmpty(eventTypeHref))
            {
                writer.WriteString(
                    WotEventSelectClauses.TypeDefinitionReferenceTerm, eventTypeHref);
            }

            // Sections 13.2 and 13.3: the ConditionType the event projects and
            // the notification schema its fields fill.
            WriteEventConditionAndData(
                writer, eventType, projection, namespaceUris, nodeSet, index, defaultLocale,
                scalarContext ?? new ReadableScalarContext(nodeSet, index));
            WriteModellingRule(writer, eventType, nodeSet);
            writer.WriteEndObject();
        }

        /// <summary>
        /// Names the document that carries the EventType definition of one
        /// event affordance, relative to the document being written
        /// (WoT Binding Section 6.1).
        /// </summary>
        /// <remarks>
        /// A document that projects the EventType itself does not reference
        /// itself: its own root <em>is</em> the definition, and a self-reference
        /// would be a cycle a consumer has to reject. The hrefs of a document
        /// set are its keys and carry no path structure, so the reference is
        /// the target href as the set states it.
        /// </remarks>
        private static string? ResolveEventTypeHref(
            UANode eventType,
            IReadOnlyDictionary<string, string>? eventTypeHrefs,
            string? documentHref)
        {
            if (eventTypeHrefs is null ||
                eventType.NodeId is not { Length: > 0 } nodeId ||
                !eventTypeHrefs.TryGetValue(nodeId, out string? href) ||
                string.IsNullOrEmpty(href) ||
                string.Equals(href, documentHref, StringComparison.Ordinal))
            {
                return null;
            }
            return href;
        }

        private static void WriteModellingRule(Utf8JsonWriter writer, UANode node, UANodeSet? nodeSet = null)
        {
            string? rule = GetBaselineModellingRule(node, nodeSet);
            if (rule is not null)
            {
                writer.WriteString("uav:modellingRule", rule);
            }
        }

        private static Dictionary<string, UANode> BuildIndex(UANodeSet nodeSet)
        {
            return BuildIndex(nodeSet.Items ?? []);
        }

        private static Dictionary<string, UANode> BuildIndex(IEnumerable<UANode> nodes)
        {
            var index = new Dictionary<string, UANode>(StringComparer.Ordinal);
            foreach (UANode node in nodes)
            {
                if (!string.IsNullOrEmpty(node.NodeId))
                {
                    index[node.NodeId!] = node;
                }
            }
            return index;
        }

        /// <summary>
        /// Chooses the Node a NodeSet's readable projection is written about.
        /// </summary>
        /// <remarks>
        /// An EventType another Node in the same document generates is never
        /// that Node: it is a declaration that Node <em>uses</em>, and Section
        /// 9.1 projects it as an event affordance of the Node that generates
        /// it. Without that exclusion a NodeSet holding one Object and the
        /// EventType it raises would be written about the EventType, and the
        /// Object - with its properties, its actions and the event itself -
        /// would not appear at all.
        /// </remarks>
        private static UANode? SelectRootNode(UANodeSet nodeSet)
        {
            if (nodeSet.Items is null || nodeSet.Items.Length == 0)
            {
                return null;
            }
            HashSet<string> generated = CollectGeneratedEventTypes(nodeSet);

            // A type that only carries an instance's events is folded into
            // that instance's document, so it is never the root itself.
            generated.UnionWith(CollectEventSourceTypes(nodeSet));
            return FirstOf<UAObjectType>(nodeSet, generated)
                ?? FirstOf<UAObject>(nodeSet, generated)
                ?? FirstOf<UAVariableType>(nodeSet, generated)
                ?? FirstOf<UAType>(nodeSet, generated)
                ?? nodeSet.Items[0];
        }

        /// <summary>
        /// Collects the EventTypes some Node of the NodeSet generates.
        /// </summary>
        private static HashSet<string> CollectGeneratedEventTypes(UANodeSet nodeSet)
        {
            var generated = new HashSet<string>(StringComparer.Ordinal);
            INodeSetAliasResolver aliases =
                NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance);
            Dictionary<string, UANode> index = BuildResolvedIndex(nodeSet, aliases);
            foreach (UANode node in nodeSet.Items!)
            {
                foreach (Reference reference in node.References ?? [])
                {
                    if (reference.IsForward &&
                        reference.Value is { Length: > 0 } target &&
                        (IsGeneratesEventReference(reference.ReferenceType) ||
                            IsEventSourceReference(reference.ReferenceType, aliases)))
                    {
                        // Root selection compares NodeIds as the NodeSet
                        // states them, so a target named through an alias is
                        // recorded under the NodeId of the Node it names.
                        generated.Add(target);
                        if (index.TryGetValue(ResolveArchivedAlias(target, aliases), out UANode? eventType) &&
                            eventType.NodeId is { Length: > 0 } eventTypeId)
                        {
                            generated.Add(eventTypeId);
                        }
                    }
                }
            }
            return generated;
        }

        private static UANode? FirstOf<T>(UANodeSet nodeSet, HashSet<string> generated)
            where T : UANode
        {
            foreach (UANode node in nodeSet.Items!)
            {
                if (node is T && !generated.Contains(node.NodeId ?? string.Empty))
                {
                    return node;
                }
            }
            return null;
        }

        private static bool CheckAffordanceBudget(
            ref int count,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics)
        {
            if (count >= options.MaxAffordanceCount)
            {
                if (count == options.MaxAffordanceCount)
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.AffordanceCountExceeded,
                        $"The affordance count exceeded the configured limit of {options.MaxAffordanceCount}."));
                    count++;
                }
                return false;
            }
            count++;
            return true;
        }

        private static bool IsComponentReference(string? referenceType)
        {
            return string.Equals(referenceType, "HasComponent", StringComparison.Ordinal) ||
                string.Equals(referenceType, "HasProperty", StringComparison.Ordinal) ||
                string.Equals(referenceType, WotVocabulary.HasComponent, StringComparison.Ordinal) ||
                string.Equals(referenceType, WotVocabulary.HasProperty, StringComparison.Ordinal) ||
                WotVocabulary.TryGetHasComponentSubtype(referenceType, out _);
        }

        /// <summary>
        /// Collects the EventTypes the type definition of an instance - and
        /// every supertype of it the NodeSet holds - declares through
        /// <c>GeneratesEvent</c> or <c>AlwaysGeneratesEvent</c>, nearest type
        /// first.
        /// </summary>
        /// <remarks>
        /// A NodeSet may name a ReferenceType, a type or an EventType through
        /// an alias it declares, so every step resolves the NodeSet's aliases
        /// before it looks the target up.
        /// </remarks>
        private static List<UANode> CollectTypeGeneratedEvents(
            UANode instance,
            UANodeSet nodeSet)
        {
            INodeSetAliasResolver aliases =
                NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance);
            Dictionary<string, UANode> index = BuildResolvedIndex(nodeSet, aliases);
            var events = new List<UANode>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            string? typeId = FindReferenceTarget(
                instance, aliases, WotVocabulary.HasTypeDefinition, isForward: true);
            while (typeId is not null &&
                visited.Add(typeId) &&
                index.TryGetValue(typeId, out UANode? type) &&
                type is UAType)
            {
                foreach (Reference reference in type.References ?? [])
                {
                    if (reference.IsForward &&
                        IsEventSourceReference(reference.ReferenceType, aliases) &&
                        index.TryGetValue(ResolveArchivedAlias(reference.Value, aliases), out UANode? eventType) &&
                        !events.Contains(eventType))
                    {
                        events.Add(eventType);
                    }
                }
                typeId = FindReferenceTarget(type, aliases, WotVocabulary.HasSubtype, isForward: false);
            }
            return events;
        }

        /// <summary>
        /// Indexes the Nodes of a NodeSet by their NodeId with the NodeSet's
        /// declared aliases resolved, so a Reference that names its target
        /// through an alias finds it.
        /// </summary>
        private static Dictionary<string, UANode> BuildResolvedIndex(
            UANodeSet nodeSet,
            INodeSetAliasResolver aliases)
        {
            var index = new Dictionary<string, UANode>(StringComparer.Ordinal);
            foreach (UANode node in nodeSet.Items ?? [])
            {
                string id = ResolveArchivedAlias(node.NodeId, aliases);
                if (id.Length != 0)
                {
                    index[id] = node;
                }
            }
            return index;
        }

        /// <summary>
        /// Gets the alias-resolved target of the first Reference of a
        /// ReferenceType, or <c>null</c> when the Node states none.
        /// </summary>
        private static string? FindReferenceTarget(
            UANode node,
            INodeSetAliasResolver aliases,
            string referenceTypeId,
            bool isForward)
        {
            foreach (Reference reference in node.References ?? [])
            {
                if (reference.IsForward == isForward &&
                    reference.Value is { Length: > 0 } &&
                    ResolveArchivedAlias(reference.ReferenceType, aliases) == referenceTypeId)
                {
                    return ResolveArchivedAlias(reference.Value, aliases);
                }
            }
            return null;
        }

        /// <summary>
        /// Gets whether a ReferenceType states an event source: OPC 10000-3
        /// §7.15 <c>GeneratesEvent</c> or its standard subtype
        /// <c>AlwaysGeneratesEvent</c>.
        /// </summary>
        private static bool IsEventSourceReference(string? referenceType, INodeSetAliasResolver aliases)
        {
            string resolved = ResolveArchivedAlias(referenceType, aliases);
            return resolved == WotVocabulary.GeneratesEvent || resolved == AlwaysGeneratesEventId;
        }

        private const string AlwaysGeneratesEventId = "i=3065";

        /// <summary>
        /// Collects the types the forward conversion synthesizes to carry the
        /// events of a Thing Description's instance: an ObjectType or
        /// VariableType that states nothing but its supertype and the
        /// EventTypes it generates, and is the type definition of exactly one
        /// instance of the NodeSet and of nothing else.
        /// </summary>
        /// <remarks>
        /// Such a type is not a model of its own. A single readable document
        /// folds it back into the instance it types - its events become the
        /// instance's event affordances and its supertype the instance's type
        /// binding - so the document is about the instance rather than about
        /// the type. The result holds the types' NodeIds as the NodeSet states
        /// them; every Reference is compared with its aliases resolved.
        /// </remarks>
        private static HashSet<string> CollectEventSourceTypes(UANodeSet nodeSet)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (nodeSet.Items is null)
            {
                return result;
            }
            INodeSetAliasResolver aliases =
                NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance);
            var candidates = new Dictionary<string, UANode>(StringComparer.Ordinal);
            foreach (UANode node in nodeSet.Items)
            {
                if (node is UAObjectType or UAVariableType &&
                    node.NodeId is { Length: > 0 } &&
                    IsEventSourceTypeShape(node, aliases))
                {
                    candidates[ResolveArchivedAlias(node.NodeId, aliases)] = node;
                }
            }
            if (candidates.Count == 0)
            {
                return result;
            }

            var typedBy = new Dictionary<string, int>(StringComparer.Ordinal);
            var otherwiseReferenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (UANode node in nodeSet.Items)
            {
                foreach (Reference reference in node.References ?? [])
                {
                    string target = ResolveArchivedAlias(reference.Value, aliases);
                    if (!candidates.ContainsKey(target))
                    {
                        continue;
                    }
                    if (node is UAObject or UAVariable &&
                        reference.IsForward &&
                        ResolveArchivedAlias(reference.ReferenceType, aliases) ==
                            WotVocabulary.HasTypeDefinition)
                    {
                        typedBy[target] = typedBy.TryGetValue(target, out int count) ? count + 1 : 1;
                    }
                    else
                    {
                        otherwiseReferenced.Add(target);
                    }
                }
            }
            foreach (KeyValuePair<string, UANode> candidate in candidates)
            {
                if (typedBy.TryGetValue(candidate.Key, out int count) &&
                    count == 1 &&
                    !otherwiseReferenced.Contains(candidate.Key))
                {
                    result.Add(candidate.Value.NodeId!);
                }
            }
            return result;
        }

        private static bool IsEventSourceTypeShape(UANode type, INodeSetAliasResolver aliases)
        {
            bool generates = false;
            bool hasSupertype = false;
            foreach (Reference reference in type.References ?? [])
            {
                if (reference.IsForward && IsEventSourceReference(reference.ReferenceType, aliases))
                {
                    generates = true;
                }
                else if (!reference.IsForward &&
                    !hasSupertype &&
                    ResolveArchivedAlias(reference.ReferenceType, aliases) == WotVocabulary.HasSubtype)
                {
                    hasSupertype = true;
                }
                else
                {
                    return false;
                }
            }
            return generates && hasSupertype;
        }

        /// <summary>
        /// Reads the type binding a single readable document states for its
        /// root: the root's type definition, or - when that is a type
        /// synthesized only to carry the root's events - the supertype it was
        /// derived from.
        /// </summary>
        private static string? FoldedTypeDefinitionHref(UANode? root, UANodeSet nodeSet)
        {
            INodeSetAliasResolver aliases =
                NodeSetDeclaredAliases.FromNodeSet(nodeSet, WotNodeSetAliases.Instance);
            if (root is UAObject or UAVariable &&
                FindReferenceTarget(root, aliases, WotVocabulary.HasTypeDefinition, isForward: true)
                    is { } typeId &&
                BuildResolvedIndex(nodeSet, aliases).TryGetValue(typeId, out UANode? carrier) &&
                CollectEventSourceTypes(nodeSet).Contains(carrier.NodeId!) &&
                FindReferenceTarget(carrier, aliases, WotVocabulary.HasSubtype, isForward: false)
                    is { } supertype)
            {
                // A document that states no binding projects the base type
                // for its NodeClass, so that one needs no link - and a link to
                // it could not be resolved without a local context.
                if (string.Equals(
                        supertype,
                        root is UAVariable
                            ? WotVocabulary.BaseDataVariableType
                            : WotVocabulary.BaseObjectType,
                        StringComparison.Ordinal))
                {
                    return null;
                }
                return ToPortableNodeId(supertype, nodeSet.NamespaceUris);
            }
            return TypeDefinitionHref(root, nodeSet);
        }

        private static bool IsGeneratesEventReference(string? referenceType)
        {
            return string.Equals(referenceType, "GeneratesEvent", StringComparison.Ordinal) ||
                string.Equals(referenceType, WotVocabulary.GeneratesEvent, StringComparison.Ordinal);
        }

        /// <summary>
        /// The InverseName of the ReferenceType a document projects.
        /// </summary>
        /// <remarks>
        /// OPC 10000-3 gives a ReferenceType a second name, and WoT Binding
        /// Section 5.1.2 makes that name the one a link <c>rel</c> uses to state
        /// the relation backwards. A document describing a ReferenceType must
        /// therefore carry it, or the local context built from that document
        /// could resolve only half of what the ReferenceType answers to and
        /// every inverse relation of a companion model would lose its
        /// direction.
        /// </remarks>
        internal const string InverseNameTerm = "uav:inverseName";

        /// <summary>
        /// Whether the ReferenceType a document projects is symmetric, in which
        /// case its two directions are the same relation.
        /// </summary>
        internal const string SymmetricTerm = "uav:symmetric";

        /// <summary>
        /// Writes the names a projected ReferenceType answers to, beyond the
        /// BrowseName every Node carries.
        /// </summary>
        private static void WriteReferenceTypeNames(
            Utf8JsonWriter writer,
            UANode? root,
            string defaultLocale)
        {
            if (root is not UAReferenceType referenceType)
            {
                return;
            }
            string? inverseName = SelectLocalizedValue(referenceType.InverseName, defaultLocale);
            if (!string.IsNullOrEmpty(inverseName))
            {
                writer.WriteString(InverseNameTerm, inverseName);
            }
            if (referenceType.Symmetric)
            {
                writer.WriteBoolean(SymmetricTerm, true);
            }
        }

        /// <summary>
        /// Gets whether a reference is already carried by a readable term, so
        /// restating it as a typed link would state the same fact twice.
        /// </summary>
        /// <remarks>
        /// WoT Binding Section 6.2 says a Reference is a single relation and a
        /// document shall not be treated as declaring two, so the references the
        /// mapping already carries structurally - containment as affordances and
        /// <c>uav:hasComponent</c>/<c>uav:componentOf</c>, the type definition as
        /// <c>ua:HasTypeDefinition</c>, the modelling rule as
        /// <c>uav:modellingRule</c>, the event source as an event affordance,
        /// and a DataType's encodings as <c>uav:defaultEncodingId</c> - are not
        /// written again. Everything else is, because nothing else carries it.
        /// </remarks>
        private static bool IsStructuralReference(Reference reference)
        {
            return IsComponentReference(reference.ReferenceType) ||
                IsGeneratesEventReference(reference.ReferenceType) ||
                IsReferenceTypeNamed(
                    reference.ReferenceType, "HasTypeDefinition", WotVocabulary.HasTypeDefinition) ||
                IsReferenceTypeNamed(
                    reference.ReferenceType, "HasModellingRule", WotVocabulary.HasModellingRule) ||
                IsReferenceTypeNamed(
                    reference.ReferenceType, "HasEncoding", WotVocabulary.HasEncoding) ||
                IsReferenceTypeNamed(reference.ReferenceType, "HasDescription", "i=39") ||
                IsReferenceTypeNamed(
                    reference.ReferenceType, "AlwaysGeneratesEvent", "i=3065");
        }

        private static bool IsReferenceTypeNamed(
            string? referenceType,
            string browseName,
            string nodeId)
        {
            return string.Equals(referenceType, browseName, StringComparison.Ordinal) ||
                string.Equals(referenceType, nodeId, StringComparison.Ordinal);
        }

        /// <summary>
        /// Writes one reference of an arbitrary ReferenceType as the WoT
        /// Binding Section 6.2 typed link: the ReferenceType's compact model
        /// name in <c>rel</c>, its definitive ExpandedNodeId in
        /// <c>uav:refId</c>, and - where the reference runs inverse - the
        /// ReferenceType's InverseName, which is what states the direction.
        /// </summary>
        /// <remarks>
        /// A ReferenceType the NodeSet neither declares, aliases nor inherits
        /// from the base namespace has no name that a <c>rel</c> could carry,
        /// and neither has the inverse direction of one that states no
        /// InverseName. Both are reported rather than written under a
        /// substitute relation: a link whose <c>rel</c> named a different
        /// ReferenceType, or whose direction was silently reversed, would read
        /// as a fact the source never stated.
        /// </remarks>
        private static void WriteArbitraryTypedLink(
            Reference reference,
            UANode root,
            Dictionary<string, UANode> index,
            string[]? namespaceUris,
            WotReferenceTypeNames referenceTypeNames,
            List<TypedComponentLink> links,
            List<WotDiagnostic> diagnostics)
        {
            if (reference.ReferenceType is not null && referenceTypeNames.IsAbstract(reference.ReferenceType))
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Error,
                    WotDiagnosticCode.ReferenceTypeProjectionInvalid,
                    $"The source uses the abstract ReferenceType '{reference.ReferenceType}' to connect Nodes.",
                    new WotLocation(nodeId: root.NodeId, reference: reference.ReferenceType)));
                return;
            }
            string? portableTarget = ToPortableNodeId(reference.Value, namespaceUris);
            if (string.IsNullOrEmpty(portableTarget))
            {
                return;
            }
            if (!referenceTypeNames.TryGetRelation(
                reference.ReferenceType,
                reference.IsForward,
                out string modelName,
                out string refId))
            {
                diagnostics.Add(new WotDiagnostic(
                    WotDiagnosticSeverity.Warning,
                    WotDiagnosticCode.ModelConceptUnresolved,
                    $"The {(reference.IsForward ? "forward" : "inverse")} reference of " +
                    $"type '{reference.ReferenceType}' from '{root.NodeId}' to " +
                    $"'{portableTarget}' has no compact model name here" +
                    (reference.IsForward
                        ? ", so it is not written as a readable link."
                        : " for its inverse direction, so it is not written as a " +
                            "readable link."),
                    new WotLocation(nodeId: root.NodeId, reference: reference.ReferenceType)));
                return;
            }
            links.Add(new TypedComponentLink(
                portableTarget!,
                modelName,
                refId,
                index.TryGetValue(reference.Value!, out UANode? target) &&
                LocalName(target.BrowseName) is { Length: > 0 } local
                    ? local
                    : string.Empty));
        }

        private static bool IsReferenceRel(
            WotDocument document,
            JsonElement link,
            string rel,
            WotReferenceTypeCatalog? referenceTypeCatalog = null)
        {
            return IsModelConceptRelation(document, link, rel, referenceTypeCatalog);
        }

        /// <summary>
        /// Gets whether a link's <c>rel</c> is a compact model name naming a
        /// ReferenceType, rather than a Binding term or an external relation.
        /// </summary>
        /// <remarks>
        /// Only the reserved prefixes are matched as literals; every other
        /// prefix is resolved through the document's <c>@context</c> by
        /// <see cref="TryGetContextNamespace(WotDocument, string, out string, JsonElement)"/>,
        /// because an author chooses those freely. The literals are exact
        /// because WoT Binding Section 4 requires a conforming document to bind
        /// <c>uav</c> to the Binding namespace and forbids rebinding it,
        /// Section 6.5.1 reserves <c>ua</c> for
        /// <c>http://opcfoundation.org/UA/</c>, and <c>tm</c> is fixed by the
        /// W3C WoT Thing Description 1.1 context. JSON-LD terms are
        /// case-sensitive, so every comparison is ordinal and never
        /// ignore-case.
        /// </remarks>
        private static bool IsModelConceptRelation(
            WotDocument document,
            JsonElement link,
            string rel,
            WotReferenceTypeCatalog? referenceTypeCatalog = null)
        {
            if (IsKnownBindingRelation(rel) ||
                !TrySplitCompactModelName(
                    rel,
                    out string prefix,
                    out string name) ||
                string.Equals(prefix, "uav", StringComparison.Ordinal) ||
                string.Equals(prefix, "tm", StringComparison.Ordinal) ||
                IsExternalRelationPrefix(prefix) ||
                !TryGetContextNamespace(document, prefix, out string namespaceUri, link))
            {
                return false;
            }
            return IsModelConceptCandidate(document, link, prefix) ||
                referenceTypeCatalog?.Contains(namespaceUri, name) == true;
        }

        /// <summary>
        /// Gets whether a link's <c>rel</c> is a Binding term rather than a
        /// ReferenceType model name.
        /// </summary>
        /// <remarks>
        /// WoT Binding Section 9.1 spells the parent-placement relation
        /// <c>uav:componentOf</c> and declares <c>ua:ComponentOf</c> as an
        /// alias of it, so both name the same term. The alias reads as a
        /// compact model name whose local part is the InverseName of
        /// <c>HasComponent</c>; intercepting it here keeps it a binding term
        /// and stops it being realized a second time as a generic inverse
        /// typed link.
        /// </remarks>
        private static bool IsKnownBindingRelation(string rel)
        {
            return rel is ComponentOfRel or ComponentOfAliasRel;
        }

        /// <summary>
        /// The WoT Binding Section 9.1 parent-placement relation.
        /// </summary>
        internal const string ComponentOfRel = "uav:componentOf";

        /// <summary>
        /// The declared alias of <see cref="ComponentOfRel"/>.
        /// </summary>
        internal const string ComponentOfAliasRel = "ua:ComponentOf";

        private static bool IsModelConceptCandidate(
            WotDocument document,
            JsonElement link,
            string prefix)
        {
            if (TryGetContextNamespace(document, prefix, out string namespaceUri, link))
            {
                if (string.Equals(namespaceUri, WotVocabulary.OpcUaNamespace, StringComparison.Ordinal))
                {
                    return true;
                }
                foreach (string modelNamespace in SeedNamespaceUris(document, DeriveModelUri(document)))
                {
                    if (string.Equals(namespaceUri, modelNamespace, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            return link.TryGetProperty("uav:refId", out _) || link.TryGetProperty("uav:refName", out _);
        }

        private static bool IsExternalRelationPrefix(string prefix)
        {
            return prefix is "http" or "https" or "urn";
        }

        private static bool IsNodeId(string reference)
        {
            return reference.StartsWith("ns=", StringComparison.Ordinal) ||
                reference.StartsWith("nsu=", StringComparison.Ordinal) ||
                reference.StartsWith("svr=", StringComparison.Ordinal) ||
                reference.StartsWith("i=", StringComparison.Ordinal) ||
                reference.StartsWith("s=", StringComparison.Ordinal) ||
                reference.StartsWith("g=", StringComparison.Ordinal) ||
                reference.StartsWith("b=", StringComparison.Ordinal);
        }

        /// <summary>
        /// Builds the identifier of a Node the conversion synthesizes, by the
        /// Annex G.1 formula every other side of the Binding uses.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The identity uses the model's actual namespace index and <c>P</c>,
        /// the browse path in OPC 10000-4 Annex A.2 relative-path syntax. The
        /// NodeSet-local spelling is what a NodeSet file carries;
        /// <see cref="ToPortableNodeId"/> renders it as the Annex G.1
        /// <c>nsu=U;s=P</c> when it leaves the file, so the two are one
        /// identity written two ways.
        /// </para>
        /// <para>
        /// The path is built from elements rather than from a joined string,
        /// because the joining is where the algorithm lives: the leading
        /// separator, the per-element namespace qualification, and the Annex
        /// A.2 escaping that stops a name containing <c>/</c> from imitating a
        /// path separator. A member named <c>A/B</c> of <c>Root</c> and a
        /// member named <c>B</c> of <c>Root/A</c> shared one identifier
        /// without it.
        /// </para>
        /// </remarks>
        private static string GenerateNodeId(UANodeSet nodeSet, ArrayOf<WotBrowsePathElement> path)
        {
            int namespaceIndex = GetOrAppendNamespaceUri(nodeSet, GeneratedNamespaceUri(nodeSet));
            return "ns=" +
                namespaceIndex.ToString(CultureInfo.InvariantCulture) +
                ";s=" +
                WotPortableIdentity.GenerateBrowsePath(path);
        }

        /// <summary>
        /// Uses the shared namespace-scoped allocation for generated identity paths,
        /// without changing a declaration's authored BrowseName.
        /// </summary>
        private static WotBrowsePathElement DocumentPathElement(
            WotDocument document,
            JsonElement carryingNode,
            string modelUri,
            string local)
        {
            string? authored = GetElementString(carryingNode, "uav:browseName");
            WotBrowsePathElement element = authored is not null &&
                WotPortableIdentity.TryResolveQualifiedName(
                    authored, document, carryingNode, out WotBrowsePathElement qualifiedName)
                ? qualifiedName
                : ModelElement(modelUri, local);
            return document.GetAllocatedMemberPathElement(carryingNode, modelUri, element);
        }

        /// <summary>
        /// Names one element of a generated browse path in the model's own
        /// namespace.
        /// </summary>
        private static WotBrowsePathElement ModelElement(string modelUri, string name)
        {
            return new WotBrowsePathElement(modelUri, name);
        }

        /// <summary>
        /// Names one element of a generated browse path in the base OPC UA
        /// namespace, which Annex G.1 writes bare.
        /// </summary>
        private static WotBrowsePathElement BaseElement(string name)
        {
            return new WotBrowsePathElement(null, name);
        }

        /// <summary>
        /// Gets the NamespaceUri the synthesized Nodes are created in.
        /// </summary>
        /// <remarks>
        /// Every caller passes a NodeSet this conversion seeded. Its model
        /// table selects the target independently of the namespace table order.
        /// </remarks>
        private static string GeneratedNamespaceUri(UANodeSet nodeSet)
        {
            return nodeSet.Models![0].ModelUri!;
        }

        /// <summary>
        /// Builds the identifier of the Node a document projects as its root.
        /// </summary>
        private static string GenerateRootNodeId(
            WotDocument document, UANodeSet nodeSet, string? rootLocal = null)
        {
            string modelUri = GeneratedNamespaceUri(nodeSet);
            rootLocal ??= LocalName(GetUavString(document, "browseName")) ??
                SanitizeName(document.Title) ?? "Thing";
            return GenerateNodeId(nodeSet, new ArrayOf<WotBrowsePathElement>(
                [DocumentPathElement(document, document.RootElement, modelUri, rootLocal)]));
        }

        private static string GenerateMemberNodeId(
            WotDocument document,
            UANodeSet nodeSet,
            string rootLocal,
            string local,
            JsonElement affordance)
        {
            string modelUri = GeneratedNamespaceUri(nodeSet);
            return GenerateNodeId(nodeSet, new ArrayOf<WotBrowsePathElement>(
            [
                DocumentPathElement(document, document.RootElement, modelUri, rootLocal),
                DocumentPathElement(document, affordance, modelUri, local)
            ]));
        }

        /// <summary>
        /// Builds the identifier of a Node nested under a member, whose
        /// BrowseName is in the model's own namespace.
        /// </summary>
        private static string GenerateNestedNodeId(
            WotDocument document,
            UANodeSet nodeSet,
            string rootLocal,
            string ownerLocal,
            JsonElement owner,
            string local,
            JsonElement child)
        {
            string modelUri = GeneratedNamespaceUri(nodeSet);
            return GenerateNodeId(nodeSet, new ArrayOf<WotBrowsePathElement>(
            [
                DocumentPathElement(document, document.RootElement, modelUri, rootLocal),
                DocumentPathElement(document, owner, modelUri, ownerLocal),
                DocumentPathElement(document, child, modelUri, local)
            ]));
        }

        /// <summary>
        /// Builds the identifier of a standard child - <c>InputArguments</c>,
        /// <c>EURange</c> and the like - whose BrowseName OPC 10000-5 declares
        /// in the base namespace, which Annex G.1 writes bare.
        /// </summary>
        private static string GenerateBaseChildNodeId(
            WotDocument document,
            UANodeSet nodeSet,
            string rootLocal,
            string ownerLocal,
            JsonElement owner,
            string baseName)
        {
            string modelUri = GeneratedNamespaceUri(nodeSet);
            return GenerateNodeId(nodeSet, new ArrayOf<WotBrowsePathElement>(
            [
                DocumentPathElement(document, document.RootElement, modelUri, rootLocal),
                DocumentPathElement(document, owner, modelUri, ownerLocal),
                BaseElement(baseName)
            ]));
        }

        /// <summary>
        /// Renders a NodeSet-local NodeId string as a portable OPC 10000-6
        /// ExpandedNodeId (WoT Binding Section 5.1.1): namespace 0 keeps its
        /// canonical <c>i=</c>/<c>s=</c> form, while a higher namespace index is
        /// resolved to <c>nsu=&lt;NamespaceUri&gt;;...</c> through the source
        /// NodeSet's <c>NamespaceUris</c> table so the value survives a
        /// namespace-table reordering. The session-local <c>ns=&lt;index&gt;</c>
        /// form is never emitted. An unparseable or unresolvable value is left
        /// untouched.
        /// </summary>
        /// <param name="rawNodeId">The raw node ID.</param>
        /// <param name="namespaceUris">The namespace URIs.</param>
        internal static string? ToPortableNodeId(string? rawNodeId, string[]? namespaceUris)
        {
            return RenderPortableNodeId(rawNodeId, namespaceUris);
        }

        private static string? RenderPortableNodeId(string? rawNodeId, IReadOnlyList<string>? namespaceUris)
        {
            if (string.IsNullOrEmpty(rawNodeId))
            {
                return rawNodeId;
            }
            NodeId parsed;
            try
            {
                parsed = NodeId.Parse(rawNodeId!);
            }
            catch (ServiceResultException)
            {
                return rawNodeId;
            }
            catch (ArgumentException)
            {
                // A NodeSet attribute may hold an alias name rather than a
                // NodeId. It is not portable, but it is also not this method's
                // to reject: hand it back unchanged so a caller enriching from
                // an attribute cannot be made to throw by ordinary input.
                return rawNodeId;
            }
            var buffer = new System.Text.StringBuilder();
            ushort index = parsed.NamespaceIndex;
            if (index != 0)
            {
                if (namespaceUris is null || index - 1 >= namespaceUris.Count)
                {
                    return rawNodeId;
                }
                buffer.Append("nsu=")
                    .Append(CoreUtils.EscapeUri(namespaceUris[index - 1]))
                    .Append(';');
            }
            NodeId.Format(
                CultureInfo.InvariantCulture,
                buffer,
                parsed.IdentifierAsString,
                parsed.IdType,
                0);
            return buffer.ToString();
        }

        private static string? ToPortableQualifiedName(
            string? rawBrowseName,
            string[]? namespaceUris)
        {
            if (string.IsNullOrEmpty(rawBrowseName) ||
                rawBrowseName!.StartsWith("nsu=", StringComparison.Ordinal))
            {
                return rawBrowseName;
            }
            int separator = -1;
            for (int ii = 0; ii < rawBrowseName.Length; ii++)
            {
                if (rawBrowseName[ii] == ':')
                {
                    separator = ii;
                    break;
                }
                if (rawBrowseName[ii] is not (>= '0' and <= '9'))
                {
                    return rawBrowseName.Contains(':', StringComparison.Ordinal)
                        ? "nsu=" + WotVocabulary.OpcUaNamespace + ";" + rawBrowseName
                        : rawBrowseName;
                }
            }
            if (separator <= 0 || separator + 1 >= rawBrowseName.Length)
            {
                return rawBrowseName;
            }
            int namespaceIndex = 0;
            for (int ii = 0; ii < separator; ii++)
            {
                int digit = rawBrowseName[ii] - '0';
                if (namespaceIndex > (int.MaxValue - digit) / 10)
                {
                    return rawBrowseName;
                }
                namespaceIndex = (namespaceIndex * 10) + digit;
            }
            string name = rawBrowseName[(separator + 1)..];
            if (namespaceIndex == 0)
            {
                return name.Contains(':', StringComparison.Ordinal)
                    ? "nsu=" + WotVocabulary.OpcUaNamespace + ";" + name
                    : name;
            }
            if (namespaceUris is null || namespaceIndex > namespaceUris.Length)
            {
                return rawBrowseName;
            }
            return "ns" +
                namespaceIndex.ToString(
                    CultureInfo.InvariantCulture) +
                ":" +
                name;
        }

        private static string? MapDataTypeToJson(string? dataType)
        {
            if (dataType is not null &&
                s_dataTypeToJsonType.TryGetValue(dataType, out string? jsonType))
            {
                return jsonType;
            }
            return null;
        }

        private static string UniqueKey(string? candidate, HashSet<string> used)
        {
            return WotPortableIdentity.AllocateName(candidate, used);
        }

        /// <summary>
        /// Gets the local part of a browse name.
        /// </summary>
        /// <param name="browseName">The browse name.</param>
        internal static string? LocalName(string? browseName)
        {
            return WotPortableIdentity.LocalName(browseName);
        }

        private static string? SanitizeName(string? title)
        {
            if (string.IsNullOrEmpty(title))
            {
                return null;
            }
            var builder = new System.Text.StringBuilder(title!.Length);
            foreach (char character in title!)
            {
                if (char.IsLetterOrDigit(character) || character is '_' or '-')
                {
                    builder.Append(character);
                }
            }
            return builder.Length == 0 ? null : builder.ToString();
        }

        private static Export.LocalizedText[] MakeText(string value)
        {
            return [new Export.LocalizedText { Value = value }];
        }

        private static string? FirstText(Export.LocalizedText[]? texts)
        {
            if (texts is null)
            {
                return null;
            }
            foreach (Export.LocalizedText text in texts)
            {
                if (!string.IsNullOrEmpty(text.Value))
                {
                    return text.Value;
                }
            }
            return null;
        }

        private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                writer.WriteString(name, value);
            }
        }

        private static string? GetUavString(WotDocument document, string localName)
        {
            return document.TryGetUav(localName, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static string? GetElementString(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static bool GetElementBool(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out JsonElement value) &&
                value.ValueKind == JsonValueKind.True;
        }

        private readonly record struct TypedComponentLink(
            string Target,
            string Rel,
            string RefType,
            string RefName)
        {
            /// <summary>
            /// Gets or sets the declaration for <c>TypedComponentLink</c>.
            /// </summary>
            public (string NodeId, string BrowseName, string? ModellingRule)? Declaration { get; init; }
        }

        private readonly record struct ResolvableThingReference(
            string Reference,
            string? ReferenceType,
            bool IsExtends,
            bool IsForward)
        {
            /// <summary>
            /// Gets or sets the source link for <c>ResolvableThingReference</c>.
            /// </summary>
            public JsonElement SourceLink { get; init; }
        }
    }
}
