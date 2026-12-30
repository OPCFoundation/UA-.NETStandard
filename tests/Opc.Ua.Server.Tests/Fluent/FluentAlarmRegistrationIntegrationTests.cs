// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CA2000

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Server.Tests.Fluent
{
    /// <summary>
    /// Regression tests for fluent-created alarm nodes and event source wiring.
    /// </summary>
    [TestFixture]
    [Category("Fluent")]
    public class FluentAlarmRegistrationIntegrationTests
    {
        private const string TestNamespaceUri = "http://test.org/UA/FluentAlarmRegistration/";

        [Test]
        public async Task CreateLimitAlarmIsBrowsableFromParentAsync()
        {
            using Harness h = CreateHarness();
            INodeBuilder sourceBuilder = h.Builder.Node(h.Source.NodeId);

            IAlarmBuilder<NonExclusiveLimitAlarmState> alarm = sourceBuilder.CreateLimitAlarm(
                new QualifiedName("OverTempAlarm", h.NamespaceIndex));

            IList<ReferenceDescription> references = await BrowseAsync(h, h.Source.NodeId).ConfigureAwait(false);

            Assert.That(references.Select(reference => reference.BrowseName), Has.Member(alarm.Alarm.BrowseName));
            Assert.That(
                references.Select(reference => ExpandedNodeId.ToNodeId(reference.NodeId, h.Server.Object.NamespaceUris)),
                Has.Member(alarm.Alarm.NodeId));
        }

        /// <summary>
        /// Clients find the alarms of a node by its HasCondition references, which are not hierarchical.
        /// </summary>
        [TestCase(ReferenceTypes.HasCondition, BrowseDirection.Forward, 1)]
        [TestCase(ReferenceTypes.HasCondition, BrowseDirection.Both, 1)]
        [TestCase(ReferenceTypes.HasCondition, BrowseDirection.Inverse, 0)]
        [TestCase(ReferenceTypes.HasCondition, BrowseDirection.Forward, 1, true)]
        [TestCase(ReferenceTypes.NonHierarchicalReferences, BrowseDirection.Forward, 1)]
        [TestCase(ReferenceTypes.HasProperty, BrowseDirection.Forward, 0)]
        public async Task CreateLimitAlarmIsFoundByItsReferenceTypeAsync(
            uint referenceTypeId, BrowseDirection direction, int expected, bool subtype = false)
        {
            using Harness h = CreateHarness();
            NodeId alarmId = h.Builder.Node(h.Source.NodeId)
                .CreateLimitAlarm(new QualifiedName("OverTempAlarm", h.NamespaceIndex))
                .ConfigureAlarm(alarm => alarm.ReferenceTypeId = subtype
                    ? new NodeId("HasMyCondition", h.NamespaceIndex)
                    : ReferenceTypeIds.HasCondition).Alarm.NodeId;

            IList<ReferenceDescription> references = await BrowseAsync(
                h,
                h.Source.NodeId,
                direction,
                subtype ? new NodeId("HasMyCondition", h.NamespaceIndex) : new NodeId(referenceTypeId))
                .ConfigureAwait(false);

            Assert.That(
                references.Count(reference =>
                    ExpandedNodeId.ToNodeId(reference.NodeId, h.Server.Object.NamespaceUris) == alarmId),
                Is.EqualTo(expected));
        }

        [Test]
        public void CreateLimitAlarmIsFindableByNodeId()
        {
            using Harness h = CreateHarness();

            IAlarmBuilder<NonExclusiveLimitAlarmState> alarm = h.Builder.Node(h.Source.NodeId)
                .CreateLimitAlarm(new QualifiedName("OverTempAlarm", h.NamespaceIndex));

            Assert.That(
                h.Manager.FindPredefinedNodePublic<NonExclusiveLimitAlarmState>(alarm.Alarm.NodeId),
                Is.SameAs(alarm.Alarm));
        }

        [Test]
        public async Task CreateAlarmIsBrowsableAndFindableAsync()
        {
            using Harness h = CreateHarness();

            IAlarmBuilder<DiscrepancyAlarmState> alarm = h.Builder.Node(h.Source.NodeId)
                .CreateAlarm(
                    new QualifiedName("ValveDiscrepancy", h.NamespaceIndex),
                    parent => new DiscrepancyAlarmState(parent));

            IList<ReferenceDescription> references = await BrowseAsync(h, h.Source.NodeId).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    references.Select(reference => reference.BrowseName),
                    Has.Member(alarm.Alarm.BrowseName));
                Assert.That(
                    h.Manager.FindPredefinedNodePublic<DiscrepancyAlarmState>(alarm.Alarm.NodeId),
                    Is.SameAs(alarm.Alarm));
                Assert.That(
                    h.Root.EventNotifier & EventNotifiers.SubscribeToEvents,
                    Is.EqualTo(EventNotifiers.SubscribeToEvents));
            });
        }

        [Test]
        public void CreateLimitAlarmPromotesParentAndAncestorsAsEventNotifiers()
        {
            using Harness h = CreateHarness();

            h.Builder.Node(h.Source.NodeId)
                .CreateLimitAlarm(new QualifiedName("OverTempAlarm", h.NamespaceIndex));

            Assert.That(
                h.Source.EventNotifier & EventNotifiers.SubscribeToEvents,
                Is.EqualTo(EventNotifiers.SubscribeToEvents));
            Assert.That(
                h.Root.EventNotifier & EventNotifiers.SubscribeToEvents,
                Is.EqualTo(EventNotifiers.SubscribeToEvents));
        }

        [Test]
        public async Task CreateLimitAlarmAddsHasNotifierPathFromServerToEventSourceAsync()
        {
            using Harness h = CreateHarness();

            h.Builder.Node(h.Source.NodeId)
                .CreateLimitAlarm(new QualifiedName("OverTempAlarm", h.NamespaceIndex));

            Assert.That(
                h.Source.ReferenceExists(ReferenceTypeIds.HasNotifier, true, h.Root.NodeId),
                Is.True);
            Assert.That(
                h.Root.ReferenceExists(ReferenceTypeIds.HasNotifier, false, h.Source.NodeId),
                Is.True);
            Assert.That(
                h.Root.ReferenceExists(ReferenceTypeIds.HasNotifier, true, ObjectIds.Server),
                Is.True);

            // The forward edge is published through the node manager that owns
            // the Server Object, which the server does during startup.
            await h.Manager.PublishRootNotifierReferencesAsync(CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(
                h.ServerObject.ReferenceExists(ReferenceTypeIds.HasNotifier, false, h.Root.NodeId),
                Is.True);
            Assert.That(h.Manager.IsRootNotifier(h.Source.NodeId), Is.False);
            Assert.That(h.Manager.IsRootNotifier(h.Root.NodeId), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SharedAlarmNotifierRegistrationLivesUntilLastReleaseAsync(bool preexisting)
        {
            using Harness h = CreateHarness();
            if (preexisting)
            {
                h.Root.EventNotifier = EventNotifiers.SubscribeToEvents;
                h.Manager.AddRootNotifier(h.Root);
            }
            AlarmEventSourceRegistration first =
                FluentNodeRegistration.RegisterAlarmEventSource(h.Builder, h.Source);
            AlarmEventSourceRegistration second =
                FluentNodeRegistration.RegisterAlarmEventSource(h.Builder, h.Source);
            var firstRelease = new AlarmRelease(
                new ConditionState(null), h.Manager.SystemContext, first, enabledByUs: false);
            var secondRelease = new AlarmRelease(
                new ConditionState(null), h.Manager.SystemContext, second, enabledByUs: false);

            await firstRelease.DisposeAsync().ConfigureAwait(false);

            Assert.That(h.Manager.IsRootNotifier(h.Root.NodeId), Is.True);
            Assert.That(h.Root.EventNotifier & EventNotifiers.SubscribeToEvents, Is.Not.Zero);
            Assert.That(h.Source.EventNotifier & EventNotifiers.SubscribeToEvents, Is.Not.Zero);
            Assert.That(h.Root.ReferenceExists(
                ReferenceTypeIds.HasNotifier, false, h.Source.NodeId), Is.True);

            await secondRelease.DisposeAsync().ConfigureAwait(false);
            await firstRelease.DisposeAsync().ConfigureAwait(false);

            Assert.That(h.Manager.IsRootNotifier(h.Root.NodeId), Is.EqualTo(preexisting));
            Assert.That((h.Root.EventNotifier & EventNotifiers.SubscribeToEvents) != 0, Is.EqualTo(preexisting));
            Assert.That(h.Source.EventNotifier & EventNotifiers.SubscribeToEvents, Is.Zero);
            Assert.That(h.Root.ReferenceExists(
                ReferenceTypeIds.HasNotifier, false, h.Source.NodeId), Is.False);
            Assert.That(h.Source.ReferenceExists(
                ReferenceTypeIds.HasNotifier, true, h.Root.NodeId), Is.False);
        }

        [Test]
        public void ActivatesAlarmReportsActiveAndInactiveTransitions()
        {
            using Harness h = CreateHarness();
            IAlarmBuilder<NonExclusiveLimitAlarmState> alarm = h.Builder.Node(h.Source.NodeId)
                .CreateLimitAlarm(new QualifiedName("OverTempAlarm", h.NamespaceIndex));

            h.Builder.Variable<bool>(h.Flag.NodeId).ActivatesAlarm(alarm);

            h.Flag.Value = true;
            h.Flag.ClearChangeMasks(h.Manager.SystemContext, includeChildren: false);

            Assert.That(alarm.Alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(alarm.Alarm.Retain!.Value, Is.True);

            h.Flag.Value = false;
            h.Flag.ClearChangeMasks(h.Manager.SystemContext, includeChildren: false);

            Assert.That(alarm.Alarm.ActiveState.Id.Value, Is.False);

            // OPC 10000-9: Retain stays set while the Condition is still
            // unacknowledged, even once it is no longer active, so that
            // clients can still see and acknowledge it.
            Assert.That(alarm.Alarm.AckedState!.Id!.Value, Is.False);
            Assert.That(alarm.Alarm.Retain.Value, Is.True);
            h.Server.Verify(
                s => s.ReportEventAsync(
                    It.IsAny<ISystemContext>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        [Test]
        public async Task OtherFluentCreatorsRegisterCreatedNodesAsync()
        {
            using Harness h = CreateHarness();

            INodeBuilder<BaseObjectState> group = h.Builder.Node(h.Source.NodeId)
                .AddObject(new QualifiedName("Group", h.NamespaceIndex));
            IInstanceBuilder<BaseObjectState> instance = h.Builder.Node(h.Source.NodeId)
                .CreateInstance(new QualifiedName("Instance", h.NamespaceIndex), p => new BaseObjectState(p));
            IStateMachineBuilder<ProgramStateMachineState> machine = h.Builder.Node(h.Source.NodeId)
                .CreateProgramStateMachine(new QualifiedName("Program", h.NamespaceIndex));

            Assert.That(h.Manager.PredefinedNodes.ContainsKey(group.Node.NodeId), Is.True);
            Assert.That(h.Manager.PredefinedNodes.ContainsKey(instance.Node.NodeId), Is.True);
            Assert.That(h.Manager.PredefinedNodes.ContainsKey(machine.StateMachine.NodeId), Is.True);
            Assert.That(machine.StateMachine.CurrentState, Is.Not.Null);
            Assert.That(machine.StateMachine.CurrentState!.Id, Is.Not.Null);
            Assert.That(
                machine.StateMachine.CurrentState.NodeId.NamespaceIndex,
                Is.EqualTo(h.NamespaceIndex));
            Assert.That(
                machine.StateMachine.CurrentState.Id!.NodeId.NamespaceIndex,
                Is.EqualTo(h.NamespaceIndex));
            Assert.That(
                h.Manager.PredefinedNodes.ContainsKey(machine.StateMachine.CurrentState.NodeId),
                Is.True);
            Assert.That(
                h.Manager.PredefinedNodes.ContainsKey(machine.StateMachine.CurrentState.Id.NodeId),
                Is.True);
            Assert.That(
                await h.Manager
                    .GetManagerHandlePublicAsync(machine.StateMachine.CurrentState.NodeId)
                    .ConfigureAwait(false),
                Is.Not.Null);
        }

        /// <summary>
        /// Verifies that fluent alarms register distinct descendants and enabling one does not affect another.
        /// </summary>
        [Test]
        public async Task DistinctFluentAlarmsHaveUniqueIndexedDescendantsAndIndependentMethodsAsync()
        {
            using Harness harness = CreateHarness();
            INodeBuilder source = harness.Builder.Node(harness.Source.NodeId);
            NonExclusiveLimitAlarmState first =
                source.CreateLimitAlarm(new QualifiedName("FirstAlarm", harness.NamespaceIndex)).Alarm;
            NonExclusiveLimitAlarmState second =
                source.CreateLimitAlarm(new QualifiedName("SecondAlarm", harness.NamespaceIndex)).Alarm;
            var nodes = new List<BaseInstanceState>();
            CollectAlarmChildren(harness.Builder.Context, first, nodes);
            CollectAlarmChildren(harness.Builder.Context, second, nodes);
            Assert.That(nodes.Select(node => node.NodeId), Is.Unique);
            foreach (BaseInstanceState node in nodes)
            {
                Assert.That(node.NodeId.NamespaceIndex, Is.EqualTo(harness.NamespaceIndex), node.BrowseName.ToString());
                Assert.That(harness.Manager.FindPredefinedNodePublic<NodeState>(node.NodeId), Is.SameAs(node));
            }
            var argumentErrors = new List<ServiceResult>();
            var output = new List<Variant>();
            ServiceResult disabled = await first.Disable!.CallAsync(
                harness.Builder.Context, first.NodeId, [], argumentErrors, output).ConfigureAwait(false);
            Assert.That(disabled.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(first.EnabledState!.Id!.Value, Is.False);
            Assert.That(second.EnabledState!.Id!.Value, Is.True);
            ServiceResult enabled = await first.Enable!.CallAsync(
                harness.Builder.Context, first.NodeId, [], argumentErrors, output).ConfigureAwait(false);
            Assert.That(enabled.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(first.EnabledState.Id.Value, Is.True);
        }

        /// <summary>
        /// Verifies that configured limits are browsable scalar doubles whose node identities survive value updates.
        /// </summary>
        [Test]
        public async Task ConfiguredLimitsAreTypedBrowsableAndRemainStableWhenUpdatedAsync()
        {
            using Harness harness = CreateHarness();
            IAlarmBuilder<NonExclusiveLimitAlarmState> builder = harness.Builder.Node(harness.Source.NodeId)
                .CreateLimitAlarm(new QualifiedName("ConfiguredLimits", harness.NamespaceIndex));
            builder.WithLimits(highHigh: 100, high: 80, low: 20, lowLow: 0);
            NonExclusiveLimitAlarmState alarm = builder.Alarm;
            PropertyState<double>[] limits =
                [alarm.HighHighLimit!, alarm.HighLimit!, alarm.LowLimit!, alarm.LowLowLimit!];
            string[] names = [BrowseNames.HighHighLimit, BrowseNames.HighLimit, BrowseNames.LowLimit, BrowseNames.LowLowLimit];
            double[] values = [100, 80, 20, 0];
            IList<ReferenceDescription> references = await BrowseAsync(harness, alarm.NodeId).ConfigureAwait(false);
            for (int i = 0; i < limits.Length; i++)
            {
                PropertyState<double> property = limits[i];
                Assert.That(property.BrowseName.Name, Is.EqualTo(names[i]));
                Assert.That(property.DataType, Is.EqualTo(DataTypeIds.Double));
                Assert.That(property.ValueRank, Is.EqualTo(ValueRanks.Scalar));
                Assert.That(property.Value, Is.EqualTo(values[i]));
                Assert.That(property.NodeId.NamespaceIndex, Is.EqualTo(harness.NamespaceIndex));
                Assert.That(harness.Manager.FindPredefinedNodePublic<NodeState>(property.NodeId), Is.SameAs(property));
                Assert.That(references.Select(reference => reference.BrowseName.Name), Has.Member(names[i]));
            }
            NodeId highId = alarm.HighLimit!.NodeId;
            int count = harness.Manager.PredefinedNodes.Count;
            builder.WithLimits(high: 88);
            Assert.That(alarm.HighLimit.NodeId, Is.EqualTo(highId));
            Assert.That(alarm.HighLimit, Is.SameAs(limits[1]));
            Assert.That(alarm.HighLimit.Value, Is.EqualTo(88));
            Assert.That(alarm.HighHighLimit!.Value, Is.EqualTo(100));
            Assert.That(harness.Manager.PredefinedNodes, Has.Count.EqualTo(count));
            NonExclusiveLimitAlarmState other = harness.Builder.Node(harness.Source.NodeId)
                .CreateLimitAlarm(new QualifiedName("OtherLimits", harness.NamespaceIndex))
                .WithLimits(high: 50).Alarm;
            Assert.That(other.HighLimit!.NodeId, Is.Not.EqualTo(highId));
            Assert.That(other.HighLimit.Value, Is.EqualTo(50));
            Assert.That(other.LowLimit, Is.Null);
        }

        /// <summary>
        /// Collects every alarm descendant to check registration and node identifier uniqueness.
        /// </summary>
        private static void CollectAlarmChildren(
            ISystemContext context, NodeState parent, List<BaseInstanceState> result)
        {
            var children = new List<BaseInstanceState>();
            parent.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                result.Add(child);
                CollectAlarmChildren(context, child, result);
            }
        }

        private static async Task<IList<ReferenceDescription>> BrowseAsync(
            Harness harness,
            NodeId nodeId,
            BrowseDirection direction = BrowseDirection.Both,
            NodeId referenceTypeId = default)
        {
            NodeHandle handle = (await harness.Manager.GetManagerHandlePublicAsync(nodeId).ConfigureAwait(false))!;
            using var operationContext = new OperationContext(
                new RequestHeader(),
                null,
                RequestType.Browse,
                RequestLifetime.None);
            var continuationPoint = new ContinuationPoint
            {
                NodeToBrowse = handle,
                Manager = harness.Manager,
                View = new ViewDescription(),
                BrowseDirection = direction,
                ReferenceTypeId = referenceTypeId.IsNull ? ReferenceTypeIds.References : referenceTypeId,
                IncludeSubtypes = true,
                ResultMask = BrowseResultMask.All
            };
            var references = new List<ReferenceDescription>();

            ContinuationPoint result = (await harness.Manager.BrowsePublicAsync(
                operationContext,
                continuationPoint,
                references).ConfigureAwait(false))!;

            Assert.That(result, Is.Null);
            return references;
        }

        private static Harness CreateHarness()
        {
            var server = new Mock<IServerInternal>().WithServerDefaults();
            var logger = new Mock<ILogger>();
            var masterNodeManager = new Mock<IMasterNodeManager>();
            var namespaceMetadata = new Mock<INamespaceMetadataService>();
            var telemetry = new Mock<ITelemetryContext>();
            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(TestNamespaceUri);

            var serverObject = new ServerObjectState(null)
            {
                NodeId = ObjectIds.Server,
                BrowseName = QualifiedName.From(BrowseNames.Server),
                DisplayName = LocalizedText.From(BrowseNames.Server),
                EventNotifier = EventNotifiers.SubscribeToEvents
            };

            server.Setup(s => s.NamespaceUris).Returns(namespaceTable);
            server.Setup(s => s.ServerUris).Returns(new StringTable());
            TypeTable typeTree = CreateTypeTree(namespaceTable);
            server.Setup(s => s.TypeTree).Returns(typeTree);
            server.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            server.Setup(s => s.NodeManager).Returns(masterNodeManager.Object);
            server.Setup(s => s.Telemetry).Returns(telemetry.Object);
            server.Setup(s => s.ServerObject).Returns(serverObject);
            server.Setup(s => s.ReportEventAsync(
                    It.IsAny<ISystemContext>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask());
            server.Setup(s => s.NamespaceMetadata)
                .Returns(namespaceMetadata.Object);

            // The forward HasNotifier edge belongs to whichever node manager
            // owns the Server Object, so it is published through the master
            // node manager. Apply it here the way the real owner would, so the
            // publication contract can be asserted.
            masterNodeManager.Setup(m => m.AddReferencesAsync(
                    It.IsAny<NodeId>(),
                    It.IsAny<IList<IReference>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((NodeId sourceId, IList<IReference> references, CancellationToken _) =>
                {
                    if (sourceId == ObjectIds.Server)
                    {
                        foreach (IReference reference in references)
                        {
                            serverObject.AddReference(
                                reference.ReferenceTypeId,
                                reference.IsInverse,
                                reference.TargetId);
                        }
                    }
                    return new ValueTask();
                });

            var serverSystemContext = new ServerSystemContext(server.Object);
            server.Setup(s => s.DefaultSystemContext).Returns(serverSystemContext);

            var configuration = new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration()
            };
            var manager = new FluentAlarmRegistrationTestNodeManager(
                server.Object,
                configuration,
                logger.Object,
                TestNamespaceUri);
            ushort ns = manager.NamespaceIndexes[0];

            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId("Root", ns),
                BrowseName = new QualifiedName("Root", ns),
                DisplayName = new LocalizedText("Root")
            };
            var source = new BaseObjectState(root)
            {
                NodeId = new NodeId("Root_Events", ns),
                BrowseName = new QualifiedName("Events", ns),
                DisplayName = new LocalizedText("Events")
            };
            root.AddChild(source);

            var flag = BaseDataVariableState<bool>.With<VariantBuilder>(source);
            flag.NodeId = new NodeId("Root_Events_Flag", ns);
            flag.BrowseName = new QualifiedName("Flag", ns);
            flag.DisplayName = new LocalizedText("Flag");
            flag.DataType = DataTypeIds.Boolean;
            flag.ValueRank = ValueRanks.Scalar;
            flag.Value = false;
            source.AddChild(flag);

            manager.AddPredefinedNodeSynchronouslyPublic(root);

            var builder = new NodeManagerBuilder(
                manager.SystemContext,
                nodeManager: manager,
                defaultNamespaceIndex: ns,
                rootResolver: q => manager.PredefinedNodes.Values
                    .FirstOrDefault(node => node.BrowseName == q)!,
                nodeIdResolver: id => manager.PredefinedNodes.TryGetValue(id, out NodeState? node) ? node : null!,
                typeIdResolver: _ => []);

            return new Harness(server, serverObject, manager, builder, root, source, flag, ns);
        }

        private static TypeTable CreateTypeTree(NamespaceTable namespaceTable)
        {
            var typeTree = new TypeTable(namespaceTable);
            typeTree.AddSubtype(ReferenceTypeIds.References, NodeId.Null);
            typeTree.AddSubtype(ReferenceTypeIds.HierarchicalReferences, ReferenceTypeIds.References);
            typeTree.AddSubtype(ReferenceTypeIds.HasChild, ReferenceTypeIds.HierarchicalReferences);
            typeTree.AddSubtype(ReferenceTypeIds.Aggregates, ReferenceTypeIds.HasChild);
            typeTree.AddSubtype(ReferenceTypeIds.HasComponent, ReferenceTypeIds.Aggregates);
            typeTree.AddSubtype(ReferenceTypeIds.HasProperty, ReferenceTypeIds.Aggregates);
            typeTree.AddSubtype(ReferenceTypeIds.HasNotifier, ReferenceTypeIds.HierarchicalReferences);
            typeTree.AddSubtype(ReferenceTypeIds.NonHierarchicalReferences, ReferenceTypeIds.References);
            typeTree.AddSubtype(ReferenceTypeIds.HasCondition, ReferenceTypeIds.NonHierarchicalReferences);
            typeTree.AddSubtype(new NodeId("HasMyCondition", 1), ReferenceTypeIds.HasCondition);
            return typeTree;
        }

        private sealed class Harness : System.IDisposable
        {
            public Harness(
                Mock<IServerInternal> server,
                ServerObjectState serverObject,
                FluentAlarmRegistrationTestNodeManager manager,
                NodeManagerBuilder builder,
                BaseObjectState root,
                BaseObjectState source,
                BaseDataVariableState<bool> flag,
                ushort namespaceIndex)
            {
                Server = server;
                ServerObject = serverObject;
                Manager = manager;
                Builder = builder;
                Root = root;
                Source = source;
                Flag = flag;
                NamespaceIndex = namespaceIndex;
            }

            public Mock<IServerInternal> Server { get; }

            public ServerObjectState ServerObject { get; }

            public FluentAlarmRegistrationTestNodeManager Manager { get; }

            public NodeManagerBuilder Builder { get; }

            public BaseObjectState Root { get; }

            public BaseObjectState Source { get; }

            public BaseDataVariableState<bool> Flag { get; }

            public ushort NamespaceIndex { get; }

            public void Dispose()
            {
                Manager.Dispose();
            }
        }

        private sealed class FluentAlarmRegistrationTestNodeManager : AsyncCustomNodeManager
        {
            public FluentAlarmRegistrationTestNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                ILogger logger,
                params string[] namespaceUris)
                : base(server.AsNodeProviderContext(), configuration, logger, namespaceUris)
            {
            }

            public new PredefinedNodeDictionary PredefinedNodes => base.PredefinedNodes;

            public void AddPredefinedNodeSynchronouslyPublic(NodeState node)
            {
                AddressSpace.AddNode(node);
            }

            public TNode FindPredefinedNodePublic<TNode>(NodeId nodeId)
                where TNode : NodeState
            {
                return FindPredefinedNode<TNode>(nodeId)!;
            }

            public ValueTask<NodeHandle?> GetManagerHandlePublicAsync(NodeId nodeId)
            {
                return GetManagerHandleAsync(nodeId);
            }

            public ValueTask<ContinuationPoint?> BrowsePublicAsync(
                OperationContext context,
                ContinuationPoint continuationPoint,
                IList<ReferenceDescription> references)
            {
                return BrowseAsync(context, continuationPoint, references);
            }
        }
    }
}
