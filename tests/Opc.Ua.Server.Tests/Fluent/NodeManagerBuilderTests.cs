// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;

// CA2000: BaseObjectState instances created in MakeObject() are passed to the builder under
// test which owns them for the test fixture lifetime. The collection-expression rewrite from
// IDE0300 makes the analyzer's flow analysis lose the ownership-transfer inference; the
// disposables are still cleaned up correctly when the fixture tears down.
#pragma warning disable CA2000

namespace Opc.Ua.Server.Tests.Fluent
{
    [TestFixture]
    [Category("Fluent")]
    public class NodeManagerBuilderTests
    {
        private const ushort kNs = 2;

        private static SystemContext CreateContext()
        {
            return new SystemContext(telemetry: null!);
        }

        private static (NodeManagerBuilder Builder, BaseObjectState Root, BaseDataVariableState Var,
            MethodState Method) CreateBuilderWithGraph()
        {
            SystemContext ctx = CreateContext();

            var root = new BaseObjectState(parent: null)
            {
                NodeId = new NodeId("Root", kNs),
                BrowseName = new QualifiedName("Root", kNs),
                DisplayName = new LocalizedText("Root")
            };

            var var1 = new BaseDataVariableState(root)
            {
                NodeId = new NodeId("Root.Var1", kNs),
                BrowseName = new QualifiedName("Var1", kNs),
                DisplayName = new LocalizedText("Var1"),
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.Scalar
            };
            root.AddChild(var1);

            var method = new MethodState(root)
            {
                NodeId = new NodeId("Root.M1", kNs),
                BrowseName = new QualifiedName("M1", kNs),
                DisplayName = new LocalizedText("M1")
            };
            root.AddChild(method);

            var roots = new Dictionary<QualifiedName, NodeState> { [root.BrowseName] = root };
            var byId = new Dictionary<NodeId, NodeState>
            {
                [root.NodeId] = root,
                [var1.NodeId] = var1,
                [method.NodeId] = method
            };

            var builder = new NodeManagerBuilder(
                ctx,
                nodeManager: FluentTestNodeManager.Create(kNs),
                defaultNamespaceIndex: kNs,
                rootResolver: q => (roots.TryGetValue(q, out NodeState? n) ? n : null)!,
                nodeIdResolver: id => (byId.TryGetValue(id, out NodeState? n) ? n : null)!,
                typeIdResolver: _ => []);

            return (builder, root, var1, method);
        }

        [Test]
        public void NodeByPathReturnsBuilderForResolvedNode()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            INodeBuilder nb = b.Node("Root/Var1");

            Assert.That(nb.Node, Is.SameAs(v));
            Assert.That(nb.Builder, Is.SameAs(b));
        }

