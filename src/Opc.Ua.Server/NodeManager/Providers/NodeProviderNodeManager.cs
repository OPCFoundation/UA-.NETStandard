// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Hosts a raw <see cref="INodeProvider"/> as a node manager: answers the
    /// operations of capabilities the provider does not have, and derives Browse and
    /// TranslateBrowsePath from <see cref="INodeProvider.GetReferencesAsync"/>.
    /// </summary>
    internal sealed class NodeProviderNodeManager : IAsyncNodeManager, IAsyncDisposable
    {
        public NodeProviderNodeManager(INodeProviderContext context, INodeProvider provider)
        {
            m_context = context;
            m_provider = provider;
            m_logger = context.Telemetry.CreateLogger<NodeProviderNodeManager>();
        }

        /// <summary>
        /// The hosted provider.
        /// </summary>
        public INodeProvider Provider => m_provider;

        /// <inheritdoc/>
        public IEnumerable<string> NamespaceUris => m_provider.NamespaceUris;

        /// <inheritdoc/>
        public bool AllowNodeManagement => false;

        /// <inheritdoc/>
        public ValueTask CreateAddressSpaceAsync(
            ExternalReferences externalReferences,
            CancellationToken cancellationToken = default)
        {
            return m_provider.StartAsync(m_context, externalReferences, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            return m_provider.StopAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            switch (m_provider)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }

        /// <inheritdoc/>
        public ValueTask<NodeHandle?> GetManagerHandleAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return m_provider.ResolveAsync(nodeId, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<NodeMetadata?> GetNodeMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            CancellationToken cancellationToken = default)
        {
            return m_provider.GetMetadataAsync(context, targetHandle, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<NodeMetadata?> GetPermissionMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            CancellationToken cancellationToken = default)
        {
            return m_provider.GetMetadataAsync(context, targetHandle, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return m_provider.ReadAsync(context, maxAge, operations, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask WriteAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken = default)
        {
            if (m_provider is IWritableNodeProvider writable)
            {
                return writable.WriteAsync(context, operations, cancellationToken);
            }
            foreach (WriteOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadNotWritable);
            }
            return default;
        }

        /// <inheritdoc/>
        public async ValueTask<MethodState?> FindMethodStateAsync(
            OperationContext context,
            CallMethodRequest methodToCall,
            NodeHandle? objectHandle,
            NodeState? objectNode,
            CancellationToken cancellationToken = default)
        {
            if (m_provider is not ICallableNodeProvider)
            {
                return null;
            }

            // the method is a node of this provider: describe it so the dispatcher can
            // check the Call permission, the provider validates the pairing.
            NodeHandle? methodHandle = await m_provider
                .ResolveAsync(methodToCall.MethodId, cancellationToken)
                .ConfigureAwait(false);
            if (methodHandle == null)
            {
                // the dispatcher checks no permissions for a method it does not know.
                throw new ServiceResultException(StatusCodes.BadMethodInvalid);
            }
            NodeMetadata? metadata = await m_provider
                .GetMetadataAsync(context, methodHandle, cancellationToken)
                .ConfigureAwait(false);
            if (metadata == null || metadata.NodeClass != NodeClass.Method)
            {
                throw new ServiceResultException(StatusCodes.BadMethodInvalid);
            }
            return new MethodState(null)
            {
                NodeId = methodToCall.MethodId,
                BrowseName = metadata.BrowseName,
                DisplayName = metadata.DisplayName,
                Executable = metadata.Executable,
                UserExecutable = metadata.Executable,
                RolePermissions = metadata.RolePermissions,
                UserRolePermissions = metadata.UserRolePermissions,
                AccessRestrictions = metadata.AccessRestrictions
            };
        }

        /// <inheritdoc/>
        public ValueTask CallAsync(
            OperationContext context,
            ReadOnlyMemory<CallOperation> operations,
            CancellationToken cancellationToken = default)
        {
            if (m_provider is ICallableNodeProvider callable)
            {
                return callable.CallAsync(context, operations, cancellationToken);
            }
            foreach (CallOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadNotImplemented);
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask HistoryReadAsync(
            OperationContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ReadOnlyMemory<HistoryReadOperation> operations,
            CancellationToken cancellationToken = default)
        {
            foreach (HistoryReadOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask HistoryUpdateAsync(
            OperationContext context,
            Type detailsType,
            ReadOnlyMemory<HistoryUpdateOperation> operations,
            CancellationToken cancellationToken = default)
        {
            foreach (HistoryUpdateOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <inheritdoc/>
        public async ValueTask<ContinuationPoint?> BrowseAsync(
            OperationContext context,
            ContinuationPoint continuationPoint,
            IList<ReferenceDescription> references,
            CancellationToken cancellationToken = default)
        {
            if (continuationPoint == null)
            {
                throw new ArgumentNullException(nameof(continuationPoint));
            }
            if (references == null)
            {
                throw new ArgumentNullException(nameof(references));
            }

            if (continuationPoint.Data is not List<ReferenceDescription> pending)
            {
                if (!ViewDescription.IsDefault(continuationPoint.View))
                {
                    throw new ServiceResultException(StatusCodes.BadViewIdUnknown);
                }
                IReadOnlyList<NodeReference> all = await GetReferencesAsync(
                    context, continuationPoint.NodeToBrowse, cancellationToken).ConfigureAwait(false);
                pending = new List<ReferenceDescription>(all.Count);
                foreach (NodeReference reference in all)
                {
                    if (!Matches(
                        reference,
                        continuationPoint.BrowseDirection,
                        continuationPoint.ReferenceTypeId,
                        continuationPoint.IncludeSubtypes))
                    {
                        continue;
                    }
                    var description = new ReferenceDescription { NodeId = reference.TargetId };
                    description.SetReferenceType(
                        continuationPoint.ResultMask,
                        reference.ReferenceTypeId,
                        !reference.IsInverse);
                    if (reference.TargetId.IsAbsolute)
                    {
                        // remote targets are only returned when no node class filter applies.
                        if (continuationPoint.NodeClassMask != 0)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        // the dispatcher fills the target attributes and applies the node
                        // class filter, for targets of this provider and of others alike.
                        description.Unfiltered = true;
                    }
                    pending.Add(description);
                }
                continuationPoint.Data = pending;
                continuationPoint.Index = 0;
            }

            int index = continuationPoint.Index;
            while (index < pending.Count)
            {
                if (!await IsTargetVisibleAsync(context, pending[index], cancellationToken).ConfigureAwait(false))
                {
                    index++;
                    continue;
                }
                if (continuationPoint.MaxResultsToReturn != 0 &&
                    references.Count >= continuationPoint.MaxResultsToReturn)
                {
                    continuationPoint.Index = index;
                    return continuationPoint;
                }
                references.Add(pending[index++]);
            }

            continuationPoint.Dispose();
            return null;
        }

        /// <inheritdoc/>
        public async ValueTask TranslateBrowsePathAsync(
            OperationContext context,
            NodeHandle sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            CancellationToken cancellationToken = default)
        {
            if (sourceHandle == null)
            {
                throw new ArgumentNullException(nameof(sourceHandle));
            }
            if (relativePath == null)
            {
                throw new ArgumentNullException(nameof(relativePath));
            }
            if (targetIds == null)
            {
                throw new ArgumentNullException(nameof(targetIds));
            }

            IReadOnlyList<NodeReference> references = await GetReferencesAsync(
                context, sourceHandle, cancellationToken).ConfigureAwait(false);
            BrowseDirection direction = relativePath.IsInverse ? BrowseDirection.Inverse : BrowseDirection.Forward;
            foreach (NodeReference reference in references)
            {
                if (!Matches(reference, direction, relativePath.ReferenceTypeId, relativePath.IncludeSubtypes))
                {
                    continue;
                }
                if (reference.TargetId.IsAbsolute)
                {
                    continue;
                }
                var targetId = ExpandedNodeId.ToNodeId(reference.TargetId, m_context.NamespaceUris);
                NodeHandle? targetHandle = await m_provider
                    .ResolveAsync(targetId, cancellationToken)
                    .ConfigureAwait(false);
                if (targetHandle == null)
                {
                    // a node of another provider: the dispatcher checks its browse name.
                    unresolvedTargetIds?.Add(targetId);
                    continue;
                }
                NodeMetadata? target = await m_provider
                    .GetMetadataAsync(context, targetHandle, cancellationToken)
                    .ConfigureAwait(false);
                if (target != null &&
                    target.BrowseName == relativePath.TargetName &&
                    !targetIds.Contains(reference.TargetId))
                {
                    targetIds.Add(reference.TargetId);
                }
            }
        }

        /// <inheritdoc/>
        public ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default)
        {
            if (m_provider is IMonitoringNodeProvider monitoring)
            {
                return monitoring.CreateMonitoredItemsAsync(
                    context,
                    subscriptionId,
                    publishingInterval,
                    timestampsToReturn,
                    operations,
                    createDurable,
                    monitoredItemIdFactory,
                    cancellationToken);
            }
            foreach (MonitoredItemCreateOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadNotSupported);
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return m_provider is IMonitoringNodeProvider monitoring
                ? monitoring.ModifyMonitoredItemsAsync(context, timestampsToReturn, operations, cancellationToken)
                : default;
        }

        /// <inheritdoc/>
        public ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return m_provider is IMonitoringNodeProvider monitoring
                ? monitoring.DeleteMonitoredItemsAsync(context, operations, cancellationToken)
                : default;
        }

        /// <inheritdoc/>
        public ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return m_provider is IMonitoringNodeProvider monitoring
                ? monitoring.SetMonitoringModeAsync(context, monitoringMode, operations, cancellationToken)
                : default;
        }

        /// <inheritdoc/>
        public ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            return m_provider is IMonitoringNodeProvider monitoring
                ? monitoring.TransferMonitoredItemsAsync(
                    context, sendInitialValues, operations, transferOptions, cancellationToken)
                : default;
        }

        /// <inheritdoc/>
        public ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> SubscribeToEventsAsync(
            OperationContext context,
            NodeHandle sourceId,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(
                unsubscribe ? ServiceResult.Good : new ServiceResult(StatusCodes.BadNotSupported));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> ValidateEventRolePermissionsAsync(
            IEventMonitoredItem monitoredItem,
            IFilterTarget filterTarget,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> ValidateRolePermissionsAsync(
            OperationContext operationContext,
            NodeId nodeId,
            PermissionType requestedPermission,
            CancellationToken cancellationToken = default)
        {
            // the dispatcher checks permissions from the provider's metadata.
            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <inheritdoc/>
        public bool IsMultipleEventConsumerNode(NodeId nodeId)
        {
            return false;
        }

        /// <inheritdoc/>
        public void AddRootNotifier(NodeState notifier)
        {
        }

        /// <inheritdoc/>
        public ValueTask<bool> IsNodeInViewAsync(
            OperationContext context,
            NodeId viewId,
            NodeHandle nodeHandle,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<bool>(viewId.IsNull);
        }

        /// <inheritdoc/>
        public async ValueTask AddReferencesAsync(
            ExternalReferences references,
            CancellationToken cancellationToken = default)
        {
            if (m_provider is IExternalReferenceTarget target)
            {
                await target.AddReferencesAsync(references, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async ValueTask<ServiceResult> DeleteReferenceAsync(
            NodeHandle sourceHandle,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            bool deleteBidirectional,
            CancellationToken cancellationToken = default)
        {
            if (m_provider is IExternalReferenceTarget target &&
                sourceHandle != null &&
                await target.RemoveReferenceAsync(
                    sourceHandle.NodeId, referenceTypeId, isInverse, targetId, cancellationToken)
                    .ConfigureAwait(false))
            {
                return ServiceResult.Good;
            }
            return StatusCodes.BadNotSupported;
        }

        /// <inheritdoc/>
        public ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask SessionActivatedAsync(
            OperationContext context,
            NodeId sessionId,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<(ServiceResult, NodeId)>(
                (new ServiceResult(StatusCodes.BadUserAccessDenied), NodeId.Null));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> DeleteNodeAsync(
            OperationContext context,
            DeleteNodesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> AddReferenceAsync(
            OperationContext context,
            AddReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> DeleteReferenceAsync(
            OperationContext context,
            DeleteReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
        }

        /// <inheritdoc/>
        public NodeId New(ISystemContext context, NodeState node)
        {
            return node?.NodeId ?? NodeId.Null;
        }

        private async ValueTask<IReadOnlyList<NodeReference>> GetReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            NodeMetadata? metadata = await m_provider
                .GetMetadataAsync(context, handle, cancellationToken)
                .ConfigureAwait(false);
            if (metadata == null)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            }
            return await m_provider.GetReferencesAsync(context, handle, cancellationToken).ConfigureAwait(false)
                ?? [];
        }

        /// <summary>
        /// Whether the user may browse the target. The dispatcher checks the browsed node only.
        /// </summary>
        private async ValueTask<bool> IsTargetVisibleAsync(
            OperationContext context,
            ReferenceDescription reference,
            CancellationToken cancellationToken)
        {
            if (reference.NodeId.IsAbsolute)
            {
                return true;
            }
            try
            {
                ServiceResult result = await AsyncCustomNodeManager.ValidateTargetRolePermissionsAsync(
                    m_context.GetServer(),
                    context,
                    ExpandedNodeId.ToNodeId(reference.NodeId, m_context.NamespaceUris),
                    PermissionType.Browse,
                    describeDenial: false,
                    cancellationToken).ConfigureAwait(false);
                return !ServiceResult.IsBad(result);
            }
            catch (ServiceResultException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                m_logger.ReferenceTargetResolutionFailed(exception, reference.NodeId);
                return false;
            }
        }

        private bool Matches(
            NodeReference reference,
            BrowseDirection direction,
            NodeId referenceTypeId,
            bool includeSubtypes)
        {
            if ((direction == BrowseDirection.Forward && reference.IsInverse) ||
                (direction == BrowseDirection.Inverse && !reference.IsInverse))
            {
                return false;
            }
            if (referenceTypeId.IsNull || referenceTypeId == reference.ReferenceTypeId)
            {
                return true;
            }
            return includeSubtypes && m_context.TypeTree.IsTypeOf(reference.ReferenceTypeId, referenceTypeId);
        }

        private readonly INodeProviderContext m_context;
        private readonly INodeProvider m_provider;
        private readonly ILogger m_logger;
    }
}
