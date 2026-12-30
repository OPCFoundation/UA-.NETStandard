// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Server.Tests;
using Opc.Ua.Tests;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class MonitoredItemShimTests
    {
        [Test]
        public void DataChangeMembersForwardToTheDataChangeItem()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queues = new MonitoredItemQueueFactory(telemetry);
            using DataChangeMonitoredItem dataChange = CreateItem(telemetry, queues);
            MonitoredItem item = dataChange;

            item.AlwaysReportUpdates = true;
            ReadValueId readValueId = item.GetReadValueId();

            Assert.Multiple(() =>
            {
                Assert.That(dataChange.AlwaysReportUpdates, Is.True);
                Assert.That(item.AlwaysReportUpdates, Is.True);
                Assert.That(readValueId.NodeId, Is.EqualTo(new NodeId(1)));
                Assert.That(readValueId.AttributeId, Is.EqualTo(Attributes.Value));
                Assert.That(item.IndexRange, Is.EqualTo(dataChange.IndexRange));
                Assert.That(item.DataEncoding, Is.EqualTo(dataChange.DataEncoding));
                Assert.That(item.DataChangeFilter, Is.SameAs(dataChange.DataChangeFilter));
                Assert.That(item.MinimumSamplingInterval, Is.EqualTo(dataChange.MinimumSamplingInterval));
                Assert.That(item.TimeToNextSample, Is.EqualTo(dataChange.TimeToNextSample));
                Assert.That(item.SamplingIntervalExpired(), Is.EqualTo(dataChange.SamplingIntervalExpired()));
            });
        }

        [Test]
        public void EventMembersOnADataChangeItemReturnDefaults()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queues = new MonitoredItemQueueFactory(telemetry);
            using DataChangeMonitoredItem dataChange = CreateItem(telemetry, queues);
            MonitoredItem item = dataChange;

            item.QueueEvent(new Mock<IFilterTarget>().Object);

            Assert.That(item.EventFilter, Is.Null);
            Assert.That(item.MonitoringAllEvents, Is.False);
        }

        [Test]
        public void QueueValueQueuesOnTheDataChangeItem()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queues = new MonitoredItemQueueFactory(telemetry);
            using DataChangeMonitoredItem dataChange = CreateItem(telemetry, queues);
            MonitoredItem item = dataChange;
            int before = dataChange.ItemsInQueue;

            item.QueueValue(new DataValue(Variant.From(5)), null, true);

            Assert.That(dataChange.ItemsInQueue, Is.GreaterThan(before));
        }

        [Test]
        public void DataChangeMembersOnAnEventItemReturnDefaults()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queues = new MonitoredItemQueueFactory(telemetry);
            var filter = new EventFilter();
            using EventMonitoredItem eventItem = CreateEventItem(telemetry, queues, filter);
            MonitoredItem item = eventItem;

            item.AlwaysReportUpdates = true;
            item.SetSemanticsChanged();
            item.SetStructureChanged();
            item.QueueValue(new DataValue(Variant.From(5)), null);
            item.QueueValue(new DataValue(Variant.From(5)), null, true);

            Assert.Multiple(() =>
            {
                Assert.That(item.DataChangeFilter, Is.Null);
                Assert.That(item.IndexRange, Is.EqualTo(NumericRange.Null));
                Assert.That(item.DataEncoding, Is.EqualTo(QualifiedName.Null));
                Assert.That(item.AlwaysReportUpdates, Is.False);
                Assert.That(item.MinimumSamplingInterval, Is.Zero);
                Assert.That(item.TimeToNextSample, Is.EqualTo(int.MaxValue));
                Assert.That(item.SamplingIntervalExpired(), Is.False);
                Assert.That(item.EventFilter, Is.SameAs(eventItem.EventFilter));
                Assert.That(item.MonitoringAllEvents, Is.EqualTo(eventItem.MonitoringAllEvents));
                Assert.That(
                    () => item.WaitForValuePublicationAsync(
                        new Mock<ISession>().Object,
                        new DataValue(Variant.From(5)),
                        TimeSpan.FromSeconds(1)),
                    Throws.InstanceOf<NotSupportedException>());
            });
        }

        private static EventMonitoredItem CreateEventItem(
            ITelemetryContext telemetry,
            MonitoredItemQueueFactory queues,
            EventFilter filter)
        {
            return new EventMonitoredItem(
                CreateServer(telemetry, queues).Object,
                new Mock<IAsyncNodeManager>().Object,
                null!,
                1,
                2,
                new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.EventNotifier },
                DiagnosticsMasks.All,
                TimestampsToReturn.Server,
                MonitoringMode.Reporting,
                3,
                filter,
                filter,
                0,
                10,
                true);
        }

        private static DataChangeMonitoredItem CreateItem(
            ITelemetryContext telemetry,
            MonitoredItemQueueFactory queues)
        {
            return new DataChangeMonitoredItem(
                CreateServer(telemetry, queues).Object,
                new Mock<IAsyncNodeManager>().Object,
                null!,
                1,
                2,
                new ReadValueId { NodeId = new NodeId(1), AttributeId = Attributes.Value },
                DiagnosticsMasks.All,
                TimestampsToReturn.Server,
                MonitoringMode.Reporting,
                3,
                null,
                new MonitoringFilter(),
                null,
                1000,
                10,
                true,
                1000);
        }

        private static Mock<IServerInternal> CreateServer(
            ITelemetryContext telemetry,
            MonitoredItemQueueFactory queues)
        {
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.Setup(s => s.Telemetry).Returns(telemetry);
            server.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            server.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
            server.Setup(s => s.MonitoredItemQueueFactory).Returns(queues);
            server.Setup(s => s.SubscriptionStore).Returns(new Mock<ISubscriptionStore>().Object);
            var diagnostics = new Mock<IServerDiagnostics>();
            var capabilities = new Mock<IServerCapabilitiesRegistry>();
            var serverNodeManager = new Mock<IServerNodeManager>();
            serverNodeManager.Setup(m => m.Diagnostics).Returns(diagnostics.Object);
            serverNodeManager.Setup(m => m.Capabilities).Returns(capabilities.Object);
            server.Setup(s => s.ServerNodeManager).Returns(serverNodeManager.Object);
            server.Setup(s => s.Diagnostics).Returns(diagnostics.Object);
            server.Setup(s => s.Capabilities).Returns(capabilities.Object);
            return server;
        }
    }
}
