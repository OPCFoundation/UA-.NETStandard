// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Opc.Ua.ISA95.Wot;
using Opc.Ua.Wot;
using static Opc.Ua.ISA95.Wot.Isa95WotContext;

namespace Opc.Ua.ISA95.Server.Wot
{
    internal sealed partial class Isa95WotConversion
    {
        private ILookup<string, Isa95WotReference> ResolveRelationships(List<Isa95WotRequest> requests)
        {
            var paths = new List<Isa95WotRequest>();
            ILookup<string, string> locations = requests.Where(request => request.Source.Location != null)
                .ToLookup(request => request.Source.Location!.AbsoluteUri, request => request.Thing,
                    StringComparer.Ordinal);
            foreach (Isa95WotRequest request in requests)
            {
                try
                {
                    ReadLinks(request, locations);
                    if (request.Parent != null)
                    {
                        Add(request.Parent, ReferenceTypeIds.MadeUpOfEquipment, request.Subject);
                    }
                    if (!request.Path.IsEmpty)
                    {
                        paths.Add(request);
                    }
                    if (request.Asset != null)
                    {
                        Add(request.Subject, ReferenceTypeIds.ImplementedBy, request.Asset);
                    }
                    foreach (string target in request.Classes)
                    {
                        Add(request.Subject, request.Kind == ObjectTypeIds.EquipmentType
                            ? ReferenceTypeIds.DefinedByEquipmentClass
                            : ReferenceTypeIds.DefinedByPhysicalAssetClass, target);
                    }
                }
                catch (FormatException error)
                {
                    throw new FormatException($"{request.Subject}: {error.Message}", error);
                }
            }

            var equipment = m_objects.Where(item => item.Value is EquipmentState)
                .ToLookup(item => item.Value.BrowseName.Name!, item => item.Key, StringComparer.Ordinal);
            // A path may depend on another document's path placement, but cannot supply its own missing step.
            while (paths.Count > 0)
            {
                int resolved = paths.RemoveAll(request =>
                {
                    string? parent = ResolvePath(request, equipment);
                    if (parent == null)
                    {
                        return false;
                    }
                    Add(parent, ReferenceTypeIds.MadeUpOfEquipment, request.Subject);
                    return true;
                });
                if (resolved == 0)
                {
                    throw new FormatException($"{paths[0].Subject}: missing or dependent path selector.");
                }
            }
            ILookup<string, Isa95WotReference> incoming = m_edges.ToLookup(edge => edge.Target, StringComparer.Ordinal);
            ILookup<string, Isa95WotReference> outgoing = m_edges.ToLookup(edge => edge.Source, StringComparer.Ordinal);
            foreach (Isa95WotRequest request in requests)
            {
                CheckLimits(request, equipment, incoming, outgoing);
            }
            CheckHierarchy();
            foreach (Isa95WotReference edge in m_edges)
            {
                BaseObjectState source = m_objects[edge.Source];
                BaseObjectState target = m_objects[edge.Target];
                if (edge.ReferenceTypeId == ReferenceTypeIds.MadeUpOfEquipment)
                {
                    m_builder.MadeUpOfEquipment((EquipmentState)source, (EquipmentState)target);
                }
                else if (edge.ReferenceTypeId == ReferenceTypeIds.MadeUpOfPhysicalAsset)
                {
                    m_builder.MadeUpOfPhysicalAsset((PhysicalAssetState)source, (PhysicalAssetState)target);
                }
                else if (edge.ReferenceTypeId == ReferenceTypeIds.ImplementedBy)
                {
                    m_builder.ImplementedBy((EquipmentState)source, (PhysicalAssetState)target);
                }
                else if (edge.ReferenceTypeId == ReferenceTypeIds.DefinedByEquipmentClass)
                {
                    m_builder.DefinedByEquipmentClass((EquipmentState)source, (EquipmentClassState)target);
                }
                else if (edge.ReferenceTypeId == ReferenceTypeIds.DefinedByPhysicalAssetClass)
                {
                    m_builder.DefinedByPhysicalAssetClass((PhysicalAssetState)source, (PhysicalAssetClassState)target);
                }
                else
                {
                    m_builder.Relate(source, Resolve(edge.ReferenceTypeId), target);
                }
            }
            return incoming;
        }