        /// <summary>
        /// Verifies that a method has one call binding: a second <c>OnCall</c> is rejected and
        /// keeps the first.
        /// </summary>
        [Test]
        public void OnCallRejectsASecondHandler()
        {
            (NodeManagerBuilder manager, _, _, MethodState method) = CreateBuilderWithGraph();
            INodeBuilder<MethodState> builder = manager.Node<MethodState>(method.NodeId);
            MethodCallHandler first = (_, call) => new ValueTask<ServiceResult>(
                call.Complete(new MethodInvocationResult(ServiceResult.Good)));

            builder.OnCall(first);
            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => builder.OnCall((_, _) => new ValueTask<ServiceResult>(ServiceResult.Good)));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(method.OnCall, Is.SameAs(first));
        }

        /// <summary>
        /// Verifies that binding a generated method after the builder is sealed is rejected.
        /// </summary>
        [Test]
        public async Task OnCallOnGeneratedMethodAfterSealIsRejectedAsync()
        {
            var method = new AddCommentMethodState(null) { NodeId = new NodeId("Comment", kNs) };
            var manager = new NodeManagerBuilder(
                CreateContext(), Mock.Of<IAsyncNodeManager>(), kNs,
                rootResolver: _ => throw new AssertionException("This test resolves its method directly by NodeId."),
                nodeIdResolver: id => id == method.NodeId
                    ? method
                    : throw new AssertionException("The builder requested an unexpected method NodeId."),
                typeIdResolver: _ => []);
            INodeBuilder<AddCommentMethodState> builder = manager.Node<AddCommentMethodState>(method.NodeId);
            MethodCallHandler handler = s_methodHandler;

            INodeBuilder configured = builder.OnCall(handler);

            Assert.That(configured.Node, Is.SameAs(method));
            Assert.That(((MethodState)method).OnCall, Is.SameAs(handler));

            await manager.SealAsync().ConfigureAwait(false);
            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => configured.OnCall(handler));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(((MethodState)method).OnCall, Is.SameAs(handler));
        }

        [Test]
        public void NodeByPathTypedReturnsTypedBuilder()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            INodeBuilder<BaseDataVariableState> nb = b.Node<BaseDataVariableState>("Root/Var1");

            Assert.That(nb.Node, Is.SameAs(v));
        }

        [Test]
        public void NodeByPathTypedThrowsBadTypeMismatch()
        {
            (NodeManagerBuilder b, _, _, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node<MethodState>("Root/Var1"));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void NodeByNodeIdResolves()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            INodeBuilder nb = b.Node(new NodeId("Root.Var1", kNs));

            Assert.That(nb.Node, Is.SameAs(v));
        }

        [Test]
        public void NodeByNodeIdTypedThrowsBadTypeMismatch()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node<MethodState>(v.NodeId));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void NodeByNullNodeIdThrowsBadNodeIdInvalid()
        {
            (NodeManagerBuilder b, _, _, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(NodeId.Null));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public void NodeByUnknownNodeIdThrowsBadNodeIdUnknown()
        {
            (NodeManagerBuilder b, _, _, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(new NodeId("Missing", kNs)));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task NodeAfterSealThrowsBadInvalidStateAsync()
        {
            (NodeManagerBuilder b, _, _, _) = CreateBuilderWithGraph();
            await b.SealAsync();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node("Root/Var1"));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadInvalidState));
        }

        [Test]
        public void AsCastSucceedsForCompatibleType()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            INodeBuilder<BaseDataVariableState> typed = b.Node("Root/Var1")
                .As<BaseDataVariableState>();

            Assert.That(typed.Node, Is.SameAs(v));
        }

        [Test]
        public void AsCastThrowsBadTypeMismatchForIncompatibleType()
        {
            (NodeManagerBuilder b, _, _, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node("Root/Var1").As<MethodState>());
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void OnReadHandlerInstallsCallbackSource()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            static ServiceResult handler(ISystemContext c, NodeState n, ref Variant val)
            {
                val = new Variant(7);
                return ServiceResult.Good;
            }
            b.Node("Root/Var1").OnRead(handler);

            CallbackValueSource source = AssertCallbackSource(v);
            Assert.That(source.Read, Is.Not.Null);
            Assert.That(source.Write, Is.Null);
            // A simple read keeps the stored status code, so make it Good.
            v.StatusCode = StatusCodes.Good;
            Variant value = default;
            DateTimeUtc timestamp = DateTimeUtc.MinValue;
            ServiceResult result = v.ReadAttribute(CreateContext(), Attributes.Value, ref value, ref timestamp);
            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToLongString());
            Assert.That(value, Is.EqualTo(new Variant(7)));
        }

        [Test]
        public void OnReadCallbackInstallsCallbackSource()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            static ValueTask<ValueReadResult> handler(
                NodeCallbackContext c,
                BaseVariableState n,
                ValueReadRequest request) =>
                new(new ValueReadResult(new Variant(1)));
            b.Node("Root/Var1").OnRead(handler);

            CallbackValueSource source = AssertCallbackSource(v);
            Assert.That(source.Read, Is.SameAs((ValueReadCallback)handler));
            Assert.That(source.Write, Is.Null);
        }

        [Test]
        public void OnReadAndOnWriteCombineIntoOneSource()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            static ValueTask<ValueReadResult> read(
                NodeCallbackContext c,
                BaseVariableState n,
                ValueReadRequest request) =>
                new(new ValueReadResult(new Variant(1)));
            static ValueTask<AttributeWriteResult> write(
                NodeCallbackContext c,
                BaseVariableState n,
                ValueWriteRequest request) =>
                new(new AttributeWriteResult(ServiceResult.Good));

            b.Node("Root/Var1").OnWrite(write);
            b.Node("Root/Var1").OnRead(read);

            CallbackValueSource source = AssertCallbackSource(v);
            Assert.That(source.Read, Is.SameAs((ValueReadCallback)read));
            Assert.That(source.Write, Is.SameAs((ValueWriteCallback)write));
        }

        [Test]
        public void OnWriteHandlerStoresTheChangedValue()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            v.AccessLevel = AccessLevels.CurrentReadOrWrite;
            v.UserAccessLevel = AccessLevels.CurrentReadOrWrite;

            static ServiceResult handler(ISystemContext c, NodeState n, ref Variant value)
            {
                value = new Variant(value.GetInt32() * 2);
                return ServiceResult.Good;
            }
            b.Node("Root/Var1").OnWrite(handler);

            // The value type check needs a type table.
            var namespaces = new NamespaceTable();
            var context = new SystemContext(telemetry: null!)
            {
                NamespaceUris = namespaces,
                TypeTable = new TypeTable(namespaces)
            };
            ServiceResult result = v.WriteAttribute(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(21)));

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToLongString());
            Assert.That(v.Value, Is.EqualTo(new Variant(42)));
            CallbackValueSource source = AssertCallbackSource(v);
            Assert.That(source.Read, Is.Null);
        }

        [Test]
        public void WithValueSourceOnOccupiedVariableThrowsBadConfigurationError()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            static ServiceResult noop(ISystemContext c, NodeState n, ref Variant value) =>
                ServiceResult.Good;

            INodeBuilder nb = b.Node("Root/Var1").OnRead(noop);
            VariableValueSource installed = v.ValueSource;

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => nb.WithValueSource(VariableValueSource.Callback(
                    static (NodeCallbackContext c, BaseVariableState n, ref Variant value) => ServiceResult.Good)));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadConfigurationError));
            Assert.That(v.ValueSource, Is.SameAs(installed));
        }

        [Test]
        public void OnReadAfterWithValueSourceThrowsBadConfigurationError()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            static ServiceResult noop(ISystemContext c, NodeState n, ref Variant value) =>
                ServiceResult.Good;
            CallbackValueSource source = VariableValueSource.Callback(
                null, static (NodeCallbackContext c, BaseVariableState n, ref Variant value) => ServiceResult.Good);

            INodeBuilder nb = b.Node("Root/Var1").WithValueSource(source);

            Assert.That(v.ValueSource, Is.SameAs(source));
            ServiceResultException ex = Assert.Throws<ServiceResultException>(() => nb.OnWrite(noop));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadConfigurationError));
            Assert.That(v.ValueSource, Is.SameAs(source));
        }

        [Test]
        public void OnReadOnNonVariableThrowsBadInvalidArgument()
        {
            (NodeManagerBuilder b, _, _, MethodState m) = CreateBuilderWithGraph();

            static ServiceResult noop(ISystemContext c, NodeState n, ref Variant v) =>
                ServiceResult.Good;

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(m.NodeId).OnRead(noop));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadInvalidArgument));
        }

        [Test]
        public void OnSimpleReadCalledTwiceThrowsBadConfigurationError()
        {
            (NodeManagerBuilder b, _, _, _) = CreateBuilderWithGraph();
            static ServiceResult noop(ISystemContext c, NodeState n, ref Variant v) =>
                ServiceResult.Good;

            INodeBuilder nb = b.Node("Root/Var1").OnRead(noop);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => nb.OnRead(noop));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadConfigurationError));
        }

        [Test]
        public void OnCallAssignsHandlerToMethod()
        {
            (NodeManagerBuilder b, _, _, MethodState m) = CreateBuilderWithGraph();

            static ValueTask<ServiceResult> handler(NodeCallbackContext c, MethodCall call) =>
                new(ServiceResult.Good);
            b.Node(m.NodeId).OnCall(handler);

            Assert.That(m.OnCall, Is.SameAs((MethodCallHandler)handler));
        }

        [Test]
        public void OnCallOnNonMethodThrowsBadInvalidArgument()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(v.NodeId).OnCall((c, call) => new ValueTask<ServiceResult>(ServiceResult.Good)));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadInvalidArgument));
        }

        private static CallbackValueSource AssertCallbackSource(BaseVariableState variable)
        {
            Assert.That(variable.ValueSource, Is.InstanceOf<CallbackValueSource>());
            return (CallbackValueSource)variable.ValueSource;
        }

        [Test]
        public void OnEventThrowsWhenSlotAlreadyAssigned()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            // Simulate prior wiring (e.g. by a node manager for root notifiers).
            root.OnReportEvent = (c, n, e) => { };

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node("Root").OnEvent((c, n, e) => { }));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadConfigurationError));
        }

        [Test]
        public void OnEventAssignsHandlerWhenSlotEmpty()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            b.Node("Root").OnEvent((c, n, e) => { });

            Assert.That(root.OnReportEvent, Is.Not.Null);
        }

        [Test]
        public void OnConditionRefreshWiresToNodeStateSlot()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            b.Node("Root").OnConditionRefresh((c, n, evts) => { });

            Assert.That(root.OnConditionRefresh, Is.Not.Null);
        }

        [Test]
        public void OnConditionRefreshThrowsWhenSlotAlreadyAssigned()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();
            root.OnConditionRefresh = (c, n, evts) => { };

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node("Root").OnConditionRefresh((c, n, evts) => { }));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadConfigurationError));
        }

        [Test]
        public void DispatcherTryHandleHistoryReadReturnsFalseWhenNoHandler()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            bool handled = b.Dispatcher.TryHandleHistoryRead(
                CreateContext(),
                root,
                details: null!,
                TimestampsToReturn.Both,
                releaseContinuationPoints: false,
                nodeToRead: null!,
                result: null!,
                out ServiceResult status);

            Assert.That(handled, Is.False);
            Assert.That(StatusCode.IsGood(status.StatusCode), Is.True);
        }

        [Test]
        public void DispatcherTryHandleHistoryReadInvokesRegisteredHandler()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            int calls = 0;
            b.Node(v.NodeId).OnHistoryRead((c, n, d, t, r, ntr, res) =>
            {
                calls++;
                return new ServiceResult(StatusCodes.GoodCompletesAsynchronously);
            });

            bool handled = b.Dispatcher.TryHandleHistoryRead(
                CreateContext(),
                v,
                details: null!,
                TimestampsToReturn.Both,
                releaseContinuationPoints: false,
                nodeToRead: null!,
                result: null!,
                out ServiceResult status);

            Assert.That(handled, Is.True);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(status.StatusCode.Code, Is.EqualTo(StatusCodes.GoodCompletesAsynchronously));
        }

        [Test]
        public void OnHistoryReadCalledTwiceThrowsBadConfigurationError()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            b.Node(v.NodeId).OnHistoryRead((c, n, d, t, r, ntr, res) => ServiceResult.Good);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(v.NodeId).OnHistoryRead((c, n, d, t, r, ntr, res) => ServiceResult.Good));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadConfigurationError));
        }

        [Test]
        public void DispatcherTryHandleHistoryUpdateReturnsFalseWhenNoHandler()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            bool handled = b.Dispatcher.TryHandleHistoryUpdate(
                CreateContext(),
                root,
                nodeToUpdate: null!,
                result: null!,
                out ServiceResult _);

            Assert.That(handled, Is.False);
        }

        [Test]
        public void DispatcherTryHandleHistoryUpdateInvokesRegisteredHandler()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            int calls = 0;
            b.Node(v.NodeId).OnHistoryUpdate((c, n, ntu, res) =>
            {
                calls++;
                return ServiceResult.Good;
            });

            bool handled = b.Dispatcher.TryHandleHistoryUpdate(
                CreateContext(),
                v,
                nodeToUpdate: null!,
                result: null!,
                out ServiceResult _);

            Assert.That(handled, Is.True);
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void DispatcherNotifyNodeAddedInvokesRegisteredHandler()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            int calls = 0;
            b.Node(v.NodeId).OnNodeAdded((c, n) => calls++);

            b.Dispatcher.NotifyNodeAdded(CreateContext(), v);

            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void DispatcherNotifyNodeAddedNoOpWhenNoHandler()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            Assert.DoesNotThrow(() => b.Dispatcher.NotifyNodeAdded(CreateContext(), root));
        }

        [Test]
        public void DispatcherNotifyNodeRemovedInvokesRegisteredHandler()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            int calls = 0;
            b.Node(v.NodeId).OnNodeRemoved((c, n) => calls++);

            b.Dispatcher.NotifyNodeRemoved(CreateContext(), v);

            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void DispatcherNotifyMonitoredItemCreatedInvokesRegisteredHandler()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            int calls = 0;
            b.Node(v.NodeId).OnMonitoredItemCreated((c, n, item) => calls++);

            b.Dispatcher.NotifyMonitoredItemCreated(
                CreateContext(),
                v,
                Mock.Of<ISampledDataChangeMonitoredItem>());

            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void AllowMultipleEventConsumersWithNonAsyncCustomManagerThrows()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(root.NodeId).AllowMultipleEventConsumers());

            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadConfigurationError));
        }

        [Test]
        public void OnNodeAddedTwiceThrowsBadConfigurationError()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();
            b.Node(v.NodeId).OnNodeAdded((c, n) => { });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(v.NodeId).OnNodeAdded((c, n) => { }));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadConfigurationError));
        }

        [Test]
        public void OnSimpleReadWithNullHandlerThrowsArgumentNullException()
        {
            (NodeManagerBuilder b, _, _, _) = CreateBuilderWithGraph();

            Assert.Throws<ArgumentNullException>(
                () => b.Node("Root/Var1").OnRead((NodeValueSimpleEventHandler)null!));
        }

        [Test]
        public void OnNodeAddedWithNullHandlerThrowsArgumentNullException()
        {
            (NodeManagerBuilder b, _, _, _) = CreateBuilderWithGraph();

            Assert.Throws<ArgumentNullException>(
                () => b.Node("Root/Var1").OnNodeAdded(null!));
        }

        private static NodeManagerBuilder CreateBuilderWithTypeIndex(
            Dictionary<NodeId, IReadOnlyList<NodeState>> byType)
        {
            return new NodeManagerBuilder(
                CreateContext(),
                FluentTestNodeManager.Create(kNs),
                kNs,
                _ => null!,
                _ => null!,
                id => byType.TryGetValue(id, out IReadOnlyList<NodeState>? list)
                    ? list
                    : []);
        }

        private static BaseObjectState MakeObject(string name, NodeId typeDefId)
        {
            return new BaseObjectState(parent: null)
            {
                NodeId = new NodeId(name, kNs),
                BrowseName = new QualifiedName(name, kNs),
                TypeDefinitionId = typeDefId
            };
        }

        private static NodeManagerBuilder CreateBuilderWithDataTypeIndex(
            Dictionary<NodeId, ArrayOf<NodeState>> byDataType)
        {
            return new NodeManagerBuilder(
                CreateContext(),
                FluentTestNodeManager.Create(kNs),
                kNs,
                _ => null!,
                _ => null!,
                _ => [],
                dataTypeId => byDataType.TryGetValue(dataTypeId, out ArrayOf<NodeState> list)
                    ? list
                    : []);
        }

        private static BaseDataVariableState MakeVariable(string name, NodeId dataTypeId)
        {
            return new BaseDataVariableState(parent: null)
            {
                NodeId = new NodeId(name, kNs),
                BrowseName = new QualifiedName(name, kNs),
                DataType = dataTypeId,
                ValueRank = ValueRanks.Scalar
            };
        }

        [Test]
        public void NodeFromTypeIdResolvesSingleton()
        {
            NodeId typeId = ObjectTypeIds.ServerCapabilitiesType;
            BaseObjectState only = MakeObject("Caps", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [only] });

            INodeBuilder nb = b.NodeFromTypeId(typeId);

            Assert.That(nb.Node, Is.SameAs(only));
        }

        [Test]
        public void NodeFromTypeIdNullThrowsBadNodeIdInvalid()
        {
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                []);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.NodeFromTypeId(NodeId.Null));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public void NodeFromTypeIdUnknownThrowsBadNodeIdUnknown()
        {
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                []);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.NodeFromTypeId(ObjectTypeIds.BaseObjectType));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void NodeFromTypeIdAmbiguousThrowsBadBrowseNameDuplicated()
        {
            NodeId typeId = ObjectTypeIds.BaseObjectType;
            BaseObjectState a = MakeObject("Boiler1", typeId);
            BaseObjectState bn = MakeObject("Boiler2", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [a, bn] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.NodeFromTypeId(typeId));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadBrowseNameDuplicated));
        }

        [Test]
        public void NodeFromTypeIdWithBrowseNameDisambiguates()
        {
            NodeId typeId = ObjectTypeIds.BaseObjectType;
            BaseObjectState a = MakeObject("Boiler1", typeId);
            BaseObjectState bn = MakeObject("Boiler2", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [a, bn] });

            INodeBuilder nb = b.NodeFromTypeId(typeId, new QualifiedName("Boiler2", kNs));

            Assert.That(nb.Node, Is.SameAs(bn));
        }

        [Test]
        public void NodeFromTypeIdWithBrowseNameMissThrowsBadNodeIdUnknown()
        {
            NodeId typeId = ObjectTypeIds.BaseObjectType;
            BaseObjectState a = MakeObject("Boiler1", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [a] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.NodeFromTypeId(typeId, new QualifiedName("Nope", kNs)));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void NodeFromTypeIdTypedReturnsTypedBuilder()
        {
            NodeId typeId = ObjectTypeIds.ServerCapabilitiesType;
            BaseObjectState only = MakeObject("Caps", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [only] });

            INodeBuilder<BaseObjectState> nb = b.NodeFromTypeId<BaseObjectState>(typeId);

            Assert.That(nb.Node, Is.SameAs(only));
        }

        [Test]
        public void NodeFromTypeIdTypedThrowsBadTypeMismatch()
        {
            NodeId typeId = ObjectTypeIds.ServerCapabilitiesType;
            BaseObjectState only = MakeObject("Caps", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [only] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.NodeFromTypeId<MethodState>(typeId));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void NodeFromTypeIdTypedWithBrowseNameThrowsBadTypeMismatch()
        {
            NodeId typeId = ObjectTypeIds.BaseObjectType;
            BaseObjectState only = MakeObject("Caps", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [only] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.NodeFromTypeId<MethodState>(typeId, only.BrowseName));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void NodeFromTypeIdWithDuplicateBrowseNameThrowsBadBrowseNameDuplicated()
        {
            NodeId typeId = ObjectTypeIds.BaseObjectType;
            BaseObjectState first = MakeObject("Duplicate", typeId);
            BaseObjectState second = MakeObject("Duplicate", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [first, second] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.NodeFromTypeId(typeId, first.BrowseName));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadBrowseNameDuplicated));
        }

        [Test]
        public void ChildResolvesByBrowseName()
        {
            (NodeManagerBuilder b, BaseObjectState root, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            INodeBuilder rb = b.Node(root.NodeId);
            INodeBuilder cb = rb.Child(v.BrowseName);

            Assert.That(cb.Node, Is.SameAs(v));
            Assert.That(cb.Builder, Is.SameAs(b));
        }

        [Test]
        public void ChildTypedReturnsTypedBuilder()
        {
            (NodeManagerBuilder b, BaseObjectState root, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            INodeBuilder<BaseDataVariableState> cb =
                b.Node(root.NodeId).Child<BaseDataVariableState>(v.BrowseName);

            Assert.That(cb.Node, Is.SameAs(v));
        }

        [Test]
        public void ChildTypedThrowsBadTypeMismatchForWrongType()
        {
            (NodeManagerBuilder b, BaseObjectState root, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(root.NodeId).Child<MethodState>(v.BrowseName));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void ChildThrowsBadNodeIdUnknownForMissingBrowseName()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(root.NodeId).Child(new QualifiedName("Missing", kNs)));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void ChildThrowsBadBrowseNameInvalidForNullBrowseName()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, _) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(root.NodeId).Child(QualifiedName.Null));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadBrowseNameInvalid));
        }

        [Test]
        public void VariableByBrowseNameReturnsTypedVariableBuilder()
        {
            (NodeManagerBuilder b, BaseObjectState root, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            IVariableBuilder<int> vb = b.Node(root.NodeId).Variable<int>(v.BrowseName);

            Assert.That(vb.Node, Is.SameAs(v));
        }

        [Test]
        public void VariableByPathAndNodeIdReturnTypedVariableBuilder()
        {
            (NodeManagerBuilder b, _, BaseDataVariableState v, _) = CreateBuilderWithGraph();

            IVariableBuilder<int> byPath = b.Variable<int>("Root/Var1");
            IVariableBuilder<int> byNodeId = b.Variable<int>(v.NodeId);

            Assert.That(byPath.Node, Is.SameAs(v));
            Assert.That(byNodeId.Node, Is.SameAs(v));
        }

        [Test]
        public void VariableFromTypeIdResolvesVariableAndBrowseName()
        {
            NodeId typeId = VariableTypeIds.BaseDataVariableType;
            var variable = new BaseDataVariableState(parent: null)
            {
                NodeId = new NodeId("ByType", kNs),
                BrowseName = new QualifiedName("ByType", kNs),
                TypeDefinitionId = typeId,
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.Scalar
            };
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [variable] });

            IVariableBuilder<int> byType = b.VariableFromTypeId<int>(typeId);
            IVariableBuilder<int> byName = b.VariableFromTypeId<int>(typeId, variable.BrowseName);

            Assert.That(byType.Node, Is.SameAs(variable));
            Assert.That(byName.Node, Is.SameAs(variable));
        }

        [Test]
        public void VariableFromTypeIdThrowsBadTypeMismatchForObject()
        {
            NodeId typeId = ObjectTypeIds.BaseObjectType;
            BaseObjectState only = MakeObject("Object", typeId);
            NodeManagerBuilder b = CreateBuilderWithTypeIndex(
                new Dictionary<NodeId, IReadOnlyList<NodeState>> { [typeId] = [only] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.VariableFromTypeId<int>(typeId));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void VariableByBrowseNameThrowsBadTypeMismatchOnNonVariable()
        {
            (NodeManagerBuilder b, BaseObjectState root, _, MethodState m) = CreateBuilderWithGraph();

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.Node(root.NodeId).Variable<int>(m.BrowseName));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        [Test]
        public void VariableFromDataTypeIdResolvesUniqueVariable()
        {
            NodeId dataTypeId = DataTypeIds.Int32;
            BaseDataVariableState only = MakeVariable("ByDataType", dataTypeId);
            NodeManagerBuilder b = CreateBuilderWithDataTypeIndex(
                new Dictionary<NodeId, ArrayOf<NodeState>> { [dataTypeId] = [only] });

            IVariableBuilder<int> byDataType = b.VariableFromDataTypeId<int>(dataTypeId);

            Assert.That(byDataType.Node, Is.SameAs(only));
        }

        [Test]
        public void VariableFromDataTypeIdNullThrowsBadNodeIdInvalid()
        {
            NodeManagerBuilder b = CreateBuilderWithDataTypeIndex([]);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.VariableFromDataTypeId<int>(NodeId.Null));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdInvalid));
        }

        [Test]
        public void VariableFromDataTypeIdMissingThrowsBadNodeIdUnknown()
        {
            NodeManagerBuilder b = CreateBuilderWithDataTypeIndex([]);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.VariableFromDataTypeId<int>(DataTypeIds.Int32));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void VariableFromDataTypeIdAmbiguousThrowsBadBrowseNameDuplicated()
        {
            NodeId dataTypeId = DataTypeIds.Int32;
            BaseDataVariableState a = MakeVariable("Temp1", dataTypeId);
            BaseDataVariableState bn = MakeVariable("Temp2", dataTypeId);
            NodeManagerBuilder b = CreateBuilderWithDataTypeIndex(
                new Dictionary<NodeId, ArrayOf<NodeState>> { [dataTypeId] = [a, bn] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.VariableFromDataTypeId<int>(dataTypeId));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadBrowseNameDuplicated));
        }

        [Test]
        public void VariableFromDataTypeIdWithBrowseNameDisambiguates()
        {
            NodeId dataTypeId = DataTypeIds.Int32;
            BaseDataVariableState a = MakeVariable("Temp1", dataTypeId);
            BaseDataVariableState bn = MakeVariable("Temp2", dataTypeId);
            NodeManagerBuilder b = CreateBuilderWithDataTypeIndex(
                new Dictionary<NodeId, ArrayOf<NodeState>> { [dataTypeId] = [a, bn] });

            IVariableBuilder<int> byName = b.VariableFromDataTypeId<int>(dataTypeId, bn.BrowseName);

            Assert.That(byName.Node, Is.SameAs(bn));
        }

        [Test]
        public void VariableFromDataTypeIdWithBrowseNameMissThrowsBadNodeIdUnknown()
        {
            NodeId dataTypeId = DataTypeIds.Int32;
            BaseDataVariableState a = MakeVariable("Temp1", dataTypeId);
            NodeManagerBuilder b = CreateBuilderWithDataTypeIndex(
                new Dictionary<NodeId, ArrayOf<NodeState>> { [dataTypeId] = [a] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.VariableFromDataTypeId<int>(dataTypeId, new QualifiedName("Nope", kNs)));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public void VariableFromDataTypeIdWithDuplicateBrowseNameThrowsBadBrowseNameDuplicated()
        {
            NodeId dataTypeId = DataTypeIds.Int32;
            BaseDataVariableState first = MakeVariable("Duplicate", dataTypeId);
            BaseDataVariableState second = MakeVariable("Duplicate", dataTypeId);
            NodeManagerBuilder b = CreateBuilderWithDataTypeIndex(
                new Dictionary<NodeId, ArrayOf<NodeState>> { [dataTypeId] = [first, second] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.VariableFromDataTypeId<int>(dataTypeId, first.BrowseName));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadBrowseNameDuplicated));
        }

        /// <summary>
        /// Mirrors <see cref="VariableFromTypeIdThrowsBadTypeMismatchForObject"/>:
        /// the DataType resolver contract only guarantees the candidates it is
        /// handed are <see cref="BaseVariableState"/> instances at the
        /// production resolver level; if a custom resolver (as injected here)
        /// returns a non-variable node, <see cref="NodeManagerBuilder.VariableFromDataTypeId{TValue}(NodeId)"/>
        /// must still surface a clear <see cref="StatusCodes.BadTypeMismatch"/>
        /// rather than an unhandled cast failure.
        /// </summary>
        [Test]
        public void VariableFromDataTypeIdThrowsBadTypeMismatchForNonVariable()
        {
            NodeId dataTypeId = DataTypeIds.Int32;
            BaseObjectState only = MakeObject("NotAVariable", ObjectTypeIds.BaseObjectType);
            NodeManagerBuilder b = CreateBuilderWithDataTypeIndex(
                new Dictionary<NodeId, ArrayOf<NodeState>> { [dataTypeId] = [only] });

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => b.VariableFromDataTypeId<int>(dataTypeId));
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadTypeMismatch));
        }

        /// <summary>The method handler used to check registration identity.</summary>
        private static readonly MethodCallHandler s_methodHandler =
            static (_, call) => new ValueTask<ServiceResult>(
                call.Complete(new MethodInvocationResult(ServiceResult.Good)));
    }
}
