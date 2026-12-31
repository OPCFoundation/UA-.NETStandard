// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.OpenUsd;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.RegistrationHandoff.Tests
{
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        /// <summary>
        /// Browses the actual generated facility and both collections through the sole native owner.
        /// </summary>
        [Test]
        public async Task MountBrowsesOneTypedRegistryWithIsolatedQualifiedCollectionsAsync()
        {
            await using var fixture = new MountedOpenUsd();
            XRegistryRegistrationNodeManager manager = fixture.Manager;
            await fixture.StartAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            ushort binding = fixture.BindingNamespace;
            ushort cloud = fixture.CloudNamespace;
            ReferenceDescription mounted = (await BrowseMountedAsync(
                manager, fixture.FacilityId, ReferenceTypeIds.HasComponent).ConfigureAwait(false))
                .Single(reference => reference.BrowseName == new QualifiedName("Artifacts", binding));
            Assert.That(mounted.NodeId, Is.EqualTo(new ExpandedNodeId(fixture.RegistryId)));
            Assert.That(mounted.TypeDefinition, Is.EqualTo(new ExpandedNodeId(new NodeId(97u, binding))));
            Assert.That(manager.Find(new NodeId(XRegistryWellKnown.RegistryObject, binding)), Is.Null);
            Assert.That(manager.Find(fixture.RegistryId), Is.SameAs(fixture.Registry));
            Assert.That(fixture.Registry.Epoch!.Value, Is.EqualTo(7u));

            List<ReferenceDescription> collections = await BrowseMountedAsync(
                manager, fixture.RegistryId, ReferenceTypeIds.Organizes).ConfigureAwait(false);
            Assert.That(collections.Select(reference => reference.BrowseName), Is.EquivalentTo(new[]
            {
                new QualifiedName(kAssetGroups, binding),
                new QualifiedName(kPluginGroups, binding)
            }));

            var scope = XRegistryEntityKey.CreateRegistry(kOpenUsdRegistry);
            ReferenceDescription assetGroup = await BrowseOnlyGroupAsync(kAssetGroups, 203u, 98u)
                .ConfigureAwait(false);
            ReferenceDescription pluginGroup = await BrowseOnlyGroupAsync(kPluginGroups, 205u, 100u)
                .ConfigureAwait(false);
            Assert.That(assetGroup.NodeId, Is.Not.EqualTo(pluginGroup.NodeId));
            Assert.That(manager.Find(ExpandedNodeId.ToNodeId(assetGroup.NodeId, manager.SystemContext.NamespaceUris)),
                Is.TypeOf<OpenUsdAssetGroupState>());
            Assert.That(manager.Find(ExpandedNodeId.ToNodeId(pluginGroup.NodeId, manager.SystemContext.NamespaceUris)),
                Is.TypeOf<OpenUsdSchemaPluginGroupState>());
            NodeId foreign = await manager.FindGroupCollectionIdAsync(XRegistryCollectionKey.ForGroups(
                XRegistryEntityKey.CreateRegistry("urn:test:foreign-registry"), kAssetGroups)).ConfigureAwait(false);
            Assert.That(foreign.IsNull, Is.True);

            async Task<ReferenceDescription> BrowseOnlyGroupAsync(string family, uint collectionType, uint groupType)
            {
                var name = new QualifiedName(family, binding);
                ReferenceDescription collection = collections.Single(reference => reference.BrowseName == name);
                Assert.That(collection.TypeDefinition,
                    Is.EqualTo(new ExpandedNodeId(new NodeId(collectionType, binding))));
                var key = XRegistryCollectionKey.ForGroups(scope, family);
                NodeId selected = await manager.FindGroupCollectionIdAsync(key).ConfigureAwait(false);
                Assert.That(collection.NodeId, Is.EqualTo(new ExpandedNodeId(selected)));
                ReferenceDescription group = (await BrowseMountedAsync(
                    manager, selected, ReferenceTypeIds.Organizes).ConfigureAwait(false)).Single();
                Assert.That(group.BrowseName, Is.EqualTo(new QualifiedName(kSharedGroup, cloud)));
                Assert.That(group.TypeDefinition, Is.EqualTo(new ExpandedNodeId(new NodeId(groupType, binding))));
                var state = (GroupState)manager.Find(
                    ExpandedNodeId.ToNodeId(group.NodeId, manager.SystemContext.NamespaceUris))!;
                Assert.That(state.Xid!.Value, Is.EqualTo(XRegistryEntityKey.CreateGroup(key, kSharedGroup).Xid));
                return group;
            }
        }

        /// <summary>
        /// A CollectionName alone cannot substitute for the generated qualified BrowseName.
        /// </summary>
        [Test]
        public async Task MountRefusesWrongNamespaceAndRollsBackTheFacilityAsync()
        {
            await using var fixture = new MountedOpenUsd((registry, context, cloud) =>
            {
                GroupCollectionState groups = GetFixtureCollection(registry, context, kPluginGroups);
                groups.BrowseName = new QualifiedName(kPluginGroups, cloud);
            });
            XRegistryRegistrationNodeManager manager = fixture.Manager;
            var references = new Dictionary<NodeId, IList<IReference>>();
            await fixture.LoadStandardModelAsync().ConfigureAwait(false);
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.CreateAddressSpaceAsync(references).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(error!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConfigurationError));
            Assert.That(manager.Find(fixture.FacilityId), Is.Null);
            Assert.That(manager.Find(fixture.RegistryId), Is.Null);
            Assert.That(references, Is.Empty);
        }

        /// <summary>
        /// A mounted snapshot cannot use the standalone methods or acquire a federation grant.
        /// </summary>
        [Test]
        public async Task MountDoesNotExposeStandaloneMutatorsOrUseFederationAuthorityAsync()
        {
            var store = new Mock<IXRegistryStateStore>(MockBehavior.Strict);
            var policy = new Mock<IXRegistryFederationAdmissionPolicy>(MockBehavior.Strict);
            await using var fixture = new MountedOpenUsd(configure: options =>
            {
                options.StateStore = store.Object;
                options.FederationAdmissionPolicy = policy.Object;
            });
            XRegistryRegistrationNodeManager manager = fixture.Manager;
            await fixture.StartAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            List<ReferenceDescription> components = await BrowseMountedAsync(
                manager, fixture.RegistryId, ReferenceTypeIds.HasComponent).ConfigureAwait(false);
            Assert.That(components.Where(reference => reference.NodeClass == NodeClass.Method), Is.Empty);
            XRegistryProxyAdmissionResult decision = await manager.AdmitFederationProxyAsync(
                Request("opc.tcp://localhost:4840")).ConfigureAwait(false);
            Assert.That(decision.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            Assert.That(decision.NodeId.IsNull, Is.True);
            XRegistryLocalGroupResult local = await manager.AdmitLocalGroupAsync(FixtureGroupRequest)
                .ConfigureAwait(false);
            Assert.That(local.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            Assert.That(local.Selection, Is.Null);
            store.VerifyNoOtherCalls();
            policy.VerifyNoOtherCalls();
        }

        private static async Task<List<ReferenceDescription>> BrowseMountedAsync(
            XRegistryRegistrationNodeManager manager, NodeId node, NodeId referenceType)
        {
            NodeHandle? handle = await manager.GetManagerHandleAsync(node).ConfigureAwait(false);
            Assert.That(handle, Is.Not.Null);
            using var point = new ContinuationPoint
            {
                Manager = manager,
                NodeToBrowse = handle!,
                ReferenceTypeId = referenceType,
                BrowseDirection = BrowseDirection.Forward,
                ResultMask = BrowseResultMask.All,
                View = new ViewDescription()
            };
            var request = new OperationContext(new RequestHeader(), null, RequestType.Browse, RequestLifetime.None);
            var references = new List<ReferenceDescription>();
            using ContinuationPoint? next = await manager.BrowseAsync(request, point, references).ConfigureAwait(false);
            Assert.That(next, Is.Null);
            return references;
        }

        private static GroupCollectionState GetFixtureCollection(
            OpenUsdArtifactRegistryState registry, ISystemContext context, string name)
        {
            return AllChildren(context, registry).OfType<GroupCollectionState>()
                .Single(collection => collection.CollectionName!.Value == name);
        }

        private static XRegistryServerOptions FixtureMountOptions(NodeSource nodes)
        {
            return new()
            {
                RegistryNamespaceUri = OpenUsd.Namespaces.OpenUSD,
                RegistryId = kOpenUsdRegistry,
                SpecVersion = kFixtureEdition,
                RegistrationMount = new XRegistryRegistrationMount(
                    nodes,
                    new ExpandedNodeId(kArtifacts, OpenUsd.Namespaces.OpenUSD),
                    new ExpandedNodeId(97u, OpenUsd.Namespaces.OpenUSD),
                    [kAssetGroups, kPluginGroups])
            };
        }

        private static NodeStateCollection BuildFixtureFacility(
            ISystemContext context,
            List<IFileTypeBinding> files,
            Action<OpenUsdArtifactRegistryState, ISystemContext, ushort> prepare,
            Action<OpenUsdStageState>? useStage = null,
            bool seedAssetGroup = true,
            bool registerFixtureRepresentation = true)
        {
            ushort binding = context.NamespaceUris.GetIndexOrAppend(OpenUsd.Namespaces.OpenUSD);
            ushort cloud = context.NamespaceUris.GetIndexOrAppend(XRegistryWellKnown.XRegistryNamespaceUri);
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
            OpenUsdRootState facility = context.CreateInstanceOfOpenUsdRootType(
                null!, new QualifiedName("OpenUSD", binding));
            facility.NodeId = new NodeId(kFacility, binding);
            facility.AddReference(ReferenceTypeIds.HasComponent, true, Opc.Ua.ObjectIds.Server);
            OpenUsdArtifactRegistryState registry = context.CreateInstanceOfOpenUsdArtifactRegistryType(
                facility, new QualifiedName("Artifacts", binding));
            registry.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            registry = facility.CreateOrReplaceArtifacts(context, registry);
            registry.RegistryId!.Value = kOpenUsdRegistry;
            registry.Xid!.Value = "/";
            registry.SpecVersion!.Value = kFixtureEdition;
            registry.Epoch!.Value = 7u;

            GroupCollectionState assets = GetFixtureCollection(registry, context, kAssetGroups);
            GroupCollectionState plugins = GetFixtureCollection(registry, context, kPluginGroups);
            var groupName = new QualifiedName(kSharedGroup, cloud);
            var scope = XRegistryEntityKey.CreateRegistry(kOpenUsdRegistry);
            if (seedAssetGroup)
            {
                OpenUsdAssetGroupState asset = context.CreateInstanceOfOpenUsdAssetGroupType(assets, groupName);
                asset.AssetContainerId!.Value = "Fixture asset container";
                AddFixtureGroup(assets, kAssetGroups, asset);
            }
            OpenUsdSchemaPluginGroupState plugin =
                context.CreateInstanceOfOpenUsdSchemaPluginGroupType(plugins, groupName);
            plugin.PluginName!.Value = "Fixture plugin";
            AddFixtureGroup(plugins, kPluginGroups, plugin);

            OpenUsdStageState? hostedStage = null;
            OpenUsdRepresentationState? representation = null;
            if (useStage is not null)
            {
                FolderState stages = facility.Stages ?? facility.CreateOrReplaceStages(context, null!);
                OpenUsdStageState stage = context.CreateInstanceOfOpenUsdStageType(
                    stages, new QualifiedName("FixtureStage", binding));
                stage.ReferenceTypeId = ReferenceTypeIds.Organizes;
                stages.AddChild(stage);
                FolderState view = context.CreateInstanceOfFolderType(stage, new QualifiedName("Assets", binding));
                view.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                stage.CreateOrReplaceAssets(context, view);
                hostedStage = stage;
                if (registerFixtureRepresentation)
                {
                    representation = context.CreateRepresentation(facility, NodeId.Null, "/Fixture", binding);
                }
                useStage(stage);
            }

            context.AssignInstanceChildNodeIds(facility);
            NodeId previous = registry.NodeId;
            registry.NodeId = new NodeId(kArtifacts, binding);
            context.AssignInstanceChildNodeIds(registry, previous, facility);
            if (representation is not null)
            {
                representation.Stage!.Value = hostedStage!.NodeId;
                representation.RegisterInDiscovery(facility.Representations!);
            }
            var binder = new FileTypeBinder();
            files.Add(binder.Bind(registry.Capabilities!, context,
                ByteString.From(Encoding.UTF8.GetBytes("""{"specversions":["1.0.0"],"mutable":[]}"""))));
            files.Add(binder.Bind(registry.Model!, context, ByteString.From(Encoding.UTF8.GetBytes(
                """{"groups":{"usdassetgroups":{},"usdschemaplugingroups":{}}}"""))));
            prepare(registry, context, cloud);
            nodes.Add(facility);
            return nodes;

            void AddFixtureGroup(GroupCollectionState collection, string family, GroupState group)
            {
                group.ReferenceTypeId = ReferenceTypeIds.Organizes;
                group.Xid!.Value = XRegistryEntityKey.CreateGroup(
                    XRegistryCollectionKey.ForGroups(scope, family), kSharedGroup).Xid;
                collection.AddChild(group);
            }
        }

        private sealed class MountedOpenUsd : IAsyncDisposable
        {
            public MountedOpenUsd(
                Action<OpenUsdArtifactRegistryState, ISystemContext, ushort>? prepare = null,
                Action<XRegistryServerOptions>? configure = null,
                bool seedAssetGroup = true)
            {
                IServerInternal server = CreateServer();
                BindingNamespace = server.NamespaceUris.GetIndexOrAppend(OpenUsd.Namespaces.OpenUSD);
                CloudNamespace = server.NamespaceUris.GetIndexOrAppend(XRegistryWellKnown.XRegistryNamespaceUri);
                XRegistryServerOptions options = FixtureMountOptions(NodeSource.FromFactory(context =>
                    BuildFixtureFacility(context, m_files, (registry, system, cloud) =>
                    {
                        Registry = registry;
                        prepare?.Invoke(registry, system, cloud);
                    }, seedAssetGroup: seedAssetGroup)));
                configure?.Invoke(options);
                Manager = new XRegistryRegistrationNodeManager(server.AsNodeProviderContext(), null!, options);
                m_standard = new StandardModelOwner(server);
            }

            public XRegistryRegistrationNodeManager Manager { get; }
            public ushort BindingNamespace { get; }
            public ushort CloudNamespace { get; }
            public NodeId FacilityId => new(kFacility, BindingNamespace);
            public NodeId RegistryId => new(kArtifacts, BindingNamespace);
            public OpenUsdArtifactRegistryState Registry { get; private set; } = null!;

            public async ValueTask StartAsync(Dictionary<NodeId, IList<IReference>> references)
            {
                await LoadStandardModelAsync().ConfigureAwait(false);
                await Manager.CreateAddressSpaceAsync(references).ConfigureAwait(false);
            }

            public async ValueTask LoadStandardModelAsync()
            {
                NodeStateCollection nodes = new NodeStateCollection().AddOpcUa(m_standard.SystemContext);
                foreach (BaseTypeState type in nodes.OfType<BaseTypeState>())
                {
                    await m_standard.AddressSpace.AddNodeAsync(type).ConfigureAwait(false);
                }
            }

            public async ValueTask DisposeAsync()
            {
                Manager.Dispose();
                m_standard.Dispose();
                foreach (IFileTypeBinding binding in m_files)
                {
                    await binding.DisposeAsync().ConfigureAwait(false);
                }
            }

            private readonly List<IFileTypeBinding> m_files = [];
            private readonly StandardModelOwner m_standard;
        }

        private sealed class StandardModelOwner(IServerInternal server) :
            AsyncCustomNodeManager(server.AsNodeProviderContext(), null!,
                samplingPolicy: ValueSamplingPolicy.Always)
        {
        }

        private const string kOpenUsdRegistry = "urn:test:openusd:artifacts";
        private const string kFixtureEdition = "1.0.0";
        private const string kFacility = "mount/facility";
        private const string kArtifacts = "mount/facility/artifacts";
        private const string kAssetGroups = "usdassetgroups";
        private const string kPluginGroups = "usdschemaplugingroups";
        private const string kSharedGroup = "fixture";
    }
}
