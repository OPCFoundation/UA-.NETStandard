// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Projects committed Registry and Group identities into a generated node graph.
    /// Does not allocate identifiers, select or authorize records, or publish nodes.
    /// The caller serializes graph construction and supplies instance NodeIds.
    /// </summary>
    internal sealed class XRegistryGroupProjection
    {
        /// <summary>
        /// Binds the materialized Registry to its committed scope key.
        /// </summary>
        public XRegistryGroupProjection(ISystemContext context, RegistryState registry, XRegistryEntityKey key)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            m_registry = registry ?? throw new ArgumentNullException(nameof(registry));
            if (key is null || key.Role != XRegistryEntityRole.Registry)
            {
                throw new ArgumentException("Expected a Registry scope key.", nameof(key));
            }
            if (registry.NodeId.IsNull)
            {
                throw new ArgumentException("The Registry needs a committed NodeId.", nameof(registry));
            }
            if (context.NodeIdFactory is null || context.TypeTable is null)
            {
                throw new ArgumentException("The host must supply a child NodeId factory and type table.",
                    nameof(context));
            }
            m_key = key;
            int ns = context.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            if (ns < 0 || ns > ushort.MaxValue)
            {
                throw new InvalidOperationException("The xRegistry namespace must be registered before projection.");
            }
            m_namespaceIndex = (ushort)ns;
        }

        /// <summary>
        /// Writes existing mandatory declarations from committed facts without synthesizing children or counters.
        /// </summary>
        public void ApplyRegistry(string specVersion, uint epoch)
        {
            if (string.IsNullOrEmpty(specVersion))
            {
                throw new ArgumentException("The committed SpecVersion must be supplied.", nameof(specVersion));
            }
            PropertyState<string> version = Require(m_registry.SpecVersion, BrowseNames.SpecVersion);
            PropertyState<string> xid = Require(m_registry.Xid, BrowseNames.Xid);
            PropertyState<uint> counter = RequireRegistryEpoch(m_registry);
            version.Value = specVersion;
            xid.Value = m_key.Xid;
            counter.Value = epoch;
        }

        /// <summary>
        /// Creates one supported Group collection. The optional domain BrowseName is not the Model key.
        /// This default projection uses Organizes; domain-defined reference overrides are not inferred.
        /// </summary>
        public GroupCollectionState AddCollection(
            XRegistryCollectionKey key,
            NodeId nodeId,
            QualifiedName browseName = default)
        {
            if (key is null || key.Owner != m_key)
            {
                throw new ArgumentException("The Group collection must belong to this Registry.", nameof(key));
            }
            if (browseName.IsNull)
            {
                browseName = new QualifiedName(key.Name, m_namespaceIndex);
            }
            if (string.IsNullOrEmpty(browseName.Name) ||
                string.IsNullOrEmpty(m_context.NamespaceUris.GetString(browseName.NamespaceIndex)))
            {
                throw new ArgumentException("The collection BrowseName must be qualified.", nameof(browseName));
            }
            ValidateNewChild(m_registry, nodeId, browseName, key.Name);

            GroupCollectionState collection = m_context.CreateInstanceOfGroupCollectionType(m_registry);
            Require(collection.CollectionName, BrowseNames.CollectionName).Value = key.Name;
            PrepareChild(collection, nodeId, browseName, new LocalizedText(browseName.Name));
            m_registry.AddChild(collection);
            return collection;
        }

        /// <summary>
        /// Attaches a domain-selected concrete Group through its already projected owning collection.
        /// An optional Group Epoch is populated only when the caller provides its committed value.
        /// </summary>
        public void AddGroup(
            XRegistryEntityKey key,
            GroupCollectionState collection,
            GroupState group,
            NodeId nodeId,
            LocalizedText displayName,
            uint? epoch = null)
        {
            if (key is null ||
                key.Role != XRegistryEntityRole.Group ||
                key.OwningCollection is not { } owningCollection ||
                owningCollection.Owner != m_key)
            {
                throw new ArgumentException("Expected a Group key in this Registry.", nameof(key));
            }
            if (collection is null ||
                !ReferenceEquals(collection.Parent, m_registry) ||
                collection.ReferenceTypeId != ReferenceTypeIds.Organizes ||
                !GetChildren(m_registry).Exists(child => ReferenceEquals(child, collection)) ||
                !string.Equals(collection.CollectionName?.Value, owningCollection.Name, StringComparison.Ordinal))
            {
                throw new ArgumentException("The actual folder must represent the owning Group collection.",
                    nameof(collection));
            }
            if (group is null || !ReferenceEquals(group.Parent, collection))
            {
                throw new ArgumentException("Expected a Group prepared for its actual collection.", nameof(group));
            }
            NodeId groupType = ExpandedNodeId.ToNodeId(ObjectTypeIds.GroupType, m_context.NamespaceUris);
            if (group.TypeDefinitionId.IsNull ||
                group.TypeDefinitionId == groupType ||
                !m_context.TypeTable.IsTypeOf(group.TypeDefinitionId, groupType))
            {
                throw new ArgumentException("The Group must use a known strict subtype of GroupType.", nameof(group));
            }

            var browseName = new QualifiedName(key.Identifier, m_namespaceIndex);
            ValidateNewChild(collection, nodeId, browseName);
            PropertyState<string> xid = Require(group.Xid, BrowseNames.Xid);
            if (!epoch.HasValue && group.Epoch is not null)
            {
                throw new ArgumentException("An exposed Group Epoch requires a committed value.", nameof(epoch));
            }
            PrepareChild(group, nodeId, browseName, displayName);
            if (epoch is uint value)
            {
                group.AddEpoch(m_context);
                Require(group.Epoch, BrowseNames.Epoch).Value = value;
            }
            xid.Value = key.Xid;
            collection.AddChild(group);
        }

        /// <summary>
        /// Requires the Registry Epoch already generated by the target Registry factory.
        /// </summary>
        public static PropertyState<uint> RequireRegistryEpoch(RegistryState registry)
        {
            return Require(registry.Epoch, BrowseNames.Epoch);
        }

        private List<BaseInstanceState> GetChildren(NodeState owner)
        {
            List<BaseInstanceState> children = [];
            owner.GetChildren(m_context, children);
            return children;
        }

        private void ValidateNewChild(
            NodeState owner,
            NodeId nodeId,
            QualifiedName browseName,
            string? collectionName = null)
        {
            if (nodeId.IsNull || nodeId == owner.NodeId || nodeId == m_registry.NodeId)
            {
                throw new ArgumentException("A distinct committed instance NodeId is required.", nameof(nodeId));
            }
            foreach (BaseInstanceState child in GetChildren(owner))
            {
                if (child.NodeId == nodeId ||
                    child.BrowseName == browseName ||
                    (collectionName is not null &&
                        child is GroupCollectionState collection &&
                        (RegistryTextFolding.UnicodeTextComparer.Equals(child.BrowseName.Name, browseName.Name) ||
                            string.Equals(collection.CollectionName?.Value, collectionName, StringComparison.Ordinal))))
                {
                    throw new InvalidOperationException("The projected child identity is already in use.");
                }
            }
        }

        private void PrepareChild(
            BaseInstanceState child,
            NodeId nodeId,
            QualifiedName browseName,
            LocalizedText displayName)
        {
            string symbolicName = browseName.Name ??
                throw new ArgumentException("The child BrowseName needs a name.", nameof(browseName));
            NodeId previousId = child.NodeId;
            child.NodeId = nodeId;
            child.SymbolicName = symbolicName;
            child.BrowseName = browseName;
            child.DisplayName = displayName;
            child.ReferenceTypeId = ReferenceTypeIds.Organizes;
            m_context.AssignInstanceChildNodeIds(child, previousId);
        }

        private static PropertyState<T> Require<T>(PropertyState<T>? property, string name)
        {
            return property ?? throw new InvalidOperationException($"The generated node lacks {name}.");
        }

        private readonly ISystemContext m_context;
        private readonly RegistryState m_registry;
        private readonly XRegistryEntityKey m_key;
        private readonly ushort m_namespaceIndex;
    }
}
