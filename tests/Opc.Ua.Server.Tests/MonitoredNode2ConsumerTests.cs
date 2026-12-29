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

        private sealed class Observer : IPublishedValueObserver
        {
            public ISystemContext Context { get; } = new Mock<ISystemContext>().Object;

            public List<Variant> Values { get; } = [];

            public object? OnValuePublishing(BaseVariableState variable, DataValue value, long order)
            {
                Values.Add(value.WrappedValue);
                return null;
            }

            public void OnValuePublished(object publication, bool failed)
            {
            }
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

        private static Mock<IAsyncNodeManager> CreateNodeManager()
        {
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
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
