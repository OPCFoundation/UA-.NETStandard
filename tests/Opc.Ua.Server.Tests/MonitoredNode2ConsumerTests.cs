// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Tests.Alarms;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The notification consumer loop of a monitored node starts with the first notification,
    /// so monitored nodes of short-lived items never start one.
    /// </summary>
    [TestFixture]
    [Category("MonitoredNode")]
    public class MonitoredNode2ConsumerTests
    {
        /// <summary>
        /// Adding and removing items starts no consumer loop; the first value change starts it
        /// and its notification is delivered.
        /// </summary>
        [Test]
        public async Task ConsumerLoopStartsWithTheFirstNotificationAsync()
        {
            BaseDataVariableState node = CreateNode();
            Mock<ISampledDataChangeMonitoredItem> item = CreateItem(1);
            var monitoredNode = new MonitoredNode2(CreateNodeManager().Object, new Mock<IServerInternal>().Object, node);
            try
            {
                monitoredNode.Add(item.Object);
                Assert.That(HasConsumer(monitoredNode), Is.False, "Adding an item must not start the consumer loop.");

                await monitoredNode.OnMonitoredNodeChangedAsync(
                    new Mock<ISystemContext>().Object, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
                Assert.That(HasConsumer(monitoredNode), Is.True, "The first notification starts the consumer loop.");
            }
            finally
            {
                await monitoredNode.DisposeAsync().ConfigureAwait(false);
            }

            Assert.That(
                item.Invocations.Count(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue)),
                Is.EqualTo(1));
        }

        /// <summary>
        /// A monitored node without notifications drains, waits for pending notifications and
        /// disposes without a consumer loop, and later notifications are refused.
        /// </summary>
        [Test]
        public async Task MonitoredNodeWithoutNotificationsDrainsAndDisposesWithoutConsumerAsync()
        {
            BaseDataVariableState node = CreateNode();
            Mock<ISampledDataChangeMonitoredItem> item = CreateItem(1);
            var monitoredNode = new MonitoredNode2(CreateNodeManager().Object, new Mock<IServerInternal>().Object, node);
            monitoredNode.Add(item.Object);

            await monitoredNode.DrainAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await monitoredNode.WaitForPendingNotificationsAsync(CancellationToken.None).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await monitoredNode.OnMonitoredNodeChangedAsync(
                new Mock<ISystemContext>().Object, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            monitoredNode.Dispose();

            Assert.That(HasConsumer(monitoredNode), Is.False, "A drained node must not start the consumer loop.");
            Assert.That(
                item.Invocations.Count(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue)),
                Is.Zero);
        }

        /// <summary>
        /// Disposing a monitored node whose consumer loop runs stops the loop.
        /// </summary>
        [Test]
        public async Task DisposeStopsAStartedConsumerLoopAsync()
        {
            BaseDataVariableState node = CreateNode();
            var monitoredNode = new MonitoredNode2(CreateNodeManager().Object, new Mock<IServerInternal>().Object, node);
            monitoredNode.Add(CreateItem(1).Object);
            await monitoredNode.OnMonitoredNodeChangedAsync(
                new Mock<ISystemContext>().Object, node, NodeStateChangeMasks.Value).ConfigureAwait(false);
            Task consumer = ConsumerTask(monitoredNode)!;

            monitoredNode.Dispose();

            await consumer.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(consumer.IsCompleted, Is.True);
        }

        /// <summary>
        /// A monitored item and an alarm get the same value of a source that returns another one for each read.
        /// </summary>
        [TestCase(AccessLevels.CurrentRead)]
        [TestCase(AccessLevels.None)]
        public async Task ObserverGetsTheValueOfTheMonitoredItemsAsync(byte accessLevel)
        {
            BaseDataVariableState node = CreateNode();
            node.UserAccessLevel = accessLevel;
            int reads = 0;
            node.ValueSource = VariableValueSource.Callback(
                (ValueReadHandler)((NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    value = new Variant(++reads);
                    return ServiceResult.Good;
                }),
                null);
            var observer = new Observer();
            node.AddValueObserver(observer);
            Mock<ISampledDataChangeMonitoredItem> item = CreateItem(1);
            // An unknown session, such as a mock, gets no values.
            item.Setup(m => m.Session).Returns(RuntimeSessions.Create(item.Object.EffectiveIdentity));
            var monitoredNode = new MonitoredNode2(CreateNodeManager().Object, new Mock<IServerInternal>().Object, node);
            try
            {
                monitoredNode.Add(item.Object);
                node.Value = 7;
                await node.ClearChangeMasksAsync(observer.Context, false).ConfigureAwait(false);
                await monitoredNode.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await monitoredNode.DisposeAsync().ConfigureAwait(false);
            }

            var queued = (DataValue)item.Invocations
                .Single(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue)).Arguments[0]!;
            Assert.That(reads, Is.EqualTo(1));
            Assert.That(observer.Values, Is.EqualTo(new[] { new Variant(1) }));
            if (accessLevel == AccessLevels.CurrentRead)
            {
                Assert.That(queued.WrappedValue, Is.EqualTo(new Variant(1)));
            }
            else
            {
                Assert.That(queued.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            }
        }

        /// <summary>
        /// An alarm reports its event after the consumer gave the value to the monitored item, not when the value
        /// is queued.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AlarmWaitsUntilTheMonitoredItemHasTheValueAsync(bool reported)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Alarm", 1))
                .WithLimits(highHigh: 90, high: 70)
                .MonitorVariable(manager.Input)
                .EvaluateLimits();
            await manager.StartAsync().ConfigureAwait(false);
            var permission = new TaskCompletionSource<ServiceResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<IAsyncNodeManager> nodeManager = CreateNodeManager(new ValueTask<ServiceResult>(permission.Task));
            Mock<ISampledDataChangeMonitoredItem> item = CreateItem(1);
            item.Setup(m => m.Session).Returns(RuntimeSessions.Create(item.Object.EffectiveIdentity));
            int eventsBeforeValue = -1;
            item.Setup(m => m.QueueValue(It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult>()))
                .Callback(() => eventsBeforeValue = manager.Events.Count);
            var monitoredNode = new MonitoredNode2(
                nodeManager.Object, new Mock<IServerInternal>().Object, manager.Input);
            try
            {
                monitoredNode.Add(item.Object);
                await PublishAsync(manager, monitoredNode, reported).ConfigureAwait(false);

                await Task.Delay(100).ConfigureAwait(false);
                Assert.That(manager.Events, Is.Empty, "the item does not have the value yet");
                permission.SetResult(ServiceResult.Good);

                Assert.That(() => manager.Events.Count, Is.EqualTo(1).After(10_000, 10));
                Assert.That(eventsBeforeValue, Is.Zero);
            }
            finally
            {
                await monitoredNode.DisposeAsync().ConfigureAwait(false);
            }
            await manager.DeleteAddressSpaceAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Values that a disposed monitored node drops do not stop the evaluation.
        /// </summary>
        [Test]
        public async Task DisposedMonitoredNodeReleasesTheValuesAsync()
        {
            BaseDataVariableState node = CreateNode();
            var observer = new Observer();
            node.AddValueObserver(observer);
            var never = new TaskCompletionSource<ServiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var monitoredNode = new MonitoredNode2(
                CreateNodeManager(new ValueTask<ServiceResult>(never.Task)).Object,
                new Mock<IServerInternal>().Object,
                node);
            Mock<ISampledDataChangeMonitoredItem> item = CreateItem(1);
            item.Setup(m => m.Session).Returns(RuntimeSessions.Create(item.Object.EffectiveIdentity));
            monitoredNode.Add(item.Object);
            for (int i = 1; i <= 3; i++)
            {
                node.Value = i;
                await node.ClearChangeMasksAsync(observer.Context, false).ConfigureAwait(false);
            }
            Assert.That(observer.Published, Is.Zero);

            monitoredNode.Dispose();
            never.SetResult(ServiceResult.Good);

            Assert.That(() => observer.Published, Is.EqualTo(3).After(10_000, 10));
        }

        /// <summary>
        /// The read middleware runs once for the alarm and the monitored items when a source reports a value; the
        /// access of the subscriber is checked.
        /// </summary>
        [TestCase(AccessLevels.CurrentRead)]
        [TestCase(AccessLevels.None)]
        public async Task MiddlewareRunsOnceForAReportedValueAsync(byte accessLevel)
        {
            BaseDataVariableState node = CreateNode();
            node.UserAccessLevel = accessLevel;
            node.UseMiddleware(new CountingMiddleware());
            var observer = new Observer();
            node.AddValueObserver(observer);
            Mock<ISampledDataChangeMonitoredItem> item = CreateItem(1);
            item.Setup(m => m.Session).Returns(RuntimeSessions.Create(item.Object.EffectiveIdentity));
            var monitoredNode = new MonitoredNode2(CreateNodeManager().Object, new Mock<IServerInternal>().Object, node);
            try
            {
                monitoredNode.Add(item.Object);
                await ReportAsync(monitoredNode, node, new Variant(100), observer.Context).ConfigureAwait(false);
                await monitoredNode.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await monitoredNode.DisposeAsync().ConfigureAwait(false);
            }

            var queued = (DataValue)item.Invocations
                .Single(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue)).Arguments[0]!;
            Assert.That(observer.Values, Is.EqualTo(new[] { new Variant(101) }));
            if (accessLevel == AccessLevels.CurrentRead)
            {
                Assert.That(queued.WrappedValue, Is.EqualTo(new Variant(101)));
            }
            else
            {
                Assert.That(queued.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            }
        }

        private static async Task PublishAsync(AlarmTestManager manager, MonitoredNode2 monitoredNode, bool reported)
        {
            if (reported)
            {
                await ReportAsync(monitoredNode, manager.Input, new Variant(75.0), manager.SystemContext)
                    .ConfigureAwait(false);
            }
            else
            {
                manager.Write(manager.Input, new Variant(75.0));
            }
        }

        private static ValueTask ReportAsync(
            MonitoredNode2 monitoredNode, BaseVariableState variable, Variant value, ISystemContext context)
        {
            var sink = new Mock<IMonitoringSink>();
            sink.Setup(s => s.OnValueChangedAsync(
                    It.IsAny<MonitoredValue>(), It.IsAny<DataValue>(), It.IsAny<CancellationToken>()))
                .Returns((MonitoredValue _, DataValue v, CancellationToken ct) =>
                    monitoredNode.OnValueReportedAsync(context, variable, v, ct));
            var monitored = new MonitoredValue(variable, null, sink.Object);
            monitored.SetMonitored(true);
            return monitored.ReportAsync(new DataValue(value));
        }

        /// <summary>
        /// A client that may read the variable gets the value of the alarm if the publishing context may not read
        /// it: the source is not read again.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task AuthorizedClientGetsTheObservedValueAsync(bool authorized)
        {
            BaseDataVariableState node = CreateNode();
            int reads = 0;
            node.ValueSource = VariableValueSource.Callback(
                (ValueReadHandler)((NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    value = new Variant(++reads);
                    return ServiceResult.Good;
                }),
                null);
            var observer = new Observer();
            node.OnReadUserAccessLevel = (ISystemContext context, NodeState _, ref byte value) =>
            {
                value = authorized && !ReferenceEquals(context, observer.Context)
                    ? AccessLevels.CurrentRead
                    : AccessLevels.None;
                return ServiceResult.Good;
            };
            node.AddValueObserver(observer);
            Mock<ISampledDataChangeMonitoredItem> item = CreateItem(1);
            item.Setup(m => m.Session).Returns(RuntimeSessions.Create(item.Object.EffectiveIdentity));
            var monitoredNode = new MonitoredNode2(CreateNodeManager().Object, new Mock<IServerInternal>().Object, node);
            try
            {
                monitoredNode.Add(item.Object);
                node.Value = 7;
                await node.ClearChangeMasksAsync(observer.Context, false).ConfigureAwait(false);
                await monitoredNode.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await monitoredNode.DisposeAsync().ConfigureAwait(false);
            }

            var queued = (DataValue)item.Invocations
                .Single(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue)).Arguments[0]!;
            Assert.That(reads, Is.EqualTo(1));
            Assert.That(observer.Values, Is.EqualTo(new[] { new Variant(1) }));
            if (authorized)
            {
                Assert.That(queued.WrappedValue, Is.EqualTo(new Variant(1)));
            }
            else
            {
                Assert.That(queued.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            }
        }

        /// <summary>
        /// The middleware decides for the subscriber itself if the publishing context may not read the variable, not
        /// the result it returned for the alarm.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task MiddlewareDecidesForTheSubscriberAsync(bool reported, bool denies)
        {
            BaseDataVariableState node = CreateNode();
            int reads = 0;
            node.ValueSource = VariableValueSource.Callback(
                (ValueReadHandler)((NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    reads++;
                    value = new Variant(7);
                    return ServiceResult.Good;
                }),
                null);
            var observer = new Observer();
            node.OnReadUserAccessLevel = (ISystemContext context, NodeState _, ref byte value) =>
            {
                value = ReferenceEquals(context, observer.Context) ? AccessLevels.None : AccessLevels.CurrentRead;
                return ServiceResult.Good;
            };
            node.UseMiddleware(new SubscriberMiddleware(observer.Context, denies));
            node.AddValueObserver(observer);
            Mock<ISampledDataChangeMonitoredItem> item = CreateItem(1);
            item.Setup(m => m.Session).Returns(RuntimeSessions.Create(item.Object.EffectiveIdentity));
            var monitoredNode = new MonitoredNode2(CreateNodeManager().Object, new Mock<IServerInternal>().Object, node);
            try
            {
                monitoredNode.Add(item.Object);
                if (reported)
                {
                    await ReportAsync(monitoredNode, node, new Variant(7), observer.Context).ConfigureAwait(false);
                }
                else
                {
                    node.Value = 7;
                    await node.ClearChangeMasksAsync(observer.Context, false).ConfigureAwait(false);
                }
                await monitoredNode.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await monitoredNode.DisposeAsync().ConfigureAwait(false);
            }

            var queued = (DataValue)item.Invocations
                .Single(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue)).Arguments[0]!;
            Assert.That(reads, Is.EqualTo(reported ? 0 : 1), "the source is read once for both");
            Assert.That(observer.Values, Is.EqualTo(new[] { new Variant(7) }));
            if (denies)
            {
                Assert.That(queued.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
                Assert.That(queued.WrappedValue.IsNull, Is.True, "the value is not disclosed");
            }
            else
            {
                Assert.That(queued.WrappedValue, Is.EqualTo(new Variant(-7)), "the value for this subscriber");
            }
        }

        /// <summary>
        /// A monitored item that fails does not keep an alarm from evaluating the value: one client could suppress
        /// the alarm for all others.
        /// </summary>
        [Test]
        public async Task FailingItemDoesNotFailThePublicationAsync()
        {
            BaseDataVariableState node = CreateNode();
            var observer = new Observer();
            node.AddValueObserver(observer);
            int thrown = 0;
            Mock<ISampledDataChangeMonitoredItem> failing = CreateItem(1);
            failing
                .Setup(m => m.QueueValue(It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult>()))
                .Callback(() => thrown++)
                .Throws(new InvalidOperationException("item"));
            Mock<ISampledDataChangeMonitoredItem> other = CreateItem(2);
            var monitoredNode = new MonitoredNode2(CreateNodeManager().Object, new Mock<IServerInternal>().Object, node);
            try
            {
                monitoredNode.Add(failing.Object);
                monitoredNode.Add(other.Object);
                node.Value = 7;
                await node.ClearChangeMasksAsync(observer.Context, false).ConfigureAwait(false);
                await monitoredNode.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.That(() => observer.Published, Is.EqualTo(1).After(5000, 10));
            }
            finally
            {
                await monitoredNode.DisposeAsync().ConfigureAwait(false);
            }

            Assert.That(thrown, Is.EqualTo(1));
            Assert.That(observer.Failed, Is.Zero, "the value is evaluated");
            foreach (Mock<ISampledDataChangeMonitoredItem> item in new[] { failing, other })
            {
                Assert.That(
                    item.Invocations.Count(i => i.Method.Name == nameof(ISampledDataChangeMonitoredItem.QueueValue)),
                    Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Denies the value to every context but the one of the server, or negates it.
        /// </summary>
        private sealed class SubscriberMiddleware(ISystemContext server, bool denies) : AttributeMiddleware
        {
            public override ServiceResult? OnReading(in AttributeAccess access)
            {
                return denies && !IsServer(access) ? new ServiceResult(StatusCodes.BadUserAccessDenied) : null;
            }

            public override void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
            {
                if (!IsServer(access) && value.WrappedValue.TryGetValue(out int stored))
                {
                    value = new DataValue(new Variant(-stored), value.StatusCode, value.SourceTimestamp);
                }
            }

            private bool IsServer(in AttributeAccess access)
            {
                return ReferenceEquals(access.Context.SystemContext, server);
            }
        }

        /// <summary>
        /// Adds the number of its calls to the value.
        /// </summary>
        private sealed class CountingMiddleware : AttributeMiddleware
        {
            public override void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
            {
                if (value.WrappedValue.TryGetValue(out int stored))
                {
                    value = new DataValue(new Variant(stored + ++m_calls), value.StatusCode, value.SourceTimestamp);
                }
            }

            private int m_calls;
        }

        private sealed class Observer : IPublishedValueObserver
        {
            public ISystemContext Context { get; } = new Mock<ISystemContext>().Object;

            public List<Variant> Values { get; } = [];

            public object? OnValuePublishing(BaseVariableState variable, DataValue value, long order)
            {
                Values.Add(value.WrappedValue);
                return this;
            }

            public void OnValuePublished(object publication, bool failed)
            {
                if (failed)
                {
                    Interlocked.Increment(ref m_failed);
                }
                Interlocked.Increment(ref m_published);
            }

            public int Published => Volatile.Read(ref m_published);

            public int Failed => Volatile.Read(ref m_failed);

            private int m_published;
            private int m_failed;
        }

        private static bool HasConsumer(MonitoredNode2 monitoredNode)
        {
            return ConsumerTask(monitoredNode) != null;
        }

        private static Task? ConsumerTask(MonitoredNode2 monitoredNode)
        {
            object? consumer = typeof(MonitoredNode2)
                .GetField("m_consumer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(monitoredNode);
            return (Task?)consumer?.GetType().GetProperty("Task")!.GetValue(consumer);
        }

        private static BaseDataVariableState CreateNode()
        {
            return new BaseDataVariableState(null)
            {
                NodeId = new NodeId("consumerNode", 1),
                BrowseName = new QualifiedName("consumerNode", 1),
                DataType = DataTypeIds.Int32,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = 0
            };
        }

        private static Mock<IAsyncNodeManager> CreateNodeManager(ValueTask<ServiceResult> permission = default)
        {
            if (permission == default)
            {
                permission = new ValueTask<ServiceResult>(ServiceResult.Good);
            }
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(permission);
            return nodeManager;
        }

        private static Mock<ISampledDataChangeMonitoredItem> CreateItem(uint id)
        {
            var session = new Mock<ISession>();
            var identity = new Mock<IUserIdentity>();
            session.Setup(s => s.EffectiveIdentity).Returns(identity.Object);

            var item = new Mock<ISampledDataChangeMonitoredItem>();
            item.Setup(m => m.Id).Returns(id);
            item.Setup(m => m.AttributeId).Returns(Attributes.Value);
            item.Setup(m => m.IndexRange).Returns(NumericRange.Null);
            item.Setup(m => m.DataEncoding).Returns(QualifiedName.Null);
            item.Setup(m => m.Session).Returns(session.Object);
            item.Setup(m => m.EffectiveIdentity).Returns(identity.Object);
            return item;
        }
    }
}
