// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The factory for an <see cref="AsyncNodeManagerAdapter"/>
    /// </summary>
    public static class AsyncNodeManagerAdapterFactory
    {
        /// <summary>
        /// returns an instance of <see cref="IAsyncNodeManager"/>
        /// if the NodeManager does not implement the interface uses the <see cref="AsyncNodeManagerAdapter"/>
        /// to create an IAsyncNodeManager compatible object
        /// </summary>
#if NET5_0_OR_GREATER
        [Obsolete(SyncNodeManagerDeprecation.AsyncNodeManagerAdapter,
            DiagnosticId = SyncNodeManagerDeprecation.DiagnosticId,
            UrlFormat = SyncNodeManagerDeprecation.UrlFormat)]
#else
        [Obsolete(SyncNodeManagerDeprecation.AsyncNodeManagerAdapter)]
#endif
        public static IAsyncNodeManager ToAsyncNodeManager(this INodeManager nodeManager)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }
            if (nodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager;
            }
            return s_adapters.GetValue(nodeManager, static manager => new AsyncNodeManagerAdapter(manager));
        }

        /// <summary>Preserves one async facade without keeping retired synchronous managers alive.</summary>
#pragma warning disable CS0618, UA0031 // Cache of the obsolete legacy adapter.
        private static readonly ConditionalWeakTable<INodeManager, AsyncNodeManagerAdapter> s_adapters = new();
#pragma warning restore CS0618, UA0031
    }

    /// <summary>
    /// An adapter that makes a synchronous INodeManager conform to the IAsyncNodeManager interface.
    /// </summary>
    /// <remarks>
    /// This allows synchronous, or only partially asynchronous node managers to be treated as asynchronous, which can help
    /// unify the calling logic within the MasterNodeManager.
    /// </remarks>
#if NET5_0_OR_GREATER
    [Obsolete(SyncNodeManagerDeprecation.AsyncNodeManagerAdapter,
        DiagnosticId = SyncNodeManagerDeprecation.DiagnosticId,
        UrlFormat = SyncNodeManagerDeprecation.UrlFormat)]
#else
    [Obsolete(SyncNodeManagerDeprecation.AsyncNodeManagerAdapter)]
