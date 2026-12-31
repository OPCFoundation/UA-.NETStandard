// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.RegistrationHandoff.Tests
{
    /// <summary>
    /// Exercises the genuine Registration manager and generated Method callbacks with a controlled
    /// in-process server context. This fixture does not establish wire authorization or durability.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        /// <summary>
        /// Publishing and selecting Versions preserves the live collection hierarchy and role identities.
        /// </summary>
        [Test]
        [Property("CTT structural prerequisites", "XREG-CTT-080, XREG-CTT-082, XREG-CTT-085, XREG-CTT-086")]
        public async Task RegistrationMethodsPublishNativeCollectionsAndSelectAnExactVersion()
        {
            using RegistrationOwner manager = CreateOwner();
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            ServerSystemContext context = manager.SystemContext;
            ushort domain = (ushort)context.NamespaceUris.GetIndex(kDomain);
            ushort model = (ushort)context.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            var root = (RegistryState)manager.Find(new NodeId(XRegistryWellKnown.RegistryObject, domain))!;
            var groups = Child<GroupCollectionState>(context, root, ReferenceTypeIds.Organizes);
            Assert.That(manager.Find(groups.NodeId), Is.SameAs(groups));
            Assert.That(groups.CollectionName!.Value, Is.EqualTo("devices"));
            Assert.That(root.TypeDefinitionId, Is.EqualTo(new NodeId(101u, domain)));

            var call = new NodeCallbackContext(context);
            CreateGroupMethodStateResult groupResult = await root.CreateGroup!.OnCall!(
                call, root.CreateGroup, root.NodeId, "Pump").ConfigureAwait(false);
            Assert.That(groupResult.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var group = Child<GroupState>(context, groups, ReferenceTypeIds.Organizes);
            Assert.That(manager.Find(groupResult.GroupNodeId), Is.SameAs(group));
            Assert.That(group.TypeDefinitionId, Is.EqualTo(new NodeId(102u, domain)));
            Assert.That(group.BrowseName, Is.EqualTo(new QualifiedName("Pump", model)));
            Assert.That(group.Xid!.Value, Is.EqualTo("/devices/Pump"));
            var resources = Child<ResourceCollectionState>(context, group, ReferenceTypeIds.Organizes);
            Assert.That(manager.Find(resources.NodeId), Is.SameAs(resources));
            Assert.That(resources.CollectionName!.Value, Is.EqualTo("documents"));
            Assert.That(AllChildren(context, group).Exists(static node => node is ResourceState), Is.False);

            CreateResourceMethodStateResult first = await CreateResourceAsync(group, call, "Pump", "v1")
                .ConfigureAwait(false);
            Assert.That(first.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var logical = Child<ResourceState>(context, resources, ReferenceTypeIds.Organizes);
            Assert.That(manager.Find(logical.NodeId), Is.SameAs(logical));
            ResourceVersionsState versions =
                Child<ResourceVersionsState>(context, logical, ReferenceTypeIds.HasComponent);
            Assert.That(manager.Find(versions.NodeId), Is.SameAs(versions));
            Assert.That(versions.TypeDefinitionId, Is.EqualTo(new NodeId(104u, domain)));
            var exact = Child<ResourceState>(context, versions, ReferenceTypeIds.Organizes);
            Assert.That(manager.Find(first.ResourceNodeId), Is.SameAs(exact));
            Assert.That(logical.NodeId, Is.Not.EqualTo(exact.NodeId));
            Assert.That(logical.TypeDefinitionId, Is.EqualTo(new NodeId(103u, domain)));
            Assert.That(exact.TypeDefinitionId, Is.EqualTo(logical.TypeDefinitionId));
            Assert.That(logical.BrowseName, Is.EqualTo(new QualifiedName("Pump", model)));
            Assert.That(exact.BrowseName, Is.EqualTo(new QualifiedName("v1", model)));
            Assert.That(logical.Xid!.Value, Is.EqualTo("/devices/Pump/documents/Pump"));
            Assert.That(exact.Xid!.Value, Is.EqualTo("/devices/Pump/documents/Pump/versions/v1"));
            Assert.That(logical.VersionId!.Value, Is.EqualTo("v1"));
            Assert.That(exact.VersionId, Is.Null);
            Assert.That(exact.Versions, Is.Null);

            CreateResourceMethodStateResult second = await CreateResourceAsync(group, call, "Pump", "v2")
                .ConfigureAwait(false);
            Assert.That(second.ServiceResult, Is.EqualTo(ServiceResult.Good));
            var secondExact = (ResourceState)manager.Find(second.ResourceNodeId)!;
            Assert.That(secondExact.Parent, Is.SameAs(versions));
            Assert.That(secondExact.BrowseName, Is.EqualTo(new QualifiedName("v2", model)));
            Assert.That(secondExact.VersionId, Is.Null);
            GetOrCreateResourceMethodStateResult selected = await group.GetOrCreateResource!.OnCall!(
                call, group.GetOrCreateResource, group.NodeId, "Pump", string.Empty, false).ConfigureAwait(false);
            GetOrCreateResourceMethodStateResult retained = await group.GetOrCreateResource.OnCall(
                call, group.GetOrCreateResource, group.NodeId, "Pump", "v1", false).ConfigureAwait(false);
            Assert.That(selected.ResourceNodeId, Is.EqualTo(second.ResourceNodeId));
            Assert.That(retained.ResourceNodeId, Is.EqualTo(first.ResourceNodeId));
            Assert.That(selected.Created || retained.Created, Is.False);
            Assert.That(logical.VersionId.Value, Is.EqualTo("v2"));
        }

        /// <summary>
        /// Adding a sibling must not enumerate descendants of any previously published Version.
        /// </summary>
        [Test]
        public async Task AddingResourcesDoesNotRevisitPublishedVersions()
        {
            using RegistrationOwner manager = CreateOwner();
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            (GroupState group, _) = await CreatePumpAsync(manager).ConfigureAwait(false);
            var call = new NodeCallbackContext(manager.SystemContext);
            int visits = 0;
            int revisits = 0;
            for (int i = 0; i < 16; i++)
            {
                int before = visits;
                CreateResourceMethodStateResult created = await CreateResourceAsync(group, call, $"Pump{i}", "v1")
                    .ConfigureAwait(false);
                Assert.That(created.ServiceResult, Is.EqualTo(ServiceResult.Good));
                revisits += visits - before;
                var version = (ResourceState)manager.Find(created.ResourceNodeId)!;
                ushort ns = version.NodeId.NamespaceIndex;
                var probe = new EnumerationProbe(version, () => visits++)
                {
                    NodeId = new NodeId($"Probe{i}", ns),
                    BrowseName = new QualifiedName("Probe", ns),
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    TypeDefinitionId = Ua.ObjectTypeIds.BaseObjectType
                };
                version.AddChild(probe);
                await manager.AddressSpace.AddNodeAsync(probe).ConfigureAwait(false);
            }
            Assert.That(revisits, Is.Zero);
        }

        /// <summary>
        /// Invalid exact identifiers and foreign Group ownership cannot create a logical node.
        /// </summary>
        [Test]
        public async Task RegistrationRejectsUnqualifiedIdentifiersAndForeignGroup()
        {
            using RegistrationOwner manager = CreateOwner();
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            ServerSystemContext context = manager.SystemContext;
            ushort ns = (ushort)context.NamespaceUris.GetIndex(kDomain);
            var root = (RegistryState)manager.Find(new NodeId(XRegistryWellKnown.RegistryObject, ns))!;
            var call = new NodeCallbackContext(context);
            CreateGroupMethodStateResult invalid = await root.CreateGroup!.OnCall!(
                call, root.CreateGroup, root.NodeId, "ambiguous/id").ConfigureAwait(false);
            Assert.That(invalid.ServiceResult.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));
            var groups = Child<GroupCollectionState>(context, root, ReferenceTypeIds.Organizes);
            Assert.That(AllChildren(context, groups).Exists(static node => node is GroupState), Is.False);

            CreateGroupMethodStateResult admitted = await root.CreateGroup.OnCall(
                call, root.CreateGroup, root.NodeId, "Pump").ConfigureAwait(false);
            var group = (GroupState)manager.Find(admitted.GroupNodeId)!;
            var resources = Child<ResourceCollectionState>(context, group, ReferenceTypeIds.Organizes);
            CreateResourceMethodStateResult foreign = await group.CreateResource!.OnCall!(call, group.CreateResource,
                new NodeId(999u, ns), "Part", "v1", false).ConfigureAwait(false);
            Assert.That(foreign.ServiceResult.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNodeIdUnknown));
            CreateResourceMethodStateResult invalidVersion = await CreateResourceAsync(group, call, "Part", "v/1")
                .ConfigureAwait(false);
            Assert.That(
                invalidVersion.ServiceResult.StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));

            var channel = new SecureChannelContext(
                "test", new EndpointDescription { SecurityMode = MessageSecurityMode.Sign }, RequestEncoding.Binary,
                clientChannelCertificate: null, serverChannelCertificate: null, channelThumbprint: null);
            var operation = new OperationContext(new RequestHeader(), channel, RequestType.Call, RequestLifetime.None);
            var signedOnly = new NodeCallbackContext(context.Copy(operation));
            CreateResourceMethodStateResult insecure = await CreateResourceAsync(group, signedOnly, "Part", "v1")
                .ConfigureAwait(false);
            Assert.That(insecure.ServiceResult.StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadSecurityModeInsufficient));
            Assert.That(AllChildren(context, resources).Exists(static node => node is ResourceState), Is.False);
        }

        private static RegistrationOwner CreateOwner(Action<XRegistryServerOptions>? configure = null)
        {
            return CreateOwner(CreateServer(), configure);
        }

        private static IServerInternal CreateServer()
        {
            var namespaces = new NamespaceTable();
            namespaces.GetIndexOrAppend(kDomain);
            var types = new TypeTable(namespaces);
            types.AddSubtype(Ua.ObjectTypeIds.BaseObjectType, NodeId.Null);
            types.AddSubtype(Ua.ObjectTypeIds.FolderType, Ua.ObjectTypeIds.BaseObjectType);
            types.AddSubtype(Ua.ObjectTypeIds.BaseInterfaceType, Ua.ObjectTypeIds.BaseObjectType);
            types.AddSubtype(Ua.ObjectTypeIds.FileType, Ua.ObjectTypeIds.BaseObjectType);
            types.AddSubtype(Ua.ObjectTypeIds.BaseEventType, Ua.ObjectTypeIds.BaseObjectType);
            types.AddSubtype(VariableTypeIds.BaseVariableType, NodeId.Null);
            types.AddSubtype(VariableTypeIds.BaseDataVariableType, VariableTypeIds.BaseVariableType);
            types.AddSubtype(VariableTypeIds.PropertyType, VariableTypeIds.BaseVariableType);
            types.AddSubtype(Ua.DataTypeIds.BaseDataType, NodeId.Null);
            types.AddSubtype(Ua.DataTypeIds.Structure, Ua.DataTypeIds.BaseDataType);
            var server = new Mock<IServerInternal>();
            var master = new Mock<IMasterNodeManager>();
            master.Setup(m => m.AsyncNodeManagers).Returns([]);
            server.SetupGet(s => s.NamespaceUris).Returns(namespaces);
            server.SetupGet(s => s.ServerUris).Returns(new StringTable());
            server.SetupGet(s => s.TypeTree).Returns(types);
            server.SetupGet(s => s.Factory).Returns(EncodeableFactory.Create());
            server.SetupGet(s => s.Telemetry).Returns(NUnitTelemetryContext.Create());
            server.SetupGet(s => s.NodeManager).Returns(master.Object);
            server.SetupGet(s => s.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            return server.Object;
        }

        private static RegistrationOwner CreateOwner(
            IServerInternal server,
            Action<XRegistryServerOptions>? configure)
        {
            var options = new XRegistryServerOptions
            {
                RegistryNamespaceUri = kDomain,
                GroupsAttributeName = "devices",
                ResourcesAttributeName = "documents",
                RegistrationModel = new XRegistryRegistrationModel(
                    new ExpandedNodeId(101u, kDomain), new ExpandedNodeId(102u, kDomain),
                    new ExpandedNodeId(103u, kDomain), new ExpandedNodeId(104u, kDomain))
            };
            configure?.Invoke(options);
            return new RegistrationOwner(server, options);
        }

        private static ValueTask<CreateResourceMethodStateResult> CreateResourceAsync(
            GroupState group, NodeCallbackContext call, string resource, string version)
        {
            return group.CreateResource!.OnCall!(call, group.CreateResource, group.NodeId, resource, version, false);
        }

        private static T Child<T>(ISystemContext context, NodeState parent, NodeId reference)
            where T : BaseInstanceState
        {
            var child = AllChildren(context, parent).Find(instance => instance is T) as T;
            Assert.That(child, Is.Not.Null);
            Assert.That(child!.Parent, Is.SameAs(parent));
            Assert.That(child.ReferenceTypeId, Is.EqualTo(reference));
            return child;
        }

        private static List<BaseInstanceState> AllChildren(ISystemContext context, NodeState parent)
        {
            var children = new List<BaseInstanceState>();
            parent.GetChildren(context, children);
            return children;
        }

        private sealed class EnumerationProbe(NodeState parent, Action onEnumerated) : BaseObjectState(parent)
        {
            public override void GetChildren(ISystemContext context, IList<BaseInstanceState> children)
            {
                onEnumerated();
                base.GetChildren(context, children);
            }
        }

        private sealed class RegistrationOwner(IServerInternal server, XRegistryServerOptions options)
            : XRegistryRegistrationNodeManager(server.AsNodeProviderContext(), null!, options)
        {
            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                definition.AddNodes(static context =>
                {
                    ushort ns = (ushort)context.NamespaceUris.GetIndex(kDomain);
                    return new NodeStateCollection
                    {
                        Type("FixtureRegistryType", 101, ObjectTypeIds.RegistryType),
                        Type("FixtureGroupType", 102, ObjectTypeIds.GroupType),
                        Type("FixtureResourceType", 103, ObjectTypeIds.ResourceType),
                        Type("FixtureVersionsType", 104, ObjectTypeIds.ResourceVersionsType)
                    };

                    BaseObjectTypeState Type(string name, uint id, ExpandedNodeId basis) =>
                        new()
                        {
                            NodeId = new NodeId(id, ns),
                            BrowseName = new QualifiedName(name, ns),
                            DisplayName = new LocalizedText(name),
                            SuperTypeId = ExpandedNodeId.ToNodeId(basis, context.NamespaceUris)
                        };
                });
            }
        }

        private const string kDomain = "urn:test:cloud436:registration";
    }
}
