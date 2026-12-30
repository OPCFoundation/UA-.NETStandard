// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// One event monitored item of a ConditionRefresh call, routed to a node manager that
    /// reports events to it.
    /// </summary>
    /// <remarks>
    /// The node manager queues the current state of its retained conditions to
    /// <see cref="MonitoredItem"/>. The item accepts events until the call completes. A
    /// refresh has no operation results.
    /// </remarks>
    public readonly struct ConditionRefreshOperation
    {
        /// <summary>
        /// Creates the operation of one monitored item at the notifier it has now.
        /// </summary>
        /// <param name="monitoredItem">The monitored item to refresh.</param>
        internal ConditionRefreshOperation(IEventMonitoredItem monitoredItem)
            : this(monitoredItem, monitoredItem.ManagerHandle)
        {
        }

        /// <summary>
        /// Creates the operation of one monitored item at the notifier it was routed by.
        /// </summary>
        /// <param name="monitoredItem">The monitored item to refresh.</param>
        /// <param name="handle">The handle of the notifier; ignored for an all-events item.</param>
        internal ConditionRefreshOperation(IEventMonitoredItem monitoredItem, NodeHandle? handle)
        {
            MonitoredItem = monitoredItem;
            Handle = monitoredItem.MonitoringAllEvents ? null : handle;
        }

        /// <summary>
        /// The monitored item to refresh.
        /// </summary>
        public IEventMonitoredItem MonitoredItem { get; }

        /// <summary>
        /// Whether to refresh the conditions of all event sources of the node manager.
        /// </summary>
        public bool IsAllEvents => MonitoredItem.MonitoringAllEvents;

        /// <summary>
        /// The handle of the notifier whose conditions to refresh, or <c>null</c> for all event
        /// sources of the node manager.
        /// </summary>
        public NodeHandle? Handle { get; }
    }
}
