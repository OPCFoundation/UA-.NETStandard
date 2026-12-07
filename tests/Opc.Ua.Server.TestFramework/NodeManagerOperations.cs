// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.TestFramework
{
    /// <summary>
    /// Creates the operations the dispatcher routes to a node manager, for tests that call
    /// a node manager directly instead of through the master node manager.
    /// </summary>
    /// <remarks>
    /// The operations of one call share the result arrays returned with them; an operation
    /// starts as <see cref="StatusCodes.BadNodeIdUnknown"/> (an operation the node manager
    /// leaves alone), like the operations of the dispatcher. The handles are the routed
    /// handles: pass the handles the node manager resolves, or use the overloads that call
    /// a node manager and resolve them with
    /// <see cref="IAsyncNodeManager.GetManagerHandleAsync(NodeId, CancellationToken)"/>.
    /// </remarks>
    public static class NodeManagerOperations
    {
        /// <summary>
        /// Creates read operations.
        /// </summary>
        public static ReadOperation[] CreateRead(
            ArrayOf<ReadValueId> requests,
            NodeHandle?[] handles,
            out DataValue[] values,
            out ServiceResult[] errors)
        {
            values = new DataValue[requests.Count];
            errors = CreateErrors(requests.Count, StatusCodes.BadNodeIdUnknown);
            var batch = new OperationBatch<ReadValueId, DataValue>(requests, handles, null, values, errors);
            var operations = new ReadOperation[requests.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new ReadOperation(batch, ii);
            }
            return operations;
        }

        /// <summary>
        /// Creates write operations.
        /// </summary>
        public static WriteOperation[] CreateWrite(
            ArrayOf<WriteValue> requests,
            NodeHandle?[] handles,
            out ServiceResult[] errors)
        {
            errors = CreateErrors(requests.Count, StatusCodes.BadNodeIdUnknown);
            var batch = new OperationBatch<WriteValue, bool>(requests, handles, null, null, errors);
            var operations = new WriteOperation[requests.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new WriteOperation(batch, ii);
            }
            return operations;
        }

        /// <summary>
        /// Creates call operations.
        /// </summary>
        public static CallOperation[] CreateCall(
            ArrayOf<CallMethodRequest> requests,
            NodeHandle?[] handles,
            out CallMethodResult[] results,
            out ServiceResult[] errors)
        {
            return CreateCall(requests, handles, null, out results, out errors);
        }

        /// <summary>
        /// Creates call operations with the methods the routing resolved.
        /// </summary>
        public static CallOperation[] CreateCall(
            ArrayOf<CallMethodRequest> requests,
            NodeHandle?[] handles,
            MethodState?[]? methods,
            out CallMethodResult[] results,
            out ServiceResult[] errors)
        {
            results = new CallMethodResult[requests.Count];
            errors = CreateErrors(requests.Count, StatusCodes.BadNodeIdUnknown);
            var batch = new OperationBatch<CallMethodRequest, CallMethodResult>(requests, handles, null, results, errors)
            {
                Methods = methods
            };
            var operations = new CallOperation[requests.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new CallOperation(batch, ii);
            }
            return operations;
        }

        /// <summary>
        /// Resolves the methods of calls on the objects of the handles with the node manager,
        /// as the dispatcher does before it calls the node manager.
        /// </summary>
        /// <returns>
        /// The methods by request index, and the result of a call whose resolution failed.
        /// </returns>
        public static async ValueTask<(MethodState?[] Methods, ServiceResult?[] Errors)> ResolveMethodsAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            ArrayOf<CallMethodRequest> requests,
            NodeHandle?[] handles,
            CancellationToken cancellationToken = default)
        {
            var methods = new MethodState?[requests.Count];
            var errors = new ServiceResult?[requests.Count];
            for (int ii = 0; ii < methods.Length; ii++)
            {
                if (handles[ii] == null)
                {
                    continue;
                }
                try
                {
                    methods[ii] = await manager.FindMethodStateAsync(
                        context, requests[ii], handles[ii], null, cancellationToken).ConfigureAwait(false);
                }
                catch (ServiceResultException exception)
                {
                    errors[ii] = new ServiceResult(exception);
                }
            }
            return (methods, errors);
        }

        /// <summary>
        /// Creates the call operations the dispatcher passes to the node manager: resolves the
        /// objects and the methods with it and leaves out the calls it did not resolve.
        /// </summary>
        /// <returns>
        /// The routed operations, and the results and errors of all calls by request index.
        /// </returns>
        public static async ValueTask<(CallOperation[] Operations, CallMethodResult[] Results, ServiceResult[] Errors)>
            CreateRoutedCallAsync(
                IAsyncNodeManager manager,
                OperationContext context,
                ArrayOf<CallMethodRequest> requests,
                CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveHandlesAsync(
                manager, Map(requests, r => r.ObjectId), cancellationToken).ConfigureAwait(false);
            (MethodState?[] methods, ServiceResult?[] resolveErrors) = await ResolveMethodsAsync(
                manager, context, requests, handles, cancellationToken).ConfigureAwait(false);
            CallOperation[] all = CreateCall(
                requests, handles, methods, out CallMethodResult[] results, out ServiceResult[] errors);
            var routed = new List<CallOperation>(all.Length);
            for (int ii = 0; ii < all.Length; ii++)
            {
                if (resolveErrors[ii] is { } error)
                {
                    errors[ii] = error;
                }
                else if (handles[ii] != null)
                {
                    routed.Add(all[ii]);
                }
            }
            return (routed.ToArray(), results, errors);
        }

        /// <summary>
        /// Creates history read operations.
        /// </summary>
        public static HistoryReadOperation[] CreateHistoryRead(
            ArrayOf<HistoryReadValueId> requests,
            NodeHandle?[] handles,
            out HistoryReadResult[] results,
            out ServiceResult[] errors)
        {
            results = new HistoryReadResult[requests.Count];
            errors = CreateErrors(requests.Count, StatusCodes.BadNodeIdUnknown);
            var batch = new OperationBatch<HistoryReadValueId, HistoryReadResult>(requests, handles, null, results, errors);
            var operations = new HistoryReadOperation[requests.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new HistoryReadOperation(batch, ii);
            }
            return operations;
        }

        /// <summary>
        /// Creates history update operations.
        /// </summary>
        public static HistoryUpdateOperation[] CreateHistoryUpdate(
            ArrayOf<HistoryUpdateDetails> requests,
            NodeHandle?[] handles,
            out HistoryUpdateResult[] results,
            out ServiceResult[] errors)
        {
            results = new HistoryUpdateResult[requests.Count];
            errors = CreateErrors(requests.Count, StatusCodes.BadNodeIdUnknown);
            var batch = new OperationBatch<HistoryUpdateDetails, HistoryUpdateResult>(requests, handles, null, results, errors);
            var operations = new HistoryUpdateOperation[requests.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new HistoryUpdateOperation(batch, ii);
            }
            return operations;
        }

        /// <summary>
        /// Creates monitored item create operations.
        /// </summary>
        public static MonitoredItemCreateOperation[] CreateMonitoredItemCreate(
            ArrayOf<MonitoredItemCreateRequest> requests,
            NodeHandle?[] handles,
            out IMonitoredItem?[] monitoredItems,
            out MonitoringFilterResult?[] filterResults,
            out ServiceResult[] errors)
        {
            monitoredItems = new IMonitoredItem?[requests.Count];
            filterResults = new MonitoringFilterResult?[requests.Count];
            errors = CreateErrors(requests.Count, StatusCodes.BadNodeIdUnknown);
            var batch = new OperationBatch<MonitoredItemCreateRequest, bool>(
                requests,
                handles,
                null,
                null,
                errors,
                filterResults!,
                monitoredItems!);
            var operations = new MonitoredItemCreateOperation[requests.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new MonitoredItemCreateOperation(batch, ii);
            }
            return operations;
        }

        /// <summary>
        /// Creates monitored item modify operations.
        /// </summary>
        public static MonitoredItemModifyOperation[] CreateMonitoredItemModify(
            ArrayOf<MonitoredItemModifyRequest> requests,
            IList<IMonitoredItem> monitoredItems,
            out MonitoringFilterResult?[] filterResults,
            out ServiceResult[] errors)
        {
            filterResults = new MonitoringFilterResult?[requests.Count];
            errors = CreateErrors(requests.Count, StatusCodes.BadMonitoredItemIdInvalid);
            var batch = new OperationBatch<MonitoredItemModifyRequest, bool>(
                requests,
                null,
                null,
                null,
                errors,
                filterResults!,
                monitoredItems);
            var operations = new MonitoredItemModifyOperation[requests.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new MonitoredItemModifyOperation(batch, ii);
            }
            return operations;
        }

        /// <summary>
        /// Creates operations on monitored items (delete, set monitoring mode, transfer).
        /// </summary>
        public static MonitoredItemOperation[] CreateMonitoredItem(
            IList<IMonitoredItem> monitoredItems,
            out ServiceResult[] errors)
        {
            errors = CreateErrors(monitoredItems.Count, StatusCodes.BadMonitoredItemIdInvalid);
            var items = new IMonitoredItem[monitoredItems.Count];
            monitoredItems.CopyTo(items, 0);
            var batch = new OperationBatch<IMonitoredItem, bool>(
                items.ToArrayOf(),
                null,
                null,
                null,
                errors,
                null,
                items);
            var operations = new MonitoredItemOperation[items.Length];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new MonitoredItemOperation(batch, ii);
            }
            return operations;
        }

        /// <summary>
        /// Resolves the handles of nodes with the node manager.
        /// </summary>
        public static async ValueTask<NodeHandle?[]> ResolveHandlesAsync(
            IAsyncNodeManager manager,
            IReadOnlyList<NodeId> nodeIds,
            CancellationToken cancellationToken = default)
        {
            var handles = new NodeHandle?[nodeIds.Count];
            for (int ii = 0; ii < handles.Length; ii++)
            {
                handles[ii] = await manager.GetManagerHandleAsync(nodeIds[ii], cancellationToken)
                    .ConfigureAwait(false);
            }
            return handles;
        }

        /// <summary>
        /// Reads nodes of the node manager, resolving the handles with it.
        /// </summary>
        public static async ValueTask<(DataValue[] Values, ServiceResult[] Errors)> ReadAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            double maxAge,
            ArrayOf<ReadValueId> nodesToRead,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveHandlesAsync(
                manager, Map(nodesToRead, r => r.NodeId), cancellationToken).ConfigureAwait(false);
            ReadOperation[] operations = CreateRead(nodesToRead, handles, out DataValue[] values, out ServiceResult[] errors);
            await manager.ReadAsync(context, maxAge, operations, cancellationToken).ConfigureAwait(false);
            return (values, errors);
        }

        /// <summary>
        /// Writes nodes of the node manager, resolving the handles with it.
        /// </summary>
        public static async ValueTask<ServiceResult[]> WriteAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveHandlesAsync(
                manager, Map(nodesToWrite, r => r.NodeId), cancellationToken).ConfigureAwait(false);
            WriteOperation[] operations = CreateWrite(nodesToWrite, handles, out ServiceResult[] errors);
            await manager.WriteAsync(context, operations, cancellationToken).ConfigureAwait(false);
            return errors;
        }

        /// <summary>
        /// Calls methods of the node manager, resolving the objects and the methods with it.
        /// </summary>
        public static async ValueTask<(CallMethodResult[] Results, ServiceResult[] Errors)> CallAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            ArrayOf<CallMethodRequest> methodsToCall,
            CancellationToken cancellationToken = default)
        {
            (CallOperation[] operations, CallMethodResult[] results, ServiceResult[] errors) =
                await CreateRoutedCallAsync(manager, context, methodsToCall, cancellationToken).ConfigureAwait(false);
            await manager.CallAsync(context, operations, cancellationToken).ConfigureAwait(false);
            return (results, errors);
        }

        /// <summary>
        /// Reads the history of nodes of the node manager, resolving the handles with it.
        /// </summary>
        public static async ValueTask<(HistoryReadResult[] Results, ServiceResult[] Errors)> HistoryReadAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ArrayOf<HistoryReadValueId> nodesToRead,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveHandlesAsync(
                manager, Map(nodesToRead, r => r.NodeId), cancellationToken).ConfigureAwait(false);
            HistoryReadOperation[] operations = CreateHistoryRead(
                nodesToRead, handles, out HistoryReadResult[] results, out ServiceResult[] errors);
            await manager.HistoryReadAsync(
                context,
                details,
                timestampsToReturn,
                releaseContinuationPoints,
                operations,
                cancellationToken).ConfigureAwait(false);
            return (results, errors);
        }

        /// <summary>
        /// Updates the history of nodes of the node manager, resolving the handles with it.
        /// </summary>
        public static async ValueTask<(HistoryUpdateResult[] Results, ServiceResult[] Errors)> HistoryUpdateAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            Type detailsType,
            ArrayOf<HistoryUpdateDetails> nodesToUpdate,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveHandlesAsync(
                manager, Map(nodesToUpdate, r => r.NodeId), cancellationToken).ConfigureAwait(false);
            HistoryUpdateOperation[] operations = CreateHistoryUpdate(
                nodesToUpdate, handles, out HistoryUpdateResult[] results, out ServiceResult[] errors);
            await manager.HistoryUpdateAsync(context, detailsType, operations, cancellationToken)
                .ConfigureAwait(false);
            return (results, errors);
        }

        /// <summary>
        /// Creates monitored items of the node manager, resolving the handles with it.
        /// </summary>
        public static async ValueTask<(
            IMonitoredItem?[] MonitoredItems,
            MonitoringFilterResult?[] FilterResults,
            ServiceResult[] Errors)> CreateMonitoredItemsAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default)
        {
            NodeHandle?[] handles = await ResolveHandlesAsync(
                manager, Map(itemsToCreate, r => r.ItemToMonitor.NodeId), cancellationToken).ConfigureAwait(false);
            MonitoredItemCreateOperation[] operations = CreateMonitoredItemCreate(
                itemsToCreate,
                handles,
                out IMonitoredItem?[] monitoredItems,
                out MonitoringFilterResult?[] filterResults,
                out ServiceResult[] errors);
            await manager.CreateMonitoredItemsAsync(
                context,
                subscriptionId,
                publishingInterval,
                timestampsToReturn,
                operations,
                createDurable,
                monitoredItemIdFactory,
                cancellationToken).ConfigureAwait(false);
            return (monitoredItems, filterResults, errors);
        }

        /// <summary>
        /// Modifies monitored items of the node manager.
        /// </summary>
        public static async ValueTask<(
            MonitoringFilterResult?[] FilterResults,
            ServiceResult[] Errors)> ModifyMonitoredItemsAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            IList<IMonitoredItem> monitoredItems,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            CancellationToken cancellationToken = default)
        {
            MonitoredItemModifyOperation[] operations = CreateMonitoredItemModify(
                itemsToModify,
                monitoredItems,
                out MonitoringFilterResult?[] filterResults,
                out ServiceResult[] errors);
            await manager.ModifyMonitoredItemsAsync(context, timestampsToReturn, operations, cancellationToken)
                .ConfigureAwait(false);
            return (filterResults, errors);
        }

        /// <summary>
        /// Deletes monitored items of the node manager.
        /// </summary>
        public static async ValueTask<ServiceResult[]> DeleteMonitoredItemsAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            MonitoredItemOperation[] operations = CreateMonitoredItem(monitoredItems, out ServiceResult[] errors);
            await manager.DeleteMonitoredItemsAsync(context, operations, cancellationToken).ConfigureAwait(false);
            return errors;
        }

        /// <summary>
        /// Changes the monitoring mode of monitored items of the node manager.
        /// </summary>
        public static async ValueTask<ServiceResult[]> SetMonitoringModeAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            MonitoringMode monitoringMode,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            MonitoredItemOperation[] operations = CreateMonitoredItem(monitoredItems, out ServiceResult[] errors);
            await manager.SetMonitoringModeAsync(context, monitoringMode, operations, cancellationToken)
                .ConfigureAwait(false);
            return errors;
        }

        /// <summary>
        /// Transfers monitored items of the node manager.
        /// </summary>
        public static async ValueTask<ServiceResult[]> TransferMonitoredItemsAsync(
            IAsyncNodeManager manager,
            OperationContext context,
            bool sendInitialValues,
            IList<IMonitoredItem> monitoredItems,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            MonitoredItemOperation[] operations = CreateMonitoredItem(monitoredItems, out ServiceResult[] errors);
            await manager.TransferMonitoredItemsAsync(
                context,
                sendInitialValues,
                operations,
                transferOptions,
                cancellationToken).ConfigureAwait(false);
            return errors;
        }

        private static ServiceResult[] CreateErrors(int count, StatusCode code)
        {
            var errors = new ServiceResult[count];
            for (int ii = 0; ii < errors.Length; ii++)
            {
                errors[ii] = new ServiceResult(code);
            }
            return errors;
        }

        private static NodeId[] Map<T>(ArrayOf<T> requests, Func<T, NodeId> nodeId)
        {
            var nodeIds = new NodeId[requests.Count];
            for (int ii = 0; ii < nodeIds.Length; ii++)
            {
                nodeIds[ii] = nodeId(requests[ii]);
            }
            return nodeIds;
        }
    }
}