        private void ReadLinks(Isa95WotRequest request, ILookup<string, string> locations)
        {
            WotDocument document = request.Source.Document;
            foreach (JsonElement link in document.Links)
            {
                string? rel = Read(link, "rel");
                string? reference = Read(link, "uav:refId");
                if (rel == null || !rel.Contains(':', StringComparison.Ordinal))
                {
                    if (reference != null)
                    {
                        throw new FormatException("A reference identity requires a typed relation.");
                    }
                    continue;
                }
                var context = new Isa95WotContext(document, link);
                int colon = rel.IndexOf(':', StringComparison.Ordinal);
                string? uri = context.Prefix(rel[..colon]);
                string name = rel[(colon + 1)..];
                ExpandedNodeId type;
                bool inverse;
                if (uri == Namespaces.ISA95)
                {
                    ReferenceTypeState? declaration = m_types.Values.OfType<ReferenceTypeState>()
                        .SingleOrDefault(item => item.BrowseName.Name == name || item.InverseName.Text == name);
                    if (declaration == null || declaration.IsAbstract)
                    {
                        throw new FormatException($"Unresolved or abstract relation '{rel}'.");
                    }
                    type = NodeId.ToExpandedNodeId(declaration.NodeId, m_context.NamespaceUris);
                    inverse = declaration.BrowseName.Name != name;
                }
                else if (uri == WotBindingConformance.OpcUaNamespace)
                {
                    if (name == "HasTypeDefinition")
                    {
                        if (reference != null && ParseId(reference) != Ua.ReferenceTypeIds.HasTypeDefinition)
                        {
                            throw new FormatException($"Inconsistent refId for '{rel}'.");
                        }
                        continue;
                    }
                    type = name switch
                    {
                        "Organizes" or "OrganizedBy" => Ua.ReferenceTypeIds.Organizes,
                        "HasComponent" or "ComponentOf" => Ua.ReferenceTypeIds.HasComponent,
                        _ => throw new NotSupportedException($"{request.Subject}: unsupported typed link '{rel}'.")
                    };
                    inverse = name is "OrganizedBy" or "ComponentOf";
                }
                else
                {
                    if (reference != null || uri?.TrimEnd('/') == Namespaces.ISA95)
                    {
                        throw new FormatException($"Unresolved model namespace for '{rel}'.");
                    }
                    continue;
                }
                if (reference != null && ParseId(reference) != Resolve(type))
                {
                    throw new FormatException($"Inconsistent refId for '{rel}'.");
                }
                string target = ResolveHref(request.Source,
                    Read(link, "href") ?? throw new FormatException("A typed link requires href."));
                if (!m_objects.ContainsKey(target))
                {
                    string[] matches = locations[target].Distinct(StringComparer.Ordinal).Take(2).ToArray();
                    if (matches.Length != 1)
                    {
                        throw new FormatException($"Missing or ambiguous link target '{target}'.");
                    }
                    target = matches[0];
                }
                if (inverse)
                {
                    Add(target, type, request.Thing);
                }
                else
                {
                    Add(request.Thing, type, target);
                }
            }
        }

        private void Add(string source, ExpandedNodeId type, string target)
        {
            if (!m_objects.TryGetValue(source, out BaseObjectState? from) ||
                !m_objects.TryGetValue(target, out BaseObjectState? to))
            {
                throw new FormatException($"Unresolved relationship '{source}' to '{target}'.");
            }
            bool valid = (type == ReferenceTypeIds.MadeUpOfEquipment &&
                from is EquipmentState &&
                to is EquipmentState) ||
                (type == ReferenceTypeIds.MadeUpOfPhysicalAsset &&
                    from is PhysicalAssetState &&
                    to is PhysicalAssetState) ||
                (type == ReferenceTypeIds.ImplementedBy && from is EquipmentState && to is PhysicalAssetState) ||
                (type == ReferenceTypeIds.DefinedByEquipmentClass &&
                    from is EquipmentState &&
                    to is EquipmentClassState) ||
                (type == ReferenceTypeIds.DefinedByPhysicalAssetClass &&
                    from is PhysicalAssetState &&
                    to is PhysicalAssetClassState) ||
                type == Ua.ReferenceTypeIds.Organizes ||
                type == Ua.ReferenceTypeIds.HasComponent;
            if (!valid)
            {
                throw new FormatException($"Incompatible reference '{type}' from '{source}' to '{target}'.");
            }
            if (type == ReferenceTypeIds.MadeUpOfEquipment &&
                m_levels.TryGetValue(source, out ISA95EquipmentElementLevelEnum parent) &&
                m_levels.TryGetValue(target, out ISA95EquipmentElementLevelEnum child) &&
                !AllowsPlacement(parent, child))
            {
                throw new FormatException($"{source}: incompatible hierarchy levels {parent} and {child}.");
            }
            m_edges.Add(new Isa95WotReference(source, type, target));
        }

        /// <summary>
        /// OPC 10101-6 ranks group alternatives at the same depth, not in enumeration order.
        /// </summary>
        internal static bool AllowsPlacement(
            ISA95EquipmentElementLevelEnum parent,
            ISA95EquipmentElementLevelEnum child)
        {
            return Rank(child) > Rank(parent) ||
                (child == parent &&
                    child is ISA95EquipmentElementLevelEnum.EquipmentModule or
                        ISA95EquipmentElementLevelEnum.ControlModule);

            static int Rank(ISA95EquipmentElementLevelEnum level)
            {
                return level switch
                {
                    ISA95EquipmentElementLevelEnum.Enterprise => 0,
                    ISA95EquipmentElementLevelEnum.Site => 1,
                    ISA95EquipmentElementLevelEnum.Area => 2,
                    ISA95EquipmentElementLevelEnum.ProcessCell or ISA95EquipmentElementLevelEnum.ProductionLine or
                    ISA95EquipmentElementLevelEnum.ProductionUnit or ISA95EquipmentElementLevelEnum.StorageZone or
                    ISA95EquipmentElementLevelEnum.WorkCenter or ISA95EquipmentElementLevelEnum.Other => 3,
                    ISA95EquipmentElementLevelEnum.Unit or ISA95EquipmentElementLevelEnum.WorkCell or
                    ISA95EquipmentElementLevelEnum.StorageUnit or ISA95EquipmentElementLevelEnum.WorkUnit => 4,
                    ISA95EquipmentElementLevelEnum.EquipmentModule => 5,
                    ISA95EquipmentElementLevelEnum.ControlModule => 6,
                    _ => throw new ArgumentOutOfRangeException(nameof(level))
                };
            }
        }

