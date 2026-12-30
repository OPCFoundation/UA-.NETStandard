// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Moq;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Creates event monitored items from the argument list the suites share with
    /// <see cref="DataChangeMonitoredItem"/>, so a test states the kind of its item in its
    /// type and keeps one argument list for both kinds.
    /// </summary>
    internal static class TestMonitoredItems
    {
        /// <summary>
        /// Creates an event item; the range and the source sampling interval of the shared
        /// argument list do not apply to events and are ignored.
        /// </summary>
        public static EventMonitoredItem CreateEvent(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            uint subscriptionId,
            uint id,
            ReadValueId itemToMonitor,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoringMode monitoringMode,
            uint clientHandle,
            MonitoringFilter? originalFilter,
            MonitoringFilter? filterToUse,
            Range? range,
            double samplingInterval,
            uint queueSize,
            bool discardOldest,
            double sourceSamplingInterval,
            bool createDurable = false,
            TimeProvider? timeProvider = null,
            NodeManagerGeneration? sourceGeneration = null)
        {
            _ = range;
            _ = sourceSamplingInterval;
            return new EventMonitoredItem(
                server,
                nodeManager,
                managerHandle,
                subscriptionId,
                id,
                itemToMonitor,
                diagnosticsMasks,
                timestampsToReturn,
                monitoringMode,
                clientHandle,
                originalFilter,
                filterToUse,
                samplingInterval,
                queueSize,
                discardOldest,
                createDurable,
                timeProvider,
                sourceGeneration);
        }

        /// <summary>
        /// Returns the data change item a test created through <see cref="MonitoredItem.Create"/>.
        /// </summary>
        public static DataChangeMonitoredItem AsData(this MonitoredItem item)
        {
            return (DataChangeMonitoredItem)item;
        }

        /// <summary>
        /// Returns the event item a test created through <see cref="MonitoredItem.Create"/>.
        /// </summary>
        public static EventMonitoredItem AsEvent(this MonitoredItem item)
        {
            return (EventMonitoredItem)item;
        }

        /// <summary>
        /// Gives a mocked event item its event facet and lets the subscription publish it:
        /// the unified publish forwards to the event publish the test set up.
        /// </summary>
        public static Mock<IEventMonitoredItem> WithEventFacet(this Mock<IEventMonitoredItem> item)
        {
            item.SetupGet(i => i.EventItem).Returns(() => item.Object);
            item.Setup(i => i.Publish(
                    It.IsAny<OperationContext>(),
                    It.IsAny<Queue<MonitoredItemNotification>>(),
                    It.IsAny<Queue<DiagnosticInfo>>(),
                    It.IsAny<Queue<QueuedEvent>>(),
                    It.IsAny<uint>(),
                    It.IsAny<ILogger>()))
                .Returns<
                    OperationContext,
                    Queue<MonitoredItemNotification>,
                    Queue<DiagnosticInfo>,
                    Queue<QueuedEvent>,
                    uint,
                    ILogger>((context, _, _, events, max, _) => item.Object.Publish(context, events, max));
            return item;
        }

        /// <summary>
        /// Lets the subscription publish a mocked data change item: the unified publish
        /// forwards to the data change publish the test set up.
        /// </summary>
        /// <typeparam name="T">The monitored item type configured by the mock.</typeparam>
        public static Mock<T> WithDataChangePublish<T>(this Mock<T> item)
            where T : class, IDataChangeMonitoredItem
        {
            item.Setup(i => i.Publish(
                    It.IsAny<OperationContext>(),
                    It.IsAny<Queue<MonitoredItemNotification>>(),
                    It.IsAny<Queue<DiagnosticInfo>>(),
                    It.IsAny<Queue<QueuedEvent>>(),
                    It.IsAny<uint>(),
                    It.IsAny<ILogger>()))
                .Returns<
                    OperationContext,
                    Queue<MonitoredItemNotification>,
                    Queue<DiagnosticInfo>,
                    Queue<QueuedEvent>,
                    uint,
                    ILogger>((context, values, diagnostics, _, max, logger) =>
                        item.Object.Publish(context, values, diagnostics, max, logger));
            return item;
        }

        /// <summary>
        /// Gives a mocked sampled item its data change facet and lets the subscription publish it.
        /// </summary>
        public static Mock<ISampledDataChangeMonitoredItem> WithDataChangeFacet(
            this Mock<ISampledDataChangeMonitoredItem> item)
        {
            item.SetupGet(i => i.DataChangeItem).Returns(() => item.Object);
            return item.WithDataChangePublish();
        }
    }
}
