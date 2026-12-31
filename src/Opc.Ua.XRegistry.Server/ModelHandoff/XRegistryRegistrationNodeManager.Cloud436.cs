// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    public partial class XRegistryRegistrationNodeManager
    {
        /// <summary>
        /// Finds the registered Group collection for an exact Registry-scoped Model key.
        /// This server-side lookup does not authorize or perform registration.
        /// </summary>
        public async ValueTask<NodeId> FindGroupCollectionIdAsync(
            XRegistryCollectionKey key,
            CancellationToken cancellationToken = default)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }
            using OperationLease operation = BeginOperation(cancellationToken);
            await using (await EnterGateAsync(cancellationToken).ConfigureAwait(false))
            {
                if (m_registrationMount is not null)
                {
                    return FindMountedGroupCollection(key) is { } mounted ? mounted.NodeId : NodeId.Null;
                }
                return key == m_groupsKey && m_groupCollection is { } standalone
                    ? standalone.NodeId
                    : NodeId.Null;
            }
        }

        private XRegistryCollectionKey StandaloneGroupsKey =>
            m_groupsKey ?? throw new InvalidOperationException("The Registry has no standalone Group collection.");

        private XRegistryRegistrationModel StandaloneModel =>
            m_registrationModel ?? throw new InvalidOperationException("The Registry has no standalone Model.");

        private GroupCollectionState? FindMountedGroupCollection(XRegistryCollectionKey key)
        {
            return m_mountedGroups is { } mounted &&
                mounted.TryGetValue(key, out NodeId id) &&
                Find(id) is GroupCollectionState { Parent: RegistryState registry } collection &&
                ReferenceEquals(registry, m_registry) &&
                collection.ReferenceTypeId == ReferenceTypeIds.Organizes &&
                collection.BrowseName == new QualifiedName(key.Name, registry.BrowseName.NamespaceIndex) &&
                collection.CollectionName?.Value == key.Name
                    ? collection
                    : null;
        }

        private NodeId MountedEntityNodeId(XRegistryEntityKey key, string suffix = "")
        {
            return new("xregistry-local/" + Uri.EscapeDataString(m_registryId) + key.Xid + suffix,
                m_registry!.NodeId.NamespaceIndex);
        }

        private static string[] RegistrationNamespaces(XRegistryServerOptions? options)
        {
            string model = XRegistryWellKnown.XRegistryNamespaceUri;
            string domain = options?.RegistryNamespaceUri ?? model;
            return string.Equals(domain, model, StringComparison.Ordinal) ? [model] : [domain, model];
        }

        private void BindRegistrationTypes(RegistryState registry)
        {
            XRegistryRegistrationModel model = StandaloneModel;
            registry.TypeDefinitionId = RequireRegistrationType(
                model.RegistryType, ObjectTypeIds.RegistryType);
            m_groupType = RequireRegistrationType(model.GroupType, ObjectTypeIds.GroupType);
            m_resourceType = RequireRegistrationType(model.ResourceType, ObjectTypeIds.ResourceType);
            _ = RequireRegistrationType(model.VersionsType, ObjectTypeIds.ResourceVersionsType);
        }

        private static void ValidateMountedInstance(RegistryState registry)
        {
            if (registry.GetType() == typeof(RegistryState) ||
                registry.Parent is not BaseObjectState ||
                registry.ReferenceTypeId != ReferenceTypeIds.HasComponent)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The mounted Registry must be a generated concrete facility component.");
            }
        }

        private void BindMountedRegistry(XRegistryRegistrationMount mount, ushort namespaceIndex)
        {
            NodeId type = RequireRegistrationType(mount.RegistryType, ObjectTypeIds.RegistryType);
            var id = ExpandedNodeId.ToNodeId(mount.RegistryNodeId, SystemContext.NamespaceUris);
            if (id.IsNull ||
                Find(id) is not RegistryState registry ||
                id.NamespaceIndex != namespaceIndex ||
                registry.BrowseName.NamespaceIndex != namespaceIndex ||
                registry.TypeDefinitionId != type ||
                registry.Parent is not BaseObjectState facility ||
                !ReferenceEquals(Find(facility.NodeId), facility) ||
                !ReferenceEquals(facility.FindChild(SystemContext, registry.BrowseName), registry))
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The mounted Registry must be the configured concrete component of an owned facility.");
            }
            if (registry.RegistryId?.Value != m_registryId ||
                registry.Xid?.Value != m_registryKey.Xid ||
                registry.SpecVersion?.Value != m_specVersion ||
                registry.Epoch is null ||
                registry.Capabilities is null ||
                registry.Model is null)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The mounted Registry must supply its committed identity, edition, Epoch and Registry files.");
            }
            if (registry.CreateGroup is not null || registry.GetOrCreateGroup is not null)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "A facility mount does not support standalone group registration Methods.");
            }

            var groups = new Dictionary<XRegistryCollectionKey, NodeId>();
            foreach (string name in mount.GroupCollections)
            {
                if (string.IsNullOrEmpty(name))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        "A mounted Group collection key cannot be empty.");
                }
                var key = XRegistryCollectionKey.ForGroups(m_registryKey, name);
                var browseName = new QualifiedName(name, namespaceIndex);
                if (registry.FindChild(SystemContext, browseName) is not GroupCollectionState collection ||
                    !ReferenceEquals(collection.Parent, registry) ||
                    collection.BrowseName != browseName ||
                    collection.CollectionName?.Value != key.Name ||
                    collection.ReferenceTypeId != ReferenceTypeIds.Organizes ||
                    collection.NodeId.IsNull ||
                    !ReferenceEquals(Find(collection.NodeId), collection) ||
                    !groups.TryAdd(key, collection.NodeId))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        $"The mounted Registry has no unique owned Group collection '{browseName}'.");
                }
            }
            var children = new List<BaseInstanceState>();
            registry.GetChildren(SystemContext, children);
            if (groups.Count == 0 ||
                children.FindAll(static child => child is GroupCollectionState).Count != groups.Count)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The mounted Group collection keys must cover the Registry's declared Group collections.");
            }

            m_mountedGroups = groups;
            m_registry = registry;
        }

        private NodeId RequireRegistrationType(ExpandedNodeId declaration, ExpandedNodeId basis)
        {
            var type = ExpandedNodeId.ToNodeId(declaration, SystemContext.NamespaceUris);
            var baseType = ExpandedNodeId.ToNodeId(basis, SystemContext.NamespaceUris);
            if (type.IsNull ||
                baseType.IsNull ||
                type == baseType ||
                Find(type) is not BaseObjectTypeState { IsAbstract: false } ||
                !SystemContext.TypeTable.IsTypeOf(type, baseType))
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError,
                        $"Registration requires an owned concrete subtype of '{basis}'.");
            }
            return type;
        }

        private bool IsEntityIdentifier(string identifier)
        {
            try
            {
                _ = XRegistryEntityKey.CreateGroup(StandaloneGroupsKey, identifier);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private NodeId NextInstanceId()
        {
            return new(m_nextInstanceId++, (ushort)SystemContext.NamespaceUris.GetIndex(m_namespaceUri));
        }

        private void AttachRegistrationGroup(string groupId, GroupState group)
        {
            var groupKey = XRegistryEntityKey.CreateGroup(StandaloneGroupsKey, groupId);
            var resources = XRegistryCollectionKey.ForResources(groupKey, m_resourcesAttributeName);
            RegistryState registry = m_registry!;
            GroupCollectionState groups = m_groupCollection!;
            var projection = new XRegistryGroupProjection(SystemContext, registry, m_registryKey);
            projection.AddGroup(groupKey, groups, group, NextInstanceId(), new LocalizedText(groupId), 1u);
            bool attached = false;
            try
            {
                var resourceProjection = new XRegistryResourceProjection(SystemContext, registry, m_registryKey,
                    group, groupKey, PredefinedNodes);
                var name = new QualifiedName(resources.Name,
                    (ushort)SystemContext.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri));
                resourceProjection.AddCollection(resources, NextInstanceId(), name);
                attached = true;
            }
            finally
            {
                if (!attached)
                {
                    groups.RemoveChild(group);
                }
            }
        }

        private (ResourceState Logical, ResourceState Exact) AttachFirstRegistrationVersion(
            GroupState group, string resourceId, string versionId)
        {
            var groupKey = XRegistryEntityKey.CreateGroup(StandaloneGroupsKey, GroupIdOf(group));
            var resources = XRegistryCollectionKey.ForResources(groupKey, m_resourcesAttributeName);
            var children = new List<BaseInstanceState>();
            group.GetChildren(SystemContext, children);
            ResourceCollectionState collection = children.Find(child => child is ResourceCollectionState folder &&
                folder.CollectionName?.Value == resources.Name) as ResourceCollectionState ??
                throw new InvalidOperationException("The owning Group has no admitted Resource collection.");
            var placement = XRegistryResourcePlacement.ForPayload(
                resources, StandaloneModel.ResourceType, StandaloneModel.VersionsType);
            XRegistryEntityKey key = placement.CreateResource(resourceId);
            var exactKey = XRegistryEntityKey.CreateVersion(key, versionId);
            ResourceState logical = SystemContext.CreateInstanceOfResourceType(collection);
            logical.TypeDefinitionId = m_resourceType;
            var projection = new XRegistryResourceProjection(SystemContext, m_registry!, m_registryKey,
                group, groupKey, PredefinedNodes);
            XRegistryResourceProjection.Payload result = projection.AddPayload(
                placement, key, collection, logical, NextInstanceId(), NextInstanceId(),
                [new(exactKey, NextInstanceId())], designatedDefault: null);
            if (result.ResolveExisting(XRegistryVersionSelection.ForExact(key, versionId), out ResourceState? exact) !=
                StatusCodes.Good ||
                exact is null)
            {
                collection.RemoveChild(logical);
                throw new InvalidOperationException("The exact Version did not attach to its native Versions folder.");
            }
            logical.DisplayName = new LocalizedText(resourceId);
            exact.DisplayName = new LocalizedText(versionId);
            return (logical, exact);
        }

        private readonly XRegistryRegistrationModel? m_registrationModel;
        private readonly XRegistryRegistrationMount? m_registrationMount;
        private readonly XRegistryEntityKey m_registryKey;
        private readonly XRegistryCollectionKey? m_groupsKey;
        private Dictionary<XRegistryCollectionKey, NodeId>? m_mountedGroups;
        private GroupCollectionState? m_groupCollection;
        private NodeId m_groupType;
        private NodeId m_resourceType;
    }
}
