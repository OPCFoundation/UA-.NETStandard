// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Opc.Ua.Wot;
using static Opc.Ua.ISA95.Wot.Isa95WotContext;

namespace Opc.Ua.ISA95.Wot
{
    /// <summary>
    /// One source in the selected document set. Location is used for relative model links only.
    /// </summary>
    public sealed record Isa95WotSource(WotDocument Document, Uri? Location = null);

    /// <summary>
    /// Interpretation of the root processing declaration, before type binding.
    /// </summary>
    public enum Isa95WotDisposition
    {
        /// <summary>
        /// No applicable declaration. Ordinary WoT semantics apply.
        /// </summary>
        Annotation,

        /// <summary>
        /// A declared revision with unknown scope. No revision 1.1 semantics are assumed.
        /// </summary>
        UnknownScope,

        /// <summary>
        /// Known scope but unsupported revision or capability. Do not map any part of this request.
        /// </summary>
        Unsupported,

        /// <summary>
        /// A declaration on a Thing Model, not an instance.
        /// </summary>
        Template,

        /// <summary>
        /// A projection must be resolved before its placement can be applied.
        /// </summary>
        Projection,

        /// <summary>
        /// An instance request to be checked against the resolved model.
        /// </summary>
        Instance
    }

    /// <summary>
    /// One ordered, conjunctive selector in a parent path.
    /// </summary>
    internal readonly record struct Isa95WotSelector(string? Iri, string? Name, ISA95EquipmentElementLevelEnum? Level);

    /// <summary>
    /// Validated in-scope facts from a single document. Values retain their original lexical identity.
    /// </summary>
    internal sealed class Isa95WotRequest
    {
        private Isa95WotRequest(Isa95WotSource source)
        {
            Source = source;
            Context = new Isa95WotContext(source.Document, source.Document.RootElement);
        }

        /// <summary>
        /// The selected document and retrieval location.
        /// </summary>
        internal Isa95WotSource Source { get; }

        /// <summary>
        /// Root vocabulary context.
        /// </summary>
        internal Isa95WotContext Context { get; }

        /// <summary>
        /// Mapping scope and support.
        /// </summary>
        internal Isa95WotDisposition Disposition { get; private set; }

        /// <summary>
        /// Subject kind, as a generated model identity.
        /// </summary>
        internal ExpandedNodeId Kind { get; private set; }

        /// <summary>
        /// Equipment level when explicitly declared.
        /// </summary>
        internal ISA95EquipmentElementLevelEnum? Level { get; private set; }

        /// <summary>
        /// Thing identity.
        /// </summary>
        internal string Thing => Source.Document.Id!;

        /// <summary>
        /// Model subject identity.
        /// </summary>
        internal string Subject => ExplicitSubject ?? Thing;

        /// <summary>
        /// Explicit ISA-95 identity, if present.
        /// </summary>
        internal string? ExplicitSubject { get; private set; }

        /// <summary>
        /// Start instant declared for the current assignment, not a history entry.
        /// </summary>
        internal Isa95AssignmentTime? AssignedSince { get; private set; }

        /// <summary>
        /// Local ISA-95 identifier.
        /// </summary>
        internal string? Name { get; private set; }

        /// <summary>
        /// Immediate parent, if requested by IRI.
        /// </summary>
        internal string? Parent { get; private set; }

        /// <summary>
        /// Current asset assignment.
        /// </summary>
        internal string? Asset { get; private set; }

