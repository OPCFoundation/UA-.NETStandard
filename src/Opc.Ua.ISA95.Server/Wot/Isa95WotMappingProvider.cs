// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.ISA95.Server.Builders;
using Opc.Ua.ISA95.Wot;
using Opc.Ua.Wot;
using static Opc.Ua.ISA95.Wot.Isa95WotContext;

namespace Opc.Ua.ISA95.Server.Wot
{
    /// <summary>
    /// Looks up the offset-qualified start time of this exact current assignment in a
    /// local model snapshot. Return null for an absent entry, never a historical start.
    /// </summary>
    public delegate string? Isa95CurrentAssignmentStart(string equipmentIri, string assetIri);

    /// <summary>
    /// Maps TDs using the generated OPC 10030 Common model and a local WoT type resolver.
    /// No document or model is retrieved from the network.
    /// </summary>
    public sealed class Isa95WotMappingProvider : IIsa95WotMappingProvider
    {
        /// <summary>
        /// Supplies additional plant types, revisions whose scope is known but not implemented,
        /// and optionally restricts support to equipment hierarchy requests.
        /// </summary>
        public Isa95WotMappingProvider(
            IWotNodeResolver? resolver = null,
            ArrayOf<string> knownUnsupportedRevisions = default,
            bool hierarchyOnly = false,
            Isa95CurrentAssignmentStart? currentAssignmentStart = null)
        {
            m_resolver = resolver;
            m_knownUnsupported = knownUnsupportedRevisions;
            m_hierarchyOnly = hierarchyOnly;
            m_currentAssignmentStart = currentAssignmentStart;
        }

