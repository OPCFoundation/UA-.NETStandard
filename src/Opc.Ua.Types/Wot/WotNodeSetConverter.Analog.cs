// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Opc.Ua.Export;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// The engineering-unit, EURange and InstrumentRange mapping of WoT Binding
    /// Sections 6.4 and 6.4.1.
    /// </summary>
    /// <remarks>
    /// Three OPC 10000-8 facts make a numeric Variable interpretable, and each
    /// is a Property Node of its own hanging off the Variable rather than an
    /// attribute of it. So each maps to a distinct place in a WoT document:
    /// <c>EngineeringUnits</c> projects to a property affordance of its own,
    /// which the annotated affordance names through the
    /// <c>uav:unitProperty</c> pointer and which carries the full
    /// <c>EUInformation</c> under <c>uav:engineeringUnits</c>; <c>EURange</c>
    /// is the W3C <c>minimum</c> and <c>maximum</c> of the annotated
    /// DataSchema; and <c>InstrumentRange</c>, which W3C WoT has no counterpart
    /// for, is <c>uav:instrumentRange</c>.
    /// <para>
    /// Two things this deliberately does not do. It never derives a range from
    /// the width of a DataType - an <c>Int16</c> reads from -32768 to 32767 and
    /// that is a fact about the machine representation, not the engineering
    /// range a process declares - and it never derives <c>uav:scaleFactor</c>
    /// or <c>uav:decimalPlaces</c> from any of the three, nor any of the three
    /// from them: Section 6.4 calls that pair a static presentation and
    /// transport transform, which is not what OPC 10000-8 models analog scaling
    /// with.
    /// </para>
    /// </remarks>
    public static partial class WotNodeSetConverter
    {
        /// <summary>
        /// The <c>uav</c> term carrying the readable preservation of an
        /// <c>EUInformation</c> (WoT Binding Section 6.4.1).
        /// </summary>
        internal const string EngineeringUnitsTerm = "uav:engineeringUnits";

        /// <summary>
        /// The <c>uav</c> term carrying the OPC UA <c>InstrumentRange</c> (WoT
        /// Binding Section 6.4.1).
        /// </summary>
        internal const string InstrumentRangeTerm = "uav:instrumentRange";

        /// <summary>
        /// The engineering range, separate from ordinary payload bounds.
        /// </summary>
        internal const string EuRangeTerm = "uav:euRange";

        /// <summary>
        /// The compact spelling of the property-scoped engineering range processing declaration.
        /// </summary>
        internal const string SeparateEngineeringRangeTerm = "uav:separateEngineeringRange";

        /// <summary>
        /// The <c>uav</c> pointer naming the sibling property affordance that
        /// carries the engineering unit (WoT Binding Section 6.4).
        /// </summary>
        internal const string UnitPropertyTerm = "uav:unitProperty";

        /// <summary>
        /// The W3C DataSchema members the <c>EURange</c> maps onto.
        /// </summary>
        internal const string MinimumMember = "minimum";

        /// <inheritdoc cref="MinimumMember"/>
        internal const string MaximumMember = "maximum";

        /// <summary>
        /// The W3C DataSchema member carrying the engineering unit.
        /// </summary>
        internal const string UnitMember = "unit";

        /// <summary>
        /// The RFC 6901 pointer prefix Section 6.4 fixes for
        /// <c>uav:unitProperty</c>.
        /// </summary>
        internal const string UnitPointerPrefix = "/properties/";

        /// <summary>
        /// The base-namespace BrowseNames OPC 10000-8 gives the three
        /// Properties of an <c>AnalogUnitType</c> or <c>AnalogItemType</c>.
        /// </summary>
        internal const string EngineeringUnitsBrowseName = "EngineeringUnits";

        /// <inheritdoc cref="EngineeringUnitsBrowseName"/>
        internal const string EuRangeBrowseName = "EURange";

        /// <inheritdoc cref="EngineeringUnitsBrowseName"/>
        internal const string InstrumentRangeBrowseName = "InstrumentRange";

        /// <summary>
        /// The <c>EUInformation</c> DataType and its default XML encoding
        /// (OPC 10000-8).
        /// </summary>
        private const string EuInformationDataType = "i=887";

        /// <inheritdoc cref="EuInformationDataType"/>
        private const string EuInformationXmlEncoding = "i=888";

        /// <summary>
        /// The <c>Range</c> DataType and its default XML encoding
        /// (OPC 10000-8).
        /// </summary>
        private const string RangeDataType = "i=884";

        /// <inheritdoc cref="RangeDataType"/>
        private const string RangeXmlEncoding = "i=885";

        /// <summary>
        /// One decoded <c>EUInformation</c>.
        /// </summary>
        /// <remarks>
        /// The <c>NamespaceUri</c> and <c>UnitId</c> are what make the unit
        /// recoverable: the UNECE/CEFACT common code cannot be read back out of
        /// the display string <c>rpm</c>. Both localized members keep every
        /// locale the source carried, which is what Section 6.4.1's
        /// <c>displayNames</c> and <c>descriptions</c> siblings state.
        /// </remarks>
        private sealed class WotEngineeringUnits
        {
            public string NamespaceUri { get; init; } = string.Empty;

            public int UnitId { get; init; }

            public Opc.Ua.Export.LocalizedText[]? DisplayName { get; init; }

            public Opc.Ua.Export.LocalizedText[]? Description { get; init; }
        }

        /// <summary>
        /// One decoded <c>Range</c>.
        /// </summary>
        private readonly record struct WotRange(double Low, double High);

        /// <summary>
        /// The analog facets one Variable declares through its Property
        /// children, together with the Nodes they were read from.
        /// </summary>
        private sealed class WotAnalogFacets
        {
            /// <summary>
            /// The QUDT unit resolved from the engineering-unit identity.
            /// </summary>
            public string? UnitIri { get; set; }

            /// <summary>
            /// The quantity kind resolved from the unit or verified declaration.
            /// </summary>
            public string? QuantityKindIri { get; set; }

            /// <summary>
            /// The decoded <c>EngineeringUnits</c> value.
            /// </summary>
            public WotEngineeringUnits? Units { get; set; }

            /// <summary>
            /// The NodeId of the <c>EngineeringUnits</c> Property.
            /// </summary>
            public string? UnitsNodeId { get; set; }

            /// <summary>
            /// The affordance name the unit Property projects to.
            /// </summary>
            public string? UnitsAffordance { get; set; }

            /// <summary>
            /// The decoded <c>EURange</c> value.
            /// </summary>
            public WotRange? EuRange { get; set; }

            /// <summary>
            /// The decoded <c>InstrumentRange</c> value.
            /// </summary>
            public WotRange? InstrumentRange { get; set; }
        }

        /// <summary>
        /// Collects the analog facets of every Variable being projected.
        /// </summary>
        /// <remarks>
        /// Only a Property whose value actually decodes contributes. One
        /// holding a foreign encoding, a partial structure or no value at all
        /// is left alone: it stays an ordinary property affordance in its own
        /// right, the readable mapping is then incomplete, and the preservation
        /// projection carries it. Emitting <c>minimum</c> from a value this
        /// direction could not read would turn a reported gap into a number
        /// nobody wrote.
        /// </remarks>
        /// <param name="properties">The Variables being projected.</param>
        /// <param name="index">The NodeId index of the source NodeSet.</param>
        /// <param name="affordanceNames">
        /// The affordance name each projected Variable is written under, keyed
        /// by NodeId. The unit pointer has to name the affordance rather than
        /// the Node, so the names are settled before anything is written.
        /// </param>
        private static Dictionary<string, WotAnalogFacets> CollectAnalogFacets(
            List<UAVariable> properties,
            Dictionary<string, UANode> index,
            Dictionary<string, string> affordanceNames)
        {
            var collected = new Dictionary<string, WotAnalogFacets>(StringComparer.Ordinal);
            foreach (UAVariable variable in properties)
            {
                if (variable.NodeId is null || variable.References is null)
                {
                    continue;
                }
                WotAnalogFacets? facets = null;
                foreach (Reference reference in variable.References)
                {
                    if (!reference.IsForward ||
                        reference.Value is null ||
                        !IsComponentReference(reference.ReferenceType) ||
                        !index.TryGetValue(reference.Value, out UANode? target) ||
                        target is not UAVariable child ||
                        child.NodeId is null)
                    {
                        continue;
                    }
                    if (IsBaseNamespaceBrowseName(
                            child.BrowseName, EngineeringUnitsBrowseName) &&
                        TryDecodeEngineeringUnits(child.Value, out WotEngineeringUnits? units) &&
                        affordanceNames.TryGetValue(child.NodeId, out string? affordance))
                    {
                        facets ??= new WotAnalogFacets();
                        facets.Units = units;
                        facets.UnitsNodeId = child.NodeId;
                        facets.UnitsAffordance = affordance;
                        continue;
                    }
                    if (IsBaseNamespaceBrowseName(child.BrowseName, EuRangeBrowseName) &&
                        TryDecodeRange(child.Value, out WotRange euRange))
                    {
                        facets ??= new WotAnalogFacets();
                        facets.EuRange = euRange;
                        continue;
                    }
                    if (IsBaseNamespaceBrowseName(
                            child.BrowseName, InstrumentRangeBrowseName) &&
                        TryDecodeRange(child.Value, out WotRange instrumentRange))
                    {
                        facets ??= new WotAnalogFacets();
                        facets.InstrumentRange = instrumentRange;
                    }
                }
                if (facets is not null)
                {
                    collected[variable.NodeId] = facets;
                }
            }
            return collected;
        }

        /// <summary>
        /// Writes the analog facets of the annotated Variable (WoT Binding
        /// Sections 6.4 and 6.4.1).
        /// </summary>
        /// <remarks>
        /// <c>unit</c> is the engineering unit the source states, taken from
        /// the <c>EUInformation</c> DisplayName and never from a quantity kind:
        /// Section 6.4 keeps quantity kinds in QUDT precisely so the two cannot
        /// disagree. The locale it is taken in is the document's own default
        /// locale, the same one the <c>displayName</c> of Section 6.4.1 is
        /// written in, so a multi-locale unit states one text in both places
        /// instead of falling back to preservation because they disagree.
        /// <c>minimum</c> and <c>maximum</c> carry the EURange, which
        /// W3C Thing Description 1.1 already defines as both the expected
        /// interval and a validation constraint.
        /// </remarks>
        private static void WriteAnalogFacets(
            Utf8JsonWriter writer,
            WotAnalogFacets? facets,
            string defaultLocale)
        {
            if (facets is null)
            {
                return;
            }
            if (facets.Units is { } units)
            {
                if (facets.UnitIri is { } unitIri)
                {
                    writer.WritePropertyName("qudt:hasUnit");
                    writer.WriteStartObject();
                    writer.WriteString("@id", unitIri);
                    writer.WriteEndObject();
                }
                if (facets.QuantityKindIri is { } quantityKind)
                {
                    writer.WritePropertyName(WotUnitMigration.QuantityKindTerm);
                    writer.WriteStartObject();
                    writer.WriteString("@id", quantityKind);
                    writer.WriteEndObject();
                }
                string? display = SelectLocalizedValue(units.DisplayName, defaultLocale);
                if (!string.IsNullOrEmpty(display))
                {
                    writer.WriteString(UnitMember, display);
                }
                if (facets.UnitsAffordance is { Length: > 0 } affordance)
                {
                    writer.WriteString(
                        UnitPropertyTerm, UnitPointerPrefix + EscapePointerToken(affordance));
                }
            }
            if (facets.EuRange is { } range)
            {
                WotJsonCanonicalizer.WriteNumber(writer, MinimumMember, range.Low);
                WotJsonCanonicalizer.WriteNumber(writer, MaximumMember, range.High);
            }
            if (facets.InstrumentRange is { } instrument)
            {
                writer.WritePropertyName(InstrumentRangeTerm);
                writer.WriteStartObject();
                WotJsonCanonicalizer.WriteNumber(writer, MinimumMember, instrument.Low);
                WotJsonCanonicalizer.WriteNumber(writer, MaximumMember, instrument.High);
                writer.WriteEndObject();
            }
        }

        /// <summary>
        /// Writes the readable <c>EUInformation</c> preservation on the
        /// property affordance that projects an <c>EngineeringUnits</c>
        /// Property (WoT Binding Section 6.4.1).
        /// </summary>
        private static void WriteEngineeringUnits(
            Utf8JsonWriter writer,
            UAVariable variable,
            string defaultLocale,
            string? documentLocale)
        {
            if (!IsBaseNamespaceBrowseName(variable.BrowseName, EngineeringUnitsBrowseName) ||
                !TryDecodeEngineeringUnits(variable.Value, out WotEngineeringUnits? units))
            {
                return;
            }
            writer.WritePropertyName(EngineeringUnitsTerm);
            writer.WriteStartObject();

            // Section 6.4.1 mints displayName and description as short members
            // scoped to this object, so a root-level override cannot reach
            // them: a scoped context is entered here and nowhere else. Where
            // a text lacks the default locale, only that term is neutralized.
            bool displayNameOverride = NeedsLocalizedTextOverride(units!.DisplayName, defaultLocale, documentLocale);
            bool descriptionOverride = NeedsLocalizedTextOverride(units.Description, defaultLocale, documentLocale);
            string? displayNameLanguage = ProjectedTextLocale(units.DisplayName, defaultLocale);
            string? descriptionLanguage = ProjectedTextLocale(units.Description, defaultLocale);
            if (displayNameOverride || descriptionOverride)
            {
                WriteUnitLocalizedTextOverride(
                    writer, displayNameOverride, descriptionOverride, displayNameLanguage, descriptionLanguage);
            }
            writer.WriteString("namespaceUri", units.NamespaceUri);
            writer.WriteNumber("unitId", units.UnitId);
            WriteLocalizedMember(
                writer, "displayName", "displayNames", units.DisplayName, defaultLocale,
                displayNameOverride && displayNameLanguage is not null);
            WriteLocalizedMember(
                writer, "description", "descriptions", units.Description, defaultLocale,
                descriptionOverride && descriptionLanguage is not null);
            writer.WriteEndObject();
        }

        /// <summary>
        /// Writes the node-local term languages required by the native EUInformation text.
        /// </summary>
        private static void WriteUnitLocalizedTextOverride(
            Utf8JsonWriter writer,
            bool displayNameOverride,
            bool descriptionOverride,
            string? displayNameLanguage,
            string? descriptionLanguage)
        {
            writer.WritePropertyName("@context");
            writer.WriteStartObject();
            if (displayNameOverride)
            {
                writer.WritePropertyName("displayName");
                writer.WriteStartObject();
                writer.WriteString("@id", "uav:unitDisplayName");
                writer.WriteString("@language", displayNameLanguage);
                writer.WriteEndObject();
            }
            if (descriptionOverride)
            {
                writer.WritePropertyName("description");
                writer.WriteStartObject();
                writer.WriteString("@id", "uav:unitDescription");
                writer.WriteString("@language", descriptionLanguage);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        /// <summary>
        /// Determines whether a context entry is the generated unit LocalizedText override.
        /// </summary>
        /// <param name="context">The JSON element.</param>
        internal static bool IsGeneratedUnitLocalizedTextOverride(JsonElement context)
        {
            if (context.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            int count = 0;
            foreach (JsonProperty term in context.EnumerateObject())
            {
                string? identity = term.Name switch
                {
                    "displayName" => "uav:unitDisplayName",
                    "description" => "uav:unitDescription",
                    _ => null
                };
                if (identity is null || !IsLocalizedTextAlias(term.Value, identity))
                {
                    return false;
                }
                count++;
            }
            return count is > 0 and <= 2;
        }

        /// <summary>
        /// Gets whether a Variable projects an <c>EngineeringUnits</c> Property
        /// whose value this direction reads, which is what makes the affordance
        /// a string-valued unit affordance rather than an opaque structure.
        /// </summary>
        private static bool IsUnitAffordance(UAVariable variable)
        {
            return IsBaseNamespaceBrowseName(variable.BrowseName, EngineeringUnitsBrowseName) &&
                TryDecodeEngineeringUnits(variable.Value, out _);
        }

        /// <summary>
        /// Decodes the <c>EUInformation</c> a NodeSet value fragment holds.
        /// </summary>
        /// <remarks>
        /// Only the standard shape is accepted: an ExtensionObject carrying the
        /// <c>EUInformation</c> default XML encoding and a body whose children
        /// are the four fields OPC 10000-8 declares. An unknown child element
        /// means the value states something this mapping would drop, so nothing
        /// is decoded and the Node is left to preservation.
        /// </remarks>
        private static bool TryDecodeEngineeringUnits(
            System.Xml.XmlElement? value,
            out WotEngineeringUnits? units)
        {
            units = null;
            System.Xml.XmlElement? body = TryGetExtensionBody(
                value, EuInformationXmlEncoding, "EUInformation");
            if (body is null)
            {
                return false;
            }
            string? namespaceUri = null;
            int? unitId = null;
            Opc.Ua.Export.LocalizedText[]? displayName = null;
            Opc.Ua.Export.LocalizedText[]? description = null;
            foreach (System.Xml.XmlNode node in body.ChildNodes)
            {
                if (node is not System.Xml.XmlElement field)
                {
                    continue;
                }
                switch (field.LocalName)
                {
                    case "NamespaceUri":
                        namespaceUri = field.InnerText;
                        break;
                    case "UnitId":
                        if (!int.TryParse(
                            field.InnerText.Trim(),
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out int parsed))
                        {
                            return false;
                        }
                        unitId = parsed;
                        break;
                    case "DisplayName":
                        if (!TryDecodeLocalizedText(field, out displayName))
                        {
                            return false;
                        }
                        break;
                    case "Description":
                        if (!TryDecodeLocalizedText(field, out description))
                        {
                            return false;
                        }
                        break;
                    default:
                        return false;
                }
            }
            if (namespaceUri is null || unitId is null || FirstText(displayName) is null)
            {
                return false;
            }
            units = new WotEngineeringUnits
            {
                NamespaceUri = namespaceUri,
                UnitId = unitId.Value,
                DisplayName = displayName,
                Description = description
            };
            return true;
        }

        /// <summary>
        /// Decodes the <c>Range</c> a NodeSet value fragment holds.
        /// </summary>
        private static bool TryDecodeRange(System.Xml.XmlElement? value, out WotRange range)
        {
            range = default;
            System.Xml.XmlElement? body = TryGetExtensionBody(
                value, RangeXmlEncoding, "Range");
            if (body is null)
            {
                return false;
            }
            double? low = null;
            double? high = null;
            foreach (System.Xml.XmlNode node in body.ChildNodes)
            {
                if (node is not System.Xml.XmlElement field)
                {
                    continue;
                }
                if (!double.TryParse(
                    field.InnerText.Trim(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double parsed) ||
                    double.IsNaN(parsed) ||
                    double.IsInfinity(parsed))
                {
                    // NaN / Infinity parse but cannot be written as JSON, and
                    // NaN is what XmlConvert writes for an uninitialised range.
                    return false;
                }
                switch (field.LocalName)
                {
                    case "Low":
                        low = parsed;
                        break;
                    case "High":
                        high = parsed;
                        break;
                    default:
                        return false;
                }
            }
            if (low is null || high is null)
            {
                return false;
            }
            range = new WotRange(low.Value, high.Value);
            return true;
        }

        /// <summary>
        /// Unwraps the body of an ExtensionObject carrying one known encoding.
        /// </summary>
        private static System.Xml.XmlElement? TryGetExtensionBody(
            System.Xml.XmlElement? value,
            string encodingId,
            string bodyName)
        {
            if (value is null ||
                !string.Equals(value.LocalName, "ExtensionObject", StringComparison.Ordinal) ||
                !string.Equals(value.NamespaceURI, UaXmlNamespace, StringComparison.Ordinal))
            {
                return null;
            }
            System.Xml.XmlElement? typeId = FindChild(value, "TypeId");
            System.Xml.XmlElement? identifier = typeId is null ? null : FindChild(typeId, "Identifier");
            if (identifier is null ||
                !string.Equals(
                    identifier.InnerText.Trim(), encodingId, StringComparison.Ordinal))
            {
                return null;
            }
            System.Xml.XmlElement? body = FindChild(value, "Body");
            return body is null ? null : FindChild(body, bodyName);
        }

        /// <summary>
        /// Decodes a <c>LocalizedText</c> element of a structure body.
        /// </summary>
        private static bool TryDecodeLocalizedText(
            System.Xml.XmlElement element,
            out Opc.Ua.Export.LocalizedText[]? text)
        {
            text = null;
            string? locale = null;
            string? value = null;
            foreach (System.Xml.XmlNode node in element.ChildNodes)
            {
                if (node is not System.Xml.XmlElement member)
                {
                    continue;
                }
                switch (member.LocalName)
                {
                    case "Locale":
                        locale = member.InnerText;
                        break;
                    case "Text":
                        value = member.InnerText;
                        break;
                    default:
                        return false;
                }
            }
            if (value is null)
            {
                return true;
            }
            text = [new Opc.Ua.Export.LocalizedText { Locale = locale ?? string.Empty, Value = value }];
            return true;
        }

        /// <summary>
        /// Escapes one RFC 6901 reference token.
        /// </summary>
        private static string EscapePointerToken(string token)
        {
            return token
                .Replace("~", "~0", StringComparison.Ordinal)
                .Replace("/", "~1", StringComparison.Ordinal);
        }

        /// <summary>
        /// Reads the advertised engineering range of a named property affordance.
        /// </summary>
        /// <param name="document">The original WoT document, including its context.</param>
        /// <param name="propertyName">The key in the document's property affordance map.</param>
        /// <param name="range">
        /// Null if no range is advertised. A present range can have one or both endpoints unknown.
        /// </param>
        /// <returns>Whether the property exists and its engineering range facts are valid.</returns>
        public static bool TryReadPropertyEngineeringRange(
            WotDocument document,
            string propertyName,
            out (double? Minimum, double? Maximum)? range)
        {
            _ = document ?? throw new ArgumentNullException(nameof(document));
            _ = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
            range = null;
            if (!document.Properties.TryGetValue(propertyName, out JsonElement property) ||
                property.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            return TryReadPropertyEngineeringRange(document, property, out range, out _);
        }

        /// <summary>
        /// Checks the declaration in the carrying object's JSON-LD scope, not the document revision.
        /// </summary>
        internal static bool HasSeparateEngineeringRangeDeclaration(WotDocument document, JsonElement owner)
        {
            if (!owner.TryGetProperty("@type", out JsonElement types))
            {
                return false;
            }
            foreach (string token in EnumerateTypeTokens(types))
            {
                if (WotProjectionResolver.TryExpandSemanticIdentity(
                        token, document, owner, string.Empty, vocabulary: true, out string iri) &&
                    iri == WotVocabulary.VocabularyNamespace + "separateEngineeringRange")
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Determines whether ordinary bounds can carry the established revision 1.0 engineering meaning.
        /// Named value schemas carry independent payload constraints, even without the processing declaration.
        /// </summary>
        private static bool UsesLegacyEngineeringBounds(WotDocument document, JsonElement affordance)
        {
            return !affordance.TryGetProperty("uav:typeName", out _) &&
                !HasSeparateEngineeringRangeDeclaration(document, affordance);
        }

        /// <summary>
        /// Finds authored legacy pairs reproduced exactly from an established native EURange Property.
        /// </summary>
        internal static HashSet<string> GetRepresentedLegacyEngineeringBounds(WotDocument document, UANodeSet nodeSet)
        {
            var ranges = new Dictionary<string, WotRange>(StringComparer.Ordinal);
            WotReferenceTypeNames? references = null;
            foreach (UANode node in nodeSet.Items ?? [])
            {
                if (node is not UAVariable range ||
                    !IsBaseNamespaceBrowseName(range.BrowseName, EuRangeBrowseName) ||
                    !TryDecodeRange(range.Value, out WotRange interval))
                {
                    continue;
                }
                references ??= WotReferenceTypeNames.Build(nodeSet);
                foreach (Reference reference in references.GetReferences(range))
                {
                    if (!reference.IsForward &&
                        reference.ReferenceType == WotVocabulary.HasProperty &&
                        ToPortableNodeId(reference.Value, nodeSet.NamespaceUris) is { } owner)
                    {
                        ranges.TryAdd(owner, interval);
                    }
                }
            }
            var represented = new HashSet<string>(StringComparer.Ordinal);
            if (ranges.Count == 0)
            {
                return represented;
            }
            foreach ((string name, JsonElement property) in document.Properties)
            {
                if (GetElementString(property, "uav:id") is { } id &&
                    ranges.TryGetValue(id, out WotRange native) &&
                    !property.TryGetProperty(EuRangeTerm, out _) &&
                    UsesLegacyEngineeringBounds(document, property) &&
                    TryReadRangeMembers(property, out WotRange authored) &&
                    authored == native)
                {
                    represented.Add(name);
                }
            }
            return represented;
        }

        /// <summary>
        /// Interprets engineering evidence without treating omitted endpoints as payload bounds.
        /// </summary>
        private static bool TryReadPropertyEngineeringRange(
            WotDocument document,
            JsonElement affordance,
            out (double? Minimum, double? Maximum)? range,
            out string? invalidMember)
        {
            range = null;
            invalidMember = null;
            bool legacy = UsesLegacyEngineeringBounds(document, affordance);
            WotRange legacyRange = default;
            bool hasLegacyRange = legacy && TryReadRangeMembers(affordance, out legacyRange);
            if (!affordance.TryGetProperty(EuRangeTerm, out JsonElement declared))
            {
                if (hasLegacyRange)
                {
                    range = (legacyRange.Low, legacyRange.High);
                }
                else if (legacy &&
                    affordance.TryGetProperty(MinimumMember, out JsonElement minimum) &&
                    affordance.TryGetProperty(MaximumMember, out JsonElement maximum) &&
                    minimum.ValueKind == JsonValueKind.Number && maximum.ValueKind == JsonValueKind.Number)
                {
                    invalidMember = MinimumMember;
                    return false;
                }
                return true;
            }
            if (declared.ValueKind != JsonValueKind.Object)
            {
                invalidMember = EuRangeTerm;
                return false;
            }
            if (!TryReadEngineeringEndpoint(declared, MinimumMember, out double? low))
            {
                invalidMember = EuRangeTerm + "/" + MinimumMember;
                return false;
            }
            if (!TryReadEngineeringEndpoint(declared, MaximumMember, out double? high))
            {
                invalidMember = EuRangeTerm + "/" + MaximumMember;
                return false;
            }
            if (low > high ||
                (low.HasValue && high.HasValue && IsReversed(declared)) ||
                (hasLegacyRange && low.HasValue && low != legacyRange.Low))
            {
                invalidMember = EuRangeTerm + "/" + MinimumMember;
                return false;
            }
            if (hasLegacyRange && high.HasValue && high != legacyRange.High)
            {
                invalidMember = EuRangeTerm + "/" + MaximumMember;
                return false;
            }
            range = hasLegacyRange ? (legacyRange.Low, legacyRange.High) : (low, high);
            return true;
        }

        /// <summary>
        /// Reads one optional, finite engineering endpoint.
        /// </summary>
        private static bool TryReadEngineeringEndpoint(JsonElement range, string name, out double? endpoint)
        {
            endpoint = null;
            if (!range.TryGetProperty(name, out JsonElement value))
            {
                return true;
            }
            if (value.ValueKind != JsonValueKind.Number ||
                !value.TryGetDouble(out double number) || double.IsNaN(number) || double.IsInfinity(number) ||
                !WotJsonNumberComparer.TryDecompose(
                    value.GetRawText(), out bool negative, out string digits, out long exponent) ||
                !WotJsonNumberComparer.TryDecompose(number.ToString("R", CultureInfo.InvariantCulture),
                    out bool nativeNegative, out string nativeDigits, out long nativeExponent) ||
                negative != nativeNegative || digits != nativeDigits || exponent != nativeExponent)
            {
                return false;
            }
            endpoint = number;
            return true;
        }

        /// <summary>
        /// Compares two supplied numeric bounds without rounding them to a native Double.
        /// </summary>
        private static bool IsReversed(JsonElement schema)
        {
            return schema.TryGetProperty(MinimumMember, out JsonElement minimum) &&
                schema.TryGetProperty(MaximumMember, out JsonElement maximum) &&
                WotJsonNumberComparer.TryCompare(minimum, maximum, out int comparison, out _) &&
                comparison > 0;
        }

        /// <summary>
        /// Gets whether the converter materializes an affordance's
        /// <c>uav:instrumentRange</c>.
        /// </summary>
        internal static bool MapsInstrumentRange(JsonElement affordance)
        {
            return affordance.ValueKind == JsonValueKind.Object &&
                affordance.TryGetProperty(InstrumentRangeTerm, out JsonElement declared) &&
                TryReadRangeMembers(declared, out _);
        }

        /// <summary>
        /// Gets whether the converter materializes an affordance's
        /// <c>uav:engineeringUnits</c> as an <c>EUInformation</c> value.
        /// </summary>
        internal static bool MapsEngineeringUnits(JsonElement affordance)
        {
            return affordance.ValueKind == JsonValueKind.Object &&
                affordance.TryGetProperty(EngineeringUnitsTerm, out JsonElement declared) &&
                TryReadEngineeringUnits(declared, out _);
        }

        /// <summary>
        /// Gets whether the converter maps an affordance's
        /// <c>uav:unitProperty</c> onto the <c>EngineeringUnits</c> Property of
        /// the Variable the affordance projects.
        /// </summary>
        /// <remarks>
        /// The pointer is mapped only where the affordance it names actually
        /// carries an <c>EUInformation</c> and belongs to this Variable, since
        /// that is what makes the Property a child of it and the pointer
        /// re-derivable from the Reference. A pointer at a sibling that carries
        /// no unit identity - a plain string affordance an author wired up
        /// themselves - states something the NodeSet does not, so it is kept
        /// verbatim rather than dropped.
        /// </remarks>
        internal static bool MapsUnitProperty(JsonElement root, JsonElement affordance)
        {
            if (!TryGetUnitTarget(root, affordance, out JsonElement target))
            {
                return false;
            }
            if (!target.TryGetProperty("uav:componentOf", out JsonElement componentOf) ||
                componentOf.ValueKind != JsonValueKind.Array)
            {
                return true;
            }

            // A unit affordance that already names its parent keeps it, so the
            // pointer is re-derivable only where that parent is the annotated
            // Variable itself.
            string? owner = GetElementString(affordance, "uav:id");
            foreach (JsonElement entry in componentOf.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String &&
                    owner is not null &&
                    string.Equals(entry.GetString(), owner, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Gets whether the converter re-derives an affordance's <c>unit</c>
        /// from the <c>EUInformation</c> the affordance its pointer names
        /// carries.
        /// </summary>
        internal static bool MapsUnit(JsonElement root, JsonElement affordance)
        {
            if (!MapsUnitProperty(root, affordance) ||
                !TryGetUnitTarget(root, affordance, out JsonElement target) ||
                !target.TryGetProperty(EngineeringUnitsTerm, out JsonElement units))
            {
                return false;
            }
            string? unit = GetElementString(affordance, UnitMember);
            return unit is not null &&
                string.Equals(
                    GetElementString(units, "displayName"), unit, StringComparison.Ordinal);
        }

        /// <summary>
        /// Determines whether a QUDT annotation is regenerated from the unit identity by the configured provider.
        /// </summary>
        internal static bool MapsQudtAnnotation(
            WotDocument document,
            JsonElement affordance,
            string member,
            IWotUnitMappingProvider? provider,
            IWotQuantityKindMappingProvider? quantityKindProvider)
        {
            if (!TryGetContextNamespace(document, "qudt", out string authority) ||
                authority != "http://qudt.org/schema/qudt/" ||
                !MapsUnitProperty(document.RootElement, affordance) ||
                !TryGetUnitTarget(document.RootElement, affordance, out JsonElement target) ||
                !target.TryGetProperty(EngineeringUnitsTerm, out JsonElement declared) ||
                !TryReadEngineeringUnits(declared, out WotEngineeringUnits? units))
            {
                return false;
            }
            ResolveQudtMapping(
                units!, GetElementString(affordance, "uav:id"), provider, quantityKindProvider,
                out string? unitIri, out string? quantityKind, out _);
            string? expected = member == WotUnitMigration.QuantityKindTerm ? quantityKind : unitIri;
            return affordance.TryGetProperty(member, out JsonElement unit) &&
                unit.ValueKind == JsonValueKind.Object &&
                unit.EnumerateObject().Count() == 1 &&
                expected is not null &&
                GetElementString(unit, "@id") == expected;
        }

        /// <summary>
        /// Resolves unit identity first, then uses verified declaration semantics only when no unit-level kind exists.
        /// </summary>
        private static void ResolveQudtMapping(
            WotEngineeringUnits units,
            string? declarationId,
            IWotUnitMappingProvider? unitProvider,
            IWotQuantityKindMappingProvider? quantityKindProvider,
            out string? unitIri,
            out string? quantityKindIri,
            out WotQuantityKindMapping? declarationMapping)
        {
            unitIri = null;
            quantityKindIri = null;
            declarationMapping = null;
            if ((unitProvider ?? s_unitMappingProvider).TryGetMapping(
                units.NamespaceUri, units.UnitId, out string resolvedUnit, out string? resolvedKind))
            {
                unitIri = resolvedUnit;
                quantityKindIri = resolvedKind;
            }
            if (quantityKindIri is null &&
                declarationId is not null &&
                (quantityKindProvider ?? s_quantityKindMappingProvider).TryGetMapping(
                    declarationId, units.NamespaceUri, units.UnitId, out declarationMapping))
            {
                quantityKindIri = declarationMapping.Warning is null ? declarationMapping.QuantityKindIri : null;
            }
        }

        /// <summary>
        /// Reports enrichment provenance or a known source inconsistency without changing source metadata.
        /// </summary>
        private static void ReportQuantityKindMapping(
            WotQuantityKindMapping mapping,
            string? nodeId,
            List<WotDiagnostic> diagnostics)
        {
            WotDiagnosticCode code = mapping.Warning is null
                ? WotDiagnosticCode.QuantityKindEnriched
                : WotDiagnosticCode.EngineeringUnitSemanticConflict;
            if ((mapping.Warning is null && mapping.QuantityKindIri is null) ||
                diagnostics.Any(diagnostic => diagnostic.Code == code && diagnostic.Location?.NodeId == nodeId))
            {
                return;
            }
            diagnostics.Add(new WotDiagnostic(
                mapping.Warning is null ? WotDiagnosticSeverity.Info : WotDiagnosticSeverity.Warning,
                code,
                (mapping.Warning ?? $"Quantity kind '{mapping.QuantityKindIri}' follows the verified declaration.") +
                $" Source: {mapping.SourceUri}",
                WotLocation.FromNode(nodeId, "EngineeringUnits")));
        }

        /// <summary>
        /// Resolves the sibling affordance an affordance's unit pointer names,
        /// where that affordance carries a well-formed <c>EUInformation</c>.
        /// </summary>
        private static bool TryGetUnitTarget(
            JsonElement root,
            JsonElement affordance,
            out JsonElement target)
        {
            target = default;
            if (root.ValueKind != JsonValueKind.Object ||
                affordance.ValueKind != JsonValueKind.Object ||
                !affordance.TryGetProperty(UnitPropertyTerm, out JsonElement declared) ||
                declared.ValueKind != JsonValueKind.String ||
                declared.GetString() is not { } pointer ||
                !pointer.StartsWith(UnitPointerPrefix, StringComparison.Ordinal))
            {
                return false;
            }
            string token = pointer.Substring(UnitPointerPrefix.Length);
            if (token.Length == 0 || token.Contains('/', StringComparison.Ordinal))
            {
                return false;
            }
            return root.TryGetProperty("properties", out JsonElement properties) &&
                properties.ValueKind == JsonValueKind.Object &&
                properties.TryGetProperty(UnescapePointerToken(token), out target) &&
                MapsEngineeringUnits(target);
        }

        /// <summary>
        /// Reads the numeric <c>minimum</c> and <c>maximum</c> of an object.
        /// </summary>
        /// <remarks>
        /// Both are required and the interval has to be ordered: a
        /// <c>minimum</c> above its <c>maximum</c> names no interval, and a
        /// lone bound names no range at all. Neither is materialized in that
        /// case; the diagnostic reports it and preservation keeps what the
        /// author wrote.
        /// </remarks>
        private static bool TryReadRangeMembers(JsonElement element, out WotRange range)
        {
            range = default;
            if (element.ValueKind != JsonValueKind.Object ||
                !TryReadEngineeringEndpoint(element, MinimumMember, out double? lowValue) ||
                !lowValue.HasValue ||
                !TryReadEngineeringEndpoint(element, MaximumMember, out double? highValue) ||
                !highValue.HasValue ||
                IsReversed(element))
            {
                return false;
            }
            range = new WotRange(lowValue.Value, highValue.Value);
            return true;
        }

        /// <summary>
        /// Reads an authored <c>uav:engineeringUnits</c> object.
        /// </summary>
        private static bool TryReadEngineeringUnits(
            JsonElement element,
            out WotEngineeringUnits? units,
            WotDocument? document = null)
        {
            units = null;
            if (element.ValueKind != JsonValueKind.Object ||
                GetElementString(element, "namespaceUri") is not { Length: > 0 } namespaceUri ||
                !element.TryGetProperty("unitId", out JsonElement unitId) ||
                unitId.ValueKind != JsonValueKind.Number ||
                !IsIntegerLiteral(unitId) ||
                !unitId.TryGetInt32(out int identifier) ||
                GetElementString(element, "displayName") is not { Length: > 0 } displayName)
            {
                return false;
            }
            units = new WotEngineeringUnits
            {
                NamespaceUri = namespaceUri,
                UnitId = identifier,
                DisplayName = ReadLocalizedText(
                    element, "displayName", "displayNames", displayName,
                    document is null ? null : GetDeclaredLocale(document, element),
                    document is null ? null : GetDeclaredLocale(document, element, "displayName")),
                Description = ReadLocalizedText(
                    element, "description", "descriptions",
                    GetElementString(element, "description"),
                    document is null ? null : GetDeclaredLocale(document, element),
                    document is null ? null : GetDeclaredLocale(document, element, "description"))
            };
            return true;
        }

        /// <summary>
        /// Materializes the <c>EngineeringUnits</c>, <c>EURange</c> and
        /// <c>InstrumentRange</c> Properties the document's analog terms state.
        /// </summary>
        /// <remarks>
        /// This runs after every property affordance has become a Variable,
        /// because the terms relate two affordances: <c>uav:unitProperty</c>
        /// names the sibling that carries the unit, and OPC 10000-8 makes that
        /// sibling a Property <em>of</em> the annotated Variable rather than of
        /// the Thing. So the pointer is what re-parents it - an affordance that
        /// states its own <c>uav:componentOf</c> keeps the parent it named,
        /// because an explicit statement outranks an inferred one. The ranges
        /// have no affordance of their own unless the document authored one, in
        /// which case that Node is filled in rather than a second one created.
        /// </remarks>
        private static void SynthesizeAnalogFacets(
            WotDocument document,
            UANodeSet nodeSet,
            string rootLocal,
            string rootNodeId,
            Dictionary<string, string> propertyNodeIds,
            List<UANode> items,
            List<Reference> rootReferences,
            List<WotDiagnostic> diagnostics)
        {
            var index = new Dictionary<string, UANode>(StringComparer.Ordinal);
            foreach (UANode node in items)
            {
                if (node.NodeId is { Length: > 0 } nodeId)
                {
                    index[nodeId] = node;
                }
            }
            foreach (KeyValuePair<string, JsonElement> affordance in document.Properties)
            {
                if (!propertyNodeIds.TryGetValue(affordance.Key, out string? nodeId) ||
                    !index.TryGetValue(nodeId, out UANode? node) ||
                    node is not UAVariable owner)
                {
                    continue;
                }
                string local = LocalName(
                    GetElementString(affordance.Value, "uav:browseName")) ??
                    affordance.Key;
                AttachUnitProperty(
                    document, affordance.Value, owner, propertyNodeIds, index,
                    rootNodeId, rootReferences, diagnostics);
                string pointer = "/properties/" + EscapePointerToken(affordance.Key);
                if (TryReadPropertyEngineeringRange(document, affordance.Value, out var engineering, out _) &&
                    engineering is { } euRange &&
                    !IsReversed(affordance.Value))
                {
                    MaterializeRange(
                        document, affordance.Value, nodeSet, owner, EuRangeBrowseName,
                        new WotRange(euRange.Minimum ?? double.NaN, euRange.Maximum ?? double.NaN),
                        rootLocal, local, index, items, diagnostics, pointer);
                }
                if (affordance.Value.ValueKind == JsonValueKind.Object &&
                    affordance.Value.TryGetProperty(
                        InstrumentRangeTerm, out JsonElement declared) &&
                    TryReadRangeMembers(declared, out WotRange instrumentRange))
                {
                    MaterializeRange(
                        document, affordance.Value, nodeSet, owner, InstrumentRangeBrowseName, instrumentRange,
                        rootLocal, local, index, items, diagnostics, pointer);
                }
            }
        }

        /// <summary>
        /// Turns the affordance a <c>uav:unitProperty</c> names into the
        /// annotated Variable's own <c>EngineeringUnits</c> Property.
        /// </summary>
        private static void AttachUnitProperty(
            WotDocument document,
            JsonElement affordance,
            UAVariable owner,
            Dictionary<string, string> propertyNodeIds,
            Dictionary<string, UANode> index,
            string rootNodeId,
            List<Reference> rootReferences,
            List<WotDiagnostic> diagnostics)
        {
            if (!TryReadUnitPointerTarget(document, affordance, out string target) ||
                !propertyNodeIds.TryGetValue(target, out string? unitNodeId) ||
                !index.TryGetValue(unitNodeId, out UANode? node) ||
                node is not UAVariable unit ||
                owner.NodeId is null ||
                string.Equals(unit.NodeId, owner.NodeId, StringComparison.Ordinal))
            {
                return;
            }
            if (!document.Properties.TryGetValue(target, out JsonElement unitAffordance))
            {
                return;
            }

            // An affordance that states its own parent keeps it. Only one that
            // says nothing is re-parented, and then by the pointer alone.
            if (unitAffordance.ValueKind == JsonValueKind.Object &&
                unitAffordance.TryGetProperty("uav:componentOf", out JsonElement componentOf) &&
                componentOf.ValueKind == JsonValueKind.Array &&
                componentOf.GetArrayLength() > 0)
            {
                return;
            }
            _ = diagnostics;
            Reparent(unit, owner, rootNodeId, rootReferences);
        }

        /// <summary>
        /// Reads the affordance name a canonical unit pointer states.
        /// </summary>
        private static bool TryReadUnitPointerTarget(
            WotDocument document,
            JsonElement affordance,
            out string target)
        {
            target = string.Empty;
            if (affordance.ValueKind != JsonValueKind.Object ||
                !affordance.TryGetProperty(UnitPropertyTerm, out JsonElement declared) ||
                declared.ValueKind != JsonValueKind.String)
            {
                return false;
            }
            string? pointer = declared.GetString();
            if (pointer is null ||
                !pointer.StartsWith(UnitPointerPrefix, StringComparison.Ordinal))
            {
                return false;
            }
            string token = pointer.Substring(UnitPointerPrefix.Length);
            if (token.Length == 0 || token.Contains('/', StringComparison.Ordinal))
            {
                return false;
            }
            target = UnescapePointerToken(token);
            return document.Properties.ContainsKey(target);
        }

        /// <summary>
        /// Unescapes one RFC 6901 reference token.
        /// </summary>
        private static string UnescapePointerToken(string token)
        {
            return token
                .Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal);
        }

        /// <summary>
        /// Moves a Variable from the Thing to the Variable that owns it.
        /// </summary>
        private static void Reparent(
            UAVariable child,
            UAVariable owner,
            string rootNodeId,
            List<Reference> rootReferences)
        {
            if (!string.Equals(child.ParentNodeId, rootNodeId, StringComparison.Ordinal))
            {
                return;
            }
            string ownerNodeId = owner.NodeId!;
            child.ParentNodeId = ownerNodeId;
            var references = new List<Reference>();
            foreach (Reference reference in child.References ?? [])
            {
                if (!reference.IsForward &&
                    IsComponentReference(reference.ReferenceType) &&
                    string.Equals(reference.Value, rootNodeId, StringComparison.Ordinal))
                {
                    references.Add(new Reference
                    {
                        ReferenceType = "HasProperty",
                        IsForward = false,
                        Value = ownerNodeId
                    });
                    continue;
                }
                references.Add(reference);
            }
            child.References = [.. references];

            for (int ii = rootReferences.Count - 1; ii >= 0; ii--)
            {
                if (rootReferences[ii].IsForward &&
                    IsComponentReference(rootReferences[ii].ReferenceType) &&
                    string.Equals(rootReferences[ii].Value, child.NodeId, StringComparison.Ordinal))
                {
                    rootReferences.RemoveAt(ii);
                }
            }
            AddOwnedProperty(owner, child.NodeId!);
        }

        /// <summary>
        /// Materializes one range Property of a Variable, or fills in the value
        /// of the Node an authored affordance already produced for it.
        /// </summary>
        private static void MaterializeRange(
            WotDocument document,
            JsonElement affordance,
            UANodeSet nodeSet,
            UAVariable owner,
            string browseName,
            WotRange range,
            string rootLocal,
            string ownerLocal,
            Dictionary<string, UANode> index,
            List<UANode> items,
            List<WotDiagnostic> diagnostics,
            string pointer)
        {
            bool engineering = browseName == EuRangeBrowseName;
            foreach (Reference reference in owner.References ?? [])
            {
                if (!reference.IsForward ||
                    reference.Value is null ||
                    !(engineering
                        ? IsReferenceTypeNamed(reference.ReferenceType, "HasProperty", WotVocabulary.HasProperty)
                        : IsComponentReference(reference.ReferenceType)) ||
                    !index.TryGetValue(reference.Value, out UANode? target) ||
                    target is not UAVariable declared ||
                    !IsBaseNamespaceBrowseName(declared.BrowseName, browseName))
                {
                    continue;
                }

                // The document authored the Node itself, so its NodeId,
                // ModellingRule and references are what the author stated and
                // only the value the range members carry is filled in.
                if (engineering && declared.Value is { } existing)
                {
                    CompareEngineeringRangeValue(affordance, existing, range, pointer, diagnostics);
                    return;
                }
                declared.Value ??= BuildRangeValue(range);
                if (string.IsNullOrEmpty(declared.DataType) ||
                    string.Equals(declared.DataType, WotVocabulary.BaseDataType, StringComparison.Ordinal))
                {
                    declared.DataType = RangeDataType;
                }
                return;
            }
            if (engineering)
            {
                return;
            }

            string nodeId = GenerateBaseChildNodeId(
                document, nodeSet, rootLocal, ownerLocal, affordance, browseName);
            items.Add(new UAVariable
            {
                NodeId = nodeId,
                BrowseName = browseName,
                DisplayName = MakeText(browseName),
                ParentNodeId = owner.NodeId,
                DataType = RangeDataType,
                AccessLevel = AccessLevelCurrentRead,
                Value = BuildRangeValue(range),
                References =
                [
                    new Reference
                    {
                        ReferenceType = "HasTypeDefinition",
                        IsForward = true,
                        Value = WotVocabulary.PropertyType
                    },
                    new Reference
                    {
                        ReferenceType = "HasModellingRule",
                        IsForward = true,

                        Value = WotVocabulary.ModellingRuleOptional
                    },
                    new Reference
                    {
                        ReferenceType = "HasProperty",
                        IsForward = false,
                        Value = owner.NodeId
                    }
                ]
            });
            AddOwnedProperty(owner, nodeId);
        }

        /// <summary>
        /// Compares supplied readable endpoints with a native range without overwriting the native value.
        /// </summary>
        private static void CompareEngineeringRangeValue(
            JsonElement affordance,
            System.Xml.XmlElement value,
            WotRange range,
            string pointer,
            List<WotDiagnostic> diagnostics)
        {
            System.Xml.XmlElement? body = TryGetExtensionBody(value, RangeXmlEncoding, "Range");
            if (body is null)
            {
                return;
            }
            Compare(range.Low, MinimumMember, "Low");
            Compare(range.High, MaximumMember, "High");

            void Compare(double expected, string endpoint, string fieldName)
            {
                if (double.IsNaN(expected))
                {
                    return;
                }
                System.Xml.XmlElement? field = FindChild(body, fieldName);
                if (field is not null &&
                    double.TryParse(field.InnerText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                        out double native) &&
                    native == expected)
                {
                    return;
                }
                string scope = affordance.TryGetProperty(EuRangeTerm, out JsonElement declared) &&
                    declared.ValueKind == JsonValueKind.Object && declared.TryGetProperty(endpoint, out _)
                    ? "/" + EuRangeTerm
                    : string.Empty;
                ReportArchiveConflict(pointer + scope + "/" + endpoint, EuRangeBrowseName, diagnostics);
            }
        }

        /// <summary>
        /// Applies an authored <c>uav:engineeringUnits</c> to the Variable the
        /// affordance projects.
        /// </summary>
        /// <remarks>
        /// The affordance's readable <c>type</c> is <c>string</c>, because that
        /// is what a client reads at run time, but the Node behind it holds an
        /// <c>EUInformation</c>. So the definitive DataType comes from the term
        /// rather than from the json type, unless the document pinned one
        /// itself through Section 5.4's <c>uav:mapToType</c>.
        /// </remarks>
        private static void ApplyEngineeringUnits(WotDocument document, UAVariable variable, JsonElement affordance)
        {
            if (affordance.ValueKind != JsonValueKind.Object ||
                !affordance.TryGetProperty(EngineeringUnitsTerm, out JsonElement declared) ||
                !TryReadEngineeringUnits(
                    declared, out WotEngineeringUnits? units, document))
            {
                return;
            }
            if (GetElementString(affordance, "uav:mapToType") is null)
            {
                variable.DataType = EuInformationDataType;
            }
            variable.Value = BuildEngineeringUnitsValue(units!);
        }

        /// <summary>
        /// Builds the <c>EUInformation</c> value fragment.
        /// </summary>
        private static System.Xml.XmlElement BuildEngineeringUnitsValue(
            WotEngineeringUnits units)
        {
            var document = new System.Xml.XmlDocument { XmlResolver = null };
            System.Xml.XmlElement body = BuildExtensionObject(
                document, EuInformationXmlEncoding, "EUInformation");

            System.Xml.XmlElement namespaceUri = document.CreateElement(
                "uax", "NamespaceUri", UaXmlNamespace);
            namespaceUri.InnerText = units.NamespaceUri;
            body.AppendChild(namespaceUri);

            System.Xml.XmlElement unitId = document.CreateElement(
                "uax", "UnitId", UaXmlNamespace);
            unitId.InnerText = units.UnitId.ToString(CultureInfo.InvariantCulture);
            body.AppendChild(unitId);

            AppendLocalizedText(document, body, "DisplayName", units.DisplayName);
            AppendLocalizedText(document, body, "Description", units.Description);
            return (System.Xml.XmlElement)body.ParentNode!.ParentNode!;
        }

        /// <summary>
        /// Builds the <c>Range</c> value fragment.
        /// </summary>
        private static System.Xml.XmlElement BuildRangeValue(WotRange range)
        {
            var document = new System.Xml.XmlDocument { XmlResolver = null };
            System.Xml.XmlElement body = BuildExtensionObject(
                document, RangeXmlEncoding, "Range");

            System.Xml.XmlElement low = document.CreateElement("uax", "Low", UaXmlNamespace);
            low.InnerText = range.Low.ToString("R", CultureInfo.InvariantCulture);
            body.AppendChild(low);

            System.Xml.XmlElement high = document.CreateElement("uax", "High", UaXmlNamespace);
            high.InnerText = range.High.ToString("R", CultureInfo.InvariantCulture);
            body.AppendChild(high);
            return (System.Xml.XmlElement)body.ParentNode!.ParentNode!;
        }

        /// <summary>
        /// Builds the ExtensionObject wrapper and returns its body element.
        /// </summary>
        private static System.Xml.XmlElement BuildExtensionObject(
            System.Xml.XmlDocument document,
            string encodingId,
            string bodyName)
        {
            System.Xml.XmlElement extension = document.CreateElement(
                "uax", "ExtensionObject", UaXmlNamespace);
            System.Xml.XmlElement typeId = document.CreateElement(
                "uax", "TypeId", UaXmlNamespace);
            System.Xml.XmlElement identifier = document.CreateElement(
                "uax", "Identifier", UaXmlNamespace);
            identifier.InnerText = encodingId;
            typeId.AppendChild(identifier);
            extension.AppendChild(typeId);

            System.Xml.XmlElement wrapper = document.CreateElement(
                "uax", "Body", UaXmlNamespace);
            System.Xml.XmlElement body = document.CreateElement(
                "uax", bodyName, UaXmlNamespace);
            wrapper.AppendChild(body);
            extension.AppendChild(wrapper);
            return body;
        }

        /// <summary>
        /// Appends a <c>LocalizedText</c> member of a structure body.
        /// </summary>
        private static void AppendLocalizedText(
            System.Xml.XmlDocument document,
            System.Xml.XmlElement body,
            string name,
            Opc.Ua.Export.LocalizedText[]? text)
        {
            string? value = FirstText(text);
            if (value is null)
            {
                return;
            }
            System.Xml.XmlElement element = document.CreateElement("uax", name, UaXmlNamespace);
            string? locale = FirstLocale(text);
            if (!string.IsNullOrEmpty(locale))
            {
                System.Xml.XmlElement localeElement = document.CreateElement(
                    "uax", "Locale", UaXmlNamespace);
                localeElement.InnerText = locale!;
                element.AppendChild(localeElement);
            }
            System.Xml.XmlElement textElement = document.CreateElement(
                "uax", "Text", UaXmlNamespace);
            textElement.InnerText = value;
            element.AppendChild(textElement);
            body.AppendChild(element);
        }

        /// <summary>
        /// Adds the forward Property reference from the owning Variable.
        /// </summary>
        /// <remarks>
        /// The owner is passed as the Node the caller already holds rather
        /// than looked up again by a scan of every Node, which made each
        /// analog Property cost a pass over the whole NodeSet.
        /// </remarks>
        private static void AddOwnedProperty(UANode owner, string nodeId)
        {
            foreach (Reference existing in owner.References ?? [])
            {
                if (existing.IsForward &&
                    IsComponentReference(existing.ReferenceType) &&
                    string.Equals(existing.Value, nodeId, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var references = new List<Reference>(owner.References ?? [])
            {
                new Reference
                {
                    ReferenceType = "HasProperty",
                    IsForward = true,
                    Value = nodeId
                }
            };
            owner.References = [.. references];
        }
    }
}
