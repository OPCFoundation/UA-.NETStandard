// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Stages local payload identity under a supplied, already projected Group.
    /// The caller owns the admitted placement facts, unpublished graph and exact instance assignments.
    /// </summary>
    internal sealed class XRegistryResourceProjection
    {
        /// <summary>
        /// Binds the stage to the exact qualified Group and the owner's live index of published nodes.
        /// The owner serializes staging and publication, including any rollback, between placements.
        /// </summary>
        public XRegistryResourceProjection(
            ISystemContext context, RegistryState registry, XRegistryEntityKey registryKey,
            GroupState group, XRegistryEntityKey groupKey, IReadOnlyDictionary<NodeId, NodeState> nodes)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            m_registry = registry ?? throw new ArgumentNullException(nameof(registry));
            m_group = group ?? throw new ArgumentNullException(nameof(group));
            m_key = groupKey ?? throw new ArgumentNullException(nameof(groupKey));
            m_nodes = nodes ?? throw new ArgumentNullException(nameof(nodes));
            if (context.NodeIdFactory is null ||
                context.TypeTable is null ||
                registryKey is null ||
                registryKey.Role != XRegistryEntityRole.Registry ||
                groupKey.Role != XRegistryEntityRole.Group ||
                groupKey.Registry != registryKey ||
                registry.Xid?.Value != registryKey.Xid ||
                group.NodeId.IsNull ||
                registry.NodeId.IsNull ||
                !OwnsGroup())
            {
                throw new ArgumentException("Expected an attached qualified Group and an instance NodeId factory.");
            }
        }

        /// <summary>
        /// Adds a generated Resource folder for an admitted model collection of this Group.
        /// The exposed BrowseName can differ from the ordinal model key.
        /// </summary>
        public ResourceCollectionState AddCollection(
            XRegistryCollectionKey key, NodeId id, QualifiedName browseName)
        {
            if (key is null ||
                !OwnsGroup() ||
                key.Owner != m_key ||
                string.IsNullOrEmpty(browseName.Name) ||
                string.IsNullOrEmpty(m_context.NamespaceUris.GetString(browseName.NamespaceIndex)))
            {
                throw new ArgumentException("Expected a qualified collection of the admitted Group.", nameof(key));
            }
            var children = new List<BaseInstanceState>();
            m_group.GetChildren(m_context, children);
            if (children.Exists(child => child.BrowseName == browseName ||
                (child is ResourceCollectionState sibling &&
                    (sibling.CollectionName?.Value == key.Name ||
                        RegistryTextFolding.UnicodeTextComparer.Equals(sibling.BrowseName.Name, browseName.Name)))))
            {
                throw new InvalidOperationException("The collection name is already in use.");
            }
            HashSet<NodeId>? pending = null;
            if (!m_nodes.ContainsKey(m_group.NodeId))
            {
                // A new Group is published together with this collection. Only its generated
                // children are still missing from the owner's index.
                pending = [m_group.NodeId];
                for (int i = 0; i < children.Count; i++)
                {
                    BaseInstanceState child = children[i];
                    if (pending.Add(child.NodeId))
                    {
                        child.GetChildren(m_context, children);
                    }
                }
            }
            RequireNewId(id, pending);
            ResourceCollectionState collection = m_context.CreateInstanceOfResourceCollectionType(m_group);
            collection.CollectionName!.Value = key.Name;
            PrepareChild(collection, id, browseName, ReferenceTypeIds.Organizes);
            m_group.AddChild(collection);
            return collection;
        }

        /// <summary>
        /// Attaches an unpublished logical Proxy to its admitted native collection. The caller owns
        /// verification, the local instance assignment and publication. A Proxy has no local Versions
        /// and this handoff does not assert a default Version.
        /// </summary>
        public void AddProxy(
            XRegistryEntityKey key,
            ResourceCollectionState collection,
            ResourceState logical,
            NodeId logicalId,
            ExpandedNodeId concreteType)
        {
            if (key is null || collection is null || logical is null)
            {
                throw new ArgumentException("Expected a private logical Proxy under its admitted collection.");
            }
            NodeId type = RequireConcrete(concreteType, ObjectTypeIds.ResourceType);
            QualifiedName name = EntityName(key);
            PropertyState<string> xid = RequireLogical(key, collection, logical, type, name);
            var children = new List<BaseInstanceState>();
            logical.GetChildren(m_context, children);
            var versionsName = new QualifiedName(BrowseNames.Versions, name.NamespaceIndex);
            if (children.Exists(child => child is ResourceState or ResourceVersionsState ||
                child.BrowseName == versionsName))
            {
                throw new ArgumentException("A federation Proxy cannot expose local Versions.", nameof(logical));
            }

            RequireNewId(logicalId);
            PrepareChild(logical, logicalId, name, ReferenceTypeIds.Organizes);
            xid.Value = key.Xid;
            collection.AddChild(logical);
        }

        /// <summary>
        /// Prepares the complete local payload subtree, then attaches it to its admitted native collection.
        /// No child is attached to the collection until all exact ownership and default facts pass.
        /// </summary>
        public Payload AddPayload(
            XRegistryResourcePlacement placement, XRegistryEntityKey key, ResourceCollectionState collection,
            ResourceState logical, NodeId logicalId, NodeId versionsId, ArrayOf<VersionPlacement> exactVersions,
            XRegistryEntityKey? designatedDefault,
            Func<ResourceState, ResourceVersionsState>? createVersions = null,
            Func<ResourceVersionsState, ResourceState>? createVersion = null)
        {
            if (placement is null ||
                key is null ||
                collection is null ||
                logical is null ||
                placement.LogicalRole != XRegistryEntityRole.LogicalResource ||
                key.OwningCollection != placement.Collection ||
                exactVersions.IsEmpty)
            {
                throw new ArgumentException("Expected a private local payload under its admitted collection.");
            }

            NodeId type = RequireConcrete(placement.LogicalType, ObjectTypeIds.ResourceType);
            NodeId versionsType = RequireConcrete(placement.VersionsType, ObjectTypeIds.ResourceVersionsType);
            QualifiedName logicalName = EntityName(key);
            PropertyState<string> xid = RequireLogical(key, collection, logical, type, logicalName);
            var ids = new HashSet<NodeId>();
            RequireNewId(logicalId, ids);
            RequireNewId(versionsId, ids);
            var admittedKeys = new HashSet<XRegistryEntityKey>();
            foreach (VersionPlacement row in exactVersions)
            {
                if (row?.Key is not { Role: XRegistryEntityRole.ExactVersion } exact ||
                    exact.Parent != key ||
                    !admittedKeys.Add(exact))
                {
                    throw new ArgumentException("Every Version must be unique and owned by this exact Resource.");
                }
                RequireNewId(row.NodeId, ids);
            }
            if (designatedDefault is not null && !admittedKeys.Contains(designatedDefault))
            {
                throw new ArgumentException("The designated default is not an admitted exact Version.",
                    nameof(designatedDefault));
            }

            PrepareChild(logical, logicalId, logicalName, ReferenceTypeIds.Organizes);
            xid.Value = key.Xid;
            ResourceVersionsState folder = createVersions is null
                ? logical.AddVersions(m_context, versionsId).Versions!
                : createVersions(logical);
            if (!ReferenceEquals(folder.Parent, logical) ||
                !ReferenceEquals(logical.Versions, folder) ||
                (createVersions is not null && folder.TypeDefinitionId != versionsType))
            {
                throw new ArgumentException("Expected the modeled Versions folder owned by the logical Resource.");
            }
            PrepareChild(folder, versionsId, new QualifiedName(BrowseNames.Versions, logicalName.NamespaceIndex),
                ReferenceTypeIds.HasComponent);
            folder.TypeDefinitionId = versionsType;
            var versions = new Dictionary<XRegistryEntityKey, ResourceState>(exactVersions.Count);
            foreach (VersionPlacement row in exactVersions)
            {
                ResourceState version = createVersion is null
                    ? m_context.CreateInstanceOfResourceType(folder)
                    : createVersion(folder);
                if (!ReferenceEquals(version.Parent, folder) ||
                    version.Versions is not null ||
                    version.VersionId is not null ||
                    (createVersion is not null && version.TypeDefinitionId != type))
                {
                    throw new ArgumentException(
                        "Expected a concrete exact Version without a default or nested Versions.");
                }
                version.TypeDefinitionId = type;
                PrepareChild(version, row.NodeId, EntityName(row.Key), ReferenceTypeIds.Organizes);
                version.Xid!.Value = row.Key.Xid;
                folder.AddChild(version);
                versions.Add(row.Key, version);
            }
            if (designatedDefault is not null)
            {
                logical.AddVersionId(m_context).VersionId!.Value = designatedDefault.Identifier;
            }
            collection.AddChild(logical);
            return new Payload(m_context, key, logical, folder, versions, designatedDefault);
        }

        private PropertyState<string> RequireLogical(
            XRegistryEntityKey key, ResourceCollectionState collection, ResourceState logical,
            NodeId type, QualifiedName browseName)
        {
            if (!OwnsGroup() ||
                key.Role != XRegistryEntityRole.LogicalResource ||
                key.OwningCollection is not { } owner ||
                owner.Owner != m_key ||
                collection.CollectionName?.Value != owner.Name ||
                !Owns(m_group, collection, ReferenceTypeIds.Organizes) ||
                !ReferenceEquals(logical.Parent, collection) ||
                logical.Versions is not null ||
                logical.VersionId is not null ||
                logical.TypeDefinitionId != type ||
                logical.Xid is not { } xid)
            {
                throw new ArgumentException("Expected a private logical Resource under its admitted collection.",
                    nameof(logical));
            }
            if (collection.FindChildWithQualifiedName(m_context, browseName) is not null)
            {
                throw new ArgumentException("The logical Resource BrowseName is already in use.", nameof(logical));
            }
            return xid;
        }

        private bool OwnsGroup()
        {
            return m_group.Parent is GroupCollectionState collection &&
                Owns(m_registry, collection, ReferenceTypeIds.Organizes) &&
                Owns(collection, m_group, ReferenceTypeIds.Organizes) &&
                collection.CollectionName?.Value == m_key.OwningCollection!.Name &&
                m_group.Xid?.Value == m_key.Xid &&
                m_key.MatchesBrowseName(m_group.BrowseName, m_context.NamespaceUris);
        }

        private bool Owns(NodeState parent, BaseInstanceState child, NodeId reference)
        {
            return ReferenceEquals(child.Parent, parent) &&
                child.ReferenceTypeId == reference &&
                ReferenceEquals(parent.FindChildWithQualifiedName(m_context, child.BrowseName), child);
        }

        private NodeId RequireConcrete(ExpandedNodeId concrete, ExpandedNodeId basis)
        {
            var type = ExpandedNodeId.ToNodeId(concrete, m_context.NamespaceUris);
            var baseType = ExpandedNodeId.ToNodeId(basis, m_context.NamespaceUris);
            return !type.IsNull && !baseType.IsNull && type != baseType && m_context.TypeTable.IsTypeOf(type, baseType)
                ? type
                : throw new ArgumentException("The admitted type must be a strict subtype.", nameof(concrete));
        }

        private QualifiedName EntityName(XRegistryEntityKey key)
        {
            return new(
                key.Identifier, (ushort)m_context.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri));
        }

        private void PrepareChild(BaseInstanceState child, NodeId id, QualifiedName name, NodeId reference)
        {
            NodeId prior = child.NodeId;
            child.NodeId = id;
            child.BrowseName = name;
            child.SymbolicName = name.Name!;
            child.ReferenceTypeId = reference;
            m_context.AssignInstanceChildNodeIds(child, prior);
        }

        private void RequireNewId(NodeId id, HashSet<NodeId>? pending = null)
        {
            if (id.IsNull ||
                string.IsNullOrEmpty(m_context.NamespaceUris.GetString(id.NamespaceIndex)) ||
                m_nodes.ContainsKey(id) ||
                pending?.Add(id) == false)
            {
                throw new ArgumentException("A distinct assigned instance NodeId is required.", nameof(id));
            }
        }

        /// <summary>
        /// The exact key and instance identity supplied independently by the staging caller.
        /// </summary>
        internal sealed record VersionPlacement(XRegistryEntityKey Key, NodeId NodeId);

        /// <summary>
        /// An unpublished native local payload. Its logical identity does not depend on default selection.
        /// </summary>
        internal sealed class Payload(
            ISystemContext context, XRegistryEntityKey key, ResourceState logical, ResourceVersionsState folder,
            Dictionary<XRegistryEntityKey, ResourceState> versions, XRegistryEntityKey? designatedDefault)
        {
            /// <summary>
            /// Resolves the selected exact node from the staged assignments, without choosing a replacement default.
            /// </summary>
            public StatusCode ResolveExisting(XRegistryVersionSelection selection, out ResourceState? version)
            {
                if (selection is null)
                {
                    throw new ArgumentNullException(nameof(selection));
                }
                version = null;
                XRegistryEntityKey? wanted = selection.SelectsDefault ? designatedDefault : selection.Target;
                if (wanted is null ||
                    wanted.Parent != key ||
                    selection.ResolveExisting(wanted, out _) != StatusCodes.Good ||
                    !ReferenceEquals(logical.Versions, folder) ||
                    !versions.TryGetValue(wanted, out ResourceState? candidate) ||
                    !ReferenceEquals(candidate.Parent, folder))
                {
                    return StatusCodes.BadNotFound;
                }
                var children = new List<BaseInstanceState>();
                folder.GetChildren(context, children);
                if (!children.Exists(child => ReferenceEquals(child, candidate)))
                {
                    return StatusCodes.BadNotFound;
                }
                version = candidate;
                return StatusCodes.Good;
            }
        }

        private readonly ISystemContext m_context;
        private readonly RegistryState m_registry;
        private readonly GroupState m_group;
        private readonly XRegistryEntityKey m_key;
        private readonly IReadOnlyDictionary<NodeId, NodeState> m_nodes;
    }
}