        /// <summary>
        /// Distinct class memberships.
        /// </summary>
        internal HashSet<string> Classes { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Selectors in document order.
        /// </summary>
        internal ArrayOf<Isa95WotSelector> Path { get; private set; }

        /// <summary>
        /// Property markers by affordance name.
        /// </summary>
        internal Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Reads the declaration before interpreting any subject, type, property or relationship.
        /// </summary>
        internal static Isa95WotRequest Parse(
            Isa95WotSource source,
            ArrayOf<string> knownUnsupported,
            bool authoring)
        {
            WotDocument document = source.Document;
            JsonElement root = document.RootElement;
            try
            {
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new FormatException("A TD or TM must be a JSON object.");
                }
                CheckUnique(root);
                var result = new Isa95WotRequest(source);
                string? revision = null;
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    if (result.Context.Local(property.Name) == "mapping")
                    {
                        result.Context.CheckDefinition(property.Name, "mapping");
                        revision = Merge(revision, Text(property.Value), "mapping");
                    }
                }
                if (revision != "1.1")
                {
                    if (authoring)
                    {
                        if (revision != null)
                        {
                            throw new FormatException("Expected revision \"1.1\".");
                        }
                        result.CheckChildren(root, true, false);
                    }
                    if (revision != null)
                    {
                        result.Disposition = knownUnsupported.Contains(revision)
                            ? Isa95WotDisposition.Unsupported
                            : Isa95WotDisposition.UnknownScope;
                    }
                    return result;
                }
                result.ReadRoot(root);
                result.CheckChildren(root, true, true);
                if (WotProjection.IsProjection(document))
                {
                    result.Disposition = Isa95WotDisposition.Projection;
                }
                return result;
            }
            catch (FormatException error) when (root.ValueKind == JsonValueKind.Object)
            {
                string subject = document.Id ?? document.Title ?? "WoT document";
                throw new FormatException($"{subject}: {error.Message}", error);
            }
        }

