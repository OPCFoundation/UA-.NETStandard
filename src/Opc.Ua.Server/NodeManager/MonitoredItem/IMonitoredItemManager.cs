// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Manages the MonitoredItems for a NodeManager
    /// </summary>
    public interface IMonitoredItemManager : IDisposable
    {
        /// <summary>
        /// The table of MonitoredItems.
        /// </summary>
        ConcurrentDictionary<uint, IMonitoredItem> MonitoredItems { get; }

        /// <summary>
        /// Gets the table of nodes being monitored.
        /// If sampling groups are used only contains the Nodes being monitored for events
        /// </summary>
        NodeIdDictionary<MonitoredNode2> MonitoredNodes { get; }

        /// <summary>
        /// Apply pending changes to the monitored items.
        /// Currently only relant if sampling groups are used.
        /// </summary>
        void ApplyChanges();

        /// <summary>
        /// Create a MonitoredItem and save it in table of monitored items.
        /// </summary>
        ISampledDataChangeMonitoredItem CreateMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            ServerSystemContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            Range euRange,
            MonitoringFilter filterToUse,
            double samplingInterval,
            uint revisedQueueSize,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache);

        /// <summary>
        /// Modify a monitored item
        /// </summary>
        ServiceResult? ModifyMonitoredItem(
            ServerSystemContext context,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoringFilter filterToUse,
            Range euRange,
            double samplingInterval,
            uint revisedQueueSize,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoredItemModifyRequest itemToModify);

        /// <summary>
        /// Delete a MonitoredItem and remove it from the table of monitored items.
        /// </summary>
        StatusCode DeleteMonitoredItem(
            ServerSystemContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            NodeHandle handle);

        /// <summary>
        /// Set the monitoring mode for a monitored item
        /// </summary>
        ValueTask<(ServiceResult, MonitoringMode?)> SetMonitoringModeAsync(
            ServerSystemContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode monitoringMode,
            NodeHandle handle,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Restore a monitored item
        /// </summary>
        bool RestoreMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            ServerSystemContext context,
            NodeHandle handle,
            IStoredMonitoredItem storedMonitoredItem,
            IUserIdentity savedOwnerIdentity,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache,
            out ISampledDataChangeMonitoredItem monitoredItem);

        /// <summary>
        /// Subscribe to events of the specified node.
        /// </summary>
        (MonitoredNode2?, ServiceResult) SubscribeToEvents(
            ServerSystemContext context,
            NodeState source,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe);
    }

    /// <summary>
    /// Provides lifecycle-owned semantic resampling for monitored-item managers.
    /// </summary>
    internal static class MonitoredItemManagerLifecycleOperations
    {
        /// <summary>
        /// Captures native membership while the caller holds its node-manager mutation gate.
        /// </summary>
        /// <param name="manager">The monitored-item manager whose membership is captured.</param>
        /// <param name="nodeIds">The requested nodes, or null to capture all native items.</param>
        /// <returns>A stable snapshot independent of subsequent membership changes.</returns>
        internal static IReadOnlyList<IMonitoredItem> CaptureMonitoredItems(
            this IMonitoredItemManager manager,
            IReadOnlyCollection<NodeId>? nodeIds)
        {
            if (nodeIds is null)
            {
                return [.. manager.MonitoredItems.Values];
            }
            if (nodeIds.Count == 0)
            {
                return [];
            }
            var requestedNodeIds = new HashSet<NodeId>(nodeIds, NodeIdComparer.Default);
            return [.. manager.MonitoredItems.Values.Where(item => requestedNodeIds.Contains(item.NodeId))];
        }

        /// <summary>
        /// Captures a notification fence without acquiring another lifetime admission.
        /// </summary>
        /// <param name="manager">The monitored-item manager.</param>
        /// <param name="nodeId">The NodeId whose notifications must drain.</param>
        /// <returns>The consumer's fence, or null when the node has no consumer.</returns>
        internal static Func<CancellationToken, ValueTask>? GetNotificationDrain(
            this IMonitoredItemManager manager,
            NodeId nodeId)
        {
            if (manager.MonitoredNodes.TryGetValue(nodeId, out MonitoredNode2? monitoredNode))
            {
                return monitoredNode.WaitForPendingNotificationsAsync;
            }
            return null;
        }

        /// <summary>
        /// Queues a force-resample for the exact node and monitored item currently owned by the manager.
        /// </summary>
        /// <param name="manager">The monitored-item manager.</param>
        /// <param name="source">The exact source node whose semantics changed.</param>
        /// <param name="item">The monitored item that must be resampled.</param>
        /// <returns><c>true</c> when the manager admitted the request.</returns>
        internal static bool TryQueueSemanticResample(
            this IMonitoredItemManager manager,
            NodeState source,
            ISampledDataChangeMonitoredItem item)
        {
            if (manager == null || source == null || item == null)
            {
                return false;
            }

            return manager switch
            {
                ValueMonitoringManager monitoring =>
                    monitoring.TryQueueSemanticResample(source, item),
                MonitoredNodeMonitoredItemManager monitoredNodeManager =>
                    monitoredNodeManager.TryQueueSemanticResample(source, item),
                SamplingGroupMonitoredItemManager samplingGroupManager =>
                    samplingGroupManager.TryQueueSemanticResample(source, item),
                _ => false
            };
        }

        /// <summary>
        /// Waits for semantic resample work already admitted by the manager.
        /// </summary>
        /// <param name="manager">The monitored-item manager.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <returns>A task for the admitted work that was pending when called.</returns>
        internal static ValueTask WaitForPendingSemanticResamplesAsync(
            this IMonitoredItemManager manager,
            CancellationToken cancellationToken = default)
        {
            return manager switch
            {
                ValueMonitoringManager monitoring =>
                    monitoring.WaitForPendingSemanticResamplesAsync(cancellationToken),
                MonitoredNodeMonitoredItemManager monitoredNodeManager =>
                    monitoredNodeManager.WaitForPendingSemanticResamplesAsync(cancellationToken),
                SamplingGroupMonitoredItemManager samplingGroupManager =>
                    samplingGroupManager.WaitForPendingSemanticResamplesAsync(cancellationToken),
                _ => default
            };
        }

    }
}
