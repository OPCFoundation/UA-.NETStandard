// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using Opc.Ua.Wot;

namespace Opc.Ua.ISA95.Wot
{
    /// <summary>
    /// Interprets the OPC 10101-6 context at an original WoT semantic object.
    /// The published context is local, not a network dependency.
    /// </summary>
    internal sealed class Isa95WotContext
    {
        /// <summary>
        /// Applies the document, property-scoped and local contexts in order.
        /// </summary>
        internal Isa95WotContext(WotDocument document, JsonElement owner)
        {
            foreach (JsonElement context in document.GetActiveContexts(owner))
            {
                Apply(context);
            }
        }

        /// <summary>
        /// Resolves a vocabulary term without treating the model namespace as a vocabulary.
        /// </summary>
        internal string? Local(string token)
        {
            string expanded = Expand(token);
            return expanded.StartsWith(Vocabulary, StringComparison.Ordinal)
                ? expanded[Vocabulary.Length..]
                : null;
        }

        /// <summary>
        /// Resolves the namespace of a compact model name, including the delimiter-free ISA95 URI.
        /// </summary>
        internal string? Prefix(string name)
        {
            return m_terms.TryGetValue(name, out Term term) && term.Prefix ? term.Id : null;
        }

        /// <summary>
        /// Expands a name or an individual type, not a literal member value.
        /// </summary>
        internal string Expand(string name)
        {
            if (m_terms.TryGetValue(name, out Term term))
            {
                return term.Id;
            }
            return ExpandName(name);
        }

        /// <summary>
        /// Checks the lexical value before any base resolution. Never compare normalized System.Uri values.
        /// </summary>
        internal string Identifier(JsonElement value)
        {
            string text = Text(value);
            if (!Uri.TryCreate(text, UriKind.Absolute, out _) ||
                text.EndsWith(':', StringComparison.Ordinal) ||
                !string.Equals(ExpandName(text), text, StringComparison.Ordinal))
            {
                throw new FormatException($"Expected an unchanged absolute IRI, found '{text}'.");
            }
            for (int index = 0; index < text.Length; index++)
            {
                char character = text[index];
                if (char.IsWhiteSpace(character) ||
                    char.IsControl(character) ||
                    character is '<' or '>' or '"' or '{' or '}' or '|' or '\\' or '^' or '`' ||
                    (character == '%' &&
                        (index + 2 >= text.Length ||
                            !Uri.IsHexDigit(text[index + 1]) ||
                            !Uri.IsHexDigit(text[index + 2]))))
                {
                    throw new FormatException($"Invalid IRI '{text}'.");
                }
            }
            return text;
        }

        /// <summary>
        /// Checks the interpretation of the actual spelling, not just its expanded predicate.
        /// </summary>
        internal void CheckDefinition(string spelling, string local)
        {
            m_terms.TryGetValue(spelling, out Term term);
            bool matches = local switch
            {
                "subject" or "partOf" or "implementedBy" => term.Type == "@id" && term.Container == null,
                "assignedSince" => term.Type == DateTimeType && term.Container == null,
                "definedBy" => term.Type == "@id" && term.Container == "@set",
                "path" => term.Container == "@list",
                "mapping" or "id" or "otherValue" => term.Type == null && !(term.Language ?? m_language),
                _ => true
            };
            if (!matches)
            {
                throw new FormatException($"Invalid context definition for '{spelling}'.");
            }
        }

        /// <summary>
        /// Reads a required non-empty string without lexical normalization.
        /// </summary>
        internal static string Text(JsonElement element)
        {
            return element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } value
                ? value
                : throw new FormatException("Expected a non-empty JSON string.");
        }

