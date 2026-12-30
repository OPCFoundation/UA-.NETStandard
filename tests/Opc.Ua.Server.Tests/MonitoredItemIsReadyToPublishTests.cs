// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
// CA2000: test code; many disposables are ownership-transferred to test fixtures or short-lived,
// making CA2000 noisy without a real leak risk. Disabled file-level for the suite.
#pragma warning disable CA2000
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    [TestFixture]
    [Category("MonitoredItem")]
    [Parallelizable]
    public class MonitoredItemIsReadyToPublishTests
    {
        [Test]
        public void IsReadyToPublish_NotReady_ReturnsFalse()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using DataChangeMonitoredItem item = CreateMonitoredItem(telemetry);

            // Default state: not ready
            Assert.That(item.IsReadyToPublish, Is.False);
        }

        [Test]
        public void IsReadyToPublish_Ready_ReturnsTrue()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using DataChangeMonitoredItem item = CreateMonitoredItem(telemetry);

            // Queue a value to make it ready
            item.AsData().QueueValue(new DataValue(new Variant(1)), null);

            Assert.That(item.IsReadyToPublish, Is.True);
        }

        [Test]
        public void IsReadyToPublish_Disabled_ReturnsFalse()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using DataChangeMonitoredItem item = CreateMonitoredItem(telemetry);
            item.AsData().QueueValue(new DataValue(new Variant(1)), null);

            item.SetMonitoringMode(MonitoringMode.Disabled);

            Assert.That(item.IsReadyToPublish, Is.False);
        }

        [Test]
        public void IsReadyToPublish_SamplingMode_ReturnsFalse()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using DataChangeMonitoredItem item = CreateMonitoredItem(telemetry);
            item.AsData().QueueValue(new DataValue(new Variant(1)), null);

            item.SetMonitoringMode(MonitoringMode.Sampling);

            Assert.That(item.IsReadyToPublish, Is.False);
        }

        [Test]
        public void IsReadyToPublish_SamplingModeWithTrigger_ReturnsTrue()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using DataChangeMonitoredItem item = CreateMonitoredItem(telemetry);
            item.AsData().QueueValue(new DataValue(new Variant(1)), null);
            item.SetMonitoringMode(MonitoringMode.Sampling);

            // Triggering requires m_readyToPublish to be true, which it is after QueueValue
            bool triggered = item.SetTriggered();
            Assert.That(triggered, Is.True, "Should accept trigger");

            Assert.That(item.IsReadyToPublish, Is.True);
        }

        [Test]
        public void IsReadyToPublish_AggregateCalculator_ReturnsTrue_RegardlessOfReadyState()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var mockCalculator = new Mock<IAggregateCalculator>();
            mockCalculator.Setup(c => c.HasEndTimePassed(It.IsAny<DateTimeUtc>())).Returns(true);

            // Setup Aggregate Manager with a custom factory
            using ServerMockWrapper serverMockWrapper = CreateServerMock(telemetry);
            Mock<IServerInternal> serverMock = serverMockWrapper.Mock;

            using var aggregateManager = new AggregateManager(serverMock.Object);
            serverMock.Setup(s => s.AggregateManager).Returns(aggregateManager);

            var aggId = new NodeId(1234);
            aggregateManager.RegisterFactoryAsync(aggId, "TestAgg",
                (id, start, end, interval, stepped, config, tel) => mockCalculator.Object)
                .AsTask().GetAwaiter().GetResult();

            var filter = new ServerAggregateFilter
            {
                AggregateType = aggId,
                StartTime = DateTime.UtcNow,
                ProcessingInterval = 1000,
                AggregateConfiguration = new AggregateConfiguration()
            };

            using DataChangeMonitoredItem item = CreateMonitoredItem(
                telemetry,
                filterToUse: filter,
                serverMock: serverMockWrapper);

            // Even if no value is queued (m_readyToPublish is false), HasEndTimePassed is true
            Assert.That(item.IsReadyToPublish, Is.True);
        }

        [Test]
        public void IsReadyToPublish_WaitSourceSamplingInterval_ReturnsFalse()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            // Create item with sourceSamplingInterval = 0
            // logic: if (m_sourceSamplingInterval == 0) { check timestamp }
            using DataChangeMonitoredItem item = CreateMonitoredItem(telemetry, sourceSamplingInterval: 0);

            // First queue a value so m_readyToPublish = true
            item.AsData().QueueValue(new DataValue(new Variant(1)), null);

            // Set a large sampling interval so m_nextSamplingTime is in future
            item.SetSamplingInterval(5000);

            // Should be false because we are waiting
            Assert.That(item.IsReadyToPublish, Is.False);
        }

        [Test]
        public void IsReadyToPublish_WaitSourceSamplingInterval_Expired_ReturnsTrue()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using DataChangeMonitoredItem item = CreateMonitoredItem(telemetry, sourceSamplingInterval: 0);

            item.AsData().QueueValue(new DataValue(new Variant(1)), null);

            // Set sampling interval to 0.
            // Logic: m_nextSamplingTime = 0.
            // 0 > now is False.
            // So return True (Normal).
            item.SetSamplingInterval(0);

            Assert.That(item.IsReadyToPublish, Is.True);
        }

        // Helpers

        private sealed class ServerMockWrapper : IDisposable
        {
            public Mock<IServerInternal> Mock { get; set; } = null!;
            public MonitoredItemQueueFactory QueueFactory { get; set; } = null!;

            public void Dispose()
            {
                QueueFactory?.Dispose();
            }
        }

        private static ServerMockWrapper CreateServerMock(ITelemetryContext telemetry)
        {
            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Telemetry).Returns(telemetry);
            serverMock.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            serverMock.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));

            var queueFactory = new MonitoredItemQueueFactory(telemetry);
            serverMock.Setup(s => s.MonitoredItemQueueFactory)
                .Returns(queueFactory);

            serverMock.Setup(s => s.SubscriptionStore).Returns(new Mock<ISubscriptionStore>().Object);

            var diagMock = new Mock<IServerNodeManager>();
            var diagnosticsMock = new Mock<IServerDiagnostics>();
            var capabilitiesMock = new Mock<IServerCapabilitiesRegistry>();
            diagMock.Setup(m => m.Diagnostics).Returns(diagnosticsMock.Object);
            diagMock.Setup(m => m.Capabilities).Returns(capabilitiesMock.Object);
            serverMock.Setup(s => s.ServerNodeManager).Returns(diagMock.Object);
            serverMock.Setup(s => s.Diagnostics).Returns(diagnosticsMock.Object);
            serverMock.Setup(s => s.Capabilities).Returns(capabilitiesMock.Object);

            return new ServerMockWrapper { Mock = serverMock, QueueFactory = queueFactory };
        }

        private static DataChangeMonitoredItem CreateMonitoredItem(
            ITelemetryContext telemetry,
            double samplingInterval = 1000.0,
            double sourceSamplingInterval = 1000,
            MonitoringFilter? filterToUse = null,
            ServerMockWrapper? serverMock = null,
            MonitoringMode monitoringMode = MonitoringMode.Reporting)
        {
            serverMock ??= CreateServerMock(telemetry);

            var nodeMangerMock = new Mock<IAsyncNodeManager>();

            filterToUse ??= new MonitoringFilter();

            // Create ReadValueId with NodeId for aggregation
            var readValueId = new ReadValueId { NodeId = new NodeId(1) };

            return new DataChangeMonitoredItem(
                serverMock.Mock.Object,
                nodeMangerMock.Object,
                null!,           // managerHandle
                1,              // subscriptionId
                2,              // id
                readValueId,
                DiagnosticsMasks.All,
                TimestampsToReturn.Server,
                monitoringMode,
                3,              // clientHandle
                null,           // originalFilter
                filterToUse,
                null,           // range
                samplingInterval,
                10,             // queueSize
                true,           // discardOldest
                sourceSamplingInterval);
        }
    }
}
