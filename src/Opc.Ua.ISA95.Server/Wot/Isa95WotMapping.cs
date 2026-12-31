// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Export;
using Opc.Ua.ISA95.Wot;
using Opc.Ua.Wot;

namespace Opc.Ua.ISA95.Server.Wot
{
    /// <summary>
    /// Consumer and document-set converter for OPC 10101-6.
    /// </summary>
    public interface IIsa95WotMappingProvider
    {
        /// <summary>
        /// Checks document-local syntax and scope. Authoring additionally rejects other
        /// revisions and misplaced declarations even when the root has no request.
        /// </summary>
        Isa95WotDisposition Inspect(WotDocument document, bool authoring = false);

        /// <summary>
        /// Resolves a complete proposed set into a detached, typed Common model. No nodes
        /// from a failed request are registered with a server. The caller owns the documents.
        /// </summary>
        ValueTask<Isa95WotMapping> MapAsync(
            ISystemContext context,
            string instanceNamespaceUri,
            ArrayOf<Isa95WotSource> sources,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// A directed model fact, independent of local namespace indexes or authored link direction.
    /// </summary>
    public readonly record struct Isa95WotReference(string Source, ExpandedNodeId ReferenceTypeId, string Target);

    /// <summary>
    /// A verified association between the original Thing and the ISA-95 subject it represents.
    /// A plain Organizes reference does not imply this association.
    /// </summary>
    public readonly record struct Isa95WotAssociation(string Subject, string Thing);

    /// <summary>
    /// A current assignment contributed by a document. It creates no history nodes.
    /// </summary>
    internal readonly record struct Isa95WotAssignment(string Asset, Isa95AssignmentTime? Start);

    /// <summary>
    /// A detached Common model for one proposed document set. The folder is for browsing;
    /// only <see cref="References"/> describes requested placement and other explicit relationships.
    /// </summary>
    public sealed class Isa95WotMapping
    {
        /// <summary>
        /// Captures the identities, model and source documents of a successful conversion.
        /// </summary>
        internal Isa95WotMapping(
            ISystemContext context,
            string instanceNamespaceUri,
            FolderState root,
            Dictionary<string, BaseObjectState> objects,
            HashSet<Isa95WotReference> references,
            HashSet<Isa95WotAssociation> associations,
            Dictionary<string, Isa95WotAssignment> assignments,
            ArrayOf<Isa95WotSource> sources)
        {
            Root = root;
            m_context = context;
            m_namespace = instanceNamespaceUri;
            m_objects = objects;
            m_references = references;
            m_associations = associations;
            m_assignments = assignments;
            m_sources = sources.ConvertAll(source => (source.Document.Utf8Json.ToByteString(), source.Location));
            Identities = objects.Keys.ToArrayOf();
            References = references.ToArrayOf();
            Associations = associations.ToArrayOf();
        }

        /// <summary>
        /// Root of the generated subtree, ready for grouped registration.
        /// </summary>
        public FolderState Root { get; }

        /// <summary>
        /// Established absolute IRIs, including separate device identities.
        /// </summary>
        public ArrayOf<string> Identities { get; }

        /// <summary>
        /// Forward references, with inverse and repeated descriptions coalesced.
        /// </summary>
        public ArrayOf<Isa95WotReference> References { get; }

        /// <summary>
        /// Verified role and device pairs declared by the source TDs.
        /// </summary>
        public ArrayOf<Isa95WotAssociation> Associations { get; }

        /// <summary>
        /// Looks up a generated object by its exact, decoded IRI.
        /// </summary>
        public bool TryGetObject(string iri, [NotNullWhen(true)] out BaseObjectState? node)
        {
            return m_objects.TryGetValue(iri ?? throw new ArgumentNullException(nameof(iri)), out node);
        }

        /// <summary>
        /// Attributes a reading to the explicitly assigned asset only while the link holds.
        /// A dated assignment requires a source timestamp at or after its start.
        /// </summary>
        public bool TryGetAssignedAsset(
            string equipmentIri,
            in DataValue reading,
            [NotNullWhen(true)] out string? assetIri)
        {
            if (equipmentIri == null)
            {
                throw new ArgumentNullException(nameof(equipmentIri));
            }
            if (m_assignments.TryGetValue(equipmentIri, out Isa95WotAssignment assignment) &&
                (assignment.Start == null || assignment.Start.Includes(reading)) &&
                HasReference(new Isa95WotReference(equipmentIri, ReferenceTypeIds.ImplementedBy, assignment.Asset)))
            {
                assetIri = assignment.Asset;
                return true;
            }
            assetIri = null;
            return false;
        }

        /// <summary>
        /// Re-emits the original requests and ordinary WoT documents, including scoped contexts,
        /// selectors, forms and unsupported semantics. The caller disposes the returned documents.
        /// This is source replay, not export of arbitrary subsequent address-space edits.
        /// </summary>
        public ArrayOf<Isa95WotSource> Reemit()
        {
            foreach (Isa95WotAssociation pair in Associations)
            {
                if (!m_objects[pair.Subject].ReferenceExists(
                    Ua.ReferenceTypeIds.Organizes, false, m_objects[pair.Thing].NodeId))
                {
                    throw new InvalidOperationException($"{pair.Subject}: device association no longer holds.");
                }
            }
            return m_sources.ConvertAll(source =>
                new Isa95WotSource(WotDocument.Parse(source.Content.Memory), source.Location));
        }

        /// <summary>
        /// Exports the actual model, independently of the requests. The Part 2 converter
        /// verifies reconstruction and retains native partitions when a readable projection
        /// would lose facts. This never folds devices into roles based on Organizes alone.
        /// Dispose the returned document set after use.
        /// </summary>
        public ValueTask<WotConversionResult<WotDocumentSet>> ExportModelAsync(
            string rootHref,
            IWotNodeResolver? resolver = null,
            WotNodeSetConverterOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (rootHref == null)
            {
                throw new ArgumentNullException(nameof(rootHref));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var model = new UANodeSet();
            model.Export(m_context, Root);
            return WotNodeSetConverter.FromNodeSetDocumentsAsync(
                model, rootHref, options: options, nodeResolver: resolver, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Proposes replacement of exactly one previously identified description. All other
        /// descriptions still contribute their facts. Neither success nor failure mutates this snapshot.
        /// </summary>
        public async ValueTask<Isa95WotMapping> ReplaceAsync(
            IIsa95WotMappingProvider provider,
            Uri location,
            WotDocument replacement,
            CancellationToken cancellationToken = default)
        {
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }
            if (location == null)
            {
                throw new ArgumentNullException(nameof(location));
            }
            if (replacement == null)
            {
                throw new ArgumentNullException(nameof(replacement));
            }
            ArrayOf<Isa95WotSource> original = Reemit();
            try
            {
                int index = -1;
                for (int i = 0; i < original.Count; i++)
                {
                    if (original[i].Location?.OriginalString == location.OriginalString)
                    {
                        index = index < 0 ? i : throw new FormatException($"Ambiguous source '{location}'.");
                    }
                }
                if (index < 0)
                {
                    throw new FormatException($"Unknown source '{location}'.");
                }
                ArrayOf<Isa95WotSource> proposed = original.ReplaceItem(
                    new Isa95WotSource(replacement, location), index);
                Isa95WotMapping next = await provider.MapAsync(
                    m_context, m_namespace, proposed, cancellationToken).ConfigureAwait(false);
                foreach (KeyValuePair<string, Isa95WotAssignment> pair in next.m_assignments)
                {
                    if (m_assignments.TryGetValue(pair.Key, out Isa95WotAssignment previous) &&
                        previous.Asset != pair.Value.Asset &&
                        previous.Start != null &&
                        pair.Value.Start is { } start &&
                        start.Precedes(previous.Start))
                    {
                        throw new FormatException($"{pair.Key}: replacement assignment starts earlier.");
                    }
                }
                var previousOwners = new Dictionary<NodeId, string>();
                foreach (KeyValuePair<string, BaseObjectState> pair in m_objects)
                {
                    previousOwners.Add(pair.Value.NodeId, pair.Key);
                }
                foreach (KeyValuePair<string, BaseObjectState> pair in next.m_objects)
                {
                    if (previousOwners.TryGetValue(pair.Value.NodeId, out string? owner) && owner != pair.Key)
                    {
                        throw new FormatException($"{pair.Key}: cannot reassign the NodeId of '{owner}'.");
                    }
                }
                return next;
            }
            finally
            {
                foreach (Isa95WotSource source in original)
                {
                    source.Document.Dispose();
                }
            }
        }

        /// <summary>
        /// Compares mapped identities, names, type definitions, assignment starts and directed relationships.
        /// Default folder links and the choice of vocabulary versus typed links are not model facts.
        /// </summary>
        public bool HasSameModel(Isa95WotMapping other)
        {
            if (other == null)
            {
                throw new ArgumentNullException(nameof(other));
            }
            if (m_objects.Count != other.m_objects.Count ||
                !m_references.SetEquals(other.m_references) ||
                !m_associations.SetEquals(other.m_associations))
            {
                return false;
            }
            foreach (KeyValuePair<string, BaseObjectState> pair in m_objects)
            {
                if (!other.m_objects.TryGetValue(pair.Key, out BaseObjectState? node) ||
                    !SameNode(pair.Value, node, other))
                {
                    return false;
                }
            }
            foreach (Isa95WotReference reference in References)
            {
                if (!HasReference(reference) || !other.HasReference(reference))
                {
                    return false;
                }
                if (reference.ReferenceTypeId == ReferenceTypeIds.ImplementedBy)
                {
                    m_assignments.TryGetValue(reference.Source, out Isa95WotAssignment left);
                    other.m_assignments.TryGetValue(reference.Source, out Isa95WotAssignment right);
                    if (left.Start != right.Start)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private bool HasReference(Isa95WotReference reference)
        {
            return m_objects[reference.Source].ReferenceExists(
                ExpandedNodeId.ToNodeId(reference.ReferenceTypeId, m_context.NamespaceUris),
                false, m_objects[reference.Target].NodeId);
        }

        private bool SameNode(BaseInstanceState first, BaseInstanceState second, Isa95WotMapping other)
        {
            NamespaceTable left = m_context.NamespaceUris;
            NamespaceTable right = other.m_context.NamespaceUris;
            if (NodeId.ToExpandedNodeId(first.NodeId, left) != NodeId.ToExpandedNodeId(second.NodeId, right) ||
                NodeId.ToExpandedNodeId(first.TypeDefinitionId, left) !=
                    NodeId.ToExpandedNodeId(second.TypeDefinitionId, right) ||
                first.BrowseName.Name != second.BrowseName.Name ||
                left.GetString(first.BrowseName.NamespaceIndex) != right.GetString(second.BrowseName.NamespaceIndex))
            {
                return false;
            }
            if (first is BaseVariableState a &&
                (second is not BaseVariableState b ||
                    NodeId.ToExpandedNodeId(a.DataType, left) != NodeId.ToExpandedNodeId(b.DataType, right) ||
                    a.ValueRank != b.ValueRank ||
                    a.AccessLevel != b.AccessLevel ||
                    !a.Value.Equals(b.Value) ||
                    a.DisplayName != b.DisplayName ||
                    a.Description != b.Description))
            {
                return false;
            }
            var original = new List<BaseInstanceState>();
            var reconstructed = new List<BaseInstanceState>();
            first.GetChildren(m_context, original);
            second.GetChildren(other.m_context, reconstructed);
            return original.Count == reconstructed.Count &&
                original.TrueForAll(child => reconstructed.Exists(candidate =>
                    NodeId.ToExpandedNodeId(child.ReferenceTypeId, left) ==
                        NodeId.ToExpandedNodeId(candidate.ReferenceTypeId, right) &&
                    SameNode(child, candidate, other)));
        }

        private readonly ISystemContext m_context;
        private readonly string m_namespace;
        private readonly Dictionary<string, BaseObjectState> m_objects;
        private readonly HashSet<Isa95WotReference> m_references;
        private readonly HashSet<Isa95WotAssociation> m_associations;
        private readonly Dictionary<string, Isa95WotAssignment> m_assignments;
        private readonly ArrayOf<(ByteString Content, Uri? Location)> m_sources;
    }
}
