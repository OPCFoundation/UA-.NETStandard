// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that modifying sampled monitored items keeps every item in exactly one sampling group.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("SamplingGroup")]
    public sealed class SamplingGroupModifyRegressionTests
    {
        /// <summary>
        /// Verifies that an item pending addition leaves the group when a modification moves it elsewhere.
        /// </summary>
        [Test]
        public void ModifyMonitoringRemovesPendingAdditionThatNoLongerMatches()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(
                out MonitoredItemQueueFactory queueFactory);
            using (queueFactory)
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                using OperationContext context = CreateContext();
                using var group = new SamplingGroup(
                    server.Object, nodeManager.Object, Rates(), context, 500);
                using DataChangeMonitoredItem item = CreateItem(server.Object, nodeManager.Object, 1, 500);

                Assert.That(group.StartMonitoring(context, item.AsData()), Is.True);
                item.SetSamplingInterval(1000);

                Assert.That(group.ModifyMonitoring(context, item.AsData()), Is.False);
                Assert.That(group.ApplyChanges(), Is.True, "the moved item must not be sampled by the old group");
            }
        }

        /// <summary>
        /// Verifies that an item pending addition stays in the group when the modification still matches it.
        /// </summary>
        [Test]
        public void ModifyMonitoringKeepsPendingAdditionThatStillMatches()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(
                out MonitoredItemQueueFactory queueFactory);
            using (queueFactory)
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                using OperationContext context = CreateContext();
                using var group = new SamplingGroup(
                    server.Object, nodeManager.Object, Rates(), context, 500);
                using DataChangeMonitoredItem item = CreateItem(server.Object, nodeManager.Object, 1, 500);

                Assert.That(group.StartMonitoring(context, item.AsData()), Is.True);
                item.SetSamplingInterval(450);

                Assert.That(group.ModifyMonitoring(context, item.AsData()), Is.True);
                Assert.That(item.SamplingInterval, Is.EqualTo(500));
                Assert.That(group.ApplyChanges(), Is.False);
                group.StopMonitoring(item.AsData());
                Assert.That(group.ApplyChanges(), Is.True);
            }
        }

        /// <summary>
        /// Verifies that two modifications of one item before the changes are applied leave no orphaned
        /// sampling group behind once the item is deleted.
        /// </summary>
        [Test]
        public void RepeatedModifyBeforeApplyLeavesNoOrphanedGroup()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(
                out MonitoredItemQueueFactory queueFactory);
            using (queueFactory)
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                using OperationContext context = CreateContext();
                using var manager = new SamplingGroupManager(
                    server.Object, nodeManager.Object, 10, 10, Rates());
                using DataChangeMonitoredItem item = CreateItem(server.Object, nodeManager.Object, 1, 100);
                manager.StartMonitoring(context, item.AsData());
                manager.ApplyChanges();

                item.SetSamplingInterval(500);
                manager.ModifyMonitoring(context, item.AsData());
                item.SetSamplingInterval(1000);
                manager.ModifyMonitoring(context, item.AsData());
                manager.ApplyChanges();

                Assert.That(manager.SamplingGroupCount, Is.EqualTo(1), "the item must be sampled by one group only");

                manager.StopMonitoring(item.AsData());
                manager.ApplyChanges();

                Assert.That(manager.SamplingGroupCount, Is.Zero, "no group may keep sampling the deleted item");
            }
        }

        /// <summary>
        /// Verifies that modifying an item away from its group and back again before the changes are applied
        /// keeps it in its original group.
        /// </summary>
        [Test]
        public void ModifyAwayAndBackBeforeApplyKeepsItemSampled()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(
                out MonitoredItemQueueFactory queueFactory);
            using (queueFactory)
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                using OperationContext context = CreateContext();
                using var manager = new SamplingGroupManager(
                    server.Object, nodeManager.Object, 10, 10, Rates());
                using DataChangeMonitoredItem item = CreateItem(server.Object, nodeManager.Object, 1, 100);
                manager.StartMonitoring(context, item.AsData());
                manager.ApplyChanges();

                item.SetSamplingInterval(500);
                manager.ModifyMonitoring(context, item.AsData());
                item.SetSamplingInterval(100);
                manager.ModifyMonitoring(context, item.AsData());
                manager.ApplyChanges();

                Assert.That(manager.SamplingGroupCount, Is.EqualTo(1), "the item must still be sampled");
                Assert.That(item.SamplingInterval, Is.EqualTo(100));

                manager.StopMonitoring(item.AsData());
                manager.ApplyChanges();

                Assert.That(manager.SamplingGroupCount, Is.Zero);
            }
        }

        /// <summary>
        /// Verifies that a modify requesting queue size 0 revises a data item to the default queue size 1
        /// instead of keeping the previous queue size (Part 4 7.21).
        /// </summary>
        [Test]
        public void ModifyWithQueueSizeZeroRevisesToOne()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(
                out MonitoredItemQueueFactory queueFactory);
            using (queueFactory)
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                using OperationContext context = CreateContext();
                using var manager = new SamplingGroupManager(
                    server.Object, nodeManager.Object, 100, 100, Rates());
                using DataChangeMonitoredItem item = CreateItem(server.Object, nodeManager.Object, 1, 100, queueSize: 10);
                manager.StartMonitoring(context, item.AsData());
                manager.ApplyChanges();
                Assert.That(item.QueueSize, Is.EqualTo(10));

                ServiceResult result = manager.ModifyMonitoredItem(
                    context,
                    TimestampsToReturn.Both,
                    item.AsData(),
                    new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = item.Id,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = 1,
                            SamplingInterval = 100,
                            QueueSize = 0,
                            DiscardOldest = true
                        }
                    },
                    null!,
                    null!,
                    revisedSamplingInterval: 100)!;

                Assert.That(ServiceResult.IsGood(result), Is.True);
                Assert.That(item.QueueSize, Is.EqualTo(1));

                manager.StopMonitoring(item.AsData());
                manager.ApplyChanges();
            }
        }

        private static List<SamplingRateGroup> Rates()
        {
            return [new SamplingRateGroup(100, 100, 9)];
        }

        private static OperationContext CreateContext()
        {
            var session = new Mock<ISession>();
            session.SetupGet(value => value.Id).Returns(new NodeId(1));
            return new OperationContext(
                new RequestHeader(), null!, RequestType.CreateMonitoredItems, RequestLifetime.None, session.Object);
        }

        private static DataChangeMonitoredItem CreateItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            uint id,
            double samplingInterval,
            uint queueSize = 1)
        {
            return new DataChangeMonitoredItem(
                server,
                nodeManager,
                new NodeHandle(),
                subscriptionId: 1,
                id,
                new ReadValueId { NodeId = new NodeId(id, 1), AttributeId = Attributes.Value },
                DiagnosticsMasks.None,
                TimestampsToReturn.Both,
                MonitoringMode.Reporting,
                clientHandle: id,
                originalFilter: null,
                filterToUse: null,
                range: null,
                samplingInterval,
                queueSize,
                discardOldest: true,
                sourceSamplingInterval: 1);
        }
    }
}
