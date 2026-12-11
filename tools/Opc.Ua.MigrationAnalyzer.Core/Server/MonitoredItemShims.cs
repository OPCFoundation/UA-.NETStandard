// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Migration shims for the data change and event members that 2.1 moved
    /// from the server <see cref="MonitoredItem"/> to
    /// <see cref="DataChangeMonitoredItem"/> and <see cref="EventMonitoredItem"/>.
    /// </summary>
    /// <remarks>
    /// Each member forwards to the item when it is of the right kind. On an
    /// item of the other kind a data change member returns the value of an
    /// item without a data change filter, index range or encoding, an event
    /// member returns the value of an item without an event filter, and the
    /// queue and change methods do nothing.
    /// </remarks>
    public static class MonitoredItemShims
    {
        private const string kDataChange = MigrationShim.Removed +
            "The member moved to DataChangeMonitoredItem; use item.DataChangeItem or a DataChangeMonitoredItem reference." +
            MigrationShim.MonitoredItemGuide;

        private const string kEvent = MigrationShim.Removed +
            "The member moved to EventMonitoredItem; use item.EventItem or an EventMonitoredItem reference." +
            MigrationShim.MonitoredItemGuide;

        extension(MonitoredItem item)
        {
            /// <summary>
            /// The data change filter, or <see langword="null"/>.
            /// </summary>
            [Obsolete(kDataChange)]
            public DataChangeFilter? DataChangeFilter => (item as DataChangeMonitoredItem)?.DataChangeFilter;

            /// <summary>
            /// The index range of the item.
            /// </summary>
            [Obsolete(kDataChange)]
            public NumericRange IndexRange =>
                item is DataChangeMonitoredItem dataChange ? dataChange.IndexRange : NumericRange.Null;

            /// <summary>
            /// The data encoding of the item.
            /// </summary>
            [Obsolete(kDataChange)]
            public QualifiedName DataEncoding =>
                item is DataChangeMonitoredItem dataChange ? dataChange.DataEncoding : QualifiedName.Null;

            /// <summary>
            /// Whether every update is reported, even without a change.
            /// </summary>
            [Obsolete(kDataChange)]
            public bool AlwaysReportUpdates
            {
                get => item is DataChangeMonitoredItem dataChange && dataChange.AlwaysReportUpdates;
                set
                {
                    if (item is DataChangeMonitoredItem dataChange)
                    {
                        dataChange.AlwaysReportUpdates = value;
                    }
                }
            }

            /// <summary>
            /// The minimum sampling interval of the source.
            /// </summary>
            [Obsolete(kDataChange)]
            public double MinimumSamplingInterval =>
                item is DataChangeMonitoredItem dataChange ? dataChange.MinimumSamplingInterval : 0;

            /// <summary>
            /// The time in milliseconds until the next sample.
            /// </summary>
            [Obsolete(kDataChange)]
            public int TimeToNextSample =>
                item is DataChangeMonitoredItem dataChange ? dataChange.TimeToNextSample : int.MaxValue;

            /// <summary>
            /// Returns the read value id that samples the item.
            /// </summary>
            [Obsolete(kDataChange)]
            public ReadValueId GetReadValueId()
            {
                if (item is DataChangeMonitoredItem dataChange)
                {
                    return dataChange.GetReadValueId();
                }
                return new ReadValueId
                {
                    NodeId = item.NodeId,
                    AttributeId = item.AttributeId
                };
            }

            /// <summary>
            /// Whether the sampling interval has expired.
            /// </summary>
            [Obsolete(kDataChange)]
            public bool SamplingIntervalExpired()
            {
                return item is DataChangeMonitoredItem dataChange && dataChange.SamplingIntervalExpired();
            }

            /// <summary>
            /// Marks the semantics of the monitored value as changed.
            /// </summary>
            [Obsolete(kDataChange)]
            public void SetSemanticsChanged()
            {
                (item as DataChangeMonitoredItem)?.SetSemanticsChanged();
            }

            /// <summary>
            /// Marks the structure of the monitored value as changed.
            /// </summary>
            [Obsolete(kDataChange)]
            public void SetStructureChanged()
            {
                (item as DataChangeMonitoredItem)?.SetStructureChanged();
            }

            /// <summary>
            /// Queues a new value.
            /// </summary>
            /// <param name="value">The value.</param>
            /// <param name="error">The error, or <see langword="null"/>.</param>
            [Obsolete(kDataChange)]
            public void QueueValue(in DataValue value, ServiceResult? error)
            {
                (item as DataChangeMonitoredItem)?.QueueValue(in value, error);
            }

            /// <summary>
            /// Queues a new value.
            /// </summary>
            /// <param name="value">The value.</param>
            /// <param name="error">The error, or <see langword="null"/>.</param>
            /// <param name="ignoreFilters">Whether to bypass the filter.</param>
            [Obsolete(kDataChange)]
            public void QueueValue(in DataValue value, ServiceResult? error, bool ignoreFilters)
            {
                (item as DataChangeMonitoredItem)?.QueueValue(in value, error, ignoreFilters);
            }

            /// <summary>
            /// Waits until the value, or a later one, is published to the
            /// session.
            /// </summary>
            /// <param name="session">The session.</param>
            /// <param name="value">The value.</param>
            /// <param name="timeout">How long to wait.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            /// <exception cref="NotSupportedException">The item is an event item.</exception>
            [Obsolete(kDataChange)]
            public ValueTask WaitForValuePublicationAsync(
                ISession session,
                in DataValue value,
                TimeSpan timeout,
                CancellationToken cancellationToken = default)
            {
                if (item is DataChangeMonitoredItem dataChange)
                {
                    return dataChange.WaitForValuePublicationAsync(session, in value, timeout, cancellationToken);
                }
                throw new NotSupportedException(
                    "Final-value observation requires a non-aggregate Value item " +
                    "and the standard Publish pipeline.");
            }

            /// <summary>
            /// The event filter, or <see langword="null"/>.
            /// </summary>
            [Obsolete(kEvent)]
            public EventFilter? EventFilter => (item as EventMonitoredItem)?.EventFilter;

            /// <summary>
            /// Whether the item monitors all events of the server.
            /// </summary>
            [Obsolete(kEvent)]
            public bool MonitoringAllEvents => item is EventMonitoredItem eventItem && eventItem.MonitoringAllEvents;

            /// <summary>
            /// Queues an event.
            /// </summary>
            /// <param name="instance">The event.</param>
            [Obsolete(kEvent)]
            public void QueueEvent(IFilterTarget instance)
            {
                (item as EventMonitoredItem)?.QueueEvent(instance);
            }

            /// <summary>
            /// Queues an event.
            /// </summary>
            /// <param name="instance">The event.</param>
            /// <param name="bypassFilter">Whether to bypass the filter.</param>
            [Obsolete(kEvent)]
            public void QueueEvent(IFilterTarget instance, bool bypassFilter)
            {
                (item as EventMonitoredItem)?.QueueEvent(instance, bypassFilter);
            }

            /// <summary>
            /// Queues the fields of an event.
            /// </summary>
            /// <param name="fields">The event fields.</param>
            [Obsolete(kEvent)]
            public void QueueEvent(QueuedEvent fields)
            {
                (item as EventMonitoredItem)?.QueueEvent(fields);
            }
        }
    }
}
