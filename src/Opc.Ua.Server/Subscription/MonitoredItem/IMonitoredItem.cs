// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Manages a monitored item created by a client.
    /// Disposable to dispose unmanaged resources of durable queues
    /// </summary>
    /// <remarks>
    /// The kind of an item (data change or events) is fixed when it is created. Callers
    /// that need the members of one kind dispatch once through <see cref="DataChangeItem"/>
    /// or <see cref="EventItem"/> instead of testing the type of the item.
    /// </remarks>
    public interface IMonitoredItem : ITriggeredMonitoredItem, IDisposable
    {
        /// <summary>
        /// The currently bound node manager, or null while the item is unresolved.
        /// </summary>
        IAsyncNodeManager? NodeManager { get; }

        /// <summary>
        /// The session that owns the monitored item.
        /// </summary>
        ISession Session { get; }

        /// <summary>
        /// The monitored items owner identity.
        /// </summary>
        IUserIdentity EffectiveIdentity { get; }

        /// <summary>
        /// The identifier for the subscription that is unique within the server.
        /// </summary>
        uint SubscriptionId { get; }

        /// <summary>
        /// True if the subscription the item belongs to is a durable subscription, false if not
        /// If true the monitored Item needs to use a persistent queue
        /// </summary>
        bool IsDurable { get; }

        /// <summary>
        /// The identifier for the client handle assigned to the monitored item.
        /// </summary>
        uint ClientHandle { get; }

        /// <summary>
        /// The subscription that owns the monitored item.
        /// </summary>
        ISubscription SubscriptionCallback { get; set; }

        /// <summary>
        /// The handle assigned by the bound NodeManager, or null while the item is unresolved.
        /// </summary>
        NodeHandle? ManagerHandle { get; }

        /// <summary>
        /// A bit mask that indicates what the monitored item is.
        /// </summary>
        /// <remarks>
        /// Predefined bits are defined by the MonitoredItemTypeMasks class.
        /// NodeManagers may use the remaining bits.
        /// </remarks>
        int MonitoredItemType { get; }

        /// <summary>
        /// Checks if the monitored item is ready to publish.
        /// </summary>
        bool IsReadyToPublish { get; }

        /// <summary>
        /// Gets or Sets a value indicating whether the monitored item is ready to trigger the linked items.
        /// </summary>
        bool IsReadyToTrigger { get; set; }

        /// <summary>
        /// Gets a value indicating whether the monitored item is resending data.
        /// </summary>
        bool IsResendData { get; }

        /// <summary>
        /// The node id being monitored.
        /// </summary>
        NodeId NodeId { get; }

        /// <summary>
        /// Set the resend data trigger flag.
        /// </summary>
        void SetupResendDataTrigger();

        /// <summary>
        /// Returns the result after creating the monitor item.
        /// </summary>
        ServiceResult GetCreateResult(out MonitoredItemCreateResult result);

        /// <summary>
        /// Returns the result after modifying the monitor item.
        /// </summary>
        ServiceResult GetModifyResult(out MonitoredItemModifyResult result);

        /// <summary>
        /// The monitoring mode specified for the item.
        /// </summary>
        MonitoringMode MonitoringMode { get; }

        /// <summary>
        /// The sampling interval for the item.
        /// </summary>
        double SamplingInterval { get; }

        /// <summary>
        /// Return a <see cref="IStoredMonitoredItem"/> for restore a after a server restart
        /// </summary>
        IStoredMonitoredItem ToStorableMonitoredItem();

        /// <summary>
        /// Changes the monitoring mode for the item.
        /// returns the previous monitoring mode.
        /// </summary>
        MonitoringMode SetMonitoringMode(MonitoringMode monitoringMode);

        /// <summary>
        /// The item as an event monitored item, or null when it reports data changes.
        /// </summary>
        IEventMonitoredItem? EventItem { get; }

        /// <summary>
        /// The item as a data change monitored item, or null when it reports events.
        /// </summary>
        ISampledDataChangeMonitoredItem? DataChangeItem { get; }

        /// <summary>
        /// Publishes the available notifications into the queues for the kind of the item:
        /// a data change item fills <paramref name="dataChanges"/> and
        /// <paramref name="dataChangeDiagnostics"/>, an event item fills
        /// <paramref name="events"/>.
        /// </summary>
        /// <returns>True if the caller should re-queue the item for publishing after the next interval elaspses.</returns>
        bool Publish(
            OperationContext context,
            Queue<MonitoredItemNotification> dataChanges,
            Queue<DiagnosticInfo> dataChangeDiagnostics,
            Queue<QueuedEvent> events,
            uint maxNotificationsPerPublish,
            ILogger logger);

        /// <summary>
        /// Whether the source of the item is unavailable: the item is unresolved or was
        /// terminally invalidated.
        /// </summary>
        bool IsSourceUnavailable { get; }

        /// <summary>
        /// Whether the monitored source node was deleted.
        /// </summary>
        bool IsDeleted { get; }

        /// <summary>
        /// Whether the item was terminally invalidated and can no longer be rebound to a source.
        /// </summary>
        bool IsTerminal { get; }

        /// <summary>
        /// Whether the item was removed from its subscription.
        /// </summary>
        bool IsRemoved { get; }

        /// <summary>
        /// Whether the item was disposed.
        /// </summary>
        bool IsDisposed { get; }

        /// <summary>
        /// Whether the item signals its subscription when it has pending notifications. The
        /// subscription scans an item that does not on every publish.
        /// </summary>
        bool IsReadySignaling { get; }

        /// <summary>
        /// Whether the item has notifications the subscription has not looked at yet.
        /// </summary>
        bool HasPendingNotifications { get; }

        /// <summary>
        /// Takes the ready signal of the item.
        /// </summary>
        /// <returns>True if the caller took the signal; false if another holder has it.</returns>
        bool TryAcquireReadySignal();

        /// <summary>
        /// Releases the ready signal of the item, so a later notification signals again.
        /// </summary>
        void ReleaseReadySignal();
    }

    /// <summary>
    /// A monitored item that can be triggered.
    /// </summary>
    public interface ITriggeredMonitoredItem
    {
        /// <summary>
        /// The identifier for the item that is unique within the server.
        /// </summary>
        uint Id { get; }

        /// <summary>
        /// Flags the monitored item as triggered.
        /// </summary>
        /// <returns>True if there is something to publish.</returns>
        bool SetTriggered();
    }

    /// <summary>
    /// Manages a monitored item created by a client.
    /// </summary>
    public interface IEventMonitoredItem : IMonitoredItem
    {
        /// <summary>
        /// Whether the item is monitoring all events produced by the server.
        /// </summary>
        bool MonitoringAllEvents { get; }

        /// <summary>
        /// Adds an event to the queue.
        /// </summary>
        void QueueEvent(IFilterTarget instance);

        /// <summary>
        /// Adds an event to the queue.
        /// </summary>
        void QueueEvent(IFilterTarget instance, bool bypassFilter);

        /// <summary>
        /// The filter used by the monitored item.
        /// </summary>
        EventFilter? EventFilter { get; }

        /// <summary>
        /// Publishes all available event notifications.
        /// </summary>
        /// <returns>True if the caller should re-queue the item for publishing after the next interval elaspses.</returns>
        bool Publish(
            OperationContext context,
            Queue<QueuedEvent> notifications,
            uint maxNotificationsPerPublish);

        /// <summary>
        /// Modifies the attributes for monitored item.
        /// </summary>
        ServiceResult? ModifyAttributes(
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            uint clientHandle,
            MonitoringFilter originalFilter,
            MonitoringFilter filterToUse,
            Range range,
            double samplingInterval,
            uint queueSize,
            bool discardOldest);
    }

    /// <summary>
    /// Manages a monitored item created by a client.
    /// </summary>
    public interface IDataChangeMonitoredItem : IMonitoredItem
    {
        /// <summary>
        /// Updates the queue with a data value or an error.
        /// </summary>
        void QueueValue(in DataValue value, ServiceResult? error);

        /// <summary>
        /// The filter used by the monitored item.
        /// </summary>
        DataChangeFilter? DataChangeFilter { get; }

        /// <summary>
        /// Publishes all available data change notifications.
        /// </summary>
        /// <returns>True if the caller should re-queue the item for publishing after the next interval elaspses.</returns>
        bool Publish(
            OperationContext context,
            Queue<MonitoredItemNotification> notifications,
            Queue<DiagnosticInfo> diagnostics,
            uint maxNotificationsPerPublish,
            ILogger logger);
    }

    /// <summary>
    /// Optional Publish contract for custom sampled items that record omission eligibility
    /// when queueing each Value notification.
    /// </summary>
    public interface IOptionalDataChangeMonitoredItem : ISampledDataChangeMonitoredItem
    {
        /// <summary>
        /// Publishes data changes and reports which newly appended payloads may be omitted.
        /// </summary>
        /// <remarks>
        /// Called instead of the ordinary Publish method. Supply one flag per appended
        /// notification in queue order. Set a flag only for an opted-in source at sampling
        /// time, never for a required final observation. Unknown provenance, an absent
        /// result or a length mismatch makes the corresponding batch required.
        /// </remarks>
        /// <param name="context">The Publish request.</param>
        /// <param name="notifications">The notifications to append to.</param>
        /// <param name="diagnostics">The matching diagnostics to append.</param>
        /// <param name="maxNotificationsPerPublish">Maximum number of notifications to append.</param>
        /// <param name="logger">The subscription logger.</param>
        /// <param name="optionalValues">One eligibility flag per notification added by this call.</param>
        /// <returns>True if notifications remain queued.</returns>
        bool PublishWithOmissionPolicy(
            OperationContext context,
            Queue<MonitoredItemNotification> notifications,
            Queue<DiagnosticInfo> diagnostics,
            uint maxNotificationsPerPublish,
            ILogger logger,
            out ArrayOf<bool> optionalValues);
    }

    /// <summary>
    /// Manages a data change monitored item created by a client.
    /// </summary>
    /// <remarks>
    /// Includes the members of the former <c>IDataChangeMonitoredItem2</c> and
    /// <c>IInitialValueMonitoredItem</c> interfaces, so every data change consumer gets the
    /// members it needs from this type.
    /// </remarks>
    public interface ISampledDataChangeMonitoredItem : IDataChangeMonitoredItem, IMonitoredItemValuePublication
    {
        /// <summary>
        /// The attribute being monitored.
        /// </summary>
        uint AttributeId { get; }

        /// <summary>
        /// The index range requested by the monitored item.
        /// </summary>
        NumericRange IndexRange { get; }

        /// <summary>
        /// The data encoding requested by the monitored item.
        /// </summary>
        QualifiedName DataEncoding { get; }

        /// <summary>
        /// Whether the monitored item should report a value without checking if it was changed.
        /// </summary>
        bool AlwaysReportUpdates { get; set; }

        /// <summary>
        /// Sets a flag indicating that the semantics for the monitored node have changed.
        /// </summary>
        /// <remarks>
        /// The StatusCode for next value reported by the monitored item will have the SemanticsChanged bit set.
        /// </remarks>
        void SetSemanticsChanged();

        /// <summary>
        /// Sets a flag indicating that the structure of the monitored node has changed.
        /// </summary>
        /// <remarks>
        /// The StatusCode for next value reported by the monitored item will have the StructureChanged bit set.
        /// </remarks>
        void SetStructureChanged();

        /// <summary>
        /// Updates the queue with a data value or an error.
        /// </summary>
        void QueueValue(in DataValue value, ServiceResult? error, bool ignoreFilters);

        /// <summary>
        /// Queues an initial value without placing it behind buffered live
        /// values.
        /// </summary>
        void QueueInitialValue(
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters);

        /// <summary>
        /// Completes initial-value priming and releases buffered live values.
        /// </summary>
        /// <returns>An error if buffered live values could not be retained.</returns>
        ServiceResult CompleteInitialValue();

        /// <summary>
        /// The diagnostics mask specified fro the monitored item.
        /// </summary>
        DiagnosticsMasks DiagnosticsMasks { get; }

        /// <summary>
        /// The queue size for the item.
        /// </summary>
        uint QueueSize { get; }

        /// <summary>
        /// The minimum sampling interval for the item.
        /// </summary>
        double MinimumSamplingInterval { get; }

        /// <summary>
        /// The number of milliseconds until the next sample.
        /// </summary>
        int TimeToNextSample { get; }

        /// <summary>
        /// Used to check whether the item is ready to sample.
        /// </summary>
        bool SamplingIntervalExpired();

        /// <summary>
        /// Returns the parameters that can be used to read the monitored item.
        /// </summary>
        ReadValueId GetReadValueId();

        /// <summary>
        /// Modifies the attributes for monitored item.
        /// </summary>
        ServiceResult? ModifyAttributes(
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            uint clientHandle,
            MonitoringFilter originalFilter,
            MonitoringFilter filterToUse,
            Range range,
            double samplingInterval,
            uint queueSize,
            bool discardOldest);

        /// <summary>
        /// Updates the sampling interval for an item.
        /// </summary>
        void SetSamplingInterval(double samplingInterval);
    }

    /// <summary>
    /// Defines constants for the monitored item type.
    /// </summary>
    /// <remarks>
    /// Bits 1-8 are reserved for internal use. NodeManagers may use other bits.
    /// </remarks>
    public static class MonitoredItemTypeMask
    {
        /// <summary>
        /// The monitored item subscribes to data changes.
        /// </summary>
        public const int DataChange = 0x1;

        /// <summary>
        /// The monitored item subscribes to events.
        /// </summary>
        public const int Events = 0x2;

        /// <summary>
        /// The monitored item subscribes to all events produced by the server.
        /// </summary>
        /// <remarks>
        /// If this bit is set the Events bit must be set too.
        /// </remarks>
        public const int AllEvents = 0x4;

        /// <summary>
        /// An external source supplies data-change values instead of Node reads.
        /// The DataChange bit must also be set. Stores preserve this acquisition
        /// mode with the other monitored-item type bits across restart.
        /// </summary>
        public const int ExternalValueSource = 0x8;
    }
}