#endif
    public class AsyncNodeManagerAdapter :
        IAsyncNodeManager,
        IAllEventsSubscriptionAsyncNodeManager,
        IDisposable,
        IAsyncDisposable,
        INodeManagerMonitoredItemSource,
        INodeManagerReadinessNotification,
        INodeManagerReloadParticipant,
        INodeManagerShutdown
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="AsyncNodeManagerAdapter"/> class.
        /// </summary>
        /// <param name="nodeManager">The synchronous node manager to wrap.</param>
        /// <exception cref="ArgumentNullException"><paramref name="nodeManager"/> is <c>null</c>.</exception>
        public AsyncNodeManagerAdapter(INodeManager nodeManager)
        {
            SyncNodeManager = nodeManager ?? throw new ArgumentNullException(nameof(nodeManager));
        }

        /// <inheritdoc/>
        public IEnumerable<string> NamespaceUris => SyncNodeManager.NamespaceUris;

        /// <inheritdoc/>
        /// <remarks>
        /// Delegates to the wrapped NodeManager when it mints NodeIds of its
        /// own. A plain <see cref="INodeManager"/> does not, and keeping the
        /// node's own NodeId is what <c>CustomNodeManager2</c> has always
        /// done, so that is the answer here too.
        /// </remarks>
        public NodeId New(ISystemContext context, NodeState node)
        {
            return SyncNodeManager is INodeIdFactory factory
                ? factory.New(context, node)
                : node.NodeId;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A synchronous NodeManager exposes no registration entry point, so
        /// a graph built against this adapter is registered by whatever
        /// created it.
        /// </remarks>
        public void AddNode(NodeState node)
        {
        }

        /// <inheritdoc/>
        /// <remarks>
        /// See <see cref="AddNode"/>.
        /// </remarks>
        public void AddRootNotifier(NodeState notifier)
        {
        }

        /// <inheritdoc/>
        public INodeManager SyncNodeManager { get; }

        /// <summary>
        /// Gets whether the wrapped manager has an actual readiness callback.
        /// </summary>
        internal bool HasReadinessParticipant => SyncNodeManager switch
        {
            SyncNodeManagerAdapter adapter => adapter.HasReadinessParticipant,
            INodeManagerReadinessInitializer or INodeManagerReadinessNotification => true,
            _ => false
        };

        /// <inheritdoc/>
        public ValueTask OnServerReadyAsync(CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is INodeManagerReadinessNotification participant)
            {
                return participant.OnServerReadyAsync(cancellationToken);
            }

            return default;
        }

        /// <inheritdoc/>
        ValueTask<ArrayOf<LocalReference>> INodeManagerReloadParticipant.PrepareReloadAsync(
            IAsyncNodeManager replacement,
            CancellationToken ct)
        {
            if (replacement is null)
            {
                throw new ArgumentNullException(nameof(replacement));
            }
            INodeManagerReloadParticipant? participant =
                SyncNodeManager.GetType() == typeof(SyncNodeManagerAdapter)
                    ? ((SyncNodeManagerAdapter)SyncNodeManager).AsyncNodeManager as INodeManagerReloadParticipant
                    : SyncNodeManager as INodeManagerReloadParticipant;
            return participant is not null
                ? participant.PrepareReloadAsync(replacement, ct)
                : throw new NotSupportedException("The wrapped NodeManager does not support safe reload.");
        }

        /// <inheritdoc/>
        ValueTask INodeManagerShutdown.PrepareForShutdownAsync()
        {
            INodeManagerShutdown? participant = SyncNodeManager.GetType() == typeof(SyncNodeManagerAdapter)
                ? ((SyncNodeManagerAdapter)SyncNodeManager).AsyncNodeManager as INodeManagerShutdown
                : SyncNodeManager as INodeManagerShutdown;
            return participant?.PrepareForShutdownAsync() ?? default;
        }

        /// <inheritdoc/>
        Func<CancellationToken, ValueTask>? INodeManagerMonitoredItemSource.GetNotificationDrain(NodeId nodeId)
        {
            return (SyncNodeManager as INodeManagerMonitoredItemSource)?.GetNotificationDrain(nodeId);
        }

        /// <inheritdoc/>
        ValueTask<ServiceResult> INodeManagerMonitoredItemSource.ValidateSourceAsync(
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            return SyncNodeManager is INodeManagerMonitoredItemSource lifecycle
                ? lifecycle.ValidateSourceAsync(monitoredItem, cancellationToken)
                : new ValueTask<ServiceResult>(
                    new ServiceResult(StatusCodes.BadNotSupported));
        }

        /// <inheritdoc/>
        ValueTask<ServiceResult> INodeManagerMonitoredItemSource.ReleaseSourceAsync(
            IMonitoredItem monitoredItem,
            long sourceRevision,
            CancellationToken cancellationToken)
        {
            return SyncNodeManager is INodeManagerMonitoredItemSource lifecycle
                ? lifecycle.ReleaseSourceAsync(monitoredItem, sourceRevision, cancellationToken)
                : new ValueTask<ServiceResult>(
                    new ServiceResult(StatusCodes.BadNotSupported));
        }

        /// <inheritdoc/>
        ValueTask<ServiceResult> INodeManagerMonitoredItemSource.AdoptSourceAsync(
            IMonitoredItem monitoredItem,
            MonitoredItemAdoption adoption,
            CancellationToken cancellationToken)
        {
            return SyncNodeManager is INodeManagerMonitoredItemSource lifecycle
                ? lifecycle.AdoptSourceAsync(monitoredItem, adoption, cancellationToken)
                : new ValueTask<ServiceResult>(
                    new ServiceResult(StatusCodes.BadNotSupported));
        }

        /// <inheritdoc/>
        public ValueTask AddReferencesAsync(
            IDictionary<NodeId, IList<IReference>> references,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.AddReferencesAsync(references, cancellationToken);
            }

            SyncNodeManager.AddReferences(references);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<ContinuationPoint?> BrowseAsync(
            OperationContext context,
            ContinuationPoint continuationPoint,
            IList<ReferenceDescription> references,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IBrowseAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.BrowseAsync(context, continuationPoint, references, cancellationToken);
            }

            SyncNodeManager.Browse(context, ref continuationPoint, references);

            // Return a completed ValueTask since the underlying call is synchronous.
            return new ValueTask<ContinuationPoint?>(continuationPoint);
        }

        /// <inheritdoc/>
        public ValueTask CallAsync(
            OperationContext context,
            ArrayOf<CallMethodRequest> methodsToCall,
            IList<CallMethodResult> results,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is ICallAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.CallAsync(context, methodsToCall, results, errors, cancellationToken);
            }

            SyncNodeManager.Call(context, methodsToCall, results, errors);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<MethodState> FindMethodStateAsync(
            OperationContext context,
            CallMethodRequest methodToCall,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is INodeManager3 nodeManager)
            {
                MethodState method = nodeManager.FindMethodState(context, methodToCall);
                return new ValueTask<MethodState>(method);
            }

            return new ValueTask<MethodState>(result: null!);
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IConditionRefreshAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.ConditionRefreshAsync(context, monitoredItems, cancellationToken);
            }

            SyncNodeManager.ConditionRefresh(context, monitoredItems);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask CreateAddressSpaceAsync(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.CreateAddressSpaceAsync(externalReferences, cancellationToken);
            }

            SyncNodeManager.CreateAddressSpace(externalReferences);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask CreateMonitoredItemsAsync(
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
            if (SyncNodeManager is ICreateMonitoredItemsAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.CreateMonitoredItemsAsync(
                    context,
                    subscriptionId,
                    publishingInterval,
                    timestampsToReturn,
                    itemsToCreate,
                    errors,
                    filterErrors,
                    monitoredItems,
                    createDurable,
                    monitoredItemIdFactory,
                    cancellationToken);
            }

            SyncNodeManager.CreateMonitoredItems(
                context,
                subscriptionId,
                publishingInterval,
                timestampsToReturn,
                itemsToCreate,
                errors,
                filterErrors,
                monitoredItems,
                createDurable,
                monitoredItemIdFactory);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.DeleteAddressSpaceAsync(cancellationToken);
            }

            SyncNodeManager.DeleteAddressSpace();

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IDeleteMonitoredItemsAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.DeleteMonitoredItemsAsync(
                    context,
                    monitoredItems,
                    processedItems,
                    errors,
                    cancellationToken);
            }

            SyncNodeManager.DeleteMonitoredItems(context, monitoredItems, processedItems, errors);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> DeleteReferenceAsync(
            object sourceHandle,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            bool deleteBidirectional,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.DeleteReferenceAsync(sourceHandle,
                                                             referenceTypeId,
                                                             isInverse,
                                                             targetId,
                                                             deleteBidirectional,
                                                             cancellationToken);
            }

            ServiceResult result = SyncNodeManager.DeleteReference(sourceHandle,
                                                                 referenceTypeId,
                                                                 isInverse,
                                                                 targetId,
                                                                 deleteBidirectional);

            // Return a completed ValueTask since the underlying call is synchronous.
            return new ValueTask<ServiceResult>(result);
        }

        /// <inheritdoc/>
        public ValueTask<object?> GetManagerHandleAsync(NodeId nodeId, CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.GetManagerHandleAsync(nodeId, cancellationToken);
            }

            object? handle = SyncNodeManager.GetManagerHandle(nodeId);

            // Return a completed ValueTask since the underlying call is synchronous.
            return new ValueTask<object?>(handle);
        }

        /// <inheritdoc/>
        public ValueTask<NodeMetadata?> GetNodeMetadataAsync(
            OperationContext context,
            object targetHandle,
            BrowseResultMask resultMask,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.GetNodeMetadataAsync(context, targetHandle, resultMask, cancellationToken);
            }

            NodeMetadata? nodeMetadata = SyncNodeManager.GetNodeMetadata(context, targetHandle, resultMask);

            // Return a completed ValueTask since the underlying call is synchronous.
            return new ValueTask<NodeMetadata?>(nodeMetadata);
        }

        /// <inheritdoc/>
        public ValueTask<NodeMetadata?> GetPermissionMetadataAsync(
            OperationContext context,
            object targetHandle,
            BrowseResultMask resultMask,
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.GetPermissionMetadataAsync(
                    context,
                    targetHandle,
                    resultMask,
                    uniqueNodesServiceAttributesCache,
                    permissionsOnly,
                    cancellationToken);
            }
            if (SyncNodeManager is INodeManager2 nodeManager2)
            {
                NodeMetadata? nodeMetadata = nodeManager2.GetPermissionMetadata(
                    context,
                    targetHandle,
                    resultMask,
                    uniqueNodesServiceAttributesCache,
                    permissionsOnly);
                return new ValueTask<NodeMetadata?>(nodeMetadata);
            }

            return new ValueTask<NodeMetadata?>((NodeMetadata?)null);
        }

        /// <inheritdoc/>
        public ValueTask HistoryReadAsync(
            OperationContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<HistoryReadResult> results,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IHistoryReadAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.HistoryReadAsync(
                    context,
                    details,
                    timestampsToReturn,
                    releaseContinuationPoints,
                    nodesToRead,
                    results,
                    errors,
                    cancellationToken);
            }

            SyncNodeManager.HistoryRead(
                context,
                details,
                timestampsToReturn,
                releaseContinuationPoints,
                nodesToRead,
                results,
                errors);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask HistoryUpdateAsync(
            OperationContext context,
            Type detailsType,
            ArrayOf<HistoryUpdateDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IHistoryUpdateAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.HistoryUpdateAsync(
                    context,
                    detailsType,
                    nodesToUpdate,
                    results,
                    errors,
                    cancellationToken);
            }

            SyncNodeManager.HistoryUpdate(
                context,
                detailsType,
                nodesToUpdate,
                results,
                errors);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<bool> IsNodeInViewAsync(
            OperationContext context,
            NodeId viewId,
            object nodeHandle,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.IsNodeInViewAsync(context, viewId, nodeHandle, cancellationToken);
            }

            if (SyncNodeManager is INodeManager2 nodeManager2)
            {
                bool result = nodeManager2.IsNodeInView(context, viewId, nodeHandle);
                return new ValueTask<bool>(result);
            }

            throw new NotImplementedException();
        }

        /// <inheritdoc/>
        public ValueTask ModifyMonitoredItemsAsync(OperationContext context,
            TimestampsToReturn timestampsToReturn,
            IList<IMonitoredItem> monitoredItems,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterErrors,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IModifyMonitoredItemsAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.ModifyMonitoredItemsAsync(
                    context,
                    timestampsToReturn,
                    monitoredItems,
                    itemsToModify,
                    errors,
                    filterErrors,
                    cancellationToken);
            }

            SyncNodeManager.ModifyMonitoredItems(
                context,
                timestampsToReturn,
                monitoredItems,
                itemsToModify,
                errors,
                filterErrors);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask ReadAsync(OperationContext context,
            double maxAge,
            ArrayOf<ReadValueId> nodesToRead,
            NodeOperationState[] states,
            IList<DataValue> values,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IReadAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.ReadAsync(
                    context,
                    maxAge,
                    nodesToRead,
                    states,
                    values,
                    errors,
                    cancellationToken);
            }

            SyncNodeManager.Read(context, maxAge, nodesToRead, states, values, errors);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.RestoreMonitoredItemsAsync(itemsToRestore, monitoredItems, savedOwnerIdentity, cancellationToken);
            }

            SyncNodeManager.RestoreMonitoredItems(itemsToRestore, monitoredItems, savedOwnerIdentity);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.SessionClosingAsync(context, sessionId, deleteSubscriptions, cancellationToken);
            }

            if (SyncNodeManager is INodeManager2 nodeManager2)
            {
                nodeManager2.SessionClosing(context, sessionId, deleteSubscriptions);
            }

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask SessionActivatedAsync(
            OperationContext context,
            NodeId sessionId,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.SessionActivatedAsync(context, sessionId, cancellationToken);
            }

            if (SyncNodeManager is INodeManager3 nodeManager3)
            {
                nodeManager3.SessionActivated(context, sessionId);
            }

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is ISetMonitoringModeAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.SetMonitoringModeAsync(
                    context,
                    monitoringMode,
                    monitoredItems,
                    processedItems,
                    errors,
                    cancellationToken);
            }

            SyncNodeManager.SetMonitoringMode(
                context,
                monitoringMode,
                monitoredItems,
                processedItems,
                errors);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        [Obsolete(EventSubscriptionDeprecation.AllEventsWithoutBinding)]
        public ValueTask<ServiceResult> SubscribeToAllEventsAsync(
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken = default)
        {
            return SubscribeToAllEventsAsync(
                context, subscriptionId, monitoredItem, unsubscribe, binding: null, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> SubscribeToAllEventsAsync(
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAllEventsSubscriptionAsyncNodeManager target)
            {
                return target.SubscribeToAllEventsAsync(
                    context,
                    subscriptionId,
                    monitoredItem,
                    unsubscribe,
                    binding,
                    cancellationToken);
            }
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return AllEventsSubscriptionDispatch.SubscribeToAllEventsAsync(
                    asyncNodeManager,
                    context,
                    subscriptionId,
                    monitoredItem,
                    unsubscribe,
                    binding,
                    cancellationToken);
            }

            ServiceResult result = SyncNodeManager.SubscribeToAllEvents(
                context,
                subscriptionId,
                monitoredItem,
                unsubscribe);

            // Return a completed ValueTask since the underlying call is synchronous.
            return new ValueTask<ServiceResult>(result);
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> SubscribeToEventsAsync(
            OperationContext context,
            object sourceId,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.SubscribeToEventsAsync(
                    context,
                    sourceId,
                    subscriptionId,
                    monitoredItem,
                    unsubscribe,
                    cancellationToken);
            }

            ServiceResult result = SyncNodeManager.SubscribeToEvents(
                context,
                sourceId,
                subscriptionId,
                monitoredItem,
                unsubscribe);

            // Return a completed ValueTask since the underlying call is synchronous.
            return new ValueTask<ServiceResult>(result);
        }

        /// <inheritdoc/>
        public ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is ITransferMonitoredItemsAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.TransferMonitoredItemsAsync(
                    context,
                    sendInitialValues,
                    monitoredItems,
                    processedItems,
                    errors,
                    transferOptions,
                    cancellationToken);
            }

            SyncNodeManager.TransferMonitoredItems(
                context,
                sendInitialValues,
                monitoredItems,
                processedItems,
                errors,
                transferOptions);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask TranslateBrowsePathAsync(
            OperationContext context,
            object sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is ITranslateBrowsePathAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.TranslateBrowsePathAsync(context, sourceHandle, relativePath, targetIds, unresolvedTargetIds, cancellationToken);
            }

            SyncNodeManager.TranslateBrowsePath(context, sourceHandle, relativePath, targetIds, unresolvedTargetIds);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask WriteAsync(
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            NodeOperationState[] states,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IWriteAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.WriteAsync(context, nodesToWrite, states, errors, cancellationToken);
            }

            SyncNodeManager.Write(context, nodesToWrite, states, errors);

            // Return a completed ValueTask since the underlying call is synchronous.
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> ValidateEventRolePermissionsAsync(
            IEventMonitoredItem monitoredItem,
            IFilterTarget filterTarget,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.ValidateEventRolePermissionsAsync(monitoredItem, filterTarget, cancellationToken);
            }

            if (SyncNodeManager is INodeManager3 nodeManager2)
            {
                return new ValueTask<ServiceResult>(nodeManager2.ValidateEventRolePermissions(monitoredItem, filterTarget));
            }

            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> ValidateRolePermissionsAsync(
            OperationContext operationContext,
            NodeId nodeId,
            PermissionType requestedPermission,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is IAsyncNodeManager asyncNodeManager)
            {
                return asyncNodeManager.ValidateRolePermissionsAsync(operationContext, nodeId, requestedPermission, cancellationToken);
            }

            if (SyncNodeManager is INodeManager3 nodeManager2)
            {
                return new ValueTask<ServiceResult>(nodeManager2.ValidateRolePermissions(operationContext, nodeId, requestedPermission));
            }

            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <inheritdoc/>
        public bool IsMultipleEventConsumerNode(NodeId nodeId)
        {
            return false;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The legacy synchronous <see cref="INodeManager"/> contract does not
        /// expose NodeManagement service hooks. Adapted managers therefore
        /// opt out by returning <c>false</c>; the master dispatcher rejects
        /// per-item requests with <see cref="StatusCodes.BadUserAccessDenied"/>.
        /// </remarks>
        public bool AllowNodeManagement
            => SyncNodeManager is INodeManagementAsyncNodeManager nm && nm.AllowNodeManagement;

        /// <inheritdoc/>
        public ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is INodeManagementAsyncNodeManager nm)
            {
                return nm.AddNodeAsync(context, item, cancellationToken);
            }
            return new ValueTask<(ServiceResult, NodeId)>(
                (new ServiceResult(StatusCodes.BadServiceUnsupported), NodeId.Null));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> DeleteNodeAsync(
            OperationContext context,
            DeleteNodesItem item,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is INodeManagementAsyncNodeManager nm)
            {
                return nm.DeleteNodeAsync(context, item, cancellationToken);
            }
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadServiceUnsupported));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> AddReferenceAsync(
            OperationContext context,
            AddReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is INodeManagementAsyncNodeManager nm)
            {
                return nm.AddReferenceAsync(context, item, cancellationToken);
            }
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadServiceUnsupported));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> DeleteReferenceAsync(
            OperationContext context,
            DeleteReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            if (SyncNodeManager is INodeManagementAsyncNodeManager nm)
            {
                return nm.DeleteReferenceAsync(context, item, cancellationToken);
            }
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadServiceUnsupported));
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Initiates disposal and awaits the wrapped manager's asynchronous cleanup when supported.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            IAsyncDisposable? asynchronous = SyncNodeManager is SyncNodeManagerAdapter adapter
                ? adapter.AsyncNodeManager as IAsyncDisposable
                : SyncNodeManager as IAsyncDisposable;
            if (asynchronous is not null)
            {
                await asynchronous.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                Dispose();
            }
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (SyncNodeManager is SyncNodeManagerAdapter adapter)
                {
                    (adapter.AsyncNodeManager as IDisposable)?.Dispose();
                }
                else
                {
                    (SyncNodeManager as IDisposable)?.Dispose();
                }
            }
        }
    }
}
