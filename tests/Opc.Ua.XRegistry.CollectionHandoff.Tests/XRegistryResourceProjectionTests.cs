// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.CollectionHandoff.Tests
{
    /// <summary>
    /// Checks admitted local payload identity against generated Cloud436 nodes without installing a server.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    public sealed class XRegistryResourceProjectionTests
    {
        /// <summary>
        /// Logical and exact nodes with equal leaf names retain their own paths, even when selected as default.
        /// </summary>
        [Test]
        [Property("CTT structural prerequisites", "XREG-CTT-082, XREG-CTT-085, XREG-CTT-086, XREG-CTT-087")]
        public void LogicalAndExactPayloadIdentityRemainDistinctWhenSelectingTheDefault()
        {
            var f = new Fixture();
            ResourceState logical = f.NewLogical(f.Collection);
            var other = XRegistryEntityKey.CreateVersion(f.ResourceKey, "first");
            XRegistryResourceProjection.Payload result = f.Projection.AddPayload(
                f.Placement, f.ResourceKey, f.Collection, logical, f.Id(5), f.Id(6),
                [new(other, f.Id(7)), new(f.ExactKey, f.Id(8))], f.ExactKey);

            Assert.That(result.ResolveExisting(XRegistryVersionSelection.ForDefault(f.ResourceKey), out var selected),
                Is.EqualTo(StatusCodes.Good));
            Assert.That(selected, Is.Not.Null);
            Assert.That(result.ResolveExisting(
                XRegistryVersionSelection.ForExact(f.ResourceKey, "leaf"), out ResourceState? exact),
                Is.EqualTo(StatusCodes.Good));
            Assert.That(exact, Is.SameAs(selected));
            Assert.That(result.ResolveExisting(
                XRegistryVersionSelection.ForExact(f.ResourceKey, "first"), out ResourceState? first),
                Is.EqualTo(StatusCodes.Good));
            Assert.That(first!.NodeId, Is.EqualTo(f.Id(7)));
            Assert.That(first, Is.Not.SameAs(selected));

            ResourceVersionsState folder = logical.Versions!;
            Assert.That(f.Collection.Parent, Is.SameAs(f.Group));
            Assert.That(f.Collection.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(f.Collection.CollectionName!.Value, Is.EqualTo("documents"));
            Assert.That(f.Collection.BrowseName.Name, Is.EqualTo("Published documents"));
            Assert.That(logical.Parent, Is.SameAs(f.Collection));
            Assert.That(logical.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(folder.Parent, Is.SameAs(logical));
            Assert.That(folder.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
            Assert.That(folder.TypeDefinitionId, Is.EqualTo(f.VersionsType));
            Assert.That(exact!.Parent, Is.SameAs(folder));
            Assert.That(exact.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(exact.TypeDefinitionId, Is.EqualTo(logical.TypeDefinitionId));
            Assert.That(logical.BrowseName, Is.EqualTo(new QualifiedName("leaf", f.Model)));
            Assert.That(exact.BrowseName, Is.EqualTo(logical.BrowseName));
            Assert.That(logical.NodeId, Is.EqualTo(f.Id(5)));
            Assert.That(exact.NodeId, Is.EqualTo(f.Id(8)));
            Assert.That(logical.Xid!.Value, Is.EqualTo("/devices/pump/documents/leaf"));
            Assert.That(exact.Xid!.Value, Is.EqualTo("/devices/pump/documents/leaf/versions/leaf"));
            Assert.That(logical.VersionId!.Value, Is.EqualTo(exact.BrowseName.Name));
            Assert.That(exact.VersionId, Is.Null);
            Assert.That(exact.Versions, Is.Null);
            Assert.That(exact.MetaEpoch, Is.Null);
        }

        /// <summary>
        /// The owner can publish and withdraw other nodes between attempts. A refused placement
        /// must leave the candidate ids free for the next attempt.
        /// </summary>
        [Test]
        public void PlacementObservesLiveNodeIdsAndDoesNotReserveFailedCandidates()
        {
            var f = new Fixture();
            ResourceState logical = f.NewLogical(f.Collection);
            var dynamicNode = new BaseObjectState(null) { NodeId = f.Id(7) };
            f.Nodes.Add(dynamicNode.NodeId, dynamicNode);

            Assert.That(() => f.Projection.AddPayload(f.Placement, f.ResourceKey, f.Collection,
                logical, f.Id(5), f.Id(6), [new(f.ExactKey, f.Id(7))], f.ExactKey), Throws.ArgumentException);
            Assert.That(logical.Versions, Is.Null);
            Assert.That(() => f.Projection.AddProxy(f.ResourceKey, f.Collection,
                logical, f.Group.Xid!.NodeId, f.PortableResourceType), Throws.ArgumentException);
            Assert.That(f.Nodes[dynamicNode.NodeId], Is.SameAs(dynamicNode));

            f.Nodes.Remove(dynamicNode.NodeId);
            XRegistryResourceProjection.Payload result = f.Projection.AddPayload(
                f.Placement, f.ResourceKey, f.Collection, logical, f.Id(5), f.Id(6),
                [new(f.ExactKey, f.Id(7))], f.ExactKey);
            Assert.That(result.ResolveExisting(XRegistryVersionSelection.ForDefault(f.ResourceKey), out var exact),
                Is.EqualTo(StatusCodes.Good));
            Assert.That(exact!.NodeId, Is.EqualTo(dynamicNode.NodeId));
        }

        /// <summary>
        /// A staged federation Proxy has the local logical identity, not a local version of the remote Resource.
        /// </summary>
        [Test]
        [Property("CTT structural prerequisites", "XREG-CTT-076, XREG-CTT-082")]
        public void ProxyUsesTheOwningCollectionAndHasNoLocalVersion()
        {
            var f = new Fixture();
            ResourceState proxy = f.NewLogical(f.Collection);
            var remote = new ExpandedNodeId("remote-logical", "urn:test:remote");
            proxy.AddExternalReference(f.Context).ExternalReference!.Value = remote;

            f.Projection.AddProxy(f.ResourceKey, f.Collection, proxy, f.Id(5), f.PortableResourceType);

            var children = new List<BaseInstanceState>();
            f.Collection.GetChildren(f.Context, children);
            Assert.That(children, Does.Contain(proxy));
            Assert.That(f.Collection.Parent, Is.SameAs(f.Group));
            Assert.That(f.Collection.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(proxy.Parent, Is.SameAs(f.Collection));
            Assert.That(proxy.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes));
            Assert.That(proxy.NodeId, Is.EqualTo(f.Id(5)));
            Assert.That(proxy.TypeDefinitionId, Is.EqualTo(f.ResourceType));
            Assert.That(proxy.BrowseName, Is.EqualTo(new QualifiedName(f.ResourceKey.Identifier, f.Model)));
            Assert.That(proxy.Xid!.Value, Is.EqualTo("/devices/pump/documents/leaf"));
            Assert.That(proxy.ExternalReference!.Value, Is.EqualTo(remote));
            children.Clear();
            proxy.GetChildren(f.Context, children);
            Assert.That(children.Exists(child => child is ResourceVersionsState or ResourceState), Is.False);
            Assert.That(proxy.VersionId, Is.Null);
        }

        /// <summary>
        /// A lookalike folder, exact identity or prebuilt local Version layout cannot be attached as a Proxy.
        /// </summary>
        [Test]
        public void ProxyRejectsForeignParentAndLocalVersionFactsBeforeAttachment()
        {
            var f = new Fixture();
            var detached = f.Context.CreateInstanceOfResourceCollectionType(f.Group);
            detached.CollectionName!.Value = f.Collection.CollectionName!.Value;
            Assert.That(() => f.Projection.AddProxy(
                f.ResourceKey, detached, f.NewLogical(detached), f.Id(5), f.PortableResourceType),
                Throws.ArgumentException);

            ResourceState proxy = f.NewLogical(f.Collection);
            Assert.That(() => f.Projection.AddProxy(
                f.ExactKey, f.Collection, proxy, f.Id(5), f.PortableResourceType), Throws.ArgumentException);
            proxy.AddVersions(f.Context, f.Id(6));
            Assert.That(() => f.Projection.AddProxy(
                f.ResourceKey, f.Collection, proxy, f.Id(5), f.PortableResourceType), Throws.ArgumentException);

            var children = new List<BaseInstanceState>();
            f.Collection.GetChildren(f.Context, children);
            Assert.That(children.Exists(child => child is ResourceState), Is.False);
        }

        /// <summary>
        /// Cross-collection placement, foreign exact keys and ambiguous assigned NodeIds cannot attach a subtree.
        /// </summary>
        [Test]
        public void ForeignOwnershipAndDuplicateInstanceFactsRefuseBeforeAttachingAnything()
        {
            var f = new Fixture();
            ResourceState logical = f.NewLogical(f.Collection);
            var foreignCollection = XRegistryCollectionKey.ForResources(f.GroupKey, "other");
            var foreignResource = XRegistryEntityKey.CreateResource(foreignCollection, "leaf");
            var foreignVersion = XRegistryEntityKey.CreateVersion(foreignResource, "leaf");
            var foreignFolder = f.Context.CreateInstanceOfResourceCollectionType(f.Group);
            foreignFolder.CollectionName!.Value = f.Collection.CollectionName!.Value;

            Assert.That(() => f.Projection.AddPayload(f.Placement, f.ResourceKey, foreignFolder,
                f.NewLogical(foreignFolder), f.Id(5), f.Id(6), [new(f.ExactKey, f.Id(7))], f.ExactKey),
                Throws.ArgumentException);
            Assert.That(() => f.Projection.AddPayload(f.Placement, foreignResource, f.Collection,
                logical, f.Id(5), f.Id(6), [new(foreignVersion, f.Id(7))], foreignVersion), Throws.ArgumentException);
            Assert.That(() => f.Projection.AddPayload(f.Placement, f.ResourceKey, f.Collection,
                logical, f.Id(5), f.Id(6), [new(foreignVersion, f.Id(7))], null), Throws.ArgumentException);
            Assert.That(() => f.Projection.AddPayload(f.Placement, f.ResourceKey, f.Collection,
                logical, f.Id(5), f.Id(6), [new(f.ExactKey, f.Id(7))], foreignVersion), Throws.ArgumentException);
            Assert.That(() => f.Projection.AddPayload(f.Placement, f.ResourceKey, f.Collection,
                logical, f.Id(5), f.Id(6), [new(f.ExactKey, f.Id(5))], f.ExactKey), Throws.ArgumentException);
            Assert.That(() => f.Projection.AddPayload(f.Placement, f.ResourceKey, f.Collection,
                logical, f.Id(5), f.Id(6), [new(f.ExactKey, new NodeId(7u, ushort.MaxValue))], f.ExactKey),
                Throws.ArgumentException);
            Assert.That(logical.Versions, Is.Null);
            var children = new List<BaseInstanceState>();
            f.Collection.GetChildren(f.Context, children);
            Assert.That(children.Exists(child => child is ResourceState), Is.False);
        }

        /// <summary>
        /// No designation and a detached exact node never fall back to another Version.
        /// </summary>
        [Test]
        [Property("CTT structural prerequisites", "XREG-CTT-101")]
        public void UnavailableDefaultOrExactVersionDoesNotSubstitute()
        {
            var f = new Fixture();
            ResourceState logical = f.NewLogical(f.Collection);
            XRegistryResourceProjection.Payload result = f.Projection.AddPayload(
                f.Placement, f.ResourceKey, f.Collection, logical, f.Id(5), f.Id(6),
                [new(f.ExactKey, f.Id(7))], null);
            Assert.That(logical.VersionId, Is.Null);
            Assert.That(result.ResolveExisting(XRegistryVersionSelection.ForDefault(f.ResourceKey), out var missing),
                Is.EqualTo(StatusCodes.BadNotFound));
            Assert.That(missing, Is.Null);
            Assert.That(result.ResolveExisting(XRegistryVersionSelection.ForExact(f.ResourceKey, "Leaf"), out missing),
                Is.EqualTo(StatusCodes.BadNotFound));
            Assert.That(missing, Is.Null);

            var selection = XRegistryVersionSelection.ForExact(f.ResourceKey, "leaf");
            Assert.That(result.ResolveExisting(selection, out ResourceState? exact), Is.EqualTo(StatusCodes.Good));
            logical.Versions!.RemoveChild(exact!);
            Assert.That(result.ResolveExisting(selection, out missing), Is.EqualTo(StatusCodes.BadNotFound));
            Assert.That(missing, Is.Null);
        }

        private sealed class Fixture
        {
            public Fixture()
            {
                var namespaces = new NamespaceTable();
                Domain = namespaces.GetIndexOrAppend(kDomainUri);
                Model = namespaces.GetIndexOrAppend(XRegistryWellKnown.XRegistryNamespaceUri);
                var types = new TypeTable(namespaces);
                Context = new SystemContext(s_telemetry)
                {
                    NamespaceUris = namespaces,
                    NodeIdFactory = new InstanceIds(Domain),
                    TypeTable = types
                };
                types.AddSubtype(Opc.Ua.ObjectTypeIds.BaseObjectType, NodeId.Null);
                types.AddSubtype(Opc.Ua.ObjectTypeIds.FolderType, Opc.Ua.ObjectTypeIds.BaseObjectType);
                types.AddSubtype(Opc.Ua.ObjectTypeIds.FileType, Opc.Ua.ObjectTypeIds.BaseObjectType);
                ConcreteGroup = AddConcrete(types, ObjectTypeIds.GroupType, Opc.Ua.ObjectTypeIds.FolderType, 101);
                ResourceType = AddConcrete(types, ObjectTypeIds.ResourceType, Opc.Ua.ObjectTypeIds.FileType, 102);
                VersionsType = AddConcrete(
                    types, ObjectTypeIds.ResourceVersionsType, Opc.Ua.ObjectTypeIds.FolderType, 103);
                var root = Context.CreateInstanceOfRegistryType();
                root.NodeId = Id(1);
                var key = XRegistryEntityKey.CreateRegistry("fixture");
                var groups = XRegistryCollectionKey.ForGroups(key, "devices");
                GroupKey = XRegistryEntityKey.CreateGroup(groups, "pump");
                var grouped = new XRegistryGroupProjection(Context, root, key);
                grouped.ApplyRegistry("1.0", 1);
                GroupCollectionState parent = grouped.AddCollection(groups, Id(2));
                Group = Context.CreateInstanceOfGroupType(parent);
                Group.TypeDefinitionId = ConcreteGroup;
                grouped.AddGroup(GroupKey, parent, Group, Id(3), new LocalizedText("Pump"));
                Index(root);
                Projection = new XRegistryResourceProjection(Context, root, key, Group, GroupKey, Nodes);
                var resources = XRegistryCollectionKey.ForResources(GroupKey, "documents");
                Collection = Projection.AddCollection(
                    resources, Id(4), new QualifiedName("Published documents", Domain));
                Index(Collection);
                Placement = XRegistryResourcePlacement.ForPayload(
                    resources, PortableResourceType, new ExpandedNodeId(103u, kDomainUri));
                ResourceKey = Placement.CreateResource("leaf");
                ExactKey = XRegistryEntityKey.CreateVersion(ResourceKey, "leaf");
            }

            public ushort Domain { get; }
            public ushort Model { get; }
            public SystemContext Context { get; }
            public Dictionary<NodeId, NodeState> Nodes { get; } = [];
            public NodeId ConcreteGroup { get; }
            public NodeId ResourceType { get; }
            public ExpandedNodeId PortableResourceType => new(102u, kDomainUri);
            public NodeId VersionsType { get; }
            public GroupState Group { get; }
            public XRegistryEntityKey GroupKey { get; }
            public ResourceCollectionState Collection { get; }
            public XRegistryResourceProjection Projection { get; }
            public XRegistryResourcePlacement Placement { get; }
            public XRegistryEntityKey ResourceKey { get; }
            public XRegistryEntityKey ExactKey { get; }

            public NodeId Id(uint id)
            {
                return new(id, Domain);
            }

            public ResourceState NewLogical(ResourceCollectionState parent)
            {
                ResourceState node = Context.CreateInstanceOfResourceType(parent);
                node.TypeDefinitionId = ResourceType;
                return node;
            }

            private void Index(NodeState node)
            {
                Nodes.Add(node.NodeId, node);
                foreach (BaseInstanceState child in node.EnumerateChildren(Context))
                {
                    Index(child);
                }
            }

            private NodeId AddConcrete(TypeTable types, ExpandedNodeId basis, NodeId parent, uint id)
            {
                var baseType = ExpandedNodeId.ToNodeId(basis, Context.NamespaceUris);
                types.AddSubtype(baseType, parent);
                NodeId concrete = Id(id);
                types.AddSubtype(concrete, baseType);
                return concrete;
            }
        }

        private sealed class InstanceIds(ushort ns) : INodeIdFactory
        {
            public NodeId New(ISystemContext context, NodeState node)
            {
                return new(m_next++, ns);
            }

            private uint m_next = 1000;
        }

        private sealed class ProbeTelemetry() : TelemetryContextBase(NullLoggerFactory.Instance);

        private const string kDomainUri = "urn:test:payload-domain";
        private static readonly ITelemetryContext s_telemetry = new ProbeTelemetry();
    }
}