        /// <summary>
        /// Returns an optional string-valued member.
        /// </summary>
        internal static string? Read(JsonElement element, string key)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out JsonElement value)
                ? Text(value)
                : null;
        }

        private string ExpandName(string name)
        {
            int separator = name.IndexOf(':', StringComparison.Ordinal);
            if (separator < 0)
            {
                return name.StartsWith('@', StringComparison.Ordinal) ? name : m_vocabulary + name;
            }
            return !name.AsSpan(separator + 1).StartsWith("//".AsSpan(), StringComparison.Ordinal) &&
                Prefix(name[..separator]) is string prefix
                    ? prefix + name[(separator + 1)..]
                    : name;
        }

        private void Apply(JsonElement context)
        {
            switch (context.ValueKind)
            {
                case JsonValueKind.Array:
                    foreach (JsonElement item in context.EnumerateArray())
                    {
                        Apply(item);
                    }
                    return;
                case JsonValueKind.String:
                    if (context.GetString() == ContextIri)
                    {
                        Define("isa95", new Term(Vocabulary, Prefix: true, Protected: true));
                        Define("isa95-ua", new Term(Namespaces.ISA95, Prefix: true));
                        foreach (string local in s_members)
                        {
                            string? type = local switch
                            {
                                "subject" or "partOf" or "implementedBy" or "definedBy" => "@id",
                                "assignedSince" => DateTimeType,
                                _ => null
                            };
                            string? container = local switch
                            {
                                "definedBy" => "@set",
                                "path" => "@list",
                                _ => null
                            };
                            Define("isa95:" + local, new Term(Vocabulary + local, type, container, Language: false));
                        }
                    }
                    return;
                case JsonValueKind.Null:
                    foreach (Term term in m_terms.Values)
                    {
                        if (term.Protected)
                        {
                            throw new FormatException("A context reset would discard a protected definition.");
                        }
                    }
                    m_terms.Clear();
                    m_vocabulary = null;
                    m_language = false;
                    return;
                case JsonValueKind.Object:
                    break;
                default:
                    throw new FormatException("Invalid JSON-LD context.");
            }

            if (context.TryGetProperty("@language", out JsonElement language))
            {
                m_language = language.ValueKind != JsonValueKind.Null;
            }
            if (context.TryGetProperty("@vocab", out JsonElement vocab))
            {
                m_vocabulary = vocab.ValueKind == JsonValueKind.Null ? null : Text(vocab);
            }
            bool protect = context.TryGetProperty("@protected", out JsonElement flag) &&
                flag.ValueKind == JsonValueKind.True;
            // Prefix definitions are visible throughout the same context, independently of member order.
            foreach (JsonProperty property in context.EnumerateObject())
            {
                if (!property.Name.StartsWith('@', StringComparison.Ordinal) && IsPrefix(property.Value))
                {
                    DefineLocal(property, true, protect);
                }
            }
            foreach (JsonProperty property in context.EnumerateObject())
            {
                if (!property.Name.StartsWith('@', StringComparison.Ordinal) && !IsPrefix(property.Value))
                {
                    DefineLocal(property, false, protect);
                }
            }
        }

        private static bool IsPrefix(JsonElement definition)
        {
            return definition.ValueKind == JsonValueKind.String
                ? definition.GetString() is { Length: > 0 } text &&
                    text[^1] is '/' or '#' or ':' or '?' or '[' or ']' or '@'
                : definition.ValueKind == JsonValueKind.Object &&
                    definition.TryGetProperty("@prefix", out JsonElement flag) &&
                    flag.ValueKind == JsonValueKind.True;
        }

        private void DefineLocal(JsonProperty property, bool prefix, bool protect)
        {
            JsonElement value = property.Value;
            if (value.ValueKind == JsonValueKind.Null)
            {
                Define(property.Name, new Term(string.Empty));
                return;
            }
            string id = value.ValueKind == JsonValueKind.String ? Text(value) : Read(value, "@id") ?? property.Name;
            bool? language = null;
            string? container = null;
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (value.TryGetProperty("@language", out JsonElement definition))
                {
                    language = definition.ValueKind != JsonValueKind.Null;
                }
                if (value.TryGetProperty("@protected", out JsonElement flag))
                {
                    protect = flag.ValueKind == JsonValueKind.True;
                }
                if (value.TryGetProperty("@container", out JsonElement kind))
                {
                    container = kind.ValueKind == JsonValueKind.Array
                        ? kind.GetArrayLength() == 1 ? Text(kind[0]) : string.Empty
                        : Text(kind);
                }
            }
            string? type = Read(value, "@type");
            Define(property.Name, new Term(
                ExpandName(id), type == null ? null : ExpandName(type), container, prefix, protect, language));
        }

        private void Define(string name, Term term)
        {
            if (m_terms.TryGetValue(name, out Term previous) && previous.Protected)
            {
                term = term with { Protected = true };
                if (term != previous)
                {
                    throw new FormatException($"Incompatible override of protected context term '{name}'.");
                }
            }
            m_terms[name] = term;
        }

        private readonly record struct Term(
            string Id,
            string? Type = null,
            string? Container = null,
            bool Prefix = false,
            bool Protected = false,
            bool? Language = null);

        /// <summary>
        /// The versioned OPC 10101-6 context.
        /// </summary>
        internal const string ContextIri = "http://opcfoundation.org/UA/WoT-ISA95/v1.1/isa95.context.jsonld";

        /// <summary>
        /// The ISA-95 vocabulary, distinct from the OPC 10030 namespace.
        /// </summary>
        internal const string Vocabulary = "http://opcfoundation.org/UA/WoT-ISA95#";

        private const string DateTimeType = "http://www.w3.org/2001/XMLSchema#dateTime";

        private static readonly string[] s_members =
        [
            "mapping", "id", "subject", "partOf", "implementedBy", "definedBy", "path", "represents",
            "assignedSince", "otherValue"
        ];

        private readonly Dictionary<string, Term> m_terms = new(StringComparer.Ordinal)
        {
            ["ua"] = new Term(WotBindingConformance.OpcUaNamespace, Prefix: true),
            ["uav"] = new Term(WotBindingConformance.VocabularyNamespace, Prefix: true)
        };

        private string? m_vocabulary;
        private bool m_language;
    }
}
