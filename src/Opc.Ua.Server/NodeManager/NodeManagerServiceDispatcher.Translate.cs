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
        private const int MaxRelativePathElements = 4096;

        /// <summary>
        /// The work one browse path may cost: node expansions plus the targets they yield.
        /// </summary>
        internal const int MaxTranslateBrowsePathWork = 100_000;

        /// <summary>
        /// The work one TranslateBrowsePathsToNodeIds request may cost over all of its paths.
        /// </summary>
        internal const int MaxTranslateBrowsePathsRequestWork = 1_000_000;

        /// <summary>
        /// Translates browse paths to target node identifiers and collects per-path results and diagnostics.
        /// </summary>
        /// <remarks>
        /// The paths advance together: every round takes the next step of each path and passes
        /// each node manager the steps from its own nodes in one call.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        internal async ValueTask<(ArrayOf<BrowsePathResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            TranslateBrowsePathsToNodeIdsAsync(
            OperationContext context,
            ArrayOf<BrowsePath> browsePaths,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
            var walks = new BrowsePathWalk[browsePaths.Count];
            var budget = new TranslateBrowsePathBudget(MaxTranslateBrowsePathsRequestWork);

            for (int ii = 0; ii < walks.Length; ii++)
            {
                ThrowIfRequestEnded(context);
                BrowsePathWalk walk = walks[ii] = new BrowsePathWalk(ii, budget);
                try
                {
                    await BeginWalkAsync(context, browsePaths[ii], walk, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    FailWalk(context, walk, e, cancellationToken);
                }
            }

            while (true)
            {
                var partition = OwnerPartition.Create(walks.Length);
                TranslateOperation[]? operations = null;
                try
                {
                    foreach (BrowsePathWalk walk in walks)
                    {
                        if (!walk.IsCompleted)
                        {
                            partition.Assign(walk.Step.Index, walk.Step.Owner!);
                        }
                    }
                    if (partition.RoutedCount == 0)
                    {
                        break;
                    }

                    operations = partition.RentOperations<TranslateOperation>();
                    partition.BeginPlacement();
                    for (int ii = 0; ii < walks.Length; ii++)
                    {
                        if (partition.IsRouted(ii))
                        {
                            operations[partition.Place(ii)] = new TranslateOperation(walks[ii].Step);
                        }
                    }

                    await partition.InvokeAsync(
                            operations,
                            (context, cancellationToken),
                            static (owner, slice, state) => TranslateOwnerAsync(
                                owner, state.context, slice, state.cancellationToken))
                        .ConfigureAwait(false);

                    for (int ii = 0; ii < walks.Length; ii++)
                    {
                        if (!partition.IsRouted(ii))
                        {
                            continue;
                        }
                        BrowsePathWalk walk = walks[ii];

                        // need to trap unexpected exceptions to handle bugs in the node managers.
                        try
                        {
                            await CompleteStepAsync(context, walk, cancellationToken).ConfigureAwait(false);
                            await BeginStepAsync(context, walk, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            FailWalk(context, walk, e, cancellationToken);
                        }
                    }
                }
                finally
                {
                    OwnerPartition.ReturnOperations(operations);
                    partition.Return();
                }
            }

            return CompleteWalks(context, walks);
        }

        /// <summary>
        /// Validates a browse path and begins its first step.
        /// </summary>
        private async ValueTask BeginWalkAsync(
            OperationContext context,
            BrowsePath browsePath,
            BrowsePathWalk walk,
            CancellationToken cancellationToken)
        {
            // check for valid start node.
            (NodeHandle? sourceHandle, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
                context,
                browsePath.StartingNode,
                cancellationToken)
                .ConfigureAwait(false);

            if (sourceHandle == null)
            {
                walk.Fail(StatusCodes.BadNodeIdUnknown);
                return;
            }

            // check the relative path.
            ArrayOf<RelativePathElement> elements = browsePath.RelativePath.Elements;

            if (elements.IsEmpty)
            {
                walk.Fail(StatusCodes.BadNothingToDo);
                return;
            }

            if (elements.Count > MaxRelativePathElements)
            {
                walk.Fail(StatusCodes.BadQueryTooComplex);
                return;
            }

            for (int ii = 0; ii < elements.Count; ii++)
            {
                RelativePathElement element = elements[ii];

                if (element == null || element.TargetName.IsNull)
                {
                    walk.Fail(StatusCodes.BadBrowseNameInvalid);
                    return;
                }

                if (element.ReferenceTypeId.IsNull)
                {
                    element.ReferenceTypeId = ReferenceTypeIds.References;
                    element.IncludeSubtypes = true;
                }
            }

            // validate access rights and role permissions
            ServiceResult serviceResult = await ValidatePermissionsAsync(
                    context,
                    nodeManager,
                    sourceHandle,
                    PermissionType.Browse,
                    null,
                    true,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!ServiceResult.IsGood(serviceResult))
            {
                walk.Fail(serviceResult);
                return;
            }

            walk.Elements = elements;
            walk.Step.Begin(nodeManager!, sourceHandle, elements[0]);
        }

        /// <summary>
        /// Calls one owner. An exception fails every step of the call.
        /// </summary>
        private static async ValueTask TranslateOwnerAsync(
            IAsyncNodeManager owner,
            OperationContext context,
            ReadOnlyMemory<TranslateOperation> operations,
            CancellationToken cancellationToken)
        {
            try
            {
                await owner.TranslateBrowsePathsAsync(context, operations, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                foreach (TranslateOperation operation in operations.Span)
                {
                    operation.SetException(e);
                }
            }
        }

        /// <summary>
        /// Pops the pending nodes of a path until one of them has a step to dispatch. The path
        /// is complete when there is none.
        /// </summary>
        private async ValueTask BeginStepAsync(
            OperationContext context,
            BrowsePathWalk walk,
            CancellationToken cancellationToken)
        {
            while (!walk.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfRequestEnded(context);
                if (!walk.TryPop(out ExpandedNodeId nextTarget, out int nextIndex))
                {
                    walk.Complete();
                    return;
                }
                if (nextTarget.IsAbsolute)
                {
                    walk.Targets.Add(new BrowsePathTarget
                    {
                        TargetId = nextTarget,
                        RemainingPathIndex = (uint)nextIndex
                    });
                    continue;
                }

                NodeHandle? handle;
                IAsyncNodeManager? manager;
                try
                {
                    (handle, manager) = await GetManagerHandleAsync(
                        context,
                        ExpandedNodeId.ToNodeId(nextTarget, Server.NamespaceUris),
                        cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    m_logger.BrowseReferenceTargetFailed(exception, nextTarget);
                    continue;
                }
                if (handle == null || manager == null)
                {
                    continue;
                }

                // the references of an intermediate node may only be followed when
                // the user is allowed to browse it (Part 3 8.55).
                ServiceResult browseResult = await ValidatePermissionsAsync(
                        context,
                        manager,
                        handle,
                        PermissionType.Browse,
                        null,
                        true,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (ServiceResult.IsBad(browseResult))
                {
                    continue;
                }

                walk.StepIndex = nextIndex;
                walk.Step.Begin(manager, handle, walk.Elements[nextIndex]);
                return;
            }
        }

        /// <summary>
        /// Checks the targets the owner found for a step: the targets of the last element are
        /// results, those of the others are pending nodes of the path.
        /// </summary>
        private async ValueTask CompleteStepAsync(
            OperationContext context,
            BrowsePathWalk walk,
            CancellationToken cancellationToken)
        {
            BrowsePathStep step = walk.Step;
            RelativePathElement element = step.Element!;
            NodeId sourceId = step.Handle!.NodeId;
            step.End();

            if (step.Failure is ServiceResultException failure)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (walk.StepIndex == 0)
                {
                    walk.Fail(new ServiceResult(failure));
                    return;
                }
                m_logger.BrowseReferenceTargetFailed(failure, sourceId);
                return;
            }
            if (step.Failure is OperationCanceledException canceled)
            {
                walk.Fail(ServiceResult.Create(
                    canceled, StatusCodes.BadUnexpectedError, "Unexpected error translating browse path."));
                return;
            }
            if (step.Failure != null)
            {
                m_logger.UnexpectedErrorTranslatingBrowsePath(step.Failure);
                return;
            }

            // the expansion is charged like every target it produced.
            if (!step.Charge())
            {
                walk.Fail(StatusCodes.BadQueryTooComplex);
                return;
            }

            foreach (NodeId externalTarget in step.UnresolvedTargets)
            {
                var description = new ReferenceDescription();
                await UpdateReferenceDescriptionAsync(
                        context, externalTarget, NodeClass.Unspecified, BrowseResultMask.BrowseName,
                        description, cancellationToken)
                    .ConfigureAwait(false);
                if (description.BrowseName == element.TargetName)
                {
                    step.AddTarget(externalTarget);
                }
            }
            if (step.IsTooComplex)
            {
                walk.Fail(StatusCodes.BadQueryTooComplex);
                return;
            }

            List<ExpandedNodeId> targetIds = step.Targets;
            if (targetIds.Count > 1)
            {
                walk.TrackVisited();
            }

            if (walk.StepIndex != walk.Elements.Count - 1)
            {
                walk.Push(targetIds);
                return;
            }

            foreach (ExpandedNodeId targetId in targetIds)
            {
                // the same target reached on another branch is returned once.
                if (walk.TryVisit(targetId, walk.StepIndex + 1) &&
                    await CanBrowseTargetAsync(context, targetId, cancellationToken).ConfigureAwait(false))
                {
                    walk.Targets.Add(new BrowsePathTarget
                    {
                        TargetId = targetId,
                        RemainingPathIndex = uint.MaxValue
                    });
                }
            }
        }

        /// <summary>
        /// Checks whether the user can browse a target of a browse path. A target no node
        /// manager knows is returned as it is.
        /// </summary>
        private async ValueTask<bool> CanBrowseTargetAsync(
            OperationContext context,
            ExpandedNodeId targetId,
            CancellationToken cancellationToken)
        {
            try
            {
                (NodeHandle? targetHandle, IAsyncNodeManager? targetNodeManager) = await GetManagerHandleAsync(
                        context,
                        ExpandedNodeId.ToNodeId(targetId, Server.NamespaceUris),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (targetHandle == null || targetNodeManager == null)
                {
                    return true;
                }

                // role permissions and access restrictions (Part 3 8.56). The
                // metadata is always read, so a target whose metadata cannot be
                // resolved is dropped even for requests without a session.
                (ServiceResult serviceResult, NodeMetadata? targetMetadata) =
                    await ValidatePermissionsAndGetMetadataAsync(
                        context,
                        targetNodeManager,
                        targetHandle,
                        PermissionType.Browse,
                        null,
                        true,
                        metadataRequired: true,
                        cancellationToken)
                    .ConfigureAwait(false);
                return !ServiceResult.IsBad(serviceResult) && targetMetadata != null;
            }
            catch (ServiceResultException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                m_logger.BrowseReferenceTargetFailed(exception, targetId);
                return false;
            }
        }

        /// <summary>
        /// Fails one path with the exception of its walk, or the request when it has ended.
        /// </summary>
        private static void FailWalk(
            OperationContext context,
            BrowsePathWalk walk,
            Exception exception,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // a walk stopped by the timeout or a cancellation ends the request.
            ThrowIfRequestEnded(context);
            walk.Fail(ServiceResult.Create(
                exception, StatusCodes.BadUnexpectedError, "Unexpected error translating browse path."));
        }

        /// <summary>
        /// Creates the results and the diagnostics in request order.
        /// </summary>
        private (ArrayOf<BrowsePathResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos) CompleteWalks(
            OperationContext context,
            BrowsePathWalk[] walks)
        {
            var results = new BrowsePathResult[walks.Length];
            DiagnosticInfo[]? diagnosticInfos = null;
            for (int ii = 0; ii < walks.Length; ii++)
            {
                BrowsePathWalk walk = walks[ii];
                ServiceResult error = walk.Error;
                var result = results[ii] = new BrowsePathResult();
                if (ServiceResult.IsGood(error))
                {
                    result.Targets = walk.Targets;
                    if (walk.Targets.Count == 0)
                    {
                        error = StatusCodes.BadNoMatch;
                    }
                }
                result.StatusCode = error.StatusCode;

                if (error.Code != StatusCodes.Good &&
                    (context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                {
                    (diagnosticInfos ??= new DiagnosticInfo[walks.Length])[ii] =
                        ServerUtils.CreateDiagnosticInfo(Server, context, error, m_logger)!;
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

        /// <summary>
        /// Follows one browse path depth first without growing the execution stack.
        /// </summary>
        /// <remarks>
        /// Each (node, path index) state is expanded at most once, and each target is
        /// returned once, so the work is bounded by the nodes reached times the path
        /// elements instead of by the product of the fan-outs along the path. As long as
        /// every step yields at most one target the walk is a chain whose states all have
        /// a different index, so the visited set is only created once a step branches.
        /// </remarks>
        private sealed class BrowsePathWalk
        {
            public BrowsePathWalk(int index, TranslateBrowsePathBudget budget)
            {
                Step = new BrowsePathStep(index, MaxTranslateBrowsePathWork, budget);
            }

            /// <summary>
            /// The step to dispatch.
            /// </summary>
            public BrowsePathStep Step { get; }

            /// <summary>
            /// The index of the element the step follows.
            /// </summary>
            public int StepIndex { get; set; }

            /// <summary>
            /// The elements of the path.
            /// </summary>
            public ArrayOf<RelativePathElement> Elements { get; set; }

            /// <summary>
            /// The targets of the path.
            /// </summary>
            public List<BrowsePathTarget> Targets { get; } = [];

            /// <summary>
            /// The result of the path.
            /// </summary>
            public ServiceResult Error { get; private set; } = ServiceResult.Good;

            /// <summary>
            /// Whether the path has no further steps.
            /// </summary>
            public bool IsCompleted { get; private set; }

            public void Complete()
            {
                IsCompleted = true;
            }

            public void Fail(ServiceResult error)
            {
                Error = error;
                IsCompleted = true;
            }

            /// <summary>
            /// Starts to track the states of the walk, because it branches.
            /// </summary>
            public void TrackVisited()
            {
                m_visited ??= [];
            }

            /// <summary>
            /// Records a state of the walk.
            /// </summary>
            /// <returns><c>false</c> when the walk had the state before.</returns>
            public bool TryVisit(ExpandedNodeId target, int index)
            {
                return m_visited == null || m_visited.Add((target, index));
            }

            /// <summary>
            /// Adds the targets of the step to the pending nodes.
            /// </summary>
            public void Push(List<ExpandedNodeId> targetIds)
            {
                // Reverse pushes preserve the recursive walk's target ordering,
                // including partial paths that lead to another server. Branches that
                // converge expand their shared state once, from the first push.
                int next = StepIndex + 1;
                for (int ii = targetIds.Count - 1; ii >= 0; ii--)
                {
                    if (TryVisit(targetIds[ii], next))
                    {
                        (m_pending ??= new Stack<(ExpandedNodeId Target, int Index)>()).Push((targetIds[ii], next));
                    }
                }
            }

            /// <summary>
            /// Takes the next pending node.
            /// </summary>
            public bool TryPop(out ExpandedNodeId target, out int index)
            {
                if (m_pending is { Count: > 0 })
                {
                    (target, index) = m_pending.Pop();
                    return true;
                }
                target = default;
                index = 0;
                return false;
            }

            private Stack<(ExpandedNodeId Target, int Index)>? m_pending;
            private HashSet<(ExpandedNodeId Target, int Index)>? m_visited;
        }
    }
}
