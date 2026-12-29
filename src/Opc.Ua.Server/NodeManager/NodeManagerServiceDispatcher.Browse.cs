// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    internal sealed partial class NodeManagerServiceDispatcher
    {
        /// <summary>
        /// Browses the requested nodes, applying view validation and collecting results and continuation points.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="AggregateException">The Browse fails and releasing its continuation
        /// points also fails.</exception>
        internal async ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> BrowseAsync(
            OperationContext context,
            ViewDescription view,
            uint maxReferencesPerNode,
            ArrayOf<BrowseDescription> nodesToBrowse,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);

            // the timestamp/version checks are service level results (OPC 10000-4, 5.9.2.3).
            ViewDescriptionValidator.ValidateParameters(view);

            if (view != null && !view.ViewId.IsNull)
            {
                await ResolveViewAsync(context, view, cancellationToken).ConfigureAwait(false);
            }

            var pages = new BrowsePage[nodesToBrowse.Count];
            BrowseReferenceBudget? budget = CreateReferenceBudget(context, pages.Length);
            uint maxResults = LimitReferencesPerNode(maxReferencesPerNode, context.Execution.ResponseBytesRemaining);
            try
            {
                for (int ii = 0; ii < pages.Length; ii++)
                {
                    ThrowIfRequestEnded(context);
                    BrowsePage page = pages[ii] = new BrowsePage(ii) { Budget = budget };

                    // need to trap unexpected exceptions to handle bugs in the node managers.
                    try
                    {
                        await BeginBrowseAsync(
                            context, view, maxResults, nodesToBrowse[ii], page, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        page.Fail(e);
                        ReleasePoint(page);
                    }
                }

                await FetchPagesAsync(context, pages, budget, cancellationToken).ConfigureAwait(false);
                return CompletePages(context, pages);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                ReleasePages(context, pages, failure);
                throw;
            }
        }

        /// <summary>
        /// Resumes or releases browse continuation points and returns per-point results and diagnostics.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="AggregateException">The BrowseNext fails and releasing its continuation
        /// points also fails.</exception>
        internal async ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            BrowseNextAsync(
                OperationContext context,
                bool releaseContinuationPoints,
                ArrayOf<ByteString> continuationPoints,
                CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);

            var pages = new BrowsePage[continuationPoints.Count];
            BrowseReferenceBudget? budget = CreateReferenceBudget(context, pages.Length);
            try
            {
                for (int ii = 0; ii < pages.Length; ii++)
                {
                    ThrowIfRequestEnded(context);
                    BrowsePage page = pages[ii] = new BrowsePage(ii) { Budget = budget };
                    page.Point = context.Session?.ContinuationPoints.RestoreBrowse(continuationPoints[ii]);
                    page.Lease = TryEnterContinuation(page.Point);
                    await ResumeBrowseAsync(context, releaseContinuationPoints, page, cancellationToken)
                        .ConfigureAwait(false);
                }

                await FetchPagesAsync(context, pages, budget, cancellationToken).ConfigureAwait(false);
                return CompletePages(context, pages);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                ReleasePages(context, pages, failure);
                throw;
            }
            finally
            {
                foreach (BrowsePage page in pages)
                {
                    page?.Lease?.Dispose();
                }
            }
        }

        /// <summary>
        /// Limits the references fetched for one node to what the rest of the response
        /// byte budget can still hold: one more reference than the budget fits at the
        /// smallest reference size. A node with more references gets a continuation point
        /// and its result exceeds the budget, so no node keeps more references than the
        /// response could carry.
        /// </summary>
        /// <param name="requested">The limit of the client; zero means no limit.</param>
        /// <param name="remaining">The bytes left in the response byte budget; negative
        /// when the call has no budget.</param>
        internal static uint LimitReferencesPerNode(uint requested, long remaining)
        {
            if (remaining < 0)
            {
                return requested;
            }
            long limit = Math.Min(uint.MaxValue, GetReferenceLimit(remaining));
            return requested == 0 || requested > limit ? (uint)limit : requested;
        }

        /// <summary>
        /// One more reference than the rest of the response byte budget can hold at the
        /// smallest reference size.
        /// </summary>
        private static long GetReferenceLimit(long remaining)
        {
            return (remaining / ResponseSizeEstimator.MinReferenceDescriptionSize) + 1;
        }

        /// <summary>
        /// Limits the references all nodes of a request collect together: the pages are
        /// charged against the response byte budget once they are complete. One node needs no
        /// shared limit: <see cref="LimitReferencesPerNode"/> already limits its page.
        /// </summary>
        private static BrowseReferenceBudget? CreateReferenceBudget(OperationContext context, int pageCount)
        {
            long remaining = context.Execution.ResponseBytesRemaining;
            return remaining < 0 || pageCount < 2 ? null : new BrowseReferenceBudget(GetReferenceLimit(remaining));
        }

        private static void ThrowIfRequestEnded(OperationContext context)
        {
            // check if request has timed out or been cancelled.
            if (StatusCode.IsBad(context.OperationStatus))
            {
                throw new ServiceResultException(context.OperationStatus);
            }
        }

        /// <summary>
        /// Resolves the View of a Browse and checks that the user can browse it.
        /// </summary>
        /// <exception cref="ServiceResultException">The View does not exist or access is denied.</exception>
        private async ValueTask ResolveViewAsync(
            OperationContext context,
            ViewDescription view,
            CancellationToken cancellationToken)
        {
            (NodeHandle? viewHandle, IAsyncNodeManager? viewManager) =
                await GetManagerHandleAsync(context, view.ViewId, cancellationToken)
                .ConfigureAwait(false);

            if (viewHandle == null || viewManager == null)
            {
                throw new ServiceResultException(StatusCodes.BadViewIdUnknown);
            }

            NodeMetadata? metadata = await viewManager.GetNodeMetadataAsync(
                    context,
                    viewHandle,
                    BrowseResultMask.NodeClass,
                    cancellationToken)
                .ConfigureAwait(false);

            if (metadata == null || metadata.NodeClass != NodeClass.View)
            {
                throw new ServiceResultException(StatusCodes.BadViewIdUnknown);
            }

            // validate access rights and role permissions
            ServiceResult validationResult = await ValidatePermissionsAsync(
                    context,
                    viewManager,
                    viewHandle,
                    PermissionType.Browse,
                    null,
                    true,
                    cancellationToken)
                .ConfigureAwait(false);
            if (ServiceResult.IsBad(validationResult))
            {
                throw new ServiceResultException(validationResult);
            }
            view.Handle = viewHandle;
        }

        /// <summary>
        /// Validates one node of a Browse and routes it to its owner.
        /// </summary>
        private async ValueTask BeginBrowseAsync(
            OperationContext context,
            ViewDescription? view,
            uint maxResults,
            BrowseDescription nodeToBrowse,
            BrowsePage page,
            CancellationToken cancellationToken)
        {
            // find node manager that owns the node.
            (NodeHandle? handle, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
                context, nodeToBrowse.NodeId, cancellationToken)
                .ConfigureAwait(false);

            if (handle == null)
            {
                page.Fail(s_nodeIdUnknown);
                return;
            }

            if (!IsValidReferenceType(nodeToBrowse.ReferenceTypeId))
            {
                page.Fail(StatusCodes.BadReferenceTypeIdInvalid);
                return;
            }

            if (nodeToBrowse.BrowseDirection is < BrowseDirection.Forward or > BrowseDirection.Both)
            {
                page.Fail(StatusCodes.BadBrowseDirectionInvalid);
                return;
            }

            // validate access rights and role permissions
            ServiceResult validationResult = await ValidatePermissionsAsync(
                    context,
                    nodeManager,
                    handle,
                    PermissionType.Browse,
                    null,
                    true,
                    cancellationToken)
                .ConfigureAwait(false);
            if (ServiceResult.IsBad(validationResult))
            {
                page.Fail(validationResult);
                return;
            }

            bool allReferences = nodeToBrowse.ReferenceTypeId.IsNull;
            page.Point = new ContinuationPoint
            {
                Generation = GetGenerationReference(context, nodeManager!).Reference,
                View = view,
                NodeToBrowse = handle,
                RequestedNodeId = nodeToBrowse.NodeId,
                MaxResultsToReturn = maxResults,
                BrowseDirection = nodeToBrowse.BrowseDirection,
                ReferenceTypeId = allReferences ? ReferenceTypeIds.References : nodeToBrowse.ReferenceTypeId,
                IncludeSubtypes = allReferences || nodeToBrowse.IncludeSubtypes,
                NodeClassMask = nodeToBrowse.NodeClassMask,
                ResultMask = (BrowseResultMask)nodeToBrowse.ResultMask
            };
            RoutePage(context, page);
        }

        /// <summary>
        /// Whether a Browse can use the ReferenceType: it exists in the address space, or it is
        /// null or the base type to browse all References.
        /// </summary>
        private bool IsValidReferenceType(NodeId referenceTypeId)
        {
            return referenceTypeId.IsNull ||
                referenceTypeId == ReferenceTypeIds.References ||
                (Server.TypeTree.IsKnown(referenceTypeId) &&
                    Server.TypeTree.IsTypeOf(referenceTypeId, ReferenceTypeIds.References));
        }

        /// <summary>
        /// Validates one restored continuation point of a BrowseNext and routes it to its
        /// owner, or releases it.
        /// </summary>
        private async ValueTask ResumeBrowseAsync(
            OperationContext context,
            bool release,
            BrowsePage page,
            CancellationToken cancellationToken)
        {
            ServiceResult error = ServiceResult.Good;
            if (page.Point is { } point && page.Lease != null)
            {
                error = await ValidatePermissionsAsync(
                    context, point.Manager, point.NodeToBrowse, PermissionType.Browse,
                    null, true, cancellationToken).ConfigureAwait(false);
                // the ReferenceType can be deleted between the Browse and the BrowseNext.
                if (!release && ServiceResult.IsGood(error) && !IsValidReferenceType(point.ReferenceTypeId))
                {
                    error = StatusCodes.BadReferenceTypeIdInvalid;
                }
                if (!release && ServiceResult.IsGood(error))
                {
                    // the restored page keeps the limit of its Browse.
                    point.MaxResultsToReturn = LimitReferencesPerNode(
                        point.MaxResultsToReturn, context.Execution.ResponseBytesRemaining);
                    try
                    {
                        RoutePage(context, page);
                        return;
                    }
                    catch (ServiceResultException e)
                    {
                        error = new ServiceResult(e);
                    }
                }
            }
            else if (!release)
            {
                error = StatusCodes.BadContinuationPointInvalid;
            }

            // a retired continuation can be released without calling its unavailable owner.
            if (ServiceResult.IsGood(error))
            {
                page.Complete();
            }
            else
            {
                page.Fail(error);
            }
            ReleasePoint(page);
        }

        /// <summary>
        /// Routes a page to the node manager that issued its continuation point, unless a
        /// node override it depends on has changed.
        /// </summary>
        /// <exception cref="ServiceResultException">The continuation point is no longer valid.</exception>
        private void RoutePage(OperationContext context, BrowsePage page)
        {
            // One snapshot for both checks: a point without override owners skips target
            // tracking because ValidateOverrideOwners rejects any override in this snapshot.
            NodeManagerRoutingTable.RoutingSnapshot routing = GetRouting(context);
            ContinuationPoint point = page.Point!;
            point.OverrideOwners ??= CaptureOverrideOwners(routing);
            point.ValidateOverrideOwners(routing);
            point.ValidateOverrideTargets(routing);
            page.Owner = point.Manager ??
                throw new ServiceResultException(StatusCodes.BadContinuationPointInvalid);
        }

        /// <summary>
        /// Calls the owners with the nodes routed to them until every page is full or
        /// complete. The dispatcher drops references an owner could not filter itself, so a
        /// node can take several rounds.
        /// </summary>
        /// <exception cref="ServiceResultException">The request ended, or the references
        /// exceed the response size limit.</exception>
        private async ValueTask FetchPagesAsync(
            OperationContext context,
            BrowsePage[] pages,
            BrowseReferenceBudget? budget,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                ThrowIfRequestEnded(context);
                var partition = OwnerPartition.Create(pages.Length);
                BrowseOperation[]? operations = null;
                try
                {
                    for (int ii = 0; ii < pages.Length; ii++)
                    {
                        if (pages[ii] is { Owner: { } owner, NeedsReferences: true })
                        {
                            partition.Assign(ii, owner);
                        }
                    }
                    if (partition.RoutedCount == 0)
                    {
                        return;
                    }
                    if (budget is { IsExhausted: true })
                    {
                        throw CreateResponseTooLarge();
                    }

                    operations = partition.RentOperations<BrowseOperation>();
                    partition.BeginPlacement();
                    for (int ii = 0; ii < pages.Length; ii++)
                    {
                        if (partition.IsRouted(ii))
                        {
                            pages[ii].BeginRound();
                            operations[partition.Place(ii)] = new BrowseOperation(pages[ii]);
                        }
                    }

                    await partition.InvokeAsync(
                            operations,
                            (context, cancellationToken),
                            static (owner, slice, state) => BrowseOwnerAsync(
                                owner, state.context, slice, state.cancellationToken))
                        .ConfigureAwait(false);

                    for (int ii = 0; ii < pages.Length; ii++)
                    {
                        if (partition.IsRouted(ii))
                        {
                            await FilterPageAsync(context, pages[ii], cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    OwnerPartition.ReturnOperations(operations);
                    partition.Return();
                }
            }
        }

        /// <summary>
        /// Calls one owner. An exception fails the nodes the owner has not reported an
        /// outcome for, not the nodes of other owners.
        /// </summary>
        private static async ValueTask BrowseOwnerAsync(
            IAsyncNodeManager owner,
            OperationContext context,
            ReadOnlyMemory<BrowseOperation> operations,
            CancellationToken cancellationToken)
        {
            try
            {
                await owner.BrowseAsync(context, operations, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                foreach (BrowseOperation operation in operations.Span)
                {
                    if (!operation.HasOutcome)
                    {
                        operation.SetException(e);
                    }
                }
            }
        }

        /// <summary>
        /// Fills in the target attributes the owner left to the dispatcher and drops the
        /// references the client did not ask for. Releases the continuation point of a node
        /// that has no more references or that failed.
        /// </summary>
        private async ValueTask FilterPageAsync(
            OperationContext context,
            BrowsePage page,
            CancellationToken cancellationToken)
        {
            if (page.State == BrowsePageState.Untouched)
            {
                page.Fail(s_nodeIdUnknown);
            }
            else if (page.References is { } references)
            {
                try
                {
                    ContinuationPoint point = page.Point!;
                    NodeManagerRoutingTable.RoutingSnapshot routing = GetRouting(context);
                    int kept = page.FilteredCount;
                    for (int ii = kept; ii < references.Count; ii++)
                    {
                        ReferenceDescription reference = references[ii];
                        point.ValidateOverrideTarget(routing, reference.NodeId);
                        if ((reference.Unfiltered ||
                            (!reference.NodeId.IsAbsolute &&
                                routing.NodeOverrides.ContainsKey((NodeId)reference.NodeId))) &&
                            (reference.NodeId.IsAbsolute ||
                                !await UpdateReferenceDescriptionAsync(
                                    context,
                                    (NodeId)reference.NodeId,
                                    (NodeClass)point.NodeClassMask,
                                    point.ResultMask,
                                    reference,
                                    cancellationToken).ConfigureAwait(false)))
                        {
                            continue;
                        }
                        references[kept++] = reference;
                    }
                    page.KeepFirst(kept);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    page.Fail(e);
                }
            }

            if (page.State != BrowsePageState.Suspended)
            {
                ReleasePoint(page);
            }
        }

        /// <summary>
        /// Charges the pages against the response byte budget, saves the continuation points
        /// of the nodes with more references, and creates the results in request order.
        /// </summary>
        /// <exception cref="ServiceResultException">The references exceed the response size
        /// limit.</exception>
        private (ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos) CompletePages(
            OperationContext context,
            BrowsePage[] pages)
        {
            // a response that exceeds the message size limit cannot be sent.
            if (context.Execution.ResponseBytesRemaining >= 0)
            {
                foreach (BrowsePage page in pages)
                {
                    if (!context.Execution.TryChargeResponse(ResponseSizeEstimator.Estimate(page.References)))
                    {
                        throw CreateResponseTooLarge();
                    }
                }
            }

            var results = new BrowseResult[pages.Length];
            DiagnosticInfo[]? diagnosticInfos = null;
            uint continuationPointsAssigned = 0;
            for (int ii = 0; ii < pages.Length; ii++)
            {
                BrowsePage page = pages[ii];
                try
                {
                    if (page.References != null)
                    {
                        TranslateDisplayNames(context, page.References);
                    }
                    if (page.Point is { } point)
                    {
                        if (context.Session is { } session &&
                            (m_maxContinuationPointsPerBrowse == 0 ||
                                continuationPointsAssigned < m_maxContinuationPointsPerBrowse))
                        {
                            point.Id = Guid.NewGuid();
                            session.ContinuationPoints.SaveBrowse(point);
                            page.ContinuationPointId = point.Id.ToByteArray().ToByteString();
                            continuationPointsAssigned++;
                        }
                        else
                        {
                            page.Truncate(StatusCodes.BadNoContinuationPoints);
                            ReleasePoint(page);
                        }
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    page.Fail(e);
                    ReleasePoint(page);
                }

                results[ii] = new BrowseResult
                {
                    StatusCode = page.Error.StatusCode,
                    ContinuationPoint = page.ContinuationPointId,
                    References = page.GetResultReferences()
                };

                if (page.Error.Code != StatusCodes.Good &&
                    (context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                {
                    (diagnosticInfos ??= new DiagnosticInfo[pages.Length])[ii] =
                        ServerUtils.CreateDiagnosticInfo(Server, context, page.Error, m_logger)!;
                }
            }

            // clear the diagnostics array if no diagnostics requested or no errors occurred.
            UpdateDiagnostics(context, diagnosticInfos != null, ref diagnosticInfos);
            ArrayOf<DiagnosticInfo> diagnostics = default;
            if (diagnosticInfos != null)
            {
                diagnostics = diagnosticInfos;
            }
            return (results, diagnostics);
        }

        private static ServiceResultException CreateResponseTooLarge()
        {
            return new ServiceResultException(
                StatusCodes.BadResponseTooLarge,
                "The references of the Browse exceed the response size limit.");
        }

        /// <summary>
        /// Disposes the continuation point of a page that needs it no more. A failure to
        /// release it fails the node, unless the node has failed already.
        /// </summary>
        private static void ReleasePoint(BrowsePage page)
        {
            ContinuationPoint? point = page.Point;
            page.Point = null;
            try
            {
                point?.Dispose();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (ServiceResult.IsGood(page.Error))
                {
                    page.Fail(e);
                }
            }
        }

        /// <summary>
        /// Releases the continuation points of a request that fails. A point whose release
        /// fails does not stop the release of the others.
        /// </summary>
        /// <exception cref="AggregateException">The failure of the request and the release
        /// failures.</exception>
        private static void ReleasePages(OperationContext context, BrowsePage[] pages, Exception failure)
        {
            List<Exception>? cleanupFailures = null;
            foreach (BrowsePage page in pages)
            {
                if (page?.Point is not { } point)
                {
                    continue;
                }
                page.Point = null;
                try
                {
                    // the session owns a point that was saved, and may have released it.
                    if (page.ContinuationPointId.IsEmpty)
                    {
                        point.Dispose();
                    }
                    else
                    {
                        context.Session?.ContinuationPoints.RestoreBrowse(page.ContinuationPointId)?.Dispose();
                    }
                }
                catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                {
                    (cleanupFailures ??= [failure]).Add(cleanupFailure);
                }
            }
            if (cleanupFailures != null)
            {
                throw new AggregateException("Browse and continuation cleanup failed.", cleanupFailures);
            }
        }
    }
}
