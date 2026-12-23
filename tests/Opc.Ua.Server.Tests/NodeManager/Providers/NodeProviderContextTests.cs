// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// The context a host hands to its node managers: the server surface it exposes, what it
    /// refuses, and the address space of the other node managers.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class NodeProviderContextTests
    {
        private string m_pkiRoot = null!;
        private ServerFixture<ContextTestServer> m_fixture = null!;
        private ContextTestServer m_server = null!;

        [OneTimeSetUp]
        public async Task SetUpAsync()
        {
            m_pkiRoot = Path.Combine(Path.GetTempPath(), "ua-provider-context-" + Guid.NewGuid().ToString("N"));
            m_fixture = new ServerFixture<ContextTestServer>(telemetry => new ContextTestServer(telemetry))
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true
            };
            m_server = await m_fixture.StartAsync(m_pkiRoot).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task TearDownAsync()
        {
            if (m_fixture is not null)
            {
                await m_fixture.StopAsync().ConfigureAwait(false);
            }
            if (!string.IsNullOrEmpty(m_pkiRoot) && Directory.Exists(m_pkiRoot))
            {
                Directory.Delete(m_pkiRoot, recursive: true);
            }
        }

        [Test]
        public void CreateRejectsANullServer()
        {
            Assert.That(() => NodeProviderContext.Create(null!), Throws.ArgumentNullException);
            Assert.That(() => ((IServerInternal)null!).AsNodeProviderContext(), Throws.ArgumentNullException);
        }

        [Test]
        public void ManagerNeedsAContextOfItsHost()
        {
            Assert.That(
                () => new TreeNodeManager(null!, new ApplicationConfiguration(), ContextTestServer.FirstNamespaceUri),
                Throws.ArgumentNullException);
            Assert.That(
                () => new TreeNodeManager(
                    Mock.Of<INodeProviderContext>(),
                    new ApplicationConfiguration(),
                    ContextTestServer.FirstNamespaceUri),
                Throws.ArgumentException);
            Assert.That(() => new HistorianBuilder((INodeProviderContext)null!), Throws.ArgumentNullException);
        }

        [Test]
        public void ManagerExposesTheContextItsFactoryReceived()
        {
            Assert.That(m_server.First.Context, Is.SameAs(m_server.FirstContext));
        }

        [Test]
        public void ContextExposesTheServerSurfaceProvidersUse()
        {
            IServerInternal server = m_server.CurrentInstance;
            INodeProviderContext context = server.AsNodeProviderContext();
            Assert.Multiple(() =>
            {
                Assert.That(context.NamespaceUris, Is.SameAs(server.NamespaceUris));
                Assert.That(context.ServerUris, Is.SameAs(server.ServerUris));
                Assert.That(context.TypeTree, Is.SameAs(server.TypeTree));
                Assert.That(context.Factory, Is.SameAs(server.Factory));
                Assert.That(context.MessageContext, Is.SameAs(server.MessageContext));
                Assert.That(context.Telemetry, Is.SameAs(server.Telemetry));
                Assert.That(context.TimeProvider, Is.SameAs(((ITimeProviderProvider)server).TimeProvider));
                Assert.That(context.DefaultSystemContext, Is.SameAs(server.DefaultSystemContext));
                Assert.That(context.ServerObject, Is.SameAs(server.ServerObject));
                Assert.That(context.IsRunning, Is.EqualTo(server.IsRunning));
                Assert.That(context.CurrentState, Is.EqualTo(server.CurrentState));
                Assert.That(context.Auditing, Is.EqualTo(server.Auditing));
                Assert.That(context.Services.ServerNodeManager, Is.SameAs(server.ServerNodeManager));
                Assert.That(context.Services.Diagnostics, Is.SameAs(server.Diagnostics));
                Assert.That(context.Services.Capabilities, Is.SameAs(server.Capabilities));
                Assert.That(context.Services.ServerConfiguration, Is.SameAs(server.ServerConfiguration));
                Assert.That(context.Services.NamespaceMetadata, Is.SameAs(server.NamespaceMetadata));
                Assert.That(context.Services.RoleManager, Is.SameAs(server.RoleManager));
                Assert.That(context.Services.IdentityRegistry, Is.SameAs(server.IdentityRegistry));
                Assert.That(context.Services.UserManagement, Is.SameAs(server.UserManagement));
                Assert.That(context.Services.AggregateManager, Is.SameAs(server.AggregateManager));
                Assert.That(context.Services.ResourceManager, Is.SameAs(server.ResourceManager));
                Assert.That(context.Services.SessionManager, Is.SameAs(server.SessionManager));
            });
        }

        [Test]
        public void GetServiceReturnsCapabilitiesButNotTheServer()
        {
            IServerInternal server = m_server.CurrentInstance;
            INodeProviderContext context = server.AsNodeProviderContext();
            Assert.Multiple(() =>
            {
                Assert.That(context.Services.GetService<IHistorianRegistryProvider>(), Is.SameAs(server));
                Assert.That(context.Services.GetService<IAliasNameStoreRegistryProvider>(), Is.SameAs(server));
                Assert.That(context.Services.GetService<ITimeProviderProvider>(), Is.SameAs(server));
                Assert.That(context.Services.GetService<IServerInternal>(), Is.Null);
                Assert.That(context.Services.GetService<IServerContext>(), Is.Null);
                Assert.That(context.Services.GetService<ServerInternalData>(), Is.Null);
                Assert.That(context, Is.Not.InstanceOf<IServerInternal>());
            });
        }

        [Test]
        public void TimeProviderFallsBackToTheSystemClock()
        {
            INodeProviderContext context = new Mock<IServerInternal>().Object.AsNodeProviderContext();
            Assert.That(context.TimeProvider, Is.SameAs(TimeProvider.System));
        }

        [Test]
        public async Task EventsAreReportedToTheServerAsync()
        {
            var server = new Mock<IServerInternal>();
            INodeProviderContext context = server.Object.AsNodeProviderContext();
            ISystemContext systemContext = Mock.Of<ISystemContext>();
            IFilterTarget target = Mock.Of<IFilterTarget>();
            var auditEvent = new AuditEventState(null);
            using var cts = new CancellationTokenSource();

            context.ReportEvent(target);
            context.ReportEvent(systemContext, target);
            await context.ReportEventAsync(target, cts.Token).ConfigureAwait(false);
            await context.ReportEventAsync(systemContext, target, cts.Token).ConfigureAwait(false);
            context.ReportAuditEvent(systemContext, auditEvent);

            server.Verify(s => s.ReportEvent(target), Times.Once);
            server.Verify(s => s.ReportEvent(systemContext, target), Times.Once);
            server.Verify(s => s.ReportEventAsync(target, cts.Token), Times.Once);
            server.Verify(s => s.ReportEventAsync(systemContext, target, cts.Token), Times.Once);
            server.Verify(s => s.ReportAuditEvent(systemContext, auditEvent), Times.Once);
        }

        [Test]
        public async Task DirectoryResolvesNodesOfOtherManagersAsync()
        {
            IAddressSpaceDirectory directory = m_server.First.Context.AddressSpace;

            (NodeHandle? handle, IAsyncNodeManager? owner) =
                await directory.ResolveAsync(m_server.Second.RootId).ConfigureAwait(false);
            NodeState? node = await directory.FindNodeAsync(m_server.Second.RootId).ConfigureAwait(false);

            Assert.That(handle, Is.Not.Null);
            Assert.That(owner, Is.SameAs(m_server.Second));
            Assert.That(node?.NodeId, Is.EqualTo(m_server.Second.RootId));
            Assert.That(directory.Providers, Does.Contain(m_server.First).And.Contain(m_server.Second));
            Assert.That(
                directory.FindProviders<TreeNodeManager>(),
                Is.EquivalentTo(new[] { m_server.First, m_server.Second }));
        }

        [Test]
        public async Task DirectoryReadsAndWritesNodesOfOtherManagersAsync()
        {
            IAddressSpaceDirectory directory = m_server.First.Context.AddressSpace;
            NodeId speed = m_server.Second.SpeedId;

            (ArrayOf<StatusCode> written, _) = await directory.WriteAsync(
                InternalContext(RequestType.Write),
                [
                    new WriteValue
                    {
                        NodeId = speed,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(Variant.From(43.0))
                    }
                ]).ConfigureAwait(false);
            (ArrayOf<DataValue> values, _) = await directory.ReadAsync(
                InternalContext(RequestType.Read),
                0,
                TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = speed, AttributeId = Attributes.Value }]).ConfigureAwait(false);

            Assert.That(written[0], Is.EqualTo(StatusCodes.Good));
            Assert.That(values[0].WrappedValue.TryGetValue(out double value), Is.True);
            Assert.That(value, Is.EqualTo(43.0));
        }

        [Test]
        public async Task DirectoryAddsAndRemovesReferencesOnNodesOfOtherManagersAsync()
        {
            IAddressSpaceDirectory directory = m_server.First.Context.AddressSpace;
            NodeId source = m_server.Second.RootId;
            NodeId target = m_server.First.SpeedId;

            await directory.AddReferencesAsync(source, [Organizes(target)]).ConfigureAwait(false);
            Assert.That(await IsOrganizedAsync(directory, source, target).ConfigureAwait(false), Is.True);

            await directory.RemoveReferencesAsync(
                [new LocalReference(source, ReferenceTypeIds.Organizes, false, target)]).ConfigureAwait(false);
            Assert.That(await IsOrganizedAsync(directory, source, target).ConfigureAwait(false), Is.False);
        }

        [Test]
        public async Task ReferencesOfAnUnownedSourceAreIgnoredAsync()
        {
            IAddressSpaceDirectory directory = m_server.First.Context.AddressSpace;
            var unowned = new NodeId(
                "NotYetRegistered",
                m_server.CurrentInstance.NamespaceUris.GetIndexOrAppend("urn:opcfoundation.org:tests:context:later"));

            // neither throws.
            await directory.AddReferencesAsync(unowned, [Organizes(m_server.First.RootId)]).ConfigureAwait(false);
            await directory.RemoveReferencesAsync(
                [new LocalReference(unowned, ReferenceTypeIds.Organizes, false, m_server.First.RootId)])
                .ConfigureAwait(false);
        }

        [Test]
        public async Task DirectoryForwardsRegistrationAndReferenceDeletionAsync()
        {
            var master = new Mock<IMasterNodeManager>();
            var server = new Mock<IServerInternal>();
            server.Setup(s => s.NodeManager).Returns(master.Object);
            ISystemContext auditContext = Mock.Of<ISystemContext>();
            server.Setup(s => s.DefaultAuditContext).Returns(auditContext);
            IAsyncNodeManager provider = Mock.Of<IAsyncNodeManager>();
            var target = new NodeId("Target", 1);
            IList<IReference> references = [Organizes(new NodeId("Source", 1))];
            using var cts = new CancellationTokenSource();
            const string namespaceUri = "urn:opcfoundation.org:tests:context:registered";
            master.Setup(m => m.UnregisterNamespaceManagerAsync(namespaceUri, provider, cts.Token))
                .Returns(new ValueTask<bool>(true));
            INodeProviderContext context = server.Object.AsNodeProviderContext();

            await context.AddressSpace.RegisterNamespaceAsync(namespaceUri, provider, cts.Token)
                .ConfigureAwait(false);
            bool unregistered = await context.AddressSpace.UnregisterNamespaceAsync(namespaceUri, provider, cts.Token)
                .ConfigureAwait(false);
            await context.AddressSpace.DeleteReferencesAsync(target, references, cts.Token).ConfigureAwait(false);

            Assert.That(unregistered, Is.True);
            Assert.That(context.DefaultAuditContext, Is.SameAs(auditContext));
            master.Verify(m => m.RegisterNamespaceManagerAsync(namespaceUri, provider, cts.Token), Times.Once);
            master.Verify(m => m.DeleteReferencesAsync(target, references, cts.Token), Times.Once);
        }

        [Test]
        public void GetServerRejectsANullContext()
        {
            Assert.That(() => ((INodeProviderContext)null!).GetServer(), Throws.ArgumentNullException);
        }

        private static OperationContext InternalContext(RequestType requestType)
        {
            return new OperationContext(new RequestHeader(), null, requestType, RequestLifetime.None);
        }

        private static ReferenceNode Organizes(NodeId target)
        {
            return new ReferenceNode
            {
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                IsInverse = false,
                TargetId = target
            };
        }

        private static async Task<bool> IsOrganizedAsync(
            IAddressSpaceDirectory directory,
            NodeId source,
            NodeId target)
        {
            (ArrayOf<BrowseResult> results, _) = await directory.BrowseAsync(
                InternalContext(RequestType.Browse),
                new ViewDescription(),
                0,
                [
                    new BrowseDescription
                    {
                        NodeId = source,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        IncludeSubtypes = false,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ]).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            return results[0].References.ToList().Any(reference => reference.NodeId == target);
        }

        /// <summary>
        /// A reference server with two more in-memory managers that serve the same tree.
        /// </summary>
        private sealed class ContextTestServer : ReferenceServer
        {
            public const string FirstNamespaceUri = "urn:opcfoundation.org:tests:context:first";
            public const string SecondNamespaceUri = "urn:opcfoundation.org:tests:context:second";

            public ContextTestServer(ITelemetryContext telemetry)
                : base(telemetry)
            {
                AddNodeManager(new Factory(FirstNamespaceUri, (context, manager) =>
                {
                    FirstContext = context;
                    First = manager;
                }));
                AddNodeManager(new Factory(SecondNamespaceUri, (_, manager) => Second = manager));
            }

            public INodeProviderContext FirstContext { get; private set; } = null!;

            public TreeNodeManager First { get; private set; } = null!;

            public TreeNodeManager Second { get; private set; } = null!;
        }

        private sealed class Factory(string namespaceUri, Action<INodeProviderContext, TreeNodeManager> created)
            : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [namespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
#pragma warning disable CA2000 // the server owns the returned manager.
                var manager = new TreeNodeManager(server, configuration, namespaceUri);
#pragma warning restore CA2000
                created(server, manager);
                return new ValueTask<IAsyncNodeManager>(manager);
            }
        }

        private sealed class TreeNodeManager : AsyncCustomNodeManager
        {
            public TreeNodeManager(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                string namespaceUri)
                : base(server, configuration, namespaceUri)
            {
            }

            public NodeId RootId => new("Plant", NamespaceIndexes[0]);

            public NodeId SpeedId => new("Plant.Speed", NamespaceIndexes[0]);

            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                definition.AddNodes(_ => CreateTree());
            }

            private NodeStateCollection CreateTree()
            {
                ushort ns = NamespaceIndexes[0];
                var plant = new FolderState(null)
                {
                    NodeId = RootId,
                    BrowseName = new QualifiedName("Plant", ns),
                    DisplayName = new LocalizedText("Plant"),
                    TypeDefinitionId = ObjectTypeIds.FolderType
                };
                plant.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                plant.AddChild(new BaseDataVariableState(plant)
                {
                    NodeId = SpeedId,
                    BrowseName = new QualifiedName("Speed", ns),
                    DisplayName = new LocalizedText("Speed"),
                    TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    DataType = DataTypeIds.Double,
                    ValueRank = ValueRanks.Scalar,
                    Value = Variant.From(42.0),
                    StatusCode = StatusCodes.Good,
                    AccessLevel = AccessLevels.CurrentReadOrWrite,
                    UserAccessLevel = AccessLevels.CurrentReadOrWrite
                });
                return [plant];
            }
        }
    }
}
