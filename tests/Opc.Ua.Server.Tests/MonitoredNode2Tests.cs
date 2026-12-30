// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Server.Tests.NodeManager;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests for the MonitoredNode2 class, particularly the event-driven
    /// RolePermissions validation caching behaviour.
    /// </summary>
    [TestFixture]
    [Category("MonitoredNode")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable] // Permission-cache assertions and one-shot gates require a stable RolePermissionsVersion.
    public class MonitoredNode2Tests
    {
        /// <summary>
        /// A native sample carries its admission explicitly and cannot deliver into a replacement binding.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, false, true)]
        public async Task NativeSampleKeepsItsAdmissionWithoutAmbientSourceAsync(
            bool retire,
            bool rebind,
            bool dispose)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var manager = new Mock<IAsyncNodeManager>();
                manager.Setup(value => value.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<NodeId>(), It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [manager.Object]);

                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool ambientDuringRead = false;
                var node = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId(1, 1),
                    DataType = DataTypeIds.Int32,
                    Value = 0,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    ValueSource = new CallbackValueSource(async (callbackContext, _, _) =>
                    {
                        CancellationToken ct = callbackContext.CancellationToken;
                        ambientDuringRead = DeterministicServerMock.HasImplicitEventSource(server.Object, manager.Object);
                        entered.TrySetResult(true);
                        await release.Task.WaitAsync(ct).ConfigureAwait(false);
                        return new ValueReadResult(
                            new Variant(555), StatusCodes.Good, DateTimeUtc.Now);
                    }
                )};
                using var item = new DataChangeMonitoredItem(
                    server.Object,
                    manager.Object,
                    new NodeHandle { NodeId = node.NodeId, Node = node },
                    1,
                    2,
                    new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value },
                    DiagnosticsMasks.All,
                    TimestampsToReturn.Both,
                    MonitoringMode.Reporting,
                    3,
                    null,
                    new MonitoringFilter(),
                    null,
                    0,
                    10,
                    true,
                    0);
                await using var monitored = new MonitoredNode2(manager.Object, server.Object, node);
                monitored.Add((ISampledDataChangeMonitoredItem)item);
                Task sample = dispose
                    ? monitored.OnMonitoredNodeChangedAsync(
                        server.Object.DefaultSystemContext, node, NodeStateChangeMasks.Value).AsTask()
                    : monitored.QueueValueAsync(server.Object.DefaultSystemContext, node, item).AsTask();
                try
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    Assert.That(sample.IsCompleted, Is.False);
                    NodeManagerGeneration generation =
                        NodeManagerGenerationRegistry.Of(server.Object).GetOrCreate(manager.Object);
                    if (retire)
                    {
                        generation.Gate.Retire();
                    }
                    if (rebind)
                    {
                        NodeManagerGeneration replacement = generation.Registry!.CreateReplacement(
                            generation, new Mock<IAsyncNodeManager>().Object);
                        ((IMonitoredItemGenerationBinding)item).BindSource(replacement.NodeManager, new NodeHandle());
                    }
                    if (dispose)
                    {
                        monitored.Dispose();
                    }
                }
                finally
                {
                    release.TrySetResult(true);
                    await sample.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
                }

                using var context = new OperationContext(item);
                var notifications = new Queue<MonitoredItemNotification>();
                var diagnostics = new Queue<DiagnosticInfo>();
                item.Publish(
                    context, notifications, diagnostics, 10, server.Object.Telemetry.CreateLogger<MonitoredItem>());
                Assert.Multiple(() =>
                {
                    Assert.That(ambientDuringRead, Is.False, "A native read must not install an ambient source.");
                    Assert.That(notifications, Has.Count.EqualTo(rebind ? 0 : 1));
                });
                if (!rebind)
                {
                    Assert.That(notifications.Peek().Value.WrappedValue, Is.EqualTo(new Variant(555)));
                }
            }
        }

        /// <summary>
        /// Verifies that an admitted value is queued by the item.
        /// </summary>
        [Test]
        public void QueueValueIfCurrentQueuesAdmittedValue()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var manager = new Mock<IAsyncNodeManager>();
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [manager.Object]);
                using var item = CreateValueMonitoredItem(
                    server.Object,
                    manager.Object,
                    new NodeHandle { NodeId = new NodeId(1, 1) });
                using var context = new OperationContext(item);
                var value = new DataValue(new Variant(555));

                item.QueueValueIfCurrent(context, value, error: null);

                Assert.That(item.ItemsInQueue, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// A slow consumer applies asynchronous backpressure before retaining thousands of large snapshots.
        /// </summary>
        [Test]
        public async Task LargeStateNotificationsBackpressureWithoutDroppingEnqueueTimeValuesAsync()
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var manager = new Mock<IAsyncNodeManager>();
            manager.Setup(value => value.ValidateRolePermissionsAsync(
                It.IsAny<OperationContext>(), It.IsAny<NodeId>(), PermissionType.Read,
                It.IsAny<CancellationToken>()))
                .Returns(async (OperationContext _, NodeId _, PermissionType _, CancellationToken ct) =>
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                    return ServiceResult.Good;
                });
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var node = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId(1, 1),
                    DataType = DataTypeIds.ByteString,
                    Value = new ByteString(new byte[256 * 1024]),
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead
                };
                Mock<ISampledDataChangeMonitoredItem> item = CreateDataChangeMonitoredItemMock(1, Attributes.Value);
                var monitored = new MonitoredNode2(manager.Object, server.Object, node);
                monitored.Add(item.Object);
                var pending = new List<Task>();
                try
                {
                    await monitored.OnMonitoredNodeChangedAsync(
                        server.Object.DefaultSystemContext, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    for (int index = 1; index <= 32; index++)
                    {
                        byte[] payload = new byte[256 * 1024];
                        payload[0] = checked((byte)index);
                        node.Value = new ByteString(payload);
                        pending.Add(monitored.OnMonitoredNodeChangedAsync(
                            server.Object.DefaultSystemContext, node, NodeStateChangeMasks.Value).AsTask());
                    }
                    Assert.That(pending.Count(static task => task.Status == TaskStatus.RanToCompletion),
                        Is.LessThanOrEqualTo(2),
                        "A slow consumer must backpressure the next update, not retain a stale-state backlog.");
                }
                finally
                {
                    release.TrySetResult(true);
                    await Task.WhenAll(pending).ConfigureAwait(false);
                    await monitored.DisposeAsync().ConfigureAwait(false);
                }
                var delivered = new List<int>();
                foreach (var invocation in item.Invocations.Where(static value => value.Method.Name == "QueueValue"))
                {
                    Assert.That(invocation.Arguments[0], Is.TypeOf<DataValue>());
                    if (invocation.Arguments[0] is DataValue value &&
                        value.WrappedValue.TryGetValue(out ByteString bytes))
                    {
                        Assert.That(bytes.Length, Is.EqualTo(256 * 1024));
                        delivered.Add(bytes[0]);
                    }
                }
                Assert.That(delivered, Is.EqualTo(Enumerable.Range(0, 33)),
                    "Backpressure must preserve every enqueue-time payload and its ordering.");
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DisposedMonitoredNodeReleasesPermissionNotificationsAndNodeCallbacks(bool eventOnly)
        {
            var configuration = new Mock<INamespaceMetadataService>();
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.SetupGet(value => value.NamespaceMetadata).Returns(configuration.Object);
            var node = new BaseObjectState(null) { NodeId = new NodeId(1, 1) };
            using var monitored = new MonitoredNode2(Mock.Of<IAsyncNodeManager>(), server.Object, node);
            if (eventOnly)
            {
                monitored.Add(CreateEventMonitoredItemMock(1).Object);
            }
            else
            {
                monitored.Add(CreateDataChangeMonitoredItemMock(1, Attributes.Value).Object);
            }

            monitored.Dispose();
            monitored.Dispose();

            // adding and removing items never subscribes the node itself: the defaults are
            // observed through one server-wide counter.
            configuration.VerifyAdd(
                value => value.DefaultPermissionsChanged += It.IsAny<EventHandler>(), Times.Never);
            configuration.VerifyRemove(
                value => value.DefaultPermissionsChanged -= It.IsAny<EventHandler>(), Times.Never);
            Assert.That(node.OnStateChangedAsync, Is.Null);
            Assert.That(node.OnReportEventAsync, Is.Null);
        }

#if NET
        /// <summary>
        /// Adding and removing an item allocates the same, however many monitored nodes the
        /// server has. A subscription per node to the server-wide default permission event
        /// copied an invocation list as long as all monitored nodes on every first add and
        /// last remove.
        /// </summary>
        [Test]
        public void AddAndRemoveItemAllocationIsIndependentOfMonitoredNodeCount()
        {
            const int kRounds = 200;
            EventHandler? handlers = null;
            var configuration = new Mock<INamespaceMetadataService>();
            configuration.SetupAdd(value => value.DefaultPermissionsChanged += It.IsAny<EventHandler>())
                .Callback<EventHandler>(handler => handlers += handler);
            configuration.SetupRemove(value => value.DefaultPermissionsChanged -= It.IsAny<EventHandler>())
                .Callback<EventHandler>(handler => handlers -= handler);
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.SetupGet(value => value.NamespaceMetadata).Returns(configuration.Object);
            IAsyncNodeManager nodeManager = Mock.Of<IAsyncNodeManager>();
            ISampledDataChangeMonitoredItem probe = CreateDataChangeMonitoredItemMock(uint.MaxValue, Attributes.Value).Object;
            var monitoredNodes = new List<MonitoredNode2>();
            try
            {
                long MeasurePerPair()
                {
                    var target = new MonitoredNode2(
                        nodeManager, server.Object, new BaseObjectState(null) { NodeId = new NodeId(0u, 2) });
                    monitoredNodes.Add(target);
                    // warm up the dictionaries and the mock interception.
                    target.Add(probe);
                    target.Remove(probe);
                    configuration.Invocations.Clear();
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    for (int ii = 0; ii < kRounds; ii++)
                    {
                        target.Add(probe);
                        target.Remove(probe);
                    }
                    long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / kRounds;
                    configuration.Invocations.Clear();
                    return bytes;
                }

                void AddMonitoredNodes(int count)
                {
                    for (int ii = 0; ii < count; ii++)
                    {
                        var node = new MonitoredNode2(
                            nodeManager,
                            server.Object,
                            new BaseObjectState(null) { NodeId = new NodeId((uint)monitoredNodes.Count + 1, 3) });
                        node.Add(CreateDataChangeMonitoredItemMock((uint)monitoredNodes.Count + 1, Attributes.Value).Object);
                        monitoredNodes.Add(node);
                    }
                    configuration.Invocations.Clear();
                }

                AddMonitoredNodes(10);
                long small = MeasurePerPair();
                AddMonitoredNodes(5000);
                long large = MeasurePerPair();
                TestContext.Out.WriteLine(
                    $"add+remove: {small} B at 10 monitored nodes, {large} B at 5,010 monitored nodes");
                Assert.That(large - small, Is.LessThan(1024),
                    "Adding and removing an item must not allocate in proportion to the monitored nodes.");
            }
            finally
            {
                foreach (MonitoredNode2 monitored in monitoredNodes)
                {
                    monitored.Dispose();
                }
            }
        }
#endif

        [Test]
        public async Task DefaultPermissionsVersionReturnsOnlyAfterTheHandlerIsAttachedAsync()
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            EventHandler? handlers = null;
            var configuration = new Mock<INamespaceMetadataService>();
            configuration.SetupAdd(value => value.DefaultPermissionsChanged += It.IsAny<EventHandler>())
                .Callback<EventHandler>(handler =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                    handlers += handler;
                });
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.SetupGet(value => value.NamespaceMetadata).Returns(configuration.Object);
            DefaultPermissionsVersion? firstCache = null;
            DefaultPermissionsVersion? secondCache = null;
            try
            {
                Task<DefaultPermissionsVersion?> first = Task.Run(
                    () => DefaultPermissionsVersion.Get(server.Object, ref firstCache));
                Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
                Task<long> second = Task.Run(
                    () => DefaultPermissionsVersion.Get(server.Object, ref secondCache)!.Value);

                // a stamp taken while the handler is not attached could miss a notification.
                Task completed = await Task.WhenAny(second, Task.Delay(200)).ConfigureAwait(false);
                Assert.That(completed, Is.Not.SameAs(second),
                    "A concurrent caller must wait until the handler is attached.");

                release.Set();
                long stamp = await second.ConfigureAwait(false);
                handlers!.Invoke(configuration.Object, EventArgs.Empty);
                DefaultPermissionsVersion? version = await first.ConfigureAwait(false);
                Assert.That(version!.Value, Is.Not.EqualTo(stamp));
                configuration.VerifyAdd(
                    value => value.DefaultPermissionsChanged += It.IsAny<EventHandler>(), Times.Once);
            }
            finally
            {
                release.Set();
            }
        }

        [Test]
        public async Task MonitoredNodesShareOneDefaultPermissionsSubscriptionAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var configuration = new Mock<INamespaceMetadataService>();
                server.SetupGet(value => value.NamespaceMetadata).Returns(configuration.Object);
                int calls = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateRolePermissionsAsync(
                        It.IsAny<OperationContext>(), It.IsAny<NodeId>(), PermissionType.Read,
                        It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref calls);
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    });
                var monitoredNodes = new List<(MonitoredNode2 Monitored, BaseDataVariableState Node)>();
                try
                {
                    for (uint ii = 1; ii <= 3; ii++)
                    {
                        var node = new BaseDataVariableState(null)
                        {
                            NodeId = new NodeId(ii, 1),
                            DataType = DataTypeIds.Int32,
                            Value = 42,
                            AccessLevel = AccessLevels.CurrentRead,
                            UserAccessLevel = AccessLevels.CurrentRead
                        };
                        var monitored = new MonitoredNode2(nodeManager.Object, server.Object, node);
                        monitoredNodes.Add((monitored, node));
                        monitored.Add(CreateDataChangeMonitoredItemMockWithSession(
                            ii, Attributes.Value, new NodeId(2, 1)).Object);
                    }

                    async Task ChangeAllAsync()
                    {
                        foreach ((MonitoredNode2 monitored, BaseDataVariableState node) in monitoredNodes)
                        {
                            await monitored.OnMonitoredNodeChangedAsync(
                                server.Object.DefaultSystemContext, node, NodeStateChangeMasks.Value)
                                .ConfigureAwait(false);
                            await monitored.WaitForPendingNotificationsAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }

                    await ChangeAllAsync().ConfigureAwait(false);
                    int validated = Volatile.Read(ref calls);
                    Assert.That(validated, Is.EqualTo(3));

                    // cached verdicts are reused while the defaults are unchanged.
                    await ChangeAllAsync().ConfigureAwait(false);
                    Assert.That(Volatile.Read(ref calls), Is.EqualTo(validated));

                    // one notification invalidates the verdicts of every node.
                    configuration.Raise(value => value.DefaultPermissionsChanged += null, EventArgs.Empty);
                    await ChangeAllAsync().ConfigureAwait(false);
                    Assert.That(Volatile.Read(ref calls), Is.EqualTo(validated + 3));
                }
                finally
                {
                    foreach ((MonitoredNode2 monitored, _) in monitoredNodes)
                    {
                        await monitored.DisposeAsync().ConfigureAwait(false);
                    }
                }

                configuration.VerifyAdd(
                    value => value.DefaultPermissionsChanged += It.IsAny<EventHandler>(), Times.Once);
                configuration.VerifyRemove(
                    value => value.DefaultPermissionsChanged -= It.IsAny<EventHandler>(), Times.Never);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task InFlightDataPermissionCannotReviveInvalidatedGrantAsync(bool defaultsChanged)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var configuration = new Mock<INamespaceMetadataService>();
                server.SetupGet(value => value.NamespaceMetadata).Returns(configuration.Object);
                var node = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId(1, 1),
                    DataType = DataTypeIds.Int32,
                    Value = 42,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead
                };
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int calls = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateRolePermissionsAsync(
                        It.IsAny<OperationContext>(), node.NodeId, PermissionType.Read,
                        It.IsAny<CancellationToken>()))
                    .Returns(async (OperationContext _, NodeId _, PermissionType _, CancellationToken ct) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            entered.TrySetResult(true);
                            await release.Task.WaitAsync(ct).ConfigureAwait(false);
                            return ServiceResult.Good;
                        }
                        return new ServiceResult(StatusCodes.BadUserAccessDenied);
                    });
                NodeId sessionId = new(2, 1);
                Mock<ISampledDataChangeMonitoredItem> item =
                    CreateDataChangeMonitoredItemMockWithSession(1, Attributes.Value, sessionId);
                var monitored = new MonitoredNode2(nodeManager.Object, server.Object, node);
                monitored.Add(item.Object);
                try
                {
                    await monitored.OnMonitoredNodeChangedAsync(
                        server.Object.DefaultSystemContext, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    if (defaultsChanged)
                    {
                        configuration.Raise(value => value.DefaultPermissionsChanged += null, EventArgs.Empty);
                    }
                    else
                    {
                        monitored.InvalidatePermissionCacheForSession(sessionId);
                    }
                    await monitored.OnMonitoredNodeChangedAsync(
                        server.Object.DefaultSystemContext, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
                }
                finally
                {
                    release.TrySetResult(true);
                    await monitored.DisposeAsync().ConfigureAwait(false);
                }
                Assert.That(calls, Is.EqualTo(2));
                // The revoked grant is never used: only the access denied status is queued.
                item.Verify(
                    value => value.QueueValue(
                        It.Ref<DataValue>.IsAny,
                        It.Is<ServiceResult>(r => r.StatusCode != StatusCodes.BadUserAccessDenied)),
                    Times.Never);
                item.Verify(
                    value => value.QueueValue(
                        It.Ref<DataValue>.IsAny,
                        It.Is<ServiceResult>(r => r.StatusCode == StatusCodes.BadUserAccessDenied)),
                    Times.AtLeastOnce);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task InFlightEventPermissionCannotReviveInvalidatedGrantAsync(bool defaultsChanged)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var configuration = new Mock<INamespaceMetadataService>();
                server.SetupGet(value => value.NamespaceMetadata).Returns(configuration.Object);
                var node = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock.Get(server.Object.NodeManager)
                    .Setup(value => value.FindNodeInAddressSpaceAsync(
                        ObjectIds.Server, It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<NodeState?>(node));
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int calls = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(async (IEventMonitoredItem _, IFilterTarget _, CancellationToken ct) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            entered.TrySetResult(true);
                            await release.Task.WaitAsync(ct).ConfigureAwait(false);
                            return ServiceResult.Good;
                        }
                        return new ServiceResult(StatusCodes.BadUserAccessDenied);
                    });
                NodeId sessionId = new(2, 1);
                Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMockWithSession(1, sessionId);
                var monitored = new MonitoredNode2(nodeManager.Object, server.Object, node);
                monitored.Add(item.Object);
                var evt = new BaseEventState(null);
                evt.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(evt)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                evt.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(evt)
                {
                    Value = ObjectIds.Server
                };
                try
                {
                    await monitored.OnReportEventAsync(server.Object.DefaultSystemContext, node, evt)
                        .ConfigureAwait(false);
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    if (defaultsChanged)
                    {
                        configuration.Raise(value => value.DefaultPermissionsChanged += null, EventArgs.Empty);
                    }
                    else
                    {
                        monitored.InvalidatePermissionCacheForSession(sessionId);
                    }
                    await monitored.OnReportEventAsync(server.Object.DefaultSystemContext, node, evt)
                        .ConfigureAwait(false);
                }
                finally
                {
                    release.TrySetResult(true);
                    await monitored.DisposeAsync().ConfigureAwait(false);
                }
                Assert.That(calls, Is.EqualTo(2));
                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Never);
            }
        }

        /// <summary>
        /// Replacing the source node under the same NodeId must not reuse its previous event permission verdict.
        /// </summary>
        [Test]
        public async Task ReplacedEventSourceNodeDoesNotReusePermissionVerdictAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var master = Mock.Get(server.Object.NodeManager);
                NodeId sourceNodeId = new(10, 1);
                NodeState firstSource = new BaseObjectState(null) { NodeId = sourceNodeId };
                NodeState currentSource = firstSource;
                master.Setup(value => value.FindNodeInAddressSpaceAsync(
                        sourceNodeId, It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<NodeState?>(currentSource));

                int validationCalls = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<ServiceResult>(
                        Interlocked.Increment(ref validationCalls) == 1
                            ? ServiceResult.Good
                            : new ServiceResult(StatusCodes.BadUserAccessDenied)));

                var node = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMock(1);
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, node);
                monitored.Add(item.Object);

                var firstEvent = new BaseEventState(null);
                firstEvent.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(firstEvent)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                firstEvent.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(firstEvent)
                {
                    Value = sourceNodeId
                };

                await monitored.OnReportEventAsync(
                    server.Object.DefaultSystemContext, node, firstEvent).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                currentSource = new BaseObjectState(null) { NodeId = sourceNodeId };
                var secondEvent = new BaseEventState(null);
                secondEvent.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(secondEvent)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                secondEvent.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(secondEvent)
                {
                    Value = sourceNodeId
                };

                await monitored.OnReportEventAsync(
                    server.Object.DefaultSystemContext, node, secondEvent).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                Assert.Multiple(() =>
                {
                    Assert.That(validationCalls, Is.EqualTo(2));
                    item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Once);
                });
            }
        }

        /// <summary>
        /// All items an event goes to share one lookup of its source node, and the next event
        /// looks the node up again.
        /// </summary>
        [Test]
        public async Task EventSourceNodeIsLookedUpOncePerEventAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var master = Mock.Get(server.Object.NodeManager);
                NodeId sourceNodeId = new(10, 1);
                NodeState source = new BaseObjectState(null) { NodeId = sourceNodeId };
                int lookups = 0;
                master.Setup(value => value.FindNodeInAddressSpaceAsync(
                        sourceNodeId, It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref lookups);
                        return new ValueTask<NodeState?>(source);
                    });

                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<ServiceResult>(ServiceResult.Good));

                var node = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock<IEventMonitoredItem> first = CreateEventMonitoredItemMock(1);
                Mock<IEventMonitoredItem> second = CreateEventMonitoredItemMock(2);
                Mock<IEventMonitoredItem> third = CreateEventMonitoredItemMock(3);
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, node);
                monitored.Add(first.Object);
                monitored.Add(second.Object);
                monitored.Add(third.Object);

                for (int ii = 1; ii <= 2; ii++)
                {
                    var report = new BaseEventState(null);
                    report.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(report)
                    {
                        Value = ObjectTypeIds.BaseEventType
                    };
                    report.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(report)
                    {
                        Value = sourceNodeId
                    };

                    await monitored.OnReportEventAsync(
                        server.Object.DefaultSystemContext, node, report).ConfigureAwait(false);
                    await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                    Assert.That(lookups, Is.EqualTo(ii));
                }

                first.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(2));
                second.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(2));
                third.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(2));
            }
        }

        /// <summary>
        /// Event items added to or removed from the public dictionary directly take effect on the
        /// next event, also after an earlier event has cached the items.
        /// </summary>
        [Test]
        public async Task EventItemsChangedThroughPublicDictionaryTakeEffectAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<ServiceResult>(ServiceResult.Good));

                var node = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock<IEventMonitoredItem> removed = CreateEventMonitoredItemMock(1);
                Mock<IEventMonitoredItem> added = CreateEventMonitoredItemMock(2);
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, node);
                monitored.Add(removed.Object);

                await ReportBaseEventAsync(monitored, server.Object, node).ConfigureAwait(false);
                Assert.That(CachedEventItems(monitored), Is.Not.Null);

                Assert.That(monitored.EventMonitoredItems.TryAdd(added.Object.Id, added.Object), Is.True);
                Assert.That(monitored.EventMonitoredItems.TryRemove(removed.Object.Id, out _), Is.True);

                await ReportBaseEventAsync(monitored, server.Object, node).ConfigureAwait(false);

                removed.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Once);
                added.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Once);
            }
        }

        /// <summary>
        /// Exposing the event dictionary drops the cached array, so it does not keep removed
        /// items alive, and later events do not cache the items again.
        /// </summary>
        [Test]
        public async Task ExposingEventDictionaryReleasesCachedItemsAsync()
        {
            var node = new BaseObjectState(null) { NodeId = ObjectIds.Server };
            await using var monitored = new MonitoredNode2(
                Mock.Of<IAsyncNodeManager>(), new Mock<IServerInternal>().WithServerDefaults().Object, node);
            monitored.Add(CreateEventMonitoredItemMock(1).Object);
            IEventMonitoredItem[] shared = monitored.GetEventItems();
            Assert.That(monitored.GetEventItems(), Is.SameAs(shared));
            Assert.That(CachedEventItems(monitored), Is.Not.Null);

            _ = monitored.EventMonitoredItems;
            Assert.That(CachedEventItems(monitored), Is.Null);

            IEventMonitoredItem[] copy = monitored.GetEventItems();
            Assert.That(copy, Is.Not.SameAs(shared));
            Assert.That(copy, Has.Length.EqualTo(1));
            Assert.That(copy[0].Id, Is.EqualTo(1u));
            Assert.That(CachedEventItems(monitored), Is.Null);
        }

        /// <summary>
        /// An event item rebuild waiting on the lock while the dictionary is exposed does not
        /// publish the cache, so an item removed through the dictionary is not delivered to later.
        /// </summary>
        [Test]
        public async Task EventRebuildDuringExposureDoesNotPublishCacheAsync()
        {
            var node = new BaseObjectState(null) { NodeId = ObjectIds.Server };
            await using var monitored = new MonitoredNode2(
                Mock.Of<IAsyncNodeManager>(), new Mock<IServerInternal>().WithServerDefaults().Object, node);
            Mock<IEventMonitoredItem> removed = CreateEventMonitoredItemMock(1);
            monitored.Add(removed.Object);
            var rebindLock = (Lock)typeof(MonitoredNode2)
                .GetField("m_rebindLock", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(monitored)!;

            var rebuild = new Thread(() => monitored.GetEventItems()) { IsBackground = true };
            lock (rebindLock)
            {
                rebuild.Start();

                // The rebuild lock is the only thing the thread can wait on, so once it waits
                // it has passed the check for an exposed dictionary.
                Assert.That(
                    SpinWait.SpinUntil(
                        () => (rebuild.ThreadState & ThreadState.WaitSleepJoin) != 0,
                        TimeSpan.FromSeconds(30)),
                    Is.True);
                _ = monitored.EventMonitoredItems;
            }
            Assert.That(rebuild.Join(TimeSpan.FromSeconds(30)), Is.True);

            Assert.That(CachedEventItems(monitored), Is.Null);
            Assert.That(monitored.EventMonitoredItems.TryRemove(removed.Object.Id, out _), Is.True);
            Assert.That(monitored.GetEventItems(), Is.Empty);
        }

        private static async Task ReportBaseEventAsync(
            MonitoredNode2 monitored,
            IServerInternal server,
            NodeState node)
        {
            var report = new BaseEventState(null);
            report.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(report)
            {
                Value = ObjectTypeIds.BaseEventType
            };
            await monitored.OnReportEventAsync(server.DefaultSystemContext, node, report).ConfigureAwait(false);
            await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
        }

        private static IEventMonitoredItem[]? CachedEventItems(MonitoredNode2 monitored)
        {
            return (IEventMonitoredItem[]?)typeof(MonitoredNode2)
                .GetField("m_eventItems", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(monitored);
        }

        /// <summary>
        /// An event denied to every item by the restrictions starts no source lookup, which
        /// nothing would await.
        /// </summary>
        [Test]
        public async Task EventDeniedByRestrictionsStartsNoSourceLookupAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                var notifier = new BaseObjectState(null)
                {
                    NodeId = ObjectIds.Server,
                    AccessRestrictions = AccessRestrictionType.EncryptionRequired
                };
                Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMock(1);
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, notifier);
                monitored.Add(item.Object);

                var report = new BaseEventState(null);
                report.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(report)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                report.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(report)
                {
                    Value = new NodeId("event-source", 1)
                };

                await monitored.OnReportEventAsync(
                    server.Object.DefaultSystemContext, notifier, report).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Never);
                Mock.Get(server.Object.NodeManager).Verify(
                    value => value.FindNodeInAddressSpaceAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()),
                    Times.Never);
            }
        }

        /// <summary>
        /// Parallel delivery ranges share one lookup, so no discarded lookup can outlive the delivery.
        /// </summary>
        [Test]
        public async Task ParallelDeliveryRangesShareOneEventSourceLookupAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                NodeId sourceNodeId = new(10, 1);
                NodeState source = new BaseObjectState(null) { NodeId = sourceNodeId };
                int lookups = 0;
                Mock.Get(server.Object.NodeManager)
                    .Setup(value => value.FindNodeInAddressSpaceAsync(sourceNodeId, It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref lookups);
                        // holds the first lookup open until the other ranges have reached it.
                        Thread.Sleep(50);
                        return new ValueTask<NodeState?>(source);
                    });
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<ServiceResult>(ServiceResult.Good));

                var node = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, node)
                {
                    ParallelEventDeliveryBudget = -1,
                    MinItemsPerEventDeliveryRange = 1
                };
                var items = new List<Mock<IEventMonitoredItem>>();
                for (uint id = 1; id <= 16; id++)
                {
                    Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMock(id);
                    items.Add(item);
                    monitored.Add(item.Object);
                }

                var report = new BaseEventState(null);
                report.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(report)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                report.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(report)
                {
                    Value = sourceNodeId
                };

                await monitored.OnReportEventAsync(
                    server.Object.DefaultSystemContext, node, report).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                Assert.That(lookups, Is.EqualTo(1));
                foreach (Mock<IEventMonitoredItem> item in items)
                {
                    item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Once);
                }
            }
        }

        /// <summary>
        /// N6: an event source removed while its role check is suspended moves only the source's
        /// own version, not the notifier's context. The verdict computed for the removed instance
        /// must not deliver the event; the current source is looked up and validated again.
        /// </summary>
        [Test]
        public async Task EventSourceDeletedDuringPermissionValidationIsValidatedAgainAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                NodeId sourceNodeId = new("event-source", 1);
                var source = new BaseObjectState(null) { NodeId = sourceNodeId };
                var replacement = new BaseObjectState(null) { NodeId = sourceNodeId };
                int lookups = 0;
                Mock.Get(server.Object.NodeManager)
                    .Setup(value => value.FindNodeInAddressSpaceAsync(sourceNodeId, It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<NodeState?>(
                        Interlocked.Increment(ref lookups) == 1 ? source : replacement));
                var permissionEntered = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var releasePermission = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                int validations = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(async () =>
                    {
                        if (Interlocked.Increment(ref validations) > 1)
                        {
                            // the replacement source denies ReceiveEvents.
                            return new ServiceResult(StatusCodes.BadUserAccessDenied);
                        }
                        permissionEntered.TrySetResult(true);
                        await releasePermission.Task.ConfigureAwait(false);
                        return ServiceResult.Good;
                    });

                var notifier = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMock(1);
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, notifier);
                monitored.Add(item.Object);

                var notification = new BaseEventState(null);
                notification.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                notification.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                {
                    Value = sourceNodeId
                };

                try
                {
                    await monitored.OnReportEventAsync(
                        server.Object.DefaultSystemContext, notifier, notification).ConfigureAwait(false);
                    await permissionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    source.UpdateChangeMasks(NodeStateChangeMasks.Deleted);
                }
                finally
                {
                    releasePermission.TrySetResult(true);
                }

                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Never);
                Assert.That(validations, Is.EqualTo(2));
                Assert.That(lookups, Is.EqualTo(2));
            }
        }

        /// <summary>
        /// N6: the items of one delivery share the source lookup. When the source resolved for an
        /// earlier item is removed before a later item validates, the later item must not keep the
        /// removed instance: it would capture its settled version and miss the removal of the
        /// replacement that its role check resolves.
        /// </summary>
        [Test]
        public async Task EventSourceRemovedBetweenItemsIsLookedUpAgainAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                NodeId sourceNodeId = new("event-source", 1);
                BaseObjectState[] instances =
                [
                    new BaseObjectState(null) { NodeId = sourceNodeId },
                    new BaseObjectState(null) { NodeId = sourceNodeId },
                    new BaseObjectState(null) { NodeId = sourceNodeId }
                ];
                int lookups = 0;
                Mock.Get(server.Object.NodeManager)
                    .Setup(value => value.FindNodeInAddressSpaceAsync(sourceNodeId, It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<NodeState?>(
                        instances[Math.Min(Interlocked.Increment(ref lookups), instances.Length) - 1]));

                Mock<IEventMonitoredItem> first = CreateEventMonitoredItemMock(1);
                Mock<IEventMonitoredItem> second = CreateEventMonitoredItemMock(2);
                // the source the first item was delivered for is removed before the second validates.
                first.Setup(value => value.QueueEvent(It.IsAny<IFilterTarget>()))
                    .Callback(() => instances[0].UpdateChangeMasks(NodeStateChangeMasks.Deleted));
                int secondValidations = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns((IEventMonitoredItem item, IFilterTarget _, CancellationToken _) =>
                    {
                        if (item.Id == 1)
                        {
                            return new ValueTask<ServiceResult>(ServiceResult.Good);
                        }
                        if (Interlocked.Increment(ref secondValidations) == 1)
                        {
                            // the replacement is removed while the role check runs; the instance
                            // after it denies ReceiveEvents.
                            instances[1].UpdateChangeMasks(NodeStateChangeMasks.Deleted);
                            return new ValueTask<ServiceResult>(ServiceResult.Good);
                        }
                        return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
                    });

                var notifier = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, notifier);
                monitored.Add(first.Object);
                monitored.Add(second.Object);

                var notification = new BaseEventState(null);
                notification.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                notification.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                {
                    Value = sourceNodeId
                };

                await monitored.OnReportEventAsync(
                    server.Object.DefaultSystemContext, notifier, notification).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                first.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Once);
                second.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Never);
                Assert.That(secondValidations, Is.EqualTo(2));
                Assert.That(lookups, Is.EqualTo(3));
            }
        }

        /// <summary>
        /// N6: an event verdict checks the event type's NodeId, which can resolve to a node of
        /// any class and passes while it is unknown. Adding or removing any node therefore
        /// retires cached event verdicts, while an unchanged address space keeps them.
        /// </summary>
        [Test]
        public async Task AddressSpaceChangeRetiresCachedEventVerdictsAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                NodeId sourceNodeId = new("event-source", 1);
                var source = new BaseObjectState(null) { NodeId = sourceNodeId };
                Mock.Get(server.Object.NodeManager)
                    .Setup(value => value.FindNodeInAddressSpaceAsync(sourceNodeId, It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<NodeState?>(source));
                int validations = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref validations);
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    });

                var notifier = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMock(1);
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, notifier);
                monitored.Add(item.Object);

                async Task ReportAsync()
                {
                    var notification = new BaseEventState(null);
                    notification.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                    {
                        Value = new NodeId("not-yet-defined-event-type", 1)
                    };
                    notification.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                    {
                        Value = sourceNodeId
                    };
                    await monitored.OnReportEventAsync(
                        server.Object.DefaultSystemContext, notifier, notification).ConfigureAwait(false);
                    await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
                }

                await ReportAsync().ConfigureAwait(false);
                await ReportAsync().ConfigureAwait(false);
                int cachedValidations = validations;
                NodeState.InvalidateAddressSpaceVersion();
                await ReportAsync().ConfigureAwait(false);

                Assert.That(cachedValidations, Is.EqualTo(1), "an unchanged address space keeps the verdict");
                Assert.That(validations, Is.EqualTo(2), "an address space change retires the verdict");
                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(3));
            }
        }

        /// <summary>
        /// N6: a source removed between its lookup and the snapshot of its version would leave a
        /// settled version that looks current. The lookup sees the address space change, resolves
        /// again, and binds the verdict to the instance that owns the NodeId.
        /// </summary>
        [Test]
        public async Task EventSourceRemovedDuringLookupIsResolvedAgainAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                NodeId sourceNodeId = new("event-source", 1);
                var source = new BaseObjectState(null) { NodeId = sourceNodeId };
                var replacement = new BaseObjectState(null) { NodeId = sourceNodeId };
                int lookups = 0;
                Mock.Get(server.Object.NodeManager)
                    .Setup(value => value.FindNodeInAddressSpaceAsync(sourceNodeId, It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        if (Interlocked.Increment(ref lookups) == 1)
                        {
                            // the instance found first is removed before the lookup completes.
                            source.UpdateChangeMasks(NodeStateChangeMasks.Deleted);
                            return new ValueTask<NodeState?>(source);
                        }
                        return new ValueTask<NodeState?>(replacement);
                    });
                int validations = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref validations);
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    });

                var notifier = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMock(1);
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, notifier);
                monitored.Add(item.Object);

                for (int ii = 0; ii < 2; ii++)
                {
                    var notification = new BaseEventState(null);
                    notification.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                    {
                        Value = ObjectTypeIds.BaseEventType
                    };
                    notification.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                    {
                        Value = sourceNodeId
                    };
                    await monitored.OnReportEventAsync(
                        server.Object.DefaultSystemContext, notifier, notification).ConfigureAwait(false);
                    await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
                }

                // the first event resolved twice and cached its verdict for the replacement, so
                // the second event, which resolves the replacement once, reuses it.
                Assert.That(lookups, Is.EqualTo(3));
                Assert.That(validations, Is.EqualTo(1));
                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(2));
            }
        }

        /// <summary>
        /// A notifier restriction tightened during permission validation must be applied before event delivery.
        /// </summary>
        [Test]
        public async Task EventRestrictionsAreRecheckedAfterPermissionValidationSuspendsAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var permissionEntered = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var releasePermission = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(async () =>
                    {
                        permissionEntered.TrySetResult(true);
                        await releasePermission.Task.ConfigureAwait(false);
                        return ServiceResult.Good;
                    });

                var notifier = new BaseObjectState(null)
                {
                    NodeId = ObjectIds.Server,
                    AccessRestrictions = AccessRestrictionType.None
                };
                Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMock(1);
                await using var monitored = new MonitoredNode2(nodeManager.Object, server.Object, notifier);
                monitored.Add(item.Object);

                var notification = new BaseEventState(null);
                notification.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                notification.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                {
                    Value = new NodeId("event-source", 1)
                };

                try
                {
                    await monitored.OnReportEventAsync(
                        server.Object.DefaultSystemContext, notifier, notification).ConfigureAwait(false);
                    await permissionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    notifier.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                }
                finally
                {
                    releasePermission.TrySetResult(true);
                }

                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Never);
            }
        }

        /// <summary>
        /// A native session has an endpoint with a kept restriction verdict, so repeated events
        /// take the synchronous cached path. That path must still honor changed restrictions
        /// and invalidated grants.
        /// </summary>
        [Test]
        public async Task CachedEventPermissionHonorsRestrictionsAndInvalidationOnNativeSessionAsync()
        {
            const string namespaceUri = "urn:opcfoundation:server:tests:native-event-permission";
            int validations = 0;
            var notifier = new BaseObjectState(null)
            {
                AccessRestrictions = AccessRestrictionType.None
            };
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager.SetupGet(value => value.NamespaceUris).Returns([namespaceUri]);
            nodeManager.Setup(value => value.GetManagerHandleAsync(
                    It.Is<NodeId>(id => id == notifier.NodeId), It.IsAny<CancellationToken>()))
                .Returns<NodeId, CancellationToken>((id, _) => new ValueTask<NodeHandle?>(new NodeHandle(id, notifier)));
            nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref validations);
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });
            var factory = new Mock<IAsyncNodeManagerFactory>();
            factory.SetupGet(value => value.NamespacesUris).Returns([namespaceUri]);
            factory.Setup(value => value.CreateAsync(
                    It.IsAny<INodeProviderContext>(), It.IsAny<ApplicationConfiguration>(), It.IsAny<CancellationToken>()))
                .Returns((INodeProviderContext instance, ApplicationConfiguration _, CancellationToken _) =>
                {
                    notifier.NodeId = new NodeId(
                        "NativeEventPermissionSource", instance.NamespaceUris.GetIndexOrAppend(namespaceUri));
                    return new ValueTask<IAsyncNodeManager>(nodeManager.Object);
                });
            var fixture = new ServerFixture<StandardServer>(telemetry =>
            {
                var instance = new ReferenceServer(telemetry);
                instance.AddNodeManager(factory.Object);
                return instance;
            });
            StandardServer server = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                (RequestHeader requestHeader, SecureChannelContext _) =
                    await server.CreateAndActivateSessionAsync("EventPermissionCache").ConfigureAwait(false);
                ISession? session = server.CurrentInstance.SessionManager.GetSession(requestHeader.AuthenticationToken);
                Assert.That(session, Is.InstanceOf<global::Opc.Ua.Server.Session>());

                var item = new Mock<IEventMonitoredItem>();
                item.Setup(value => value.Id).Returns(1);
                item.Setup(value => value.Session).Returns(session);

                await using var monitored = new MonitoredNode2(nodeManager.Object, server.CurrentInstance, notifier);
                monitored.Add(item.Object);

                var notification = new BaseEventState(null);
                notification.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                {
                    Value = ObjectTypeIds.BaseEventType
                };
                notification.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                {
                    Value = notifier.NodeId
                };

                async Task ReportAsync()
                {
                    await monitored.OnReportEventAsync(
                        server.CurrentInstance.DefaultSystemContext, notifier, notification).ConfigureAwait(false);
                    await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
                }

                await ReportAsync().ConfigureAwait(false);
                await ReportAsync().ConfigureAwait(false);
                Assert.That(validations, Is.EqualTo(1));
                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(2));

                // the test session has no security, so requiring encryption denies the event.
                notifier.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                await ReportAsync().ConfigureAwait(false);
                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(2));

                notifier.AccessRestrictions = AccessRestrictionType.None;
                monitored.InvalidatePermissionCacheForSession(session!.Id);
                await ReportAsync().ConfigureAwait(false);
                Assert.That(validations, Is.EqualTo(2));
                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(3));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Verifies that ValidateRolePermissions is called only once when the same node
        /// value changes multiple times (permission result is cached).
        /// </summary>
        [Test]
        public async Task OnMonitoredNodeChangedPermissionsCachedValidateCalledOnceAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            // Act – fire value-change notification three times
            ISystemContext context = new Mock<ISystemContext>().Object;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Asynchronous disposal is the delivery barrier.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – ValidateRolePermissions should have been called exactly once (cached after first call)
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    nodeId,
                    PermissionType.Read,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// Verifies that the permission cache is invalidated when RolePermissions change,
        /// causing ValidateRolePermissions to be called again on the next value change.
        /// </summary>
        [Test]
        public async Task OnMonitoredNodeChangedRolePermissionsChangedCacheInvalidatedAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act – first value change populates the cache
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Simulate a RolePermissions change (invalidates cache)
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.RolePermissions).ConfigureAwait(false);

            // Second value change should trigger re-validation
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Asynchronous disposal is the delivery barrier.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – ValidateRolePermissions should have been called twice (once before and once after cache invalidation)
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    nodeId,
                    PermissionType.Read,
                    It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        /// <summary>
        /// N6: marking the monitored node deleted retires its cached data change permission,
        /// while the deletion of an unrelated node leaves it cached.
        /// </summary>
        [TestCase(true, 2)]
        [TestCase(false, 1)]
        public async Task OnMonitoredNodeChangedNodeDeletionRetiresOnlyItsOwnCachedPermissionAsync(
            bool deleteMonitoredNode, int expectedValidations)
        {
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };
            var unrelated = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("unrelatedNode", 1),
                BrowseName = new QualifiedName("unrelatedNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // the delivery channel validates and queues the first value asynchronously: wait
            // until it was delivered, so its verdict is cached before the deletion.
            for (int ii = 0; ii < 3000 && !HasQueuedValue(monitoredItemMock); ii++)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }
            Assert.That(HasQueuedValue(monitoredItemMock), Is.True, "the first value was not delivered");

            // the node manager marks every node it removes deleted.
            (deleteMonitoredNode ? node : unrelated).UpdateChangeMasks(NodeStateChangeMasks.Deleted);

            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Asynchronous disposal is the delivery barrier.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    nodeId,
                    PermissionType.Read,
                    It.IsAny<CancellationToken>()),
                Times.Exactly(expectedValidations));
        }

        /// <summary>
        /// Verifies that when ValidateRolePermissions returns a bad result, the value is not
        /// queued but the access denied status is (Part 4 5.13.2.1), and the result is cached
        /// (so validation is not repeated on every change).
        /// </summary>
        [Test]
        public async Task OnMonitoredNodeChangedPermissionDeniedQueuesStatusAndResultCachedAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied)));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act – fire value-change notification twice
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Asynchronous disposal is the delivery barrier.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – only the access denied status is queued (Part 4 5.13.2.1), once per change
            AssertOnlyStatusQueued(monitoredItemMock, StatusCodes.BadUserAccessDenied, 2);

            // And validate was only called once (cached bad result)
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    nodeId,
                    PermissionType.Read,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// Verifies that the RolePermissions change mask is set when the RolePermissions
        /// property of a NodeState is modified.
        /// </summary>
        [Test]
        public void NodeState_RolePermissionsPropertyChange_SetsRolePermissionsChangeMask()
        {
            // Arrange & Act
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                RolePermissions = []
            };

            // Assert – both NonValue and RolePermissions bits must be set
            Assert.That(node.ChangeMasks & NodeStateChangeMasks.NonValue, Is.Not.EqualTo(NodeStateChangeMasks.None));
            Assert.That(node.ChangeMasks & NodeStateChangeMasks.RolePermissions, Is.Not.EqualTo(NodeStateChangeMasks.None));
        }

        /// <summary>
        /// Verifies that the RolePermissions change mask is set when the UserRolePermissions
        /// property of a NodeState is modified.
        /// </summary>
        [Test]
        public void NodeState_UserRolePermissionsPropertyChange_SetsRolePermissionsChangeMask()
        {
            // Arrange
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                UserRolePermissions = [] // act
            };

            // Assert – both NonValue and RolePermissions bits must be set
            Assert.That(node.ChangeMasks & NodeStateChangeMasks.NonValue, Is.Not.EqualTo(NodeStateChangeMasks.None));
            Assert.That(node.ChangeMasks & NodeStateChangeMasks.RolePermissions, Is.Not.EqualTo(NodeStateChangeMasks.None));
        }

        /// <summary>
        /// Verifies that after setting RolePermissions and calling ClearChangeMasks,
        /// the OnStateChanged callback is called with NodeStateChangeMasks.RolePermissions set.
        /// </summary>
        [Test]
        public void NodeState_ClearChangeMasks_FiresCallbackWithRolePermissionsMask()
        {
            // Arrange
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            NodeStateChangeMasks capturedMask = NodeStateChangeMasks.None;
            node.OnStateChanged = (_, _, masks) => capturedMask = masks;

            ISystemContext contextMock = new Mock<ISystemContext>().Object;

            // Act – change RolePermissions and then clear masks
            node.RolePermissions = [];
            node.ClearChangeMasks(contextMock, false);

            // Assert – callback should have received the RolePermissions mask
            Assert.That(capturedMask & NodeStateChangeMasks.RolePermissions, Is.Not.EqualTo(NodeStateChangeMasks.None));
        }

        /// <summary>
        /// Verifies that the permission cache is invalidated when the
        /// <see cref="INamespaceMetadataService.DefaultPermissionsChanged"/> event fires,
        /// causing <c>ValidateRolePermissions</c> to be called again on the next value change.
        /// </summary>
        [Test]
        public async Task OnMonitoredNodeChangedDefaultPermissionsChangedCacheInvalidatedAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<ServiceResult>(ServiceResult.Good));

            // Set up a namespace metadata service mock that exposes the DefaultPermissionsChanged event
            var configNodeManagerMock = new Mock<INamespaceMetadataService>();
            EventHandler? capturedHandler = null;
            configNodeManagerMock
                .SetupAdd(m => m.DefaultPermissionsChanged += It.IsAny<EventHandler>())
                .Callback<EventHandler>(h => capturedHandler = h);

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);
            serverMock.Setup(s => s.NamespaceMetadata).Returns(configNodeManagerMock.Object);

            // Signal when QueueValue is called — this guarantees the cache has been populated
            // (QueueValue happens after the permission result is cached).
            var firstItemProcessed = new AsyncSignal();
            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);
            monitoredItemMock
                .Setup(m => m.QueueValue(It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult>()))
                .Callback(firstItemProcessed.Set);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // First value change populates the cache
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Wait until the consumer has fully processed the first notification (cache populated).
            await firstItemProcessed.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            // Simulate namespace DefaultPermissionsChanged event firing
            Assert.That(capturedHandler, Is.Not.Null, "DefaultPermissionsChanged handler should have been subscribed");
            capturedHandler.Invoke(configNodeManagerMock.Object, EventArgs.Empty);

            // Second value change should trigger re-validation since cache was cleared
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Asynchronous disposal is the delivery barrier.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – ValidateRolePermissions should have been called twice (once before and once after cache invalidation)
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(It.IsAny<OperationContext>(), nodeId, PermissionType.Read, It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        /// <summary>
        /// Verifies that all value changes are delivered to the monitored item in FIFO order
        /// when multiple changes are queued before the first one is processed.
        /// The semaphore holds up the first validation so that subsequent changes pile up
        /// in the channel; once released every change must be delivered – none dropped.
        /// </summary>
        [Test]
        public async Task AllValueChangesNoneDroppedWhenNodeChangesWhileValidationIsBlockedAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = 0
            };

            // Gate that blocks the first (and only) permission validation call.
            using var validationGate = new SemaphoreSlim(0, 1);
            var validationStarted = new AsyncSignal();

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns<OperationContext, NodeId, PermissionType, CancellationToken>(
                    (_, _, _, ct) =>
                    {
                        validationStarted.Set();
                        return new ValueTask<ServiceResult>(
                            validationGate.WaitAsync(ct).ContinueWith(
                                _ => ServiceResult.Good,
                                CancellationToken.None,
                                TaskContinuationOptions.OnlyOnRanToCompletion,
                                TaskScheduler.Default));
                    });

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act – first change: consumer will block on validation
            node.Value = 10;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Wait until the consumer has started validation so it is definitely blocked
            await validationStarted.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            // While blocked, enqueue two more changes; each call snapshots the value immediately
            node.Value = 20;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            node.Value = 30;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Release validation – all three notifications should now be processed in order
            validationGate.Release();

            // Asynchronous disposal drains the channel before completing.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Extract the DataValue arguments from the recorded QueueValue invocations
            var deliveredValues = monitoredItemMock.Invocations
                .Where(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue))
                .Select(i => ((DataValue)i.Arguments[0]!).WrappedValue.AsBoxedObject())
                .ToList();

            // Assert – every change was delivered, none dropped
            Assert.That(deliveredValues, Has.Count.EqualTo(3));
            Assert.That(deliveredValues, Is.EqualTo(new object[] { 10, 20, 30 }));

            // Validation should have been called only once (result cached for changes 2 and 3)
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    nodeId,
                    PermissionType.Read,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// Verifies that each value-change snapshot captures the node value at the time
        /// <see cref="MonitoredNode2.OnMonitoredNodeChanged"/> is called (enqueue-time),
        /// not at the time the consumer processes the snapshot (dequeue-time).
        /// </summary>
        [Test]
        public async Task ValueChangeSnapshotCapturesNodeValueAtEnqueueTimeNotAtProcessingTimeAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = 0
            };

            using var validationGate = new SemaphoreSlim(0, 1);
            var validationStarted = new AsyncSignal();

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns<OperationContext, NodeId, PermissionType, CancellationToken>(
                    (_, _, _, ct) =>
                    {
                        validationStarted.Set();
                        return new ValueTask<ServiceResult>(
                            validationGate.WaitAsync(ct).ContinueWith(
                                _ => ServiceResult.Good,
                                CancellationToken.None,
                                TaskContinuationOptions.OnlyOnRanToCompletion,
                                TaskScheduler.Default));
                    });

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Enqueue snapshot with value=100
            node.Value = 100;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            await validationStarted.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            // Enqueue second snapshot while consumer is blocked; value at enqueue time is 200
            node.Value = 200;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Mutate the node value to something else BEFORE releasing the consumer;
            // the already-captured snapshots must not be affected
            node.Value = 999;

            validationGate.Release();
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – snapshots reflect the values at enqueue time (100, 200), not the final value (999)
            var deliveredValues = monitoredItemMock.Invocations
                .Where(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue))
                .Select(i => ((DataValue)i.Arguments[0]!).WrappedValue.AsBoxedObject())
                .ToList();
            Assert.That(deliveredValues, Has.Count.EqualTo(2));
            Assert.That(deliveredValues, Is.EqualTo(new object[] { 100, 200 }));
        }

        /// <summary>
        /// Verifies that a monitored IndexRange reports BadIndexRangeNoData when an array shrinks
        /// so the range no longer selects any elements.
        /// </summary>
        [Test]
        public async Task IndexRangeBecomesOutOfBoundsQueuesBadIndexRangeNoDataAsync()
        {
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.OneDimension,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = s_indexRangeInitialValue
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock =
                CreateDataChangeMonitoredItemMock(1u, Attributes.Value);
            monitoredItemMock
                .Setup(m => m.IndexRange)
                .Returns(new NumericRange(2, 4));

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            node.Value = s_indexRangeShrunkValue;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            var deliveredValues = monitoredItemMock.Invocations
                .Where(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue))
                .Select(i => (DataValue)i.Arguments[0]!)
                .ToList();

            Assert.That(deliveredValues, Has.Count.EqualTo(2));
            Assert.That(deliveredValues[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(
                deliveredValues[0].WrappedValue.TryGetValue(out ArrayOf<int> initialSlice),
                Is.True);
            Assert.That(initialSlice, Is.EqualTo(s_indexRangeExpectedSlice));
            Assert.That(deliveredValues[1].WrappedValue.IsNull, Is.True);
            Assert.That(
                deliveredValues[1].StatusCode,
                Is.EqualTo(StatusCodes.BadIndexRangeNoData));
        }

        /// <summary>
        /// Verifies that when multiple monitored items are registered on the same node,
        /// all of them receive every value-change notification.
        /// </summary>
        [Test]
        public async Task MultipleMonitoredItemsAllReceiveEveryValueChangeAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = 0
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> item1Mock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);
            Mock<ISampledDataChangeMonitoredItem> item2Mock = CreateDataChangeMonitoredItemMock(2u, Attributes.Value);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(item1Mock.Object);
            monitoredNode.Add(item2Mock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act – fire three value changes
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – each item received all three changes
            int item1Count = item1Mock.Invocations
                .Count(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue));
            int item2Count = item2Mock.Invocations
                .Count(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue));
            Assert.That(item1Count, Is.EqualTo(3), "item1 should have received 3 notifications");
            Assert.That(item2Count, Is.EqualTo(3), "item2 should have received 3 notifications");
        }

        /// <summary>
        /// Verifies that non-value attribute changes (e.g. DisplayName) are delivered to the
        /// monitored item after the Browse permission the Read service requires for them.
        /// </summary>
        [Test]
        public async Task NonValueAttributeChangeDeliveredAfterBrowsePermissionValidationAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                DisplayName = new LocalizedText("initial")
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    PermissionType.Browse,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock =
                CreateDataChangeMonitoredItemMock(1u, Attributes.DisplayName);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act – fire a non-value attribute change three times
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.NonValue).ConfigureAwait(false);
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.NonValue).ConfigureAwait(false);
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.NonValue).ConfigureAwait(false);

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – value was queued for each change
            // (QueueValue is recorded on the base IDataChangeMonitoredItem interface by Moq;
            //  use Invocations to count it reliably across both interface levels)
            int queueCount = monitoredItemMock.Invocations
                .Count(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue));
            Assert.That(queueCount, Is.EqualTo(3));

            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    nodeId,
                    PermissionType.Browse,
                    It.IsAny<CancellationToken>()),
                Times.AtLeastOnce);
        }

        /// <summary>
        /// Verifies that a RolePermissions change is not delivered to an item whose owner
        /// lacks the ReadRolePermissions permission; the item reports the access denied status.
        /// </summary>
        [Test]
        public async Task RolePermissionsChangeReportsAccessDeniedWithoutReadRolePermissionsAsync()
        {
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(
                    new ServiceResult(StatusCodes.BadUserAccessDenied)));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock =
                CreateDataChangeMonitoredItemMock(1u, Attributes.RolePermissions);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            await monitoredNode.OnMonitoredNodeChangedAsync(
                context,
                node,
                NodeStateChangeMasks.NonValue | NodeStateChangeMasks.RolePermissions).ConfigureAwait(false);

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Only the access denied status is reported (Part 4 5.13.2.1), never the attribute value.
            AssertOnlyStatusQueued(monitoredItemMock, StatusCodes.BadUserAccessDenied, 1);
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    nodeId,
                    PermissionType.ReadRolePermissions,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// Verifies that a failed re-read of a User* attribute in the item owner's context is
        /// reported with its error status instead of a Good null value.
        /// </summary>
        [Test]
        public async Task UserAttributeReReadErrorIsQueuedAsync()
        {
            var nodeId = new NodeId("testNode", 1);
            int reads = 0;
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead
            };
            // First read builds the snapshot, the second is the owner-context re-read.
            node.OnReadUserAccessLevel = (ISystemContext _, NodeState _, ref byte _) =>
                Interlocked.Increment(ref reads) == 1
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadUserAccessDenied);

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    PermissionType.Browse,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock =
                CreateDataChangeMonitoredItemMock(1u, Attributes.UserAccessLevel);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            await monitoredNode.OnMonitoredNodeChangedAsync(
                context, node, NodeStateChangeMasks.NonValue).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            Assert.That(reads, Is.EqualTo(2));
            AssertOnlyStatusQueued(monitoredItemMock, StatusCodes.BadUserAccessDenied, 1);
        }

        private static void AssertOnlyStatusQueued(
            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock,
            StatusCode expected,
            int expectedCount)
        {
            var queued = monitoredItemMock.Invocations
                .Where(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue))
                .Select(i => ((DataValue)i.Arguments[0]!, (ServiceResult)i.Arguments[1]!))
                .ToList();
            Assert.That(queued, Has.Count.EqualTo(expectedCount));
            foreach ((DataValue value, ServiceResult error) in queued)
            {
                Assert.That(value.StatusCode, Is.EqualTo(expected));
                Assert.That(value.WrappedValue.IsNull, Is.True);
                Assert.That(error.StatusCode, Is.EqualTo(expected));
            }
        }

        /// <summary>
        /// Verifies that value changes queued before a RolePermissions-change notification is
        /// processed are not affected by the cache invalidation – only changes processed AFTER
        /// the invalidation require a fresh validation call.
        /// </summary>
        [Test]
        public async Task AllValueChangesNoneDroppedWhenRolePermissionsChangeIsInterleavedAndValidationIsBlockedAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = 0
            };

            // Block the first validation so we can interleave a RolePermissions change
            using var firstValidationGate = new SemaphoreSlim(0, 1);
            var firstValidationStarted = new AsyncSignal();
            int validationCallCount = 0;

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns<OperationContext, NodeId, PermissionType, CancellationToken>(
                    (_, _, _, ct) =>
                    {
                        int callIndex = Interlocked.Increment(ref validationCallCount);
                        if (callIndex == 1)
                        {
                            firstValidationStarted.Set();
                            return new ValueTask<ServiceResult>(
                                firstValidationGate.WaitAsync(ct).ContinueWith(
                                    _ => ServiceResult.Good,
                                    CancellationToken.None,
                                    TaskContinuationOptions.OnlyOnRanToCompletion,
                                    TaskScheduler.Default));
                        }

                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    });

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // First value change – consumer blocks on validation
            node.Value = 10;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            await firstValidationStarted.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            // While consumer is blocked, enqueue a RolePermissions change followed by another value change
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.RolePermissions).ConfigureAwait(false);
            node.Value = 20;
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Release validation
            firstValidationGate.Release();

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – both value changes must have been delivered
            var deliveredValues = monitoredItemMock.Invocations
                .Where(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue))
                .Select(i => ((DataValue)i.Arguments[0]!).WrappedValue.AsBoxedObject())
                .ToList();
            Assert.That(deliveredValues, Has.Count.EqualTo(2));
            Assert.That(deliveredValues, Is.EqualTo(new object[] { 10, 20 }));

            // Validation must have been called twice: once before and once after cache invalidation
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    nodeId,
                    PermissionType.Read,
                    It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        // Event handling tests

        /// <summary>
        /// Verifies that a single event fired on a node is delivered to the registered
        /// event monitored item via the channel consumer.
        /// </summary>
        [Test]
        public async Task OnReportEventSingleEventDeliveredToMonitoredItemAsync()
        {
            // Arrange
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<IEventMonitoredItem> eventItemMock = CreateEventMonitoredItemMock(1u);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);

            var eventState = new BaseEventState(null);
            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act
            await monitoredNode.OnReportEventAsync(context, node, eventState).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – QueueEvent called exactly once
            int queueCount = eventItemMock.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            Assert.That(queueCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies that all events fired while validation is blocked are preserved and
        /// delivered in order — none are dropped by the bounded channel.
        /// </summary>
        [Test]
        public async Task OnReportEventAllEventsNoneDroppedWhenValidationIsBlockedAsync()
        {
            // Arrange
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            using var validationGate = new SemaphoreSlim(0, 1);
            var validationStarted = new AsyncSignal();
            int validationCallCount = 0;

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    validationStarted.Set();
                    int callIndex = Interlocked.Increment(ref validationCallCount);
                    if (callIndex == 1)
                    {
                        return new ValueTask<ServiceResult>(
                                    validationGate.WaitAsync().ContinueWith(
                                        _ => ServiceResult.Good,
                                        CancellationToken.None,
                                        TaskContinuationOptions.OnlyOnRanToCompletion,
                                        TaskScheduler.Default));
                    }

                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<IEventMonitoredItem> eventItemMock = CreateEventMonitoredItemMock(1u);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act – fire first event; consumer blocks on validation
            await monitoredNode.OnReportEventAsync(context, node, new BaseEventState(null)).ConfigureAwait(false);
            await validationStarted.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            // While blocked, enqueue two more events
            await monitoredNode.OnReportEventAsync(context, node, new BaseEventState(null)).ConfigureAwait(false);
            await monitoredNode.OnReportEventAsync(context, node, new BaseEventState(null)).ConfigureAwait(false);

            // Release and drain
            validationGate.Release();
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – all three events delivered
            int queueCount = eventItemMock.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            Assert.That(queueCount, Is.EqualTo(3));
        }

        /// <summary>
        /// Verifies that <see cref="OnReportEvent"/> clones event data at enqueue time.
        /// Mutating the original event instance after enqueueing must not alter the queued clone.
        /// </summary>
        [Test]
        public async Task OnReportEventEventSnapshotCapturesStateAtEnqueueTimeNotAtProcessingTimeAsync()
        {
            // Arrange
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            using var validationGate = new SemaphoreSlim(0, 1);
            var validationStarted = new AsyncSignal();
            int validationCallCount = 0;

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    validationStarted.Set();
                    int callIndex = Interlocked.Increment(ref validationCallCount);
                    if (callIndex == 1)
                    {
                        return new ValueTask<ServiceResult>(
                                    validationGate.WaitAsync().ContinueWith(
                                        _ => ServiceResult.Good,
                                        CancellationToken.None,
                                        TaskContinuationOptions.OnlyOnRanToCompletion,
                                        TaskScheduler.Default));
                    }

                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });

            // Capture the IFilterTarget that reaches QueueEvent so we can inspect cloned values.
            IFilterTarget? deliveredTarget = null;

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<IEventMonitoredItem> eventItemMock = CreateEventMonitoredItemMock(1u);
            eventItemMock
                .Setup(m => m.QueueEvent(It.IsAny<IFilterTarget>()))
                .Callback<IFilterTarget>(t => deliveredTarget = t);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Create an existing event type and set values before enqueue.
            var originalEvent = new BaseEventState(null);
            originalEvent.SetChildValue(context, BrowseNames.SourceName, "source-before", false);
            originalEvent.SetChildValue(context, BrowseNames.Severity, (ushort)300, false);

            await monitoredNode.OnReportEventAsync(context, node, originalEvent).ConfigureAwait(false);
            Assert.That(await validationStarted.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false), Is.True);

            // Mutate the original after enqueue – the clone must not reflect this change.
            originalEvent.SetChildValue(context, BrowseNames.SourceName, "source-after", false);
            originalEvent.SetChildValue(context, BrowseNames.Severity, (ushort)900, false);

            validationGate.Release();
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            Assert.That(deliveredTarget, Is.Not.Null);

            var filterContext = new Mock<IFilterContext>();
            Variant sourceName = deliveredTarget.GetAttributeValue(
                filterContext.Object,
                NodeId.Null,
                [QualifiedName.From(BrowseNames.SourceName)],
                Attributes.Value,
                NumericRange.Null);
            Variant severity = deliveredTarget.GetAttributeValue(
                filterContext.Object,
                NodeId.Null,
                [QualifiedName.From(BrowseNames.Severity)],
                Attributes.Value,
                NumericRange.Null);

            // Assert cloned values remain the enqueue-time values.
            Assert.That(sourceName.AsBoxedObject(), Is.EqualTo("source-before"));
            Assert.That(severity.AsBoxedObject(), Is.EqualTo((ushort)300));
        }

        /// <summary>
        /// Verifies that when <see cref="IAsyncNodeManager.ValidateEventRolePermissionsAsync"/>
        /// returns a bad result the event is silently dropped and never passed to
        /// <see cref="IEventMonitoredItem.QueueEvent"/>.
        /// </summary>
        [Test]
        public async Task OnReportEventPermissionDeniedEventNotQueuedAsync()
        {
            // Arrange
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied)));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<IEventMonitoredItem> eventItemMock = CreateEventMonitoredItemMock(1u);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act
            await monitoredNode.OnReportEventAsync(context, node, new BaseEventState(null)).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – QueueEvent must never have been called
            int queueCount = eventItemMock.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            Assert.That(queueCount, Is.Zero);
        }

        /// <summary>
        /// Verifies that audit events are suppressed when <see cref="IServerInternal.Auditing"/>
        /// is false – no call to <see cref="IEventMonitoredItem.QueueEvent"/> should be made.
        /// </summary>
        [Test]
        public async Task OnReportEventAuditEventDroppedWhenAuditingDisabledAsync()
        {
            // Arrange
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            // Auditing is DISABLED on the server
            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<IEventMonitoredItem> eventItemMock = CreateEventMonitoredItemMock(1u);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);

            // Fire an audit event – should be filtered out because Auditing == false
            var auditEvent = new AuditEventState(null);
            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act
            await monitoredNode.OnReportEventAsync(context, node, auditEvent).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – nothing queued
            int queueCount = eventItemMock.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            Assert.That(queueCount, Is.Zero);
        }

        /// <summary>
        /// Verifies a queued event's source admission is released when delivering a different event is cancelled.
        /// </summary>
        [Test]
        public async Task DifferentQueuedEventAdmissionIsReleasedWhenCurrentDeliveryFailsAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                server.Setup(value => value.Auditing).Returns(true);
                Opc.Ua.Server.Session session = RuntimeSessions.Create(
                    new Mock<IUserIdentity>().Object,
                    endpoint: new EndpointDescription
                    {
                        SecurityMode = MessageSecurityMode.SignAndEncrypt,
                        TransportProfileUri = Profiles.HttpsBinaryTransport
                    });

                var firstSessionEntered = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                using var releaseFirstSession = new ManualResetEventSlim();
                int firstSessionReads = 0;
                var firstItem = new Mock<IEventMonitoredItem>();
                firstItem.Setup(value => value.Id).Returns(1u);
                firstItem.Setup(value => value.Session).Returns(() =>
                {
                    if (Interlocked.Increment(ref firstSessionReads) == 1)
                    {
                        firstSessionEntered.TrySetResult(true);
                        releaseFirstSession.Wait(TimeSpan.FromSeconds(30));
                    }
                    return session;
                });
                Mock<IEventMonitoredItem> secondItem = CreateEventMonitoredItemMock(2u);
                secondItem.Setup(value => value.Session).Returns(session);

                var deliveryStarted = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseDelivery = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(),
                        It.IsAny<IFilterTarget>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (
                        IEventMonitoredItem item,
                        IFilterTarget _,
                        CancellationToken cancellationToken) =>
                    {
                        if (item.Id == 1u)
                        {
                            deliveryStarted.TrySetResult(true);
                            await releaseDelivery.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        }
                        return ServiceResult.Good;
                    });
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [nodeManager.Object]);
                var node = new BaseObjectState(null)
                {
                    NodeId = new NodeId("AuditSource", 1),
                    BrowseName = new QualifiedName("AuditSource", 1)
                };
                await using var monitored = new MonitoredNode2(
                    nodeManager.Object, server.Object, node, enableMultipleEventConsumers: true);
                monitored.Add(firstItem.Object);
                NodeManagerGeneration generation = master.Generations.GetOrCreate(nodeManager.Object);

                try
                {
                    await monitored.OnReportEventAsync(
                        server.Object.DefaultSystemContext, node, new AuditEventState(null)).ConfigureAwait(false);
                    await firstSessionEntered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                    monitored.Remove(firstItem.Object);
                    monitored.Add(secondItem.Object);
                    await monitored.OnReportEventAsync(
                        server.Object.DefaultSystemContext, node, new AuditEventState(null)).ConfigureAwait(false);

                    releaseFirstSession.Set();
                    await deliveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    Assert.That(generation.Gate.ActiveCount, Is.EqualTo(2));

                    monitored.Dispose();
                    await monitored.DrainAsync().ConfigureAwait(false);

                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                }
                finally
                {
                    releaseFirstSession.Set();
                    monitored.Dispose();
                }
            }
        }

        /// <summary>
        /// Verifies that multiple event monitored items registered on the same node all
        /// receive every event notification.
        /// </summary>
        [Test]
        public async Task OnReportEventMultipleEventMonitoredItemsAllReceiveEveryEventAsync()
        {
            // Arrange
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<IEventMonitoredItem> item1Mock = CreateEventMonitoredItemMock(1u);
            Mock<IEventMonitoredItem> item2Mock = CreateEventMonitoredItemMock(2u);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(item1Mock.Object);
            monitoredNode.Add(item2Mock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Act – fire three events
            await monitoredNode.OnReportEventAsync(context, node, new BaseEventState(null)).ConfigureAwait(false);
            await monitoredNode.OnReportEventAsync(context, node, new BaseEventState(null)).ConfigureAwait(false);
            await monitoredNode.OnReportEventAsync(context, node, new BaseEventState(null)).ConfigureAwait(false);

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – both items received all three events
            int item1Count = item1Mock.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            int item2Count = item2Mock.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            Assert.That(item1Count, Is.EqualTo(3), "item1 should have received 3 events");
            Assert.That(item2Count, Is.EqualTo(3), "item2 should have received 3 events");
        }

        [Test]
        public async Task FailingEventFilterDoesNotDiscardOtherMonitoredItemsAsync()
        {
            var owner = new Mock<IAsyncNodeManager>();
            owner.Setup(value => value.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
            var server = new Mock<IServerInternal>().WithServerDefaults();
            var source = new BaseObjectState(null) { NodeId = new NodeId("EventIsolation", 1) };
            using var monitored = new MonitoredNode2(owner.Object, server.Object, source);
            monitored.Add(CreateEventMonitoredItemMock(1).Object);
            monitored.Add(CreateEventMonitoredItemMock(2).Object);
            IEventMonitoredItem[] order = [.. monitored.EventMonitoredItems.Values];
            Mock.Get(order[0]).Setup(value => value.QueueEvent(It.IsAny<IFilterTarget>()))
                .Callback<IFilterTarget>(filter => throw new ArgumentNullException(nameof(filter)));

            await monitored.OnReportEventAsync(
                new Mock<ISystemContext>().Object, source, new BaseEventState(null)).ConfigureAwait(false);
            await monitored.DisposeAsync().ConfigureAwait(false);

            Mock.Get(order[1]).Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Once);
        }

        /// <summary>
        /// Verifies that an event raised by one session is delivered to authorized event
        /// monitored items owned by every session.
        /// </summary>
        [Test]
        public async Task OnReportEventSessionContextDoesNotRestrictDeliveryAsync()
        {
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            var sessionAId = new NodeId("sessionA", 1);
            var sessionBId = new NodeId("sessionB", 1);
            Mock<IEventMonitoredItem> sessionAItem =
                CreateEventMonitoredItemMockWithSession(1u, sessionAId);
            Mock<IEventMonitoredItem> sessionBItem =
                CreateEventMonitoredItemMockWithSession(2u, sessionBId);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(sessionAItem.Object);
            monitoredNode.Add(sessionBItem.Object);

            var sessionContextMock = new Mock<ISessionSystemContext>();
            sessionContextMock.Setup(c => c.SessionId).Returns(sessionBId);

            await monitoredNode.OnReportEventAsync(sessionContextMock.Object, node, new BaseEventState(null)).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            int sessionACount = sessionAItem.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            int sessionBCount = sessionBItem.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));

            Assert.Multiple(() =>
            {
                Assert.That(sessionACount, Is.EqualTo(1));
                Assert.That(sessionBCount, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Verifies that a node which exposes a genuinely asynchronous value read handler
        /// (<c>OnSimpleReadValueAsync</c>) has that handler honored on the change-notification
        /// push path: the value delivered to the monitored item is the asynchronously-read value,
        /// not the cached synchronous value.
        /// </summary>
        [Test]
        public async Task OnMonitoredNodeChangedAsyncHonorsAsyncReadHandler()
        {
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("asyncNode", 1),
                BrowseName = new QualifiedName("asyncNode", 1),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = 0,
                // The asynchronous read handler returns a value that differs from the cached one.
                ValueSource = new CallbackValueSource((callbackContext, n, _) =>
                    {
                        ISystemContext c = callbackContext.SystemContext;
                        CancellationToken ct = callbackContext.CancellationToken;
                        return new ValueTask<ValueReadResult>(
                        new ValueReadResult(new Variant(777)));
                    })};

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            var delivered = new AsyncSignal();
            Mock<ISampledDataChangeMonitoredItem> itemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);
            itemMock
                .Setup(m => m.QueueValue(It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult>()))
                .Callback(delivered.Set);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(itemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            await monitoredNode
                .OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value)
                .ConfigureAwait(false);
            Assert.That(
                await delivered.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false),
                Is.True,
                "the value change was not delivered within the timeout");
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            var deliveredValues = itemMock.Invocations
                .Where(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue))
                .Select(i => ((DataValue)i.Arguments[0]!).WrappedValue.AsBoxedObject())
                .ToList();
            Assert.That(deliveredValues, Has.Count.EqualTo(1));
            Assert.That(deliveredValues[0], Is.EqualTo(777));
        }

        /// <summary>
        /// Verifies that the asynchronous change-notification producer does not block a thread while
        /// a genuinely asynchronous read handler is in flight: the returned <see cref="ValueTask"/>
        /// is not yet completed while the read is pending, and the value is delivered once the read
        /// completes.
        /// </summary>
        [Test]
        public async Task OnMonitoredNodeChangedAsyncDoesNotBlockOnSlowAsyncRead()
        {
            var readStarted = new AsyncSignal();
            var releaseRead = new AsyncSignal();

            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("slowAsyncNode", 1),
                BrowseName = new QualifiedName("slowAsyncNode", 1),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = 0,
                ValueSource = new CallbackValueSource(async (callbackContext, n, request) =>
                    {
                        ISystemContext c = callbackContext.SystemContext;
                        NumericRange range = request.IndexRange;
                        QualifiedName encoding = request.DataEncoding;
                        CancellationToken ct = callbackContext.CancellationToken;
                        readStarted.Set();
                        // The read only completes once the test releases it, so
                        // the producer cannot be completing synchronously.
                        await releaseRead.WaitAsync(TimeSpan.FromSeconds(30))
                            .ConfigureAwait(false);
                        return new ValueReadResult(
                            new Variant(555), StatusCodes.Good, DateTimeUtc.Now);
                    }
            )};

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            var delivered = new AsyncSignal();
            Mock<ISampledDataChangeMonitoredItem> itemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);
            itemMock
                .Setup(m => m.QueueValue(It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult>()))
                .Callback(delivered.Set);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(itemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            ValueTask produce = monitoredNode.OnMonitoredNodeChangedAsync(
                context, node, NodeStateChangeMasks.Value);

            Assert.That(await readStarted.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false), Is.True);
            Assert.That(
                produce.IsCompleted,
                Is.False,
                "the producer must not block a thread while an asynchronous read is in flight");

            releaseRead.Set();
            await produce.ConfigureAwait(false);
            Assert.That(
                await delivered.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false),
                Is.True,
                "the value change was not delivered within the timeout");
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            var deliveredValues = itemMock.Invocations
                .Where(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue))
                .Select(i => ((DataValue)i.Arguments[0]!).WrappedValue.AsBoxedObject())
                .ToList();
            Assert.That(deliveredValues, Has.Count.EqualTo(1));
            Assert.That(deliveredValues[0], Is.EqualTo(555));
        }

        /// <summary>
        /// Verifies that an event reported through the asynchronous <c>OnReportEventAsync</c> path is
        /// delivered to the registered event monitored item via the channel consumer.
        /// </summary>
        [Test]
        public async Task OnReportEventAsyncDeliversEventToMonitoredItem()
        {
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("eventNode", 1),
                BrowseName = new QualifiedName("eventNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            var delivered = new AsyncSignal();
            Mock<IEventMonitoredItem> eventItemMock = CreateEventMonitoredItemMock(1u);
            eventItemMock
                .Setup(m => m.QueueEvent(It.IsAny<IFilterTarget>()))
                .Callback(delivered.Set);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);

            var eventState = new BaseEventState(null);
            ISystemContext context = new Mock<ISystemContext>().Object;

            await monitoredNode.OnReportEventAsync(context, node, eventState).ConfigureAwait(false);
            Assert.That(
                await delivered.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false),
                Is.True,
                "the event was not delivered within the timeout");
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            int queueCount = eventItemMock.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            Assert.That(queueCount, Is.EqualTo(1));
        }

        /// <summary>
        /// An event item of a session that no SessionManager created receives no event, even when
        /// the permission checks grant it.
        /// </summary>
        [Test]
        public async Task OnReportEventUnknownSessionReceivesNoEventAsync()
        {
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };
            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            var unknown = new Mock<ISession>();
            unknown.SetupGet(s => s.EffectiveIdentity).Returns(new UserIdentity());
            var eventItemMock = new Mock<IEventMonitoredItem>();
            eventItemMock.Setup(m => m.Id).Returns(1u);
            eventItemMock.Setup(m => m.Session).Returns(unknown.Object);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);
            await monitoredNode.OnReportEventAsync(
                new Mock<ISystemContext>().Object, node, new BaseEventState(null)).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            eventItemMock.Verify(m => m.QueueEvent(It.IsAny<IFilterTarget>()), Times.Never);
        }

        /// <summary>
        /// A data change item of a session that no SessionManager created receives only
        /// BadUserAccessDenied, even when the permission checks grant the read.
        /// </summary>
        [Test]
        public async Task OnMonitoredNodeChangedUnknownSessionQueuesOnlyAccessDeniedAsync()
        {
            var node = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("testNode", 1),
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };
            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            Mock<ISampledDataChangeMonitoredItem> itemMock = CreateDataChangeMonitoredItemMock(1u, Attributes.Value);
            var unknown = new Mock<ISession>();
            unknown.SetupGet(s => s.EffectiveIdentity).Returns(new UserIdentity());
            itemMock.Setup(m => m.Session).Returns(unknown.Object);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(itemMock.Object);
            await monitoredNode.OnMonitoredNodeChangedAsync(
                new Mock<ISystemContext>().Object, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            AssertOnlyStatusQueued(itemMock, StatusCodes.BadUserAccessDenied, 1);
        }

        private static Mock<IEventMonitoredItem> CreateEventMonitoredItemMock(uint id)
        {
            var identityMock = new Mock<IUserIdentity>();
            Opc.Ua.Server.Session session = RuntimeSessions.Create(identityMock.Object);

            var eventItemMock = new Mock<IEventMonitoredItem>();
            eventItemMock.Setup(m => m.Id).Returns(id);
            eventItemMock.Setup(m => m.Session).Returns(session);

            return eventItemMock;
        }

        private static DataChangeMonitoredItem CreateValueMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle)
        {
            return new DataChangeMonitoredItem(
                server,
                nodeManager,
                managerHandle,
                1,
                2,
                new ReadValueId
                {
                    NodeId = new NodeId(1, 1),
                    AttributeId = Attributes.Value
                },
                DiagnosticsMasks.All,
                TimestampsToReturn.Both,
                MonitoringMode.Reporting,
                3,
                null,
                new MonitoringFilter(),
                null,
                0,
                10,
                true,
                0);
        }

        private static Mock<IEventMonitoredItem> CreateEventMonitoredItemMockWithSession(
            uint id,
            NodeId sessionId)
        {
            var identityMock = new Mock<IUserIdentity>();
            Opc.Ua.Server.Session session = RuntimeSessions.Create(identityMock.Object, sessionId);

            var eventItemMock = new Mock<IEventMonitoredItem>();
            eventItemMock.Setup(m => m.Id).Returns(id);
            eventItemMock.Setup(m => m.Session).Returns(session);

            return eventItemMock;
        }

        private static bool HasQueuedValue(Mock<ISampledDataChangeMonitoredItem> monitoredItemMock)
        {
            foreach (IInvocation invocation in monitoredItemMock.Invocations)
            {
                if (invocation.Method.Name.StartsWith("Queue", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static Mock<ISampledDataChangeMonitoredItem> CreateDataChangeMonitoredItemMock(
            uint id,
            uint attributeId)
        {
            var identityMock = new Mock<IUserIdentity>();
            Opc.Ua.Server.Session session = RuntimeSessions.Create(identityMock.Object);

            var monitoredItemMock = new Mock<ISampledDataChangeMonitoredItem>();
            monitoredItemMock.Setup(m => m.Id).Returns(id);
            monitoredItemMock.Setup(m => m.AttributeId).Returns(attributeId);
            monitoredItemMock.Setup(m => m.IndexRange).Returns(NumericRange.Null);
            monitoredItemMock.Setup(m => m.DataEncoding).Returns(QualifiedName.Null);
            monitoredItemMock.Setup(m => m.Session).Returns(session);
            monitoredItemMock.Setup(m => m.EffectiveIdentity).Returns(identityMock.Object);

            return monitoredItemMock;
        }

        /// <summary>
        /// Verifies that <see cref="MonitoredNode2.InvalidatePermissionCacheForSession"/> clears
        /// the cached permission result for all monitored items belonging to the specified session,
        /// causing <c>ValidateRolePermissions</c> to be called again on the next value change.
        /// </summary>
        [Test]
        public async Task InvalidatePermissionCacheForSessionClearsPermissionCacheForMatchingSessionAsync()
        {
            // Arrange
            var sessionId = new NodeId("session1", 1);
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            // Signal when QueueValue is called — this guarantees the cache has been populated.
            var firstItemProcessed = new AsyncSignal();
            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock =
                CreateDataChangeMonitoredItemMockWithSession(1u, Attributes.Value, sessionId);
            monitoredItemMock
                .Setup(m => m.QueueValue(It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult>()))
                .Callback(firstItemProcessed.Set);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Populate the permission cache with the first value change
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Wait until the consumer has fully processed the first notification (cache populated).
            await firstItemProcessed.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            // Act – invalidate permission cache for the session (simulates identity change)
            monitoredNode.InvalidatePermissionCacheForSession(sessionId);

            // Next value change should trigger re-validation
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Asynchronous disposal is the delivery barrier.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – called twice: once before and once after cache invalidation
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(It.IsAny<OperationContext>(), nodeId, PermissionType.Read, It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        /// <summary>
        /// Verifies that <see cref="MonitoredNode2.InvalidatePermissionCacheForSession"/> does NOT
        /// clear the permission cache for monitored items belonging to a different session.
        /// </summary>
        [Test]
        public async Task InvalidatePermissionCacheForSessionDoesNotClearCacheForOtherSessionAsync()
        {
            // Arrange
            var sessionId = new NodeId("session1", 1);
            var otherSessionId = new NodeId("session2", 1);
            var nodeId = new NodeId("testNode", 1);
            var node = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("testNode", 1),
                DataType = DataTypeIds.Int32
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            // Signal when QueueValue is called — this guarantees the cache has been populated.
            var firstItemProcessed = new AsyncSignal();

            // Monitored item belongs to sessionId, not otherSessionId
            Mock<ISampledDataChangeMonitoredItem> monitoredItemMock =
                CreateDataChangeMonitoredItemMockWithSession(1u, Attributes.Value, sessionId);
            monitoredItemMock
                .Setup(m => m.QueueValue(It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult>()))
                .Callback(firstItemProcessed.Set);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(monitoredItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            // Populate the cache
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Wait until the consumer has fully processed the first notification (cache populated).
            await firstItemProcessed.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            // Act – invalidate for a DIFFERENT session
            monitoredNode.InvalidatePermissionCacheForSession(otherSessionId);

            // Next value change should still use the cached result
            await monitoredNode.OnMonitoredNodeChangedAsync(context, node, NodeStateChangeMasks.Value).ConfigureAwait(false);

            // Asynchronous disposal is the delivery barrier.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Assert – ValidateRolePermissions still called only once (cache was not cleared)
            nodeManagerMock.Verify(
                m => m.ValidateRolePermissionsAsync(It.IsAny<OperationContext>(), nodeId, PermissionType.Read, It.IsAny<CancellationToken>()),
                Times.Once);
        }

        private static Mock<ISampledDataChangeMonitoredItem> CreateDataChangeMonitoredItemMockWithSession(
            uint id,
            uint attributeId,
            NodeId sessionId)
        {
            var identityMock = new Mock<IUserIdentity>();
            Opc.Ua.Server.Session session = RuntimeSessions.Create(identityMock.Object, sessionId);

            var monitoredItemMock = new Mock<ISampledDataChangeMonitoredItem>();
            monitoredItemMock.Setup(m => m.Id).Returns(id);
            monitoredItemMock.Setup(m => m.AttributeId).Returns(attributeId);
            monitoredItemMock.Setup(m => m.IndexRange).Returns(NumericRange.Null);
            monitoredItemMock.Setup(m => m.DataEncoding).Returns(QualifiedName.Null);
            monitoredItemMock.Setup(m => m.Session).Returns(session);
            monitoredItemMock.Setup(m => m.EffectiveIdentity).Returns(identityMock.Object);

            return monitoredItemMock;
        }

        /// <summary>
        /// Verifies that the event permission decision is cached per
        /// (item, EventTypeId, SourceNode) tuple so a busy notifier does not
        /// re-run <see cref="IAsyncNodeManager.ValidateEventRolePermissionsAsync"/>
        /// for each subsequent event with the same identity.
        /// </summary>
        [Test]
        public async Task OnReportEventRepeatedEventsWithSameIdentityPermissionValidatedOnceAsync()
        {
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId("Server", 0),
                BrowseName = new QualifiedName("Server", 0)
            };

            int validationCalls = 0;
            var firstValidationSignal = new AsyncSignal();
            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref validationCalls);
                    firstValidationSignal.Set();
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);
            var masterNodeManager = new Mock<IMasterNodeManager>();
            masterNodeManager.Setup(m => m.FindNodeInAddressSpaceAsync(
                    ObjectIds.Server, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NodeState?>(node));
            serverMock.Setup(s => s.NodeManager).Returns(masterNodeManager.Object);

            Mock<IEventMonitoredItem> eventItemMock = CreateEventMonitoredItemMock(1u);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            static BaseEventState BuildEvent()
            {
                var ev = new BaseEventState(null);
                ev.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = ObjectTypeIds.GeneralModelChangeEventType };
                ev.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = ObjectIds.Server };
                return ev;
            }

            await monitoredNode.OnReportEventAsync(context, node, BuildEvent()).ConfigureAwait(false);
            Assert.That(await firstValidationSignal.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false), Is.True);

            for (int i = 0; i < 4; i++)
            {
                await monitoredNode.OnReportEventAsync(context, node, BuildEvent()).ConfigureAwait(false);
            }

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            Assert.That(validationCalls, Is.EqualTo(1));
            int queueCount = eventItemMock.Invocations
                .Count(i => i.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            Assert.That(queueCount, Is.EqualTo(5));
        }

        /// <summary>
        /// Verifies that removing an event monitored item drops its cached
        /// permission verdicts so a re-added item is re-validated.
        /// </summary>
        [Test]
        public async Task RemoveEventMonitoredItemDropsCacheEntriesAsync()
        {
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId("Server", 0),
                BrowseName = new QualifiedName("Server", 0)
            };

            int validationCalls = 0;
            var validationSignal = new AsyncSignal();
            var queuedSignal = new AsyncSignal();
            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref validationCalls);
                    validationSignal.Set();
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);
            var masterNodeManager = new Mock<IMasterNodeManager>();
            masterNodeManager.Setup(m => m.FindNodeInAddressSpaceAsync(
                    ObjectIds.Server, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<NodeState?>(node));
            serverMock.Setup(s => s.NodeManager).Returns(masterNodeManager.Object);

            Mock<IEventMonitoredItem> eventItemMock = CreateEventMonitoredItemMock(7u);
            eventItemMock
                .Setup(m => m.QueueEvent(It.IsAny<IFilterTarget>()))
                .Callback(queuedSignal.Set);

            var monitoredNode = new MonitoredNode2(nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(eventItemMock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            static BaseEventState BuildEvent()
            {
                var ev = new BaseEventState(null);
                ev.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = ObjectTypeIds.GeneralModelChangeEventType };
                ev.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = ObjectIds.Server };
                return ev;
            }

            await monitoredNode.OnReportEventAsync(context, node, BuildEvent()).ConfigureAwait(false);
            Assert.That(await validationSignal.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false), Is.True);

            // The verdict is written to the permission cache only after the
            // validation callback returns, so the validation signal alone can
            // resume this test while the consumer is still between the callback
            // and that write. Removing the item there drops nothing and the
            // stale verdict lands in the cache afterwards, so the second event
            // is served from cache, never re-validates and the wait below times
            // out. QueueEvent runs after the cache write, which makes it the
            // marker that the first event is fully processed.
            Assert.That(await queuedSignal.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false), Is.True);
            validationSignal.Reset();

            monitoredNode.Remove(eventItemMock.Object);
            monitoredNode.Add(eventItemMock.Object);

            await monitoredNode.OnReportEventAsync(context, node, BuildEvent()).ConfigureAwait(false);
            Assert.That(await validationSignal.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false), Is.True);

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            Assert.That(validationCalls, Is.EqualTo(2));
        }

        /// <summary>
        /// Verifies that when the MonitoredNode2 is configured for the Server object
        /// (ObjectIds.Server), consumer tasks scale up as event monitored items are added
        /// and all events are delivered to all monitored items.
        /// </summary>
        [Test]
        public async Task ServerNodeMultipleEventConsumersAllEventsDeliveredAsync()
        {
            // Use ObjectIds.Server so the Server-node multi-consumer path is activated
            var node = new BaseObjectState(null)
            {
                NodeId = ObjectIds.Server,
                BrowseName = new QualifiedName("Server", 0)
            };

            int validationCalls = 0;
            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref validationCalls);
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            // Create multiple event monitored items
            Mock<IEventMonitoredItem> item1Mock = CreateEventMonitoredItemMock(1u);
            Mock<IEventMonitoredItem> item2Mock = CreateEventMonitoredItemMock(2u);
            Mock<IEventMonitoredItem> item3Mock = CreateEventMonitoredItemMock(3u);

            // Consumer tasks scale up as MIs are added (starts with 1, scales to 3)
            var monitoredNode = new MonitoredNode2(
                nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(item1Mock.Object);
            monitoredNode.Add(item2Mock.Object);
            monitoredNode.Add(item3Mock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            static BaseEventState BuildEvent()
            {
                var ev = new BaseEventState(null);
                ev.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = ObjectTypeIds.GeneralModelChangeEventType };
                ev.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = ObjectIds.Server };
                return ev;
            }

            const int eventCount = 10;
            for (int i = 0; i < eventCount; i++)
            {
                await monitoredNode.OnReportEventAsync(context, node, BuildEvent()).ConfigureAwait(false);
            }

            // Asynchronous disposal drains the event channel.
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Each event should be delivered to all 3 monitored items
            int item1Queued = item1Mock.Invocations
                .Count(inv => inv.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            int item2Queued = item2Mock.Invocations
                .Count(inv => inv.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            int item3Queued = item3Mock.Invocations
                .Count(inv => inv.Method.Name == nameof(IEventMonitoredItem.QueueEvent));

            Assert.That(item1Queued + item2Queued + item3Queued, Is.EqualTo(eventCount * 3),
                "Every event must be delivered to every monitored item.");
            Assert.That(item1Queued, Is.EqualTo(eventCount));
            Assert.That(item2Queued, Is.EqualTo(eventCount));
            Assert.That(item3Queued, Is.EqualTo(eventCount));
        }

        /// <summary>
        /// Verifies that a non-Server node can opt into multi-consumer handling
        /// via the <c>enableMultipleEventConsumers</c> constructor parameter.
        /// </summary>
        [Test]
        public async Task NonServerNodeOptInMultiConsumerAllEventsDeliveredAsync()
        {
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId("CustomNotifier", 2),
                BrowseName = new QualifiedName("CustomNotifier", 2)
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<IEventMonitoredItem> item1Mock = CreateEventMonitoredItemMock(1u);
            Mock<IEventMonitoredItem> item2Mock = CreateEventMonitoredItemMock(2u);

            // Opt in via constructor parameter
            var monitoredNode = new MonitoredNode2(
                nodeManagerMock.Object, serverMock.Object, node,
                enableMultipleEventConsumers: true);
            monitoredNode.Add(item1Mock.Object);
            monitoredNode.Add(item2Mock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            BaseEventState BuildEvent()
            {
                var ev = new BaseEventState(null);
                ev.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = ObjectTypeIds.GeneralModelChangeEventType };
                ev.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = node.NodeId };
                return ev;
            }

            const int eventCount = 10;
            for (int i = 0; i < eventCount; i++)
            {
                await monitoredNode.OnReportEventAsync(context, node, BuildEvent()).ConfigureAwait(false);
            }

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            int item1Queued = item1Mock.Invocations
                .Count(inv => inv.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            int item2Queued = item2Mock.Invocations
                .Count(inv => inv.Method.Name == nameof(IEventMonitoredItem.QueueEvent));

            Assert.That(item1Queued + item2Queued, Is.EqualTo(eventCount * 2),
                "Every event must be delivered to every monitored item.");
            Assert.That(item1Queued, Is.EqualTo(eventCount));
            Assert.That(item2Queued, Is.EqualTo(eventCount));
        }

        /// <summary>
        /// Verifies that a non-Server node without opt-in does NOT create
        /// additional consumer tasks (single-reader channel).
        /// </summary>
        [Test]
        public async Task NonServerNodeNoOptInSingleConsumerAsync()
        {
            var node = new BaseObjectState(null)
            {
                NodeId = new NodeId("RegularNode", 2),
                BrowseName = new QualifiedName("RegularNode", 2)
            };

            var nodeManagerMock = new Mock<IAsyncNodeManager>();
            nodeManagerMock
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<ServiceResult>(ServiceResult.Good));

            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Auditing).Returns(false);

            Mock<IEventMonitoredItem> item1Mock = CreateEventMonitoredItemMock(1u);
            Mock<IEventMonitoredItem> item2Mock = CreateEventMonitoredItemMock(2u);

            // Default: no multi-consumer
            var monitoredNode = new MonitoredNode2(
                nodeManagerMock.Object, serverMock.Object, node);
            monitoredNode.Add(item1Mock.Object);
            monitoredNode.Add(item2Mock.Object);

            ISystemContext context = new Mock<ISystemContext>().Object;

            BaseEventState BuildEvent()
            {
                var ev = new BaseEventState(null);
                ev.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = ObjectTypeIds.GeneralModelChangeEventType };
                ev.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(ev) { Value = node.NodeId };
                return ev;
            }

            const int eventCount = 10;
            for (int i = 0; i < eventCount; i++)
            {
                await monitoredNode.OnReportEventAsync(context, node, BuildEvent()).ConfigureAwait(false);
            }

            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // Events still delivered to all items (single consumer handles all)
            int item1Queued = item1Mock.Invocations
                .Count(inv => inv.Method.Name == nameof(IEventMonitoredItem.QueueEvent));
            int item2Queued = item2Mock.Invocations
                .Count(inv => inv.Method.Name == nameof(IEventMonitoredItem.QueueEvent));

            Assert.That(item1Queued + item2Queued, Is.EqualTo(eventCount * 2),
                "Every event must be delivered to every monitored item.");
        }

        /// <summary>
        /// An awaitable stand-in for <see cref="ManualResetEventSlim"/>.
        /// </summary>
        /// <remarks>
        /// These tests wait for work performed by a consumer task, which needs
        /// a thread-pool thread of its own. Blocking a thread-pool thread to
        /// wait for it starves the pool once enough fixtures run in parallel,
        /// and the wait then expires rather than the work being late - that is
        /// what made <c>Remove_EventMonitoredItem_DropsCacheEntries</c> time
        /// out on loaded CI runners and pass on re-run. Awaiting occupies no
        /// thread, so the test observes the real timing instead of competing
        /// with it.
        /// </remarks>
        private sealed class AsyncSignal
        {
            /// <summary>
            /// Releases everyone waiting on this signal.
            /// </summary>
            public void Set()
            {
                m_source.TrySetResult(true);
            }

            /// <summary>
            /// Arms the signal again for the next wait.
            /// </summary>
            public void Reset()
            {
                m_source = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            /// <summary>
            /// Waits for the signal, returning false when it does not arrive in
            /// time rather than throwing, to match the assertions here.
            /// </summary>
            public async Task<bool> WaitAsync(TimeSpan timeout)
            {
                Task signalled = m_source.Task;
                using var cts = new CancellationTokenSource();
                Task completed = await Task
                    .WhenAny(signalled, Task.Delay(timeout, cts.Token))
                    .ConfigureAwait(false);
                if (completed == signalled)
                {
                    cts.Cancel();
                    return true;
                }
                return false;
            }

            private TaskCompletionSource<bool> m_source = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static readonly ArrayOf<int> s_indexRangeInitialValue =
            new(new[] { 0, 1, 2, 3, 4 });

        private static readonly ArrayOf<int> s_indexRangeShrunkValue =
            new(new[] { 0, 1 });

        private static readonly ArrayOf<int> s_indexRangeExpectedSlice =
            new(new[] { 2, 3, 4 });

        /// <summary>
        /// A new sample attempted after source notification finalization is rejected before reading or enqueueing.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FinalizedSourceRejectsNewSampleWithoutEnqueueAsync(bool stateChange)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var manager = new Mock<IAsyncNodeManager>();
                manager.Setup(value => value.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(), It.IsAny<NodeId>(), It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>())).Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [manager.Object]);
                int reads = 0;
                int sampledValue = 555;
                var node = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId("FinalizedSample", 1),
                    DataType = DataTypeIds.Int32,
                    Value = 555,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    ValueSource = new CallbackValueSource((_, _, _) =>
                    {
                        reads++;
                        return new ValueTask<ValueReadResult>(new ValueReadResult(
                            new Variant(sampledValue), StatusCodes.Good, DateTimeUtc.Now));
                    }
                )};
                using var item = new DataChangeMonitoredItem(
                    server.Object, manager.Object, new NodeHandle { NodeId = node.NodeId, Node = node },
                    1, 2, new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value },
                    DiagnosticsMasks.All, TimestampsToReturn.Both, MonitoringMode.Reporting,
                    3, null, new MonitoringFilter(), null, 0, 10, true, 0);
                await using var monitored = new MonitoredNode2(manager.Object, server.Object, node);
                monitored.Add((ISampledDataChangeMonitoredItem)item);
                await monitored.QueueValueAsync(server.Object.DefaultSystemContext, node, item).ConfigureAwait(false);
                using var context = new OperationContext(item);
                var notifications = new Queue<MonitoredItemNotification>();
                var diagnostics = new Queue<DiagnosticInfo>();
                item.Publish(context, notifications, diagnostics, 10,
                    server.Object.Telemetry.CreateLogger<MonitoredItem>());
                Assert.That(notifications, Has.Count.EqualTo(1), "The fixture must accept a live source sample.");
                Assert.That(notifications.Dequeue().Value.WrappedValue, Is.EqualTo(new Variant(555)));
                Assert.That(reads, Is.EqualTo(1));

                await ((IDynamicNodeManagerHost)master).FinalizeRetiredGenerationNotificationsAsync(
                    manager.Object, CancellationToken.None).ConfigureAwait(false);
                NodeManagerGeneration generation = master.Generations.GetOrCreate(manager.Object);
                Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
                Assert.That(NodeManagerEventSources.TryCaptureItemEmission(
                    server.Object, manager.Object, generation.Reference, out var rejected), Is.False);
                Assert.That(rejected, Is.Null);
                node.Value = 777;
                sampledValue = 777;
                manager.Invocations.Clear();

                if (stateChange)
                {
                    await monitored.OnMonitoredNodeChangedAsync(
                        server.Object.DefaultSystemContext, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
                }
                else
                {
                    await monitored.QueueValueAsync(
                        server.Object.DefaultSystemContext, node, item).ConfigureAwait(false);
                }
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
                item.Publish(context, notifications, diagnostics, 10,
                    server.Object.Telemetry.CreateLogger<MonitoredItem>());

                Assert.That(notifications, Is.Empty, "The newly attempted value must never reach the item queue.");
                Assert.That(reads, Is.EqualTo(1), "Finalization rejects the new sample before reading its value.");
                Assert.That(manager.Invocations, Is.Empty, "A rejected sample must not begin authorization.");
                Assert.That(generation.Gate.ActiveCount, Is.Zero);
            }
        }
    }
}
