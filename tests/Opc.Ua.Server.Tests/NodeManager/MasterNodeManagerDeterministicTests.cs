// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618, UA0031 // Covers the deprecated synchronous node manager API on purpose.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Server.Tests.NodeManager;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Deterministic, offline unit tests for the residual dispatcher surface of
    /// <see cref="MasterNodeManager"/> that is reachable without a live client
    /// session or transport: constructor guards, RegisterNodes pass-through,
    /// Browse / BrowseNext / TranslateBrowsePaths / Read / Write / HistoryRead /
    /// HistoryUpdate / Call per-item validation and routing, and the
    /// monitored-item argument guards and dispatch. The per-item validation
    /// StatusCodes for AddNodes / DeleteNodes / AddReferences / DeleteReferences
    /// are intentionally not retested here (covered by
    /// MasterNodeManagerNodeManagementTests).
    /// </summary>
    [TestFixture]
    [Category("MasterNodeManager")]
    [Category("MasterNodeManagerDeterministic")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class MasterNodeManagerDeterministicTests
    {
        private ServerFixture<StandardServer> m_fixture = null!;
        private StandardServer m_server = null!;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<StandardServer>(t => new StandardServer(t));
            await m_fixture.LoadConfigurationAsync().ConfigureAwait(false);
            m_fixture.Config.ServerConfiguration!.MaxBrowseContinuationPoints = 1;
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            await m_fixture.StopAsync().ConfigureAwait(false);
        }

        [TestCase(1000, true)]
        [TestCase(4096, true)]
        [TestCase(4097, false)]
        public async Task LongTranslatePathPreservesTargetAndQuotaAsync(int count, bool accepted)
        {
            StatusCode expectedStatus = accepted ? StatusCodes.Good : StatusCodes.BadQueryTooComplex;
            var elements = new RelativePathElement[count];
            for (int ii = 0; ii < count; ii++)
            {
                elements[ii] = new RelativePathElement
                {
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    IsInverse = ii % 2 != 0,
                    TargetName = new QualifiedName(ii % 2 == 0 ? BrowseNames.ServerStatus : BrowseNames.Server)
                };
            }
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.Browse, RequestLifetime.None, new UserIdentity());
            var path = new BrowsePath
            {
                StartingNode = ObjectIds.Server,
                RelativePath = new RelativePath { Elements = elements }
            };

            (ArrayOf<BrowsePathResult> results, _) = await Task.Run(async () =>
                await m_server.CurrentInstance.NodeManager.TranslateBrowsePathsToNodeIdsAsync(
                    context, [path]).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(results, Has.Count.EqualTo(1));
            Assert.That(results[0].StatusCode, Is.EqualTo(expectedStatus));
            if (accepted)
            {
                Assert.That(results[0].Targets, Has.Count.EqualTo(1));
                Assert.That(results[0].Targets[0].TargetId, Is.EqualTo((ExpandedNodeId)ObjectIds.Server));
                Assert.That(results[0].Targets[0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
            }
            else
            {
                Assert.That(results[0].Targets, Is.Empty);
            }
        }

        /// <summary>
        /// Builds the audit finding #9 path: AuditConditionEnableEventType (i=2803) has 26
        /// inverse AlwaysGeneratesEvent references from Methods named Enable, each of which
        /// points back to i=2803, so every inverse/forward pair multiplies the leaves by 26
        /// unless the walk deduplicates its states.
        /// </summary>
        private static BrowsePath CreateEnableFanOutPath(int elements)
        {
            var path = new RelativePathElement[elements];
            for (int ii = 0; ii < elements; ii++)
            {
                bool inverse = ii % 2 == 0;
                path[ii] = new RelativePathElement
                {
                    ReferenceTypeId = ReferenceTypeIds.AlwaysGeneratesEvent,
                    IsInverse = inverse,
                    IncludeSubtypes = false,
                    TargetName = new QualifiedName(
                        inverse ? BrowseNames.Enable : BrowseNames.AuditConditionEnableEventType)
                };
            }
            return new BrowsePath
            {
                StartingNode = ObjectTypeIds.AuditConditionEnableEventType,
                RelativePath = new RelativePath { Elements = path }
            };
        }

        /// <summary>
        /// Audit finding #9: the walk expanded every branch again, so 5 elements returned
        /// 26^3 = 17576 targets and 21 elements ran for hours. Each (node, depth) state is
        /// now expanded once and each target returned once.
        /// </summary>
        [TestCase(1)]
        [TestCase(5)]
        [TestCase(21)]
        public async Task TranslateBrowsePathFanOutIsDeduplicatedAsync(int elements)
        {
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.TranslateBrowsePathsToNodeIds,
                RequestLifetime.None, new UserIdentity());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            (ArrayOf<BrowsePathResult> results, _) =
                await m_server.CurrentInstance.NodeManager.TranslateBrowsePathsToNodeIdsAsync(
                    context, [CreateEnableFanOutPath(elements)], timeout.Token).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            var targets = new HashSet<ExpandedNodeId>();
            foreach (BrowsePathTarget target in results[0].Targets)
            {
                Assert.That(targets.Add(target.TargetId), Is.True, $"{target.TargetId} is returned twice");
                Assert.That(target.RemainingPathIndex, Is.EqualTo(uint.MaxValue));
            }
            Assert.That(targets, Has.Count.EqualTo(26), "the 26 Enable Methods, each once");
        }

        /// <summary>
        /// Audit finding #9: a path whose deduplicated walk still exceeds the work cap of a
        /// browse path ends with BadQueryTooComplex instead of running on.
        /// </summary>
        [Test]
        public async Task TranslateBrowsePathOverItsWorkCapReturnsBadQueryTooComplexAsync()
        {
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.TranslateBrowsePathsToNodeIds,
                RequestLifetime.None, new UserIdentity());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            // each pair costs 79 units of work (1 + 26 for the inverse step, 26 x 2 for
            // the forward step), so 4095 elements need about 160k.
            (ArrayOf<BrowsePathResult> results, _) =
                await m_server.CurrentInstance.NodeManager.TranslateBrowsePathsToNodeIdsAsync(
                    context,
                    [CreateEnableFanOutPath(4095), CreateEnableFanOutPath(3)],
                    timeout.Token).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadQueryTooComplex));
            Assert.That(results[0].Targets, Is.Empty);
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good), "the next path is translated");
            Assert.That(results[1].Targets, Has.Count.EqualTo(26));
        }

        [Test]
        public void Constructor_NullServer_ThrowsArgumentNullException()
        {
            Assert.That(
                () => new MasterNodeManager(
                    null!,
                    m_fixture.Config,
                    null,
                    Array.Empty<INodeManager>()),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("server"));
        }

        [Test]
        public void Constructor_NullConfiguration_ThrowsArgumentNullException()
        {
            Assert.That(
                () => new MasterNodeManager(
                    m_server.CurrentInstance,
                    null!,
                    null,
                    Array.Empty<INodeManager>()),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("configuration"));
        }

        [Test]
        public void ConstructorWithoutAdditionalManagersRegistersDiagnosticsConfigurationAndCore()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(sut.AsyncNodeManagers, Has.Count.EqualTo(3));
            Assert.That(sut.NodeManagers, Has.Count.EqualTo(3));
            Assert.That(sut.ConfigurationNodeManager, Is.TypeOf<ConfigurationNodeManager>());
            Assert.That(sut.DiagnosticsNodeManager, Is.Not.Null);
            Assert.That(sut.DiagnosticsNodeManager, Is.Not.SameAs(sut.ConfigurationNodeManager));

            // The diagnostics manager creates its address space first so that it can hand
            // the configuration subtrees of the OPC UA namespace to the configuration manager.
            Assert.That(sut.AsyncNodeManagers[0], Is.SameAs(sut.DiagnosticsNodeManager));
            Assert.That(sut.AsyncNodeManagers[1], Is.SameAs(sut.ConfigurationNodeManager));
        }

        [Test]
        public void ConfigurationManagerThatImplementsDiagnosticsKeepsBothRoles()
        {
            // A factory that creates no diagnostics manager keeps a configuration manager
            // that implements IDiagnosticsNodeManager itself in both roles.
            ConfigurationNodeManager? combined = null;
            using MasterNodeManager sut = DeterministicServerMock.CreateIsolatedMasterNodeManager(
                m_server.CurrentInstance,
                m_fixture.Config,
                configure: server =>
                {
                    var factory = new Mock<IMainNodeManagerFactory>();
                    factory.Setup(value => value.CreateConfigurationNodeManager())
                        .Returns(() =>
                        {
                            var manager = new Mock<ConfigurationNodeManager>(server.Object, m_fixture.Config)
                            {
                                CallBase = true
                            };
                            manager.As<IDiagnosticsNodeManager>();
                            return combined = manager.Object;
                        });
                    factory.Setup(value => value.CreateCoreNodeManager(It.IsAny<ushort>()))
                        .Returns((ushort index) => new CoreNodeManager(server.Object, m_fixture.Config, index));
                    server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
                });

            Assert.That(combined, Is.InstanceOf<IDiagnosticsNodeManager>());
            Assert.That(sut.AsyncNodeManagers, Has.Count.EqualTo(2));
            Assert.That(sut.ConfigurationNodeManager, Is.SameAs(combined));
            Assert.That(sut.DiagnosticsNodeManager, Is.SameAs(combined));
        }

        [Test]
        public async Task UnroutedNamespaceResolvesThroughCoreWithSeparateConfigurationAndDiagnosticsAsync()
        {
            // The core manager follows the configuration and diagnostics managers, so the
            // fallback for namespaces without routes must find it by role, not by position.
            ushort unrouted = m_server.CurrentInstance.NamespaceUris.GetIndexOrAppend(
                "urn:opcfoundation.org:tests:unrouted-core-fallback");
            var nodeId = new NodeId("CoreFallback", unrouted);
            object expectedHandle = new();
            var core = new Mock<ICoreNodeManager>();
            core.Setup(manager => manager.GetManagerHandleAsync(nodeId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(expectedHandle);
            using MasterNodeManager sut = DeterministicServerMock.CreateIsolatedMasterNodeManager(
                m_server.CurrentInstance,
                m_fixture.Config,
                configure: server =>
                {
                    var ordinary = new MainNodeManagerFactory(m_fixture.Config, server.Object);
                    var factory = new Mock<IMainNodeManagerFactory>();
                    factory.Setup(value => value.CreateConfigurationNodeManager())
                        .Returns(ordinary.CreateConfigurationNodeManager);
                    factory.Setup(value => value.CreateDiagnosticsNodeManager())
                        .Returns(ordinary.CreateDiagnosticsNodeManager);
                    factory.Setup(value => value.CreateCoreNodeManager(It.IsAny<ushort>()))
                        .Returns(core.Object);
                    server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
                });

            Assert.That(sut.AsyncNodeManagers, Has.Count.EqualTo(3));
            Assert.That(sut.AsyncNodeManagers[2], Is.SameAs(core.Object));
            (object? handle, IAsyncNodeManager? owner) = await sut.GetManagerHandleAsync(nodeId)
                .ConfigureAwait(false);
            Assert.That(handle, Is.SameAs(expectedHandle));
            Assert.That(owner, Is.SameAs(core.Object));
        }

        [Test]
        public void ServerContextFindsPredefinedNodesOfConfigurationAndDiagnosticsManagers()
        {
            IServerInternal server = m_server.CurrentInstance;
            var configuration = (ConfigurationNodeManager)server.ConfigurationNodeManager;

            Assert.That(server.DiagnosticsNodeManager, Is.Not.SameAs(configuration));
            Assert.That(
                server.FindPredefinedNode<ServerConfigurationState>(ObjectIds.ServerConfiguration),
                Is.SameAs(configuration.FindPredefinedNode<ServerConfigurationState>(ObjectIds.ServerConfiguration))
                    .And.Not.Null);
            Assert.That(
                server.FindPredefinedNode<NodeState>(ObjectIds.KeyCredentialConfiguration),
                Is.SameAs(configuration.FindPredefinedNode<NodeState>(ObjectIds.KeyCredentialConfiguration))
                    .And.Not.Null);
            Assert.That(server.FindPredefinedNode<ServerObjectState>(ObjectIds.Server), Is.Not.Null);
        }

        /// <summary>
        /// Cleanup callbacks after routing withdrawal must see an unresolved node rather than index a missing core.
        /// </summary>
        [TestCase(false, (ushort)0)]
        [TestCase(true, (ushort)0)]
        [TestCase(false, ushort.MaxValue)]
        [TestCase(true, ushort.MaxValue)]
        public async Task HandleResolutionAfterRoutingWithdrawalReturnsUnresolvedAsync(bool synchronous, ushort ns)
        {
            MasterNodeManager manager = CreateMasterNodeManager();
            await manager.DisposeAsync().ConfigureAwait(false);
            var nodeId = new NodeId(1, ns);
            if (synchronous)
            {
                object? handle = manager.GetManagerHandle(nodeId, out INodeManager? owner);
                Assert.That(handle, Is.Null);
                Assert.That(owner, Is.Null);
            }
            else
            {
                (object? handle, IAsyncNodeManager? owner) = await manager.GetManagerHandleAsync(nodeId)
                    .ConfigureAwait(false);
                Assert.That(handle, Is.Null);
                Assert.That(owner, Is.Null);
            }
        }

        [Test]
        public void IsolatedDispatchersPreserveRunningServerPublicationOwnership()
        {
            IServerInternal server = m_server.CurrentInstance;
            IMasterNodeManager originalManager = server.NodeManager;
            TypeTable originalTypes = server.TypeTree;
            IEncodeableFactory originalFactory = server.Factory;
            using (MasterNodeManager first = CreateMasterNodeManager())
            using (MasterNodeManager second = CreateMasterNodeManager())
            {
                ServerSystemContext firstContext = ((CoreNodeManager)first.CoreNodeManager!).SystemContext;
                ServerSystemContext secondContext = ((CoreNodeManager)second.CoreNodeManager!).SystemContext;
                Assert.Multiple(() =>
                {
                    Assert.That(firstContext.TypeTable, Is.Not.SameAs(originalTypes));
                    Assert.That(secondContext.TypeTable, Is.Not.SameAs(firstContext.TypeTable));
                    Assert.That(firstContext.EncodeableFactory, Is.Not.SameAs(originalFactory));
                    Assert.That(secondContext.EncodeableFactory, Is.Not.SameAs(firstContext.EncodeableFactory));
                    Assert.That(firstContext.Server.NodeManager, Is.SameAs(first));
                    Assert.That(secondContext.Server.NodeManager, Is.SameAs(second));
                    Assert.That(firstContext.Server.MessageContext.Factory, Is.SameAs(firstContext.EncodeableFactory));
                    Assert.That(firstContext.Server.MessageContext.MaxMessageSize,
                        Is.EqualTo(server.MessageContext.MaxMessageSize));
                    Assert.That(firstContext.Server.MessageContext.MaxStringLength,
                        Is.EqualTo(server.MessageContext.MaxStringLength));
                    Assert.That(firstContext.Server.MessageContext.MaxArrayLength,
                        Is.EqualTo(server.MessageContext.MaxArrayLength));
                    Assert.That(firstContext.Server.MessageContext.MaxByteStringLength,
                        Is.EqualTo(server.MessageContext.MaxByteStringLength));
                    Assert.That(firstContext.Server.MessageContext.MaxEncodingNestingLevels,
                        Is.EqualTo(server.MessageContext.MaxEncodingNestingLevels));
                    Assert.That(firstContext.Server.MessageContext.MaxDecoderRecoveries,
                        Is.EqualTo(server.MessageContext.MaxDecoderRecoveries));
                    Assert.That(firstContext.TypeTable.FindSuperType(ObjectTypeIds.FolderType),
                        Is.EqualTo(ObjectTypeIds.BaseObjectType));
                });
            }

            Assert.Multiple(() =>
            {
                Assert.That(server.NodeManager, Is.SameAs(originalManager));
                Assert.That(server.TypeTree, Is.SameAs(originalTypes));
                Assert.That(server.Factory, Is.SameAs(originalFactory));
                Assert.That(originalTypes.FindSuperType(ObjectTypeIds.FolderType),
                    Is.EqualTo(ObjectTypeIds.BaseObjectType));
                Assert.That(originalTypes.CaptureSnapshot(out _, out _), Is.Not.SameAs(originalTypes));
            });
        }

        [Test]
        public void RegisterNodes_UnknownNodeIds_ReturnsInputNodeIds()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            ArrayOf<NodeId> input = new NodeId[]
            {
                new(1000u),
                new("register-me", 0)
            }.ToArrayOf();

            sut.RegisterNodes(ctx, input, out ArrayOf<NodeId> registered);

            Assert.That(registered.Count, Is.EqualTo(2));
            Assert.That(registered[0], Is.EqualTo(new NodeId(1000u)));
            Assert.That(registered[1], Is.EqualTo(new NodeId("register-me", 0)));
        }

        [Test]
        public void BrowseAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.BrowseAsync(
                    null!,
                    new ViewDescription(),
                    0u,
                    Array.Empty<BrowseDescription>().ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public void BrowseAsync_UnknownViewId_ThrowsBadViewIdUnknown()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var view = new ViewDescription { ViewId = new NodeId(99999u) };

            Assert.That(
                async () => await sut.BrowseAsync(
                    ctx,
                    view,
                    0u,
                    Array.Empty<BrowseDescription>().ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadViewIdUnknown));
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void BrowseAsyncNullViewIdWithVersionParametersThrowsViewParameterError(
            bool setTimestamp,
            bool setVersion)
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            // OPC 10000-4 Table 178: a timestamp/version for the entire AddressSpace
            // is not available, which is not the same as an unknown View.
            var view = new ViewDescription
            {
                Timestamp = setTimestamp ? DateTimeUtc.Now : DateTimeUtc.MinValue,
                ViewVersion = setVersion ? 3u : 0u
            };
            StatusCode expected = setTimestamp && setVersion
                ? StatusCodes.BadViewParameterMismatch
                : setTimestamp ? StatusCodes.BadViewTimestampInvalid : StatusCodes.BadViewVersionInvalid;

            Assert.That(
                async () => await sut.BrowseAsync(
                    ctx,
                    view,
                    0u,
                    new[] { new BrowseDescription { NodeId = ObjectIds.ObjectsFolder } }.ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(expected));
        }

        [Test]
        public async Task BrowseAsync_EmptyBatch_ReturnsEmptyResultsAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseAsync(
                ctx,
                new ViewDescription(),
                0u,
                Array.Empty<BrowseDescription>().ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.Zero);
        }

        [Test]
        public async Task BrowseAsync_UnknownNode_ReturnsBadNodeIdUnknownAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var nodeToBrowse = new BrowseDescription
            {
                NodeId = new NodeId(99999u),
                BrowseDirection = BrowseDirection.Forward
            };

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseAsync(
                ctx,
                new ViewDescription(),
                0u,
                new BrowseDescription[] { nodeToBrowse }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.EqualTo(1));
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(results[0].ContinuationPoint.IsNull, Is.True);
        }

        [Test]
        public async Task BrowseAsyncCompletedBrowseReturnsNullContinuationPointAsync()
        {
            IMasterNodeManager sut = m_server.CurrentInstance.NodeManager;
            using OperationContext ctx = CreateContext();

            var nodeToBrowse = new BrowseDescription
            {
                NodeId = ObjectIds.ViewsFolder,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                ResultMask = (uint)BrowseResultMask.All
            };

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseAsync(
                ctx,
                new ViewDescription(),
                0u,
                new BrowseDescription[] { nodeToBrowse }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.EqualTo(1));
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[0].ContinuationPoint.IsNull, Is.True);
        }

        [Test]
        public async Task BrowseAsync_UnknownReferenceType_ReturnsBadReferenceTypeIdInvalidAsync()
        {
            IMasterNodeManager sut = m_server.CurrentInstance.NodeManager;
            using OperationContext ctx = CreateContext();

            var nodeToBrowse = new BrowseDescription
            {
                NodeId = ObjectIds.ObjectsFolder,
                ReferenceTypeId = new NodeId(88888u),
                BrowseDirection = BrowseDirection.Forward
            };

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseAsync(
                ctx,
                new ViewDescription(),
                0u,
                new BrowseDescription[] { nodeToBrowse }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadReferenceTypeIdInvalid));
        }

        [Test]
        public async Task BrowseAsync_KnownNonReferenceType_ReturnsBadReferenceTypeIdInvalidAsync()
        {
            IMasterNodeManager sut = m_server.CurrentInstance.NodeManager;
            using OperationContext ctx = CreateContext();

            var nodeToBrowse = new BrowseDescription
            {
                NodeId = ObjectIds.ObjectsFolder,
                ReferenceTypeId = ObjectTypeIds.BaseObjectType,
                BrowseDirection = BrowseDirection.Forward
            };

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseAsync(
                ctx,
                new ViewDescription(),
                0u,
                new BrowseDescription[] { nodeToBrowse }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadReferenceTypeIdInvalid));
        }

        [Test]
        public async Task BrowseAsync_InvalidBrowseDirection_ReturnsBadBrowseDirectionInvalidAsync()
        {
            IMasterNodeManager sut = m_server.CurrentInstance.NodeManager;
            using OperationContext ctx = CreateContext();

            var nodeToBrowse = new BrowseDescription
            {
                NodeId = ObjectIds.ObjectsFolder,
                BrowseDirection = (BrowseDirection)99
            };

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseAsync(
                ctx,
                new ViewDescription(),
                0u,
                new BrowseDescription[] { nodeToBrowse }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadBrowseDirectionInvalid));
        }

        [Test]
        public async Task BrowseAsyncWhenPositiveContinuationQuotaIsExhaustedReturnsBadNoContinuationPointsAsync()
        {
            var sut = (MasterNodeManager)m_server.CurrentInstance.NodeManager;
            using OperationContext ctx = CreateContextWithContinuationStore();
            Assert.That(sut.MaxContinuationPointsPerBrowse, Is.EqualTo(1u));

            var nodeToBrowse = new BrowseDescription
            {
                NodeId = ObjectIds.RootFolder,
                BrowseDirection = BrowseDirection.Forward
            };

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseAsync(
                ctx,
                new ViewDescription(),
                1u,
                [nodeToBrowse, nodeToBrowse],
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.EqualTo(2));
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[0].References, Has.Count.EqualTo(1));
            Assert.That(results[0].ContinuationPoint.IsEmpty, Is.False);
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.BadNoContinuationPoints));
            Assert.That(results[1].ContinuationPoint.IsEmpty, Is.True);

            (ArrayOf<BrowseResult> released, _) = await sut.BrowseNextAsync(
                ctx, true, [results[0].ContinuationPoint]).ConfigureAwait(false);
            Assert.That(released[0].StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public void BrowseNextAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.BrowseNextAsync(
                    null!,
                    false,
                    Array.Empty<ByteString>().ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public async Task BrowseNextAsync_EmptyBatch_ReturnsEmptyResultsAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseNextAsync(
                ctx,
                false,
                Array.Empty<ByteString>().ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.Zero);
        }

        [Test]
        public async Task BrowseNextAsync_InvalidContinuationPoint_ReturnsBadContinuationPointInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            ArrayOf<ByteString> continuationPoints = new ByteString[]
            {
                new byte[] { 1, 2, 3, 4 }.ToByteString()
            }.ToArrayOf();

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseNextAsync(
                ctx,
                false,
                continuationPoints,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.EqualTo(1));
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
            Assert.That(results[0].ContinuationPoint.IsNull, Is.True);
        }

        [Test]
        public async Task BrowseNextAsync_ReleaseInvalidContinuationPoint_ReturnsGoodAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            ArrayOf<ByteString> continuationPoints = new ByteString[]
            {
                new byte[] { 1, 2, 3, 4 }.ToByteString()
            }.ToArrayOf();

            (ArrayOf<BrowseResult> results, _) = await sut.BrowseNextAsync(
                ctx,
                true,
                continuationPoints,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.EqualTo(1));
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[0].ContinuationPoint.IsNull, Is.True);
        }

        [Test]
        public async Task BrowseNextAsyncWhenPositiveContinuationQuotaIsExhaustedReturnsBadNoContinuationPointsAsync()
        {
            var sut = (MasterNodeManager)m_server.CurrentInstance.NodeManager;
            using OperationContext ctx = CreateContextWithContinuationStore();
            Assert.That(sut.MaxContinuationPointsPerBrowse, Is.EqualTo(1u));
            var nodeToBrowse = new BrowseDescription
            {
                NodeId = ObjectIds.RootFolder,
                BrowseDirection = BrowseDirection.Forward
            };

            var firstResults = new List<BrowseResult>();
            for (int ii = 0; ii < 2; ii++)
            {
                (ArrayOf<BrowseResult> results, _) = await sut.BrowseAsync(
                    ctx,
                    new ViewDescription(),
                    1u,
                    [nodeToBrowse],
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
                firstResults.AddRange(results.ToList());
            }

            Assert.That(firstResults, Has.Count.EqualTo(2));
            foreach (BrowseResult result in firstResults)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.References, Has.Count.EqualTo(1));
                Assert.That(result.ContinuationPoint.IsEmpty, Is.False);
            }

            (ArrayOf<BrowseResult> finalResults, _) = await sut.BrowseNextAsync(
                ctx,
                false,
                [firstResults[0].ContinuationPoint, firstResults[1].ContinuationPoint],
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(finalResults.Count, Is.EqualTo(2));
            Assert.That(finalResults[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(finalResults[0].References, Has.Count.EqualTo(1));
            Assert.That(finalResults[0].ContinuationPoint.IsEmpty, Is.False);
            Assert.That(finalResults[1].StatusCode, Is.EqualTo(StatusCodes.BadNoContinuationPoints));
            Assert.That(finalResults[1].ContinuationPoint.IsEmpty, Is.True);

            (ArrayOf<BrowseResult> released, _) = await sut.BrowseNextAsync(
                ctx, true, [finalResults[0].ContinuationPoint]).ConfigureAwait(false);
            Assert.That(released[0].StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task TranslateBrowsePathsToNodeIdsAsync_EmptyBatch_ReturnsEmptyResultsAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<BrowsePathResult> results, _) = await sut.TranslateBrowsePathsToNodeIdsAsync(
                ctx,
                Array.Empty<BrowsePath>().ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.Zero);
        }

        [Test]
        public async Task TranslateBrowsePathsToNodeIdsAsync_UnknownStartingNode_ReturnsBadNodeIdUnknownAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var browsePath = new BrowsePath
            {
                StartingNode = new NodeId(99999u),
                RelativePath = new RelativePath
                {
                    Elements = new RelativePathElement[]
                    {
                        new() { TargetName = new QualifiedName("Any", 0) }
                    }.ToArrayOf()
                }
            };

            (ArrayOf<BrowsePathResult> results, _) = await sut.TranslateBrowsePathsToNodeIdsAsync(
                ctx,
                new BrowsePath[] { browsePath }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task TranslateBrowsePathsToNodeIdsAsync_EmptyRelativePath_ReturnsBadNothingToDoAsync()
        {
            IMasterNodeManager sut = m_server.CurrentInstance.NodeManager;
            using OperationContext ctx = CreateContext();

            var browsePath = new BrowsePath
            {
                StartingNode = ObjectIds.ObjectsFolder,
                RelativePath = new RelativePath()
            };

            (ArrayOf<BrowsePathResult> results, _) = await sut.TranslateBrowsePathsToNodeIdsAsync(
                ctx,
                new BrowsePath[] { browsePath }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo));
        }

        [Test]
        public async Task TranslateBrowsePathsToNodeIdsAsync_NullTargetName_ReturnsBadBrowseNameInvalidAsync()
        {
            IMasterNodeManager sut = m_server.CurrentInstance.NodeManager;
            using OperationContext ctx = CreateContext();

            var browsePath = new BrowsePath
            {
                StartingNode = ObjectIds.ObjectsFolder,
                RelativePath = new RelativePath
                {
                    Elements = new RelativePathElement[]
                    {
                        new()
                    }.ToArrayOf()
                }
            };

            (ArrayOf<BrowsePathResult> results, _) = await sut.TranslateBrowsePathsToNodeIdsAsync(
                ctx,
                new BrowsePath[] { browsePath }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadBrowseNameInvalid));
        }

        [Test]
        public void ReadAsync_NegativeMaxAge_ThrowsBadMaxAgeInvalid()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            Assert.That(
                async () => await sut.ReadAsync(
                    ctx,
                    -1.0,
                    TimestampsToReturn.Neither,
                    Array.Empty<ReadValueId>().ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadMaxAgeInvalid));
        }

        [Test]
        public void ReadAsync_InvalidTimestampsToReturn_ThrowsBadTimestampsToReturnInvalid()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            Assert.That(
                async () => await sut.ReadAsync(
                    ctx,
                    0.0,
                    (TimestampsToReturn)99,
                    Array.Empty<ReadValueId>().ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadTimestampsToReturnInvalid));
        }

        [Test]
        public async Task ReadAsync_EmptyBatch_ReturnsEmptyResultsAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                ctx,
                0.0,
                TimestampsToReturn.Neither,
                Array.Empty<ReadValueId>().ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(values.Count, Is.Zero);
        }

        [Test]
        public async Task ReadAsync_NullNodeId_ReturnsBadNodeIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                ctx,
                0.0,
                TimestampsToReturn.Neither,
                new ReadValueId[] { new() { AttributeId = Attributes.Value } }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public async Task ReadAsync_InvalidAttributeId_ReturnsBadAttributeIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var readValueId = new ReadValueId { NodeId = ObjectIds.Server, AttributeId = 0 };

            (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                ctx,
                0.0,
                TimestampsToReturn.Neither,
                new ReadValueId[] { readValueId }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadAttributeIdInvalid));
        }

        [Test]
        public async Task ReadAsync_UnknownNode_ReturnsBadNodeIdUnknownAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var readValueId = new ReadValueId { NodeId = new NodeId(99999u), AttributeId = Attributes.Value };

            (ArrayOf<DataValue> values, _) = await sut.ReadAsync(
                ctx,
                0.0,
                TimestampsToReturn.Neither,
                new ReadValueId[] { readValueId }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void WriteAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.WriteAsync(
                    null!,
                    Array.Empty<WriteValue>().ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public async Task WriteAsync_EmptyBatch_ReturnsEmptyResultsAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<StatusCode> results, _) = await sut.WriteAsync(
                ctx,
                Array.Empty<WriteValue>().ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.Zero);
        }

        [Test]
        public async Task WriteAsync_NullNodeId_ReturnsBadNodeIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<StatusCode> results, _) = await sut.WriteAsync(
                ctx,
                new WriteValue[] { new() { AttributeId = Attributes.Value } }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0], Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public async Task WriteAsync_UnknownNode_ReturnsBadNodeIdUnknownAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var writeValue = new WriteValue
            {
                NodeId = new NodeId(99999u),
                AttributeId = Attributes.Value,
                Value = new DataValue(new Variant(123))
            };

            (ArrayOf<StatusCode> results, _) = await sut.WriteAsync(
                ctx,
                new WriteValue[] { writeValue }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0], Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        /// <summary>
        /// Part 4 §6.5.8: a write the dispatcher rejects before it reaches a node manager
        /// is a failed invocation and raises an AuditWriteUpdateEvent.
        /// </summary>
        [Test]
        public async Task WriteAsyncRejectedItemIsAuditedAsync()
        {
            var audits = new List<AuditEventState>();
            using MasterNodeManager sut = CreateAuditingMasterNodeManager(audits);
            using OperationContext ctx = CreateContext();

            (ArrayOf<StatusCode> results, _) = await sut.WriteAsync(
                ctx,
                new WriteValue[]
                {
                    new()
                    {
                        NodeId = new NodeId(99999u),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(123))
                    }
                }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(results[0]), Is.True);
            AuditWriteUpdateEventState audit = audits.OfType<AuditWriteUpdateEventState>().Single();
            Assert.That(audit.Status!.Value, Is.False);
        }

        /// <summary>
        /// Part 4 §6.5.9: a call the dispatcher rejects before it reaches a node manager
        /// is a failed invocation and raises an AuditUpdateMethodEvent.
        /// </summary>
        [Test]
        public async Task CallAsyncRejectedItemIsAuditedAsync()
        {
            var audits = new List<AuditEventState>();
            using MasterNodeManager sut = CreateAuditingMasterNodeManager(audits);
            using OperationContext ctx = CreateContext();

            (ArrayOf<CallMethodResult> results, _) = await sut.CallAsync(
                ctx,
                new CallMethodRequest[]
                {
                    new()
                    {
                        ObjectId = new NodeId(99998u),
                        MethodId = new NodeId(99999u),
                        InputArguments = new Variant[]
                        {
                            new(new byte[] { 0x53, 0x45, 0x43, 0x52, 0x45, 0x54 }.ToByteString())
                        }.ToArrayOf()
                    }
                }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(results[0].StatusCode), Is.True);
            AuditUpdateMethodEventState audit = audits.OfType<AuditUpdateMethodEventState>().Single();
            Assert.That(audit.Status!.Value, Is.False);
            // a rejected call may carry a private key or password; it is not audited.
            Assert.That(audit.InputArguments?.Value.Count ?? 0, Is.Zero);
        }

        [Test]
        public void HistoryReadAsync_NullDetails_ThrowsBadHistoryOperationInvalid()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            Assert.That(
                async () => await sut.HistoryReadAsync(
                    ctx,
                    default,
                    TimestampsToReturn.Neither,
                    false,
                    Array.Empty<HistoryReadValueId>().ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadHistoryOperationInvalid));
        }

        [Test]
        public async Task HistoryReadAsync_EmptyBatch_ReturnsEmptyResultsAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<HistoryReadResult> results, _) = await sut.HistoryReadAsync(
                ctx,
                new ExtensionObject(new ReadRawModifiedDetails()),
                TimestampsToReturn.Neither,
                false,
                Array.Empty<HistoryReadValueId>().ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.Zero);
        }

        [Test]
        public async Task HistoryReadAsync_NullNodeId_ReturnsBadNodeIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<HistoryReadResult> results, _) = await sut.HistoryReadAsync(
                ctx,
                new ExtensionObject(new ReadRawModifiedDetails()),
                TimestampsToReturn.Neither,
                false,
                new HistoryReadValueId[] { new() }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public async Task HistoryReadAsync_UnknownNode_ReturnsBadNodeIdUnknownAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var historyReadValueId = new HistoryReadValueId { NodeId = new NodeId(99999u) };

            (ArrayOf<HistoryReadResult> results, _) = await sut.HistoryReadAsync(
                ctx,
                new ExtensionObject(new ReadRawModifiedDetails()),
                TimestampsToReturn.Neither,
                false,
                new HistoryReadValueId[] { historyReadValueId }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task HistoryUpdateAsync_EmptyBatch_ReturnsEmptyResultsAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<HistoryUpdateResult> results, _) = await sut.HistoryUpdateAsync(
                ctx,
                Array.Empty<ExtensionObject>().ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.Zero);
        }

        [Test]
        public async Task HistoryUpdateAsync_NullNodeId_ReturnsBadNodeIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var details = new ExtensionObject(new UpdateDataDetails
            {
                PerformInsertReplace = PerformUpdateType.Insert
            });

            (ArrayOf<HistoryUpdateResult> results, _) = await sut.HistoryUpdateAsync(
                ctx,
                new ExtensionObject[] { details }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public async Task HistoryUpdateAsync_UnknownNode_ReturnsBadNodeIdUnknownAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var details = new ExtensionObject(new UpdateDataDetails
            {
                NodeId = new NodeId(99999u),
                PerformInsertReplace = PerformUpdateType.Insert
            });

            (ArrayOf<HistoryUpdateResult> results, _) = await sut.HistoryUpdateAsync(
                ctx,
                new ExtensionObject[] { details }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void CallAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.CallAsync(
                    null!,
                    Array.Empty<CallMethodRequest>().ToArrayOf(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public async Task CallAsync_EmptyBatch_ReturnsEmptyResultsAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<CallMethodResult> results, _) = await sut.CallAsync(
                ctx,
                Array.Empty<CallMethodRequest>().ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results.Count, Is.Zero);
        }

        [Test]
        public async Task CallAsync_NullObjectId_ReturnsBadNodeIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            (ArrayOf<CallMethodResult> results, _) = await sut.CallAsync(
                ctx,
                new CallMethodRequest[] { new() }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public async Task CallAsync_NullMethodId_ReturnsBadMethodInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var request = new CallMethodRequest { ObjectId = ObjectIds.Server };

            (ArrayOf<CallMethodResult> results, _) = await sut.CallAsync(
                ctx,
                new CallMethodRequest[] { request }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));
        }

        [Test]
        public async Task CallAsync_UnknownObject_ReturnsBadNodeIdUnknownAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var request = new CallMethodRequest
            {
                ObjectId = new NodeId(99999u),
                MethodId = new NodeId(99998u)
            };

            (ArrayOf<CallMethodResult> results, _) = await sut.CallAsync(
                ctx,
                new CallMethodRequest[] { request }.ToArrayOf(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void CreateMonitoredItemsAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.CreateMonitoredItemsAsync(
                    null!,
                    1u,
                    0.0,
                    TimestampsToReturn.Both,
                    Array.Empty<MonitoredItemCreateRequest>().ToArrayOf(),
                    [],
                    [],
                    [],
                    false,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public void CreateMonitoredItemsAsync_NullErrors_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            Assert.That(
                async () => await sut.CreateMonitoredItemsAsync(
                    ctx,
                    1u,
                    0.0,
                    TimestampsToReturn.Both,
                    Array.Empty<MonitoredItemCreateRequest>().ToArrayOf(),
                    null!,
                    [],
                    [],
                    false,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("errors"));
        }

        [Test]
        public void CreateMonitoredItemsAsync_NullMonitoredItems_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            Assert.That(
                async () => await sut.CreateMonitoredItemsAsync(
                    ctx,
                    1u,
                    0.0,
                    TimestampsToReturn.Both,
                    Array.Empty<MonitoredItemCreateRequest>().ToArrayOf(),
                    [],
                    [],
                    null!,
                    false,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("monitoredItems"));
        }

        [Test]
        public void CreateMonitoredItemsAsync_NegativePublishingInterval_ThrowsArgumentOutOfRangeException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            Assert.That(
                async () => await sut.CreateMonitoredItemsAsync(
                    ctx,
                    1u,
                    -1.0,
                    TimestampsToReturn.Both,
                    Array.Empty<MonitoredItemCreateRequest>().ToArrayOf(),
                    [],
                    [],
                    [],
                    false,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentOutOfRangeException>()
                    .With.Property("ParamName").EqualTo("publishingInterval"));
        }

        [Test]
        public void CreateMonitoredItemsAsync_InvalidTimestampsToReturn_ThrowsBadTimestampsToReturnInvalid()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            Assert.That(
                async () => await sut.CreateMonitoredItemsAsync(
                    ctx,
                    1u,
                    0.0,
                    (TimestampsToReturn)99,
                    Array.Empty<MonitoredItemCreateRequest>().ToArrayOf(),
                    [],
                    [],
                    [],
                    false,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadTimestampsToReturnInvalid));
        }

        [Test]
        public void ModifyMonitoredItemsAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.ModifyMonitoredItemsAsync(
                    null!,
                    TimestampsToReturn.Both,
                    [],
                    Array.Empty<MonitoredItemModifyRequest>().ToArrayOf(),
                    [],
                    [],
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public void ModifyMonitoredItemsAsync_InvalidTimestampsToReturn_ThrowsBadTimestampsToReturnInvalid()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            Assert.That(
                async () => await sut.ModifyMonitoredItemsAsync(
                    ctx,
                    (TimestampsToReturn)99,
                    [],
                    Array.Empty<MonitoredItemModifyRequest>().ToArrayOf(),
                    [],
                    [],
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadTimestampsToReturnInvalid));
        }

        [Test]
        public void DeleteMonitoredItemsAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.DeleteMonitoredItemsAsync(
                    null!,
                    1u,
                    [],
                    [],
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public async Task DeleteMonitoredItemsAsync_UnknownItem_ReturnsBadMonitoredItemIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            IMonitoredItem item = new Mock<IMonitoredItem>().Object;
            var itemsToDelete = new List<IMonitoredItem> { item };
            var errors = new List<ServiceResult> { ServiceResult.Good };

            await sut.DeleteMonitoredItemsAsync(
                ctx,
                1u,
                itemsToDelete,
                errors,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
        }

        [Test]
        public async Task DeleteMonitoredItemsAsyncDetachedItemReturnsGoodAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using MonitoredItem item = CreateDetachedMonitoredItem();
            var itemsToDelete = new List<IMonitoredItem> { item };
            var errors = new List<ServiceResult> { ServiceResult.Good };

            using OperationContext context = CreateContext();
            await sut.DeleteMonitoredItemsAsync(
                context,
                1u,
                itemsToDelete,
                errors,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ModifyMonitoredItemsAsyncDetachedItemUpdatesParametersAndKeepsBadDataAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using MonitoredItem item = CreateDetachedMonitoredItem();
            ((IMonitoredItemGenerationBinding)item).Invalidate(terminal: false);
            Assert.That(item.IsReadyToPublish, Is.True);
            var request = new MonitoredItemModifyRequest
            {
                MonitoredItemId = item.Id,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 43,
                    SamplingInterval = 2000,
                    QueueSize = 4,
                    DiscardOldest = true
                }
            };
            var errors = new List<ServiceResult> { ServiceResult.Good };
            var filterResults = new List<MonitoringFilterResult> { null! };

            using OperationContext context = CreateContext();
            await sut.ModifyMonitoredItemsAsync(
                context,
                TimestampsToReturn.Both,
                [item],
                new[] { request }.ToArrayOf(),
                errors,
                filterResults,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Queue<MonitoredItemNotification> notifications = Publish(item);
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
                Assert.That(request.Processed, Is.True);
                Assert.That(item.ClientHandle, Is.EqualTo(43U));
                Assert.That(item.SamplingInterval, Is.EqualTo(2000));
                Assert.That(item.QueueSize, Is.EqualTo(4U));
                Assert.That(((IMonitoredItemGenerationBinding)item).IsSourceUnavailable, Is.True);
                Assert.That(notifications, Has.Count.EqualTo(1));
            });
            Assert.That(notifications.Peek().ClientHandle, Is.EqualTo(43U));
            Assert.That(notifications.Peek().Value.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task ModifyMonitoredItemsAsyncDetachedItemNegativeIntervalUsesPublishingIntervalAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using MonitoredItem item = CreateDetachedMonitoredItem();
            var subscription = new Mock<ISubscription>();
            subscription.SetupGet(value => value.PublishingInterval).Returns(750);
            item.SubscriptionCallback = subscription.Object;
            var request = new MonitoredItemModifyRequest
            {
                MonitoredItemId = item.Id,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 43,
                    SamplingInterval = -1,
                    QueueSize = 1,
                    DiscardOldest = true
                }
            };
            var errors = new List<ServiceResult> { ServiceResult.Good };
            var filterResults = new List<MonitoringFilterResult> { null! };

            using OperationContext context = CreateContext();
            await sut.ModifyMonitoredItemsAsync(
                context,
                TimestampsToReturn.Both,
                [item],
                new[] { request }.ToArrayOf(),
                errors,
                filterResults,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            Assert.That(item.SamplingInterval, Is.EqualTo(750));
        }

        [Test]
        public async Task ModifyMonitoredItemsAsyncDetachedItemWithFilterReportsUnsupportedFilterAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using MonitoredItem item = CreateDetachedMonitoredItem();
            ((IMonitoredItemGenerationBinding)item).Invalidate(terminal: false);
            var request = new MonitoredItemModifyRequest
            {
                MonitoredItemId = item.Id,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 44,
                    SamplingInterval = 2000,
                    QueueSize = 4,
                    Filter = new ExtensionObject(new DataChangeFilter())
                }
            };
            var errors = new List<ServiceResult> { ServiceResult.Good };
            var filterResults = new List<MonitoringFilterResult> { null! };

            using OperationContext context = CreateContext();
            await sut.ModifyMonitoredItemsAsync(
                context,
                TimestampsToReturn.Both,
                [item],
                new[] { request }.ToArrayOf(),
                errors,
                filterResults,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadMonitoredItemFilterUnsupported));
                Assert.That(item.ClientHandle, Is.Not.EqualTo(44U));
            });
        }

        [Test]
        public async Task ModifyMonitoredItemsAsyncDetachedVariableKeepsSourceMetadataAsync()
        {
            var variable = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("DetachedVariable", 2),
                BrowseName = new QualifiedName("DetachedVariable", 2),
                DataType = DataTypeIds.Double,
                MinimumSamplingInterval = 5000
            };
            var euRange = new Range { Low = 0, High = 100 };
            variable.AddChild(new PropertyState(variable)
            {
                BrowseName = QualifiedName.From(BrowseNames.EURange),
                Value = new Variant(new ExtensionObject(euRange))
            });
            using MasterNodeManager sut = CreateMasterNodeManager();
            using MonitoredItem item = CreateDetachedMonitoredItem(
                managerHandle: new NodeHandle(variable.NodeId, variable));
            ((IMonitoredItemGenerationBinding)item).Invalidate(terminal: false);

            // changes to the node after it left the address space do not reach the snapshot.
            euRange.High = 1;
            variable.MinimumSamplingInterval = 0;

            var request = new MonitoredItemModifyRequest
            {
                MonitoredItemId = item.Id,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 45,
                    SamplingInterval = 2000,
                    QueueSize = 1,
                    DiscardOldest = true,
                    Filter = new ExtensionObject(new DataChangeFilter
                    {
                        Trigger = DataChangeTrigger.StatusValue,
                        DeadbandType = (uint)DeadbandType.Percent,
                        DeadbandValue = 10
                    })
                }
            };
            var errors = new List<ServiceResult> { ServiceResult.Good };
            var filterResults = new List<MonitoringFilterResult> { null! };

            using OperationContext context = CreateContext();
            await sut.ModifyMonitoredItemsAsync(
                context,
                TimestampsToReturn.Both,
                [item],
                new[] { request }.ToArrayOf(),
                errors,
                filterResults,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(errors[0]), Is.True, errors[0]?.ToString());
                Assert.That(item.ClientHandle, Is.EqualTo(45U));
                Assert.That(item.SamplingInterval, Is.EqualTo(5000));
                Assert.That(item.ToStorableMonitoredItem().Range, Is.EqualTo(100));
            });
        }

        [Test]
        public void SetMonitoringModeAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.SetMonitoringModeAsync(
                    null!,
                    MonitoringMode.Reporting,
                    [],
                    [],
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public async Task SetMonitoringModeAsync_UnknownItem_ReturnsBadMonitoredItemIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            IMonitoredItem item = new Mock<IMonitoredItem>().Object;
            var itemsToModify = new List<IMonitoredItem> { item };
            var errors = new List<ServiceResult> { ServiceResult.Good };

            await sut.SetMonitoringModeAsync(
                ctx,
                MonitoringMode.Reporting,
                itemsToModify,
                errors,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SetMonitoringModeAsyncUnboundItemReportsOnlyConfirmedNodeLossAsync(bool lost)
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using MonitoredItem item = CreateDetachedMonitoredItem(MonitoringMode.Disabled);
            var binding = (IMonitoredItemGenerationBinding)item;
            if (lost)
            {
                binding.Invalidate(terminal: false);
            }
            long revision = binding.SourceRevision;
            var errors = new List<ServiceResult> { ServiceResult.Good };

            using OperationContext context = CreateContext();
            await sut.SetMonitoringModeAsync(
                context,
                MonitoringMode.Reporting,
                [item],
                errors,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(item.MonitoringMode, Is.EqualTo(MonitoringMode.Reporting));
            Queue<MonitoredItemNotification> notifications = Publish(item);
            Assert.That(notifications, Has.Count.EqualTo(lost ? 1 : 0));
            Assert.That(binding.IsDeleted, Is.EqualTo(lost));
            Assert.That(binding.SourceRevision, Is.EqualTo(revision));
            Assert.That(item.NodeManager, Is.Null);
            if (lost)
            {
                Assert.That(notifications.Peek().Value.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            }
        }

        [Test]
        public void TransferMonitoredItemsAsync_NullContext_ThrowsArgumentNullException()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();

            Assert.That(
                async () => await sut.TransferMonitoredItemsAsync(
                    null!,
                    false,
                    [],
                    [],
                    new MonitoredItemTransferOptions(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ArgumentNullException>()
                    .With.Property("ParamName").EqualTo("context"));
        }

        [Test]
        public async Task TransferMonitoredItemsAsync_NullMonitoredItem_ReturnsBadMonitoredItemIdInvalidAsync()
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using OperationContext ctx = CreateContext();

            var monitoredItems = new List<IMonitoredItem> { null! };
            var errors = new List<ServiceResult> { ServiceResult.Good };

            await sut.TransferMonitoredItemsAsync(
                ctx,
                false,
                monitoredItems,
                errors,
                new MonitoredItemTransferOptions(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TransferMonitoredItemsAsyncUnboundItemReportsOnlyConfirmedNodeLossAsync(bool lost)
        {
            using MasterNodeManager sut = CreateMasterNodeManager();
            using MonitoredItem item = CreateDetachedMonitoredItem();
            var binding = (IMonitoredItemGenerationBinding)item;
            if (lost)
            {
                binding.Invalidate(terminal: false);
                Assert.That(Publish(item), Has.Count.EqualTo(1));
            }
            long revision = binding.SourceRevision;
            var errors = new List<ServiceResult> { ServiceResult.Good };

            using OperationContext context = CreateContext();
            await sut.TransferMonitoredItemsAsync(
                context,
                true,
                [item],
                errors,
                new MonitoredItemTransferOptions(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Queue<MonitoredItemNotification> notifications = Publish(item);
            Assert.That(notifications, Has.Count.EqualTo(lost ? 1 : 0));
            Assert.That(binding.IsDeleted, Is.EqualTo(lost));
            Assert.That(binding.SourceRevision, Is.EqualTo(revision));
            Assert.That(item.NodeManager, Is.Null);
            if (lost)
            {
                Assert.That(notifications.Peek().Value.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            }
        }

        [Test]
        public async Task TransferMonitoredItemsAsyncOwnerFailureLogsAndAllowsRetryAsync()
        {
            var sourceSession = new Mock<ISession>();
            sourceSession.SetupGet(session => session.Id).Returns(new NodeId(Guid.NewGuid()));
            sourceSession.SetupGet(session => session.EffectiveIdentity)
                .Returns(new Mock<IUserIdentity>().Object);
            sourceSession.SetupGet(session => session.PreferredLocales).Returns([]);
            var destinationSession = new Mock<ISession>();
            destinationSession.SetupGet(session => session.Id).Returns(new NodeId(Guid.NewGuid()));
            destinationSession.SetupGet(session => session.EffectiveIdentity)
                .Returns(new Mock<IUserIdentity>().Object);
            destinationSession.SetupGet(session => session.PreferredLocales).Returns([]);
            var owner = new Mock<IAsyncNodeManager>();
            var laterOwner = new Mock<IAsyncNodeManager>();
            ISession observedOwner = sourceSession.Object;
            ISession observedLaterOwner = sourceSession.Object;
            int ownerForwardCalls = 0;
            int laterForwardCalls = 0;
            bool failNextDestinationCallback = true;

            owner.Setup(nodeManager => nodeManager.TransferMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<bool>(),
                    It.IsAny<IList<IMonitoredItem>>(),
                    It.IsAny<IList<bool>>(),
                    It.IsAny<IList<ServiceResult>>(),
                    It.IsAny<MonitoredItemTransferOptions>(),
                    It.IsAny<CancellationToken>()))
                .Callback<OperationContext, bool, IList<IMonitoredItem>, IList<bool>, IList<ServiceResult>, MonitoredItemTransferOptions, CancellationToken>(
                    (context, sendInitialValues, monitoredItems, processedItems, errors, transferOptions, _) =>
                    {
                        for (int ii = 0; ii < monitoredItems.Count; ii++)
                        {
                            if (!processedItems[ii] &&
                                ReferenceEquals(monitoredItems[ii].NodeManager, owner.Object))
                            {
                                processedItems[ii] = true;
                                errors[ii] = ServiceResult.Good;
                                if (sendInitialValues &&
                                    !transferOptions.DeferInitialValues)
                                {
                                    monitoredItems[ii].SetupResendDataTrigger();
                                }
                            }
                        }
                        observedOwner = context.Session;
                        ownerForwardCalls++;
                    })
                .Returns(default(ValueTask));
            laterOwner.Setup(nodeManager => nodeManager.TransferMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<bool>(),
                    It.IsAny<IList<IMonitoredItem>>(),
                    It.IsAny<IList<bool>>(),
                    It.IsAny<IList<ServiceResult>>(),
                    It.IsAny<MonitoredItemTransferOptions>(),
                    It.IsAny<CancellationToken>()))
                .Callback<OperationContext, bool, IList<IMonitoredItem>, IList<bool>, IList<ServiceResult>, MonitoredItemTransferOptions, CancellationToken>(
                    (context, sendInitialValues, monitoredItems, processedItems, errors, transferOptions, _) =>
                    {
                        for (int ii = 0; ii < monitoredItems.Count; ii++)
                        {
                            if (!processedItems[ii] &&
                                ReferenceEquals(monitoredItems[ii].NodeManager, laterOwner.Object))
                            {
                                processedItems[ii] = true;
                                errors[ii] = ServiceResult.Good;
                                if (sendInitialValues &&
                                    !transferOptions.DeferInitialValues)
                                {
                                    monitoredItems[ii].SetupResendDataTrigger();
                                }
                            }
                        }
                        observedLaterOwner = context.Session;
                        laterForwardCalls++;
                        if (ReferenceEquals(context.Session, destinationSession.Object) &&
                            failNextDestinationCallback)
                        {
                            failNextDestinationCallback = false;
                            throw new InvalidOperationException("Later owner failed.");
                        }
                    })
                .Returns(default(ValueTask));

            using MasterNodeManager sut = DeterministicServerMock.CreateIsolatedMasterNodeManager(
                m_server.CurrentInstance,
                m_fixture.Config,
                additionalAsyncManagers: [owner.Object, laterOwner.Object]);
            using MonitoredItem item = CreateMonitoredItem(owner.Object, sourceSession.Object, 2, 3, 42);
            using MonitoredItem laterItem = CreateMonitoredItem(laterOwner.Object, sourceSession.Object, 4, 5, 84);

            var failedErrors = new List<ServiceResult> { null!, null! };
            using var failedContext = new OperationContext(destinationSession.Object, DiagnosticsMasks.None);
            await sut.TransferMonitoredItemsAsync(
                failedContext,
                true,
                [item, laterItem],
                failedErrors,
                new MonitoredItemTransferOptions(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(observedOwner, Is.SameAs(destinationSession.Object));
                Assert.That(observedLaterOwner, Is.SameAs(destinationSession.Object));
                Assert.That(ownerForwardCalls, Is.EqualTo(1));
                Assert.That(laterForwardCalls, Is.EqualTo(1));
                Assert.That(failedErrors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(failedErrors[1].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(item.IsResendData, Is.True);
                Assert.That(laterItem.IsResendData, Is.False);
            });
            _ = Publish(item);

            var retryErrors = new List<ServiceResult> { null!, null! };
            using var retryContext = new OperationContext(destinationSession.Object, DiagnosticsMasks.None);
            await sut.TransferMonitoredItemsAsync(
                retryContext,
                false,
                [item, laterItem],
                retryErrors,
                new MonitoredItemTransferOptions(),
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(observedOwner, Is.SameAs(destinationSession.Object));
                Assert.That(observedLaterOwner, Is.SameAs(destinationSession.Object));
                Assert.That(item.IsResendData, Is.False);
                Assert.That(laterItem.IsResendData, Is.False);
                Assert.That(Publish(item), Is.Empty);
                Assert.That(Publish(laterItem), Is.Empty);
            });
        }

        [Test]
        public async Task TransferMonitoredItemsAsyncFlowsExplicitOptionsToEachOwnerAsync()
        {
            var destinationSession = new Mock<ISession>();
            destinationSession.SetupGet(session => session.Id).Returns(new NodeId(Guid.NewGuid()));
            destinationSession.SetupGet(session => session.EffectiveIdentity)
                .Returns(new Mock<IUserIdentity>().Object);
            destinationSession.SetupGet(session => session.PreferredLocales).Returns([]);
            OperationContext destinationContext = new(destinationSession.Object, DiagnosticsMasks.None);
            var sourceSession = new Mock<ISession>();
            sourceSession.SetupGet(session => session.EffectiveIdentity)
                .Returns(new Mock<IUserIdentity>().Object);
            sourceSession.SetupGet(session => session.PreferredLocales).Returns([]);

            var firstOwner = new Mock<IAsyncNodeManager>();
            var secondOwner = new Mock<IAsyncNodeManager>();
            OperationContext? firstContext = null;
            OperationContext? secondContext = null;
            MonitoredItemTransferOptions? firstOptions = null;
            MonitoredItemTransferOptions? secondOptions = null;

            firstOwner.Setup(nodeManager => nodeManager.TransferMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<bool>(),
                    It.IsAny<IList<IMonitoredItem>>(),
                    It.IsAny<IList<bool>>(),
                    It.IsAny<IList<ServiceResult>>(),
                    It.IsAny<MonitoredItemTransferOptions>(),
                    It.IsAny<CancellationToken>()))
                .Callback<OperationContext, bool, IList<IMonitoredItem>, IList<bool>, IList<ServiceResult>,
                    MonitoredItemTransferOptions, CancellationToken>(
                    (context, _, monitoredItems, processedItems, errors, transferOptions, _) =>
                    {
                        firstContext = context;
                        firstOptions = transferOptions;
                        for (int ii = 0; ii < monitoredItems.Count; ii++)
                        {
                            if (!processedItems[ii] &&
                                ReferenceEquals(monitoredItems[ii].NodeManager, firstOwner.Object))
                            {
                                processedItems[ii] = true;
                                errors[ii] = ServiceResult.Good;
                            }
                        }
                    })
                .Returns(default(ValueTask));

            secondOwner.Setup(nodeManager => nodeManager.TransferMonitoredItemsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<bool>(),
                    It.IsAny<IList<IMonitoredItem>>(),
                    It.IsAny<IList<bool>>(),
                    It.IsAny<IList<ServiceResult>>(),
                    It.IsAny<MonitoredItemTransferOptions>(),
                    It.IsAny<CancellationToken>()))
                .Callback<OperationContext, bool, IList<IMonitoredItem>, IList<bool>, IList<ServiceResult>,
                    MonitoredItemTransferOptions, CancellationToken>(
                    (context, _, monitoredItems, processedItems, errors, transferOptions, _) =>
                    {
                        secondContext = context;
                        secondOptions = transferOptions;
                        for (int ii = 0; ii < monitoredItems.Count; ii++)
                        {
                            if (!processedItems[ii] &&
                                ReferenceEquals(monitoredItems[ii].NodeManager, secondOwner.Object))
                            {
                                processedItems[ii] = true;
                                errors[ii] = ServiceResult.Good;
                            }
                        }
                    })
                .Returns(default(ValueTask));

            using MasterNodeManager sut = DeterministicServerMock.CreateIsolatedMasterNodeManager(
                m_server.CurrentInstance,
                m_fixture.Config,
                additionalAsyncManagers: [firstOwner.Object, secondOwner.Object]);
            using MonitoredItem firstItem = CreateMonitoredItem(firstOwner.Object, sourceSession.Object, 6, 7, 126);
            using MonitoredItem secondItem = CreateMonitoredItem(secondOwner.Object, sourceSession.Object, 8, 9, 168);
            var errors = new List<ServiceResult> { null!, null! };

            await sut.TransferMonitoredItemsAsync(
                destinationContext,
                true,
                [firstItem, secondItem],
                errors,
                new MonitoredItemTransferOptions(),
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(firstContext, Is.SameAs(destinationContext));
                Assert.That(secondContext, Is.SameAs(destinationContext));
                Assert.That(firstOptions, Is.Not.Null);
                Assert.That(secondOptions, Is.Not.Null);
                Assert.That(firstOptions!.DeferInitialValues, Is.True);
                Assert.That(secondOptions!.DeferInitialValues, Is.True);
                Assert.That(firstOptions, Is.SameAs(secondOptions));
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(Publish(firstItem), Has.Count.EqualTo(1));
                Assert.That(Publish(secondItem), Has.Count.EqualTo(1));
            });
        }

        private MasterNodeManager CreateMasterNodeManager()
        {
            return DeterministicServerMock.CreateIsolatedMasterNodeManager(
                m_server.CurrentInstance, m_fixture.Config);
        }

        private MasterNodeManager CreateAuditingMasterNodeManager(List<AuditEventState> audits)
        {
            return DeterministicServerMock.CreateIsolatedMasterNodeManager(
                m_server.CurrentInstance,
                m_fixture.Config,
                configure: server =>
                {
                    server.SetupGet(s => s.Auditing).Returns(true);
                    server.Setup(s => s.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                        .Callback((ISystemContext _, AuditEventState e) => audits.Add(e));
                });
        }

        private MonitoredItem CreateDetachedMonitoredItem(
            MonitoringMode monitoringMode = MonitoringMode.Reporting,
            object? managerHandle = null)
        {
            var monitoredItem = new MonitoredItem(
                m_server.CurrentInstance,
                new Mock<IAsyncNodeManager>().Object,
                managerHandle ?? new object(),
                subscriptionId: 1,
                id: 2,
                itemToMonitor: new ReadValueId
                {
                    NodeId = (managerHandle as NodeHandle)?.NodeId ?? new NodeId("Detached", 2),
                    AttributeId = Attributes.Value
                },
                diagnosticsMasks: DiagnosticsMasks.None,
                timestampsToReturn: TimestampsToReturn.Both,
                monitoringMode,
                clientHandle: 3,
                originalFilter: null,
                filterToUse: null,
                range: null,
                samplingInterval: 1000,
                queueSize: 1,
                discardOldest: true,
                sourceSamplingInterval: 1000);
            ((IMonitoredItemGenerationBinding)monitoredItem).ReleaseSource();
            return monitoredItem;
        }

        private MonitoredItem CreateMonitoredItem(
            IAsyncNodeManager nodeManager,
            ISession session,
            uint id,
            uint clientHandle,
            int value)
        {
            var monitoredItem = new MonitoredItem(
                m_server.CurrentInstance,
                nodeManager,
                new object(),
                subscriptionId: 1,
                id: id,
                itemToMonitor: new ReadValueId
                {
                    NodeId = new NodeId($"Transactional{id}", 2),
                    AttributeId = Attributes.Value
                },
                diagnosticsMasks: DiagnosticsMasks.None,
                timestampsToReturn: TimestampsToReturn.Both,
                monitoringMode: MonitoringMode.Reporting,
                clientHandle: clientHandle,
                originalFilter: null,
                filterToUse: null,
                range: null,
                samplingInterval: 1000,
                queueSize: 1,
                discardOldest: true,
                sourceSamplingInterval: 1000);
            var subscription = new Mock<ISubscription>();
            subscription.SetupGet(value => value.Session).Returns(session);
            monitoredItem.SubscriptionCallback = subscription.Object;
            monitoredItem.QueueValue(new DataValue(new Variant(value)), null);
            Assert.That(Publish(monitoredItem), Has.Count.EqualTo(1));
            return monitoredItem;
        }

        private Queue<MonitoredItemNotification> Publish(MonitoredItem item)
        {
            var notifications = new Queue<MonitoredItemNotification>();
            var diagnostics = new Queue<DiagnosticInfo>();
            using var context = new OperationContext(item);
            item.Publish(
                context,
                notifications,
                diagnostics,
                10,
                m_server.CurrentInstance.Telemetry.CreateLogger<MasterNodeManagerDeterministicTests>());
            return notifications;
        }

        private static OperationContext CreateContext()
        {
            var session = new Mock<ISession>();
            session.Setup(s => s.EffectiveIdentity).Returns(new Mock<IUserIdentity>().Object);
            session.Setup(s => s.PreferredLocales).Returns([]);
            session.Setup(s => s.ContinuationPoints).Returns(
                new SessionContinuationPoints(
                    () => NodeId.Null, maxBrowse: 10, maxHistory: 10, store: null));
            return new OperationContext(
                new RequestHeader(), null!, RequestType.Read, RequestLifetime.None, session.Object);
        }

        private static OperationContext CreateContextWithContinuationStore()
        {
            var session = new Mock<ISession>();
            session.Setup(s => s.EffectiveIdentity).Returns(new Mock<IUserIdentity>().Object);
            session.Setup(s => s.PreferredLocales).Returns([]);

            // The real holder, not a stand-in dictionary, so BrowseNext meets the same
            // lookup and eviction rules a live session applies.
            var continuationPoints = new SessionContinuationPoints(
                () => NodeId.Null, maxBrowse: 10, maxHistory: 10, store: null);
            session.Setup(s => s.ContinuationPoints).Returns(continuationPoints);

            return new OperationContext(
                new RequestHeader(), null!, RequestType.Read, RequestLifetime.None, session.Object);
        }

    }
}