        private string? ResolvePath(Isa95WotRequest request, ILookup<string, string> equipment)
        {
            string? parent = null;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (Isa95WotSelector selector in request.Path)
            {
                string? match = null;
                IEnumerable<string> candidates = selector.Iri != null ? [selector.Iri] : equipment[selector.Name!];
                foreach (string iri in candidates)
                {
                    if (!m_objects.TryGetValue(iri, out BaseObjectState? item) ||
                        item is not EquipmentState ||
                        (selector.Name != null && selector.Name != item.BrowseName.Name) ||
                        (selector.Level.HasValue &&
                            (!m_levels.TryGetValue(iri, out ISA95EquipmentElementLevelEnum actual) ||
                                selector.Level != actual)) ||
                        (parent != null &&
                            (iri == request.Subject ||
                                !m_edges.Contains(new Isa95WotReference(
                                    parent, ReferenceTypeIds.MadeUpOfEquipment, iri)))))
                    {
                        continue;
                    }
                    if (match != null)
                    {
                        throw new FormatException($"{request.Subject}: ambiguous selector '{selector}'.");
                    }
                    match = iri;
                }
                if (match == null)
                {
                    return null;
                }
                if (!visited.Add(match) || match == request.Subject)
                {
                    throw new FormatException(
                        $"{request.Subject}: repeated or self-dependent path element '{match}'.");
                }
                parent = match;
            }
            return parent;
        }

        private void CheckLimits(
            Isa95WotRequest request,
            ILookup<string, string> equipment,
            ILookup<string, Isa95WotReference> incoming,
            ILookup<string, Isa95WotReference> outgoing)
        {
            if (request.Parent != null || !request.Path.IsEmpty)
            {
                string? parent = request.Path.IsEmpty ? request.Parent : ResolvePath(request, equipment);
                if (parent == null ||
                    (request.Parent != null && parent != request.Parent) ||
                    incoming[request.Subject].Any(edge =>
                        (edge.ReferenceTypeId == ReferenceTypeIds.MadeUpOfEquipment && edge.Source != parent) ||
                        edge.ReferenceTypeId == Ua.ReferenceTypeIds.HasComponent))
                {
                    throw new FormatException($"{request.Subject}: conflicting equipment placement.");
                }
            }
            if (request.Asset != null &&
                (outgoing[request.Subject].Any(edge =>
                    edge.ReferenceTypeId == ReferenceTypeIds.ImplementedBy && edge.Target != request.Asset) ||
                    incoming[request.Asset].Any(edge =>
                        edge.ReferenceTypeId == ReferenceTypeIds.ImplementedBy && edge.Source != request.Subject)))
            {
                throw new FormatException($"{request.Subject}: conflicting assignment of '{request.Asset}'.");
            }
            if (request.Classes.Count > 0 &&
                request.Kind == ObjectTypeIds.PhysicalAssetType &&
                outgoing[request.Subject].Count(edge =>
                    edge.ReferenceTypeId == ReferenceTypeIds.DefinedByPhysicalAssetClass) > 1)
            {
                throw new FormatException($"{request.Subject}: multiple physical asset classes.");
            }
        }

        private void CheckHierarchy()
        {
            var incoming = new Dictionary<string, int>(StringComparer.Ordinal);
            var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string iri in m_objects.Keys)
            {
                incoming.Add(iri, 0);
                children.Add(iri, []);
            }
            foreach (Isa95WotReference edge in m_edges)
            {
                if (edge.ReferenceTypeId == ReferenceTypeIds.MadeUpOfEquipment ||
                    edge.ReferenceTypeId == ReferenceTypeIds.MadeUpOfPhysicalAsset ||
                    edge.ReferenceTypeId == Ua.ReferenceTypeIds.HasComponent)
                {
                    incoming[edge.Target]++;
                    children[edge.Source].Add(edge.Target);
                }
            }
            var ready = new Queue<string>(m_objects.Keys.Where(iri => incoming[iri] == 0));
            while (ready.Count != 0)
            {
                foreach (string target in children[ready.Dequeue()])
                {
                    if (--incoming[target] == 0)
                    {
                        ready.Enqueue(target);
                    }
                }
            }
            foreach (KeyValuePair<string, int> item in incoming)
            {
                if (item.Value != 0)
                {
                    throw new FormatException($"{item.Key}: cycle in the proposed HasChild hierarchy.");
                }
            }
        }
    }
}
