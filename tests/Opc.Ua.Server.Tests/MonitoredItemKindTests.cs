// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The kind of a monitored item is fixed when it is created: an event filter creates an
    /// <see cref="EventMonitoredItem"/>, anything else a <see cref="DataChangeMonitoredItem"/>,
    /// and neither kind accepts the operations of the other.
    /// </summary>
    [TestFixture]
    [Category("MonitoredItem")]
    [Parallelizable]
    public sealed class MonitoredItemKindTests
    {
        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_queueFactory = new MonitoredItemQueueFactory(m_telemetry);
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.SetupGet(s => s.Telemetry).Returns(m_telemetry);
            server.SetupGet(s => s.NamespaceUris).Returns(new NamespaceTable());
            server.SetupGet(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
            server.SetupGet(s => s.MonitoredItemQueueFactory).Returns(m_queueFactory);
            m_server = server.Object;
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            m_queueFactory?.Dispose();
        }

        [Test]
        public void CreateWithEventFilterCreatesEventItem()
        {
            using MonitoredItem item = Create(new EventFilter(), Attributes.EventNotifier);

            Assert.Multiple(() =>
            {
                Assert.That(item, Is.TypeOf<EventMonitoredItem>());
                Assert.That(item.EventItem, Is.SameAs(item));
                Assert.That(item.DataChangeItem, Is.Null);
                Assert.That(item.MonitoredItemType & MonitoredItemTypeMask.Events, Is.Not.Zero);
                Assert.That(item.MonitoredItemType & MonitoredItemTypeMask.DataChange, Is.Zero);
            });
        }

        [Test]
        public void CreateWithoutEventFilterCreatesDataChangeItem(
            [Values(false, true)] bool withFilter)
        {
            MonitoringFilter? filter = withFilter
                ? new DataChangeFilter { Trigger = DataChangeTrigger.StatusValue }
                : null;
            using MonitoredItem item = Create(filter, Attributes.Value);

            Assert.Multiple(() =>
            {
                Assert.That(item, Is.TypeOf<DataChangeMonitoredItem>());
                Assert.That(item.DataChangeItem, Is.SameAs(item));
                Assert.That(item.EventItem, Is.Null);
                Assert.That(item.MonitoredItemType & MonitoredItemTypeMask.DataChange, Is.Not.Zero);
                Assert.That(item.MonitoredItemType & MonitoredItemTypeMask.Events, Is.Zero);
            });
        }

        [Test]
        public void ServerObjectEventItemMonitorsAllEvents()
        {
            using MonitoredItem item = Create(
                new EventFilter(), Attributes.EventNotifier, ObjectIds.Server);

            Assert.That(item.EventItem!.MonitoringAllEvents, Is.True);
        }

        [Test]
        public void DataChangeConstructorRejectsEventFilter()
        {
            var filter = new EventFilter();

            Assert.That(
                () => new DataChangeMonitoredItem(
                    m_server, Mock.Of<IAsyncNodeManager>(), null!, 1, 2,
                    ItemToMonitor(Attributes.Value, NodeId.Null), DiagnosticsMasks.All,
                    TimestampsToReturn.Both, MonitoringMode.Reporting, 3,
                    filter, filter, null, 0, 10, true, 0),
                Throws.ArgumentException);
        }

        [Test]
        public void EventConstructorRequiresEventFilter([Values(false, true)] bool withFilter)
        {
            MonitoringFilter? filter = withFilter ? new DataChangeFilter() : null;

            Assert.That(
                () => new EventMonitoredItem(
                    m_server, Mock.Of<IAsyncNodeManager>(), null!, 1, 2,
                    ItemToMonitor(Attributes.EventNotifier, NodeId.Null), DiagnosticsMasks.All,
                    TimestampsToReturn.Both, MonitoringMode.Reporting, 3,
                    filter, filter, 0, 10, true),
                Throws.ArgumentException);
        }

        [Test]
        public void DataChangeItemRejectsModifyToEventFilter()
        {
            using MonitoredItem item = Create(null, Attributes.Value);
            var filter = new EventFilter();

            ServiceResult? result = item.ModifyAttributes(
                DiagnosticsMasks.All, TimestampsToReturn.Both, 4, filter, filter, null, 0, 10, true);

            Assert.Multiple(() =>
            {
                Assert.That(result?.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadFilterNotAllowed));
                Assert.That(item.ClientHandle, Is.EqualTo(3u));
                Assert.That(item.DataChangeItem, Is.Not.Null);
            });
        }

        [Test]
        public void EventItemRejectsModifyToDataChangeFilter()
        {
            using MonitoredItem item = Create(new EventFilter(), Attributes.EventNotifier);
            var filter = new DataChangeFilter();

            ServiceResult? result = item.ModifyAttributes(
                DiagnosticsMasks.All, TimestampsToReturn.Both, 4, filter, filter, null, 0, 10, true);

            Assert.Multiple(() =>
            {
                Assert.That(result?.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadFilterNotAllowed));
                Assert.That(item.ClientHandle, Is.EqualTo(3u));
                Assert.That(item.EventItem, Is.Not.Null);
            });
        }

        [Test]
        public void DataChangeItemPersistenceRoundTripKeepsKindAndState()
        {
            var filter = new DataChangeFilter { Trigger = DataChangeTrigger.StatusValue };
            using MonitoredItem original = Create(filter, Attributes.Value, queueSize: 5);
            DataChangeMonitoredItem data = (DataChangeMonitoredItem)original;
            data.QueueValue(new DataValue(new Variant(42)), null);

            IStoredMonitoredItem stored = original.ToStorableMonitoredItem();
            using MonitoredItem restored = MonitoredItem.Restore(
                m_server, Mock.Of<IAsyncNodeManager>(), null!, stored);

            Assert.Multiple(() =>
            {
                Assert.That(stored.TypeMask & MonitoredItemTypeMask.DataChange, Is.Not.Zero);
                Assert.That(restored, Is.TypeOf<DataChangeMonitoredItem>());
                Assert.That(restored.Id, Is.EqualTo(original.Id));
                Assert.That(restored.ClientHandle, Is.EqualTo(original.ClientHandle));
                Assert.That(restored.QueueSize, Is.EqualTo(original.QueueSize));
                Assert.That(restored.DataChangeItem!.AttributeId, Is.EqualTo(Attributes.Value));
                Assert.That(restored.ToStorableMonitoredItem().LastValue.WrappedValue,
                    Is.EqualTo(new Variant(42)));
            });
        }

        [Test]
        public void EventItemPersistenceRoundTripKeepsKindAndState()
        {
            var filter = new EventFilter();
            using MonitoredItem original = Create(filter, Attributes.EventNotifier, queueSize: 7);

            IStoredMonitoredItem stored = original.ToStorableMonitoredItem();
            using MonitoredItem restored = MonitoredItem.Restore(
                m_server, Mock.Of<IAsyncNodeManager>(), null!, stored);

            Assert.Multiple(() =>
            {
                Assert.That(stored.TypeMask & MonitoredItemTypeMask.Events, Is.Not.Zero);
                Assert.That(restored, Is.TypeOf<EventMonitoredItem>());
                Assert.That(restored.Id, Is.EqualTo(original.Id));
                Assert.That(restored.ClientHandle, Is.EqualTo(original.ClientHandle));
                Assert.That(restored.QueueSize, Is.EqualTo(original.QueueSize));
                Assert.That(restored.EventItem!.EventFilter, Is.EqualTo(filter));
                Assert.That(restored.DataChangeItem, Is.Null);
            });
        }

        [Test]
        public void RestoreRejectsStoredItemOfTheOtherKind()
        {
            using MonitoredItem eventItem = Create(new EventFilter(), Attributes.EventNotifier);
            IStoredMonitoredItem stored = eventItem.ToStorableMonitoredItem();

            Assert.That(
                () => new DataChangeMonitoredItem(m_server, Mock.Of<IAsyncNodeManager>(), null!, stored),
                Throws.ArgumentException);
        }

        private MonitoredItem Create(
            MonitoringFilter? filter,
            uint attributeId,
            NodeId nodeId = default,
            uint queueSize = 10)
        {
            return MonitoredItem.Create(
                m_server,
                Mock.Of<IAsyncNodeManager>(),
                null!,
                1,
                2,
                ItemToMonitor(attributeId, nodeId.IsNull ? new NodeId(1000, 1) : nodeId),
                DiagnosticsMasks.All,
                TimestampsToReturn.Both,
                MonitoringMode.Reporting,
                3,
                filter,
                filter,
                null,
                0,
                queueSize,
                true,
                0);
        }

        private static ReadValueId ItemToMonitor(uint attributeId, NodeId nodeId)
        {
            return new ReadValueId { NodeId = nodeId, AttributeId = attributeId };
        }

        private ITelemetryContext m_telemetry = null!;
        private MonitoredItemQueueFactory m_queueFactory = null!;
        private IServerInternal m_server = null!;
    }
}