        private void ReadRoot(JsonElement root)
        {
            bool template = Source.Document.Kind == WotDocumentKind.ThingModel;
            foreach (string token in Types(root))
            {
                string? local = Context.Local(token);
                ExpandedNodeId kind = local switch
                {
                    "Equipment" => ObjectTypeIds.EquipmentType,
                    "PhysicalAsset" => ObjectTypeIds.PhysicalAssetType,
                    "EquipmentClass" => ObjectTypeIds.EquipmentClassType,
                    "PhysicalAssetClass" => ObjectTypeIds.PhysicalAssetClassType,
                    _ => default
                };
                if (!kind.IsNull)
                {
                    if (!Kind.IsNull)
                    {
                        throw new FormatException("Repeated or conflicting ISA-95 subject.");
                    }
                    Kind = kind;
                }
                else if (TryLevel(local, out ISA95EquipmentElementLevelEnum level))
                {
                    Level = Level == null ? level : throw new FormatException("Multiple equipment levels.");
                }
                else if (IsProperty(local))
                {
                    throw new FormatException("A property marker cannot identify a root.");
                }
                else if (Context.Expand(token) == "https://www.w3.org/2019/wot/tm#ThingModel")
                {
                    template = true;
                }
            }
            if (Kind.IsNull)
            {
                Kind = Level.HasValue ? ObjectTypeIds.EquipmentType : throw new FormatException("Missing subject.");
            }
            bool equipment = Kind == ObjectTypeIds.EquipmentType;
            bool instance = equipment || Kind == ObjectTypeIds.PhysicalAssetType;
            if ((Level.HasValue && !equipment && Kind != ObjectTypeIds.EquipmentClassType) ||
                (Level == ISA95EquipmentElementLevelEnum.Other && (template || !equipment)))
            {
                throw new FormatException("The level is invalid for this subject.");
            }
            Disposition = template ? Isa95WotDisposition.Template : Isa95WotDisposition.Instance;
            if (!template)
            {
                if (!root.TryGetProperty("id", out JsonElement identity))
                {
                    throw new FormatException("A mapped TD requires an absolute id.");
                }
                Context.Identifier(identity);
            }
            string? otherValue = null;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                string? local = Context.Local(property.Name);
                if (local == "roleId")
                {
                    throw new FormatException("Use isa95:subject to identify the ISA-95 Object.");
                }
                if (local is not ("subject" or "id" or "partOf" or "implementedBy" or "definedBy" or "path" or
                    "assignedSince" or "otherValue"))
                {
                    continue;
                }
                Context.CheckDefinition(property.Name, local);
                if (template ||
                    (!instance && local != "id") ||
                    (!equipment && local is "partOf" or "implementedBy" or "path" or "assignedSince" or "otherValue"))
                {
                    throw new FormatException($"'{property.Name}' is not allowed for this subject.");
                }
                JsonElement value = property.Value;
                switch (local)
                {
                    case "id":
                        Name = Merge(Name, Text(value), local);
                        break;
                    case "subject":
                        ExplicitSubject = Merge(ExplicitSubject, Context.Identifier(value), local);
                        break;
                    case "otherValue":
                        otherValue = Merge(otherValue, Text(value), local);
                        break;
                    case "assignedSince":
                        var time = Isa95AssignmentTime.Parse(Text(value));
                        if (AssignedSince != null && AssignedSince != time)
                        {
                            throw new FormatException("Conflicting assignment starts.");
                        }
                        AssignedSince = time;
                        break;
                    case "partOf":
                        Parent = Merge(Parent, Context.Identifier(value), local);
                        break;
                    case "implementedBy":
                        Asset = Merge(Asset, Context.Identifier(value), local);
                        break;
                    case "definedBy":
                        foreach (JsonElement item in NonEmptyArray(value, local))
                        {
                            Classes.Add(Context.Identifier(item));
                        }
                        break;
                    case "path":
                        var path = NonEmptyArray(value, local).Select(Selector).ToArrayOf();
                        if (!Path.IsNull && !Path.Equals(path))
                        {
                            throw new FormatException("Conflicting paths.");
                        }
                        Path = path;
                        break;
                }
            }
            if (Level == ISA95EquipmentElementLevelEnum.Other != (otherValue != null))
            {
                throw new FormatException("isa95:otherValue is required exactly for isa95:Other.");
            }
            if (AssignedSince != null && Asset == null)
            {
                throw new FormatException("isa95:assignedSince requires isa95:implementedBy.");
            }
        }

        private Isa95WotSelector Selector(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("A path selector must be an object.");
            }
            var context = new Isa95WotContext(Source.Document, item);
            string? iri = null;
            string? name = null;
            ISA95EquipmentElementLevelEnum? level = null;
            foreach (JsonProperty entry in item.EnumerateObject())
            {
                if (entry.Name == "@id")
                {
                    iri = context.Identifier(entry.Value);
                }
                else if (entry.Name == "@type" &&
                    TryLevel(context.Local(Text(entry.Value)), out ISA95EquipmentElementLevelEnum asserted))
                {
                    level = asserted;
                }
                else if (context.Local(entry.Name) == "id")
                {
                    context.CheckDefinition(entry.Name, "id");
                    name = Merge(name, Text(entry.Value), "id");
                }
                else
                {
                    throw new FormatException($"Unknown selector field or level: '{entry.Name}'.");
                }
            }
            return iri == null && name == null
                ? throw new FormatException("A selector requires @id or isa95:id.")
                : new Isa95WotSelector(iri, name, level);
        }

        private void CheckChildren(JsonElement node, bool root, bool active, string? propertyName = null)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in node.EnumerateArray())
                {
                    CheckChildren(item, false, active);
                }
                return;
            }
            if (node.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            Isa95WotContext context = root ? Context : new Isa95WotContext(Source.Document, node);
            if (!root && active)
            {
                foreach (string token in Types(node))
                {
                    string? local = context.Local(token);
                    if (local is "Equipment" or "PhysicalAsset" or "EquipmentClass" or "PhysicalAssetClass" ||
                        TryLevel(local, out _))
                    {
                        throw new FormatException("A subject or level belongs at the root.");
                    }
                    if (local != null && IsProperty(local))
                    {
                        if (propertyName == null || !MatchesOwner(local))
                        {
                            throw new FormatException($"Invalid owner for '{token}'.");
                        }
                        Properties[propertyName] = local;
                        if (local is "EquipmentClassProperty" or "PhysicalAssetClassProperty")
                        {
                            CheckConstant(node, propertyName);
                        }
                    }
                }
            }
            foreach (JsonProperty member in node.EnumerateObject())
            {
                string? local = context.Local(member.Name);
                if (!root &&
                    (local == "mapping" ||
                        (active &&
                            local is "subject" or "roleId" or "id" or "partOf" or "implementedBy" or "path" or
                                "definedBy" or "assignedSince" or "otherValue")))
                {
                    throw new FormatException($"'{member.Name}' is not allowed here.");
                }
                switch (member.Name)
                {
                    case "properties" or "actions" or "events" or "uriVariables" or
                        "securityDefinitions" or "schemaDefinitions"
                        when member.Value.ValueKind == JsonValueKind.Object:
                        foreach (JsonProperty child in member.Value.EnumerateObject())
                        {
                            CheckChildren(child.Value, false, active,
                                root && member.Name == "properties" ? child.Name : null);
                        }
                        break;
                    case "forms" or "links" or "input" or "output" or "subscription" or "data" or
                        "dataResponse" or "cancellation" or "response" or "additionalResponses" or "oneOf" or "items":
                        CheckChildren(member.Value, false, active);
                        break;
                }
            }
        }

        private bool MatchesOwner(string marker)
        {
            return marker switch
            {
                "EquipmentProperty" => Kind == ObjectTypeIds.EquipmentType,
                "EquipmentClassProperty" => Kind == ObjectTypeIds.EquipmentClassType,
                "PhysicalAssetProperty" => Kind == ObjectTypeIds.PhysicalAssetType,
                "PhysicalAssetClassProperty" => Kind == ObjectTypeIds.PhysicalAssetClassType,
                _ => false
            };
        }

        private static bool IsProperty(string? local)
        {
            return local is "EquipmentProperty" or "PhysicalAssetProperty" or
                "EquipmentClassProperty" or "PhysicalAssetClassProperty";
        }

        private static void CheckConstant(JsonElement node, string key)
        {
            if (!node.TryGetProperty("readOnly", out JsonElement access) ||
                access.ValueKind != JsonValueKind.True ||
                (node.TryGetProperty("writeOnly", out JsonElement write) && write.ValueKind == JsonValueKind.True) ||
                !node.TryGetProperty("const", out JsonElement value) ||
                !MatchesSchema(node, value))
            {
                throw new FormatException($"'{key}' must declare a read-only constant satisfying its DataSchema.");
            }
        }

        private static bool MatchesSchema(JsonElement node, JsonElement value)
        {
            if (node.TryGetProperty("enum", out JsonElement choices) &&
                !choices.EnumerateArray().Any(choice => JsonElement.DeepEquals(choice, value)))
            {
                return false;
            }
            if (value.ValueKind == JsonValueKind.Number)
            {
                double number = value.GetDouble();
                if ((node.TryGetProperty("minimum", out JsonElement min) && number < min.GetDouble()) ||
                    (node.TryGetProperty("maximum", out JsonElement max) && number > max.GetDouble()) ||
                    (node.TryGetProperty("exclusiveMinimum", out min) && number <= min.GetDouble()) ||
                    (node.TryGetProperty("exclusiveMaximum", out max) && number >= max.GetDouble()))
                {
                    return false;
                }
            }
            return Read(node, "type") switch
            {
                null => true,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "string" => value.ValueKind == JsonValueKind.String,
                "number" => value.ValueKind == JsonValueKind.Number,
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "array" => value.ValueKind == JsonValueKind.Array,
                "object" => value.ValueKind == JsonValueKind.Object,
                "null" => value.ValueKind == JsonValueKind.Null,
                _ => false
            };
        }

        private static bool TryLevel(string? name, out ISA95EquipmentElementLevelEnum level)
        {
            return Enum.TryParse(name, out level) &&
                level.ToString() == name &&
                level is >= ISA95EquipmentElementLevelEnum.Enterprise and <= ISA95EquipmentElementLevelEnum.Other;
        }

        private static IEnumerable<string> Types(JsonElement node)
        {
            if (node.TryGetProperty("@type", out JsonElement value))
            {
                if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement token in value.EnumerateArray())
                    {
                        yield return Text(token);
                    }
                }
                else
                {
                    yield return Text(value);
                }
            }
        }

        private static JsonElement.ArrayEnumerator NonEmptyArray(JsonElement value, string name)
        {
            return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0
                ? value.EnumerateArray()
                : throw new FormatException($"'{name}' requires a non-empty array.");
        }

        private static string Merge(string? previous, string value, string name)
        {
            return previous == null || previous == value ? value : throw new FormatException($"Conflicting '{name}'.");
        }

        private static void CheckUnique(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in value.EnumerateArray())
                {
                    CheckUnique(entry);
                }
            }
            else if (value.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        throw new FormatException($"Repeated JSON member '{property.Name}'.");
                    }
                    CheckUnique(property.Value);
                }
            }
        }
    }
}
