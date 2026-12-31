// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    /// <summary>
    /// Runs a node manager written against the 2.0.3 synchronous
    /// <see cref="CustomNodeManager2"/> API in a 2.1 server.
    /// </summary>
    [TestFixture]
    [Category("MigrationShim")]
    [NonParallelizable]
    public class CustomNodeManager2ShimTests
    {
        private const string kNamespaceUri = "urn:opcfoundation:migration-shim:legacy";

        [Test]
        public async Task LegacyNodeManagerServesItsNodesAsync()
        {
            var factory = new LegacyNodeManagerFactory();
            var fixture = new ServerFixture<StandardServer>(telemetry =>
            {
                var server = new StandardServer(telemetry);
                server.AddNodeManager(factory);
                return server;
            })
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                LegacyNodeManager manager = factory.Created!;
                ushort namespaceIndex = manager.NamespaceIndex;
                var valueId = new NodeId("Legacy.Value", namespaceIndex);

                var folderId = new NodeId("Legacy", namespaceIndex);
                var sideId = new NodeId("Legacy.Side", namespaceIndex);
                DataValue value = await ReadAsync(fixture.Server, valueId).ConfigureAwait(false);
                NodeState? node = await fixture.Server.CurrentInstance.NodeManager
                    .FindNodeInAddressSpaceAsync(valueId).ConfigureAwait(false);
                NodeState? objectsFolder = await fixture.Server.CurrentInstance.NodeManager
                    .FindNodeInAddressSpaceAsync(ObjectIds.ObjectsFolder).ConfigureAwait(false);
                NodeState? side = await fixture.Server.CurrentInstance.NodeManager
                    .FindNodeInAddressSpaceAsync(sideId).ConfigureAwait(false);

                Assert.Multiple(() =>
                {
                    Assert.That(manager.CreateAddressSpaceCalls, Is.EqualTo(1));
                    Assert.That(manager.AddedNodes, Is.EqualTo(new[] { folderId, valueId, sideId }));
                    Assert.That(side, Is.InstanceOf<FolderState>(), "A root a hook added was not registered.");
                    Assert.That(manager.BehaviourNodes, Does.Contain(valueId));
                    Assert.That(
                        manager.FoundAfterBase,
                        Is.EquivalentTo(manager.AddedNodes),
                        "An override did not find the node it added with the base call.");
                    Assert.That(
                        manager.ParentsFoundByChildHook,
                        Does.Contain(folderId),
                        "The hook of a child did not find its parent.");
                    Assert.That(node, Is.InstanceOf<BaseDataVariableState>());
                    Assert.That(StatusCode.IsGood(value.StatusCode), Is.True, value.StatusCode.ToString());
                    Assert.That(value.WrappedValue, Is.EqualTo(Variant.From(42)));
                    Assert.That(
                        objectsFolder?.ReferenceExists(ReferenceTypeIds.Organizes, false, folderId),
                        Is.True,
                        "The reference added to externalReferences was not published.");
                });

                // CreateNode runs the same hooks for a node created at run time.
                var created = new BaseDataVariableState(null)
                {
                    TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                    DataType = DataTypeIds.Int32,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    Value = Variant.From(7)
                };
                NodeId createdId = manager.CreateNode(
                    manager.SystemContext,
                    folderId,
                    ReferenceTypeIds.Organizes,
                    new QualifiedName("Created", namespaceIndex),
                    created);
                NodeState? createdNode = await fixture.Server.CurrentInstance.NodeManager
                    .FindNodeInAddressSpaceAsync(createdId).ConfigureAwait(false);

                Assert.Multiple(() =>
                {
                    Assert.That(createdId.IsNull, Is.False);
                    Assert.That(createdNode, Is.SameAs(created));
                    Assert.That(manager.AddedNodes, Does.Contain(createdId));
                    Assert.That(manager.BehaviourNodes, Does.Contain(createdId));
                });

                // a failing Create leaves no child without a registration.
                Assert.That(
                    () => manager.CreateNode(
                        manager.SystemContext,
                        folderId,
                        ReferenceTypeIds.Organizes,
                        new QualifiedName("Failing", namespaceIndex),
                        new FailingObjectState()),
                    Throws.InvalidOperationException);
                var children = new List<BaseInstanceState>();
                manager.AddressSpace.Find(folderId)!.GetChildren(manager.SystemContext, children);
                Assert.That(children.OfType<FailingObjectState>(), Is.Empty);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public void FactoryAdapterIsStableAndCreatesTheNodeManager()
        {
            var factory = new Mock<INodeManagerFactory>();
            factory.Setup(f => f.NamespacesUris).Returns((ArrayOf<string>)new[] { kNamespaceUri });
            var nodeManager = new Mock<INodeManager>();
            IServerInternal server = new Mock<IServerInternal>().Object;
            factory.Setup(f => f.Create(server, It.IsAny<ApplicationConfiguration>()))
                .Returns(nodeManager.Object);

            IAsyncNodeManagerFactory adapter = factory.Object.AsAsync();
            IAsyncNodeManager created = adapter
                .CreateAsync(server.AsNodeProviderContext(), null!).AsTask().GetAwaiter().GetResult();

            Assert.Multiple(() =>
            {
                Assert.That(factory.Object.AsAsync(), Is.SameAs(adapter));
                Assert.That(adapter.NamespacesUris, Is.EqualTo((ArrayOf<string>)new[] { kNamespaceUri }));
                Assert.That(created, Is.SameAs(nodeManager.Object));
            });
        }

        [Test]
        public void FactoryAdapterRejectsMissingFactoryAndNodeManager()
        {
            var factory = new Mock<INodeManagerFactory>();
            factory.Setup(f => f.Create(It.IsAny<IServerInternal>(), It.IsAny<ApplicationConfiguration>()))
                .Returns((INodeManager)null!);
            IAsyncNodeManagerFactory adapter = factory.Object.AsAsync();
            INodeProviderContext context = new Mock<IServerInternal>().Object.AsNodeProviderContext();

            Assert.Multiple(() =>
            {
                Assert.That(() => ((INodeManagerFactory)null!).AsAsync(), Throws.ArgumentNullException);
                Assert.That(
                    () => adapter.CreateAsync(context, null!).AsTask().GetAwaiter().GetResult(),
                    Throws.InvalidOperationException);
                Assert.That(
                    () => ((IStandardServer)null!).AddNodeManager(factory.Object),
                    Throws.ArgumentNullException);
            });
        }

        [Test]
        public void ServerRegistersAndRemovesTheSameAdapter()
        {
            INodeManagerFactory factory = new Mock<INodeManagerFactory>().Object;
            var server = new Mock<IStandardServer>();

            server.Object.AddNodeManager(factory);
            server.Object.RemoveNodeManager(factory);

            server.Verify(s => s.AddNodeManager(factory.AsAsync()), Times.Once);
            server.Verify(s => s.RemoveNodeManager(factory.AsAsync()), Times.Once);
        }

        private static async Task<DataValue> ReadAsync(StandardServer server, NodeId nodeId)
        {
            (RequestHeader requestHeader, SecureChannelContext secureChannelContext) =
                await server.CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name)
                    .ConfigureAwait(false);
            try
            {
                ReadResponse response = await server.ReadAsync(
                    secureChannelContext,
                    requestHeader,
                    0,
                    TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }],
                    RequestLifetime.None).ConfigureAwait(false);
                return response.Results[0];
            }
            finally
            {
                await server.CloseSessionAsync(secureChannelContext, requestHeader, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        private sealed class FailingObjectState : BaseObjectState
        {
            public FailingObjectState()
                : base(null)
            {
            }

            protected override void OnBeforeCreate(ISystemContext context, NodeState node)
            {
                throw new InvalidOperationException("Create fails.");
            }
        }

        private sealed class LegacyNodeManagerFactory : INodeManagerFactory
        {
            public LegacyNodeManager? Created { get; private set; }

            public ArrayOf<string> NamespacesUris => new[] { kNamespaceUri };

            public INodeManager Create(IServerInternal server, ApplicationConfiguration configuration)
            {
                return Created = new LegacyNodeManager(server, configuration);
            }
        }

        /// <summary>
        /// Written the way 2.0.3 samples wrote a CustomNodeManager2 subclass.
        /// </summary>
        private sealed class LegacyNodeManager : CustomNodeManager2
        {
            public LegacyNodeManager(IServerInternal server, ApplicationConfiguration configuration)
                : base(server, configuration, kNamespaceUri)
            {
            }

            public int CreateAddressSpaceCalls { get; private set; }

            public List<NodeId> AddedNodes { get; } = [];

            public List<NodeId> BehaviourNodes { get; } = [];

            public List<NodeId> FoundAfterBase { get; } = [];

            public List<NodeId> ParentsFoundByChildHook { get; } = [];

            public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
            {
                lock (Lock)
                {
                    CreateAddressSpaceCalls++;
                    var folder = new FolderState(null)
                    {
                        NodeId = new NodeId("Legacy", NamespaceIndex),
                        BrowseName = new QualifiedName("Legacy", NamespaceIndex),
                        DisplayName = new LocalizedText("Legacy"),
                        TypeDefinitionId = ObjectTypeIds.FolderType
                    };
                    folder.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                    if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out IList<IReference>? references))
                    {
                        externalReferences[ObjectIds.ObjectsFolder] = references = [];
                    }
                    references.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, folder.NodeId));

                    var variable = new BaseDataVariableState(folder)
                    {
                        NodeId = new NodeId("Legacy.Value", NamespaceIndex),
                        BrowseName = new QualifiedName("Value", NamespaceIndex),
                        DisplayName = new LocalizedText("Value"),
                        TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        DataType = DataTypeIds.Int32,
                        ValueRank = ValueRanks.Scalar,
                        AccessLevel = AccessLevels.CurrentRead,
                        UserAccessLevel = AccessLevels.CurrentRead,
                        Value = Variant.From(42)
                    };
                    folder.AddChild(variable);

                    AddPredefinedNode(SystemContext, folder);
                }
            }

            protected override void AddPredefinedNode(ISystemContext context, NodeState node)
            {
                AddedNodes.Add(node.NodeId);
                base.AddPredefinedNode(context, node);
                if (ReferenceEquals(Find(node.NodeId), node))
                {
                    FoundAfterBase.Add(node.NodeId);
                }
            }

            protected override NodeState AddBehaviourToPredefinedNode(ISystemContext context, NodeState predefinedNode)
            {
                BehaviourNodes.Add(predefinedNode.NodeId);
                if (predefinedNode is BaseInstanceState { Parent: { } parent } &&
                    ReferenceEquals(Find(parent.NodeId), parent))
                {
                    ParentsFoundByChildHook.Add(parent.NodeId);
                }
                if (predefinedNode.NodeId == new NodeId("Legacy.Value", NamespaceIndex))
                {
                    // a second root, added while the Legacy subtree is registered.
                    AddPredefinedNode(context, new FolderState(null)
                    {
                        NodeId = new NodeId("Legacy.Side", NamespaceIndex),
                        BrowseName = new QualifiedName("Side", NamespaceIndex),
                        DisplayName = new LocalizedText("Side"),
                        TypeDefinitionId = ObjectTypeIds.FolderType
                    });
                }
                return base.AddBehaviourToPredefinedNode(context, predefinedNode);
            }
        }
    }
}
