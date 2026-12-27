// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.TestFramework
{
    /// <summary>
    /// Calls the services of a node manager directly with request lists, for tests that
    /// exercise one node manager without the master node manager.
    /// </summary>
    /// <remarks>
    /// Every request is routed to the node manager with the handle it resolves with
    /// <see cref="IAsyncNodeManager.GetManagerHandleAsync(NodeId, CancellationToken)"/>
    /// (a request it does not resolve gets a <c>null</c> handle). Results and errors are
    /// copied into the lists of the caller for the operations the node manager answered;
    /// the entries of an operation it left alone are not changed. For the monitored-item
    /// services that take a processed list, only the items not processed yet are passed,
    /// and the items the node manager answered are marked processed.
    /// </remarks>
    public static class NodeManagerOperationExtensions
    {
        /// <summary>
        /// Reads the nodes with the node manager.
        /// </summary>
        public static async ValueTask ReadAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            double maxAge,
            ArrayOf<ReadValueId> nodesToRead,
            IList<DataValue> values,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveAsync(manager, nodesToRead, r => r.NodeId, cancellationToken)
                .ConfigureAwait(false);
            ReadOperation[] operations = NodeManagerOperations.CreateRead(
                nodesToRead, handles, out DataValue[] results, out ServiceResult[] resultErrors);
            ServiceResult[] initial = (ServiceResult[])resultErrors.Clone();
            await manager.ReadAsync(context, maxAge, operations, cancellationToken).ConfigureAwait(false);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                if (!ReferenceEquals(initial[ii], resultErrors[ii]))
                {
                    values[ii] = results[ii];
                    errors[ii] = resultErrors[ii];
                }
            }
        }

        /// <summary>
        /// Browses the node of the continuation point with the node manager.
        /// </summary>
        /// <param name="manager">The node manager.</param>
        /// <param name="context">The operation context.</param>
        /// <param name="continuationPoint">The browse parameters and the position of the browse.</param>
        /// <param name="references">The references of the page, which the new ones are added to.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>
        /// The continuation point when the node has more references; <c>null</c> when it has
        /// none, and the continuation point is then disposed as the dispatcher does.
        /// </returns>
        /// <exception cref="ServiceResultException">The node manager failed the operation.</exception>
        public static async ValueTask<ContinuationPoint?> BrowseAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            ContinuationPoint continuationPoint,
            IList<ReferenceDescription> references,
            CancellationToken cancellationToken = default)
        {
            var page = new BrowsePage(0) { Point = continuationPoint };
            foreach (ReferenceDescription reference in references)
            {
                page.Add(reference);
            }
            int initial = page.ReferenceCount;
            await manager.BrowseAsync(
                context, new BrowseOperation[] { new(page) }, cancellationToken).ConfigureAwait(false);
            if (page.State == BrowsePageState.Untouched)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            }
            if (page.State == BrowsePageState.Failed)
            {
                throw new ServiceResultException(page.Error);
            }
            for (int ii = initial; ii < page.ReferenceCount; ii++)
            {
                references.Add(page.References![ii]);
            }
            if (page.State == BrowsePageState.Suspended)
            {
                return continuationPoint;
            }
            continuationPoint.Dispose();
            return null;
        }

        /// <summary>
        /// Follows one element of a browse path from a node with the node manager.
        /// </summary>
        /// <param name="manager">The node manager.</param>
        /// <param name="context">The operation context.</param>
        /// <param name="sourceHandle">The handle of the source node.</param>
        /// <param name="element">The element to follow.</param>
        /// <param name="targetIds">The targets are added to this list.</param>
        /// <param name="unresolvedTargetIds">The targets of other node managers are added to this list.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ServiceResultException">The node manager failed the operation.</exception>
        public static async ValueTask TranslateBrowsePathAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            NodeHandle sourceHandle,
            RelativePathElement element,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            CancellationToken cancellationToken = default)
        {
            var step = new BrowsePathStep(0, int.MaxValue, new TranslateBrowsePathBudget(int.MaxValue));
            step.Begin(manager, sourceHandle, element);
            await manager.TranslateBrowsePathsAsync(
                context, new TranslateOperation[] { new(step) }, cancellationToken).ConfigureAwait(false);
            if (step.Failure != null)
            {
                throw step.Failure;
            }
            foreach (ExpandedNodeId targetId in step.Targets)
            {
                targetIds.Add(targetId);
            }
            foreach (NodeId targetId in step.UnresolvedTargets)
            {
                unresolvedTargetIds.Add(targetId);
            }
        }

        /// <summary>
        /// Refreshes the conditions of the monitored items with the node manager.
        /// </summary>
        public static async ValueTask<ServiceResult> ConditionRefreshAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            var operations = new ConditionRefreshOperation[monitoredItems.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new ConditionRefreshOperation(monitoredItems[ii]);
            }
            await manager.ConditionRefreshAsync(context, operations, cancellationToken).ConfigureAwait(false);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Subscribes a monitored item to the events of a notifier of the node manager, or releases it.
        /// </summary>
        public static async ValueTask<ServiceResult> SubscribeToEventsAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            NodeHandle sourceId,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken = default)
        {
            var change = new EventSubscriptionChange(
                0, manager, sourceId, subscriptionId, monitoredItem, unsubscribe);
            await manager.SubscribeToEventsAsync(
                context, new EventSubscriptionOperation[] { new(change) }, cancellationToken).ConfigureAwait(false);
            if (change.Exception != null)
            {
                throw change.Exception;
            }
            return change.Result;
        }

        /// <summary>
        /// Subscribes a monitored item to all event sources of the node manager, or releases it.
        /// </summary>
        public static ValueTask<ServiceResult> SubscribeToAllEventsAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken = default)
        {
            return EventSubscriptionChange.ChangeAllEventsAsync(
                0, manager, context, subscriptionId, monitoredItem, unsubscribe, binding, cancellationToken);
        }

        /// <summary>
        /// Restores the monitored items on nodes of the node manager.
        /// </summary>
        public static async ValueTask RestoreMonitoredItemsAsync(
            this IAsyncNodeManager manager,
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            var batch = new MonitoredItemRestoreBatch(itemsToRestore, monitoredItems);
            var operations = new List<MonitoredItemRestoreOperation>();
            for (int ii = 0; ii < itemsToRestore.Count; ii++)
            {
                batch.Handles[ii] = await manager.GetManagerHandleAsync(
                    itemsToRestore[ii].NodeId, cancellationToken).ConfigureAwait(false);
                if (!itemsToRestore[ii].IsRestored && batch.Handles[ii] != null)
                {
                    operations.Add(new MonitoredItemRestoreOperation(batch, ii));
                }
            }
            await manager.RestoreMonitoredItemsAsync(
                operations.ToArray(), savedOwnerIdentity, cancellationToken).ConfigureAwait(false);
            for (int ii = 0; ii < itemsToRestore.Count; ii++)
            {
                itemsToRestore[ii].IsRestored |= batch.HasOutcome[ii];
            }
        }

        /// <summary>
        /// Writes the nodes with the node manager.
        /// </summary>
        public static async ValueTask WriteAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveAsync(manager, nodesToWrite, r => r.NodeId, cancellationToken)
                .ConfigureAwait(false);
            WriteOperation[] operations = NodeManagerOperations.CreateWrite(
                nodesToWrite, handles, out ServiceResult[] resultErrors);
            ServiceResult[] initial = (ServiceResult[])resultErrors.Clone();
            await manager.WriteAsync(context, operations, cancellationToken).ConfigureAwait(false);
            CopyErrors(initial, resultErrors, errors);
        }

        /// <summary>
        /// Calls the methods with the node manager, routed by the object.
        /// </summary>
        public static async ValueTask CallAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            ArrayOf<CallMethodRequest> methodsToCall,
            IList<CallMethodResult> results,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            (CallOperation[] operations, CallMethodResult[] callResults, ServiceResult[] resultErrors) =
                await NodeManagerOperations.CreateRoutedCallAsync(manager, context, methodsToCall, cancellationToken)
                    .ConfigureAwait(false);
            ServiceResult[] initial = (ServiceResult[])resultErrors.Clone();
            await manager.CallAsync(context, operations, cancellationToken).ConfigureAwait(false);
            for (int ii = 0; ii < resultErrors.Length; ii++)
            {
                // a call is answered when the manager set it, or when resolving its method failed.
                if (!ReferenceEquals(initial[ii], resultErrors[ii]) ||
                    initial[ii].StatusCode != StatusCodes.BadNodeIdUnknown)
                {
                    if (callResults[ii] != null)
                    {
                        results[ii] = callResults[ii];
                    }
                    errors[ii] = resultErrors[ii];
                }
            }
        }

        /// <summary>
        /// Reads the history of the nodes with the node manager.
        /// </summary>
        public static async ValueTask HistoryReadAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<HistoryReadResult> results,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveAsync(manager, nodesToRead, r => r.NodeId, cancellationToken)
                .ConfigureAwait(false);
            HistoryReadOperation[] operations = NodeManagerOperations.CreateHistoryRead(
                nodesToRead, handles, out HistoryReadResult[] readResults, out ServiceResult[] resultErrors);
            ServiceResult[] initial = (ServiceResult[])resultErrors.Clone();
            await manager.HistoryReadAsync(
                context,
                details,
                timestampsToReturn,
                releaseContinuationPoints,
                operations,
                cancellationToken).ConfigureAwait(false);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                if (!ReferenceEquals(initial[ii], resultErrors[ii]))
                {
                    if (readResults[ii] != null)
                    {
                        results[ii] = readResults[ii];
                    }
                    errors[ii] = resultErrors[ii];
                }
            }
        }

        /// <summary>
        /// Updates the history of the nodes with the node manager.
        /// </summary>
        public static async ValueTask HistoryUpdateAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            Type detailsType,
            ArrayOf<HistoryUpdateDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveAsync(manager, nodesToUpdate, r => r.NodeId, cancellationToken)
                .ConfigureAwait(false);
            HistoryUpdateOperation[] operations = NodeManagerOperations.CreateHistoryUpdate(
                nodesToUpdate, handles, out HistoryUpdateResult[] updateResults, out ServiceResult[] resultErrors);
            ServiceResult[] initial = (ServiceResult[])resultErrors.Clone();
            await manager.HistoryUpdateAsync(context, detailsType, operations, cancellationToken)
                .ConfigureAwait(false);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                if (!ReferenceEquals(initial[ii], resultErrors[ii]))
                {
                    if (updateResults[ii] != null)
                    {
                        results[ii] = updateResults[ii];
                    }
                    errors[ii] = resultErrors[ii];
                }
            }
        }

        /// <summary>
        /// Creates the monitored items with the node manager.
        /// </summary>
        public static async ValueTask CreateMonitoredItemsAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterErrors,
            IList<IMonitoredItem> monitoredItems,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveAsync(
                manager, itemsToCreate, r => r.ItemToMonitor.NodeId, cancellationToken).ConfigureAwait(false);
            MonitoredItemCreateOperation[] operations = NodeManagerOperations.CreateMonitoredItemCreate(
                itemsToCreate,
                handles,
                out IMonitoredItem?[] createdItems,
                out MonitoringFilterResult?[] filterResults,
                out ServiceResult[] resultErrors);
            ServiceResult[] initial = (ServiceResult[])resultErrors.Clone();
            try
            {
                await manager.CreateMonitoredItemsAsync(
                    context,
                    subscriptionId,
                    publishingInterval,
                    timestampsToReturn,
                    operations,
                    createDurable,
                    monitoredItemIdFactory,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Like the dispatcher, keep the results the manager published before it threw.
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    if (filterResults[ii] != null)
                    {
                        filterErrors[ii] = filterResults[ii]!;
                    }
                    if (!ReferenceEquals(initial[ii], resultErrors[ii]))
                    {
                        if (createdItems[ii] != null)
                        {
                            monitoredItems[ii] = createdItems[ii]!;
                        }
                        errors[ii] = resultErrors[ii];
                    }
                }
            }
        }

        /// <summary>
        /// Modifies the monitored items with the node manager.
        /// </summary>
        public static async ValueTask ModifyMonitoredItemsAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            IList<IMonitoredItem> monitoredItems,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterErrors,
            CancellationToken cancellationToken = default)
        {
            MonitoredItemModifyOperation[] operations = NodeManagerOperations.CreateMonitoredItemModify(
                itemsToModify,
                monitoredItems,
                out MonitoringFilterResult?[] filterResults,
                out ServiceResult[] resultErrors);
            ServiceResult[] initial = (ServiceResult[])resultErrors.Clone();
            await manager.ModifyMonitoredItemsAsync(context, timestampsToReturn, operations, cancellationToken)
                .ConfigureAwait(false);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                if (filterResults[ii] != null)
                {
                    filterErrors[ii] = filterResults[ii]!;
                }
            }
            CopyErrors(initial, resultErrors, errors);
        }

        /// <summary>
        /// Deletes the monitored items not processed yet with the node manager.
        /// </summary>
        public static ValueTask DeleteMonitoredItemsAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            return InvokeMonitoredItemsAsync(
                monitoredItems,
                processedItems,
                errors,
                operations => manager.DeleteMonitoredItemsAsync(context, operations, cancellationToken));
        }

        /// <summary>
        /// Changes the monitoring mode of the monitored items not processed yet with the
        /// node manager.
        /// </summary>
        public static ValueTask SetMonitoringModeAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            MonitoringMode monitoringMode,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            return InvokeMonitoredItemsAsync(
                monitoredItems,
                processedItems,
                errors,
                operations => manager.SetMonitoringModeAsync(
                    context, monitoringMode, operations, cancellationToken));
        }

        /// <summary>
        /// Transfers the monitored items not processed yet with the node manager.
        /// </summary>
        public static ValueTask TransferMonitoredItemsAsync(
            this IAsyncNodeManager manager,
            OperationContext context,
            bool sendInitialValues,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            return InvokeMonitoredItemsAsync(
                monitoredItems,
                processedItems,
                errors,
                operations => manager.TransferMonitoredItemsAsync(
                    context, sendInitialValues, operations, transferOptions, cancellationToken));
        }

        private static async ValueTask InvokeMonitoredItemsAsync(
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors,
            Func<ReadOnlyMemory<MonitoredItemOperation>, ValueTask> invoke)
        {
            var indexes = new List<int>(monitoredItems.Count);
            var items = new List<IMonitoredItem>(monitoredItems.Count);
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                if (!processedItems[ii])
                {
                    indexes.Add(ii);
                    items.Add(monitoredItems[ii]);
                }
            }

            MonitoredItemOperation[] operations = NodeManagerOperations.CreateMonitoredItem(
                items, out ServiceResult[] resultErrors);
            ServiceResult[] initial = (ServiceResult[])resultErrors.Clone();
            await invoke(operations).ConfigureAwait(false);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                if (!ReferenceEquals(initial[ii], resultErrors[ii]))
                {
                    processedItems[indexes[ii]] = true;
                    errors[indexes[ii]] = resultErrors[ii];
                }
            }
        }

        private static void CopyErrors(ServiceResult[] initial, ServiceResult[] resultErrors, IList<ServiceResult> errors)
        {
            for (int ii = 0; ii < resultErrors.Length; ii++)
            {
                if (!ReferenceEquals(initial[ii], resultErrors[ii]))
                {
                    errors[ii] = resultErrors[ii];
                }
            }
        }

        private static async ValueTask<NodeHandle?[]> ResolveAsync<T>(
            IAsyncNodeManager manager,
            ArrayOf<T> requests,
            Func<T, NodeId> nodeId,
            CancellationToken cancellationToken)
        {
            var handles = new NodeHandle?[requests.Count];
            for (int ii = 0; ii < handles.Length; ii++)
            {
                handles[ii] = await manager.GetManagerHandleAsync(nodeId(requests[ii]), cancellationToken)
                    .ConfigureAwait(false);
            }
            return handles;
        }
    }
}
