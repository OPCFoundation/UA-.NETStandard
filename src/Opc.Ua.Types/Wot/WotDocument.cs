// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// The kind of WoT document, derived from its <c>@type</c>.
    /// </summary>
    public enum WotDocumentKind
    {
        /// <summary>
        /// The document kind could not be determined.
        /// </summary>
        Unknown,

        /// <summary>
        /// A class-level Thing Model (an OPC UA type projection).
        /// </summary>
        ThingModel,

        /// <summary>
        /// An instance-level Thing Description (an OPC UA Object projection).
        /// </summary>
        ThingDescription
    }

    /// <summary>
    /// A losslessly retained Web of Things JSON document with a lexical
    /// access surface over the W3C Thing Description / Thing Model model.
    /// </summary>
    /// <remarks>
    /// The original UTF-8 representation is retained so unknown JSON-LD terms
    /// can be written back byte-for-byte without a lossy object-model
    /// projection. Typed access is exposed over the parsed
    /// <see cref="JsonElement"/> tree rather than one POCO per
    /// W3C class, so members the binding does not model are still reachable and
    /// preserved. A separate deterministic canonical writer is provided.
    /// </remarks>
    public sealed class WotDocument : IDisposable
    {
        /// <summary>
        /// The JSON-LD prefix bound to the OPC UA WoT Binding namespace.
        /// </summary>
        public const string UavPrefix = "uav:";

        private WotDocument(byte[] utf8Json, JsonDocument document)
        {
            m_utf8Json = utf8Json;
            m_document = document;
            ElementComparer = new WotJsonElementComparer([document.RootElement]);
            m_payloadSchemas = new(new PayloadSchemaKeyComparer(ElementComparer));
        }

        /// <summary>
        /// Gets the parsed document root.
        /// </summary>
        public JsonElement RootElement => m_document.RootElement;

        /// <summary>
        /// Gets identity hashing for elements of this live document.
        /// </summary>
        internal IEqualityComparer<JsonElement> ElementComparer { get; }

        /// <summary>
        /// Gets the original UTF-8 document bytes.
        /// </summary>
        public ReadOnlyMemory<byte> Utf8Json => m_utf8Json;

        /// <summary>
        /// Gets the document kind derived from <c>@type</c>.
        /// </summary>
        public WotDocumentKind Kind
        {
            get
            {
                foreach (string token in TypeTokens)
                {
                    if (string.Equals(token, "tm:ThingModel", StringComparison.Ordinal) ||
                        string.Equals(token, UavPrefix + "objectType", StringComparison.Ordinal) ||
                        string.Equals(token, UavPrefix + "variableType", StringComparison.Ordinal))
                    {
                        return WotDocumentKind.ThingModel;
                    }
                }
                foreach (string token in TypeTokens)
                {
                    if (string.Equals(token, "Thing", StringComparison.Ordinal) ||
                        string.Equals(token, "td:Thing", StringComparison.Ordinal) ||
                        string.Equals(token, "https://www.w3.org/2019/wot/td#Thing", StringComparison.Ordinal) ||
                        string.Equals(token, UavPrefix + "object", StringComparison.Ordinal) ||
                        string.Equals(token, UavPrefix + "variable", StringComparison.Ordinal) ||
                        string.Equals(token, UavPrefix + "method", StringComparison.Ordinal))
                    {
                        return WotDocumentKind.ThingDescription;
                    }
                }
                return WotDocumentKind.Unknown;
            }
        }

        /// <summary>
        /// Gets the <c>@type</c> tokens of the document.
        /// </summary>
        public IReadOnlyList<string> TypeTokens
        {
            get
            {
                m_typeTokens ??= ReadStringTokens(RootElement, "@type");
                return m_typeTokens;
            }
        }

        /// <summary>
        /// Gets the document <c>title</c>, if present.
        /// </summary>
        public string? Title => GetRootString("title");

        /// <summary>
        /// Gets the document <c>id</c>, if present.
        /// </summary>
        public string? Id => GetRootString("id");

        /// <summary>
        /// Checks whether an ordinary Thing Description's version object declares its instance version.
        /// </summary>
        /// <param name="defaultKind">The admitted document kind when no root role was declared.</param>
        /// <returns>The version diagnostic, or null when the rule is satisfied or does not apply.</returns>
        public WotDiagnostic? GetOrdinaryVersionDiagnostic(WotDocumentKind defaultKind = WotDocumentKind.Unknown)
        {
            WotDocumentKind kind = Kind;
            if (kind == WotDocumentKind.Unknown && TypeTokens.Count == 0)
            {
                kind = defaultKind;
            }
            if (kind != WotDocumentKind.ThingDescription ||
                WotProjection.IsProjection(this) ||
                !TryGetRootProperty("version", out JsonElement version) ||
                version.ValueKind != JsonValueKind.Object ||
                version.TryGetProperty("instance", out _))
            {
                return null;
            }
            return new WotDiagnostic(
                WotDiagnosticSeverity.Error, WotDiagnosticCode.MissingThingDescriptionInstanceVersion,
                "An ordinary Thing Description with a version object must declare version.instance.",
                WotLocation.FromPointer("/version/instance"));
        }

        /// <summary>
        /// Attempts to get the <c>@context</c> element.
        /// </summary>
        /// <param name="context">The context element on success.</param>
        /// <returns><c>true</c> when a <c>@context</c> member is present.</returns>
        public bool TryGetContext(out JsonElement context)
        {
            return TryGetRootProperty("@context", out context);
        }

        /// <summary>
        /// Resolves a compact-IRI prefix to the namespace the document's
        /// <c>@context</c> binds it to (WoT Binding Section 5.1.2).
        /// </summary>
        /// <param name="prefix">The prefix, without the colon.</param>
        /// <param name="namespaceUri">The namespace it is bound to.</param>
        /// <param name="carryingNode">The carrying object, or the document root when omitted.</param>
        /// <returns><c>true</c> when the document binds the prefix.</returns>
        public bool TryGetContextPrefix(
            string prefix,
            out string namespaceUri,
            JsonElement carryingNode = default)
        {
            _ = prefix ?? throw new ArgumentNullException(nameof(prefix));
            if (TryGetContextTerm(prefix, out JsonElement definition, carryingNode))
            {
                namespaceUri = ReadContextPrefix(definition);
                return namespaceUri.Length != 0;
            }
            namespaceUri = ReadImplicitContextPrefix(prefix);
            return namespaceUri.Length != 0;
        }

        /// <summary>
        /// Looks up a term in the carrying object's original active context.
        /// A present null definition is returned rather than replaced by a fallback.
        /// </summary>
        /// <param name="term">The context term.</param>
        /// <param name="definition">The JSON element.</param>
        /// <param name="carryingNode">The carrying node.</param>
        public bool TryGetContextTerm(
            string term,
            out JsonElement definition,
            JsonElement carryingNode = default)
        {
            _ = term ?? throw new ArgumentNullException(nameof(term));
            m_contextScopes ??= CreateContextScopes();
            if (carryingNode.ValueKind == JsonValueKind.Undefined)
            {
                carryingNode = RootElement;
            }
            if (m_contextScopes.TryGetValue(carryingNode, out ContextScope? scope))
            {
                return TryFindContextTerm(scope, term, out definition);
            }
            definition = default;
            return false;
        }

        /// <summary>
        /// Gets the ordered context entries that apply to a node.
        /// </summary>
        /// <param name="carryingNode">The carrying node.</param>
        internal ArrayOf<JsonElement> GetContextSequence(JsonElement carryingNode)
        {
            m_contextScopes ??= CreateContextScopes();
            if (!m_contextScopes.TryGetValue(carryingNode, out ContextScope? scope))
            {
                throw new ArgumentException(
                    "The context owner must be an original semantic object.", nameof(carryingNode));
            }
            var contexts = new List<JsonElement>();
            for (; scope is not null; scope = scope.Parent)
            {
                contexts.Add(scope.Context);
            }
            contexts.Reverse();
            return contexts.ToArrayOf();
        }

        /// <summary>
        /// Gets the context binding scope that applies to a node.
        /// </summary>
        /// <param name="carryingNode">The carrying node.</param>
        internal ContextBindingScope? GetContextBindings(JsonElement carryingNode)
        {
            m_contextScopes ??= CreateContextScopes();
            if (m_contextScopes.TryGetValue(carryingNode, out ContextScope? scope))
            {
                return scope?.Bindings;
            }
            throw new ArgumentException(
                "The context owner must be an original semantic object.", nameof(carryingNode));
        }

        /// <summary>
        /// Gets the ordered context entries of a binding scope and its parents.
        /// </summary>
        /// <param name="scope">The context binding scope.</param>
        internal static ArrayOf<JsonElement> GetContextSequence(ContextBindingScope? scope)
        {
            var contexts = new List<JsonElement>();
            for (; scope is not null; scope = scope.Parent)
            {
                contexts.Add(scope.Context);
            }
            contexts.Reverse();
            return contexts.ToArrayOf();
        }

        /// <summary>
        /// Attempts to find the known definition of a context term for a node.
        /// </summary>
        /// <param name="term">The context term.</param>
        /// <param name="definition">The JSON element.</param>
        /// <param name="uncertain">The uncertain flag supplied by the caller.</param>
        /// <param name="carryingNode">The carrying node.</param>
        internal bool TryGetKnownContextTerm(
            string term, out JsonElement definition, out bool uncertain, JsonElement carryingNode)
        {
            m_contextScopes ??= CreateContextScopes();
            if (m_contextScopes.TryGetValue(carryingNode, out ContextScope? scope))
            {
                return TryFindKnownContextTerm(scope, term, out definition, out uncertain);
            }
            definition = default;
            uncertain = false;
            return false;
        }

        /// <summary>
        /// Attempts to find the known definition of a context term in a binding scope.
        /// </summary>
        /// <param name="scope">The context binding scope.</param>
        /// <param name="term">The context term.</param>
        /// <param name="definition">The JSON element.</param>
        /// <param name="uncertain">The uncertain flag supplied by the caller.</param>
        /// <param name="definedAt">The defined at.</param>
        internal static bool TryGetKnownContextTerm(
            ContextBindingScope? scope, string term, out JsonElement definition, out bool uncertain,
            out ContextBindingScope? definedAt)
        {
            ContextTermState state = FindKnownContextTerm(scope, term, out definition, out definedAt);
            uncertain = state == ContextTermState.Unknown;
            return state == ContextTermState.Defined;
        }

        /// <summary>
        /// Attempts to find the known namespace of a context prefix in a binding scope.
        /// </summary>
        /// <param name="scope">The context binding scope.</param>
        /// <param name="prefix">The context prefix.</param>
        /// <param name="namespaceUri">The namespace URI.</param>
        /// <param name="uncertain">The uncertain flag supplied by the caller.</param>
        /// <param name="definedAt">The defined at.</param>
        internal static bool TryGetKnownContextPrefix(
            ContextBindingScope? scope, string prefix, out string namespaceUri, out bool uncertain,
            out ContextBindingScope? definedAt)
        {
            ContextTermState state = FindKnownContextTerm(scope, prefix, out JsonElement definition, out definedAt);
            uncertain = state == ContextTermState.Unknown;
            namespaceUri = state switch
            {
                ContextTermState.Defined => ReadContextPrefix(definition),
                ContextTermState.Absent => ReadImplicitContextPrefix(prefix),
                _ => string.Empty
            };
            return namespaceUri.Length != 0;
        }

        /// <summary>
        /// Determines whether a context term is defined as an index map for a node.
        /// </summary>
        /// <param name="term">The context term.</param>
        /// <param name="carryingNode">The carrying node.</param>
        internal bool IsContextIndexMap(string term, JsonElement carryingNode)
        {
            return IsStandardIndexMap(term) ||
                (TryGetContextTerm(term, out JsonElement definition, carryingNode) &&
                    definition.ValueKind == JsonValueKind.Object &&
                    definition.TryGetProperty("@container", out JsonElement container) &&
                    IsIndexContainer(container));
        }

        private static bool IsStandardIndexMap(string term)
        {
            return s_tdScopedTerms.TryGetProperty(term, out JsonElement definition) &&
                definition.TryGetProperty("@container", out JsonElement container) &&
                IsIndexContainer(container);
        }

        private static bool TryFindContextTerm(
            ContextScope? scope, string term, out JsonElement definition)
        {
            for (; scope is not null; scope = scope.Parent)
            {
                if (TryReadContextTerm(scope.Context, term, out definition))
                {
                    return true;
                }
            }
            definition = default;
            return false;
        }

        private static bool TryFindKnownContextTerm(
            ContextScope? scope, string term, out JsonElement definition, out bool uncertain)
        {
            return TryGetKnownContextTerm(scope?.Bindings, term, out definition, out uncertain, out _);
        }

        private static ContextTermState FindKnownContextTerm(
            ContextBindingScope? scope, string term, out JsonElement definition, out ContextBindingScope? definedAt)
        {
            for (; scope is not null; scope = scope.Parent)
            {
                if (!scope.IsKnown)
                {
                    definition = default;
                    definedAt = null;
                    return ContextTermState.Unknown;
                }
                ContextTermState state = ReadKnownContextTerm(scope.Context, term, out definition);
                if (state != ContextTermState.Absent)
                {
                    definedAt = state == ContextTermState.Defined ? scope : null;
                    return state;
                }
            }
            definition = default;
            definedAt = null;
            return ContextTermState.Absent;
        }

        private static ContextBindingScope? CreateContextBindings(
            JsonElement context, ContextBindingScope? parent, bool isKnown)
        {
            if (isKnown && context.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in context.EnumerateArray())
                {
                    parent = CreateContextBindings(entry, parent, isKnown);
                }
                return parent;
            }
            return new ContextBindingScope(context, parent, isKnown);
        }

        private static ContextTermState ReadKnownContextTerm(
            JsonElement context, string term, out JsonElement definition)
        {
            definition = default;
            if (context.ValueKind == JsonValueKind.Array)
            {
                for (int index = context.GetArrayLength() - 1; index >= 0; index--)
                {
                    ContextTermState state = ReadKnownContextTerm(context[index], term, out definition);
                    if (state != ContextTermState.Absent)
                    {
                        return state;
                    }
                }
                return ContextTermState.Absent;
            }
            if (context.ValueKind == JsonValueKind.Null)
            {
                return ContextTermState.Reset;
            }
            if (TryReadContextTerm(context, term, out definition))
            {
                return ContextTermState.Defined;
            }
            if ((context.ValueKind == JsonValueKind.String &&
                context.GetString() is not (WotVocabulary.WotContext or WotVocabulary.CommonContext or
                    WotVocabulary.BindingContext)) ||
                (context.ValueKind == JsonValueKind.Object && context.TryGetProperty("@import", out _)))
            {
                return ContextTermState.Unknown;
            }
            return ContextTermState.Absent;
        }

        /// <summary>
        /// Attempts to find the namespace that a context declares for a prefix.
        /// </summary>
        /// <param name="context">The JSON element.</param>
        /// <param name="prefix">The context prefix.</param>
        /// <param name="namespaceUri">The namespace URI.</param>
        internal static bool TryGetContextPrefix(
            JsonElement context,
            string prefix,
            out string namespaceUri)
        {
            namespaceUri = TryReadContextTerm(context, prefix, out JsonElement definition)
                ? ReadContextPrefix(definition)
                : string.Empty;
            return namespaceUri.Length != 0;
        }

        /// <summary>
        /// Gets the carrying object's active contexts in outermost-first order.
        /// Relative base declarations compose in this order rather than replacing one another.
        /// </summary>
        /// <param name="carryingNode">The carrying node.</param>
        public ArrayOf<JsonElement> GetActiveContexts(JsonElement carryingNode = default)
        {
            m_contextScopes ??= CreateContextScopes();
            if (carryingNode.ValueKind == JsonValueKind.Undefined)
            {
                carryingNode = RootElement;
            }
            var contexts = new List<JsonElement>();
            if (m_contextScopes.TryGetValue(carryingNode, out ContextScope? scope))
            {
                for (; scope is not null; scope = scope.Parent)
                {
                    contexts.Add(scope.Context);
                }
            }
            contexts.Reverse();
            return contexts.ToArrayOf();
        }

        /// <summary>
        /// Attempts to find the definition that a context declares for a term.
        /// </summary>
        /// <param name="context">The JSON element.</param>
        /// <param name="term">The context term.</param>
        /// <param name="definition">The JSON element.</param>
        internal static bool TryGetLocalContextTerm(JsonElement context, string term, out JsonElement definition)
        {
            return TryReadContextTerm(context, term, out definition);
        }

        private static string ReadContextPrefix(JsonElement definition)
        {
            if (definition.ValueKind == JsonValueKind.String)
            {
                return definition.GetString()!;
            }
            if (definition.ValueKind == JsonValueKind.Object &&
                (!definition.TryGetProperty("@prefix", out JsonElement flag) ||
                    flag.ValueKind == JsonValueKind.True) &&
                definition.TryGetProperty("@id", out JsonElement identity) &&
                identity.ValueKind == JsonValueKind.String)
            {
                return identity.GetString()!;
            }
            return string.Empty;
        }

        private static string ReadImplicitContextPrefix(string prefix)
        {
            return prefix switch
            {
                "ua" => WotVocabulary.OpcUaNamespace,
                "uav" => WotVocabulary.VocabularyNamespace,
                "wot" => WotVocabulary.CommonNamespace,
                _ => string.Empty
            };
        }

        private static bool TryReadContextTerm(
            JsonElement context,
            string term,
            out JsonElement definition)
        {
            if (context.ValueKind == JsonValueKind.String &&
                context.GetString() is WotVocabulary.WotContext or WotVocabulary.CommonContext &&
                s_tdScopedTerms.TryGetProperty(term, out definition))
            {
                return true;
            }
            if (context.ValueKind == JsonValueKind.String &&
                context.GetString() == WotVocabulary.BindingContext &&
                term == WotNodeSetConverter.EngineeringUnitsTerm)
            {
                definition = s_unitScopedTerm;
                return true;
            }
            if (context.ValueKind == JsonValueKind.Null)
            {
                definition = context;
                return true;
            }
            if (context.ValueKind == JsonValueKind.Object &&
                context.TryGetProperty(term, out definition))
            {
                return true;
            }
            if (context.ValueKind == JsonValueKind.Array)
            {
                for (int index = context.GetArrayLength() - 1; index >= 0; index--)
                {
                    if (TryReadContextTerm(context[index], term, out definition))
                    {
                        return true;
                    }
                }
            }
            definition = default;
            return false;
        }

        private Dictionary<JsonElement, ContextScope?> CreateContextScopes()
        {
            var scopes = new Dictionary<JsonElement, ContextScope?>(ElementComparer);
            AddContextScopes(RootElement, null, scopes);
            return scopes;
        }

        /// <summary>
        /// Records the affordances that are carried only as structural support.
        /// </summary>
        /// <param name="supportOnly">The support-only affordances by kind and name.</param>
        internal void MarkSupportOnly(IEnumerable<(WotAffordanceKind Kind, string Name)> supportOnly)
        {
            foreach ((WotAffordanceKind kind, string name) in supportOnly)
            {
                (m_supportOnly ??= []).Add((kind, name));
            }
        }

        /// <summary>
        /// Records the admitted immediate sources without serializing them as published provenance.
        /// </summary>
        internal void CaptureProjectionSelections(
            ImmutableDictionary<(WotAffordanceKind Kind, string Name), (string Href, string Name)> selections)
        {
            m_projectionSelections = selections;
        }

        /// <summary>
        /// Gets the admitted immediate source for a resolved affordance, if one was selected.
        /// </summary>
        internal bool TryGetProjectionSelection(
            WotAffordanceKind kind,
            string name,
            out (string Href, string Name) source)
        {
            if (m_projectionSelections is not null)
            {
                return m_projectionSelections.TryGetValue((kind, name), out source);
            }
            source = default;
            return false;
        }

        /// <summary>
        /// Retains original source Object facts captured by projection resolution, not by serialized annotations.
        /// </summary>
        internal void CaptureSourceCallReceivers(
            IEnumerable<(string Name, string Receiver, string Endpoint)> receivers)
        {
            if (!RootElement.TryGetProperty("actions", out JsonElement actions) ||
                actions.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            foreach ((string name, string receiver, string endpoint) in receivers)
            {
                if (actions.TryGetProperty(name, out JsonElement action))
                {
                    m_sourceCallReceivers[action] = (receiver, endpoint);
                }
            }
        }

        /// <summary>
        /// Retains original action ownership declarations captured by resolution, not serialized locators.
        /// </summary>
        internal void CaptureSourceCallComponentOf(IEnumerable<(string Name, string Json)> declarations)
        {
            if (!RootElement.TryGetProperty("actions", out JsonElement actions) ||
                actions.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            foreach ((string name, string json) in declarations)
            {
                if (actions.TryGetProperty(name, out JsonElement action))
                {
                    m_sourceCallComponentOf[action] = json;
                }
            }
        }

        /// <summary>
        /// Reads an original action ownership declaration from this live resolution result.
        /// </summary>
        internal bool TryGetSourceCallComponentOf(JsonElement action, out string json)
        {
            if (m_sourceCallComponentOf.TryGetValue(action, out string? captured))
            {
                json = captured;
                return true;
            }
            json = string.Empty;
            return false;
        }

        /// <summary>
        /// Reads trusted source Object facts for an action in this live resolver result.
        /// </summary>
        internal bool TryGetSourceCallReceiver(
            JsonElement action, out string receiver, out string endpoint)
        {
            if (m_sourceCallReceivers.TryGetValue(action, out (string Receiver, string Endpoint) captured))
            {
                (receiver, endpoint) = captured;
                return true;
            }
            receiver = string.Empty;
            endpoint = string.Empty;
            return false;
        }

        /// <summary>
        /// Determines whether the element belongs to this document.
        /// </summary>
        /// <param name="element">The JSON element.</param>
        internal bool Owns(JsonElement element)
        {
            m_contextScopes ??= CreateContextScopes();
            return m_contextScopes.ContainsKey(element);
        }

        /// <summary>
        /// Attempts to get the payload schema recorded for an affordance.
        /// </summary>
        /// <param name="kind">The WoT affordance kind.</param>
        /// <param name="affordance">The JSON element.</param>
        /// <param name="schema">The WoT payload schema.</param>
        internal bool TryGetPayloadSchema(
            WotAffordanceKind kind,
            JsonElement affordance,
            [NotNullWhen(true)] out WotPayloadSchema? schema)
        {
            return m_payloadSchemas.TryGetValue((kind, affordance), out schema);
        }

        /// <summary>
        /// Records the payload schema of an affordance.
        /// </summary>
        /// <param name="kind">The WoT affordance kind.</param>
        /// <param name="affordance">The JSON element.</param>
        /// <param name="schema">The WoT payload schema.</param>
        internal void SetPayloadSchema(WotAffordanceKind kind, JsonElement affordance, WotPayloadSchema schema)
        {
            m_payloadSchemas[(kind, affordance)] = schema;
        }

        private static void AddContextScopes(
            JsonElement element,
            ContextScope? scope,
            Dictionary<JsonElement, ContextScope?> scopes,
            bool indexMap = false)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (!indexMap && element.TryGetProperty("@context", out JsonElement context))
                {
                    scope = new ContextScope(context, scope);
                }
                scopes[element] = scope;
                foreach (JsonProperty member in element.EnumerateObject())
                {
                    if (indexMap)
                    {
                        AddContextScopes(member.Value, scope, scopes);
                        continue;
                    }
                    if (!IsSemanticBoundary(member.Name))
                    {
                        ContextScope? childScope = scope;
                        bool childIndexMap = IsStandardIndexMap(member.Name);
                        if (TryFindContextTerm(scope, member.Name, out JsonElement definition) &&
                            definition.ValueKind == JsonValueKind.Object)
                        {
                            if (definition.TryGetProperty("@context", out JsonElement propertyContext))
                            {
                                bool known = TryFindKnownContextTerm(scope, member.Name, out _, out _);
                                childScope = new ContextScope(propertyContext, scope, known);
                            }
                            if (definition.TryGetProperty("@container", out JsonElement container))
                            {
                                childIndexMap |= IsIndexContainer(container);
                            }
                        }
                        AddContextScopes(member.Value, childScope, scopes, childIndexMap);
                    }
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    AddContextScopes(item, scope, scopes);
                }
            }
        }

        private static bool IsIndexContainer(JsonElement container)
        {
            if (container.ValueKind == JsonValueKind.String)
            {
                return container.GetString() is "@index" or "@id" or "@type" or "@language";
            }
            if (container.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement member in container.EnumerateArray())
                {
                    if (IsIndexContainer(member))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static JsonElement CreateTdScopedTerms()
        {
            // TD 1.1 resets these terms inside its DataSchema scopes, after any enclosing override.
            JsonNode schema = JsonNode.Parse(
                """
                {
                  "@vocab": "https://www.w3.org/2019/wot/json-schema#",
                  "td": "https://www.w3.org/2019/wot/td#",
                  "jsonschema": "https://www.w3.org/2019/wot/json-schema#",
                  "wotsec": "https://www.w3.org/2019/wot/security#",
                  "hctl": "https://www.w3.org/2019/wot/hypermedia#",
                  "dct": "http://purl.org/dc/terms/",
                  "schema": "http://schema.org/",
                  "rdf": "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
                  "title": {"@id": "https://www.w3.org/2019/wot/td#title", "@language": "en"},
                  "description": {"@id": "https://www.w3.org/2019/wot/td#description", "@language": "en"},
                  "titles": {"@container": "@language"},
                  "descriptions": {"@container": "@language"},
                  "properties": {"@container": "@index"}
                }
                """)!;
            var terms = new JsonObject
            {
                ["@vocab"] = "https://www.w3.org/2019/wot/td#",
                ["td"] = "https://www.w3.org/2019/wot/td#",
                ["jsonschema"] = "https://www.w3.org/2019/wot/json-schema#",
                ["wotsec"] = "https://www.w3.org/2019/wot/security#",
                ["hctl"] = "https://www.w3.org/2019/wot/hypermedia#",
                ["rdfs"] = "http://www.w3.org/2000/01/rdf-schema#",
                ["xsd"] = "http://www.w3.org/2001/XMLSchema#",
                ["dct"] = "http://purl.org/dc/terms/",
                ["htv"] = "http://www.w3.org/2011/http#",
                ["tm"] = "https://www.w3.org/2019/wot/tm#",
                ["title"] = schema["title"]!.DeepClone(),
                ["description"] = schema["description"]!.DeepClone()
            };
            foreach (string name in new[]
            {
                "properties", "input", "output", "data", "dataResponse", "subscription", "cancellation"
            })
            {
                var definition = new JsonObject { ["@context"] = schema.DeepClone() };
                if (name == "properties")
                {
                    definition["@container"] = "@index";
                }
                terms[name] = definition;
            }
            foreach (string name in new[]
            {
                "actions", "events", "schemaDefinitions", "uriVariables", "securityDefinitions"
            })
            {
                terms[name] = new JsonObject { ["@container"] = "@index" };
            }
            terms["forms"] = JsonNode.Parse(
                """
                {
                  "@context": {
                    "@vocab": "https://www.w3.org/2019/wot/hypermedia#",
                    "td": "https://www.w3.org/2019/wot/td#",
                    "jsonschema": "https://www.w3.org/2019/wot/json-schema#",
                    "wotsec": "https://www.w3.org/2019/wot/security#",
                    "hctl": "https://www.w3.org/2019/wot/hypermedia#",
                    "rdf": "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
                    "rdfs": "http://www.w3.org/2000/01/rdf-schema#",
                    "xsd": "http://www.w3.org/2001/XMLSchema#"
                  }
                }
                """);
            terms["securityDefinitions"]!["@context"] = JsonNode.Parse(
                """
                {
                  "@vocab": "https://www.w3.org/2019/wot/security#",
                  "td": "https://www.w3.org/2019/wot/td#",
                  "jsonschema": "https://www.w3.org/2019/wot/json-schema#",
                  "wotsec": "https://www.w3.org/2019/wot/security#",
                  "hctl": "https://www.w3.org/2019/wot/hypermedia#",
                  "dct": "http://purl.org/dc/terms/",
                  "rdf": "http://www.w3.org/1999/02/22-rdf-syntax-ns#"
                }
                """);
            using var document = JsonDocument.Parse(terms.ToJsonString());
            return document.RootElement.Clone();
        }

        private static JsonElement CreateUnitScopedTerm()
        {
            using var document = JsonDocument.Parse(
                """
                {
                  "@context": {
                    "displayName": "uav:unitDisplayName",
                    "description": "uav:unitDescription",
                    "displayNames": {"@container": "@language"},
                    "descriptions": {"@container": "@language"}
                  }
                }
                """);
            return document.RootElement.Clone();
        }

        internal static bool IsSemanticBoundary(string name)
        {
            if (name is "@context" or "uav:nodes" or "uav:nodeSet")
            {
                return true;
            }
            foreach (string opaque in WotBindingConformance.OpaqueMembers)
            {
                if (string.Equals(name, opaque, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        internal IEnumerable<JsonElement> EnumerateLinks()
        {
            return EnumerateLinks(RootElement);
        }

        private static IEnumerable<JsonElement> EnumerateLinks(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty member in element.EnumerateObject())
                {
                    if (IsSemanticBoundary(member.Name))
                    {
                        continue;
                    }
                    if (member.Name == "links" && member.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement link in member.Value.EnumerateArray())
                        {
                            if (link.ValueKind == JsonValueKind.Object)
                            {
                                yield return link;
                            }
                        }
                    }
                    else
                    {
                        foreach (JsonElement link in EnumerateLinks(member.Value))
                        {
                            yield return link;
                        }
                    }
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    foreach (JsonElement link in EnumerateLinks(item))
                    {
                        yield return link;
                    }
                }
            }
        }

        /// <summary>
        /// Gets the <c>properties</c> affordance map (name to schema).
        /// </summary>
        public IReadOnlyDictionary<string, JsonElement> Properties
        {
            get
            {
                m_properties ??= ReadObjectMap("properties");
                return m_properties;
            }
        }

        /// <summary>
        /// Gets the <c>actions</c> affordance map (name to affordance).
        /// </summary>
        public IReadOnlyDictionary<string, JsonElement> Actions
        {
            get
            {
                m_actions ??= ReadObjectMap("actions");
                return m_actions;
            }
        }

        /// <summary>
        /// Gets the <c>events</c> affordance map (name to affordance).
        /// </summary>
        public IReadOnlyDictionary<string, JsonElement> Events
        {
            get
            {
                m_events ??= ReadObjectMap("events");
                return m_events;
            }
        }

        /// <summary>
        /// Gets the <c>securityDefinitions</c> map, if present.
        /// </summary>
        public IReadOnlyDictionary<string, JsonElement> SecurityDefinitions
        {
            get
            {
                m_securityDefinitions ??= ReadObjectMap("securityDefinitions");
                return m_securityDefinitions;
            }
        }

        /// <summary>
        /// Gets the <c>schemaDefinitions</c> map, if present.
        /// </summary>
        public IReadOnlyDictionary<string, JsonElement> SchemaDefinitions
        {
            get
            {
                m_schemaDefinitions ??= ReadObjectMap("schemaDefinitions");
                return m_schemaDefinitions;
            }
        }

        /// <summary>
        /// Gets the top-level <c>links</c> array elements.
        /// </summary>
        public IReadOnlyList<JsonElement> Links
        {
            get
            {
                m_links ??= ReadArray(RootElement, "links");
                return m_links;
            }
        }

        /// <summary>
        /// Gets the top-level <c>forms</c> array elements.
        /// </summary>
        public IReadOnlyList<JsonElement> Forms
        {
            get
            {
                m_forms ??= ReadArray(RootElement, "forms");
                return m_forms;
            }
        }

        /// <summary>
        /// Determines whether an affordance of this document only exists as structural support for
        /// another affordance of the same document.
        /// </summary>
        /// <remarks>
        /// A resolved projection carries the affordances that a selected affordance depends on, for
        /// example the unit property named by <c>uav:unitProperty</c>, so the resolved document
        /// stays self-contained. Such a dependency was not selected by the projection itself.
        /// An affordance that the projection selects explicitly is never support-only, even when
        /// another selected affordance also depends on it. The state is not part of the JSON
        /// document, is set only by the projection resolver and is always <c>false</c> for
        /// documents that were not produced by one.
        /// </remarks>
        /// <param name="kind">The WoT affordance kind.</param>
        /// <param name="name">The affordance name within its kind.</param>
        /// <returns><c>true</c> when the affordance is carried only as a dependency.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is <c>null</c>.</exception>
        public bool IsSupportOnly(WotAffordanceKind kind, string name)
        {
            if (name is null)
            {
                throw new ArgumentNullException(nameof(name));
            }
            return m_supportOnly != null && m_supportOnly.Contains((kind, name));
        }

        /// <summary>
        /// Attempts to get the <c>uav:nodeSet</c> preservation envelope.
        /// </summary>
        /// <param name="envelope">The envelope element on success.</param>
        /// <returns><c>true</c> when the envelope is present as an object.</returns>
        public bool TryGetEnvelope(out JsonElement envelope)
        {
            return TryGetUav("nodeSet", out envelope) &&
                envelope.ValueKind == JsonValueKind.Object;
        }

        /// <summary>
        /// Attempts to get the native <c>uav:nodes</c> projection.
        /// </summary>
        /// <param name="projection">The projection element on success.</param>
        /// <returns><c>true</c> when the projection is present as an object.</returns>
        public bool TryGetNativeProjection(out JsonElement projection)
        {
            return TryGetUav("nodes", out projection) &&
                projection.ValueKind == JsonValueKind.Object;
        }

        /// <summary>
        /// Attempts to get a <c>uav:</c>-prefixed member of the document root.
        /// </summary>
        /// <param name="localName">The local term name without the prefix.</param>
        /// <param name="value">The member value on success.</param>
        /// <returns><c>true</c> when the member is present.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="localName"/> is <c>null</c>.</exception>
        public bool TryGetUav(string localName, out JsonElement value)
        {
            if (localName is null)
            {
                throw new ArgumentNullException(nameof(localName));
            }
            return TryGetRootProperty(UavPrefix + localName, out value);
        }

        /// <summary>
        /// Evaluates an RFC 6901 JSON Pointer against the document root.
        /// </summary>
        /// <param name="pointer">The JSON Pointer (empty string addresses the root).</param>
        /// <param name="value">The addressed element on success.</param>
        /// <returns><c>true</c> when the pointer resolves.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="pointer"/> is <c>null</c>.</exception>
        public bool TryEvaluatePointer(string pointer, out JsonElement value)
        {
            if (pointer is null)
            {
                throw new ArgumentNullException(nameof(pointer));
            }
            return TryEvaluatePointer(RootElement, pointer, out value);
        }

        /// <summary>
        /// Evaluates an RFC 6901 JSON Pointer against a given element.
        /// </summary>
        /// <param name="root">The element to evaluate the pointer against.</param>
        /// <param name="pointer">The JSON Pointer (empty string addresses <paramref name="root"/>).</param>
        /// <param name="value">The addressed element on success.</param>
        /// <returns><c>true</c> when the pointer resolves.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="pointer"/> is <c>null</c>.</exception>
        public static bool TryEvaluatePointer(JsonElement root, string pointer, out JsonElement value)
        {
            if (pointer is null)
            {
                throw new ArgumentNullException(nameof(pointer));
            }

            value = root;
            if (pointer.Length == 0)
            {
                return true;
            }
            if (pointer[0] != '/')
            {
                value = default;
                return false;
            }

            JsonElement current = root;
            int index = 1;
            while (index <= pointer.Length)
            {
                int next = pointer.IndexOf('/', index, StringComparison.Ordinal);
                if (next < 0)
                {
                    next = pointer.Length;
                }
                string token = UnescapePointerToken(pointer[index..next]);
                index = next + 1;

                switch (current.ValueKind)
                {
                    case JsonValueKind.Object:
                        if (!current.TryGetProperty(token, out current))
                        {
                            value = default;
                            return false;
                        }
                        break;
                    case JsonValueKind.Array:
                        if (!TryGetArrayElement(current, token, out current))
                        {
                            value = default;
                            return false;
                        }
                        break;
                    default:
                        value = default;
                        return false;
                }
            }

            value = current;
            return true;
        }

        /// <summary>
        /// Parses a UTF-8 WoT document while preserving its original bytes.
        /// </summary>
        /// <remarks>
        /// A single leading UTF-8 byte-order mark is retained and counts toward the byte limit,
        /// but is not part of the parsed JSON value.
        /// </remarks>
        /// <param name="utf8Json">The UTF-8 encoded document.</param>
        /// <param name="options">Resource limits; defaults are used when omitted.</param>
        /// <returns>The parsed, byte-preserving document.</returns>
        /// <exception cref="FormatException">Thrown when the document exceeds the configured byte limit.</exception>
        /// <exception cref="JsonException">
        /// Thrown when the document is not JSON, or holds a string that is not
        /// valid Unicode (invalid UTF-8 or an escaped lone surrogate).
        /// </exception>
        public static WotDocument Parse(
            ReadOnlyMemory<byte> utf8Json,
            WotNodeSetConverterOptions? options = null)
        {
            options ??= new WotNodeSetConverterOptions();
            options.Validate();
            if (utf8Json.Length > options.MaxJsonDocumentSize)
            {
                throw new FormatException(
                    $"WoT document exceeds the configured {options.MaxJsonDocumentSize} byte limit.");
            }

            return FromOwnedBytes(utf8Json.ToArray(), options);
        }

        /// <summary>
        /// Writes the original UTF-8 document bytes to <paramref name="stream"/>.
        /// </summary>
        /// <param name="stream">The destination stream.</param>
        /// <exception cref="ArgumentNullException"><paramref name="stream"/> is <c>null</c>.</exception>
        public void Write(Stream stream)
        {
            if (stream is null)
            {
                throw new ArgumentNullException(nameof(stream));
            }
            stream.Write(m_utf8Json, 0, m_utf8Json.Length);
        }

        /// <summary>
        /// Writes the RFC 8785 (JCS) canonical serialization of the document to
        /// <paramref name="stream"/>: object members ordered by the UTF-16 code
        /// units of their names, minimal string escaping, and numbers in the
        /// ECMAScript form of their IEEE-754 double value. Two documents that
        /// are the same JSON <em>value</em> produce byte-identical output.
        /// Unlike <see cref="Write(Stream)"/> this does not preserve the
        /// original byte layout, and it is not the form anything is digested
        /// in: the residue digest of WoT Binding Section 10.2 is taken over the
        /// retained bytes exactly, and the opaque-object bound of Section 6.6
        /// is measured over the compact received form of Annex G.4.
        /// </summary>
        /// <param name="stream">The destination stream.</param>
        /// <exception cref="FormatException">
        /// Thrown when the document holds a number outside the interoperable
        /// domain of RFC 8259 Section 6, which RFC 8785 cannot canonicalize
        /// without changing the value.
        /// </exception>
        /// <exception cref="ArgumentNullException"><paramref name="stream"/> is <c>null</c>.</exception>
        public void WriteCanonical(Stream stream)
        {
            if (stream is null)
            {
                throw new ArgumentNullException(nameof(stream));
            }
            byte[] canonical = ToCanonicalUtf8();
            stream.Write(canonical, 0, canonical.Length);
        }

        /// <summary>
        /// Returns the RFC 8785 (JCS) canonical serialization of the document.
        /// </summary>
        /// <returns>The canonical UTF-8 bytes.</returns>
        /// <exception cref="FormatException">
        /// Thrown when the document holds a number outside the interoperable
        /// domain of RFC 8259 Section 6.
        /// </exception>
        public byte[] ToCanonicalUtf8()
        {
            if (!WotJsonCanonicalizer.TryGetUtf8(
                RootElement, out byte[] canonical, out string error))
            {
                throw new FormatException(error);
            }
            return canonical;
        }

        /// <summary>
        /// Measures a JSON value in the compact received form of WoT Binding
        /// Annex G.4, which is the form the opaque-object size bound of
        /// Section 6.6 is stated in.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The measured form is the received text of the value with every
        /// <em>insignificant</em> whitespace character removed - one of
        /// U+0009, U+000A, U+000D and U+0020 lying outside a JSON string
        /// literal - and nothing else changed: member order is the received
        /// order, numbers keep the lexical form they were written in, and
        /// strings keep the escapes they were written with. Annex G.4 states it
        /// that way on purpose. A canonical re-serialization would oblige a
        /// consumer to produce the reordered, re-escaped, number-normalized
        /// value that the preservation rule of Section 6.6 forbids it to
        /// produce, and an "almost-JCS" measurement - compact separators but a
        /// language's own <c>double</c> formatting - is what two
        /// implementations disagree about in practice.
        /// </para>
        /// <para>
        /// Whitespace removal outside string literals is decidable by a scanner
        /// with one bit of state, so two implementations that received the same
        /// bytes measure the same number.
        /// </para>
        /// </remarks>
        /// <param name="element">The value to measure.</param>
        /// <returns>The compact received size in octets.</returns>
        internal static long MeasureCompactUtf8(JsonElement element)
        {
            string text = element.GetRawText();
            long octets = 0;
            bool inString = false;
            bool escaped = false;
            for (int ii = 0; ii < text.Length; ii++)
            {
                char unit = text[ii];
                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (unit == '\\')
                    {
                        escaped = true;
                    }
                    else if (unit == '"')
                    {
                        inString = false;
                    }
                }
                else if (unit == '"')
                {
                    inString = true;
                }
                else if (unit is '\t' or '\n' or '\r' or ' ')
                {
                    continue;
                }
                if (char.IsHighSurrogate(unit) &&
                    ii + 1 < text.Length &&
                    char.IsLowSurrogate(text[ii + 1]))
                {
                    // One supplementary scalar is four UTF-8 octets, and its
                    // low surrogate is part of the same scalar rather than a
                    // character of its own.
                    octets += 4;
                    ii++;
                    continue;
                }
                octets += unit < 0x80 ? 1 : unit < 0x800 ? 2 : 3;
            }
            return octets;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_document.Dispose();
        }

        /// <summary>
        /// Creates a document that takes ownership of the UTF-8 JSON bytes.
        /// </summary>
        /// <param name="utf8Json">The utf 8 JSON.</param>
        /// <param name="options">The WoT node set converter options.</param>
        internal static WotDocument FromOwnedBytes(
            byte[] utf8Json,
            WotNodeSetConverterOptions options)
        {
            ReadOnlyMemory<byte> json = utf8Json;
            ReadOnlySpan<byte> preamble = [0xEF, 0xBB, 0xBF];
            if (json.Span.StartsWith(preamble))
            {
                json = json.Slice(3);
            }
            ThrowIfNotUnicode(utf8Json, options.MaxJsonDepth);
            var document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = options.MaxJsonDepth
                });
            return new WotDocument(utf8Json, document);
        }

        /// <summary>
        /// Rejects a document whose strings or member names cannot be read as
        /// UTF-16 text.
        /// </summary>
        /// <remarks>
        /// The JSON reader accepts invalid UTF-8 inside a string and an escaped
        /// lone surrogate (<c>"\ud800"</c>) because it only checks the syntax,
        /// and the first <see cref="JsonElement.GetString"/> or
        /// <see cref="JsonProperty.Name"/> on such a token then throws
        /// <see cref="InvalidOperationException"/> - an exception none of the
        /// converter or resolver entry points report as a diagnostic. Checking
        /// once here turns it into the <see cref="JsonException"/> a malformed
        /// document raises.
        /// </remarks>
        /// <param name="utf8Json">The UTF-8 encoded document.</param>
        /// <param name="maxDepth">The nesting limit of the parse that follows.</param>
        /// <exception cref="JsonException">Thrown when a string is not valid Unicode.</exception>
        internal static void ThrowIfNotUnicode(byte[] utf8Json, int maxDepth)
        {
            try
            {
                _ = s_strictUtf8.GetCharCount(utf8Json);
            }
            catch (ArgumentException ex)
            {
                throw new JsonException("The WoT document is not valid UTF-8.", ex);
            }

            // Only an escape can still produce a lone surrogate.
            ReadOnlySpan<byte> text = utf8Json;
            ReadOnlySpan<byte> preamble = [0xEF, 0xBB, 0xBF];
            if (text.StartsWith(preamble))
            {
                text = text.Slice(3);
            }
            if (text.IndexOf((byte)'\\') < 0)
            {
                return;
            }
            var reader = new Utf8JsonReader(
                text,
                new JsonReaderOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = maxDepth
                });
            while (reader.Read())
            {
                if (reader.TokenType is not JsonTokenType.String and not JsonTokenType.PropertyName ||
                    reader.ValueSpan.IndexOf((byte)'\\') < 0)
                {
                    continue;
                }
                try
                {
                    _ = reader.GetString();
                }
                catch (InvalidOperationException ex)
                {
                    throw new JsonException(
                        $"The WoT document holds a string that is not valid Unicode at byte {reader.TokenStartIndex}.",
                        ex);
                }
            }
        }

        private static bool TryGetArrayElement(JsonElement array, string token, out JsonElement value)
        {
            value = default;
            if (token.Length == 0 ||
                (token.Length > 1 && token[0] == '0'))
            {
                return false;
            }
            if (!int.TryParse(
                token,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int arrayIndex))
            {
                return false;
            }
            if (arrayIndex < 0 || arrayIndex >= array.GetArrayLength())
            {
                return false;
            }
            value = array[arrayIndex];
            return true;
        }

        private static string UnescapePointerToken(string token)
        {
            int tilde = -1;
            for (int ii = 0; ii < token.Length; ii++)
            {
                if (token[ii] == '~')
                {
                    tilde = ii;
                    break;
                }
            }
            if (tilde < 0)
            {
                return token;
            }

            var builder = new StringBuilder(token.Length);
            builder.Append(token, 0, tilde);
            for (int ii = tilde; ii < token.Length; ii++)
            {
                char current = token[ii];
                if (current == '~' && ii + 1 < token.Length)
                {
                    char next = token[ii + 1];
                    if (next == '1')
                    {
                        builder.Append('/');
                        ii++;
                        continue;
                    }
                    if (next == '0')
                    {
                        builder.Append('~');
                        ii++;
                        continue;
                    }
                }
                builder.Append(current);
            }
            return builder.ToString();
        }

        private bool TryGetRootProperty(string name, out JsonElement value)
        {
            JsonElement root = RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty(name, out value))
            {
                return true;
            }
            value = default;
            return false;
        }

        private string? GetRootString(string name)
        {
            return TryGetRootProperty(name, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        /// <summary>
        /// Reads a property that holds one string or an array of strings.
        /// </summary>
        /// <param name="element">The JSON element.</param>
        /// <param name="name">The property name.</param>
        internal static List<string> ReadStringTokens(JsonElement element, string name)
        {
            var tokens = new List<string>();
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out JsonElement value))
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    string? token = value.GetString();
                    if (token is not null)
                    {
                        tokens.Add(token);
                    }
                }
                else if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? token = item.GetString();
                            if (token is not null)
                            {
                                tokens.Add(token);
                            }
                        }
                    }
                }
            }
            return tokens;
        }

        /// <summary>
        /// Gets the namespace-qualified identity segment allocated to a root declaration.
        /// Authored BrowseNames and explicit NodeIds are not rewritten.
        /// </summary>
        /// <param name="member">The JSON element.</param>
        /// <param name="modelUri">The model URI.</param>
        /// <param name="fallback">The WoT browse path element.</param>
        internal WotBrowsePathElement GetAllocatedMemberPathElement(
            JsonElement member,
            string modelUri,
            WotBrowsePathElement fallback)
        {
            MemberPathAllocation? allocation = m_memberPathAllocation;
            if (allocation is null || allocation.ModelUri != modelUri)
            {
                allocation = CreateMemberPathAllocation(modelUri);
                m_memberPathAllocation = allocation;
            }
            return allocation.Elements.TryGetValue(member, out WotBrowsePathElement allocated)
                ? allocated
                : fallback;
        }

        private MemberPathAllocation CreateMemberPathAllocation(string modelUri)
        {
            var elements = new Dictionary<JsonElement, WotBrowsePathElement>(ElementComparer);
            var namesByNamespace = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            AddMap(Properties);
            AddMap(Actions);
            AddMap(Events);
            foreach (JsonElement link in Links)
            {
                if (link.ValueKind == JsonValueKind.Object &&
                    link.TryGetProperty("uav:declaration", out JsonElement declaration) &&
                    declaration.ValueKind == JsonValueKind.Object)
                {
                    Add(declaration, "member");
                }
            }
            return new MemberPathAllocation(modelUri, elements);

            void AddMap(IReadOnlyDictionary<string, JsonElement> map)
            {
                foreach (KeyValuePair<string, JsonElement> member in map)
                {
                    Add(member.Value, member.Key);
                }
            }

            void Add(JsonElement member, string key)
            {
                WotBrowsePathElement element = member.ValueKind == JsonValueKind.Object &&
                    member.TryGetProperty("uav:browseName", out JsonElement browseName) &&
                    browseName.ValueKind == JsonValueKind.String &&
                    WotPortableIdentity.TryResolveQualifiedName(
                        browseName.GetString(), this, member, out WotBrowsePathElement qualified)
                    ? qualified
                    : new WotBrowsePathElement(modelUri, WotPortableIdentity.AffordanceName(member, key));
                string namespaceUri = string.IsNullOrEmpty(element.NamespaceUri)
                    ? WotVocabulary.OpcUaNamespace
                    : element.NamespaceUri!;
                if (!namesByNamespace.TryGetValue(namespaceUri, out HashSet<string>? names))
                {
                    names = new HashSet<string>(StringComparer.Ordinal);
                    namesByNamespace.Add(namespaceUri, names);
                }
                elements[member] = element with { Name = WotPortableIdentity.AllocateName(element.Name, names) };
            }
        }

        private Dictionary<string, JsonElement> ReadObjectMap(string name)
        {
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (TryGetRootProperty(name, out JsonElement value) &&
                value.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    map[property.Name] = property.Value;
                }
            }
            return map;
        }

        /// <summary>
        /// Reads a property that holds one value or an array of values.
        /// </summary>
        /// <param name="element">The JSON element.</param>
        /// <param name="name">The property name.</param>
        internal static List<JsonElement> ReadArray(JsonElement element, string name)
        {
            var items = new List<JsonElement>();
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out JsonElement value) &&
                value.ValueKind == JsonValueKind.Array)
            {
                items.AddRange(value.EnumerateArray());
            }
            return items;
        }

        /// <summary>
        /// Options for re-reading the text of a value that was already parsed
        /// under the configured <see cref="WotNodeSetConverterOptions.MaxJsonDepth"/>.
        /// That limit was applied then; the reader's default of 64 must not be
        /// applied a second time to a value that passed a larger configured one.
        /// </summary>
        internal static readonly JsonDocumentOptions ReparseOptions = new()
        {
            MaxDepth = int.MaxValue
        };

        private static readonly JsonElement s_tdScopedTerms = CreateTdScopedTerms();
        private static readonly JsonElement s_unitScopedTerm = CreateUnitScopedTerm();
        private static readonly UTF8Encoding s_strictUtf8 = new(false, true);
        private readonly byte[] m_utf8Json;
        private readonly JsonDocument m_document;

        /// <summary>
        /// Original source authority retained only for this live resolution result.
        /// </summary>
        private readonly Dictionary<JsonElement, (string Receiver, string Endpoint)> m_sourceCallReceivers = [];
        private readonly Dictionary<JsonElement, string> m_sourceCallComponentOf = [];

        private readonly Dictionary<(WotAffordanceKind Kind, JsonElement Affordance), WotPayloadSchema>
            m_payloadSchemas;

        private HashSet<(WotAffordanceKind Kind, string Name)>? m_supportOnly;

        private ImmutableDictionary<(WotAffordanceKind Kind, string Name), (string Href, string Name)>?
            m_projectionSelections;

        private IReadOnlyList<string>? m_typeTokens;
        private IReadOnlyDictionary<string, JsonElement>? m_properties;
        private IReadOnlyDictionary<string, JsonElement>? m_actions;
        private IReadOnlyDictionary<string, JsonElement>? m_events;
        private IReadOnlyDictionary<string, JsonElement>? m_securityDefinitions;
        private IReadOnlyDictionary<string, JsonElement>? m_schemaDefinitions;
        private IReadOnlyList<JsonElement>? m_links;
        private IReadOnlyList<JsonElement>? m_forms;
        private Dictionary<JsonElement, ContextScope?>? m_contextScopes;
        private MemberPathAllocation? m_memberPathAllocation;

        private sealed class PayloadSchemaKeyComparer(IEqualityComparer<JsonElement> elements)
            : IEqualityComparer<(WotAffordanceKind Kind, JsonElement Affordance)>
        {
            public bool Equals(
                (WotAffordanceKind Kind, JsonElement Affordance) x,
                (WotAffordanceKind Kind, JsonElement Affordance) y)
            {
                return x.Kind == y.Kind && elements.Equals(x.Affordance, y.Affordance);
            }

            public int GetHashCode((WotAffordanceKind Kind, JsonElement Affordance) key)
            {
                return HashCode.Combine((int)key.Kind, elements.GetHashCode(key.Affordance));
            }
        }

        private sealed class MemberPathAllocation(
            string modelUri,
            Dictionary<JsonElement, WotBrowsePathElement> elements)
        {
            /// <summary>
            /// Gets the model URI for <c>MemberPathAllocation</c>.
            /// </summary>
            public string ModelUri { get; } = modelUri;

            /// <summary>
            /// Gets the elements for <c>MemberPathAllocation</c>.
            /// </summary>
            public Dictionary<JsonElement, WotBrowsePathElement> Elements { get; } = elements;
        }

        private sealed class ContextScope(JsonElement context, ContextScope? parent, bool isKnown = true)
        {
            /// <summary>
            /// Gets the JSON element for <c>ContextScope</c>.
            /// </summary>
            public JsonElement Context { get; } = context;

            /// <summary>
            /// Gets the parent for <c>ContextScope</c>.
            /// </summary>
            public ContextScope? Parent { get; } = parent;

            /// <summary>
            /// Gets the bindings for <c>ContextScope</c>.
            /// </summary>
            public ContextBindingScope? Bindings { get; } = CreateContextBindings(context, parent?.Bindings, isKnown);
        }

        /// <summary>
        /// Holds the JSON-LD context binding state of one scope.
        /// </summary>
        /// <param name="context">The JSON element.</param>
        /// <param name="parent">The context binding scope.</param>
        /// <param name="isKnown">The known flag supplied by the caller.</param>
        internal sealed class ContextBindingScope(
            JsonElement context, ContextBindingScope? parent, bool isKnown)
        {
            /// <summary>
            /// Gets the JSON element for <c>ContextBindingScope</c>.
            /// </summary>
            public JsonElement Context { get; } = context;

            /// <summary>
            /// Gets the parent for <c>ContextBindingScope</c>.
            /// </summary>
            public ContextBindingScope? Parent { get; } = parent;

            /// <summary>
            /// Gets the is known for <c>ContextBindingScope</c>.
            /// </summary>
            public bool IsKnown { get; } = isKnown;
        }

        private enum ContextTermState
        {
            /// <summary>
            /// The absent value of <c>ContextTermState</c>.
            /// </summary>
            Absent,

            /// <summary>
            /// The defined value of <c>ContextTermState</c>.
            /// </summary>
            Defined,

            /// <summary>
            /// The reset value of <c>ContextTermState</c>.
            /// </summary>
            Reset,

            /// <summary>
            /// The unknown value of <c>ContextTermState</c>.
            /// </summary>
            Unknown
        }
    }
}
