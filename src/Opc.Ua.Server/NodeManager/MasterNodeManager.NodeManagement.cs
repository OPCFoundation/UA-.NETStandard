// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Node-management surface of <see cref="MasterNodeManager"/>: the AddNodes,
    /// DeleteNodes, AddReferences and DeleteReferences services (OPC 10000-4 §5.8)
    /// plus the NodeId-based cross-manager reference plumbing, with per-item routing,
    /// authorization, and rollback compensation.
    /// Code in this file acquires <c>m_dynamicMutationSemaphore</c> for the four TAP
    /// node-mutation services so address-space mutation serializes with NodeManager
    /// lifecycle operations, and it reads the routing snapshot for dispatch. It must
    /// not acquire the startup/shutdown semaphore, touch retired-generation or
    /// preparing-NodeManager state, or use <see cref="IDynamicNodeManagerHost"/>.
    /// </summary>
    public partial class MasterNodeManager
    {
        /// <inheritdoc/>
        public virtual async ValueTask AddReferencesAsync(NodeId sourceId,
            IList<IReference> references,
            CancellationToken cancellationToken = default)
        {
            // find source node.
            (NodeHandle? sourceHandle, IAsyncNodeManager? nodeManager) = await LookupManagerHandleAsync(sourceId, cancellationToken)
                .ConfigureAwait(false);
            if (sourceHandle == null)
            {
                return;
            }

            var map = new Dictionary<NodeId, IList<IReference>> { { sourceId, references } };
            await nodeManager!.AddReferencesAsync(map, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public virtual async ValueTask DeleteReferencesAsync(NodeId targetId,
            IList<IReference> references,
            CancellationToken cancellationToken = default)
        {
            foreach (ReferenceNode reference in references.OfType<ReferenceNode>())
            {
                var sourceId = ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris);

                // find source node.
                (NodeHandle? sourceHandle, IAsyncNodeManager? nodeManager) = await LookupManagerHandleAsync(sourceId, cancellationToken)
                .ConfigureAwait(false);

                if (sourceHandle == null)
                {
                    continue;
                }

                // delete the reference.
                await nodeManager!.DeleteReferenceAsync(
                        sourceHandle,
                        reference.ReferenceTypeId,
                        !reference.IsInverse,
                        targetId,
                        false,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async ValueTask RemoveReferencesAsync(
            List<LocalReference> referencesToRemove,
            CancellationToken cancellationToken = default)
        {
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.DeleteReferences, RequestLifetime.None);
            context.Execution.PinRouting(m_nodeManagers);

            for (int ii = 0; ii < referencesToRemove.Count; ii++)
            {
                LocalReference reference = referencesToRemove[ii];

                // find source node.
                (NodeHandle? sourceHandle, IAsyncNodeManager? nodeManager) = await m_serviceDispatch.GetManagerHandleAsync(
                        context,
                        reference.SourceId,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (sourceHandle == null)
                {
                    continue;
                }

                // delete the reference.
                ServiceResult result = await nodeManager!.DeleteReferenceAsync(
                        sourceHandle,
                        reference.ReferenceTypeId,
                        reference.IsInverse,
                        reference.TargetId,
                        false,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (ServiceResult.IsBad(result))
                {
                    throw new ServiceResultException(result);
                }
            }
        }

        /// <inheritdoc/>
        public virtual ValueTask<(ArrayOf<AddNodesResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            AddNodesAsync(
                OperationContext context,
                ArrayOf<AddNodesItem> nodesToAdd,
                CancellationToken cancellationToken = default)
        {
            ValueTask<(ArrayOf<AddNodesResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> response =
                AddNodesCoreAsync(context, nodesToAdd, cancellationToken);
            m_hostBoundary?.AddNodesDispatched();
            return response;
        }

        /// <summary>
        /// Dispatches AddNodes under address-space mutation admission.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
        private async ValueTask<(ArrayOf<AddNodesResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            AddNodesCoreAsync(
                OperationContext context,
                ArrayOf<AddNodesItem> nodesToAdd,
                CancellationToken cancellationToken)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (IsDecisionReservingAddressSpace(context.Execution.PublicationDecision) &&
                TryCreatePreRoutingAddNodesResponse(context, nodesToAdd, out var decisionResponse))
            {
                return decisionResponse;
            }
            ThrowIfDecisionReservesAddressSpace(context.Execution.PublicationDecision);
            NodeManagerCallbackPermit? permit = GetExplicitCallbackPermit(context);
            if (HasActiveCallbackPermit(
                    permit,
                    NodeManagerAdmissionCapability.AddressSpaceMutation) ||
                HasActiveCallbackPermit(
                    permit,
                    NodeManagerAdmissionCapability.ServerLifecycle))
            {
                using INodeManagerBatchAdmission mutationAdmission =
                    await AcquireDynamicMutationAdmissionAsync(permit, cancellationToken).ConfigureAwait(false);
                return await DispatchAdmittedAddNodesAsync(
                    context, nodesToAdd, mutationAdmission, cancellationToken).ConfigureAwait(false);
            }
            while (true)
            {
                await m_dynamicMutationSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                Task? decisionWindow = Volatile.Read(ref m_lifecycleDecisionWindow)?.Completion.Task;
                if (decisionWindow is null)
                {
                    using INodeManagerBatchAdmission mutationAdmission =
                        new BatchAdmission(m_dynamicMutationSemaphore, null);
                    return await DispatchAdmittedAddNodesAsync(
                        context, nodesToAdd, mutationAdmission, cancellationToken).ConfigureAwait(false);
                }
                try
                {
                    if (TryCreatePreRoutingAddNodesResponse(
                        context, nodesToAdd,
                        out (ArrayOf<AddNodesResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos) preRoutingResponse))
                    {
                        return preRoutingResponse;
                    }
                }
                finally
                {
                    m_dynamicMutationSemaphore.Release();
                }
                await decisionWindow.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Dispatches AddNodes while its caller retains address-space mutation admission.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="nodesToAdd">The nodes to add.</param>
        /// <param name="mutationAdmission">The admission owned by the awaiting caller.</param>
        /// <param name="cancellationToken">The token used to cancel the operation.</param>
        /// <returns>The per-node results and diagnostic information.</returns>
        private async ValueTask<(ArrayOf<AddNodesResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            DispatchAdmittedAddNodesAsync(
                OperationContext context,
                ArrayOf<AddNodesItem> nodesToAdd,
                INodeManagerBatchAdmission mutationAdmission,
                CancellationToken cancellationToken)
        {
            using RequestExecutionState.RoutingScope requestRouting = m_serviceDispatch.CaptureRouting(context);

            var results = new ServiceResult[nodesToAdd.Count];
            var addedNodeIds = new NodeId[nodesToAdd.Count];
            var batch = new List<NodeManagementChange<AddNodesItem>>();
            for (int ii = 0; ii < nodesToAdd.Count; ii++)
            {
                AddNodesItem item = nodesToAdd[ii];
                (ServiceResult? error, IAsyncNodeManager? owner) = await ValidateNodeManagementItemAsync(
                    () => ValidateAddNodeAsync(context, item, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
                if (batch.Count > 0 && (error != null || RequiresServerWideInvalidation(item)))
                {
                    // the item may need a node the batch adds, such as its parent, or the items
                    // before it must not see the node, such as a new type. The owners of the batch
                    // can change what the item was validated against, so it is validated again.
                    await AddNodesBatchAsync(
                        context, batch, results, addedNodeIds, mutationAdmission, cancellationToken)
                        .ConfigureAwait(false);
                    (error, owner) = await ValidateNodeManagementItemAsync(
                        () => ValidateAddNodeAsync(context, item, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                }
                if (error != null)
                {
                    results[ii] = error;
                    continue;
                }

                batch.Add(new NodeManagementChange<AddNodesItem>(
                    ii, item, owner!, handle: null, StatusCodes.BadNotSupported));
                if (RequiresServerWideInvalidation(item))
                {
                    // the node can change the permissions of the following items.
                    await AddNodesBatchAsync(
                        context, batch, results, addedNodeIds, mutationAdmission, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            await AddNodesBatchAsync(context, batch, results, addedNodeIds, mutationAdmission, cancellationToken)
                .ConfigureAwait(false);

            var addResults = new AddNodesResult[results.Length];
            for (int ii = 0; ii < results.Length; ii++)
            {
                addResults[ii] = new AddNodesResult
                {
                    StatusCode = results[ii].StatusCode,
                    AddedNodeId = addedNodeIds[ii]
                };
            }
            return (addResults.ToArrayOf(), CreateNodeManagementDiagnostics(context, results));
        }

        /// <inheritdoc/>
        public virtual async ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            DeleteNodesAsync(
                OperationContext context,
                ArrayOf<DeleteNodesItem> nodesToDelete,
                CancellationToken cancellationToken = default)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDecisionReservesAddressSpace(context.Execution.PublicationDecision);
            using INodeManagerBatchAdmission mutationAdmission = await AcquireDynamicMutationAdmissionAsync(
                    GetExplicitCallbackPermit(context),
                    cancellationToken)
                .ConfigureAwait(false);
            using RequestExecutionState.RoutingScope requestRouting = m_serviceDispatch.CaptureRouting(context);

            var results = new ServiceResult[nodesToDelete.Count];
            var batch = new List<NodeManagementChange<DeleteNodesItem>>();
            for (int ii = 0; ii < nodesToDelete.Count; ii++)
            {
                DeleteNodesItem item = nodesToDelete[ii];
                (ServiceResult? error, NodeManagementChange<DeleteNodesItem>? change) =
                    await ValidateNodeManagementItemAsync(
                        () => ValidateDeleteNodeAsync(context, ii, item, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                if (batch.Count > 0 &&
                    (error != null || RequiresServerWideInvalidation(change!.Owner, change.Handle!.Node)))
                {
                    // the batch may delete the node, for example together with its parent, or the
                    // items before it still use the node, such as a type. The owners of the batch
                    // can change what the item was validated against, so it is validated again.
                    await DeleteNodesBatchAsync(context, batch, results, mutationAdmission, cancellationToken)
                        .ConfigureAwait(false);
                    (error, change) = await ValidateNodeManagementItemAsync(
                        () => ValidateDeleteNodeAsync(context, ii, item, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                }
                if (error != null)
                {
                    results[ii] = error;
                    continue;
                }

                // the owner can detach the node from its handle.
                bool isBarrier = RequiresServerWideInvalidation(change!.Owner, change.Handle!.Node);
                batch.Add(change);
                if (isBarrier)
                {
                    // the deletion can change the permissions of the following items, and other
                    // requests must not use the verdicts it invalidates.
                    await DeleteNodesBatchAsync(context, batch, results, mutationAdmission, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            await DeleteNodesBatchAsync(context, batch, results, mutationAdmission, cancellationToken)
                .ConfigureAwait(false);

            return CreateNodeManagementResponse(context, results);
        }

        /// <inheritdoc/>
        public virtual async ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            AddReferencesAsync(
                OperationContext context,
                ArrayOf<AddReferencesItem> referencesToAdd,
                CancellationToken cancellationToken = default)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDecisionReservesAddressSpace(context.Execution.PublicationDecision);
            await WaitForLifecycleDecisionAsync(cancellationToken).ConfigureAwait(false);
            using RequestExecutionState.RoutingScope requestRouting = m_serviceDispatch.CaptureRouting(context);

            var results = new ServiceResult[referencesToAdd.Count];
            var batch = new ReferenceBatch<AddReferencesItem>();
            for (int ii = 0; ii < referencesToAdd.Count; ii++)
            {
                AddReferencesItem item = referencesToAdd[ii];
                (ServiceResult? error, ReferenceChange<AddReferencesItem>? change) =
                    await ValidateNodeManagementItemAsync(
                        () => ValidateAddReferenceAsync(context, ii, item, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);

                if (batch.Changes.Count > 0 &&
                    (error != null ||
                        batch.DependsOn(
                            item.SourceNodeId,
                            change!.TargetNodeId,
                            item.IsForward,
                            IsConstrainedReferenceType(item.ReferenceTypeId))))
                {
                    await AddReferencesBatchAsync(context, batch, results, cancellationToken).ConfigureAwait(false);

                    // the owners of the batch can change what the item was validated against, such as
                    // the permissions of a node they share, in both directions: the item can be
                    // refused only because the batch did not take effect yet.
                    (error, change) = await ValidateNodeManagementItemAsync(
                        () => ValidateAddReferenceAsync(context, ii, item, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                }
                if (error != null)
                {
                    results[ii] = error;
                    continue;
                }
                batch.Add(
                    change!,
                    item.SourceNodeId,
                    item.IsForward,
                    IsConstrainedReferenceType(item.ReferenceTypeId));
            }
            await AddReferencesBatchAsync(context, batch, results, cancellationToken).ConfigureAwait(false);

            return CreateNodeManagementResponse(context, results);
        }

        /// <inheritdoc/>
        public virtual async ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            DeleteReferencesAsync(
                OperationContext context,
                ArrayOf<DeleteReferencesItem> referencesToDelete,
                CancellationToken cancellationToken = default)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDecisionReservesAddressSpace(context.Execution.PublicationDecision);
            await WaitForLifecycleDecisionAsync(cancellationToken).ConfigureAwait(false);
            using RequestExecutionState.RoutingScope requestRouting = m_serviceDispatch.CaptureRouting(context);

            var results = new ServiceResult[referencesToDelete.Count];
            var batch = new ReferenceBatch<DeleteReferencesItem>();
            for (int ii = 0; ii < referencesToDelete.Count; ii++)
            {
                DeleteReferencesItem item = referencesToDelete[ii];
                (ServiceResult? error, ReferenceChange<DeleteReferencesItem>? change) =
                    await ValidateNodeManagementItemAsync(
                        () => ValidateDeleteReferenceAsync(context, ii, item, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);

                if (batch.Changes.Count > 0 &&
                    (error != null || batch.DependsOn(
                        item.SourceNodeId, change!.TargetNodeId, item.IsForward, isConstrained: false)))
                {
                    await DeleteReferencesBatchAsync(context, batch, results, cancellationToken)
                        .ConfigureAwait(false);

                    // the owners of the batch can change what the item was validated against, such as
                    // the permissions of a node they share, in both directions: the item can be
                    // refused only because the batch did not take effect yet.
                    (error, change) = await ValidateNodeManagementItemAsync(
                        () => ValidateDeleteReferenceAsync(context, ii, item, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                }
                if (error != null)
                {
                    results[ii] = error;
                    continue;
                }
                batch.Add(change!, item.SourceNodeId, item.IsForward, isConstrained: false);
            }
            await DeleteReferencesBatchAsync(context, batch, results, cancellationToken).ConfigureAwait(false);

            return CreateNodeManagementResponse(context, results);
        }

        private ServiceResult CreateNodeManagementError(Exception exception)
        {
            m_logger.NodeManagementOperationFailed(exception);
            return exception is ServiceResultException serviceException
                ? new ServiceResult(serviceException)
                : ServiceResult.Create(exception, StatusCodes.BadUnexpectedError,
                    "The node manager failed a node-management operation.");
        }

        private bool TryCreatePreRoutingAddNodesResponse(
            OperationContext context,
            ArrayOf<AddNodesItem> nodesToAdd,
            out (ArrayOf<AddNodesResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos) response)
        {
            if (nodesToAdd.Count == 0)
            {
                response = default;
                return false;
            }

            for (int index = 0; index < nodesToAdd.Count; index++)
            {
                if (GetPreRoutingAddNodeStatus(nodesToAdd[index]) == StatusCodes.Good)
                {
                    response = default;
                    return false;
                }
            }

            var results = new AddNodesResult[nodesToAdd.Count];
            var diagnosticInfos = new DiagnosticInfo[nodesToAdd.Count];
            bool anyDiagnostics = false;
            for (int index = 0; index < nodesToAdd.Count; index++)
            {
                ServiceResult result = new(GetPreRoutingAddNodeStatus(nodesToAdd[index]));
                results[index] = new AddNodesResult
                {
                    StatusCode = result.StatusCode,
                    AddedNodeId = NodeId.Null
                };
                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                {
                    anyDiagnostics = true;
                    diagnosticInfos[index] = new DiagnosticInfo(
                        result,
                        context.DiagnosticsMask,
                        false,
                        context.StringTable,
                        m_logger);
                }
            }

            response = (
                results.ToArrayOf(),
                anyDiagnostics ? diagnosticInfos.ToArrayOf() : default);
            return true;
        }

        private static StatusCode GetPreRoutingAddNodeStatus(AddNodesItem item)
        {
            if (item is null)
            {
                return StatusCodes.BadNothingToDo;
            }

            if (item.BrowseName.IsNull || string.IsNullOrEmpty(item.BrowseName.Name))
            {
                return StatusCodes.BadBrowseNameInvalid;
            }

            return item.ParentNodeId.IsNull
                ? StatusCodes.BadParentNodeIdInvalid
                : StatusCodes.Good;
        }

        /// <summary>
        /// Returns true when the ReferenceType is abstract. No Reference of an abstract
        /// ReferenceType shall exist (Part 3 5.3.1), so AddNodes and AddReferences reject it.
        /// </summary>
        private async ValueTask<bool> IsAbstractReferenceTypeAsync(
            OperationContext context,
            NodeId referenceTypeId,
            CancellationToken cancellationToken)
        {
            return await m_serviceDispatch.FindNodeInAddressSpaceAsync(context, referenceTypeId, cancellationToken)
                .ConfigureAwait(false) is ReferenceTypeState { IsAbstract: true };
        }

        /// <summary>
        /// Validates and routes one item of an AddNodes request.
        /// </summary>
        /// <returns>The error, or the node manager that adds the node.</returns>
        private async ValueTask<(ServiceResult? Error, IAsyncNodeManager? Owner)> ValidateAddNodeAsync(
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken)
        {
            StatusCode preRoutingStatus = GetPreRoutingAddNodeStatus(item);
            if (preRoutingStatus != StatusCodes.Good)
            {
                return (new ServiceResult(preRoutingStatus), null);
            }

            if (item.ReferenceTypeId.IsNull ||
                !Server.TypeTree.IsKnown(item.ReferenceTypeId) ||
                !Server.TypeTree.IsTypeOf(item.ReferenceTypeId, ReferenceTypeIds.References))
            {
                return (new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid), null);
            }

            if (await IsAbstractReferenceTypeAsync(context, item.ReferenceTypeId, cancellationToken)
                .ConfigureAwait(false))
            {
                return (new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid), null);
            }

            if (!Server.TypeTree.IsTypeOf(
                    item.ReferenceTypeId,
                    ReferenceTypeIds.HierarchicalReferences))
            {
                return (new ServiceResult(StatusCodes.BadReferenceNotAllowed), null);
            }

            var parentNodeId = ExpandedNodeId.ToNodeId(item.ParentNodeId, Server.NamespaceUris);
            if (parentNodeId.IsNull)
            {
                return (new ServiceResult(StatusCodes.BadParentNodeIdInvalid), null);
            }

            bool hasRequestedNodeId = !item.RequestedNewNodeId.IsNull;
            ushort targetNamespaceIndex;
            IAsyncNodeManager? nodeManagement = null;
            if (hasRequestedNodeId)
            {
                var requestedNodeId = ExpandedNodeId.ToNodeId(
                    item.RequestedNewNodeId, Server.NamespaceUris);
                if (requestedNodeId.IsNull)
                {
                    return (new ServiceResult(StatusCodes.BadNodeIdRejected), null);
                }

                targetNamespaceIndex = requestedNodeId.NamespaceIndex;

                if (!NamespaceManagers.TryGetValue(
                        targetNamespaceIndex,
                        out IReadOnlyList<IAsyncNodeManager>? namespaceOwners) ||
                    namespaceOwners.Count == 0)
                {
                    return (new ServiceResult(StatusCodes.BadNodeIdRejected), null);
                }

                nodeManagement = FindNodeManagementOwner(targetNamespaceIndex);
                if (nodeManagement == null)
                {
                    return (new ServiceResult(StatusCodes.BadNodeIdRejected), null);
                }
            }
            else
            {
                targetNamespaceIndex = item.BrowseName.NamespaceIndex;
            }

            (NodeHandle? parentHandle, IAsyncNodeManager? parentOwner) =
                await m_serviceDispatch.GetManagerHandleAsync(context, parentNodeId, cancellationToken)
                    .ConfigureAwait(false);
            if (parentHandle == null || parentOwner == null)
            {
                return (new ServiceResult(StatusCodes.BadParentNodeIdInvalid), null);
            }

            NodeMetadata? parentMetadata;
            try
            {
                parentMetadata = await parentOwner.GetNodeMetadataAsync(
                    context,
                    parentHandle,
                    BrowseResultMask.NodeClass,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                return (new ServiceResult(ex), null);
            }

            if (parentMetadata == null)
            {
                return (new ServiceResult(StatusCodes.BadParentNodeIdInvalid), null);
            }

            if (!IsReferenceAllowedForNodeClasses(
                    item.ReferenceTypeId,
                    parentMetadata.NodeClass,
                    item.NodeClass))
            {
                return (new ServiceResult(StatusCodes.BadReferenceNotAllowed), null);
            }

            if (nodeManagement == null)
            {
                if (!NamespaceManagers.TryGetValue(
                        targetNamespaceIndex,
                        out IReadOnlyList<IAsyncNodeManager>? namespaceOwners) ||
                    namespaceOwners.Count == 0)
                {
                    return (new ServiceResult(StatusCodes.BadNodeIdRejected), null);
                }

                nodeManagement = FindNodeManagementOwner(targetNamespaceIndex);
                if (nodeManagement == null)
                {
                    return (new ServiceResult(StatusCodes.BadUserAccessDenied), null);
                }
            }

            ServiceResult permissionResult = await ValidateAddNodeNamespacePermissionAsync(
                context,
                targetNamespaceIndex,
                cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(permissionResult))
            {
                return (permissionResult, null);
            }

            permissionResult = await ValidatePermissionsAsync(
                context,
                parentOwner,
                parentHandle,
                PermissionType.AddReference,
                null,
                permissionsOnly: true,
                cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(permissionResult))
            {
                return (permissionResult, null);
            }

            return (null, nodeManagement);
        }

        /// <summary>
        /// Validates and routes one item of a DeleteNodes request.
        /// </summary>
        /// <returns>The error, or the change for the owner of the node.</returns>
        private async ValueTask<(ServiceResult? Error, NodeManagementChange<DeleteNodesItem>? Change)>
            ValidateDeleteNodeAsync(
                OperationContext context,
                int index,
                DeleteNodesItem item,
                CancellationToken cancellationToken)
        {
            if (item == null)
            {
                return (new ServiceResult(StatusCodes.BadNothingToDo), null);
            }

            if (item.NodeId.IsNull)
            {
                return (new ServiceResult(StatusCodes.BadNodeIdInvalid), null);
            }

            (NodeHandle? handle, IAsyncNodeManager? owner) =
                await m_serviceDispatch.GetManagerHandleAsync(context, item.NodeId, cancellationToken)
                    .ConfigureAwait(false);
            if (handle == null || owner == null)
            {
                return (new ServiceResult(StatusCodes.BadNodeIdUnknown), null);
            }

            if (!owner.AllowNodeManagement)
            {
                return (new ServiceResult(StatusCodes.BadUserAccessDenied), null);
            }

            ServiceResult permissionResult = await ValidatePermissionsAsync(
                context,
                owner,
                handle,
                PermissionType.DeleteNode,
                null,
                permissionsOnly: true,
                cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(permissionResult))
            {
                return (permissionResult, null);
            }

            return (null, new NodeManagementChange<DeleteNodesItem>(
                index, item, owner, handle, StatusCodes.BadNodeIdUnknown));
        }

        /// <summary>
        /// Whether a node deletion can change a cached permission verdict that the deleted
        /// instance's <see cref="NodeState.PermissionVersion"/> does not cover.
        /// </summary>
        /// <remarks>
        /// That is the case when the deleted instance is unknown, when the owner does not mark
        /// every removed node of the subtree deleted, when a type is deleted (event verdicts are
        /// keyed on the event type's NodeId, not its instance) and when the node may define
        /// namespace defaults, which the verdicts of every node of the namespace depend on.
        /// </remarks>
        private static bool RequiresServerWideInvalidation(IAsyncNodeManager owner, NodeState? node)
        {
            if (node == null || node is BaseTypeState || MayDefineNamespaceDefaults(node))
            {
                return true;
            }
            return owner is not AsyncCustomNodeManager;
        }

        /// <summary>
        /// Whether adding a node must retire every cached permission verdict of the server
        /// rather than none.
        /// </summary>
        /// <remarks>
        /// An added instance is new, so no verdict was cached for it, except for two cases. A
        /// node that may define namespace defaults changes the verdicts of every node of the
        /// namespace. A type node can resolve a NodeId that a verdict was cached for while it was
        /// unknown: event verdicts check the event type's NodeId, and an unknown NodeId passes
        /// the role check, so a Good verdict would otherwise survive the type's restrictions.
        /// </remarks>
        private static bool RequiresServerWideInvalidation(AddNodesItem? item)
        {
            if (item == null)
            {
                return false;
            }
            return MayDefineNamespaceDefaults(item) ||
                item.NodeClass is NodeClass.ObjectType or NodeClass.VariableType or
                    NodeClass.DataType or NodeClass.ReferenceType;
        }

        /// <summary>
        /// Whether an added node may define the default permissions of a namespace: a namespace
        /// metadata object, one of its default permission properties or any node added below
        /// <c>Server/Namespaces</c>.
        /// </summary>
        private static bool MayDefineNamespaceDefaults(AddNodesItem? item)
        {
            if (item == null)
            {
                return false;
            }
            return item.TypeDefinition == ObjectTypeIds.NamespaceMetadataType ||
                item.ParentNodeId == ObjectIds.Server_Namespaces ||
                IsDefaultPermissionProperty(item.BrowseName);
        }

        /// <summary>
        /// Whether a deleted node may define the default permissions of a namespace.
        /// </summary>
        private static bool MayDefineNamespaceDefaults(NodeState node)
        {
            return node is NamespaceMetadataState ||
                IsDefaultPermissionProperty(node.BrowseName) ||
                (node is BaseInstanceState { Parent: { } parent } &&
                    (parent is NamespaceMetadataState || parent.NodeId == ObjectIds.Server_Namespaces));
        }

        private static bool IsDefaultPermissionProperty(QualifiedName browseName)
        {
            return browseName.NamespaceIndex == 0 &&
                (browseName.Name == BrowseNames.DefaultRolePermissions ||
                    browseName.Name == BrowseNames.DefaultUserRolePermissions ||
                    browseName.Name == BrowseNames.DefaultAccessRestrictions);
        }

        /// <summary>
        /// Validates and routes one item of an AddReferences request. The data-model constraints
        /// are checked when the reference is added.
        /// </summary>
        /// <returns>The error, or the change for the owner of the source node.</returns>
        private async ValueTask<(ServiceResult? Error, ReferenceChange<AddReferencesItem>? Change)>
            ValidateAddReferenceAsync(
                OperationContext context,
                int index,
                AddReferencesItem item,
                CancellationToken cancellationToken)
        {
            if (item == null)
            {
                return (new ServiceResult(StatusCodes.BadNothingToDo), null);
            }

            if (item.SourceNodeId.IsNull)
            {
                return (new ServiceResult(StatusCodes.BadSourceNodeIdInvalid), null);
            }

            if (item.TargetNodeId.IsNull)
            {
                return (new ServiceResult(StatusCodes.BadTargetNodeIdInvalid), null);
            }

            if (item.ReferenceTypeId.IsNull ||
                !Server.TypeTree.IsKnown(item.ReferenceTypeId) ||
                !Server.TypeTree.IsTypeOf(item.ReferenceTypeId, ReferenceTypeIds.References))
            {
                return (new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid), null);
            }

            if (await IsAbstractReferenceTypeAsync(context, item.ReferenceTypeId, cancellationToken)
                .ConfigureAwait(false))
            {
                return (new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid), null);
            }

            (NodeHandle? sourceHandle, IAsyncNodeManager? sourceOwner) =
                await m_serviceDispatch.GetManagerHandleAsync(context, item.SourceNodeId, cancellationToken)
                    .ConfigureAwait(false);
            if (sourceHandle == null || sourceOwner == null)
            {
                return (new ServiceResult(StatusCodes.BadSourceNodeIdInvalid), null);
            }

            if (!sourceOwner.AllowNodeManagement)
            {
                return (new ServiceResult(StatusCodes.BadUserAccessDenied), null);
            }

            (ServiceResult permissionResult, NodeMetadata? sourceMetadata) =
                await m_serviceDispatch.ValidatePermissionsAndGetMetadataAsync(
                    context,
                    sourceOwner,
                    sourceHandle,
                    PermissionType.AddReference,
                    null,
                    permissionsOnly: true,
                    metadataRequired: true,
                    cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(permissionResult))
            {
                return (permissionResult, null);
            }

            IAsyncNodeManager? targetOwner = null;
            NodeMetadata? targetMetadata = null;
            NodeHandle? targetHandle = null;

            if (TryGetExplicitLocalTargetNodeId(
                item.TargetServerUri,
                item.TargetNodeId,
                out NodeId targetNodeId))
            {
                (targetHandle, targetOwner) = await m_serviceDispatch.GetManagerHandleAsync(
                    context,
                    targetNodeId,
                    cancellationToken).ConfigureAwait(false);
                if (targetHandle == null || targetOwner == null)
                {
                    return (new ServiceResult(StatusCodes.BadTargetNodeIdInvalid), null);
                }

                if (!ReferenceEquals(targetOwner, sourceOwner) &&
                    !targetOwner.AllowNodeManagement)
                {
                    return (new ServiceResult(StatusCodes.BadUserAccessDenied), null);
                }

                (permissionResult, targetMetadata) =
                    await m_serviceDispatch.ValidatePermissionsAndGetMetadataAsync(
                        context,
                        targetOwner,
                        targetHandle,
                        PermissionType.AddReference,
                        null,
                        permissionsOnly: true,
                        metadataRequired: true,
                        cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(permissionResult))
                {
                    return (permissionResult, null);
                }
            }

            bool localTarget = targetOwner != null;

            if (localTarget &&
                (sourceMetadata == null || sourceMetadata.NodeClass == NodeClass.Unspecified))
            {
                return (new ServiceResult(StatusCodes.BadSourceNodeIdInvalid), null);
            }
            if (localTarget &&
                (targetMetadata == null || targetMetadata.NodeClass == NodeClass.Unspecified))
            {
                return (new ServiceResult(StatusCodes.BadTargetNodeIdInvalid), null);
            }

            return (null, new ReferenceChange<AddReferencesItem>(
                index,
                item,
                sourceOwner,
                sourceHandle,
                sourceMetadata,
                targetOwner,
                targetHandle,
                targetMetadata,
                localTarget ? targetNodeId : NodeId.Null));
        }

        /// <summary>
        /// Validates and routes one item of a DeleteReferences request.
        /// </summary>
        /// <returns>The error, or the change for the owner of the source node.</returns>
        private async ValueTask<(ServiceResult? Error, ReferenceChange<DeleteReferencesItem>? Change)>
            ValidateDeleteReferenceAsync(
                OperationContext context,
                int index,
                DeleteReferencesItem item,
                CancellationToken cancellationToken)
        {
            if (item == null)
            {
                return (new ServiceResult(StatusCodes.BadNothingToDo), null);
            }

            if (item.SourceNodeId.IsNull)
            {
                return (new ServiceResult(StatusCodes.BadSourceNodeIdInvalid), null);
            }

            if (item.ReferenceTypeId.IsNull ||
                !Server.TypeTree.IsKnown(item.ReferenceTypeId) ||
                !Server.TypeTree.IsTypeOf(item.ReferenceTypeId, ReferenceTypeIds.References))
            {
                return (new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid), null);
            }

            // Part 3 5.3.1: no Reference of an abstract ReferenceType exists to delete.
            if (await IsAbstractReferenceTypeAsync(context, item.ReferenceTypeId, cancellationToken)
                .ConfigureAwait(false))
            {
                return (new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid), null);
            }

            (NodeHandle? sourceHandle, IAsyncNodeManager? sourceOwner) =
                await m_serviceDispatch.GetManagerHandleAsync(context, item.SourceNodeId, cancellationToken)
                    .ConfigureAwait(false);
            if (sourceHandle == null || sourceOwner == null)
            {
                return (new ServiceResult(StatusCodes.BadSourceNodeIdInvalid), null);
            }

            if (!sourceOwner.AllowNodeManagement)
            {
                return (new ServiceResult(StatusCodes.BadUserAccessDenied), null);
            }

            (ServiceResult permissionResult, _) =
                await m_serviceDispatch.ValidatePermissionsAndGetMetadataAsync(
                    context,
                    sourceOwner,
                    sourceHandle,
                    PermissionType.RemoveReference,
                    null,
                    permissionsOnly: true,
                    metadataRequired: true,
                    cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(permissionResult))
            {
                return (permissionResult, null);
            }

            // the target of a one-sided deletion is known too: the item depends on the other
            // items of the request that change the same reference.
            bool isLocalTarget = TryGetExplicitLocalTargetNodeId(
                targetServerUri: null,
                item.TargetNodeId,
                out NodeId targetNodeId);
            IAsyncNodeManager? targetOwner = null;
            NodeMetadata? targetMetadata = null;
            NodeHandle? targetHandle = null;
            if (item.DeleteBidirectional && isLocalTarget)
            {
                (targetHandle, targetOwner) = await m_serviceDispatch.GetManagerHandleAsync(
                    context,
                    targetNodeId,
                    cancellationToken).ConfigureAwait(false);
                if (targetHandle == null || targetOwner == null)
                {
                    return (new ServiceResult(StatusCodes.BadTargetNodeIdInvalid), null);
                }

                if (!ReferenceEquals(targetOwner, sourceOwner) &&
                    !targetOwner.AllowNodeManagement)
                {
                    return (new ServiceResult(StatusCodes.BadUserAccessDenied), null);
                }

                (permissionResult, targetMetadata) =
                    await m_serviceDispatch.ValidatePermissionsAndGetMetadataAsync(
                        context,
                        targetOwner,
                        targetHandle,
                        PermissionType.RemoveReference,
                        null,
                        permissionsOnly: true,
                        metadataRequired: true,
                        cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(permissionResult))
                {
                    return (permissionResult, null);
                }
            }

            bool crossManagerTarget =
                targetOwner != null &&
                !ReferenceEquals(targetOwner, sourceOwner);
            if (crossManagerTarget &&
                (targetMetadata == null || targetMetadata.NodeClass == NodeClass.Unspecified))
            {
                return (new ServiceResult(StatusCodes.BadTargetNodeIdInvalid), null);
            }

            // the dispatcher deletes the inverse reference with an operation of its own.
            DeleteReferencesItem sourceItem = item.DeleteBidirectional
                ? new DeleteReferencesItem
                {
                    SourceNodeId = item.SourceNodeId,
                    ReferenceTypeId = item.ReferenceTypeId,
                    IsForward = item.IsForward,
                    TargetNodeId = item.TargetNodeId,
                    DeleteBidirectional = false
                }
                : item;
            return (null, new ReferenceChange<DeleteReferencesItem>(
                index,
                sourceItem,
                sourceOwner,
                sourceHandle,
                sourceMetadata: null,
                targetOwner,
                targetHandle,
                targetMetadata,
                targetNodeId));
        }

        private bool TryGetExplicitLocalTargetNodeId(
            string? targetServerUri,
            ExpandedNodeId targetNodeId,
            out NodeId localNodeId)
        {
            if (!string.IsNullOrEmpty(targetServerUri) ||
                targetNodeId.ServerIndex != 0)
            {
                localNodeId = NodeId.Null;
                return false;
            }

            localNodeId = ExpandedNodeId.ToNodeId(targetNodeId, Server.NamespaceUris);
            return !localNodeId.IsNull;
        }

        private async ValueTask<ServiceResult> ValidateAddNodeNamespacePermissionAsync(
            OperationContext context,
            ushort namespaceIndex,
            CancellationToken cancellationToken)
        {
            // the defaults apply without namespace metadata too: the reader then returns none and the
            // server-wide NamespaceDefaultRolePermissions still decide.
            if (ServerNodeManager is not { } serverNodeManager ||
                (context.Session == null && context.UserIdentity == null && context.ChannelContext == null))
            {
                return StatusCodes.Good;
            }

            try
            {
                // the defaults are read for the caller, so OnReadValue callbacks see the
                // caller's identity and channel, and a failed read or decode denies.
                NamespaceDefaultPermissions defaults = await NamespaceDefaultPermissionReader.ReadAsync(
                    Server,
                    Server.DefaultSystemContext.Copy(context),
                    namespaceIndex,
                    cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(defaults.Status))
                {
                    return ServiceResult.Create(
                        defaults.Status,
                        "Cannot read the default permissions of namespace {0}.",
                        namespaceIndex);
                }

                if (!defaults.HasDefaultAccessRestrictions &&
                    !defaults.HasDefaultRolePermissions &&
                    !defaults.HasDefaultUserRolePermissions &&
                    NodeManagerRequestValidation.GetNamespaceDefaultRolePermissions(Server).IsEmpty)
                {
                    return StatusCodes.Good;
                }

                var metadata = new NodeMetadata(null, new NodeId(0u, namespaceIndex))
                {
                    DefaultAccessRestrictions = defaults.DefaultAccessRestrictions,
                    DefaultRolePermissions = defaults.DefaultRolePermissions,
                    DefaultUserRolePermissions = defaults.DefaultUserRolePermissions
                };

                return m_serviceDispatch.ValidatePermissionMetadata(context, metadata, PermissionType.AddNode);
            }
            catch (ServiceResultException ex)
            {
                return new ServiceResult(ex);
            }
        }

        /// <summary>
        /// Checks the NodeClass constraints defined in OPC UA Part 3 for concrete
        /// standard hierarchical ReferenceTypes.
        /// </summary>
        private static bool IsReferenceAllowedForNodeClasses(
            NodeId referenceTypeId,
            NodeClass parentNodeClass,
            NodeClass newNodeClass)
        {
            if (newNodeClass == NodeClass.Unspecified)
            {
                return true;
            }

            if (referenceTypeId == ReferenceTypeIds.HasSubtype)
            {
                return parentNodeClass == newNodeClass &&
                    parentNodeClass is NodeClass.ObjectType or
                        NodeClass.VariableType or
                        NodeClass.DataType or
                        NodeClass.ReferenceType;
            }

            if (referenceTypeId == ReferenceTypeIds.Organizes)
            {
                return parentNodeClass is NodeClass.Object or NodeClass.ObjectType or NodeClass.View;
            }

            if (referenceTypeId == ReferenceTypeIds.HasComponent)
            {
                return (parentNodeClass is NodeClass.Object or
                            NodeClass.Variable or
                            NodeClass.ObjectType or
                            NodeClass.VariableType) &&
                    newNodeClass is NodeClass.Object or NodeClass.Variable or NodeClass.Method;
            }

            if (referenceTypeId == ReferenceTypeIds.HasProperty)
            {
                return newNodeClass == NodeClass.Variable;
            }

            return true;
        }

        /// <summary>
        /// Checks the data-model rules of OPC UA Part 3 a new Reference must not
        /// break: Bad_NodeClassInvalid when the TargetNodeClass of the request does
        /// not match the local TargetNode and Bad_ReferenceNotAllowed for a data-model
        /// violation (Part 4 5.8.4).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The rules are evaluated on the forward direction of the Reference, so a
        /// request with IsForward=false is checked with SourceNode and TargetNode
        /// swapped. The rules are:
        /// </para>
        /// <list type="bullet">
        /// <item>HasSubtype only between two types of the same NodeClass. The server
        /// TypeTree is not updated by AddReferences, so subtype queries keep the type
        /// hierarchy that was loaded.</item>
        /// <item>HasTypeDefinition only from an Object to an ObjectType or from a
        /// Variable to a VariableType, never to an abstract type or an Interface
        /// (Part 3 4.10.2), and only when the Node has no other TypeDefinition
        /// (Part 3 5.5.1 and 5.6.2).</item>
        /// <item>HasModellingRule only from an Object, Variable or Method to an Object,
        /// and only when the Node has no other ModellingRule.</item>
        /// <item>A Property is never the SourceNode of a hierarchical Reference (Part 3
        /// 5.6.3) and the NodeClass constraints of Organizes, HasComponent and
        /// HasProperty (Part 3 7.6 - 7.9) apply to their subtypes as well.</item>
        /// </list>
        /// <para>
        /// Rules that need the existing References of a Node are only evaluated when
        /// its NodeManager exposes it as a <see cref="NodeState"/>; rules that need the
        /// NodeClass of a remote TargetNode use the TargetNodeClass of the request.
        /// </para>
        /// </remarks>
        private ServiceResult ValidateAddReferenceConstraints(
            AddReferencesItem item,
            NodeClass sourceNodeClass,
            NodeState? sourceNode,
            NodeId localTargetNodeId,
            NodeClass localTargetNodeClass,
            NodeState? targetNode)
        {
            NodeClass targetNodeClass = localTargetNodeClass;
            if (item.TargetNodeClass != NodeClass.Unspecified)
            {
                if (targetNodeClass == NodeClass.Unspecified)
                {
                    targetNodeClass = item.TargetNodeClass;
                }
                else if (item.TargetNodeClass != targetNodeClass)
                {
                    return new ServiceResult(StatusCodes.BadNodeClassInvalid);
                }
            }

            bool isForward = item.IsForward;
            NodeClass fromNodeClass = isForward ? sourceNodeClass : targetNodeClass;
            NodeClass toNodeClass = isForward ? targetNodeClass : sourceNodeClass;
            NodeState? fromNode = isForward ? sourceNode : targetNode;
            NodeState? toNode = isForward ? targetNode : sourceNode;
            NodeId toNodeId = isForward ? localTargetNodeId : item.SourceNodeId;
            NodeId referenceTypeId = item.ReferenceTypeId;
            TypeTable types = Server.TypeTree;

            if (types.IsTypeOf(referenceTypeId, ReferenceTypeIds.HasSubtype))
            {
                return fromNodeClass == toNodeClass &&
                    fromNodeClass is NodeClass.ObjectType or
                        NodeClass.VariableType or
                        NodeClass.DataType or
                        NodeClass.ReferenceType
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadReferenceNotAllowed);
            }

            if (types.IsTypeOf(referenceTypeId, ReferenceTypeIds.HasTypeDefinition))
            {
                bool allowed = fromNodeClass switch
                {
                    NodeClass.Object => toNodeClass is NodeClass.Unspecified or NodeClass.ObjectType,
                    NodeClass.Variable => toNodeClass is NodeClass.Unspecified or NodeClass.VariableType,
                    NodeClass.Unspecified =>
                        toNodeClass is NodeClass.Unspecified or NodeClass.ObjectType or NodeClass.VariableType,
                    _ => false
                };
                if (!allowed ||
                    types.IsTypeOf(toNodeId, ObjectTypeIds.BaseInterfaceType) ||
                    toNode is BaseTypeState { IsAbstract: true } ||
                    HasOtherForwardTarget(fromNode, ReferenceTypeIds.HasTypeDefinition, toNodeId))
                {
                    return new ServiceResult(StatusCodes.BadReferenceNotAllowed);
                }
                return ServiceResult.Good;
            }

            if (types.IsTypeOf(referenceTypeId, ReferenceTypeIds.HasModellingRule))
            {
                if (fromNodeClass is not (NodeClass.Unspecified or
                        NodeClass.Object or
                        NodeClass.Variable or
                        NodeClass.Method) ||
                    toNodeClass is not (NodeClass.Unspecified or NodeClass.Object) ||
                    HasOtherForwardTarget(fromNode, ReferenceTypeIds.HasModellingRule, toNodeId))
                {
                    return new ServiceResult(StatusCodes.BadReferenceNotAllowed);
                }
                return ServiceResult.Good;
            }

            if (!types.IsTypeOf(referenceTypeId, ReferenceTypeIds.HierarchicalReferences))
            {
                return ServiceResult.Good;
            }

            if (IsProperty(fromNode))
            {
                return new ServiceResult(StatusCodes.BadReferenceNotAllowed);
            }

            NodeId constrainedReferenceTypeId;
            if (types.IsTypeOf(referenceTypeId, ReferenceTypeIds.HasProperty))
            {
                constrainedReferenceTypeId = ReferenceTypeIds.HasProperty;
            }
            else if (types.IsTypeOf(referenceTypeId, ReferenceTypeIds.HasComponent))
            {
                constrainedReferenceTypeId = ReferenceTypeIds.HasComponent;
            }
            else if (types.IsTypeOf(referenceTypeId, ReferenceTypeIds.Organizes))
            {
                constrainedReferenceTypeId = ReferenceTypeIds.Organizes;
            }
            else
            {
                return ServiceResult.Good;
            }

            if (fromNodeClass != NodeClass.Unspecified &&
                !IsReferenceAllowedForNodeClasses(constrainedReferenceTypeId, fromNodeClass, toNodeClass))
            {
                return new ServiceResult(StatusCodes.BadReferenceNotAllowed);
            }

            // HasProperty makes the TargetNode a Property, which must not already be the
            // SourceNode of a hierarchical Reference (Part 3 5.6.3).
            if (constrainedReferenceTypeId == ReferenceTypeIds.HasProperty &&
                HasForwardHierarchicalReference(toNode))
            {
                return new ServiceResult(StatusCodes.BadReferenceNotAllowed);
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Returns true when the node is the SourceNode of a hierarchical Reference: it has
        /// a child, or a forward hierarchical Reference added through AddReferences.
        /// </summary>
        private bool HasForwardHierarchicalReference(NodeState? node)
        {
            if (node == null)
            {
                return false;
            }

            var children = new List<BaseInstanceState>();
            node.GetChildren(Server.DefaultSystemContext, children);
            if (children.Count > 0)
            {
                return true;
            }

            var references = new List<IReference>();
            node.GetReferences(Server.DefaultSystemContext, references);
            foreach (IReference reference in references)
            {
                if (!reference.IsInverse &&
                    Server.TypeTree.IsTypeOf(reference.ReferenceTypeId, ReferenceTypeIds.HierarchicalReferences))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns the in-memory node behind a NodeManager handle, if any.
        /// </summary>
        private static NodeState? GetNodeState(NodeHandle? handle)
        {
            return handle is { Node: { } node } ? node : null;
        }

        /// <summary>
        /// Returns true when the node already has a forward Reference of the given
        /// ReferenceType (or a subtype) to a node other than <paramref name="targetId"/>.
        /// HasTypeDefinition and HasModellingRule of an instance are intrinsic, so the
        /// TypeDefinitionId and ModellingRuleId are checked as well.
        /// </summary>
        private bool HasOtherForwardTarget(NodeState? node, NodeId referenceTypeId, NodeId targetId)
        {
            if (node == null)
            {
                return false;
            }

            if (node is BaseInstanceState instance)
            {
                NodeId intrinsicTargetId = referenceTypeId == ReferenceTypeIds.HasTypeDefinition
                    ? instance.TypeDefinitionId
                    : instance.ModellingRuleId;
                if (!intrinsicTargetId.IsNull && intrinsicTargetId != targetId)
                {
                    return true;
                }
            }

            var references = new List<IReference>();
            node.GetReferences(Server.DefaultSystemContext, references);
            foreach (IReference reference in references)
            {
                if (reference.IsInverse ||
                    !Server.TypeTree.IsTypeOf(reference.ReferenceTypeId, referenceTypeId))
                {
                    continue;
                }

                NodeId existingTargetId = ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris);
                if (existingTargetId.IsNull || existingTargetId != targetId)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns true when the node is a Property: a Variable of PropertyType or one
        /// referenced by HasProperty (Part 3 5.6.3).
        /// </summary>
        private bool IsProperty(NodeState? node)
        {
            if (node is not BaseVariableState variable)
            {
                return false;
            }

            if (variable is PropertyState ||
                Server.TypeTree.IsTypeOf(variable.TypeDefinitionId, VariableTypeIds.PropertyType) ||
                (variable.Parent != null &&
                    Server.TypeTree.IsTypeOf(variable.ReferenceTypeId, ReferenceTypeIds.HasProperty)))
            {
                return true;
            }

            var references = new List<IReference>();
            variable.GetReferences(Server.DefaultSystemContext, references);
            foreach (IReference reference in references)
            {
                if (reference.IsInverse &&
                    Server.TypeTree.IsTypeOf(reference.ReferenceTypeId, ReferenceTypeIds.HasProperty))
                {
                    return true;
                }

                // a type definition added through AddReferences is stored as a reference
                // rather than in TypeDefinitionId.
                if (!reference.IsInverse &&
                    Server.TypeTree.IsTypeOf(reference.ReferenceTypeId, ReferenceTypeIds.HasTypeDefinition) &&
                    Server.TypeTree.IsTypeOf(
                        ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris),
                        VariableTypeIds.PropertyType))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns the first NodeManager registered against the given namespace
        /// index that has opted in to NodeManagement, or <c>null</c> when none has.
        /// </summary>
        private IAsyncNodeManager? FindNodeManagementOwner(ushort namespaceIndex)
        {
            if (!NamespaceManagers.TryGetValue(namespaceIndex, out IReadOnlyList<IAsyncNodeManager>? nodeManagers))
            {
                return null;
            }

            for (int ii = 0; ii < nodeManagers.Count; ii++)
            {
                if (nodeManagers[ii].AllowNodeManagement)
                {
                    return nodeManagers[ii];
                }
            }
            return null;
        }

        private static readonly TimeSpan s_nodeManagementCompensationTimeout =
            TimeSpan.FromSeconds(5);
    }
}