        /// <inheritdoc/>
        public Isa95WotDisposition Inspect(WotDocument document, bool authoring = false)
        {
            if (document == null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            var request = Isa95WotRequest.Parse(new Isa95WotSource(document), m_knownUnsupported, authoring);
            return Disposition(request);
        }

        /// <inheritdoc/>
        public ValueTask<Isa95WotMapping> MapAsync(
            ISystemContext context,
            string instanceNamespaceUri,
            ArrayOf<Isa95WotSource> sources,
            CancellationToken cancellationToken = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (instanceNamespaceUri == null)
            {
                throw new ArgumentNullException(nameof(instanceNamespaceUri));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var requests = new List<Isa95WotRequest>();
            var models = new List<Isa95WotRequest>();
            foreach (Isa95WotSource source in sources)
            {
                if (source?.Document == null || source.Location is { IsAbsoluteUri: false })
                {
                    throw new ArgumentException(
                        "Each source requires a document and an absolute location if supplied.",
                        nameof(sources));
                }
                var request = Isa95WotRequest.Parse(source, m_knownUnsupported, false);
                switch (Disposition(request))
                {
                    case Isa95WotDisposition.Unsupported:
                        throw new NotSupportedException(
                            $"{source.Document.Id ?? source.Document.Title}: unsupported ISA-95 mapping request.");
                    case Isa95WotDisposition.Instance:
                        requests.Add(request);
                        break;
                    case Isa95WotDisposition.Projection:
                        break;
                    default:
                        if (source.Document.Kind == WotDocumentKind.ThingModel ||
                            request.Disposition == Isa95WotDisposition.Template)
                        {
                            models.Add(request);
                        }
                        break;
                }
            }
            var siblings = new WotDocumentNodeResolver(models.Select(model => model.Source.Document));
            var conversion = new Isa95WotConversion(
                context, instanceNamespaceUri, models,
                m_resolver == null ? siblings : new WotCompositeNodeResolver(siblings, m_resolver));
            return conversion.ConvertAsync(sources, requests, m_currentAssignmentStart, cancellationToken);
        }

        private Isa95WotDisposition Disposition(Isa95WotRequest request)
        {
            if (request.Disposition == Isa95WotDisposition.Instance &&
                request.Level == ISA95EquipmentElementLevelEnum.Other)
            {
                // The Common NodeSet has no hierarchy scope or ToEquipmentScope reference.
                return Isa95WotDisposition.Unsupported;
            }
            return m_hierarchyOnly &&
                request.Disposition == Isa95WotDisposition.Instance &&
                (request.Kind != ObjectTypeIds.EquipmentType ||
                    request.Asset != null ||
                    request.Classes.Count > 0 ||
                    request.Properties.Count > 0)
                ? Isa95WotDisposition.Unsupported
                : request.Disposition;
        }

        private readonly IWotNodeResolver? m_resolver;
        private readonly Isa95CurrentAssignmentStart? m_currentAssignmentStart;
        private readonly ArrayOf<string> m_knownUnsupported;
        private readonly bool m_hierarchyOnly;
    }

    /// <summary>
    /// One isolated conversion. The builder only registers nodes into this proposed model.
    /// </summary>
    internal sealed partial class Isa95WotConversion
    {
        /// <summary>
        /// Loads the generated type and reference declarations into the caller's namespace table.
        /// </summary>
        internal Isa95WotConversion(
            ISystemContext context,
            string instanceNamespaceUri,
            List<Isa95WotRequest> models,
            IWotNodeResolver resolver)
        {
            m_context = context;
            m_namespace = instanceNamespaceUri;
            m_models = models;
            m_resolver = resolver;
            int index = context.NamespaceUris.GetIndex(instanceNamespaceUri);
            if (index <= 0 || !Uri.TryCreate(instanceNamespaceUri, UriKind.Absolute, out _))
            {
                throw new ArgumentException("A registered target instance namespace URI is required.",
                    nameof(instanceNamespaceUri));
            }
            m_index = checked((ushort)index);
            var common = new NodeStateCollection();
            common.AddOpcUaISA95(context);
            foreach (NodeState node in common)
            {
                if (node is BaseTypeState type)
                {
                    m_types[type.NodeId] = type;
                }
            }
            var name = new QualifiedName("ISA95WoT", m_index);
            m_root = new FolderState(null)
            {
                BrowseName = name,
                DisplayName = new LocalizedText(name.Name),
                ReferenceTypeId = Ua.ReferenceTypeIds.Organizes,
                TypeDefinitionId = Ua.ObjectTypeIds.FolderType,
                NodeId = Allocate(null, name)
            };
            m_builder = new Isa95ModelBuilder(context, m_root, m_index, StageAsync);
        }

        /// <summary>
        /// Establishes all identities before resolving a single edge. Publication is a separate operation.
        /// </summary>
        internal async ValueTask<Isa95WotMapping> ConvertAsync(
            ArrayOf<Isa95WotSource> sources,
            List<Isa95WotRequest> requests,
            Isa95CurrentAssignmentStart? currentAssignmentStart,
            CancellationToken cancellationToken)
        {
            foreach (Isa95WotRequest request in requests)
            {
                JsonElement root = request.Source.Document.RootElement;
                if (Read(root, "uav:id") is string identity)
                {
                    MergeIdentity(m_requestedIds, request.Thing, ParseId(identity));
                }
                if (Read(root, "uav:browseName") is string authored)
                {
                    MergeIdentity(m_requestedNames, request.Thing, BrowseName(authored, request.Context));
                }
                if (request.Name != null)
                {
                    MergeIdentity(m_localNames, request.Subject, request.Name);
                }
                if (request.Level is ISA95EquipmentElementLevelEnum level)
                {
                    MergeIdentity(m_levels, request.Subject, level);
                }
            }
            foreach (Isa95WotRequest request in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await CreateSubjectAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (FormatException error)
                {
                    throw new FormatException($"{request.Subject}: {error.Message}", error);
                }
            }
            ILookup<string, Isa95WotReference> incoming = ResolveRelationships(requests);
            foreach (Isa95WotRequest request in requests)
            {
                CheckTargets(request);
            }
            Dictionary<string, Isa95WotAssignment> assignments = ResolveAssignments(requests, currentAssignmentStart);
            await CreatePropertiesAsync(requests, incoming, cancellationToken).ConfigureAwait(false);
            return new Isa95WotMapping(
                m_context, m_namespace, m_root, m_objects, m_edges, m_associations, assignments, sources);
        }

        private static Dictionary<string, Isa95WotAssignment> ResolveAssignments(
            List<Isa95WotRequest> requests,
            Isa95CurrentAssignmentStart? currentAssignmentStart)
        {
            var assignments = new Dictionary<string, Isa95WotAssignment>(StringComparer.Ordinal);
            foreach (Isa95WotRequest request in requests)
            {
                if (request.Asset is not string asset)
                {
                    continue;
                }
                string equipment = request.Subject;
                Isa95AssignmentTime? start = request.AssignedSince;
                if (!assignments.TryGetValue(equipment, out Isa95WotAssignment previous))
                {
                    string? current = currentAssignmentStart?.Invoke(equipment, asset);
                    previous = new Isa95WotAssignment(
                        asset, current == null ? null : Isa95AssignmentTime.Parse(current));
                }
                if (previous.Start != null && start != null && previous.Start != start)
                {
                    throw new FormatException($"{equipment}: conflicting assignment StartTime.");
                }
                assignments[equipment] = new Isa95WotAssignment(asset, start ?? previous.Start);
            }
            return assignments;
        }

        private static void MergeIdentity<T>(Dictionary<string, T> table, string iri, T value)
        {
            if (table.TryGetValue(iri, out T? previous) && !EqualityComparer<T>.Default.Equals(previous, value))
            {
                throw new FormatException($"{iri}: conflicting identity or BrowseName.");
            }
            table[iri] = value;
        }

        private void CheckTargets(Isa95WotRequest request)
        {
            if (request.Level.HasValue)
            {
                BaseTypeState owner = m_types[Resolve(request.Kind)];
                var name = new QualifiedName(BrowseNames.EquipmentLevel, owner.NodeId.NamespaceIndex);
                if (owner.FindChildWithQualifiedName(m_context, name) is not BaseVariableState declaration ||
                    declaration.TypeDefinitionId == Ua.VariableTypeIds.PropertyType)
                {
                    throw new FormatException(
                        $"{request.Subject}: EquipmentLevel on {owner.BrowseName.Name} is not a DataVariable. " +
                        "HasISA95Attribute derives from HasComponent and cannot target PropertyType.");
                }
                throw new NotSupportedException($"{request.Subject}: unrecognized EquipmentLevel declaration.");
            }
            if (request.Properties.ContainsValue("PhysicalAssetProperty"))
            {
                CheckAssetProperty(request.Subject);
            }
        }

        private void CheckAssetProperty(string subject)
        {
            if (!IsSubtype(
                Resolve(VariableTypeIds.PhysicalAssetPropertyType), Resolve(VariableTypeIds.ISA95PropertyType)))
            {
                throw new FormatException(
                    $"{subject}: PhysicalAssetPropertyType derives from ISA95ClassPropertyType; " +
                    "HasISA95Property requires ISA95PropertyType.");
            }
        }

        private async ValueTask CreateSubjectAsync(Isa95WotRequest request, CancellationToken ct)
        {
            WotDocument document = request.Source.Document;
            NodeId required = Resolve(request.Kind);
            NodeId type = await BindTypeAsync(request, required, ct).ConfigureAwait(false);
            bool separate = !IsSubtype(type, required);
            if (separate &&
                request.Kind != ObjectTypeIds.EquipmentType &&
                request.Kind != ObjectTypeIds.PhysicalAssetType)
            {
                throw new FormatException("Incompatible class type.");
            }
            if (separate != (request.Subject != request.Thing))
            {
                throw new FormatException("A distinct isa95:subject is required exactly for a separate device.");
            }
            m_localNames.TryGetValue(request.Subject, out string? local);
            QualifiedName name = m_requestedNames.TryGetValue(request.Subject, out QualifiedName authored)
                ? authored
                : local != null ? new QualifiedName(local, m_index)
                : throw new FormatException("Missing ISA-95 BrowseName or local identifier.");
            if (local != null && local != name.Name)
            {
                throw new FormatException("ISA-95 id and BrowseName disagree.");
            }
            await AddObjectAsync(request.Subject, name, required, separate ? required : type, ct)
                .ConfigureAwait(false);
            if (separate)
            {
                if (m_associations.Any(pair => pair.Subject == request.Subject && pair.Thing != request.Thing))
                {
                    throw new FormatException("Competing devices for the same role.");
                }
                if (!m_requestedNames.TryGetValue(request.Thing, out QualifiedName deviceName))
                {
                    string title = document.Title ?? throw new FormatException("Missing device name.");
                    deviceName = new QualifiedName(title, m_index);
                }
                await AddObjectAsync(request.Thing, deviceName, default, type, ct).ConfigureAwait(false);
                m_associations.Add(new Isa95WotAssociation(request.Subject, request.Thing));
                m_edges.Add(new Isa95WotReference(request.Subject, Ua.ReferenceTypeIds.Organizes, request.Thing));
            }
        }

        private async ValueTask AddObjectAsync(
            string iri, QualifiedName name, NodeId kind, NodeId type, CancellationToken ct)
        {
            if (m_objects.TryGetValue(iri, out BaseObjectState? previous))
            {
                if (previous.BrowseName != name || previous.TypeDefinitionId != type || m_kinds[iri] != kind)
                {
                    throw new FormatException($"Conflicting identity, name or type for '{iri}'.");
                }
                return;
            }
            m_pendingName = name;
            m_pendingId = Allocate(m_requestedIds.TryGetValue(iri, out NodeId id)
                ? NodeId.ToExpandedNodeId(id, m_context.NamespaceUris).ToString() : null, name);
            BaseObjectState node;
            if (kind.IsNull)
            {
                node = new BaseObjectState(m_root)
                {
                    DisplayName = new LocalizedText(name.Name)
                };
                m_root.AddChild(node);
                await StageAsync(node, ct).ConfigureAwait(false);
            }
            else if (kind == Resolve(ObjectTypeIds.EquipmentType))
            {
                node = await m_builder.CreateEquipmentAsync(m_root, name.Name!, ct).ConfigureAwait(false);
            }
            else if (kind == Resolve(ObjectTypeIds.PhysicalAssetType))
            {
                node = await m_builder.CreatePhysicalAssetAsync(m_root, name.Name!, ct).ConfigureAwait(false);
            }
            else if (kind == Resolve(ObjectTypeIds.EquipmentClassType))
            {
                node = await m_builder.CreateEquipmentClassAsync(m_root, name.Name!, ct).ConfigureAwait(false);
            }
            else
            {
                node = await m_builder.CreatePhysicalAssetClassAsync(m_root, name.Name!, ct).ConfigureAwait(false);
            }
            node.ReferenceTypeId = Ua.ReferenceTypeIds.Organizes;
            node.TypeDefinitionId = type;
            m_objects.Add(iri, node);
            m_kinds.Add(iri, kind);
        }

        private async ValueTask<NodeId> BindTypeAsync(Isa95WotRequest request, NodeId required, CancellationToken ct)
        {
            WotDocument document = request.Source.Document;
            NodeId type = default;
            foreach (JsonElement link in document.Links)
            {
                string? rel = Read(link, "rel");
                var context = new Isa95WotContext(document, link);
                bool definition = context.Expand(rel ?? string.Empty) ==
                    WotBindingConformance.OpcUaNamespace + "HasTypeDefinition";
                if (rel != "type" && !definition)
                {
                    continue;
                }
                string href = Read(link, "href") ?? throw new FormatException("Missing model link target.");
                string target = ResolveHref(request.Source, href);
                List<Isa95WotRequest> models = m_models.FindAll(model =>
                    model.Source.Location?.AbsoluteUri == target || model.Source.Document.Id == target);
                if (models.Count == 1)
                {
                    Isa95WotRequest model = models[0];
                    if (model.Disposition == Isa95WotDisposition.Template &&
                        (model.Kind != request.Kind ||
                            (model.Level.HasValue && request.Level.HasValue && model.Level != request.Level) ||
                            model.Properties.Any(pair =>
                                request.Properties.TryGetValue(pair.Key, out string? marker) &&
                                marker != pair.Value)))
                    {
                        throw new FormatException("TD contradicts the referenced Thing Model.");
                    }
                    if (!WotNodeSetConverter.TryDescribeProjectedType(model.Source.Document, out _, out _, out target))
                    {
                        throw new FormatException($"Cannot resolve model '{href}'.");
                    }
                }
                else if (!definition || models.Count > 1)
                {
                    throw new FormatException($"Missing or ambiguous Thing Model '{href}'.");
                }
                NodeId bound = ParseId(target);
                if (m_types.TryGetValue(bound, out BaseTypeState? declared))
                {
                    CheckConcrete(declared);
                }
                else
                {
                    WotResolvedNode resolved = await m_resolver.ResolveByNodeIdAsync(target, ct).ConfigureAwait(false)
                        ?? throw new FormatException($"Unknown ObjectType '{target}'.");
                    bound = Remember(resolved);
                }
                type = MergeType(type, bound);
            }
            foreach (string token in document.TypeTokens)
            {
                if (request.Context.Local(token) != null)
                {
                    continue;
                }
                string expanded = request.Context.Expand(token);
                if (expanded.StartsWith(WotBindingConformance.VocabularyNamespace, StringComparison.Ordinal))
                {
                    if (expanded[WotBindingConformance.VocabularyNamespace.Length..] is
                        "variable" or "method" or "dataType" or "referenceType" or "view")
                    {
                        throw new FormatException("The Thing must be an Object.");
                    }
                    continue;
                }
                int separator = token.IndexOf(':', StringComparison.Ordinal);
                if (separator <= 0 || request.Context.Prefix(token[..separator]) is not string uri)
                {
                    continue;
                }
                string name = token[(separator + 1)..];
                if (uri == Namespaces.ISA95)
                {
                    BaseTypeState? declared = m_types.Values.FirstOrDefault(candidate =>
                        candidate.BrowseName.Name == name);
                    if (declared == null)
                    {
                        throw new FormatException($"Unknown Common model type '{token}'.");
                    }
                    CheckConcrete(declared);
                    type = MergeType(type, declared.NodeId);
                }
                else if (uri == WotBindingConformance.OpcUaNamespace && name == "BaseObjectType")
                {
                    type = MergeType(type, Ua.ObjectTypeIds.BaseObjectType);
                }
                else if (uri == WotBindingConformance.OpcUaNamespace ||
                    await m_resolver.HoldsNamespaceAsync(uri, ct).ConfigureAwait(false))
                {
                    ArrayOf<WotResolvedNode> matches = await m_resolver.ResolveByBrowseNameAsync(
                        uri, name, WotExpectedNodeClass.ObjectType, ct).ConfigureAwait(false);
                    if (matches.Count != 1)
                    {
                        throw new FormatException($"Missing or ambiguous ObjectType '{token}'.");
                    }
                    type = MergeType(type, Remember(matches[0]));
                }
            }
            if (type.IsNull)
            {
                CheckConcrete(m_types[required]);
                return required;
            }
            return type;
        }

        private static void CheckConcrete(BaseTypeState type)
        {
            if (type.IsAbstract || type.NodeClass != NodeClass.ObjectType)
            {
                throw new FormatException($"'{type.BrowseName.Name}' is not a concrete ObjectType.");
            }
        }

        private NodeId Remember(WotResolvedNode resolved)
        {
            if (resolved.IsAbstract || resolved.NodeClass != WotExpectedNodeClass.ObjectType)
            {
                throw new FormatException($"'{resolved.NodeId}' is not a concrete ObjectType.");
            }
            NodeId id = ParseId(resolved.NodeId);
            m_ancestry[id] = resolved.SupertypeNodeIds.ConvertAll(ParseId);
            return id;
        }

        private static NodeId MergeType(NodeId current, NodeId type)
        {
            return current.IsNull || current == type
                ? type : throw new FormatException("Contradictory type bindings.");
        }

        private bool IsSubtype(NodeId type, NodeId required)
        {
            if (m_ancestry.TryGetValue(type, out ArrayOf<NodeId> supertypes) && supertypes.Contains(required))
            {
                return true;
            }
            while (!type.IsNull)
            {
                if (type == required)
                {
                    return true;
                }
                type = m_types.TryGetValue(type, out BaseTypeState? current) ? current.SuperTypeId : default;
            }
            return false;
        }

        private NodeId Resolve(ExpandedNodeId id)
        {
            return ExpandedNodeId.ToNodeId(id, m_context.NamespaceUris);
        }

        private NodeId ParseId(string value)
        {
            if (!WotPortableIdentity.IsPortableNodeId(value) ||
                !ExpandedNodeId.TryParse(value, out ExpandedNodeId id) ||
                Resolve(id).IsNull)
            {
                throw new FormatException($"Unresolved portable identity '{value}'.");
            }
            return Resolve(id);
        }

        private QualifiedName BrowseName(string text, Isa95WotContext context)
        {
            if (!WotPortableIdentity.IsPortableQualifiedName(text))
            {
                throw new FormatException($"Invalid portable BrowseName '{text}'.");
            }
            int separator = text.IndexOf(':', StringComparison.Ordinal);
            string? uri;
            if (text.StartsWith("nsu=", StringComparison.Ordinal))
            {
                separator = text.IndexOf(';', StringComparison.Ordinal);
                uri = CoreUtils.UnescapeUri(text.AsSpan(4, separator - 4));
            }
            else if (separator >= 0)
            {
                uri = context.Prefix(text[..separator]);
            }
            else
            {
                return new QualifiedName(text);
            }
            int index = uri == null ? -1 : m_context.NamespaceUris.GetIndex(uri);
            return index < 0 ? throw new FormatException($"Unresolved BrowseName '{text}'.")
                : new QualifiedName(text[(separator + 1)..], checked((ushort)index));
        }

        private NodeId Allocate(
            string? authoredId, QualifiedName name, QualifiedName owner = default, QualifiedName property = default)
        {
            WotBrowsePathElement element = Element(name);
            ArrayOf<WotBrowsePathElement> path = owner.IsNull ? [element]
                : property.IsNull ? [Element(owner), element] : [Element(owner), Element(property), element];
            NodeId id = ParseId(authoredId ?? WotPortableIdentity.GenerateNodeId(m_namespace, path));
            if (!m_allocated.Add(id) || m_types.ContainsKey(id))
            {
                throw new FormatException($"NodeId collision for '{name}': {id}.");
            }
            return id;
        }

        private WotBrowsePathElement Element(QualifiedName name)
        {
            return new WotBrowsePathElement(m_context.NamespaceUris.GetString(name.NamespaceIndex), name.Name!);
        }

        private static string ResolveHref(Isa95WotSource source, string href)
        {
            if (Uri.TryCreate(href, UriKind.Absolute, out _) || WotPortableIdentity.IsPortableNodeId(href))
            {
                return href;
            }
            return source.Location != null && Uri.TryCreate(source.Location, href, out Uri? target)
                ? target.AbsoluteUri : throw new FormatException($"Cannot resolve relative link '{href}'.");
        }

        private ValueTask StageAsync(NodeState node, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NodeId previous = node.NodeId;
            node.NodeId = m_pendingId;
            node.BrowseName = m_pendingName;
            m_context.AssignInstanceChildNodeIds(node, previous);
            return default;
        }

        private readonly ISystemContext m_context;
        private readonly string m_namespace;
        private readonly ushort m_index;
        private readonly FolderState m_root;
        private readonly Isa95ModelBuilder m_builder;
        private readonly List<Isa95WotRequest> m_models;
        private readonly IWotNodeResolver m_resolver;
        private readonly Dictionary<NodeId, BaseTypeState> m_types = [];
        private readonly Dictionary<NodeId, ArrayOf<NodeId>> m_ancestry = [];
        private readonly HashSet<NodeId> m_allocated = [];
        private readonly Dictionary<string, NodeId> m_requestedIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, QualifiedName> m_requestedNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> m_localNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ISA95EquipmentElementLevelEnum> m_levels = new(StringComparer.Ordinal);
        private readonly Dictionary<string, BaseObjectState> m_objects = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NodeId> m_kinds = new(StringComparer.Ordinal);
        private readonly HashSet<Isa95WotReference> m_edges = [];
        private readonly HashSet<Isa95WotAssociation> m_associations = [];
        private QualifiedName m_pendingName;
        private NodeId m_pendingId;
    }
}
