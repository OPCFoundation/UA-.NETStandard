// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Passes the validated items of the node management services to their owners. The items of
    /// a request take effect in request order: a batch contains only items whose results do not
    /// depend on each other, and each owner gets its items of a batch in one call. The owners are
    /// called one after the other.
    /// </summary>
    public partial class MasterNodeManager
    {
        /// <summary>
        /// Validates one item and turns an exception of the validation into its result.
        /// </summary>
        /// <typeparam name="T">The type of the validated value.</typeparam>
        private async ValueTask<(ServiceResult? Error, T? Value)> ValidateNodeManagementItemAsync<T>(
            Func<ValueTask<(ServiceResult? Error, T? Value)>> validate,
            CancellationToken cancellationToken)
            where T : class
        {
            try
            {
                return await validate().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return (CreateNodeManagementError(exception), null);
            }
        }

        /// <summary>
        /// Adds the nodes of a batch, sets their results and empties the batch.
        /// </summary>
        private async ValueTask AddNodesBatchAsync(
            OperationContext context,
            List<NodeManagementChange<AddNodesItem>> batch,
            ServiceResult[] results,
            NodeId[] addedNodeIds,
            INodeManagerBatchAdmission admission,
            CancellationToken cancellationToken)
        {
            OperationCanceledException? cancelled = await InvokeOwnersAsync(
                context,
                batch,
                static change => new AddNodeOperation(change),
                static (owner, callContext, operations, ct) => owner.AddNodesAsync(callContext, operations, ct),
                admission,
                cancellationToken,
                ownerCompleted: InvalidateAddedNodes).ConfigureAwait(false);

            foreach (NodeManagementChange<AddNodesItem> change in batch)
            {
                results[change.Index] = GetNodeManagementResult(change, cancellationToken);
                addedNodeIds[change.Index] = change.AddedNodeId;
            }
            ThrowIfCancelled(cancelled);
            batch.Clear();

            // a type or a node that may define namespace defaults changes cached verdicts
            // (see RequiresServerWideInvalidation); any other added node is a new instance,
            // which only event verdicts may have checked while its NodeId was unknown, and
            // a rejected item changed nothing. An owner that throws may have added part of
            // the node.
            void InvalidateAddedNodes(IAsyncNodeManager owner)
            {
                bool invalidateAddressSpace = false;
                bool invalidatePermissionCache = false;
                foreach (NodeManagementChange<AddNodesItem> change in batch)
                {
                    if (ReferenceEquals(change.Owner, owner) && (change.Succeeded || change.Exception != null))
                    {
                        invalidateAddressSpace = true;
                        invalidatePermissionCache |= RequiresServerWideInvalidation(change.Item);
                    }
                }
                InvalidateCachedVerdicts(invalidateAddressSpace, invalidatePermissionCache);
            }
        }

        /// <summary>
        /// Deletes the nodes of a batch, sets their results and empties the batch.
        /// </summary>
        private async ValueTask DeleteNodesBatchAsync(
            OperationContext context,
            List<NodeManagementChange<DeleteNodesItem>> batch,
            ServiceResult[] results,
            INodeManagerBatchAdmission admission,
            CancellationToken cancellationToken)
        {
            // the owner can detach the node from its handle.
            var nodes = new NodeState?[batch.Count];
            for (int ii = 0; ii < nodes.Length; ii++)
            {
                nodes[ii] = batch[ii].Handle!.Node;
            }

            OperationCanceledException? cancelled = await InvokeOwnersAsync(
                context,
                batch,
                static change => new DeleteNodeOperation(change),
                static (owner, callContext, operations, ct) => owner.DeleteNodesAsync(callContext, operations, ct),
                admission,
                cancellationToken,
                ownerCompleted: InvalidateDeletedNodes).ConfigureAwait(false);

            foreach (NodeManagementChange<DeleteNodesItem> change in batch)
            {
                results[change.Index] = GetNodeManagementResult(change, cancellationToken);
            }
            ThrowIfCancelled(cancelled);
            batch.Clear();

            void InvalidateDeletedNodes(IAsyncNodeManager owner)
            {
                bool invalidateAddressSpace = false;
                bool invalidatePermissionCache = false;
                for (int ii = 0; ii < nodes.Length; ii++)
                {
                    NodeManagementChange<DeleteNodesItem> change = batch[ii];
                    if (!ReferenceEquals(change.Owner, owner))
                    {
                        continue;
                    }
                    if (change.Exception != null)
                    {
                        // the owner may have removed part of the subtree before it failed.
                        invalidatePermissionCache = true;
                    }
                    else if (change.Succeeded)
                    {
                        // an event type NodeId may have resolved to the removed node.
                        invalidateAddressSpace = true;

                        // Verdicts are kept per source instance, so the deletion retires the verdicts of the
                        // deleted instance (marking it deleted does the same for the managers that do so for
                        // every node of the subtree) and leaves the verdicts of all other nodes cached.
                        nodes[ii]?.InvalidatePermissionVerdicts();
                        invalidatePermissionCache |= RequiresServerWideInvalidation(change.Owner, nodes[ii]);
                    }
                }
                InvalidateCachedVerdicts(invalidateAddressSpace, invalidatePermissionCache);
            }
        }

        private static void InvalidateCachedVerdicts(bool addressSpace, bool permissionCache)
        {
            if (addressSpace)
            {
                NodeState.InvalidateAddressSpaceVersion();
            }
            if (permissionCache)
            {
                NodeState.InvalidateRolePermissionsCache();
            }
        }

        /// <summary>
        /// Adds the references of a batch with their inverse references, sets the results and
        /// empties the batch. A reference whose inverse cannot be added is removed again.
        /// </summary>
        private async ValueTask AddReferencesBatchAsync(
            OperationContext context,
            ReferenceBatch<AddReferencesItem> batch,
            ServiceResult[] results,
            CancellationToken cancellationToken)
        {
            if (batch.Changes.Count == 0)
            {
                return;
            }

            // The data-model checks read the References the mutation changes, so concurrent
            // requests must not both pass a check (e.g. two HasTypeDefinition targets).
            await m_addReferenceSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var changes = new List<ReferenceChange<AddReferencesItem>>(batch.Changes.Count);
                foreach (ReferenceChange<AddReferencesItem> change in batch.Changes)
                {
                    ServiceResult error;
                    try
                    {
                        error = ValidateAddReferenceConstraints(
                            change.Source.Item,
                            change.SourceMetadata?.NodeClass ?? NodeClass.Unspecified,
                            GetNodeState(change.Source.Handle),
                            change.TargetNodeId,
                            change.TargetMetadata?.NodeClass ?? NodeClass.Unspecified,
                            GetNodeState(change.TargetHandle));
                    }
                    catch (Exception exception)
                    {
                        error = CreateNodeManagementError(exception);
                    }
                    if (ServiceResult.IsBad(error))
                    {
                        results[change.Source.Index] = error;
                        continue;
                    }
                    changes.Add(change);
                }

                await ChangeReferencesAsync(
                    context,
                    changes,
                    results,
                    static change => new AddReferenceOperation(change),
                    static (owner, callContext, operations, ct) =>
                        owner.AddReferencesAsync(callContext, operations, ct),
                    static change => new AddReferencesItem
                    {
                        SourceNodeId = change.TargetNodeId,
                        ReferenceTypeId = change.Source.Item.ReferenceTypeId,
                        IsForward = !change.Source.Item.IsForward,
                        TargetServerUri = string.Empty,
                        TargetNodeId = change.Source.Item.SourceNodeId,
                        TargetNodeClass = change.SourceMetadata!.NodeClass
                    },
                    StatusCodes.BadDuplicateReferenceNotAllowed,
                    LogInverseAddFailed,
                    RollbackAddedReferencesAsync,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                m_addReferenceSemaphore.Release();
            }
            batch.Clear();

            void LogInverseAddFailed(AddReferencesItem item, ServiceResult result, Exception? exception)
            {
                if (exception != null)
                {
                    m_logger.AddReferencesFailedToMirrorInverseEdgeRefType2(
                        exception, item.ReferenceTypeId, item.SourceNodeId, item.TargetNodeId);
                    return;
                }
                m_logger.AddReferencesFailedToMirrorInverseEdgeRefType(
                    item.ReferenceTypeId, item.SourceNodeId, item.TargetNodeId, result.StatusCode);
            }
        }

        /// <summary>
        /// Deletes the references of a batch with their inverse references, sets the results and
        /// empties the batch. A reference whose inverse cannot be deleted is added again.
        /// </summary>
        private async ValueTask DeleteReferencesBatchAsync(
            OperationContext context,
            ReferenceBatch<DeleteReferencesItem> batch,
            ServiceResult[] results,
            CancellationToken cancellationToken)
        {
            if (batch.Changes.Count == 0)
            {
                return;
            }

            await ChangeReferencesAsync(
                context,
                batch.Changes,
                results,
                static change => new DeleteReferenceOperation(change),
                static (owner, callContext, operations, ct) =>
                    owner.DeleteReferencesAsync(callContext, operations, ct),
                static change => new DeleteReferencesItem
                {
                    SourceNodeId = change.TargetNodeId,
                    ReferenceTypeId = change.Source.Item.ReferenceTypeId,
                    IsForward = !change.Source.Item.IsForward,
                    TargetNodeId = change.Source.Item.SourceNodeId,
                    DeleteBidirectional = false
                },
                StatusCodes.BadNoMatch,
                LogInverseDeleteFailed,
                RollbackDeletedReferencesAsync,
                cancellationToken).ConfigureAwait(false);
            batch.Clear();

            void LogInverseDeleteFailed(DeleteReferencesItem item, ServiceResult result, Exception? exception)
            {
                if (exception != null)
                {
                    m_logger.DeleteReferencesFailedToMirrorInverseDeleteRefType2(
                        exception, item.ReferenceTypeId, item.SourceNodeId, item.TargetNodeId);
                    return;
                }
                m_logger.DeleteReferencesFailedToMirrorInverseDeleteRefType(
                    item.ReferenceTypeId, item.SourceNodeId, item.TargetNodeId, result.StatusCode);
            }
        }

        /// <summary>
        /// Changes the source nodes of a batch, then the inverse references of the targets in this
        /// server, and undoes the changes whose inverse failed.
        /// </summary>
        /// <typeparam name="TItem">The request item type.</typeparam>
        /// <typeparam name="TOperation">The operation type.</typeparam>
        /// <param name="context">The context of the request.</param>
        /// <param name="changes">The changes.</param>
        /// <param name="results">The results of the request.</param>
        /// <param name="create">Creates the operation of a change.</param>
        /// <param name="invoke">Calls an owner.</param>
        /// <param name="createInverse">Creates the item of the inverse reference.</param>
        /// <param name="unchanged">
        /// The result of an inverse that needs no change, which is not a failure.
        /// </param>
        /// <param name="logInverseFailure">Logs a failed inverse.</param>
        /// <param name="rollback">Undoes changes of source nodes.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private async ValueTask ChangeReferencesAsync<TItem, TOperation>(
            OperationContext context,
            List<ReferenceChange<TItem>> changes,
            ServiceResult[] results,
            Func<NodeManagementChange<TItem>, TOperation> create,
            Func<IAsyncNodeManager, OperationContext, ReadOnlyMemory<TOperation>, CancellationToken, ValueTask> invoke,
            Func<ReferenceChange<TItem>, TItem> createInverse,
            StatusCode unchanged,
            Action<TItem, ServiceResult, Exception?> logInverseFailure,
            Func<OperationContext, List<ReferenceChange<TItem>>, ValueTask> rollback,
            CancellationToken cancellationToken)
        {
            OperationCanceledException? cancelled = await InvokeOwnersAsync(
                context,
                changes.ConvertAll(static change => change.Source),
                create,
                invoke,
                admission: null,
                cancellationToken).ConfigureAwait(false);

            var sources = new List<ReferenceChange<TItem>>(changes.Count);
            var inverses = new List<NodeManagementChange<TItem>>(changes.Count);
            foreach (ReferenceChange<TItem> change in changes)
            {
                if (IsCancelled(change.Source, cancellationToken))
                {
                    cancelled ??= (OperationCanceledException)change.Source.Exception!;
                    continue;
                }
                results[change.Source.Index] = GetNodeManagementResult(change.Source, CancellationToken.None);
                if (change.Source.Succeeded && change.TargetOwner != null)
                {
                    sources.Add(change);
                    inverses.Add(new NodeManagementChange<TItem>(
                        change.Source.Index,
                        createInverse(change),
                        change.TargetOwner,
                        change.TargetHandle,
                        StatusCodes.BadTargetNodeIdInvalid));
                }
            }

            if (cancelled != null)
            {
                // no reference keeps an end without the other one.
                await rollback(context, sources).ConfigureAwait(false);
                ThrowIfCancelled(cancelled);
            }

            cancelled = await InvokeOwnersAsync(
                context, inverses, create, invoke, admission: null, cancellationToken).ConfigureAwait(false);

            List<ReferenceChange<TItem>>? failed = null;
            for (int ii = 0; ii < inverses.Count; ii++)
            {
                NodeManagementChange<TItem> inverse = inverses[ii];
                StatusCode status = inverse.Exception is ServiceResultException serviceFailure
                    ? serviceFailure.StatusCode
                    : inverse.Exception != null ? StatusCodes.BadUnexpectedError : inverse.Result.StatusCode;
                // an owner that aborts its call with this status says nothing about the other inverses.
                if (inverse.Succeeded || (status == unchanged && !inverse.IsUnfinished))
                {
                    continue;
                }

                logInverseFailure(sources[ii].Source.Item, inverse.Result, inverse.Exception);
                (failed ??= []).Add(sources[ii]);
                if (IsCancelled(inverse, cancellationToken))
                {
                    cancelled ??= (OperationCanceledException)inverse.Exception!;
                    continue;
                }
                results[inverse.Index] = status == unchanged
                    ? new ServiceResult(StatusCodes.BadUnexpectedError)
                    : GetNodeManagementResult(inverse, CancellationToken.None);
            }
            if (failed != null)
            {
                await rollback(context, failed).ConfigureAwait(false);
            }
            ThrowIfCancelled(cancelled);
        }

        private async ValueTask RollbackAddedReferencesAsync(
            OperationContext context,
            List<ReferenceChange<AddReferencesItem>> changes)
        {
            List<NodeManagementChange<DeleteReferencesItem>> rollbacks = changes.ConvertAll(
                static change => new NodeManagementChange<DeleteReferencesItem>(
                    change.Source.Index,
                    new DeleteReferencesItem
                    {
                        SourceNodeId = change.Source.Item.SourceNodeId,
                        ReferenceTypeId = change.Source.Item.ReferenceTypeId,
                        IsForward = change.Source.Item.IsForward,
                        TargetNodeId = change.Source.Item.TargetNodeId,
                        DeleteBidirectional = false
                    },
                    change.Source.Owner,
                    change.Source.Handle,
                    StatusCodes.BadSourceNodeIdInvalid));

            await InvokeOwnersAsync(
                context,
                rollbacks,
                static change => new DeleteReferenceOperation(change),
                static (owner, callContext, operations, ct) =>
                    owner.DeleteReferencesAsync(callContext, operations, ct),
                admission: null,
                CancellationToken.None,
                s_nodeManagementCompensationTimeout).ConfigureAwait(false);

            foreach (NodeManagementChange<DeleteReferencesItem> rollback in rollbacks)
            {
                DeleteReferencesItem item = rollback.Item;
                if (rollback.Exception != null)
                {
                    m_logger.AddReferencesRollbackFailed2(
                        rollback.Exception, item.ReferenceTypeId, item.SourceNodeId, item.TargetNodeId);
                }
                else if (!rollback.Succeeded)
                {
                    m_logger.AddReferencesRollbackFailed(
                        item.ReferenceTypeId, item.SourceNodeId, item.TargetNodeId, rollback.Result.StatusCode);
                }
            }
        }

        private async ValueTask RollbackDeletedReferencesAsync(
            OperationContext context,
            List<ReferenceChange<DeleteReferencesItem>> changes)
        {
            List<NodeManagementChange<AddReferencesItem>> rollbacks = changes.ConvertAll(
                static change => new NodeManagementChange<AddReferencesItem>(
                    change.Source.Index,
                    new AddReferencesItem
                    {
                        SourceNodeId = change.Source.Item.SourceNodeId,
                        ReferenceTypeId = change.Source.Item.ReferenceTypeId,
                        IsForward = change.Source.Item.IsForward,
                        TargetServerUri = string.Empty,
                        TargetNodeId = change.Source.Item.TargetNodeId,
                        TargetNodeClass = change.TargetMetadata?.NodeClass ?? NodeClass.Unspecified
                    },
                    change.Source.Owner,
                    change.Source.Handle,
                    StatusCodes.BadSourceNodeIdInvalid));

            await InvokeOwnersAsync(
                context,
                rollbacks,
                static change => new AddReferenceOperation(change),
                static (owner, callContext, operations, ct) =>
                    owner.AddReferencesAsync(callContext, operations, ct),
                admission: null,
                CancellationToken.None,
                s_nodeManagementCompensationTimeout).ConfigureAwait(false);

            foreach (NodeManagementChange<AddReferencesItem> rollback in rollbacks)
            {
                AddReferencesItem item = rollback.Item;
                if (rollback.Exception != null)
                {
                    m_logger.DeleteReferencesRollbackFailed2(
                        rollback.Exception, item.ReferenceTypeId, item.SourceNodeId, item.TargetNodeId);
                }
                else if (!rollback.Succeeded)
                {
                    m_logger.DeleteReferencesRollbackFailed(
                        item.ReferenceTypeId, item.SourceNodeId, item.TargetNodeId, rollback.Result.StatusCode);
                }
            }
        }

        /// <summary>
        /// Calls every owner once with its changes, one owner after the other. The outcome is
        /// recorded in the changes: an owner that throws fails the changes it reported no result
        /// for, and once the request is cancelled the remaining owners are not called.
        /// </summary>
        /// <typeparam name="TItem">The request item type.</typeparam>
        /// <typeparam name="TOperation">The operation type.</typeparam>
        /// <param name="context">The context of the request.</param>
        /// <param name="changes">The changes.</param>
        /// <param name="create">Creates the operation of a change.</param>
        /// <param name="invoke">Calls an owner.</param>
        /// <param name="admission">
        /// The address-space mutation admission the owner may use while it is called, or
        /// <c>null</c> when the service has none.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="ownerTimeout">
        /// The time each owner has for its changes instead of <paramref name="cancellationToken"/>,
        /// or <c>null</c> for no limit. An owner that exceeds it fails its own changes only. The
        /// remaining owners are called even when it ignores the cancellation; the method returns
        /// when every call has ended.
        /// </param>
        /// <param name="ownerCompleted">
        /// Called when the outcome of an owner is recorded, before the next owner is called: its
        /// changes are visible already, and the next owner can take any time.
        /// </param>
        /// <returns>
        /// The cancellation of the request, or <c>null</c>. An owner can report the result of every
        /// change before it is cancelled, so the changes do not always show it: the caller throws it
        /// when it has completed or undone the changes.
        /// </returns>
        private async ValueTask<OperationCanceledException?> InvokeOwnersAsync<TItem, TOperation>(
            OperationContext context,
            List<NodeManagementChange<TItem>> changes,
            Func<NodeManagementChange<TItem>, TOperation> create,
            Func<IAsyncNodeManager, OperationContext, ReadOnlyMemory<TOperation>, CancellationToken, ValueTask> invoke,
            INodeManagerBatchAdmission? admission,
            CancellationToken cancellationToken,
            TimeSpan? ownerTimeout = null,
            Action<IAsyncNodeManager>? ownerCompleted = null)
        {
            if (changes.Count == 0)
            {
                return null;
            }

            var owners = OwnerPartition.Create(changes.Count);
            TOperation[]? operations = null;
            List<(IAsyncNodeManager Owner, Task Running)>? late = null;
            try
            {
                for (int ii = 0; ii < changes.Count; ii++)
                {
                    owners.Assign(ii, changes[ii].Owner);
                }
                operations = owners.RentOperations<TOperation>();
                owners.BeginPlacement();
                for (int ii = 0; ii < changes.Count; ii++)
                {
                    operations[owners.Place(ii)] = create(changes[ii]);
                }

                OperationCanceledException? cancelled = null;
                for (int group = 0; group < owners.OwnerCount; group++)
                {
                    IAsyncNodeManager owner = owners.GetOwner(group);
                    Exception? failure = cancelled;
                    if (failure == null)
                    {
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var slice = new ReadOnlyMemory<TOperation>(
                                operations, owners.GetStart(group), owners.GetLength(group));
                            if (ownerTimeout is { } limit)
                            {
                                // on a thread of its own, because the owner can block before it returns.
                                Task running = Task.Run(
                                    () => InvokeOwnerAsync(owner, slice).AsTask(), CancellationToken.None);
                                try
                                {
                                    await running.WaitAsync(limit, GetClock()).ConfigureAwait(false);
                                }
                                catch (TimeoutException)
                                {
                                    // the owner ignores its cancellation: the next owners do not wait for it.
                                    (late ??= []).Add((owner, running));
                                    continue;
                                }
                            }
                            else
                            {
                                await InvokeOwnerAsync(owner, slice).ConfigureAwait(false);
                            }

                            // the owner can return normally although the request was cancelled meanwhile.
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                        catch (Exception exception) when (exception is not OutOfMemoryException)
                        {
                            failure = exception;
                            if (cancellationToken.IsCancellationRequested)
                            {
                                // another failure of the owner stays the outcome of its changes.
                                cancelled = exception as OperationCanceledException ??
                                    new OperationCanceledException(
                                        "The request was cancelled.", exception, cancellationToken);
                            }
                        }
                    }
                    if (failure != null)
                    {
                        Fail(owner, failure);
                    }
                    ownerCompleted?.Invoke(owner);
                }

                if (late != null)
                {
                    // the request keeps the operations and its node managers until these calls end.
                    foreach ((IAsyncNodeManager owner, Task running) in late)
                    {
                        try
                        {
                            await running.ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is not OutOfMemoryException)
                        {
                            Fail(owner, exception);
                        }
                    }
                    late = null;
                }
                return cancelled;
            }
            finally
            {
                // a call that did not end can still use the operations.
                if (late == null)
                {
                    OwnerPartition.ReturnOperations(operations);
                }
                owners.Return();
            }

            TimeProvider GetClock()
            {
                return (Server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System;
            }

            void Fail(IAsyncNodeManager owner, Exception failure)
            {
                foreach (NodeManagementChange<TItem> change in changes)
                {
                    if (ReferenceEquals(change.Owner, owner) && !change.HasOutcome)
                    {
                        change.SetUnfinished(failure);
                    }
                }
            }

            async ValueTask InvokeOwnerAsync(IAsyncNodeManager owner, ReadOnlyMemory<TOperation> slice)
            {
                if (ownerTimeout is not { } limit)
                {
                    await InvokeSliceAsync(owner, slice, cancellationToken).ConfigureAwait(false);
                    return;
                }

                using CancellationTokenSource timeout = GetClock().CreateCancellationTokenSource(limit);
                await InvokeSliceAsync(owner, slice, timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
            }

            async ValueTask InvokeSliceAsync(
                IAsyncNodeManager owner,
                ReadOnlyMemory<TOperation> slice,
                CancellationToken ct)
            {
                if (admission == null)
                {
                    await invoke(owner, context, slice, ct).ConfigureAwait(false);
                    return;
                }

                var permit = new NodeManagerCallbackPermit(
                    GetAdmissionCapabilities(admission),
                    GetExplicitCallbackPermit(context),
                    m_nodeManagementHostId);
                using var callbackContext = new OperationContext(context, permit);
                try
                {
                    await invoke(owner, callbackContext, slice, ct).ConfigureAwait(false);
                }
                finally
                {
                    await permit.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private static void ThrowIfCancelled(OperationCanceledException? cancelled)
        {
            if (cancelled != null)
            {
                ExceptionDispatchInfo.Capture(cancelled).Throw();
            }
        }

        private static bool IsCancelled<TItem>(
            NodeManagementChange<TItem> change,
            CancellationToken cancellationToken)
        {
            return change.Exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
        }

        /// <summary>
        /// Gets the result of a change; a cancellation of the request propagates.
        /// </summary>
        /// <typeparam name="TItem">The request item type.</typeparam>
        private ServiceResult GetNodeManagementResult<TItem>(
            NodeManagementChange<TItem> change,
            CancellationToken cancellationToken)
        {
            if (change.Exception == null)
            {
                return change.Result;
            }
            if (IsCancelled(change, cancellationToken))
            {
                change.ThrowIfFailed();
            }
            return change.Exception is ServiceResultException serviceFailure
                ? new ServiceResult(serviceFailure)
                : CreateNodeManagementError(change.Exception);
        }

        private (ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos) CreateNodeManagementResponse(
            OperationContext context,
            ServiceResult[] results)
        {
            var statusCodes = new StatusCode[results.Length];
            for (int ii = 0; ii < results.Length; ii++)
            {
                statusCodes[ii] = results[ii].StatusCode;
            }
            return (statusCodes.ToArrayOf(), CreateNodeManagementDiagnostics(context, results));
        }

        private ArrayOf<DiagnosticInfo> CreateNodeManagementDiagnostics(
            OperationContext context,
            ServiceResult[] results)
        {
            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) == 0)
            {
                return default;
            }

            DiagnosticInfo[]? diagnosticInfos = null;
            for (int ii = 0; ii < results.Length; ii++)
            {
                if (ServiceResult.IsBad(results[ii]))
                {
                    diagnosticInfos ??= new DiagnosticInfo[results.Length];
                    diagnosticInfos[ii] = new DiagnosticInfo(
                        results[ii],
                        context.DiagnosticsMask,
                        false,
                        context.StringTable,
                        m_logger);
                }
            }
            return diagnosticInfos != null ? diagnosticInfos.ToArrayOf() : default;
        }

        /// <summary>
        /// Whether the data model restricts a reference by the other references of its nodes.
        /// </summary>
        private bool IsConstrainedReferenceType(NodeId referenceTypeId)
        {
            return Server.TypeTree.IsTypeOf(referenceTypeId, ReferenceTypeIds.HasProperty) ||
                Server.TypeTree.IsTypeOf(referenceTypeId, ReferenceTypeIds.HasTypeDefinition) ||
                Server.TypeTree.IsTypeOf(referenceTypeId, ReferenceTypeIds.HasModellingRule);
        }
    }
}
