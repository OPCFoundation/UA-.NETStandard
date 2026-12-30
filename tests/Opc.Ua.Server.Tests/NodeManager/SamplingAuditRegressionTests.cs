// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    [TestFixture]
    public sealed class SamplingAuditRegressionTests
    {
        [TestCase(0, 100)]
        [TestCase(50, 100)]
        [TestCase(100, 100)]
        [TestCase(250, 250)]
        public void SamplingGroupsCanLowerCreatedIntervals(double requested, double revised)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (OperationContext operation = CreateContext())
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                var configuration = new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration()
                };
                using var manager = new SamplingGroupMonitoredItemManager(
                    nodeManager.Object, server.Object, configuration);
                ServerSystemContext context = server.Object.DefaultSystemContext.Copy(operation);
                var node = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId(1, 1),
                    MinimumSamplingInterval = 100
                };
                ISampledDataChangeMonitoredItem item = manager.CreateMonitoredItem(
                    server.Object, nodeManager.Object, context, new NodeHandle { Node = node },
                    1, 500, DiagnosticsMasks.None, TimestampsToReturn.Both,
                    new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value },
                        MonitoringMode = MonitoringMode.Disabled,
                        RequestedParameters = new MonitoringParameters { SamplingInterval = 1000, QueueSize = 1 }
                    },
                    new Range(), new DataChangeFilter(), 1000, 1, false,
                    new MonitoredItemIdFactory(), (_, _, current) => current);
                double sourceMinimum = item.MinimumSamplingInterval;

                ServiceResult error = manager.ModifyMonitoredItem(
                    context, DiagnosticsMasks.None, TimestampsToReturn.Both,
                    new DataChangeFilter(), new Range(), revised, 1, item,
                    new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = item.Id,
                        RequestedParameters = new MonitoringParameters { SamplingInterval = requested, QueueSize = 1 }
                    })!;

                Assert.Multiple(() =>
                {
                    Assert.That(sourceMinimum, Is.EqualTo(100));
                    Assert.That(ServiceResult.IsGood(error), Is.True);
                    Assert.That(item.SamplingInterval, Is.EqualTo(revised));
                });
            }
        }

        [Test]
        public async Task NonFiniteIntervalWithDiscreteRateGroupDoesNotSpinAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (OperationContext context = CreateContext())
            {
                var nodeManager = new Mock<IAsyncNodeManager>();
                var item = new Mock<ISampledDataChangeMonitoredItem>();
                item.SetupGet(value => value.MonitoredItemType).Returns(MonitoredItemTypeMask.DataChange);
                item.SetupGet(value => value.MonitoringMode).Returns(MonitoringMode.Reporting);
                item.SetupGet(value => value.SamplingInterval).Returns(double.NaN);
                var adjusting = Task.Run(() =>
                {
                    using var group = new SamplingGroup(
                        server.Object, nodeManager.Object, [new SamplingRateGroup(100, 0, 1)], context, double.NaN);
                    Assert.That(group.StartMonitoring(context, item.Object), Is.True);
                    item.Verify(value => value.SetSamplingInterval(100), Times.Once);
                });
                await adjusting.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }

        [Test]
        public void NativeSnapshotRetainsCapturedMembership()
        {
            IMonitoredItem item = Mock.Of<IMonitoredItem>();
            var membership = new ConcurrentDictionary<uint, IMonitoredItem>();
            membership[1] = item;
            var monitoredItems = new Mock<IMonitoredItemManager>();
            monitoredItems.SetupGet(value => value.MonitoredItems).Returns(membership);
            IReadOnlyList<IMonitoredItem> snapshot = monitoredItems.Object.CaptureMonitoredItems(null);
            membership.Clear();

            Assert.That(snapshot, Is.EqualTo(new[] { item }));
        }

        private static OperationContext CreateContext()
        {
            var session = new Mock<ISession>();
            session.SetupGet(value => value.Id).Returns(new NodeId(1));
            return new OperationContext(
                new RequestHeader(), null!, RequestType.CreateMonitoredItems, RequestLifetime.None, session.Object);
        }
    }
}
