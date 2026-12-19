// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Opc.Ua.Export;

namespace Opc.Ua.Wot.Exporter
{
    internal sealed partial class ExportModelMapping
    {
        /// <summary>
        /// Describes named bits and lossless native masks, including finite concrete subtype alternatives.
        /// </summary>
        /// <exception cref="FormatException">Schema expansion exceeds the document node limit.</exception>
        private JsonObject? StructuredOptionSetSchema(
            string identity, string pointer, string href, List<string> diagnostics, bool? allowSubtypes)
        {
            bool polymorphic = identity == "i=12755" || IsAbstractDataType(identity) || allowSubtypes == true;
            if (polymorphic && allowSubtypes == false)
            {
                Incomplete("The abstract OptionSet requires a concrete runtime subtype, but subtypes are not allowed.",
                    pointer, href, diagnostics);
                return null;
            }
            string[] candidates = polymorphic
                ? [.. m_nodes.Values.Where(node => node.Node is UADataType).Select(node => node.Identity)
                    .Concat(m_definitions.Keys).Distinct(StringComparer.Ordinal)
                    .Where(candidate => candidate != "i=12755" &&
                        !IsAbstractDataType(candidate) &&
                        Terminal(candidate, []) == "i=12755" &&
                        IsOptionSetSubtype(candidate, identity, []))
                    .Order(StringComparer.Ordinal)]
                : [identity];
            var alternatives = new JsonArray();
            if (candidates.Length == 0)
            {
                Incomplete("The abstract OptionSet has no complete concrete subtype schema.",
                    pointer, href, diagnostics);
                return null;
            }
            foreach (string candidate in candidates)
            {
                var fields = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                uint? length = ResolveOptionSetLength(candidate, fields);
                if (length is null)
                {
                    Incomplete($"The structured OptionSet '{candidate}' has no known bit names or byte length.",
                        pointer, href, diagnostics);
                    return null;
                }
                m_schemaNodes += fields.Count + 8;
                if (m_schemaNodes > 100_000)
                {
                    throw new FormatException(
                        $"The ordinary WoT schema at '{href}#{pointer}' exceeds the node limit.");
                }
                var properties = new JsonObject();
                foreach ((string name, JsonObject field) in fields)
                {
                    var bit = new JsonObject { ["type"] = "boolean" };
                    foreach (string member in s_optionSetFieldMetadata)
                    {
                        if (field[member] is { } value)
                        {
                            bit[member] = value.DeepClone();
                        }
                    }
                    properties.Add(name, bit);
                }
                properties[k_optionSetNativeValue] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("dataTypeId", "value", "validBits"),
                    ["properties"] = new JsonObject
                    {
                        ["dataTypeId"] = polymorphic || allowSubtypes == false
                            ? new JsonObject { ["const"] = candidate }
                            : new JsonObject { ["type"] = "string" },
                        ["value"] = OptionSetMaskSchema(length.Value),
                        ["validBits"] = OptionSetMaskSchema(length.Value)
                    }
                };
                var branch = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = properties
                };
                if (polymorphic)
                {
                    branch["required"] = new JsonArray(k_optionSetNativeValue);
                }
                alternatives.Add((JsonNode)branch);
            }
            alternatives.Add((JsonNode)new JsonObject { ["type"] = "null" });
            return new JsonObject { ["oneOf"] = alternatives };
        }

        /// <summary>
        /// Records the effective native byte length in exported readable type definitions.
        /// </summary>
        private void ApplyOptionSetDefinitionLengths(JsonObject root)
        {
            if (root["uav:dataTypeDefinitions"] is not JsonArray definitions)
            {
                return;
            }
            foreach (JsonObject definition in definitions.OfType<JsonObject>())
            {
                if (String(definition, "uav:dataTypeId") is not { } identity)
                {
                    continue;
                }
                identity = CanonicalIdentity(identity);
                if (identity == "i=12755" || Terminal(identity, []) != "i=12755")
                {
                    continue;
                }
                var fields = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                if (ResolveOptionSetLength(identity, fields) is { } length)
                {
                    definition["uav:optionSetLength"] = length;
                }
            }
        }

        /// <summary>
        /// Resolves declared or derived storage and rejects bits outside the native byte length.
        /// </summary>
        /// <exception cref="FormatException">A named bit exceeds the permitted native byte length.</exception>
        private uint? ResolveOptionSetLength(string identity, Dictionary<string, JsonObject> fields)
        {
            uint? length = CollectOptionSetFields(identity, fields, []);
            long highest = fields.Values.Select(field => field["uav:enumValue"]!.GetValue<long>())
                .DefaultIfEmpty(-1).Max();
            if (highest >= (long)uint.MaxValue * 8 ||
                (length is not null && highest >= (long)length.Value * 8))
            {
                throw new FormatException($"Invalid OptionSetLength for '{identity}'.");
            }
            return length ?? (highest >= 0 ? (uint)((highest + 8) / 8) : null);
        }

        /// <summary>
        /// Expresses canonical base64 mask storage without allocating a native mask.
        /// </summary>
        private static JsonObject OptionSetMaskSchema(uint byteLength)
        {
            long encodedLength = 4 * (((long)byteLength + 2) / 3);
            string tail = (byteLength % 3) switch
            {
                1 => "[A-Za-z0-9+/][AQgw]==",
                2 => "[A-Za-z0-9+/]{2}[AEIMQUYcgkosw048]=",
                _ => string.Empty
            };
            return new JsonObject
            {
                ["type"] = "string",
                ["contentEncoding"] = "base64",
                ["minLength"] = encodedLength,
                ["maxLength"] = encodedLength,
                ["pattern"] = "^(?:[A-Za-z0-9+/]{4}){" +
                    (byteLength / 3).ToString(CultureInfo.InvariantCulture) +
                    "}" +
                    tail +
                    "$"
            };
        }

        /// <summary>
        /// Resolves abstractness from the native declaration rather than an inherited definition.
        /// </summary>
        private bool IsAbstractDataType(string identity)
        {
            return m_nodes.TryGetValue(identity, out NativeNode? node)
                ? node.Node is UADataType { IsAbstract: true }
                : m_definitions.TryGetValue(identity, out JsonObject? definition) &&
                    definition["uav:isAbstract"]?.GetValue<bool>() == true;
        }

        /// <summary>
        /// Finds the declared parent in the indexed readable or native model.
        /// </summary>
        private string? OptionSetParent(string identity)
        {
            if (m_definitions.TryGetValue(identity, out JsonObject? definition) &&
                definition["uav:dataTypeSubtypeOf"] is JsonObject parent &&
                String(parent, "uav:dataTypeId") is { } baseId)
            {
                return CanonicalIdentity(baseId);
            }
            if (m_nodes.TryGetValue(identity, out NativeNode? node))
            {
                Reference? reference = node.Node.References?.FirstOrDefault(reference =>
                    !reference.IsForward && Portable(reference.ReferenceType, node.Source) == "i=45");
                if (reference is not null)
                {
                    return Portable(reference.Value, node.Source);
                }
            }
            return null;
        }

        /// <summary>
        /// Restricts abstract declarations to their own concrete descendant closure.
        /// </summary>
        private bool IsOptionSetSubtype(string identity, string ancestor, HashSet<string> path)
        {
            if (identity == ancestor)
            {
                return true;
            }
            return path.Count < 64 &&
                path.Add(identity) &&
                OptionSetParent(identity) is { } parent &&
                IsOptionSetSubtype(parent, ancestor, path);
        }

        /// <summary>
        /// Combines inherited bit definitions and validates native fixed-length properties.
        /// </summary>
        /// <exception cref="FormatException">The OptionSet fields, length or inheritance are invalid.</exception>
        private uint? CollectOptionSetFields(
            string identity, Dictionary<string, JsonObject> fields, HashSet<string> path)
        {
            if (identity == "i=12755")
            {
                return null;
            }
            if (!path.Add(identity) || path.Count > 64)
            {
                throw new FormatException($"Cyclic or excessive OptionSet inheritance at '{identity}'.");
            }
            uint? length = OptionSetParent(identity) is { } parent
                ? CollectOptionSetFields(parent, fields, path) : null;
            JsonObject? definition = ValueDefinition(identity, []);
            if (definition?["uav:enumFields"] is JsonArray declared)
            {
                var bitNames = fields.ToDictionary(
                    field => field.Value["uav:enumValue"]!.GetValue<long>(), field => field.Key);
                foreach (JsonObject field in declared.OfType<JsonObject>())
                {
                    string name = String(field, "uav:enumName")!;
                    long bit = field["uav:enumValue"]!.GetValue<long>();
                    if (name == k_optionSetNativeValue ||
                        bit < 0 ||
                        (fields.TryGetValue(name, out JsonObject? inherited) &&
                            inherited["uav:enumValue"]!.GetValue<long>() != bit) ||
                        (bitNames.TryGetValue(bit, out string? bitName) && bitName != name))
                    {
                        throw new FormatException($"Conflicting OptionSet bit '{name}' at '{identity}'.");
                    }
                    fields[name] = field;
                    bitNames[bit] = name;
                }
            }
            foreach (NativeNode node in m_optionSetLengths.GetValueOrDefault(identity) ?? [])
            {
                var variable = (UAVariable)node.Node;
                if (Terminal(Portable(variable.DataType, node.Source), []) != "i=7" ||
                    variable.Value is not
                    {
                        LocalName: "UInt32",
                        NamespaceURI: "http://opcfoundation.org/UA/2008/02/Types.xsd"
                    } value ||
                    !uint.TryParse(value.InnerText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out uint explicitLength) ||
                    explicitLength == 0 ||
                    (length is not null && length != explicitLength))
                {
                    throw new FormatException($"Invalid or changed inherited OptionSetLength at '{identity}'.");
                }
                length = explicitLength;
            }
            long highest = fields.Values.Select(field => field["uav:enumValue"]!.GetValue<long>())
                .DefaultIfEmpty(-1).Max();
            if (highest >= (long)uint.MaxValue * 8 ||
                (length is not null && highest >= (long)length.Value * 8))
            {
                throw new FormatException($"Invalid OptionSetLength for '{identity}'.");
            }
            if (!IsAbstractDataType(identity) && length is null && highest >= 0)
            {
                length = (uint)((highest + 8) / 8);
            }
            return length;
        }

        /// <summary>
        /// Names the literal payload member reserved for native OptionSet identity and masks.
        /// </summary>
        private const string k_optionSetNativeValue = "uav:optionSetNativeValue";

        /// <summary>
        /// Carries localized bit labels into ordinary Boolean member schemas.
        /// </summary>
        private static readonly string[] s_optionSetFieldMetadata =
            ["title", "titles", "description", "descriptions", "@context"];

        /// <summary>
        /// Indexes fixed native byte lengths by their owning DataType.
        /// </summary>
        private readonly Dictionary<string, List<NativeNode>> m_optionSetLengths = new(StringComparer.Ordinal);
    }
}
