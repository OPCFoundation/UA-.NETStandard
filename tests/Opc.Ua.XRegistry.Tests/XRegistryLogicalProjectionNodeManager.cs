// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
#if XREGISTRY_CLOUD436_REGISTRATION
using NUnit.Framework;
#endif
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
#if XREGISTRY_CLOUD436_REGISTRATION
    /// <summary>
    /// Hosts the remote fixture via the native Registration manager and generated collection graph.
    /// </summary>
    internal sealed class XRegistryLogicalProjectionNodeManager(
        INodeProviderContext context, ApplicationConfiguration configuration, string groupId, string resourceId)
        : RegistrationTestOwner(context, configuration, new XRegistryServerOptions())
    {
        /// <summary>
        /// Gets the indexed native logical Resource used by the remote client fixture.
        /// </summary>
        public ResourceState? LogicalResource { get; private set; }

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition.OnActivated((_, ct) => CreateNativeGraphAsync(ct));
        }

        private async ValueTask CreateNativeGraphAsync(CancellationToken ct)
        {
            ushort ns = (ushort)SystemContext.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            var rootId = new NodeId(XRegistryWellKnown.RegistryObject, ns);
            var root = (RegistryState)Find(rootId)!;
            var call = new NodeCallbackContext(SystemContext, ct);
            CreateGroupMethodStateResult createdGroup = await root.CreateGroup!.OnCall!(
                call, root.CreateGroup, rootId, groupId).ConfigureAwait(false);
            Assert.That(createdGroup.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var group = (GroupState)Find(createdGroup.GroupNodeId)!;
            CreateResourceMethodStateResult createdResource = await group.CreateResource!.OnCall!(
                call, group.CreateResource, group.NodeId, resourceId, "1", false).ConfigureAwait(false);
            Assert.That(createdResource.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var exact = (ResourceState)Find(createdResource.ResourceNodeId)!;
            Assert.That(exact.Parent, Is.TypeOf<ResourceVersionsState>());
            LogicalResource = (ResourceState)((ResourceVersionsState)exact.Parent!).Parent!;
            Assert.That(LogicalResource.Parent, Is.TypeOf<ResourceCollectionState>());
            var resources = (ResourceCollectionState)LogicalResource.Parent!;
            Assert.That(resources.Parent, Is.SameAs(group));
            Assert.That(group.Parent, Is.TypeOf<GroupCollectionState>());
            Assert.That(((GroupCollectionState)group.Parent!).Parent, Is.SameAs(root));
        }
    }
#else
    /// <summary>
    /// Hosts the real <see cref="XRegistryProjectionEngine"/> in a live server so that the logical
    /// Resource shape (Group, Resource, Versions, FileType methods) is browseable over a real session.
    /// </summary>
    internal sealed class XRegistryLogicalProjectionNodeManager : AsyncCustomNodeManager
    {
        public XRegistryLogicalProjectionNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            string groupId,
            string resourceId)
            : base(
                server.AsNodeProviderContext(),
                configuration,
                server.Telemetry.CreateLogger<XRegistryLogicalProjectionNodeManager>(),
                XRegistryWellKnown.XRegistryNamespaceUri)
        {
            m_groupId = groupId;
            m_resourceId = resourceId;
        }

        /// <summary>
        /// Gets the projected logical Resource node once the address space is created.
        /// </summary>
        public ResourceState? LogicalResource { get; private set; }

        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            definition
                .AddNodes(static context => new NodeStateCollection().AddOpcUaXRegistry(context))
                .Configure((_, ct) => ProjectAsync(ct));
        }

        /// <summary>
        /// Adds the test registry and attaches the projection engine to it.
        /// </summary>
        private async ValueTask ProjectAsync(CancellationToken cancellationToken)
        {
            ushort ns = (ushort)Server.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            var registry = new RegistryState(null)
            {
                NodeId = new NodeId(XRegistryWellKnown.RegistryObject, ns),
                BrowseName = new QualifiedName("TestRegistry", ns),
                DisplayName = new LocalizedText("TestRegistry"),
                TypeDefinitionId = new NodeId(ObjectTypes.RegistryType, ns)
            };
            registry.AddXid(SystemContext)
                .AddCreateGroup(SystemContext)
                .AddGetOrCreateGroup(SystemContext)
                .AddLabels(SystemContext);
            registry.Xid!.Value = "/";

            var context = new XRegistryProjectionContext(
                SystemContext,
                Server.NamespaceUris,
                ns,
                async (node, ct) =>
                {
                    await AddressSpace.AddNodeAsync(node, ct).ConfigureAwait(false);
                    if (node is ResourceState resource && resource.Versions is not null)
                    {
                        LogicalResource = resource;
                    }
                },
                async (nodeId, ct) => await AddressSpace.RemoveNodeAsync(nodeId, ct).ConfigureAwait(false),
                (ctx, operation) => ServiceResult.Good);
            m_engine = new XRegistryProjectionEngine(
                context,
                new Strategy(ns, m_groupId, m_resourceId),
                "TestRegistry");

            await AddressSpace.AddNodeAsync(registry, cancellationToken).ConfigureAwait(false);
            await m_engine.AttachAsync(registry, cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            m_engine?.Dispose();
            m_engine = null;
            await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_engine?.Dispose();
                m_engine = null;
            }
            base.Dispose(disposing);
        }

        private XRegistryProjectionEngine? m_engine;
        private readonly string m_groupId;
        private readonly string m_resourceId;

        private sealed class Strategy : IXRegistryVersionedProjectionStrategy
        {
            public Strategy(ushort ns, string groupId, string resourceId)
            {
                m_ns = ns;
                Current = new Snapshot(groupId, resourceId);
            }

            public IXRegistryProjectionSnapshot Current { get; }

            public GroupState CreateGroupNode(BaseObjectState registryNode, IXRegistryProjectionGroup group)
            {
                return new GroupState(registryNode)
                {
                    TypeDefinitionId = new NodeId(ObjectTypes.GroupType, m_ns)
                };
            }

            public ResourceState CreateResourceNode(GroupState groupNode, IXRegistryProjectionResource resource)
            {
                return new ResourceState(groupNode)
                {
                    TypeDefinitionId = new NodeId(ObjectTypes.ResourceType, m_ns)
                };
            }

            public void ConfigureGroupNode(GroupState node, IXRegistryProjectionGroup group)
            {
            }

            public void ConfigureResourceNode(ResourceState node, IXRegistryProjectionResource resource)
            {
            }

            public IXRegistryProjectedResourceFile? CreateResourceFile(
                ResourceState node,
                IXRegistryProjectionResource resource)
            {
                return null;
            }

            public ValueTask<IXRegistryProjectionGroup?> CreateGroupAsync(string groupId, CancellationToken ct)
            {
                return new ValueTask<IXRegistryProjectionGroup?>((IXRegistryProjectionGroup?)null);
            }

            public ValueTask<(IXRegistryProjectionGroup Group, bool Created)> GetOrCreateGroupAsync(
                string groupId,
                CancellationToken ct)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported);
            }

            public ValueTask<IXRegistryProjectionResource?> CreateResourceAsync(
                string groupId,
                string resourceId,
                CancellationToken ct)
            {
                return new ValueTask<IXRegistryProjectionResource?>((IXRegistryProjectionResource?)null);
            }

            public ValueTask<(IXRegistryProjectionResource Resource, bool Created)> GetOrCreateResourceAsync(
                string groupId,
                string resourceId,
                CancellationToken ct)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported);
            }

            public ValueTask<IXRegistryProjectionResource?> CreateResourceAsync(
                string groupId,
                string resourceId,
                string versionId,
                CancellationToken ct)
            {
                return new ValueTask<IXRegistryProjectionResource?>((IXRegistryProjectionResource?)null);
            }

            public ValueTask<(IXRegistryProjectionResource Resource, bool Created)> GetOrCreateResourceAsync(
                string groupId,
                string resourceId,
                string versionId,
                CancellationToken ct)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported);
            }

            public ValueTask<ServiceResult> DeleteGroupAsync(string groupId, long? epoch, CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> DeleteResourceAsync(
                string groupId,
                string resourceId,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> DeleteProjectedEntityAsync(
                string groupId,
                string resourceId,
                string versionId,
                bool deleteLogicalResource,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> AddRegistryLabelAsync(
                string key,
                string value,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> RemoveRegistryLabelAsync(string key, long? epoch, CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> AddGroupLabelAsync(
                string groupId,
                string key,
                string value,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> RemoveGroupLabelAsync(
                string groupId,
                string key,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> AddResourceLabelAsync(
                string groupId,
                string resourceId,
                string key,
                string value,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> RemoveResourceLabelAsync(
                string groupId,
                string resourceId,
                string key,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> AddVersionLabelAsync(
                string groupId,
                string resourceId,
                string versionId,
                string key,
                string value,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> RemoveVersionLabelAsync(
                string groupId,
                string resourceId,
                string versionId,
                string key,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> AddResourceMetaLabelAsync(
                string groupId,
                string resourceId,
                string key,
                string value,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            public ValueTask<ServiceResult> RemoveResourceMetaLabelAsync(
                string groupId,
                string resourceId,
                string key,
                long? epoch,
                CancellationToken ct)
            {
                return NotSupported();
            }

            private static ValueTask<ServiceResult> NotSupported()
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadNotSupported));
            }

            private readonly ushort m_ns;
        }

        private sealed class Snapshot : IXRegistryProjectionSnapshot
        {
            public Snapshot(string groupId, string resourceId)
            {
                Groups = [new Group(groupId, [new ProjectedVersion(groupId, resourceId)])];
            }

            public ImmutableSortedDictionary<string, string> Labels { get; } =
                ImmutableSortedDictionary<string, string>.Empty;

            public IEnumerable<IXRegistryProjectionGroup> Groups { get; }
        }

        private sealed class Group : IXRegistryProjectionGroup
        {
            public Group(string groupId, IEnumerable<IXRegistryProjectionResource> resources)
            {
                GroupId = groupId;
                Resources = resources;
            }

            public string GroupId { get; }

            public string Xid => "/groups/" + GroupId;

            public string Name => GroupId;

            public string Description => string.Empty;

            public long Epoch => 1;

            public ImmutableSortedDictionary<string, string> Labels { get; } =
                ImmutableSortedDictionary<string, string>.Empty;

            public IEnumerable<IXRegistryProjectionResource> Resources { get; }
        }

        private sealed class ProjectedVersion : IXRegistryProjectionResource, IXRegistryProjectionResourceMeta
        {
            public ProjectedVersion(string groupId, string resourceId)
            {
                GroupId = groupId;
                ResourceId = resourceId;
            }

            public string GroupId { get; }

            public string ResourceId { get; }

            public string VersionId => "1";

            public string Xid => $"/groups/{GroupId}/resources/{ResourceId}/versions/1";

            public string Name => ResourceId;

            public string Description => string.Empty;

            public string Format => "json";

            public string ContentType => "application/json";

            public long Epoch => 1;

            public DateTime CreatedAt => s_created;

            public DateTime ModifiedAt => s_created;

            public ImmutableSortedDictionary<string, string> Labels { get; } =
                ImmutableSortedDictionary<string, string>.Empty;

            public long MetaEpoch => 1;

            public ImmutableSortedDictionary<string, string> MetaLabels { get; } =
                ImmutableSortedDictionary<string, string>.Empty;

            public DateTime MetaCreatedAt => s_created;

            public DateTime MetaModifiedAt => s_created;

            public bool IsDefaultVersion => true;

            private static readonly DateTime s_created = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }
    }
#endif
}
