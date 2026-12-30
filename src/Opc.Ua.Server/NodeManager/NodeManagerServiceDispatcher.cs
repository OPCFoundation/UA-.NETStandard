// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NotificationDispatchLease = Opc.Ua.Server.NodeManagerEventSources.NotificationDispatchLease;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Routes OPC UA session service calls (Browse, TranslateBrowsePaths, Read, Write,
    /// Call, history access, and monitored item operations) to the NodeManagers that own
    /// the requested Nodes, together with the per request validation that dispatch needs.
    /// <para>
    /// Boundary contract: this class depends on the read-only routing snapshot
    /// (<see cref="NodeManagerRoutingTable"/> reads), the server context, and the narrow
    /// <see cref="IEventGenerationSource"/> for notification-dispatch leases and retiring
    /// event generations. It holds no reference to the master node manager, so it cannot
    /// acquire lifecycle semaphores, mutate routing state, or use
    /// <see cref="IDynamicNodeManagerHost"/>. A custom handle lookup reaches it only through
    /// the explicit <see cref="INodeManagerHandleLookup"/> hook.
    /// </para>
    /// </summary>
    internal sealed partial class NodeManagerServiceDispatcher
    {
        private const int MaxRelativePathElements = 4096;

        /// <summary>
        /// The largest request whose permission attribute cache uses the default NodeId
        /// comparer. With every key in one bucket chain, filling it costs at most about
        /// 32k hash comparisons, which is negligible; larger requests use
        /// <see cref="RandomizedNodeIdComparer"/>.
        /// </summary>
        internal const int MaxValidationCacheDefaultComparerCount = 256;

        /// <summary>
        /// The work one browse path may cost: node expansions, the targets they yield and the
        /// references a node manager charges because it looks them up in a backend.
        /// </summary>
        internal const int MaxTranslateBrowsePathWork = 100_000;

        /// <summary>
        /// The work one TranslateBrowsePathsToNodeIds request may cost over all of its paths.
        /// </summary>
        internal const int MaxTranslateBrowsePathsRequestWork = 1_000_000;

        /// <summary>
        /// Initializes the dispatcher over a routing table.
        /// </summary>
        /// <param name="eventSources">The event-generation state dispatch may use.</param>
        /// <param name="nodeManagers">The routing table to dispatch through.</param>
        /// <param name="server">The hosting server.</param>
        /// <param name="configuration">The server configuration.</param>
        /// <param name="maxContinuationPointsPerBrowse">The maximum number of continuation points per Browse
        /// request; 0 means no limit.</param>
        /// <param name="logger">The logger.</param>
        public NodeManagerServiceDispatcher(
            IEventGenerationSource eventSources,
            NodeManagerRoutingTable nodeManagers,
            IServerInternal server,
            ServerConfiguration configuration,
            uint maxContinuationPointsPerBrowse,
            ILogger logger)
        {
            m_eventSources = eventSources ?? throw new ArgumentNullException(nameof(eventSources));
            m_nodeManagers = nodeManagers ?? throw new ArgumentNullException(nameof(nodeManagers));
            Server = server ?? throw new ArgumentNullException(nameof(server));
            m_configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            m_maxContinuationPointsPerBrowse = maxContinuationPointsPerBrowse;
            m_logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>
        /// Gets the custom handle lookup installed with <see cref="SetHandleLookup"/>, or <c>null</c>
        /// when handles resolve through the routing table only.
        /// </summary>
        internal INodeManagerHandleLookup? HandleLookup => Volatile.Read(ref m_handleLookup);

        /// <summary>
        /// Installs or removes the custom handle lookup that service dispatch consults before the
        /// routing table.
        /// </summary>
        /// <param name="lookup">The lookup, or <c>null</c> to resolve through the routing table only.</param>
        internal void SetHandleLookup(INodeManagerHandleLookup? lookup)
        {
            Volatile.Write(ref m_handleLookup, lookup);
        }

        /// <summary>
        /// The server the dispatched node managers belong to.
        /// </summary>
        private IServerInternal Server { get; }

        /// <summary>
        /// Selects the operation's view without consulting execution-context metadata images.
        /// </summary>
        /// <param name="context">The operation selecting routes.</param>
        /// <returns>The explicit view, or live routing for internal work without a service scope.</returns>
        private NodeManagerRoutingTable.RoutingSnapshot GetRouting(OperationContext context)
        {
            return context.Execution.RoutingSnapshot ?? m_nodeManagers.Revision;
        }

        /// <summary>
        /// Whether another node manager replaces a node in the operation's view.
        /// </summary>
        internal bool IsOverridden(OperationContext context, NodeId nodeId)
        {
            return GetRouting(context).NodeOverrides.ContainsKey(nodeId);
        }

        /// <summary>
        /// Applies readiness admission to the generation selected by this dispatch.
        /// </summary>
        internal static bool CanDispatchTo(
            NodeManagerRoutingTable.RoutingSnapshot snapshot,
            IAsyncNodeManager nodeManager,
            NodeManagerReadinessScope? readiness)
        {
            return snapshot.FindPendingReadiness(nodeManager) is not { } generation ||
                readiness?.Includes(generation) == true;
        }

        /// <summary>
        /// Borrows the operation's view until service return, retaining explicit context-owned pins.
        /// </summary>
        /// <param name="context">The operation receiving the view.</param>
        /// <returns>The scope releasing borrowed service ownership.</returns>
        internal RequestExecutionState.RoutingScope CaptureRouting(OperationContext context)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            return context.Execution.CaptureRouting(context, m_nodeManagers);
        }

        /// <summary>
        /// Resolves a handle through the explicit operation view.
        /// </summary>
        /// <param name="context">The operation selecting routes.</param>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        internal ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> GetManagerHandleAsync(
            OperationContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
            INodeManagerHandleLookup? lookup = HandleLookup;
            return lookup is null || snapshot.NodeOverrides.ContainsKey(nodeId)
                ? ResolveManagerHandleAsync(nodeId, snapshot, context.Execution.Readiness, cancellationToken)
                : GetCustomManagerHandleAsync(lookup, context, nodeId, snapshot, context.Execution.Readiness, cancellationToken);
        }

        /// <summary>
        /// Resolves a handle on live routing, through the custom lookup when one is installed.
        /// </summary>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        internal ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> GetLiveManagerHandleAsync(
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            return HandleLookup is { } lookup
                ? lookup.GetManagerHandleAsync(null, nodeId, cancellationToken)
                : ResolveManagerHandleAsync(nodeId, null, null, cancellationToken);
        }

        /// <summary>
        /// Honors a custom handle lookup without crossing managed routing revisions.
        /// </summary>
        /// <remarks>
        /// The lookup receives the operation context, so a lookup that falls back to the default resolution
        /// resolves through the operation's routing image and readiness.
        /// </remarks>
        /// <param name="lookup">The custom handle lookup.</param>
        /// <param name="context">The operation selecting routes.</param>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="snapshot">The view selecting eligible owners.</param>
        /// <param name="readiness">The operation's initializer, if any.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        private async ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> GetCustomManagerHandleAsync(
            INodeManagerHandleLookup lookup,
            OperationContext context,
            NodeId nodeId,
            NodeManagerRoutingTable.RoutingSnapshot snapshot,
            NodeManagerReadinessScope? readiness,
            CancellationToken cancellationToken)
        {
            (NodeHandle? handle, IAsyncNodeManager? nodeManager) result =
                await lookup.GetManagerHandleAsync(context, nodeId, cancellationToken).ConfigureAwait(false);
            if (result.nodeManager is null)
            {
                return result;
            }
            foreach (IAsyncNodeManager manager in snapshot.VisibleNodeManagers)
            {
                if (ReferenceEquals(manager, result.nodeManager))
                {
                    return CanDispatchTo(snapshot, manager, readiness) ? result : (null, null);
                }
            }
            foreach (IAsyncNodeManager manager in m_nodeManagers.Revision.VisibleNodeManagers)
            {
                if (ReferenceEquals(manager, result.nodeManager))
                {
                    return await ResolveManagerHandleAsync(nodeId, snapshot, readiness, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            // External proxy owners are controlled by the override, not the managed routing lifetime.
            return result;
        }

        /// <summary>
        /// Resolves a node's handle and owning asynchronous node manager through the namespace routing table,
        /// without consulting a derived master's lookup override.
        /// </summary>
        /// <param name="context">
        /// The operation whose routing image and readiness select the owners, or null for live routing.
        /// </param>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        internal ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> ResolveManagerHandleCoreAsync(
            OperationContext? context,
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return context is null
                ? ResolveManagerHandleAsync(nodeId, null, null, cancellationToken)
                : ResolveManagerHandleAsync(nodeId, GetRouting(context), context.Execution.Readiness, cancellationToken);
        }

        /// <summary>
        /// Resolves a node through explicitly selected namespace routes, or live routes when no view is supplied.
        /// </summary>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="snapshot">The explicit routing view, or null for live routing.</param>
        /// <param name="readiness">The operation's initializer, if any.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        private ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> ResolveManagerHandleAsync(
            NodeId nodeId,
            NodeManagerRoutingTable.RoutingSnapshot? snapshot,
            NodeManagerReadinessScope? readiness,
            CancellationToken cancellationToken)
        {
            ValueTask<(NodeHandle? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> pending =
                ResolveNodeOrHandleAsync(nodeId, snapshot, readiness, findNode: false, cancellationToken);
            if (pending.IsCompletedSuccessfully)
            {
                (NodeHandle? handle, IAsyncNodeManager? nodeManager, _) = pending.Result;
                return new ValueTask<(NodeHandle?, IAsyncNodeManager?)>((handle, nodeManager));
            }
            return AwaitHandleAsync(pending);

            static async ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> AwaitHandleAsync(
                ValueTask<(NodeHandle? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> pending)
            {
                (NodeHandle? handle, IAsyncNodeManager? nodeManager, _) = await pending.ConfigureAwait(false);
                return (handle, nodeManager);
            }
        }

        /// <summary>
        /// Resolves a node like <see cref="ResolveManagerHandleAsync"/>; with
        /// <paramref name="findNode"/>, an <see cref="AsyncCustomNodeManager"/> with the default
        /// handle lookup returns its in-memory node instead of a new handle (see
        /// <see cref="AsyncCustomNodeManager.FindNodeWithDefaultLookup"/>).
        /// </summary>
        private async ValueTask<(NodeHandle? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> ResolveNodeOrHandleAsync(
            NodeId nodeId,
            NodeManagerRoutingTable.RoutingSnapshot? snapshot,
            NodeManagerReadinessScope? readiness,
            bool findNode,
            CancellationToken cancellationToken)
        {
            NodeHandle? handle;
            NodeState? node;

            // null node ids have no manager.
            if (nodeId.IsNull)
            {
                return (null, null, null);
            }

            // use the namespace index to select the node manager.
            int index = nodeId.NamespaceIndex;
            snapshot ??= m_nodeManagers.Revision;
            var routing = m_nodeManagers.GetDispatchView(snapshot);
            if (snapshot.NodeOverrides.TryGetValue(nodeId, out IAsyncNodeManager? overrideManager))
            {
                if (!CanDispatchTo(snapshot, overrideManager, readiness))
                {
                    return (null, null, null);
                }
                handle = await overrideManager.GetManagerHandleAsync(nodeId, cancellationToken)
                    .ConfigureAwait(false);
                return handle is null ? (null, null, null) : (handle, overrideManager, null);
            }

            // a namespace no node manager registered for has no owner.
            if (!routing.NamespaceManagers.TryGetValue(index, out IReadOnlyList<IAsyncNodeManager>? nodeManagers))
            {
                return (null, null, null);
            }

            // index the list: an enumerator through the interface is allocated per node.
            for (int ii = 0; ii < nodeManagers!.Count; ii++)
            {
                IAsyncNodeManager asyncNodeManager = nodeManagers[ii];
                if (!CanDispatchTo(snapshot, asyncNodeManager, readiness))
                {
                    continue;
                }
                if ((node = FindNode(asyncNodeManager, nodeId, findNode)) != null)
                {
                    return (null, asyncNodeManager, node);
                }
                handle = await asyncNodeManager.GetManagerHandleAsync(nodeId, cancellationToken)
                    .ConfigureAwait(false);

                if (handle != null)
                {
                    return (handle, asyncNodeManager, null);
                }
            }

            // node not recognized.
            return (null, null, null);

            static NodeState? FindNode(IAsyncNodeManager nodeManager, NodeId nodeId, bool findNode)
            {
                return findNode && nodeManager is AsyncCustomNodeManager custom
                    ? custom.FindNodeWithDefaultLookup(nodeId)
                    : null;
            }
        }

        /// <summary>
        /// Translates browse paths to target node identifiers and collects per-path results and diagnostics.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal async ValueTask<(ArrayOf<BrowsePathResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            TranslateBrowsePathsToNodeIdsAsync(
            OperationContext context,
            ArrayOf<BrowsePath> browsePaths,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
            bool diagnosticsExist = false;
            var results = new List<BrowsePathResult>(browsePaths.Count);
            var diagnosticInfos = new List<DiagnosticInfo>(browsePaths.Count);
            var budget = new TranslateBrowsePathBudget(
                MaxTranslateBrowsePathsRequestWork, MaxTranslateBrowsePathWork);

            for (int ii = 0; ii < browsePaths.Count; ii++)
            {
                // check if request has timed out or been cancelled.
                if (StatusCode.IsBad(context.OperationStatus))
                {
                    throw new ServiceResultException(context.OperationStatus);
                }

                BrowsePath browsePath = browsePaths[ii];

                var result = new BrowsePathResult { StatusCode = StatusCodes.Good };
                results.Add(result);

                ServiceResult error;

                // need to trap unexpected exceptions to handle bugs in the node managers.
                try
                {
                    error = await TranslateBrowsePathAsync(context, browsePath, result, budget, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadContinuationPointInvalid)
                {
                    error = e.StatusCode;
                    result.Targets = [];
                }
                catch (Exception e)
                {
                    error = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Unexpected error translating browse path.");
                }

                // a walk stopped by the timeout or a cancellation ends the request.
                if (StatusCode.IsBad(context.OperationStatus))
                {
                    throw new ServiceResultException(context.OperationStatus);
                }

                if (ServiceResult.IsGood(error))
                {
                    // check for no match.
                    if (result.Targets.Count == 0)
                    {
                        error = StatusCodes.BadNoMatch;
                    }
                    // put a placeholder for diagnostics.
                    else if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfos.Add(null!);
                    }
                }

                // check for error.
                if (error != null && error.Code != StatusCodes.Good)
                {
                    result.StatusCode = error.StatusCode;

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                            Server,
                            context,
                            error,
                            m_logger);
                        diagnosticInfos.Add(diagnosticInfo!);
                        diagnosticsExist = true;
                    }
                }
            }

            // clear the diagnostics array if no diagnostics requested or no errors occurred.
            UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);

            return (results, diagnosticInfos);
        }

        /// <summary>
        /// Clears the diagnostics result when no reportable operation diagnostics remain.
        /// </summary>
        /// <param name="context">The receiving operation's string table.</param>
        /// <param name="diagnosticsExist">Whether a requested diagnostic was generated.</param>
        /// <param name="diagnosticInfos">The ordered operation diagnostics retained in the response.</param>
        internal void UpdateDiagnostics(
            OperationContext context,
            bool diagnosticsExist,
            ref List<DiagnosticInfo> diagnosticInfos)
        {
            if (!HasReportableDiagnostics(context, diagnosticsExist, diagnosticInfos))
            {
                diagnosticInfos = null!;
            }
        }

        /// <summary>
        /// Clears the diagnostics result when no reportable operation diagnostics remain.
        /// </summary>
        /// <param name="context">The receiving operation's string table.</param>
        /// <param name="diagnosticsExist">Whether a requested diagnostic was generated.</param>
        /// <param name="diagnosticInfos">The ordered operation diagnostics retained in the response,
        /// <c>null</c> if no diagnostic was generated.</param>
        private static void UpdateDiagnostics(
            OperationContext context,
            bool diagnosticsExist,
            ref DiagnosticInfo[]? diagnosticInfos)
        {
            if (diagnosticInfos == null ||
                !HasReportableDiagnostics(context, diagnosticsExist, diagnosticInfos))
            {
                diagnosticInfos = null;
            }
        }

        private static bool HasReportableDiagnostics(
            OperationContext context,
            bool diagnosticsExist,
            IList<DiagnosticInfo> diagnosticInfos)
        {
            if (diagnosticsExist && context.StringTable.Count == 0)
            {
                diagnosticsExist = false;

                for (int ii = 0; !diagnosticsExist && ii < diagnosticInfos.Count; ii++)
                {
                    DiagnosticInfo? diagnosticInfo = diagnosticInfos[ii];

                    int depth = 0;
                    while (diagnosticInfo != null && depth++ < DiagnosticInfo.MaxInnerDepth)
                    {
                        if (!string.IsNullOrEmpty(diagnosticInfo.AdditionalInfo) ||
                            !diagnosticInfo.InnerStatusCode.Equals(StatusCodes.Good, StatusCodeComparison.AllBits))
                        {
                            diagnosticsExist = true;
                            break;
                        }

                        diagnosticInfo = diagnosticInfo.InnerDiagnosticInfo;
                    }
                }
            }

            return diagnosticsExist;
        }

        /// <summary>
        /// Validates and follows a single browse path, adding matching targets to its result.
        /// </summary>
        internal ValueTask<ServiceResult> TranslateBrowsePathAsync(
            OperationContext context,
            BrowsePath browsePath,
            BrowsePathResult result,
            CancellationToken cancellationToken)
        {
            return TranslateBrowsePathAsync(
                context,
                browsePath,
                result,
                new TranslateBrowsePathBudget(MaxTranslateBrowsePathWork, MaxTranslateBrowsePathWork),
                cancellationToken);
        }

        /// <summary>
        /// Validates and follows a single browse path, adding matching targets to its result
        /// and charging the work to the budget of its request.
        /// </summary>
        private async ValueTask<ServiceResult> TranslateBrowsePathAsync(
            OperationContext context,
            BrowsePath browsePath,
            BrowsePathResult result,
            TranslateBrowsePathBudget budget,
            CancellationToken cancellationToken)
        {
            Debug.Assert(browsePath != null);
            Debug.Assert(result != null);

            if (!budget.TryStartPath())
            {
                return StatusCodes.BadQueryTooComplex;
            }

            // the caller can go on with the context.
            TranslateBrowsePathBudget? previous = context.Execution.TranslateBudget;
            context.Execution.TranslateBudget = budget;
            try
            {
                return await ValidateAndTranslateBrowsePathAsync(
                    context, browsePath!, result!, budget, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                context.Execution.TranslateBudget = previous;
            }
        }

        private async ValueTask<ServiceResult> ValidateAndTranslateBrowsePathAsync(
            OperationContext context,
            BrowsePath browsePath,
            BrowsePathResult result,
            TranslateBrowsePathBudget budget,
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
                return StatusCodes.BadNodeIdUnknown;
            }

            // check the relative path.
            RelativePath relativePath = browsePath.RelativePath;

            if (relativePath.Elements.IsEmpty)
            {
                return StatusCodes.BadNothingToDo;
            }

            if (relativePath.Elements.Count > MaxRelativePathElements)
            {
                return StatusCodes.BadQueryTooComplex;
            }

            for (int ii = 0; ii < relativePath.Elements.Count; ii++)
            {
                RelativePathElement element = relativePath.Elements[ii];

                if (element == null || relativePath.Elements[ii].TargetName.IsNull)
                {
                    return StatusCodes.BadBrowseNameInvalid;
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
            if (ServiceResult.IsGood(serviceResult))
            {
                List<BrowsePathTarget> targets = [];
                // translate path only if validation is passing
                StatusCode walkResult = await TranslateBrowsePathAsync(
                    context,
                    nodeManager,
                    sourceHandle,
                    relativePath,
                    targets,
                    0,
                    budget,
                    cancellationToken)
                .ConfigureAwait(false);
                if (StatusCode.IsBad(walkResult))
                {
                    return walkResult;
                }
                result.Targets = targets;
            }

            return serviceResult;
        }

        /// <summary>
        /// Processes the relative path depth first without growing the execution stack.
        /// </summary>
        /// <remarks>
        /// Each (node, path index) state is expanded at most once, and each target is
        /// returned once, so the work is bounded by the nodes reached times the path
        /// elements instead of by the product of the fan-outs along the path. As long as
        /// every step yields at most one target the walk is a chain whose states all have
        /// a different index, so the visited set is only created once a step branches.
        /// The work is charged to <paramref name="budget"/> and capped per path.
        /// </remarks>
        /// <returns><see cref="StatusCodes.Good"/>, <see cref="StatusCodes.BadQueryTooComplex"/>
        /// when the walk exceeds its work budget, or the bad operation status of the request
        /// when it timed out or was cancelled.</returns>
        /// <exception cref="ServiceResultException"></exception>
        private async ValueTask<StatusCode> TranslateBrowsePathAsync(
            OperationContext context,
            IAsyncNodeManager? nodeManager,
            NodeHandle? sourceHandle,
            RelativePath relativePath,
            List<BrowsePathTarget> targets,
            int index,
            TranslateBrowsePathBudget budget,
            CancellationToken cancellationToken)
        {
            Debug.Assert(nodeManager != null);
            Debug.Assert(sourceHandle != null);
            Debug.Assert(relativePath != null);
            Debug.Assert(targets != null);

            int lastIndex = relativePath.Elements.Count - 1;
            HashSet<(ExpandedNodeId Target, int Index)>? visited = null;
            var pending = new Stack<(IAsyncNodeManager? Manager, NodeHandle? Handle, ExpandedNodeId Target, int Index)>();
            pending.Push((nodeManager, sourceHandle, default, index));
            while (pending.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                StatusCode operationStatus = context.OperationStatus;
                if (StatusCode.IsBad(operationStatus))
                {
                    return operationStatus;
                }
                (IAsyncNodeManager? manager, NodeHandle? handle, ExpandedNodeId nextTarget, int nextIndex) = pending.Pop();
                if (nextTarget.IsAbsolute)
                {
                    targets.Add(new BrowsePathTarget
                    {
                        TargetId = nextTarget,
                        RemainingPathIndex = (uint)nextIndex
                    });
                    continue;
                }
                bool isIntermediateNode = handle == null;
                if (isIntermediateNode)
                {
                    try
                    {
                        (handle, manager) = await GetManagerHandleAsync(
                            context,
                            ExpandedNodeId.ToNodeId(nextTarget, Server.NamespaceUris), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (ServiceResultException exception) when (nextIndex != index)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        m_logger.BrowseReferenceTargetFailed(exception, nextTarget);
                        continue;
                    }
                }
                if (handle == null ||
                    manager == null ||
                    nextIndex < 0 ||
                    nextIndex >= relativePath.Elements.Count)
                {
                    continue;
                }

                // the references of an intermediate node may only be followed when
                // the user is allowed to browse it (Part 3 8.55); the starting node
                // was validated by the caller.
                if (isIntermediateNode)
                {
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
                }

                RelativePathElement element = relativePath.Elements[nextIndex];
                if (!element.IncludeSubtypes && element.ReferenceTypeId.IsNull)
                {
                    continue;
                }
                if (element.TargetName.IsNull)
                {
                    throw new ServiceResultException(StatusCodes.BadBrowseNameInvalid);
                }

                var targetIds = new List<ExpandedNodeId>();
                var externalTargetIds = new List<NodeId>();
                try
                {
                    await manager.TranslateBrowsePathAsync(
                        context, handle, element, targetIds, externalTargetIds, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException) when (budget.IsExceeded)
                {
                    return StatusCodes.BadQueryTooComplex;
                }
                catch (ServiceResultException exception) when (nextIndex != index)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    m_logger.BrowseReferenceTargetFailed(exception, nextTarget);
                    continue;
                }
                catch (ServiceResultException)
                {
                    throw;
                }
                catch (Exception e) when (
                    e is not OperationCanceledException and not OutOfMemoryException and
                        not StackOverflowException and not AccessViolationException)
                {
                    m_logger.UnexpectedErrorTranslatingBrowsePath(e);
                    continue;
                }

                // charge the expansion and every target it produced, before the targets are looked up.
                if (!budget.TryCharge(1 + targetIds.Count + externalTargetIds.Count))
                {
                    return StatusCodes.BadQueryTooComplex;
                }
                HashSet<ExpandedNodeId>? found = null;
                foreach (NodeId externalTarget in externalTargetIds)
                {
                    var description = new ReferenceDescription();
                    await UpdateReferenceDescriptionAsync(
                            context, externalTarget, NodeClass.Unspecified, BrowseResultMask.BrowseName,
                            description, cancellationToken)
                        .ConfigureAwait(false);
                    if (description.BrowseName == element.TargetName &&
                        (found ??= new HashSet<ExpandedNodeId>(targetIds)).Add(externalTarget))
                    {
                        targetIds.Add(externalTarget);
                        if (!budget.TryCharge(1))
                        {
                            return StatusCodes.BadQueryTooComplex;
                        }
                    }
                }

                if (visited == null && targetIds.Count > 1)
                {
                    visited = [];
                }

                if (nextIndex != lastIndex)
                {
                    // Reverse pushes preserve the recursive walk's target ordering,
                    // including partial paths that lead to another server. Branches that
                    // converge expand their shared state once, from the first push.
                    if (visited == null)
                    {
                        for (int ii = targetIds.Count - 1; ii >= 0; ii--)
                        {
                            pending.Push((null, null, targetIds[ii], nextIndex + 1));
                        }
                        continue;
                    }
                    for (int ii = targetIds.Count - 1; ii >= 0; ii--)
                    {
                        if (visited.Add((targetIds[ii], nextIndex + 1)))
                        {
                            pending.Push((null, null, targetIds[ii], nextIndex + 1));
                        }
                    }
                    continue;
                }
                foreach (ExpandedNodeId targetId in targetIds)
                {
                    // the same target reached on another branch is returned once.
                    if (visited != null && !visited.Add((targetId, lastIndex + 1)))
                    {
                        continue;
                    }
                    try
                    {
                        (NodeHandle? targetHandle, IAsyncNodeManager? targetNodeManager) = await GetManagerHandleAsync(
                                context,
                                ExpandedNodeId.ToNodeId(targetId, Server.NamespaceUris),
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (targetHandle != null && targetNodeManager != null)
                        {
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
                            if (ServiceResult.IsBad(serviceResult) || targetMetadata == null)
                            {
                                continue;
                            }
                        }
                    }
                    catch (ServiceResultException exception)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        m_logger.BrowseReferenceTargetFailed(exception, targetId);
                        continue;
                    }
                    targets.Add(new BrowsePathTarget
                    {
                        TargetId = targetId,
                        RemainingPathIndex = uint.MaxValue
                    });
                }
            }

            return StatusCodes.Good;
        }

        /// <summary>
        /// Browses the requested nodes, applying view validation and collecting results and continuation points.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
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

            bool diagnosticsExist = false;
            var results = new List<BrowseResult>(nodesToBrowse.Count);
            var diagnosticInfos = new List<DiagnosticInfo>(nodesToBrowse.Count);

            uint continuationPointsAssigned = 0;

            // the references kept for the response are charged against the response byte
            // budget of the service while they are fetched.
            bool hasResponseBudget = context.Execution.ResponseBytesRemaining >= 0;

            for (int ii = 0; ii < nodesToBrowse.Count; ii++)
            {
                // check if request has timed out or been cancelled.
                if (StatusCode.IsBad(context.OperationStatus))
                {
                    throw ReleaseContinuationPoints(
                        context,
                        results,
                        new ServiceResultException(context.OperationStatus));
                }

                BrowseDescription nodeToBrowse = nodesToBrowse[ii];

                // initialize result.
                var result = new BrowseResult
                {
                    StatusCode = StatusCodes.Good,
                    ContinuationPoint = default
                };
                results.Add(result);

                ServiceResult error;

                // need to trap unexpected exceptions to handle bugs in the node managers.
                try
                {
                    error = await BrowseAsync(
                        context,
                        view,
                        LimitReferencesPerNode(maxReferencesPerNode, context.Execution.ResponseBytesRemaining),
                        m_maxContinuationPointsPerBrowse == 0 ||
                        continuationPointsAssigned < m_maxContinuationPointsPerBrowse,
                        nodeToBrowse,
                        result,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    error = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        "Unexpected error browsing node.");
                }

                // check for continuation point.
                if (!result.ContinuationPoint.IsEmpty)
                {
                    continuationPointsAssigned++;
                }

                // a response that exceeds the message size limit cannot be sent.
                if (hasResponseBudget &&
                    !context.Execution.TryChargeResponse(ResponseSizeEstimator.Estimate(result.References)))
                {
                    throw ReleaseContinuationPoints(
                        context,
                        results,
                        new ServiceResultException(
                            StatusCodes.BadResponseTooLarge,
                            "The references of the Browse exceed the response size limit."));
                }

                // check for error.
                result.StatusCode = error.StatusCode;

                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                {
                    DiagnosticInfo? diagnosticInfo = null;

                    if (error != null && error.Code != StatusCodes.Good)
                    {
                        diagnosticInfo = ServerUtils.CreateDiagnosticInfo(Server, context, error, m_logger);
                        diagnosticsExist = true;
                    }

                    diagnosticInfos.Add(diagnosticInfo!);
                }
            }

            // clear the diagnostics array if no diagnostics requested or no errors occurred.
            UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);

            return (results, diagnosticInfos);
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
            long limit = Math.Min(uint.MaxValue, (remaining / ResponseSizeEstimator.MinReferenceDescriptionSize) + 1);
            return requested == 0 || requested > limit ? (uint)limit : requested;
        }

        /// <summary>
        /// Releases the continuation points assigned to the results of a Browse that fails.
        /// A point whose release fails does not stop the release of the others.
        /// </summary>
        /// <returns>The failure of the Browse, or an <see cref="AggregateException"/> of it
        /// and the release failures.</returns>
        private static Exception ReleaseContinuationPoints(
            OperationContext context,
            List<BrowseResult> results,
            ServiceResultException failure)
        {
            List<Exception>? cleanupFailures = null;
            foreach (BrowseResult current in results)
            {
                if (current == null || current.ContinuationPoint.IsEmpty)
                {
                    continue;
                }
                try
                {
                    context.Session?.ContinuationPoints.RestoreBrowse(current.ContinuationPoint)?.Dispose();
                }
                catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                {
                    (cleanupFailures ??= [failure]).Add(cleanupFailure);
                }
            }
            return cleanupFailures is null
                ? failure
                : new AggregateException("Browse and continuation cleanup failed.", cleanupFailures);
        }


        /// <summary>
        /// Prepares a cache per NodeManager and unique NodeId that holds the attributes needed to validate AccessRestrictions and RolePermissions.
        /// This cache is then used in subsequent calls to avoid triggering unnecessary, time-consuming callbacks.
        /// The current services that benefit from this are the Read, Write and Call services.
        /// </summary>
        /// <typeparam name="T">One of the types used in the service calls (ReadValueId, WriteValue, BrowseDescription, CallMethodRequest).</typeparam>
        /// <param name="nodesList">The collection of nodes on which the service operates upon</param>
        /// <param name="uniqueNodesServiceAttributes">The resulting cache that holds the attribute values needed by the validation process</param>
        /// <exception cref="ArgumentException"></exception>
        internal static void PrepareValidationCache<T>(
            ArrayOf<T> nodesList,
            out Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributes)
        {
            Type listType = typeof(T);

            if (listType != typeof(ReadValueId) &&
                listType != typeof(WriteValue) &&
                listType != typeof(BrowseDescription) &&
                listType != typeof(CallMethodRequest))
            {
                throw new ArgumentException(
                    "Provided List<T> nodesCollection is of wrong type, T should be type BrowseDescription, ReadValueId or CallMethodRequest",
                    nameof(nodesList));
            }

            // uniqueNodesServiceAttributes is the place where the attributes for each unique nodeId are kept on the services
            // the ids are chosen by the client, so a large cache must not bucket them on a
            // hash the client can target (hash flooding makes filling it quadratic). The
            // randomized comparer costs an interface call per lookup, so a small request,
            // whose worst case stays cheap, keeps the default comparer.
            uniqueNodesServiceAttributes = nodesList.Count > MaxValidationCacheDefaultComparerCount
                ? new Dictionary<NodeId, Variant[]>(nodesList.Count, RandomizedNodeIdComparer.Instance)
                : new Dictionary<NodeId, Variant[]>(nodesList.Count);
            for (int i = 0; i < nodesList.Count; i++)
            {
                NodeId nodeId = default;

                if (listType == typeof(ReadValueId))
                {
                    nodeId = nodesList[i] is ReadValueId readValueId ? readValueId.NodeId : default;
                }
                else if (listType == typeof(BrowseDescription))
                {
                    nodeId = (nodesList[i] as BrowseDescription)?.NodeId ?? default;
                }
                else if (listType == typeof(CallMethodRequest))
                {
                    nodeId = (nodesList[i] as CallMethodRequest)?.ObjectId ?? default;
                }

                if (!nodeId.IsNull)
                {
                    uniqueNodesServiceAttributes.TryAdd(nodeId, []);
                }
            }
        }

        /// <summary>
        /// Resumes or releases browse continuation points and returns per-point results and diagnostics.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        internal async ValueTask<(ArrayOf<BrowseResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            BrowseNextAsync(
                OperationContext context,
                bool releaseContinuationPoints,
                ArrayOf<ByteString> continuationPoints,
                CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);

            bool diagnosticsExist = false;
            var results = new List<BrowseResult>(continuationPoints.Count);
            var diagnosticInfos = new List<DiagnosticInfo>(continuationPoints.Count);

            uint continuationPointsAssigned = 0;
            bool hasResponseBudget = context.Execution.ResponseBytesRemaining >= 0;

            try
            {
                for (int ii = 0; ii < continuationPoints.Count; ii++)
                {
                    if (StatusCode.IsBad(context.OperationStatus))
                    {
                        throw new ServiceResultException(context.OperationStatus);
                    }

                    ContinuationPoint? cp = context.Session?.ContinuationPoints.RestoreBrowse(continuationPoints[ii]);
                    var result = new BrowseResult
                    {
                        StatusCode = StatusCodes.Good,
                        ContinuationPoint = default
                    };
                    results.Add(result);
                    ServiceResult error = ServiceResult.Good;
                    try
                    {
                        using GenerationGate.Lease? generationLease = TryEnterContinuation(cp);
                        if (!releaseContinuationPoints && (cp is null || generationLease is null))
                        {
                            error = StatusCodes.BadContinuationPointInvalid;
                        }
                        // A retired continuation can be released without calling its unavailable owner.
                        if (cp is not null && generationLease is not null)
                        {
                            error = await ValidatePermissionsAsync(
                                context, cp.Manager, cp.NodeToBrowse, PermissionType.Browse,
                                null, true, cancellationToken).ConfigureAwait(false);
                        }
                        // the ReferenceType can be deleted between the Browse and the BrowseNext.
                        if (ServiceResult.IsGood(error) && !releaseContinuationPoints && cp is not null)
                        {
                            error = await ValidateReferenceTypeAsync(
                                context, cp.ReferenceTypeId, cancellationToken).ConfigureAwait(false);
                        }

                        if (ServiceResult.IsGood(error) && !releaseContinuationPoints && cp is not null)
                        {
                            // the restored page keeps the limit of its Browse: an earlier page of
                            // this response can have used most of the budget.
                            cp.MaxResultsToReturn = LimitReferencesPerNode(
                                cp.MaxResultsToReturn, context.Execution.ResponseBytesRemaining);
                            ContinuationPoint fetching = cp;
                            cp = null;
                            try
                            {
                                var page = await FetchReferencesAsync(
                                    context,
                                    m_maxContinuationPointsPerBrowse == 0 ||
                                    continuationPointsAssigned < m_maxContinuationPointsPerBrowse,
                                    fetching,
                                    result.References,
                                    cancellationToken).ConfigureAwait(false);
                                error = page.serviceResult;
                                cp = page.cp;
                                result.References = page.references;
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception e)
                            {
                                error = ServiceResult.Create(
                                    e, StatusCodes.BadUnexpectedError, "Unexpected error browsing node.");
                            }
                            if (cp is not null && ServiceResult.IsGood(error))
                            {
                                result.ContinuationPoint = cp.Id.ToByteArray().ToByteString();
                                continuationPointsAssigned++;
                                cp = null;
                            }
                        }
                    }
                    finally
                    {
                        cp?.Dispose();
                    }

                    // a response that exceeds the message size limit cannot be sent.
                    if (hasResponseBudget &&
                        !context.Execution.TryChargeResponse(ResponseSizeEstimator.Estimate(result.References)))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadResponseTooLarge,
                            "The references of the BrowseNext exceed the response size limit.");
                    }
                    result.StatusCode = error.StatusCode;
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        DiagnosticInfo? diagnosticInfo = null;
                        if (error.Code != StatusCodes.Good)
                        {
                            diagnosticInfo = ServerUtils.CreateDiagnosticInfo(Server, context, error, m_logger);
                            diagnosticsExist = true;
                        }
                        diagnosticInfos.Add(diagnosticInfo!);
                    }
                }
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                List<Exception>? cleanupFailures = null;
                foreach (BrowseResult result in results)
                {
                    if (result.ContinuationPoint.IsEmpty)
                    {
                        continue;
                    }
                    try
                    {
                        context.Session?.ContinuationPoints.RestoreBrowse(result.ContinuationPoint)?.Dispose();
                    }
                    catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                    {
                        (cleanupFailures ??= [failure]).Add(cleanupFailure);
                    }
                }
                if (cleanupFailures is not null)
                {
                    throw new AggregateException("BrowseNext and continuation cleanup failed.", cleanupFailures);
                }
                throw;
            }
            UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);
            return (results, diagnosticInfos);
        }

        /// <summary>
        /// Validates that a Browse can use the ReferenceType: it exists in the address space, or it
        /// is null or the base type to browse all References.
        /// </summary>
        private ValueTask<ServiceResult> ValidateReferenceTypeAsync(
            OperationContext? context, NodeId referenceTypeId, CancellationToken cancellationToken)
        {
            if (referenceTypeId.IsNull || referenceTypeId == ReferenceTypeIds.References)
            {
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            }
            if (!Server.TypeTree.IsKnown(referenceTypeId))
            {
                return ValidateProviderReferenceTypeAsync(context, referenceTypeId, cancellationToken);
            }
            return new ValueTask<ServiceResult>(
                Server.TypeTree.IsTypeOf(referenceTypeId, ReferenceTypeIds.References)
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid));
        }

        /// <summary>
        /// Validates a ReferenceType the type tree does not know, because a raw provider can own it.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateProviderReferenceTypeAsync(
            OperationContext? context, NodeId referenceTypeId, CancellationToken cancellationToken)
        {
            try
            {
                return await ProviderTypeHierarchy
                    .IsTypeOfAsync(
                        Server, context, referenceTypeId, ReferenceTypeIds.References, cancellationToken)
                    .ConfigureAwait(false)
                        ? ServiceResult.Good
                        : new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid);
            }
            catch (ServiceResultException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // the provider does not have the type; other failures do not tell that it is invalid.
                return exception.StatusCode == StatusCodes.BadNodeIdUnknown
                    ? new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid)
                    : new ServiceResult(exception);
            }
        }

        /// <summary>
        /// Validates a single browse request and fetches its first page through the owning node manager.
        /// </summary>
        internal async ValueTask<ServiceResult> BrowseAsync(
            OperationContext context,
            ViewDescription? view,
            uint maxReferencesPerNode,
            bool assignContinuationPoint,
            BrowseDescription nodeToBrowse,
            BrowseResult result,
            CancellationToken cancellationToken = default)
        {
            Debug.Assert(context != null);
            Debug.Assert(nodeToBrowse != null);
            Debug.Assert(result != null);

            // find node manager that owns the node.
            (NodeHandle? handle, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
                context, nodeToBrowse!.NodeId, cancellationToken)
                .ConfigureAwait(false);

            if (handle == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            ServiceResult referenceTypeResult = await ValidateReferenceTypeAsync(
                context, nodeToBrowse.ReferenceTypeId, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(referenceTypeResult))
            {
                return referenceTypeResult;
            }

            if (nodeToBrowse.BrowseDirection is < BrowseDirection.Forward or > BrowseDirection.Both)
            {
                return StatusCodes.BadBrowseDirectionInvalid;
            }

            // validate access rights and role permissions
            ServiceResult validationResult = await ValidatePermissionsAsync(
                    context!,
                    nodeManager,
                    handle,
                    PermissionType.Browse,
                    null,
                    true,
                    cancellationToken)
                .ConfigureAwait(false);
            if (ServiceResult.IsBad(validationResult))
            {
                return validationResult;
            }

            using var owner = new ContinuationPointOwner(new ContinuationPoint
            {
                Generation = GetGenerationReference(context, nodeManager!).Reference,
                OverrideOwners = CaptureOverrideOwners(GetRouting(context)),
                View = view,
                NodeToBrowse = handle,
                RequestedNodeId = nodeToBrowse.NodeId,
                MaxResultsToReturn = maxReferencesPerNode,
                BrowseDirection = nodeToBrowse.BrowseDirection,
                ReferenceTypeId = nodeToBrowse.ReferenceTypeId,
                IncludeSubtypes = nodeToBrowse.IncludeSubtypes,
                NodeClassMask = nodeToBrowse.NodeClassMask,
                ResultMask = (BrowseResultMask)nodeToBrowse.ResultMask,
                Index = 0,
                Data = null
            });
            if (owner.Point.ReferenceTypeId.IsNull)
            {
                owner.Point.ReferenceTypeId = ReferenceTypeIds.References;
                owner.Point.IncludeSubtypes = true;
            }

            (ServiceResult error, ContinuationPoint? cp, ArrayOf<ReferenceDescription> references) =
                await FetchReferencesAsync(
                    context!, assignContinuationPoint, owner.Detach(), result!.References, cancellationToken)
                    .ConfigureAwait(false);
            result.References = references;
            if (cp != null && ServiceResult.IsGood(error))
            {
                result.StatusCode = StatusCodes.Good;
                result.ContinuationPoint = cp.Id.ToByteArray().ToByteString();
            }
            return error;
        }

        /// <summary>
        /// Fetches and filters references, retaining or releasing the browse continuation as needed.
        /// </summary>
        internal async ValueTask<(
            ServiceResult serviceResult,
            ContinuationPoint? cp,
            ArrayOf<ReferenceDescription> references
            )> FetchReferencesAsync(
                OperationContext context,
                bool assignContinuationPoint,
                ContinuationPoint cp,
                ArrayOf<ReferenceDescription> references,
                CancellationToken cancellationToken = default)
        {
            Debug.Assert(context != null);
            Debug.Assert(cp != null);

            NodeManagerGenerationReference? generation = cp.Generation;
            ContinuationPoint? currentCp = cp;
            bool saved = false;
            try
            {
                // One snapshot for both checks: a point without override owners skips target
                // tracking because ValidateOverrideOwners rejects any override in this snapshot.
                NodeManagerRoutingTable.RoutingSnapshot routing = GetRouting(context);
                IReadOnlyDictionary<NodeId, NodeManagerGenerationReference> overrideOwners =
                    cp.OverrideOwners ??= CaptureOverrideOwners(routing);
                cp.ValidateOverrideOwners(routing);
                cp.ValidateOverrideTargets(routing);
                IAsyncNodeManager nodeManager = cp.Manager;
                var nodeClassMask = (NodeClass)cp.NodeClassMask;
                BrowseResultMask resultMask = cp.ResultMask;
                var referenceList = references.ToList();
                while (currentCp != null)
                {
                    ContinuationPoint previous = currentCp;
                    currentCp = await nodeManager.BrowseAsync(context!, currentCp, referenceList, cancellationToken)
                        .ConfigureAwait(false);
                    if (!ReferenceEquals(previous, currentCp))
                    {
                        previous.Dispose();
                    }
                    if (currentCp is not null)
                    {
                        currentCp.Generation = generation;
                        currentCp.OverrideOwners = overrideOwners;
                        currentCp.ShareOverrideDependencies(cp);
                    }

                    // the references to keep move to the front of the list.
                    int kept = 0;
                    for (int ii = 0; ii < referenceList.Count; ii++)
                    {
                        ReferenceDescription reference = referenceList[ii];
                        cp.ValidateOverrideTarget(GetRouting(context), reference.NodeId);
                        if (reference.Unfiltered ||
                            (!reference.NodeId.IsAbsolute &&
                                GetRouting(context).NodeOverrides.ContainsKey((NodeId)reference.NodeId)))
                        {
                            if (reference.NodeId.IsAbsolute)
                            {
                                continue;
                            }
                            bool include = await UpdateReferenceDescriptionAsync(
                                context!, (NodeId)reference.NodeId, nodeClassMask, resultMask,
                                reference, cancellationToken).ConfigureAwait(false);
                            if (!include)
                            {
                                continue;
                            }
                        }
                        referenceList[kept++] = reference;
                    }
                    referenceList.RemoveRange(kept, referenceList.Count - kept);
                    if (currentCp != null && referenceList.Count >= currentCp.MaxResultsToReturn)
                    {
                        ISession? session = context.Session;
                        if (!assignContinuationPoint || session is null)
                        {
                            TranslateDisplayNames(context, referenceList);
                            return (StatusCodes.BadNoContinuationPoints, null, referenceList);
                        }
                        TranslateDisplayNames(context, referenceList);
                        currentCp.Id = Guid.NewGuid();
                        session.ContinuationPoints.SaveBrowse(currentCp);
                        saved = true;
                        return (ServiceResult.Good, currentCp, referenceList);
                    }
                }
                TranslateDisplayNames(context, referenceList);
                return (ServiceResult.Good, null, referenceList);
            }
            finally
            {
                if (!saved)
                {
                    try
                    {
                        currentCp?.Dispose();
                    }
                    finally
                    {
                        cp.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// Captures weak generation identities needed to validate deferred browse targets.
        /// </summary>
        private static IReadOnlyDictionary<NodeId, NodeManagerGenerationReference> CaptureOverrideOwners(
            NodeManagerRoutingTable.RoutingSnapshot snapshot)
        {
            if (snapshot.NodeOverrides.Count == 0)
            {
                return s_noOverrideOwners;
            }
            return snapshot.NodeOverrides.ToDictionary(
                entry => entry.Key, entry => snapshot.GetGeneration(entry.Value).Reference);
        }

        /// <summary>
        /// The shared owner map of points created while no node override is registered.
        /// </summary>
        private static readonly IReadOnlyDictionary<NodeId, NodeManagerGenerationReference> s_noOverrideOwners =
            new Dictionary<NodeId, NodeManagerGenerationReference>();

        /// <summary>
        /// Selects the translation of the target DisplayNames that the session
        /// prefers (OPC 10000-4 5.4).
        /// </summary>
        private void TranslateDisplayNames(OperationContext context, List<ReferenceDescription> references)
        {
            ResourceManager? resourceManager = Server.ResourceManager;
            ArrayOf<string> preferredLocales = context.PreferredLocales;
            if (resourceManager == null || preferredLocales.Count == 0)
            {
                return;
            }
            foreach (ReferenceDescription reference in references)
            {
                if (!reference.DisplayName.IsNull)
                {
                    reference.DisplayName = resourceManager.Translate(preferredLocales, reference.DisplayName);
                }
            }
        }

        private static GenerationGate.Lease? TryEnterContinuation(ContinuationPoint? point)
        {
            return point?.Generation is { } reference &&
                reference.TryGetGeneration(out NodeManagerGeneration? generation) &&
                generation is not null &&
                generation.Gate.TryEnter(out GenerationGate.Lease? lease)
                    ? lease
                    : null;
        }

        private NodeManagerGeneration GetGenerationReference(
            OperationContext context,
            IAsyncNodeManager nodeManager)
        {
            if (GetRouting(context).TryGetGeneration(nodeManager, out NodeManagerGeneration? generation))
            {
                return generation ??
                    throw new InvalidOperationException(
                        "A routing view resolved a NodeManager without a generation.");
            }
            // Legacy lookup overrides may return a proxy owner outside the managed routing view.
            return m_nodeManagers.Generations.GetOrCreate(nodeManager);
        }

        /// <summary>
        /// Selects the translation of a localized text value that the session
        /// prefers (OPC 10000-4 5.4). The value stored in the node is not changed.
        /// </summary>
        internal static DataValue TranslateValue(IServerInternal server, OperationContext context, in DataValue value)
        {
            ArrayOf<string> preferredLocales = context.PreferredLocales;
            if (preferredLocales.Count == 0 || !ResourceManager.CanTranslateValue(value.WrappedValue) ||
                server.ResourceManager is not { } resourceManager)
            {
                return value;
            }
            return value.WithWrappedValue(
                resourceManager.TranslateValue(preferredLocales, value.WrappedValue));
        }

        /// <summary>
        /// Updates the reference description with the node attributes.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="targetId"/> is <c>null</c>.</exception>
        private async ValueTask<bool> UpdateReferenceDescriptionAsync(
            OperationContext context,
            NodeId targetId,
            NodeClass nodeClassMask,
            BrowseResultMask resultMask,
            ReferenceDescription description,
            CancellationToken cancellationToken = default)
        {
            if (targetId.IsNull)
            {
                throw new ArgumentNullException(nameof(targetId));
            }

            if (description == null)
            {
                throw new ArgumentNullException(nameof(description));
            }

            try
            {
                // find node manager that owns the node.
                (NodeHandle? handle, IAsyncNodeManager? nodeManager, NodeState? node) =
                    await ResolveNodeForValidationAsync(context, targetId, cancellationToken)
                        .ConfigureAwait(false);

                if (node != null)
                {
                    // the attributes a Browse returns are those of the in-memory node, unless the
                    // node manager supplies the metadata itself or reading it could fail.
                    if (await ((AsyncCustomNodeManager)nodeManager!)
                        .IsNodeMetadataInMemoryAsync(context, node, cancellationToken)
                        .ConfigureAwait(false))
                    {
                        return UpdateReferenceDescription(
                            description,
                            nodeClassMask,
                            resultMask,
                            node.NodeId,
                            node.NodeClass,
                            node.BrowseName,
                            node.DisplayName,
                            (node as BaseInstanceState)?.TypeDefinitionId ?? default);
                    }
                    handle = new NodeHandle(targetId, node);
                }

                // dangling reference - nothing more to do.
                if (handle == null)
                {
                    return false;
                }

                // fetch the node attributes.
                NodeMetadata? metadata = await nodeManager!.GetNodeMetadataAsync(context, handle, resultMask, cancellationToken)
                    .ConfigureAwait(false);

                if (metadata == null)
                {
                    return false;
                }

                return UpdateReferenceDescription(
                    description,
                    nodeClassMask,
                    resultMask,
                    metadata.NodeId,
                    metadata.NodeClass,
                    metadata.BrowseName,
                    metadata.DisplayName,
                    metadata.TypeDefinition);
            }
            catch (ServiceResultException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                m_logger.BrowseReferenceTargetFailed(exception, targetId);
                return false;
            }
        }

        /// <summary>
        /// Applies the node class filter and sets the target attributes of a reference description.
        /// </summary>
        /// <returns><c>false</c> when the filter excludes the target.</returns>
        private static bool UpdateReferenceDescription(
            ReferenceDescription description,
            NodeClass nodeClassMask,
            BrowseResultMask resultMask,
            NodeId nodeId,
            NodeClass nodeClass,
            QualifiedName browseName,
            LocalizedText displayName,
            ExpandedNodeId typeDefinition)
        {
            // check nodeclass filter.
            if (nodeClassMask != NodeClass.Unspecified &&
                ((int)nodeClass & (int)nodeClassMask) == 0)
            {
                return false;
            }

            // update attributes.
            description.NodeId = nodeId;
            description.SetTargetAttributes(resultMask, nodeClass, browseName, displayName, typeDefinition);
            description.Unfiltered = false;
            return true;
        }

        /// <summary>
        /// Finds a node state exposed through a node handle by one of the server's node managers.
        /// </summary>
        internal ValueTask<NodeState?> FindNodeInAddressSpaceAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return FindNodeInAddressSpaceAsync(null, nodeId, cancellationToken);
        }

        /// <summary>
        /// Finds an in-memory node through an explicit operation view, or live routes for contextless work.
        /// </summary>
        /// <param name="context">The operation selecting routes, or null for live routing.</param>
        /// <param name="nodeId">The node to find.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The node, if found.</returns>
        internal async ValueTask<NodeState?> FindNodeInAddressSpaceAsync(
            OperationContext? context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            if (nodeId.IsNull)
            {
                return null;
            }
            NodeManagerRoutingTable.RoutingSnapshot snapshot =
                context?.Execution.RoutingSnapshot ?? m_nodeManagers.Revision;
            NodeManagerReadinessScope? readiness = context?.Execution.Readiness;
            if (snapshot.NodeOverrides.TryGetValue(nodeId, out IAsyncNodeManager? overrideManager))
            {
                if (!CanDispatchTo(snapshot, overrideManager, readiness))
                {
                    return null;
                }
                return (await overrideManager.GetManagerHandleAsync(nodeId, cancellationToken)
                    .ConfigureAwait(false))?.Node;
            }
            foreach (IAsyncNodeManager nodeManager in snapshot.VisibleNodeManagers)
            {
                if (!CanDispatchTo(snapshot, nodeManager, readiness))
                {
                    continue;
                }
                if ((await nodeManager.GetManagerHandleAsync(nodeId, cancellationToken).ConfigureAwait(false))
                    is not { } handle)
                {
                    continue;
                }
                return handle.Node;
            }
            return null;
        }

        /// <summary>
        /// Validates and dispatches attribute reads, applying timestamp selection and collecting diagnostics.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> ReadAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            CancellationToken cancellationToken = default)
        {
            return ReadCoreAsync(context, maxAge, timestampsToReturn, nodesToRead, null, cancellationToken);
        }

        /// <summary>
        /// Reads like <see cref="ReadAsync"/> into a <see cref="ReadResultBuffer"/> whose
        /// values become the results of the response.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="maxAge">The maximum age of the values.</param>
        /// <param name="timestampsToReturn">The timestamps to return.</param>
        /// <param name="nodesToRead">The nodes to read.</param>
        /// <param name="buffer">An empty buffer of one entry per node to read, which this
        /// method owns from now on: it returns the buffer when the read fails, and
        /// otherwise hands it back to the caller with the result values.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The result values, a slice of <paramref name="buffer"/>, and the
        /// diagnostics.</returns>
        /// <exception cref="ServiceResultException"></exception>
        internal ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> ReadPooledAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            ReadResultBuffer buffer,
            CancellationToken cancellationToken = default)
        {
            return ReadCoreAsync(context, maxAge, timestampsToReturn, nodesToRead, buffer, cancellationToken);
        }

        /// <summary>
        /// Clears the data encoding of the nodes to read, so that no node manager evaluates it:
        /// the parameter is no longer used and a Server shall ignore it (Part 4 7.28). The
        /// values are copied only if a node has a data encoding.
        /// </summary>
        /// <param name="nodesToRead">The nodes to read, which are not changed.</param>
        /// <returns>The nodes to read without a data encoding.</returns>
        private static ArrayOf<ReadValueId> IgnoreDataEncoding(ArrayOf<ReadValueId> nodesToRead)
        {
            foreach (ref readonly ReadValueId nodeToRead in nodesToRead.Span)
            {
                if (!nodeToRead.DataEncoding.IsNull)
                {
                    return nodesToRead.ConvertAll(node =>
                    {
                        node.DataEncoding = QualifiedName.Null;
                        return node;
                    });
                }
            }
            return nodesToRead;
        }

        /// <summary>
        /// Clears the data encoding of the history nodes to read (Part 4 5.11.3.2).
        /// </summary>
        /// <param name="nodesToRead">The history nodes to read, which are changed.</param>
        private static void IgnoreDataEncoding(ArrayOf<HistoryReadValueId> nodesToRead)
        {
            foreach (HistoryReadValueId nodeToRead in nodesToRead)
            {
                // a missing element is rejected by the validation.
                if (nodeToRead != null)
                {
                    nodeToRead.DataEncoding = QualifiedName.Null;
                }
            }
        }

        /// <summary>
        /// Clears the data encoding of the monitored items to create (Part 4 7.28).
        /// </summary>
        /// <param name="itemsToCreate">The items to create, which are changed.</param>
        private static void IgnoreDataEncoding(ArrayOf<MonitoredItemCreateRequest> itemsToCreate)
        {
            foreach (MonitoredItemCreateRequest itemToCreate in itemsToCreate)
            {
                // a missing element is rejected by the validation.
                if (itemToCreate != null && !itemToCreate.ItemToMonitor.DataEncoding.IsNull)
                {
                    ReadValueId itemToMonitor = itemToCreate.ItemToMonitor;
                    itemToMonitor.DataEncoding = QualifiedName.Null;
                    itemToCreate.ItemToMonitor = itemToMonitor;
                }
            }
        }

        /// <summary>
        /// Validates and dispatches attribute reads, applying timestamp selection and
        /// collecting diagnostics, into exact arrays or into <paramref name="buffer"/>.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="maxAge">The maximum age of the values.</param>
        /// <param name="timestampsToReturn">The timestamps to return.</param>
        /// <param name="nodesToRead">The nodes to read.</param>
        /// <param name="buffer">The buffer to read into, returned when the read fails, or
        /// <c>null</c> to allocate the result arrays.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="ArgumentException"><paramref name="buffer"/> does not have one
        /// entry per node to read.</exception>
        private async ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> ReadCoreAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            ReadResultBuffer? buffer,
            CancellationToken cancellationToken)
        {
            try
            {
                using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
                if (maxAge < 0)
                {
                    throw new ServiceResultException(StatusCodes.BadMaxAgeInvalid);
                }

                if (timestampsToReturn is < TimestampsToReturn.Source or > TimestampsToReturn.Neither)
                {
                    throw new ServiceResultException(StatusCodes.BadTimestampsToReturnInvalid);
                }

                // The node managers fill the results by index, so arrays serve as the result
                // storage and become the response arrays without a copy, or the response carries
                // the pooled buffer. The diagnostics array is only allocated for the first
                // operation diagnostic.
                nodesToRead = IgnoreDataEncoding(nodesToRead);
                int count = nodesToRead.Count;
                bool diagnosticsExist = false;
                DataValue[] values;
                ServiceResult[] errors;
                NodeHandle?[] handles;
                NodeState?[] nodes;
                DiagnosticInfo[]? diagnosticInfos = null;

                // a request with more than one node caches the permission attributes of the node
                // of the previous value: clients read the attributes of a node one after another,
                // and a cache of every node of the request costs a dictionary sized for it.
                Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes;
                if (buffer == null)
                {
                    values = new DataValue[count];
                    errors = new ServiceResult[count];
                    handles = ArrayPool<NodeHandle?>.Shared.Rent(count);
                    nodes = ArrayPool<NodeState?>.Shared.Rent(count);
                    uniqueNodesReadAttributes = count > 1 ? new Dictionary<NodeId, Variant[]>(1) : null;
                }
                else
                {
                    if (buffer.Count != count)
                    {
                        throw new ArgumentException(
                            "The buffer must have one entry per node to read.", nameof(buffer));
                    }
                    values = buffer.Values;
                    errors = buffer.Errors;
                    handles = buffer.Handles;
                    nodes = buffer.Nodes;
                    uniqueNodesReadAttributes = count > 1 ? buffer.AttributeCache : null;
                }

                m_logger.MasterNodeManagerReadCountCount(count);

                var partition = OwnerPartition.Create(count);
                ReadOperation[]? operations = null;
                OperationBatch<ReadValueId, DataValue>? batch = null;
                long[]? inlineCosts = null;

                // the parsed index ranges, allocated for the first request item that has one.
                NumericRange[]? indexRanges = null;

                // whether a routed request item reads the UserWriteMask attribute.
                bool readsUserWriteMask = false;
                try
                {
                    for (int ii = 0; ii < count; ii++)
                    {
                        ReadValueId nodeToRead = nodesToRead[ii];
                        if (uniqueNodesReadAttributes != null &&
                            !uniqueNodesReadAttributes.ContainsKey(nodeToRead.NodeId))
                        {
                            uniqueNodesReadAttributes.Clear();
                        }

                        // pre-validate and route the parameter: the node is resolved once and
                        // the permissions are checked on what was resolved.
                        ServiceResult? error = ReadValueId.Validate(nodeToRead, out NumericRange indexRange);
                        if (!indexRange.IsNull)
                        {
                            (indexRanges ??= new NumericRange[count])[ii] = indexRange;
                        }
                        IAsyncNodeManager? owner = null;
                        NodeHandle? handle = null;
                        NodeState? node = null;
                        if (ServiceResult.IsGood(error))
                        {
                            (error, owner, handle, node) = await RouteAsync(
                                    context,
                                    nodeToRead.NodeId,
                                    GetReadPermission(nodeToRead.AttributeId),
                                    uniqueNodesReadAttributes,
                                    permissionsOnly: uniqueNodesReadAttributes == null,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }

                        // return error status.
                        if (ServiceResult.IsBad(error) || owner == null)
                        {
                            errors[ii] = error ?? s_nodeIdUnknown;
                            continue;
                        }

                        handles[ii] = handle;
                        nodes[ii] = node;
                        partition.Assign(ii, owner);
                        readsUserWriteMask |= nodeToRead.AttributeId == Attributes.UserWriteMask;
                    }

                    // call each owner with the nodes routed to it.
                    if (partition.RoutedCount != 0)
                    {
                        // without a parsed range no request item has one.
                        batch = OperationBatch<ReadValueId, DataValue>.Rent(
                            nodesToRead, handles, nodes, values, errors, indexRanges);
                        operations = partition.RentOperations<ReadOperation>();
                        partition.BeginPlacement();
                        for (int ii = 0; ii < count; ii++)
                        {
                            if (partition.IsRouted(ii))
                            {
                                errors[ii] = s_nodeIdUnknown;
                                operations[partition.Place(ii)] = new ReadOperation(batch, ii);
                            }
                        }

                        await partition.InvokeAsync(
                                operations,
                                (context, maxAge, cancellationToken),
                                static (owner, slice, state) => owner.ReadAsync(
                                    state.context, state.maxAge, slice, state.cancellationToken))
                            .ConfigureAwait(false);

                        // A custom manager may have used SetResult directly. Include its
                        // eligible entries before returning the routing arrays.
                        if (context.Execution.ResponseBytesRemaining >= 0)
                        {
                            inlineCosts = batch.InlineCosts;
                            for (int i = 0; i < count; i++)
                            {
                                if ((inlineCosts == null || inlineCosts[i] == 0) &&
                                    partition.IsRouted(i) && nodesToRead[i].AttributeId == Attributes.Value &&
                                    (nodes[i] ?? handles[i]?.Node) is BaseVariableState
                                        { OmitValueOnResponseOverflow: true } &&
                                    ServiceResult.IsGoodOrUncertain(errors[i]) &&
                                    StatusCode.IsNotBad(values[i].StatusCode) && !values[i].WrappedValue.IsNull)
                                {
                                    // Measure after applying any status code supplied by the owner.
                                    (inlineCosts ??= new long[count])[i] = long.MaxValue;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    // every node manager call has completed: none of them uses the batch any more.
                    batch?.Return();
                    OwnerPartition.ReturnOperations(operations);
                    partition.Return();
                    if (buffer == null)
                    {
                        ArrayPool<NodeHandle?>.Shared.Return(handles, clearArray: true);
                        ArrayPool<NodeState?>.Shared.Return(nodes, clearArray: true);
                    }
                }

                // the UserWriteMask takes the role permissions of the user into account.
                if (readsUserWriteMask && IsClientRequest(context))
                {
                    await RestrictUserWriteMasksAsync(
                        context, nodesToRead, values, errors, cancellationToken).ConfigureAwait(false);
                }

                // process results.
                for (int ii = 0; ii < count; ii++)
                {
                    DataValue value = values[ii];

                    // set an error code for nodes that were not handled by any node manager.
                    if (ReferenceEquals(errors[ii], s_nodeIdUnknown))
                    {
                        value = values[ii] = DataValue.FromStatusCode(
                            StatusCodes.BadNodeIdUnknown,
                            DateTime.UtcNow);
                        errors[ii] = new ServiceResult(values[ii].StatusCode);
                    }

                    // update the diagnostic info and ensure the status code in the data value is the same as the error code.
                    if (errors[ii] != null && errors[ii].Code != StatusCodes.Good)
                    {
                        if (value.IsNull)
                        {
                            value = values[ii] = DataValue.FromStatusCode(errors[ii].Code, DateTime.UtcNow);
                        }

                        value = values[ii] = value.WithStatus(errors[ii].Code);

                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            (diagnosticInfos ??= new DiagnosticInfo[count])[ii] =
                                ServerUtils.CreateDiagnosticInfo(
                                    Server,
                                    context,
                                    errors[ii],
                                    m_logger)!;
                            diagnosticsExist = true;
                        }
                    }

                    // select the translations the session prefers (Part 4 5.4) for the
                    // DisplayName, Description, InverseName and localized text values.
                    // Native optional reads selected their locale before retention. A custom
                    // manager using SetResult still needs translation and measurement here.
                    if (inlineCosts == null || inlineCosts[ii] is 0 or long.MaxValue)
                    {
                        value = values[ii] = TranslateValue(Server, context, value);
                    }

                    // apply the timestamp filters.
                    if (timestampsToReturn is not TimestampsToReturn.Server and not TimestampsToReturn.Both)
                    {
                        value = values[ii] = value.WithServerTimestamp(DateTimeUtc.MinValue);
                    }

                    if (timestampsToReturn is not TimestampsToReturn.Source and not TimestampsToReturn.Both)
                    {
                        _ = values[ii] = value.WithSourceTimestamp(DateTimeUtc.MinValue);
                    }
                }

                // clear the diagnostics array if no diagnostics requested or no errors occurred.
                UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);

                ArrayOf<DiagnosticInfo> diagnostics = default;
                if (diagnosticInfos != null)
                {
                    diagnostics = diagnosticInfos;
                }

                if (context.Execution.ResponseBytesRemaining >= 0)
                {
                    ChargeReadResponse(context, values, errors, count, diagnostics, inlineCosts);
                }

                if (buffer == null)
                {
                    return (values, diagnostics);
                }

                // the operation results and the attribute cache are not part of the response.
                buffer.ReleaseDispatchState();
                return (buffer.Results, diagnostics);
            }
            catch when (buffer != null)
            {
                // every node manager call has completed: none of them writes the buffer any more.
                buffer.Return();
                throw;
            }
        }

        /// <summary>
        /// Applies the permissions of the user to the UserWriteMask values of a Read. A separate
        /// method, so a Read of other attributes does not allocate the closure of the check.
        /// </summary>
        private async ValueTask RestrictUserWriteMasksAsync(
            OperationContext context,
            ArrayOf<ReadValueId> nodesToRead,
            DataValue[] values,
            ServiceResult[] errors,
            CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < nodesToRead.Count; ii++)
            {
                if (nodesToRead[ii].AttributeId == Attributes.UserWriteMask &&
                    (errors[ii] == null || ServiceResult.IsGood(errors[ii])) &&
                    StatusCode.IsGood(values[ii].StatusCode) &&
                    values[ii].WrappedValue.TryGetValue(out uint userWriteMask))
                {
                    NodeId nodeId = nodesToRead[ii].NodeId;
                    uint restricted = await UserWriteMaskPermissions.RestrictAsync(
                            userWriteMask,
                            permission => ValidatePermissionsAsync(
                                context, nodeId, permission, null, true, cancellationToken))
                        .ConfigureAwait(false);
                    if (restricted != userWriteMask)
                    {
                        values[ii] = values[ii].WithWrappedValue(Variant.From(restricted));
                    }
                }
            }
        }

        /// <summary>
        /// Charges the values the owners read against the response byte budget of the Read.
        /// The node managers do not charge Read values: they may only stop reading early
        /// once <see cref="RequestExecutionState.ResponseBytesRemaining"/> is spent.
        /// </summary>
        /// <exception cref="ServiceResultException">The values exceed the budget.</exception>
        private void ChargeReadResponse(
            OperationContext context,
            DataValue[] values,
            ServiceResult[] errors,
            int count,
            ArrayOf<DiagnosticInfo> diagnostics,
            long[]? inlineCosts)
        {
            long remaining = context.Execution.ResponseBytesRemaining;
            long responseBytes = ResponseSizeEstimator.ResponseFramingSize;
            StringTable? strings = context.Execution.CreatedStringTable;
            if (inlineCosts == null && diagnostics.IsEmpty && strings is not { Count: > 0 })
            {
                for (int i = 0; i < count && responseBytes <= remaining; i++)
                {
                    responseBytes += ResponseSizeEstimator.Estimate(values[i]);
                }
            }
            else
            {
                var response = new ReadResponse
                {
                    Results = new ArrayOf<DataValue>(values.AsMemory(0, count)),
                    DiagnosticInfos = diagnostics
                };
                if (context.Execution.GetResponseHeader(context) is { } header)
                {
                    response.ResponseHeader = header;
                    strings = null;
                }
                List<ResponseSizeEstimator.InlineValue>? candidates = null;
                long fullCost = 0;
                if (inlineCosts != null)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (inlineCosts[i] == -1 && values[i].WrappedValue.IsNull)
                        {
                            values[i] = ResponseSizeEstimator.OmitInlineValue(values[i]);
                            errors[i] = new ServiceResult(values[i].StatusCode);
                        }
                        else if (inlineCosts[i] > 0)
                        {
                            long cost = inlineCosts[i] == long.MaxValue
                                ? ResponseSizeEstimator.InlineCost(values[i], Server.MessageContext, remaining)
                                : inlineCosts[i];
                            var candidate = new ResponseSizeEstimator.InlineValue(i, values[i], cost);
                            (candidates ??= []).Add(candidate);
                            fullCost += Math.Max(0, cost);
                            values[i] = candidate.Minimum;
                        }
                    }
                }
                responseBytes = ResponseSizeEstimator.Measure(response, Server.MessageContext, remaining, strings);
                if (candidates != null && responseBytes <= remaining)
                {
                    long available = remaining - responseBytes;
                    if (fullCost > available)
                    {
                        candidates.Sort(ResponseSizeEstimator.InlineValue.Compare);
                    }
                    foreach (ResponseSizeEstimator.InlineValue candidate in candidates)
                    {
                        int index = candidate.Index;
                        if (candidate.TryKeep(ref available))
                        {
                            values[index] = candidate.Original;
                        }
                        else
                        {
                            errors[index] = new ServiceResult(values[index].StatusCode);
                        }
                    }
                    responseBytes = remaining - available;
                }
            }
            if (!context.Execution.TryChargeResponse(responseBytes))
            {
                throw new ServiceResultException(
                    StatusCodes.BadResponseTooLarge,
                    "The values of the Read exceed the response size limit.");
            }
        }

        /// <summary>
        /// Validates history read requests and dispatches reads or continuation releases to the node managers.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="InvalidOperationException">
        /// A session-backed history dispatch needs continuation ownership, but its history request is unavailable.
        /// </exception>
        private async ValueTask<(ArrayOf<HistoryReadResult> values, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            HistoryReadCoreAsync(
            OperationContext context,
            ExtensionObject historyReadDetails,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ArrayOf<HistoryReadValueId> nodesToRead,
            HashSet<ByteString>? clientTokens,
            IDisposable? historyRequest,
            HistoryReadResult[] results,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
            // validate history details parameter.
            if (historyReadDetails.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadHistoryOperationInvalid);
            }

            if (!historyReadDetails.TryGetValue(out HistoryReadDetails? details))
            {
                throw new ServiceResultException(StatusCodes.BadHistoryOperationInvalid);
            }

            // create result lists.
            IgnoreDataEncoding(nodesToRead);
            int count = nodesToRead.Count;
            bool diagnosticsExist = false;
            var diagnosticInfos = new List<DiagnosticInfo>(count);

            // pre-validate items.
            bool eventFilterTooLarge =
                details is ReadEventDetails { Filter: { } readEventFilter } &&
                ExceedsSelectClauseLimit(readEventFilter);
            var errors = new ServiceResult[count];
            var handles = new NodeHandle?[count];
            var nodes = new NodeState?[count];
            var partition = OwnerPartition.Create(count);
            HistoryReadOperation[]? operations = null;
            try
            {
                for (int ii = 0; ii < count; ii++)
                {
                    // Limit permission restrictions to Client initiated service call
                    HistoryReadResult? result = null;
                    DiagnosticInfo? diagnosticInfo = null;

                    if (!nodesToRead[ii].ContinuationPoint.IsEmpty &&
                        context.Session?.ContinuationPoints is { } store &&
                        SessionContinuationPoints.Resolve(store) is { } holder)
                    {
                        if (eventFilterTooLarge && !releaseContinuationPoints)
                        {
                            // a resumed read passes the filter of the request on to the node
                            // manager, so the limit applies here too. The point cannot be
                            // resumed with this filter, so it is released rather than kept.
                            store.ReleaseHistory(nodesToRead[ii].ContinuationPoint);
                            result = new HistoryReadResult();
                            errors[ii] = StatusCodes.BadEventFilterInvalid;
                        }
                        else
                        {
                            (result, errors[ii]) = await ReadHistoryContinuationAsync(
                                context, store, holder, nodesToRead[ii], clientTokens, historyRequest, details!, timestampsToReturn,
                                releaseContinuationPoints, ii, count, cancellationToken).ConfigureAwait(false);
                        }
                        if (ServiceResult.IsBad(errors[ii]))
                        {
                            result.StatusCode = errors[ii].StatusCode;
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfo = ServerUtils.CreateDiagnosticInfo(Server, context, errors[ii], m_logger);
                                diagnosticsExist = true;
                            }
                        }
                        results[ii] = result;
                        diagnosticInfos.Add(diagnosticInfo!);
                        continue;
                    }

                    // pre-validate and route the parameter.
                    ServiceResult? error = HistoryReadValueId.Validate(nodesToRead[ii]);
                    IAsyncNodeManager? owner = null;
                    NodeHandle? handle = null;
                    NodeState? node = null;
                    if (ServiceResult.IsGood(error))
                    {
                        (error, owner, handle, node) = await RouteAsync(
                                context,
                                nodesToRead[ii].NodeId,
                                PermissionType.ReadHistory,
                                null,
                                true,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // the event filter is kept by the continuation points of the request, so its
                    // select clauses are limited for every node manager, legacy ones included.
                    if (eventFilterTooLarge && !ServiceResult.IsBad(error))
                    {
                        error = StatusCodes.BadEventFilterInvalid;
                    }

                    // return error status.
                    if (ServiceResult.IsBad(error) || owner == null)
                    {
                        errors[ii] = error ?? StatusCodes.BadNodeIdUnknown;
                        result = new HistoryReadResult { StatusCode = errors[ii].Code };

                        // add diagnostics if requested.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                Server,
                                context,
                                errors[ii],
                                m_logger);
                            diagnosticsExist = true;
                        }
                    }
                    // found at least one valid item.
                    else
                    {
                        handles[ii] = handle;
                        nodes[ii] = node;
                        partition.Assign(ii, owner);
                    }

                    results[ii] = result!;
                    diagnosticInfos.Add(diagnosticInfo!);
                }

                // call each owner with the nodes routed to it.
                if (partition.RoutedCount != 0)
                {
                    // the aggregates are indexed by the operations of the request.
                    if (!releaseContinuationPoints &&
                        details is ReadProcessedDetails readProcessedDetails &&
                        readProcessedDetails.AggregateType.Count != count)
                    {
                        throw new ServiceResultException(StatusCodes.BadAggregateListMismatch);
                    }

                    var batch = new OperationBatch<HistoryReadValueId, HistoryReadResult>(
                        nodesToRead, handles, nodes, results, errors);
                    operations = partition.RentOperations<HistoryReadOperation>();
                    partition.BeginPlacement();
                    for (int ii = 0; ii < count; ii++)
                    {
                        if (partition.IsRouted(ii))
                        {
                            errors[ii] = s_nodeIdUnknown;
                            operations[partition.Place(ii)] = new HistoryReadOperation(batch, ii);
                        }
                    }

                    await partition.InvokeAsync(
                            operations,
                            this,
                            (nodeManager, slice, dispatcher) => dispatcher.DispatchHistoryReadAsync(
                                context,
                                nodeManager,
                                details!,
                                timestampsToReturn,
                                releaseContinuationPoints,
                                historyRequest,
                                slice,
                                results,
                                errors,
                                cancellationToken))
                        .ConfigureAwait(false);

                    for (int ii = 0; ii < count; ii++)
                    {
                        if (!partition.IsRouted(ii))
                        {
                            continue;
                        }

                        HistoryReadResult result = results[ii];

                        // set an error code for nodes their owner left alone.
                        if (ReferenceEquals(errors[ii], s_nodeIdUnknown))
                        {
                            result = results[ii] = new HistoryReadResult();
                            result.StatusCode = StatusCodes.BadNodeIdUnknown;
                            errors[ii] = results[ii].StatusCode;
                        }

                        // update the diagnostic info and ensure the status code in the result is the same as the error code.
                        if (errors[ii] != null && errors[ii].Code != StatusCodes.Good)
                        {
                            result ??= results[ii] = new HistoryReadResult();

                            result.StatusCode = errors[ii].Code;

                            // add diagnostics if requested.
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos[ii] = ServerUtils.CreateDiagnosticInfo(
                                    Server,
                                    context,
                                    errors[ii],
                                    m_logger)!;
                                diagnosticsExist = true;
                            }
                        }
                    }
                }
            }
            finally
            {
                OwnerPartition.ReturnOperations(operations);
                partition.Return();
            }

            // clear the diagnostics array if no diagnostics requested or no errors occurred.
            UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);

            return (results, diagnosticInfos);
        }

        /// <summary>
        /// Calls one owner with the history reads routed to it, inside a history dispatch of
        /// its generation, and binds the continuation points it returned to that generation.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// A session-backed history dispatch needs continuation ownership, but its history request is unavailable.
        /// </exception>
        private async ValueTask DispatchHistoryReadAsync(
            OperationContext context,
            IAsyncNodeManager nodeManager,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            IDisposable? historyRequest,
            ReadOnlyMemory<HistoryReadOperation> operations,
            HistoryReadResult[] results,
            ServiceResult[] errors,
            CancellationToken cancellationToken)
        {
            SessionContinuationPoints? continuationPoints = !releaseContinuationPoints
                ? SessionContinuationPoints.Resolve(context.Session?.ContinuationPoints)
                : null;
            IDisposable? currentRequest = continuationPoints is not null
                ? historyRequest ?? throw new InvalidOperationException("The history request is unavailable.")
                : null;
            NodeManagerGeneration? generation = continuationPoints is not null && currentRequest is not null
                ? GetRouting(context).GetGeneration(nodeManager)
                : null;
            using IDisposable? historyDispatch =
                continuationPoints is not null && currentRequest is not null && generation is not null
                    ? continuationPoints.BeginHistoryDispatch(currentRequest, generation)
                    : null;
            // Each callback gets its own context so work it leaves running keeps this callback's flow.
            using (var callbackContext = new OperationContext(
                context, context.Execution.HistoryFlow.WithDispatch(historyDispatch)))
            {
                await nodeManager.HistoryReadAsync(
                    callbackContext,
                    details,
                    timestampsToReturn,
                    releaseContinuationPoints,
                    operations,
                    cancellationToken).ConfigureAwait(false);
            }
            if (continuationPoints is not null &&
                currentRequest is not null &&
                generation is not null &&
                historyDispatch is not null)
            {
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    int index = operations.Span[ii].Index;
                    if (!ReferenceEquals(errors[index], s_nodeIdUnknown) &&
                        results[index] is { ContinuationPoint.IsEmpty: false } page &&
                        !continuationPoints.TryBindHistoryResult(
                            currentRequest, historyDispatch, page.ContinuationPoint, generation))
                    {
                        results[index] = new HistoryReadResult
                        {
                            StatusCode = StatusCodes.BadContinuationPointInvalid
                        };
                        errors[index] = StatusCodes.BadContinuationPointInvalid;
                    }
                }
            }
        }

        /// <summary>
        /// Releases the history continuation points a faulted HistoryRead saved for its
        /// operations, since the response that would carry them is never sent. This includes the
        /// points a node manager saved before it faulted without assigning them to a result.
        /// </summary>
        /// <remarks>
        /// For the built-in session store, also one a wrapper delegates to, an unrecognized result token is reported without
        /// attempting to release a potentially unrelated point by token.
        /// </remarks>
        /// <returns>The cleanup or attribution failures, or null if none were reported.</returns>
        private List<Exception>? ReleaseUnreturnedHistoryContinuationPoints(
            OperationContext context,
            SessionContinuationPoints? sessionContinuationPoints,
            IDisposable? historyRequest,
            HashSet<ByteString>? clientTokens,
            HistoryReadResult?[] results)
        {
            var failures = new List<Exception>();
            if (sessionContinuationPoints != null && historyRequest != null)
            {
                try
                {
                    sessionContinuationPoints.ReleaseSavedHistory(historyRequest);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    m_logger.HistoryContinuationReleaseFailed(e);
                    failures.Add(e);
                }
            }

            ISessionContinuationPoints? continuationPoints = context.Session?.ContinuationPoints;
            if (continuationPoints == null)
            {
                return failures.Count == 0 ? null : failures;
            }
            for (int ii = 0; ii < results.Length; ii++)
            {
                HistoryReadResult? result = results[ii];
                // skip a point the client supplied itself: it was not created by this request.
                if (result == null ||
                    result.ContinuationPoint.IsEmpty ||
                    IsClientSupplied(clientTokens, result) ||
                    sessionContinuationPoints?.IsSavedByHistoryRequest(
                        historyRequest, result.ContinuationPoint) == true)
                {
                    continue;
                }
                if (SessionContinuationPoints.Resolve(continuationPoints) is not null)
                {
                    InvalidOperationException failure = CreateUnattributedHistoryContinuationFailure();
                    m_logger.HistoryContinuationReleaseFailed(failure);
                    failures.Add(failure);
                    continue;
                }
                try
                {
                    continuationPoints.ReleaseHistory(result.ContinuationPoint);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    m_logger.HistoryContinuationReleaseFailed(e);
                    failures.Add(e);
                }
            }
            return failures.Count == 0 ? null : failures;
        }

        /// <summary>
        /// Validates and dispatches attribute writes, collecting operation status codes and diagnostics.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal async ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> WriteAsync(
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);

            int count = nodesToWrite.Count;

            bool diagnosticsExist = false;
            var results = new StatusCode[count];
            DiagnosticInfo[]? diagnosticInfos = null;
            ServerSystemContext? auditContext = null;

            NodeHandle?[] handles = ArrayPool<NodeHandle?>.Shared.Rent(count);
            NodeState?[] nodes = ArrayPool<NodeState?>.Shared.Rent(count);
            ServiceResult[] errors = ArrayPool<ServiceResult>.Shared.Rent(count);
            var partition = OwnerPartition.Create(count);
            WriteOperation[]? operations = null;
            OperationBatch<WriteValue, bool>? batch = null;

            // the parsed index ranges, allocated for the first write that has one.
            NumericRange[]? indexRanges = null;
            try
            {
                for (int ii = 0; ii < count; ii++)
                {
                    // pre-validate and route the write. Validate also access rights and role
                    // permissions without an attribute cache: a Write mostly writes each node
                    // once, so the permission attributes are read into the array of the
                    // thread, as for one value.
                    WriteValue nodeToWrite = nodesToWrite[ii];
                    ServiceResult? error = WriteValue.Validate(nodeToWrite, out NumericRange indexRange);
                    if (!indexRange.IsNull)
                    {
                        (indexRanges ??= new NumericRange[count])[ii] = indexRange;
                    }
                    IAsyncNodeManager? owner = null;
                    NodeHandle? handle = null;
                    NodeState? node = null;
                    if (ServiceResult.IsGood(error))
                    {
                        (error, owner, handle, node) = await RouteAsync(
                                context,
                                nodeToWrite.NodeId,
                                GetWritePermission(nodeToWrite.AttributeId),
                                uniqueNodesServiceAttributes: null,
                                permissionsOnly: true,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // return error status.
                    if (ServiceResult.IsBad(error) || owner == null)
                    {
                        error ??= StatusCodes.BadNodeIdUnknown;
                        results[ii] = error.Code;

                        // Part 4 §6.5.8: a rejected write (for example Bad_UserAccessDenied)
                        // is a failed invocation and is audited like one.
                        if (Server.Auditing)
                        {
                            Server.ReportAuditWriteUpdateEvent(
                                auditContext ??= Server.DefaultSystemContext.Copy(context),
                                nodeToWrite,
                                default,
                                error.StatusCode,
                                m_logger);
                        }

                        // add diagnostics if requested.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            (diagnosticInfos ??= new DiagnosticInfo[count])[ii] =
                                ServerUtils.CreateDiagnosticInfo(Server, context, error, m_logger)!;
                            diagnosticsExist = true;
                        }
                        continue;
                    }

                    handles[ii] = handle;
                    nodes[ii] = node;
                    partition.Assign(ii, owner);
                }

                // call each owner with the writes routed to it.
                if (partition.RoutedCount != 0)
                {
                    // without a parsed range no write has one.
                    batch = OperationBatch<WriteValue, bool>.Rent(
                        nodesToWrite, handles, nodes, null, errors, indexRanges);
                    operations = partition.RentOperations<WriteOperation>();
                    partition.BeginPlacement();
                    for (int ii = 0; ii < count; ii++)
                    {
                        if (partition.IsRouted(ii))
                        {
                            errors[ii] = s_nodeIdUnknown;
                            operations[partition.Place(ii)] = new WriteOperation(batch, ii);
                        }
                    }

                    await partition.InvokeAsync(
                            operations,
                            (context, cancellationToken),
                            static (owner, slice, state) => owner.WriteAsync(state.context, slice, state.cancellationToken))
                        .ConfigureAwait(false);

                    for (int ii = 0; ii < count; ii++)
                    {
                        if (!partition.IsRouted(ii))
                        {
                            continue;
                        }

                        ServiceResult? error = errors[ii];
                        if (ReferenceEquals(error, s_nodeIdUnknown))
                        {
                            // the owner left the write alone, so it did not audit it.
                            if (Server.Auditing)
                            {
                                Server.ReportAuditWriteUpdateEvent(
                                    auditContext ??= Server.DefaultSystemContext.Copy(context),
                                    nodesToWrite[ii],
                                    default,
                                    StatusCodes.BadNodeIdUnknown,
                                    m_logger);
                            }
                        }

                        if (error != null && error.Code != StatusCodes.Good)
                        {
                            results[ii] = error.Code;

                            // add diagnostics if requested.
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                (diagnosticInfos ??= new DiagnosticInfo[count])[ii] = ServerUtils.CreateDiagnosticInfo(
                                    Server,
                                    context,
                                    error,
                                    m_logger)!;
                                diagnosticsExist = true;
                            }
                        }

                        ServerUtils.ReportWriteValue(
                            nodesToWrite[ii].NodeId,
                            nodesToWrite[ii].Value,
                            results[ii]);
                    }
                }
            }
            finally
            {
                // every node manager call has completed: none of them uses the batch any more.
                batch?.Return();
                OwnerPartition.ReturnOperations(operations);
                partition.Return();
                ArrayPool<NodeHandle?>.Shared.Return(handles, clearArray: true);
                ArrayPool<NodeState?>.Shared.Return(nodes, clearArray: true);
                ArrayPool<ServiceResult>.Shared.Return(errors, clearArray: true);
            }

            // clear the diagnostics array if no diagnostics requested or no errors occurred.
            UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);

            ArrayOf<DiagnosticInfo> diagnostics = default;
            if (diagnosticInfos != null)
            {
                diagnostics = diagnosticInfos;
            }
            return (results, diagnostics);
        }

        /// <summary>
        /// Validates historical update details and dispatches supported update operations to the node managers.
        /// </summary>
        internal async ValueTask<(ArrayOf<HistoryUpdateResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            HistoryUpdateAsync(
                OperationContext context,
                ArrayOf<ExtensionObject> historyUpdateDetails,
                CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
            var detailTypes = new List<Type>();
            var nodesToUpdate = new HistoryUpdateDetails[historyUpdateDetails.Count];
            var inputErrors = new ServiceResult?[historyUpdateDetails.Count];

            // verify that all extension objects in the list have the same type.
            for (int ii = 0; ii < historyUpdateDetails.Count; ii++)
            {
                ExtensionObject details = historyUpdateDetails[ii];
                if (details.IsNull)
                {
                    nodesToUpdate[ii] = new UpdateDataDetails();
                    inputErrors[ii] = new ServiceResult(StatusCodes.BadStructureMissing);
                    continue;
                }
                if (!details.TryGetValue(out HistoryUpdateDetails? historyUpdateDetail))
                {
                    nodesToUpdate[ii] = new UpdateDataDetails();
                    inputErrors[ii] = new ServiceResult(StatusCodes.BadHistoryOperationInvalid);
                    continue;
                }
                Type currentType = historyUpdateDetail!.GetType();
                if (!detailTypes.Contains(currentType))
                {
                    detailTypes.Add(currentType);
                }
                nodesToUpdate[ii] = historyUpdateDetail;
            }

            // create result lists.
            int count = nodesToUpdate.Length;
            bool diagnosticsExist = false;
            var results = new HistoryUpdateResult[count];
            var diagnosticInfos = new List<DiagnosticInfo>(count);
            var errors = new ServiceResult[count];
            var handles = new NodeHandle?[count];
            var nodes = new NodeState?[count];
            var owners = new IAsyncNodeManager?[count];

            // pre-validate and route the items.
            bool validItems = false;
            ServerSystemContext? historyAuditContext = null;
            for (int ii = 0; ii < count; ii++)
            {
                HistoryUpdateResult? result = null;
                DiagnosticInfo? diagnosticInfo = null;

                // check the type of details parameter.
                ServiceResult? error = inputErrors[ii];
                if (error == null)
                {
                    // pre-validate and pre-parse parameter.
                    error = HistoryUpdateDetails.Validate(nodesToUpdate[ii]);
                    if (ServiceResult.IsGood(error))
                    {
                        (error, owners[ii], handles[ii], nodes[ii]) = await RouteAsync(
                                context,
                                nodesToUpdate[ii].NodeId,
                                NodeManagerRequestValidation.DetermineHistoryAccessPermission(nodesToUpdate[ii]),
                                null,
                                true,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                // return error status.
                if (ServiceResult.IsBad(error) || owners[ii] == null)
                {
                    error ??= StatusCodes.BadNodeIdUnknown;
                    owners[ii] = null;
                    result = new HistoryUpdateResult { StatusCode = error.Code };

                    // Part 4 §6.5.8: failed HistoryUpdate invocations are audited too.
                    if (Server.Auditing && inputErrors[ii] == null)
                    {
                        // annotations are updated with UpdateStructureDataDetails on the
                        // Annotations property and audited as annotation updates.
                        bool isAnnotationUpdate = nodesToUpdate[ii] is UpdateStructureDataDetails &&
                            Historian.HistorianDispatcher.IsAnnotationsProperty(await FindNodeInAddressSpaceAsync(
                                nodesToUpdate[ii].NodeId, cancellationToken).ConfigureAwait(false));
                        Server.ReportAuditHistoryUpdateRejectedEvent(
                            historyAuditContext ??= Server.DefaultSystemContext.Copy(context),
                            nodesToUpdate[ii],
                            error.Code,
                            m_logger,
                            isAnnotationUpdate);
                    }

                    // add diagnostics if requested.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfo = ServerUtils.CreateDiagnosticInfo(Server, context, error, m_logger);
                        diagnosticsExist = true;
                    }
                }
                // found at least one valid item.
                else
                {
                    errors[ii] = s_nodeIdUnknown;
                    validItems = true;
                }

                results[ii] = result!;
                diagnosticInfos.Add(diagnosticInfo!);
            }

            // call each owner with the updates routed to it, one details type at a time.
            if (validItems)
            {
                var batch = new OperationBatch<HistoryUpdateDetails, HistoryUpdateResult>(
                    nodesToUpdate, handles, nodes, results, errors);
                foreach (Type detailsType in detailTypes)
                {
                    var partition = OwnerPartition.Create(count);
                    HistoryUpdateOperation[]? operations = null;
                    try
                    {
                        for (int ii = 0; ii < count; ii++)
                        {
                            if (owners[ii] != null && nodesToUpdate[ii].GetType() == detailsType)
                            {
                                partition.Assign(ii, owners[ii]!);
                            }
                        }

                        if (partition.RoutedCount == 0)
                        {
                            continue;
                        }

                        operations = partition.RentOperations<HistoryUpdateOperation>();
                        partition.BeginPlacement();
                        for (int ii = 0; ii < count; ii++)
                        {
                            if (partition.IsRouted(ii))
                            {
                                operations[partition.Place(ii)] = new HistoryUpdateOperation(batch, ii);
                            }
                        }

                        await partition.InvokeAsync(
                                operations,
                                (context, detailsType, cancellationToken),
                                static (owner, slice, state) => owner.HistoryUpdateAsync(
                                    state.context, state.detailsType, slice, state.cancellationToken))
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        OwnerPartition.ReturnOperations(operations);
                        partition.Return();
                    }
                }

                for (int ii = 0; ii < count; ii++)
                {
                    if (owners[ii] == null)
                    {
                        continue;
                    }

                    HistoryUpdateResult result = results[ii];

                    // set an error code for updates their owner left alone.
                    if (ReferenceEquals(errors[ii], s_nodeIdUnknown))
                    {
                        result = results[ii] = new HistoryUpdateResult();
                        result.StatusCode = StatusCodes.BadNodeIdUnknown;
                        errors[ii] = result.StatusCode;
                    }

                    // update the diagnostic info and ensure the status code in the result is the same as the error code.
                    if (errors[ii] != null && errors[ii].Code != StatusCodes.Good)
                    {
                        result ??= results[ii] = new HistoryUpdateResult();

                        result.StatusCode = errors[ii].Code;

                        // add diagnostics if requested.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            diagnosticInfos[ii] = ServerUtils.CreateDiagnosticInfo(
                                Server,
                                context,
                                errors[ii],
                                m_logger)!;
                            diagnosticsExist = true;
                        }
                    }
                }
            }

            // clear the diagnostics array if no diagnostics requested or no errors occurred.
            UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);

            return (results, diagnosticInfos);
        }

        /// <summary>
        /// Validates method call requests and dispatches them to node managers, collecting results and diagnostics.
        /// </summary>
        /// <param name="context">The receiving operation's context.</param>
        /// <param name="methodsToCall">The ordered method invocation requests.</param>
        /// <param name="cancellationToken">The caller's cancellation token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal async ValueTask<(ArrayOf<CallMethodResult> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            CallAsync(
                OperationContext context,
                ArrayOf<CallMethodRequest> methodsToCall,
                CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);

            int count = methodsToCall.Count;
            long responseLimit = context.Execution.ResponseBytesRemaining;
            long framing = ResponseSizeEstimator.ResponseFramingSize +
                ((long)count * ResponseSizeEstimator.MinCallMethodResultSize);
            if (responseLimit >= 0 && !context.Execution.TryChargeResponse(framing))
            {
                throw new ServiceResultException(
                    StatusCodes.BadResponseTooLarge,
                    "The framing of the Call exceeds the response size limit.");
            }
            bool diagnosticsExist = false;
            var results = new CallMethodResult[count];
            DiagnosticInfo[]? diagnosticInfos = null;
            ServerSystemContext? callAuditContext = null;

            // several calls mostly name the same object: they share its permission attributes. A
            // single call checks the permissions without a cache, as a Read of one node does.
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes = null;
            if (count > 1)
            {
                PrepareValidationCache(methodsToCall, out uniqueNodesReadAttributes);
            }

            NodeHandle?[] handles = ArrayPool<NodeHandle?>.Shared.Rent(count);
            NodeState?[] nodes = ArrayPool<NodeState?>.Shared.Rent(count);
            MethodState?[] methods = ArrayPool<MethodState?>.Shared.Rent(count);
            ServiceResult[] errors = ArrayPool<ServiceResult>.Shared.Rent(count);
            var partition = OwnerPartition.Create(count);
            CallOperation[]? operations = null;
            OperationBatch<CallMethodRequest, CallMethodResult>? batch = null;
            try
            {
                for (int ii = 0; ii < count; ii++)
                {
                    // validate and route the request: the object is resolved once and the
                    // permissions are checked on what was resolved.
                    (ServiceResult error, IAsyncNodeManager? owner, NodeHandle? handle, NodeState? node, MethodState? method) = await RouteCallAsync(
                        context,
                        methodsToCall[ii],
                        uniqueNodesReadAttributes,
                        // without a cache the permission attributes are only read with permissionsOnly.
                        permissionsOnly: uniqueNodesReadAttributes == null,
                        cancellationToken).ConfigureAwait(false);

                    if (error.StatusCode == StatusCodes.BadNodeIdUnknown)
                    {
                        NodeManagerRoutingTable.RoutingSnapshot routing = GetRouting(context);
                        if (routing.VisibleNamespaceManagers.TryGetValue(
                            methodsToCall[ii].ObjectId.NamespaceIndex, out var namespaceManagers))
                        {
                            foreach (IAsyncNodeManager nodeManager in namespaceManagers)
                            {
                                if (!CanDispatchTo(routing, nodeManager, context.Execution.Readiness))
                                {
                                    error = StatusCodes.BadServerTooBusy;
                                    break;
                                }
                            }
                        }
                    }

                    if (ServiceResult.IsBad(error) || owner == null)
                    {
                        errors[ii] = error;

                        // Part 4 §6.5.9: a rejected call (for example Bad_UserAccessDenied)
                        // is a failed invocation and is audited like one. The call never
                        // reached the method, which owns the knowledge of which arguments are
                        // secret (private keys, passwords, credential secrets; Part 12 §7.10.3),
                        // so the input arguments are not copied into the audit event.
                        if (Server.Auditing)
                        {
                            Server.ReportAuditUpdateMethodEvent(
                                callAuditContext ??= Server.DefaultSystemContext.Copy(context),
                                methodsToCall[ii].ObjectId,
                                methodsToCall[ii].MethodId,
                                default,
                                "Method/Call",
                                errors[ii].StatusCode,
                                m_logger);
                        }

                        // add diagnostics if requested.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            (diagnosticInfos ??= new DiagnosticInfo[count])[ii] =
                                ServerUtils.CreateDiagnosticInfo(Server, context, errors[ii], m_logger)!;
                            diagnosticsExist = true;
                        }

                        continue;
                    }

                    handles[ii] = handle;
                    nodes[ii] = node;
                    methods[ii] = method;
                    partition.Assign(ii, owner);
                }

                // call each owner with the calls routed to it.
                if (partition.RoutedCount != 0)
                {
                    batch = OperationBatch<CallMethodRequest, CallMethodResult>.Rent(
                        methodsToCall, handles, nodes, results, errors, indexRanges: null, methods);
                    operations = partition.RentOperations<CallOperation>();
                    partition.BeginPlacement();
                    for (int ii = 0; ii < count; ii++)
                    {
                        if (partition.IsRouted(ii))
                        {
                            errors[ii] = s_nodeIdUnknown;
                            operations[partition.Place(ii)] = new CallOperation(batch, ii);
                        }
                    }

                    // a call whose results exceed the response byte budget is not executed:
                    // the response cannot be sent.
                    await partition.InvokeAsync(
                            operations,
                            (context, cancellationToken),
                            static (owner, slice, state) => state.context.Execution.ResponseBudgetExceeded
                                ? default
                                : owner.CallAsync(state.context, slice, state.cancellationToken))
                        .ConfigureAwait(false);
                }

                // a response that exceeds the response byte budget cannot be sent.
                if (context.Execution.ResponseBudgetExceeded)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadResponseTooLarge,
                        "The results of the Call exceed the response size limit.");
                }

                bool requiresSizing = false;
                for (int ii = 0; ii < count; ii++)
                {
                    // set an error code for calls that were not handled by their owner.
                    if (ReferenceEquals(errors[ii], s_nodeIdUnknown))
                    {
                        errors[ii] = StatusCodes.BadNodeIdUnknown;
                    }

                    results[ii] ??= new CallMethodResult();
                    // update the diagnostic info and ensure the status code in the result is the same as the error code.
                    if (errors[ii] != null && errors[ii].Code != StatusCodes.Good.Code)
                    {
                        results[ii].StatusCode = errors[ii].Code;
                    }
                    if (MethodCallResultBuilder.HasDiagnosticDetails(errors[ii]) &&
                        (context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        (diagnosticInfos ??= new DiagnosticInfo[count])[ii] =
                            ServerUtils.CreateDiagnosticInfo(Server, context, errors[ii], m_logger)!;
                        diagnosticsExist = true;
                    }
                    if (responseLimit >= 0 &&
                        ((partition.IsRouted(ii) && methods[ii]?.OnResponseBudgetFallback != null) ||
                        !results[ii].InputArgumentResults.IsEmpty || !results[ii].InputArgumentDiagnosticInfos.IsEmpty))
                    {
                        requiresSizing = true;
                    }
                }

                UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);
                ArrayOf<DiagnosticInfo> diagnostics = diagnosticInfos.ToArrayOf();
                if (responseLimit >= 0 &&
                    (requiresSizing || diagnosticInfos != null || context.Execution.CreatedStringTable?.Count > 0))
                {
                    MethodCallResultBuilder.FitResponse(
                        context, Server.MessageContext, responseLimit, results, methods, batch?.InlineCosts,
                        diagnostics, m_logger);
                }
                return (results, diagnostics);
            }
            finally
            {
                // every node manager call has completed: none of them uses the batch any more.
                batch?.Return();
                OwnerPartition.ReturnOperations(operations);
                partition.Return();
                ArrayPool<NodeHandle?>.Shared.Return(handles, clearArray: true);
                ArrayPool<NodeState?>.Shared.Return(nodes, clearArray: true);
                ArrayPool<MethodState?>.Shared.Return(methods, clearArray: true);
                ArrayPool<ServiceResult>.Shared.Return(errors, clearArray: true);
            }
        }

        /// <summary>
        /// Routes condition refresh requests to the node managers serving the event monitored items.
        /// </summary>
        internal async ValueTask ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
            IAsyncNodeManager[] activeNodeManagers = [.. GetRouting(context).VisibleNodeManagers];
            NotificationDispatchLease[] dispatches =
                m_eventSources.GetConditionRefreshDispatches(
                    activeNodeManagers,
                    monitoredItems);
            try
            {
                foreach (NotificationDispatchLease dispatch in dispatches)
                {
                    try
                    {
                        await dispatch.NodeManager
                            .ConditionRefreshAsync(
                                context,
                                dispatch.CreateRefreshTargets(context),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        m_logger.ErrorCallingConditionRefreshAsyncOnAsyncNodeManager(e);
                    }
                    finally
                    {
                        dispatch.Dispose();
                    }
                }
            }
            finally
            {
                NodeManagerEventSources.DisposeNotificationDispatches(dispatches);
            }
        }

        /// <summary>
        /// Validates and dispatches monitored-item creation, collecting created items and filter results.
        /// </summary>
        internal async ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            IList<IMonitoredItem> monitoredItems,
            bool createDurable,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
            await CreateMonitoredItemsCoreAsync(
                context,
                subscriptionId,
                publishingInterval,
                timestampsToReturn,
                itemsToCreate,
                errors,
                filterResults,
                monitoredItems,
                createDurable,
                cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask CreateMonitoredItemsCoreAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            IList<IMonitoredItem> monitoredItems,
            bool createDurable,
            CancellationToken cancellationToken)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            if (filterResults == null)
            {
                throw new ArgumentNullException(nameof(filterResults));
            }

            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }

            if (publishingInterval < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(publishingInterval));
            }

            if (timestampsToReturn is < TimestampsToReturn.Source or > TimestampsToReturn.Neither)
            {
                throw new ServiceResultException(StatusCodes.BadTimestampsToReturnInvalid);
            }

            IgnoreDataEncoding(itemsToCreate);
            int count = itemsToCreate.Count;
            bool validItems = false;
            bool[] done = new bool[count];
            var handles = new NodeHandle?[count];
            var nodes = new NodeState?[count];
            var partition = OwnerPartition.Create(count);
            MonitoredItemCreateOperation[]? operations = null;
            try
            {
                for (int ii = 0; ii < count; ii++)
                {
                    // validate and route the request: the node is resolved once, its
                    // permissions are checked on what was resolved.
                    (ServiceResult? error, IAsyncNodeManager? owner, NodeHandle? handle, NodeState? node) =
                        await ValidateAndRouteMonitoredItemCreateRequestAsync(context, itemsToCreate[ii], cancellationToken)
                            .ConfigureAwait(false);
                    errors[ii] = error!;

                    if (ServiceResult.IsBad(error))
                    {
                        done[ii] = true;
                        continue;
                    }

                    // found at least one valid item.
                    validItems = true;
                    if (owner != null && !IsEventMonitoredItem(itemsToCreate[ii]))
                    {
                        handles[ii] = handle;
                        nodes[ii] = node;
                        partition.Assign(ii, owner);
                    }
                }

                // call each node manager.
                if (!validItems)
                {
                    return;
                }

                var errorArray = new ServiceResult[count];
                var filterArray = new MonitoringFilterResult[count];
                var createdArray = new IMonitoredItem[count];
                try
                {
                    // create items for event filters.
                    await CreateMonitoredItemsForEventsAsync(
                            context,
                            subscriptionId,
                            publishingInterval,
                            timestampsToReturn,
                            itemsToCreate,
                            done,
                            errors,
                            filterResults,
                            monitoredItems,
                            createDurable,
                            m_monitoredItemIdFactory,
                            cancellationToken)
                        .ConfigureAwait(false);

                    cancellationToken.ThrowIfCancellationRequested();

                    // create items for data access: each owner receives its own items.
                    if (partition.RoutedCount != 0)
                    {
                        var batch = new OperationBatch<MonitoredItemCreateRequest, bool>(
                            itemsToCreate, handles, nodes, null, errorArray, filterArray, createdArray);
                        operations = partition.RentOperations<MonitoredItemCreateOperation>();
                        partition.BeginPlacement();
                        for (int ii = 0; ii < count; ii++)
                        {
                            if (partition.IsRouted(ii))
                            {
                                errorArray[ii] = s_nodeIdUnknown;
                                done[ii] = true;
                                operations[partition.Place(ii)] = new MonitoredItemCreateOperation(batch, ii);
                            }
                        }

                        await DispatchCreateToOwnersAsync(
                                partition,
                                operations,
                                context,
                                subscriptionId,
                                publishingInterval,
                                timestampsToReturn,
                                createDurable,
                                errorArray,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Completed items must still be transferred to the subscription. Only
                    // requests without an item or a prior failure become cancellation results,
                    // including routed items the cancellation kept from their owner.
                    for (int ii = 0; ii < count; ii++)
                    {
                        if (partition.IsRouted(ii))
                        {
                            if (createdArray[ii] is null &&
                                (errorArray[ii] is null ||
                                    ReferenceEquals(errorArray[ii], s_nodeIdUnknown) ||
                                    ServiceResult.IsGood(errorArray[ii])))
                            {
                                errorArray[ii] = StatusCodes.BadRequestCancelledByClient;
                            }
                            done[ii] = true;
                        }
                        else if (monitoredItems[ii] is null && ServiceResult.IsGood(errors[ii]))
                        {
                            errors[ii] = StatusCodes.BadRequestCancelledByClient;
                            done[ii] = true;
                        }
                    }
                }
                finally
                {
                    for (int ii = 0; ii < count; ii++)
                    {
                        if (partition.IsRouted(ii))
                        {
                            errors[ii] = errorArray[ii];
                            filterResults[ii] = filterArray[ii];
                            monitoredItems[ii] = createdArray[ii];
                        }
                    }
                }

                // fill results for unknown nodes.
                for (int ii = 0; ii < count; ii++)
                {
                    if (!done[ii])
                    {
                        errors[ii] = new ServiceResult(StatusCodes.BadNodeIdUnknown);
                    }
                }
            }
            finally
            {
                OwnerPartition.ReturnOperations(operations);
                partition.Return();
            }
        }

        /// <summary>
        /// Calls every owner with the monitored items routed to it. A failing owner fails the
        /// items it left alone; the other owners complete.
        /// </summary>
        private ValueTask DispatchCreateToOwnersAsync(
            OwnerPartition partition,
            MonitoredItemCreateOperation[] operations,
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            bool createDurable,
            ServiceResult[] errors,
            CancellationToken cancellationToken)
        {
            return partition.InvokeAsync(
                operations,
                (Dispatcher: this, context, subscriptionId, publishingInterval, timestampsToReturn, createDurable,
                    errors, cancellationToken),
                static async (owner, slice, state) =>
                {
                    try
                    {
                        await owner.CreateMonitoredItemsAsync(
                                state.context,
                                state.subscriptionId,
                                state.publishingInterval,
                                state.timestampsToReturn,
                                slice,
                                state.createDurable,
                                state.Dispatcher.m_monitoredItemIdFactory,
                                state.cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (state.cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        ServiceResult failure = state.Dispatcher.GetMonitoredItemDispatchFailure(owner, exception);
                        for (int ii = 0; ii < slice.Length; ii++)
                        {
                            int index = slice.Span[ii].Index;
                            if (ReferenceEquals(state.errors[index], s_nodeIdUnknown))
                            {
                                state.errors[index] = failure;
                            }
                        }
                    }
                });
        }

        /// <summary>
        /// Whether a create request is an event monitored item, which the master node
        /// manager creates: every event subscription requires an event filter.
        /// </summary>
        private static bool IsEventMonitoredItem(MonitoredItemCreateRequest itemToCreate)
        {
            return itemToCreate.RequestedParameters.Filter.TryGetValue(out EventFilter? _);
        }

        /// <summary>
        /// Validates a monitored-item create request like
        /// <see cref="ValidateMonitoredItemCreateRequestAsync"/> and routes it: the node is
        /// resolved once and its permissions are checked on what was resolved.
        /// </summary>
        private async ValueTask<(ServiceResult? Error, IAsyncNodeManager? Owner, NodeHandle? Handle, NodeState? Node)>
            ValidateAndRouteMonitoredItemCreateRequestAsync(
                OperationContext context,
                MonitoredItemCreateRequest item,
                CancellationToken cancellationToken)
        {
            // check for null structure.
            if (item == null)
            {
                return (new ServiceResult(StatusCodes.BadStructureMissing), null, null, null);
            }

            // validate read value id component. Validate also access rights and permissions
            ServiceResult? error = ReadValueId.Validate(item.ItemToMonitor);
            if (ServiceResult.IsBad(error))
            {
                return (error, null, null, null);
            }

            (error, IAsyncNodeManager? owner, NodeHandle? handle, NodeState? node) = await RouteAsync(
                    context,
                    item.ItemToMonitor.NodeId,
                    GetReadPermission(item.ItemToMonitor.AttributeId),
                    null,
                    true,
                    cancellationToken)
                .ConfigureAwait(false);

            if (ServiceResult.IsBad(error))
            {
                return (error, null, null, null);
            }

            // check for valid monitoring mode.
            if ((int)item.MonitoringMode is < 0 or > ((int)MonitoringMode.Reporting))
            {
                return (new ServiceResult(StatusCodes.BadMonitoringModeInvalid), null, null, null);
            }

            // check for null structure.
            MonitoringParameters attributes = item.RequestedParameters;

            error = NodeManagerRequestValidation.ValidateMonitoringAttributes(attributes);

            if (ServiceResult.IsBad(error))
            {
                return (error, null, null, null);
            }

            // check that no filter is specified for non-value attributes.
            if (item.ItemToMonitor.AttributeId is not Attributes.Value and not Attributes
                .EventNotifier)
            {
                if (!attributes.Filter.IsNull)
                {
                    return (new ServiceResult(StatusCodes.BadFilterNotAllowed), null, null, null);
                }
            }
            else
            {
                error = NodeManagerRequestValidation.ValidateMonitoringFilter(attributes.Filter);

                if (ServiceResult.IsBad(error))
                {
                    return (error, null, null, null);
                }
            }

            // passed basic validation.
            return (null, owner, handle, node);
        }

        /// <summary>
        /// Create monitored items for event subscriptions.
        /// </summary>
        private async ValueTask CreateMonitoredItemsForEventsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            bool[] done,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            IList<IMonitoredItem> monitoredItems,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < itemsToCreate.Count; ii++)
            {
                MonitoredItemCreateRequest itemToCreate = itemsToCreate[ii];

                if (!done[ii])
                {
                    // all event subscriptions required an event filter.
                    if (!itemToCreate.RequestedParameters.Filter.TryGetValue(out EventFilter? filter))
                    {
                        continue;
                    }

                    done[ii] = true;

                    // only the value attribute may be used with an event subscription.
                    if (itemToCreate.ItemToMonitor.AttributeId != Attributes.EventNotifier)
                    {
                        errors[ii] = StatusCodes.BadFilterNotAllowed;
                        continue;
                    }

                    // the index range parameter has no meaning for event subscriptions.
                    if (!string.IsNullOrEmpty(itemToCreate.ItemToMonitor.IndexRange))
                    {
                        errors[ii] = StatusCodes.BadIndexRangeInvalid;
                        continue;
                    }

                    // validate the event filter.
                    (ServiceResult? filterError, EventFilterResult? filterResult) = await ValidateEventFilterAsync(
                        context, filter!, cancellationToken).ConfigureAwait(false);
                    if (filterResult != null)
                    {
                        filterResults[ii] = filterResult;
                    }
                    if (filterError != null)
                    {
                        errors[ii] = filterError;
                        continue;
                    }

                    // check if a valid node.
                    (NodeHandle? handle, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
                        context, itemToCreate.ItemToMonitor.NodeId, cancellationToken)
                        .ConfigureAwait(false);

                    if (handle == null)
                    {
                        errors[ii] = StatusCodes.BadNodeIdUnknown;
                        continue;
                    }
                    NodeMetadata? nodeMetadata;
                    try
                    {
                        nodeMetadata = await nodeManager!.GetNodeMetadataAsync(
                            context,
                            handle,
                            BrowseResultMask.All,
                            cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (ServiceResultException exception)
                    {
                        errors[ii] = new ServiceResult(exception);
                        continue;
                    }

                    // no metadata means the node does not exist: refuse rather than
                    // create an item whose ReceiveEvents permission was never checked.
                    if (nodeMetadata == null)
                    {
                        errors[ii] = StatusCodes.BadNodeIdUnknown;
                        continue;
                    }

                    // only Objects and Views have the EventNotifier attribute (Part 3 5.5.1, 5.4).
                    if (nodeMetadata.NodeClass is not NodeClass.Object and
                        not NodeClass.View and
                        not NodeClass.Unspecified)
                    {
                        errors[ii] = StatusCodes.BadAttributeIdInvalid;
                        continue;
                    }

                    errors[ii] = NodeManagerRequestValidation.ValidateRolePermissions(
                        Server,
                        context,
                        nodeMetadata,
                        PermissionType.ReceiveEvents,
                        m_logger);

                    if (ServiceResult.IsBad(errors[ii]))
                    {
                        continue;
                    }

                    IEventMonitoredItem monitoredItem = Server.EventManager.CreateMonitoredItem(
                        context,
                        nodeManager,
                        handle,
                        subscriptionId,
                        monitoredItemIdFactory,
                        timestampsToReturn,
                        publishingInterval,
                        itemToCreate,
                        filter,
                        createDurable);

                    ArrayOf<IAsyncNodeManager> eventManagers = monitoredItem.MonitoringAllEvents
                        ? [.. m_nodeManagers.Revision.VisibleNodeManagers]
                        : [nodeManager];
                    ServiceResult error = await SubscribeCreatedEventMonitoredItemAsync(
                        context,
                        subscriptionId,
                        monitoredItem,
                        eventManagers,
                        cancellationToken).ConfigureAwait(false);
                    if (ServiceResult.IsBad(error))
                    {
                        errors[ii] = error;
                        continue;
                    }
                    monitoredItems[ii] = monitoredItem;
                    errors[ii] = StatusCodes.Good;
                }
            }
        }

        private async ValueTask<ServiceResult> SubscribeCreatedEventMonitoredItemAsync(
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            ArrayOf<IAsyncNodeManager> eventManagers,
            CancellationToken cancellationToken)
        {
            ServiceResult error = ServiceResult.Good;
            int lastAttempted = -1;
            try
            {
                for (int ii = 0; ii < eventManagers.Count; ii++)
                {
                    lastAttempted = ii;
                    error = await SetEventSubscriptionAsync(
                        eventManagers[ii], context, subscriptionId, monitoredItem, false, cancellationToken,
                        refreshExisting: false)
                        .ConfigureAwait(false) ??
                        ServiceResult.Good;
                    if (monitoredItem.MonitoringAllEvents &&
                        error.StatusCode == StatusCodes.BadNotSupported)
                    {
                        error = ServiceResult.Good;
                        continue;
                    }
                    if (ServiceResult.IsBad(error))
                    {
                        break;
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (lastAttempted >= 0)
                {
                    m_logger.NodeManagerThrewAnExceptionSubscribingToAll(
                        exception, eventManagers[lastAttempted].GetType().Name);
                }
                error = exception is ServiceResultException serviceFailure
                    ? new ServiceResult(serviceFailure)
                    : ServiceResult.Create(
                        exception,
                        exception is OperationCanceledException
                            ? StatusCodes.BadRequestCancelledByClient
                            : StatusCodes.BadUnexpectedError,
                        "Event source startup failed.");
            }
            if (!ServiceResult.IsBad(error))
            {
                return error;
            }

            // The subscription has not accepted ownership yet. Include the failing manager,
            // which may have subscribed some of its root notifiers before reporting failure.
            var compensationManagers = new List<IAsyncNodeManager>();
            for (int ii = 0; ii <= lastAttempted; ii++)
            {
                compensationManagers.Add(eventManagers[ii]);
            }
            if (monitoredItem.MonitoringAllEvents)
            {
                // A suspended callback can publish new owners that also observe this provisional event item.
                foreach (IAsyncNodeManager manager in m_nodeManagers)
                {
                    bool captured = false;
                    for (int ii = 0; ii < eventManagers.Count; ii++)
                    {
                        captured |= ReferenceEquals(manager, eventManagers[ii]);
                    }
                    if (!captured)
                    {
                        compensationManagers.Add(manager);
                    }
                }
            }
            Server.EventManager.DeleteMonitoredItem(monitoredItem.Id);
            var compensationFailures = new List<Exception>();
            try
            {
                for (int ii = compensationManagers.Count - 1; ii >= 0; ii--)
                {
                    try
                    {
                        ServiceResult result = await SetEventSubscriptionAsync(
                            compensationManagers[ii],
                            context,
                            subscriptionId,
                            monitoredItem,
                            true,
                            CancellationToken.None)
                            .ConfigureAwait(false);
                        if (ServiceResult.IsBad(result) &&
                            result.StatusCode != StatusCodes.BadNodeIdUnknown &&
                            result.StatusCode != StatusCodes.BadMonitoredItemIdInvalid &&
                            !(monitoredItem.MonitoringAllEvents && result.StatusCode == StatusCodes.BadNotSupported))
                        {
                            compensationFailures.Add(new ServiceResultException(result));
                        }
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        compensationFailures.Add(exception);
                    }
                }
            }
            finally
            {
                monitoredItem.Dispose();
            }
            if (compensationFailures.Count > 0)
            {
                compensationFailures.Insert(0, new ServiceResultException(error));
                return ServiceResult.Create(
                    new AggregateException(compensationFailures),
                    StatusCodes.BadUnexpectedError,
                    "Event subscription creation and compensation both failed.");
            }
            if (error.StatusCode == StatusCodes.BadRequestCancelledByClient)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            return error;
        }

        /// <summary>
        /// Restores one manager's all-events binding through the generation binding records.
        /// </summary>
        private async ValueTask RestoreAllEventsSubscriptionAsync(
            IAsyncNodeManager manager,
            IEventMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            using var eventContext = new OperationContext(monitoredItem);
            await SetEventSubscriptionAsync(
                manager, eventContext, monitoredItem.SubscriptionId, monitoredItem, false, cancellationToken)
                .ConfigureAwait(false);
        }

        private ValueTask<ServiceResult> SetEventSubscriptionAsync(
            IAsyncNodeManager nodeManager,
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken,
            bool refreshExisting = true)
        {
            if (!monitoredItem.MonitoringAllEvents)
            {
                if (monitoredItem.ManagerHandle is not { } handle)
                {
                    return new ValueTask<ServiceResult>(
                        unsubscribe ? ServiceResult.Good : StatusCodes.BadNodeIdUnknown);
                }
                return nodeManager.SubscribeToEventsAsync(
                    context, handle, subscriptionId, monitoredItem, unsubscribe, cancellationToken);
            }
            if (!m_nodeManagers.Revision.TryGetGeneration(nodeManager, out NodeManagerGeneration? generation))
            {
                if (!unsubscribe || !m_nodeManagers.Generations.TryGet(nodeManager, out generation))
                {
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                }
            }

            // A release targets only the generation's recorded binding: a failed bind already
            // released itself, and an unrecorded manager holds nothing for this item.
            if (unsubscribe && !generation!.EventBindings.ContainsKey(monitoredItem))
            {
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            }
            if (unsubscribe)
            {
                return m_eventSources.GenerationReconciler.ChangeAllEventsSubscriptionAsync(
                    generation!,
                    monitoredItem,
                    (remove, binding, ct) => AllEventsSubscriptionDispatch.SubscribeToAllEventsAsync(
                        nodeManager, context, subscriptionId, monitoredItem, remove, binding, ct),
                    unsubscribe: true,
                    cancellationToken);
            }
            if (!generation!.Gate.TryEnter(out int stripe))
            {
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            }
            return SubscribeAllEventsWithAdmissionAsync(
                generation!,
                stripe,
                context,
                subscriptionId,
                monitoredItem,
                refreshExisting,
                cancellationToken);
        }

        /// <summary>
        /// Keeps the exact live generation admitted while its recorded all-events binding changes.
        /// </summary>
        private async ValueTask<ServiceResult> SubscribeAllEventsWithAdmissionAsync(
            NodeManagerGeneration generation,
            int stripe,
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool refreshExisting,
            CancellationToken cancellationToken)
        {
            try
            {
                return await m_eventSources.GenerationReconciler.ChangeAllEventsSubscriptionAsync(
                    generation,
                    monitoredItem,
                    (remove, binding, ct) => AllEventsSubscriptionDispatch.SubscribeToAllEventsAsync(
                        generation.NodeManager, context, subscriptionId, monitoredItem, remove, binding, ct),
                    unsubscribe: false,
                    cancellationToken,
                    refreshExisting: refreshExisting).ConfigureAwait(false);
            }
            finally
            {
                generation.Gate.Exit(stripe);
            }
        }

        /// <summary>
        /// Restores persisted monitored items and their queues during server startup.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="itemsToRestore"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"></exception>
        internal async ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            if (itemsToRestore == null)
            {
                throw new ArgumentNullException(nameof(itemsToRestore));
            }

            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }

            if (Server.IsRunning)
            {
                throw new InvalidOperationException(
                    "Subscription restore can only occur on startup");
            }

            // Pre-hydrate monitored-item data/event queues from an asynchronous subscription
            // store so a networked store (e.g. a high-availability mirror) can restore queued
            // values on the synchronous monitored-item creation path
            // (OPCFoundation/UA-.NETStandard#3939).
            await PreHydrateMonitoredItemQueuesAsync(itemsToRestore, cancellationToken)
                .ConfigureAwait(false);

            for (int ii = 0; ii < itemsToRestore.Count; ii++)
            {
                IStoredMonitoredItem storedItem = itemsToRestore[ii];

                // an item stored before the data encoding was ignored can still have one.
                storedItem.Encoding = QualifiedName.Null;
                if (storedItem is not IStoredMonitoredItemInvalidation { IsTerminal: true })
                {
                    continue;
                }
                IMonitoredItemGenerationBinding monitoredItem = MonitoredItem.RestoreUnresolved(Server, storedItem);
                monitoredItem.Invalidate(terminal: true);
                monitoredItems[ii] = monitoredItem;
                storedItem.IsRestored = true;
            }

            // create items for event filters.
            await RestoreMonitoredItemsForEventsAsync(itemsToRestore, monitoredItems, cancellationToken)
                .ConfigureAwait(false);

            // create items for data access.
            foreach (IAsyncNodeManager nodeManager in m_nodeManagers)
            {
                await nodeManager.RestoreMonitoredItemsAsync(
                        itemsToRestore,
                        monitoredItems,
                        savedOwnerIdentity,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            for (int ii = 0; ii < itemsToRestore.Count; ii++)
            {
                IStoredMonitoredItem storedItem = itemsToRestore[ii];
                if (storedItem.IsRestored ||
                    (storedItem.TypeMask & MonitoredItemTypeMask.DataChange) == 0)
                {
                    continue;
                }

                IMonitoredItemGenerationBinding monitoredItem = MonitoredItem.RestoreUnresolved(Server, storedItem);
                monitoredItem.Invalidate(terminal: false);
                storedItem.IsRestored = true;
                monitoredItems[ii] = monitoredItem;
            }

            if (itemsToRestore.Count > 0)
            {
                m_monitoredItemIdFactory.SetStartValue(itemsToRestore.Max(i => i.Id));
            }
        }

        /// <summary>
        /// Loads persisted data-change and event queues before monitored-item restoration consumes them.
        /// </summary>
        internal async ValueTask PreHydrateMonitoredItemQueuesAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            CancellationToken cancellationToken)
        {
            ISubscriptionStore? subscriptionStore = Server.SubscriptionStore;
            if (subscriptionStore == null)
            {
                return;
            }

            foreach (IStoredMonitoredItem item in itemsToRestore)
            {
                try
                {
                    if ((item.TypeMask & MonitoredItemTypeMask.DataChange) != 0)
                    {
                        if (item.QueueSize > 1 || item.IsDurable)
                        {
                            item.RestoredDataChangeQueue = await subscriptionStore
                                .RestoreDataChangeMonitoredItemQueueAsync(item.Id, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                    else if ((item.TypeMask & MonitoredItemTypeMask.Events) != 0)
                    {
                        item.RestoredEventQueue = await subscriptionStore
                            .RestoreEventMonitoredItemQueueAsync(item.Id, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    m_logger.FailedToPreHydrateQueueForMonitored(ex, item.Id);
                }
            }
        }

        /// <summary>
        /// Restore monitored items for event subscriptions.
        /// </summary>
        private async ValueTask RestoreMonitoredItemsForEventsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < itemsToRestore.Count; ii++)
            {
                IStoredMonitoredItem item = itemsToRestore[ii];

                if (!item.IsRestored)
                {
                    // all event subscriptions required an event filter.
                    if (item.OriginalFilter is not EventFilter)
                    {
                        continue;
                    }

                    item.IsRestored = true;

                    // check if a valid node.
                    (NodeHandle? handle, IAsyncNodeManager? nodeManager) = await GetLiveManagerHandleAsync(item.NodeId, cancellationToken)
                        .ConfigureAwait(false);

                    if (handle == null)
                    {
                        continue;
                    }

                    IEventMonitoredItem monitoredItem = Server.EventManager.RestoreMonitoredItem(
                        nodeManager!,
                        handle,
                        item);

                    // The result list owns the item from here on, so that a restore that
                    // fails or is cancelled while subscribing releases it.
                    monitoredItems[ii] = monitoredItem;

                    // subscribe to all node managers.
                    if (item.NodeId == Objects.Server)
                    {
                        foreach (IAsyncNodeManager manager in m_nodeManagers)
                        {
                            try
                            {
                                await RestoreAllEventsSubscriptionAsync(manager, monitoredItem, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception e)
                            {
                                m_logger.NodeManagerThrewAnExceptionSubscribingToAll(e, manager.GetType().Name);
                            }
                        }
                    }
                    // only subscribe to the node manager that owns the node.
                    else
                    {
                        using var eventContext = new OperationContext(monitoredItem);
                        ServiceResult error = await nodeManager!.SubscribeToEventsAsync(
                                eventContext,
                                handle,
                                monitoredItem.SubscriptionId,
                                monitoredItem,
                                false,
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (ServiceResult.IsBad(error))
                        {
                            // The subscription does not take the item, so nothing
                            // else releases it and its queues.
                            monitoredItems[ii] = null!;
                            Server.EventManager.DeleteMonitoredItem(monitoredItem.Id);
                            monitoredItem.Dispose();
                            continue;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Validates monitored-item modifications and dispatches them to the items' owning node managers.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        internal async ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            IList<IMonitoredItem> monitoredItems,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);

            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }

            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            if (filterResults == null)
            {
                throw new ArgumentNullException(nameof(filterResults));
            }

            if (timestampsToReturn is < TimestampsToReturn.Source or > TimestampsToReturn.Neither)
            {
                throw new ServiceResultException(StatusCodes.BadTimestampsToReturnInvalid);
            }

            bool validItems = false;
            bool[] done = new bool[itemsToModify.Count];

            for (int ii = 0; ii < itemsToModify.Count; ii++)
            {
                // check for errors.
                if (ServiceResult.IsBad(errors[ii]) || monitoredItems[ii] == null)
                {
                    done[ii] = true;
                    continue;
                }

                // validate request parameters.
                errors[ii] = NodeManagerRequestValidation.ValidateMonitoredItemModifyRequest(itemsToModify[ii])!;

                if (ServiceResult.IsBad(errors[ii]))
                {
                    done[ii] = true;
                    continue;
                }

                if (MonitoredItemBinding.IsDetached(
                        monitoredItems[ii], out IMonitoredItemGenerationBinding? unresolved) &&
                    (unresolved.MonitoredItemType & MonitoredItemTypeMask.DataChange) != 0)
                {
                    done[ii] = true;
                    cancellationToken.ThrowIfCancellationRequested();
                    (ServiceResult? error, MonitoringFilterResult? result) =
                        unresolved.ModifyUnresolvedAttributes(
                            context, timestampsToReturn, itemsToModify[ii], m_configuration);
                    errors[ii] = error!;
                    filterResults[ii] = result!;
                    continue;
                }

                // found at least one valid item.
                validItems = true;
            }

            // call each node manager.
            if (validItems)
            {
                // modify items for event filters.
                await ModifyMonitoredItemsForEventsAsync(
                        context,
                        timestampsToReturn,
                        monitoredItems,
                        itemsToModify,
                        done,
                        errors,
                        filterResults,
                        cancellationToken)
                    .ConfigureAwait(false);

                // let each owning node manager modify the items it created. Data monitored
                // items are dispatched to their recorded owning NodeManager (grouped by
                // owner) rather than to visible routing-table managers only, so items still
                // owned by a shadow-retired generation are handled by that generation.
                List<(IAsyncNodeManager Owner, List<int> Indices)>? owners =
                    GroupDataMonitoredItemsByOwner(monitoredItems, done);
                if (owners is not null)
                {
                    var errorArray = new ServiceResult[itemsToModify.Count];
                    var filterArray = new MonitoringFilterResult[itemsToModify.Count];
                    var batch = new OperationBatch<MonitoredItemModifyRequest, bool>(
                        itemsToModify, null, null, null, errorArray, filterArray, monitoredItems);
                    PresetOwnedErrors(owners, errorArray, s_monitoredItemIdInvalid, done);
                    try
                    {
                        await DispatchToOwnersAsync(
                            owners,
                            batch,
                            static (batch, index) => new MonitoredItemModifyOperation(batch, index),
                            (owner, operations) => owner.ModifyMonitoredItemsAsync(
                                context, timestampsToReturn, operations, cancellationToken),
                            (owner, indices, exception) => MapOwnerFailure(owner, indices, exception, errorArray),
                            rethrowCancellation: true,
                            cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        foreach ((IAsyncNodeManager _, List<int> indices) in owners)
                        {
                            foreach (int ii in indices)
                            {
                                errors[ii] = errorArray[ii];
                                filterResults[ii] = filterArray[ii];
                            }
                        }
                    }
                }

                // update results.
                for (int ii = 0; ii < errors.Count; ii++)
                {
                    if (!done[ii])
                    {
                        errors[ii] = new ServiceResult(StatusCodes.BadMonitoredItemIdInvalid);
                    }
                }
            }
        }

        /// <summary>
        /// Modify monitored items for event subscriptions.
        /// </summary>
        private async ValueTask ModifyMonitoredItemsForEventsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            IList<IMonitoredItem> monitoredItems,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            bool[] done,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < itemsToModify.Count; ii++)
            {
                if (done[ii])
                {
                    continue;
                }

                // all event subscriptions are handled by the event manager.
                if (monitoredItems[ii]?.EventItem is not { } monitoredItem ||
                    (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) == 0)
                {
                    continue;
                }

                MonitoredItemModifyRequest itemToModify = itemsToModify[ii];
                done[ii] = true;

                // all event subscriptions required an event filter.
                if (itemToModify.RequestedParameters.Filter.IsNull ||
                    !itemToModify.RequestedParameters.Filter.TryGetValue(out EventFilter? filter))
                {
                    errors[ii] = StatusCodes.BadMonitoredItemFilterInvalid;
                    continue;
                }

                // validate the event filter.
                (ServiceResult? filterError, EventFilterResult? filterResult) = await ValidateEventFilterAsync(
                    context, filter!, cancellationToken).ConfigureAwait(false);
                if (filterResult != null)
                {
                    filterResults[ii] = filterResult;
                }
                if (filterError != null)
                {
                    errors[ii] = filterError;
                    continue;
                }

                // Re-subscribe before committing the new parameters: a Bad operation result
                // means the item was not modified (Part 4 §5.13.3), so the item must keep its
                // previous filter when the owner rejects the subscription or the request is
                // cancelled. Re-subscribing an already subscribed item does not depend on the
                // item's parameters.
                ServiceResult subscriptionResult = ServiceResult.Good;
                if ((monitoredItem.MonitoredItemType & MonitoredItemTypeMask.AllEvents) != 0)
                {
                    IAsyncNodeManager[] activeNodeManagers = [.. GetRouting(context).VisibleNodeManagers];
                    NotificationDispatchLease[] dispatches =
                        m_eventSources.GetAllEventNotificationDispatches(
                            activeNodeManagers);
                    try
                    {
                        foreach (NotificationDispatchLease dispatch in dispatches)
                        {
                            ServiceResult ownerResult = await DispatchEventSubscriptionAsync(
                                dispatch.NodeManager,
                                monitoredItem,
                                (unsubscribe, binding, ct) => AllEventsSubscriptionDispatch.SubscribeToAllEventsAsync(
                                    dispatch.NodeManager,
                                    context,
                                    monitoredItem.SubscriptionId,
                                    monitoredItem,
                                    unsubscribe,
                                    binding,
                                    ct),
                                allEvents: true,
                                unsubscribe: false,
                                cancellationToken).ConfigureAwait(false);
                            if (ServiceResult.IsBad(ownerResult) && ServiceResult.IsGood(subscriptionResult))
                            {
                                subscriptionResult = ownerResult;
                            }
                        }
                    }
                    finally
                    {
                        NodeManagerEventSources.DisposeNotificationDispatches(dispatches);
                    }
                }
                // only subscribe to the node manager that owns the node.
                else if (!MonitoredItemBinding.IsDetached(monitoredItem))
                {
                    if (monitoredItem.NodeManager is { } owner && monitoredItem.ManagerHandle is { } handle)
                    {
                        subscriptionResult = await DispatchEventSubscriptionAsync(
                            owner,
                            monitoredItem,
                            (unsubscribe, _, ct) => owner.SubscribeToEventsAsync(
                                context, handle, monitoredItem.SubscriptionId, monitoredItem, unsubscribe, ct),
                            allEvents: false,
                            unsubscribe: false,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        subscriptionResult = StatusCodes.BadNodeIdUnknown;
                    }
                }

                if (ServiceResult.IsBad(subscriptionResult))
                {
                    errors[ii] = subscriptionResult;
                    filterResults[ii] = null!;
                    continue;
                }

                // a node manager may complete after the request was cancelled: the item then
                // stays unmodified and the cancellation propagates.
                cancellationToken.ThrowIfCancellationRequested();

                // commit the new parameters.
                try
                {
                    Server.EventManager.ModifyMonitoredItem(
                        context, monitoredItem, timestampsToReturn, itemToModify, filter);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    errors[ii] = GetMonitoredItemDispatchFailure(monitoredItem.NodeManager, failure);
                    filterResults[ii] = null!;
                    continue;
                }

                errors[ii] = subscriptionResult;
            }
        }

        /// <summary>
        /// Prepares monitored-item transfers and commits any requested initial-value delivery.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal async ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            IList<IMonitoredItem> monitoredItems,
            IList<ServiceResult> errors,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);
            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }
            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            IMonitoredItemTransferTransaction transaction =
                await PrepareMonitoredItemsTransferAsync(
                    context,
                    sendInitialValues,
                    monitoredItems,
                    errors,
                    transferOptions,
                    cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            if (transferOptions.Committed == null)
            {
                // the caller does not tell when it commits the transfer.
                await transaction.NotifyCommittedAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Prepares owner-specific transfers while deferring requested initial-value delivery until commit.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="destinationContext"/> is <c>null</c>.</exception>
        internal async ValueTask<IMonitoredItemTransferTransaction>
            PrepareMonitoredItemsTransferAsync(
                OperationContext destinationContext,
                bool sendInitialValues,
                IList<IMonitoredItem> monitoredItems,
                IList<ServiceResult> errors,
                MonitoredItemTransferOptions transferOptions,
                CancellationToken cancellationToken)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(destinationContext);
            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }
            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            bool[] done = new bool[monitoredItems.Count];
            var effectiveTransferOptions = new MonitoredItemTransferOptions
            {
                DeferInitialValues = sendInitialValues ||
                    transferOptions.DeferInitialValues,
                Committed = transferOptions.Committed ?? [],
                KeepsSession = transferOptions.Committed == null
            };

            // preset results for unknown nodes
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                IMonitoredItem? monitoredItem = monitoredItems[ii];
                bool isDetached = MonitoredItemBinding.IsDetached(monitoredItem);
                done[ii] = monitoredItem == null || isDetached;
                errors[ii] = isDetached
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadMonitoredItemIdInvalid);
            }

            List<(IAsyncNodeManager Owner, List<int> Indices)>? owners =
                GroupDataMonitoredItemsByOwner(monitoredItems, done);
            if (owners is not null)
            {
                var errorArray = new ServiceResult[monitoredItems.Count];
                var batch = new OperationBatch<IMonitoredItem, bool>(
                    default, null, null, null, errorArray, null, monitoredItems);
                PresetOwnedErrors(owners, errorArray, s_monitoredItemIdInvalid, done);
                try
                {
                    await DispatchToOwnersAsync(
                        owners,
                        batch,
                        static (batch, index) => new MonitoredItemOperation(batch, index),
                        (owner, operations) => owner.TransferMonitoredItemsAsync(
                            destinationContext,
                            sendInitialValues,
                            operations,
                            effectiveTransferOptions,
                            cancellationToken),
                        (owner, indices, transferError) =>
                        {
                            m_logger.MonitoredItemTransferFailedForNodeManager(
                                transferError,
                                owner.GetType().Name);
                            foreach (int ii in indices)
                            {
                                errorArray[ii] = ServiceResult.Create(
                                    transferError,
                                    StatusCodes.BadUnexpectedError,
                                    string.Empty);
                            }
                        },
                        rethrowCancellation: false,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    CopyOwnedErrors(owners, errorArray, errors);
                }
            }

            return new MonitoredItemTransferTransaction(
                sendInitialValues,
                monitoredItems,
                errors,
                effectiveTransferOptions);
        }

        private sealed class MonitoredItemTransferTransaction :
            IMonitoredItemTransferTransaction
        {
            public MonitoredItemTransferTransaction(
                bool sendInitialValues,
                IList<IMonitoredItem> monitoredItems,
                IList<ServiceResult> errors,
                MonitoredItemTransferOptions options)
            {
                m_sendInitialValues = sendInitialValues;
                m_monitoredItems = monitoredItems;
                m_errors = errors;
                m_options = options;
            }

            public ValueTask NotifyCommittedAsync(CancellationToken cancellationToken)
            {
                return m_options.NotifyCommittedAsync(cancellationToken);
            }

            public void Commit()
            {
                if (Interlocked.CompareExchange(ref m_state, 1, 0) != 0)
                {
                    throw new InvalidOperationException("The monitored-item transfer is no longer pending.");
                }

                if (!m_sendInitialValues)
                {
                    return;
                }

                for (int ii = 0; ii < m_monitoredItems.Count; ii++)
                {
                    IMonitoredItem? monitoredItem = m_monitoredItems[ii];
                    if (monitoredItem == null || ServiceResult.IsBad(m_errors[ii]))
                    {
                        continue;
                    }
                    if (MonitoredItemBinding.IsDetached(
                        monitoredItem, out IMonitoredItemGenerationBinding? detachedMonitoredItem))
                    {
                        detachedMonitoredItem.EnsureLostNodeNotification();
                    }
                    else
                    {
                        monitoredItem.SetupResendDataTrigger();
                    }
                }
            }

            private readonly bool m_sendInitialValues;
            private readonly IList<IMonitoredItem> m_monitoredItems;
            private readonly IList<ServiceResult> m_errors;
            private readonly MonitoredItemTransferOptions m_options;
            private int m_state;
        }

        /// <summary>
        /// Deletes monitored items through their owning node managers and handles detached items locally.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal async ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            IList<IMonitoredItem> itemsToDelete,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);

            if (itemsToDelete == null)
            {
                throw new ArgumentNullException(nameof(itemsToDelete));
            }

            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            bool[] done = new bool[itemsToDelete.Count];

            for (int ii = 0; ii < itemsToDelete.Count; ii++)
            {
                IMonitoredItem? monitoredItem = itemsToDelete[ii];
                bool isDetached = MonitoredItemBinding.IsDetached(monitoredItem);
                done[ii] =
                    ServiceResult.IsBad(errors[ii]) ||
                    monitoredItem == null ||
                    isDetached;
                if (isDetached && monitoredItem is not null && ServiceResult.IsGood(errors[ii]))
                {
                    errors[ii] = ServiceResult.Good;
                    if ((monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0)
                    {
                        Server.EventManager.DeleteMonitoredItem(monitoredItem.Id);
                    }
                }
            }

            // delete items for event filters.
            await DeleteMonitoredItemsForEventsAsync(
                    context,
                    subscriptionId,
                    itemsToDelete,
                    done,
                    errors,
                    cancellationToken)
                .ConfigureAwait(false);

            // call each owning node manager. Data monitored items are dispatched to their
            // recorded owning NodeManager (grouped by owner) so items owned by a
            // shadow-retired generation are deleted by that generation, draining it.
            List<(IAsyncNodeManager Owner, List<int> Indices)>? owners =
                GroupDataMonitoredItemsByOwner(itemsToDelete, done);
            if (owners is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var errorArray = new ServiceResult[itemsToDelete.Count];
                var batch = new OperationBatch<IMonitoredItem, bool>(
                    default, null, null, null, errorArray, null, itemsToDelete);
                PresetOwnedErrors(owners, errorArray, s_monitoredItemIdInvalid, done);
                try
                {
                    await DispatchToOwnersAsync(
                        owners,
                        batch,
                        static (batch, index) => new MonitoredItemOperation(batch, index),
                        (owner, operations) => owner.DeleteMonitoredItemsAsync(
                            context, operations, cancellationToken),
                        (owner, indices, exception) => MapOwnerFailure(owner, indices, exception, errorArray),
                        rethrowCancellation: true,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    foreach ((IAsyncNodeManager owner, List<int> indices) in owners)
                    {
                        foreach (int ii in indices)
                        {
                            // The owner is read from each item before the NodeManager takes its
                            // monitored-item lock, so a lifecycle handoff (Replace or Remove) can
                            // release the item's source in between. The subscription has already
                            // removed the item, and the handoff releases a removed item instead of
                            // adopting it, so such an item counts as deleted.
                            if (errorArray[ii].StatusCode == StatusCodes.BadMonitoredItemIdInvalid &&
                                itemsToDelete[ii]?.IsRemoved == true &&
                                !ReferenceEquals(itemsToDelete[ii].NodeManager, owner))
                            {
                                errorArray[ii] = ServiceResult.Good;
                            }
                            errors[ii] = errorArray[ii];
                        }
                    }
                    NotifyRetiredOwners(owners);
                }
            }

            // fill results for unknown nodes.
            for (int ii = 0; ii < errors.Count; ii++)
            {
                // Retirement can release the native source after the initial detached check.
                // A subscription that already withdrew this item cannot bind it to a new source.
                if (itemsToDelete[ii]?.IsRemoved == true &&
                    MonitoredItemBinding.IsDetached(itemsToDelete[ii]) &&
                    (itemsToDelete[ii].MonitoredItemType & MonitoredItemTypeMask.Events) == 0 &&
                    (ServiceResult.IsGood(errors[ii]) || errors[ii].StatusCode == StatusCodes.BadMonitoredItemIdInvalid))
                {
                    errors[ii] = ServiceResult.Good;
                    continue;
                }
                if (!done[ii])
                {
                    errors[ii] = StatusCodes.BadMonitoredItemIdInvalid;
                }
            }
        }

        /// <summary>
        /// Delete monitored items for event subscriptions.
        /// </summary>
        private async ValueTask DeleteMonitoredItemsForEventsAsync(
            OperationContext context,
            uint subscriptionId,
            IList<IMonitoredItem> monitoredItems,
            bool[] done,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            bool retiredGenerationDrained = false;
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                if (done[ii])
                {
                    continue;
                }

                // all event subscriptions are handled by the event manager.
                if (monitoredItems[ii]?.EventItem is not { } monitoredItem ||
                    (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) == 0)
                {
                    continue;
                }

                IAsyncNodeManager? owningNodeManager = monitoredItem.NodeManager;
                NodeHandle? sourceHandle = monitoredItem.ManagerHandle;
                done[ii] = true;
                ServiceResult result = ServiceResult.Good;

                cancellationToken.ThrowIfCancellationRequested();
                // Once withdrawn, finish the release sweep even if the caller cancels during a callback.
                // A nested publication must not bind an item whose unsubscribe callbacks have already started.
                Server.EventManager.DeleteMonitoredItem(monitoredItem.Id);
                NotificationDispatchLease[]? dispatches = null;
                try
                {
                    // unsubscribe to all node managers.
                    if ((monitoredItem.MonitoredItemType & MonitoredItemTypeMask.AllEvents) != 0)
                    {
                        dispatches = m_eventSources.GetAllEventUnsubscribeDispatches();
                        foreach (NotificationDispatchLease dispatch in dispatches)
                        {
                            ServiceResult unsubscribe = await DispatchEventSubscriptionAsync(
                                dispatch.NodeManager,
                                monitoredItem,
                                (remove, binding, ct) => AllEventsSubscriptionDispatch.SubscribeToAllEventsAsync(
                                    dispatch.NodeManager,
                                    context,
                                    subscriptionId,
                                    monitoredItem,
                                    remove,
                                    binding,
                                    ct),
                                allEvents: true,
                                unsubscribe: true,
                                CancellationToken.None)
                                .ConfigureAwait(false);
                            if (ServiceResult.IsBad(unsubscribe) && ServiceResult.IsGood(result))
                            {
                                result = unsubscribe;
                            }
                        }
                        foreach (NodeManagerGeneration retiring in m_eventSources.RetiringEventGenerations)
                        {
                            if (!retiring.EventBindings.ContainsKey(monitoredItem))
                            {
                                continue;
                            }
                            ServiceResult unsubscribe = await ReleaseRetiringEventBindingAsync(
                                context, subscriptionId, retiring, monitoredItem, CancellationToken.None)
                                .ConfigureAwait(false);
                            if (ServiceResult.IsBad(unsubscribe) && ServiceResult.IsGood(result))
                            {
                                result = unsubscribe;
                            }
                            retiredGenerationDrained = true;
                        }
                    }
                    // only unsubscribe to the node manager that owns the node.
                    else if (owningNodeManager is not null && sourceHandle is not null)
                    {
                        result = await DispatchEventSubscriptionAsync(
                            owningNodeManager,
                            monitoredItem,
                            (unsubscribe, _, ct) => owningNodeManager.SubscribeToEventsAsync(
                                context, sourceHandle, subscriptionId, monitoredItem, unsubscribe, ct),
                            allEvents: false,
                            unsubscribe: true,
                            CancellationToken.None).ConfigureAwait(false);
                    }

                    retiredGenerationDrained |= owningNodeManager is not null &&
                        !m_nodeManagers.Contains(owningNodeManager);

                    // success.
                    errors[ii] = result;
                }
                finally
                {
                    if (dispatches is not null)
                    {
                        NodeManagerEventSources.DisposeNotificationDispatches(dispatches);
                    }
                }
            }

            if (retiredGenerationDrained)
            {
                m_eventSources.NotifyRetiredGenerationDrainObserver();
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Updates monitoring modes through the items' owning node managers or detached-item handlers.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal async ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            IList<IMonitoredItem> itemsToModify,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            using RequestExecutionState.RoutingScope requestRouting = CaptureRouting(context);

            if (itemsToModify == null)
            {
                throw new ArgumentNullException(nameof(itemsToModify));
            }

            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            // call each node manager.
            bool[] done = new bool[itemsToModify.Count];

            for (int ii = 0; ii < itemsToModify.Count; ii++)
            {
                IMonitoredItem? monitoredItem = itemsToModify[ii];
                bool isDetached = MonitoredItemBinding.IsDetached(monitoredItem);
                done[ii] =
                    ServiceResult.IsBad(errors[ii]) ||
                    monitoredItem == null ||
                    isDetached;
                if (isDetached && monitoredItem is not null && ServiceResult.IsGood(errors[ii]))
                {
                    MonitoringMode previousMode =
                        monitoredItem.SetMonitoringMode(monitoringMode);
                    if (monitoringMode == MonitoringMode.Reporting &&
                        previousMode != MonitoringMode.Reporting)
                    {
                        MonitoredItemBinding.Get(monitoredItem).EnsureLostNodeNotification();
                    }
                    errors[ii] = ServiceResult.Good;
                }
            }

            // delete items for event filters.
            SetMonitoringModeForEvents(
                context,
                monitoringMode,
                itemsToModify,
                done,
                errors,
                cancellationToken);

            // set the monitoring mode on each owning node manager. Data monitored items are
            // dispatched to their recorded owning NodeManager (grouped by owner) so items
            // owned by a shadow-retired generation are handled by that generation.
            List<(IAsyncNodeManager Owner, List<int> Indices)>? owners =
                GroupDataMonitoredItemsByOwner(itemsToModify, done);
            if (owners is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var errorArray = new ServiceResult[itemsToModify.Count];
                var batch = new OperationBatch<IMonitoredItem, bool>(
                    default, null, null, null, errorArray, null, itemsToModify);
                PresetOwnedErrors(owners, errorArray, s_monitoredItemIdInvalid, done);
                try
                {
                    await DispatchToOwnersAsync(
                        owners,
                        batch,
                        static (batch, index) => new MonitoredItemOperation(batch, index),
                        (owner, operations) => owner.SetMonitoringModeAsync(
                            context, monitoringMode, operations, cancellationToken),
                        (owner, indices, exception) => MapOwnerFailure(owner, indices, exception, errorArray),
                        rethrowCancellation: true,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    CopyOwnedErrors(owners, errorArray, errors);
                }
            }

            // fill results for unknown nodes.
            for (int ii = 0; ii < errors.Count; ii++)
            {
                if (!done[ii])
                {
                    errors[ii] = StatusCodes.BadMonitoredItemIdInvalid;
                }
            }
        }

        /// <summary>
        /// Delete monitored items for event subscriptions.
        /// </summary>
        private void SetMonitoringModeForEvents(
            OperationContext context,
            MonitoringMode monitoringMode,
            IList<IMonitoredItem> monitoredItems,
            bool[] done,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                if (done[ii])
                {
                    continue;
                }

                // all event subscriptions are handled by the event manager.
                if (monitoredItems[ii]?.EventItem is not { } monitoredItem ||
                    (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) == 0)
                {
                    continue;
                }

                done[ii] = true;

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    monitoredItem.SetMonitoringMode(monitoringMode);
                    errors[ii] = StatusCodes.Good;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors[ii] = GetMonitoredItemDispatchFailure(monitoredItem.NodeManager, ex);
                }
            }
        }

        /// <summary>
        /// Groups the data monitored items that are not done by their recorded owning
        /// NodeManager (by reference), preserving the original index of each item. Event
        /// items, items already handled (done) and unknown (null) items are skipped.
        /// </summary>
        private static List<(IAsyncNodeManager Owner, List<int> Indices)>?
            GroupDataMonitoredItemsByOwner(
                IList<IMonitoredItem> monitoredItems,
                bool[] done)
        {
            List<(IAsyncNodeManager Owner, List<int> Indices)>? owners = null;
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                if (done[ii] || monitoredItems[ii] == null)
                {
                    continue;
                }

                IAsyncNodeManager? owner = monitoredItems[ii].NodeManager;
                if (owner is null)
                {
                    continue;
                }

                owners ??= [];
                int group = -1;
                for (int jj = 0; jj < owners.Count; jj++)
                {
                    if (ReferenceEquals(owners[jj].Owner, owner))
                    {
                        group = jj;
                        break;
                    }
                }
                if (group < 0)
                {
                    owners.Add((owner, []));
                    group = owners.Count - 1;
                }

                owners[group].Indices.Add(ii);
            }

            return owners;
        }

        /// <summary>
        /// Presets the result of every item an owner receives to the result of an item the
        /// owner leaves alone, and marks the items done: the owner answers for them.
        /// </summary>
        private static void PresetOwnedErrors(
            List<(IAsyncNodeManager Owner, List<int> Indices)> owners,
            ServiceResult[] errors,
            ServiceResult preset,
            bool[] done)
        {
            foreach ((IAsyncNodeManager _, List<int> indices) in owners)
            {
                foreach (int ii in indices)
                {
                    errors[ii] = preset;
                    done[ii] = true;
                }
            }
        }

        /// <summary>
        /// Copies the results of the items the owners received into the results of the request.
        /// </summary>
        private static void CopyOwnedErrors(
            List<(IAsyncNodeManager Owner, List<int> Indices)> owners,
            ServiceResult[] source,
            IList<ServiceResult> errors)
        {
            foreach ((IAsyncNodeManager _, List<int> indices) in owners)
            {
                foreach (int ii in indices)
                {
                    errors[ii] = source[ii];
                }
            }
        }

        /// <summary>
        /// Answers the items an owner left alone when the owner failed.
        /// </summary>
        private void MapOwnerFailure(
            IAsyncNodeManager owner,
            List<int> indices,
            Exception exception,
            ServiceResult[] errors)
        {
            ServiceResult failure = GetMonitoredItemDispatchFailure(owner, exception);
            foreach (int ii in indices)
            {
                if (ReferenceEquals(errors[ii], s_monitoredItemIdInvalid))
                {
                    errors[ii] = failure;
                }
            }
        }

        /// <summary>
        /// Notifies the drain observer when an owner is a shadow-retired generation that is no
        /// longer registered in the routing table.
        /// </summary>
        private void NotifyRetiredOwners(List<(IAsyncNodeManager Owner, List<int> Indices)> owners)
        {
            foreach ((IAsyncNodeManager owner, List<int> _) in owners)
            {
                if (!m_nodeManagers.Contains(owner))
                {
                    m_eventSources.NotifyRetiredGenerationDrainObserver();
                    return;
                }
            }
        }

        /// <summary>
        /// Dispatches an ownership-sensitive data monitored item operation to each item's
        /// recorded owning NodeManager rather than to the visible routing-table managers:
        /// each owner receives a slice of one pooled operation array with only the items
        /// bound to it, so a same-namespace replacement generation can never see monitored
        /// items still owned by a shadow-retired generation. Several owners run concurrently.
        /// </summary>
        /// <remarks>
        /// A failing owner does not fail the request: <paramref name="onFailure"/> maps the
        /// failure to the results of its items, and the other owners complete. With
        /// <paramref name="rethrowCancellation"/> a cancellation of the request propagates.
        /// </remarks>
        /// <typeparam name="TRequest">The request item type.</typeparam>
        /// <typeparam name="TOperation">The operation type of the owners.</typeparam>
        private static async ValueTask DispatchToOwnersAsync<TRequest, TOperation>(
            List<(IAsyncNodeManager Owner, List<int> Indices)> owners,
            OperationBatch<TRequest, bool> batch,
            Func<OperationBatch<TRequest, bool>, int, TOperation> create,
            Func<IAsyncNodeManager, ReadOnlyMemory<TOperation>, ValueTask> dispatch,
            Action<IAsyncNodeManager, List<int>, Exception> onFailure,
            bool rethrowCancellation,
            CancellationToken cancellationToken)
        {
            int total = 0;
            foreach ((IAsyncNodeManager _, List<int> indices) in owners)
            {
                total += indices.Count;
            }

            TOperation[] operations = ArrayPool<TOperation>.Shared.Rent(total);
            try
            {
                int position = 0;
                Task[]? tasks = owners.Count == 1 ? null : new Task[owners.Count];
                for (int group = 0; group < owners.Count; group++)
                {
                    (IAsyncNodeManager owner, List<int> indices) = owners[group];
                    int start = position;
                    foreach (int ii in indices)
                    {
                        operations[position++] = create(batch, ii);
                    }

                    ValueTask pending = RunOwnerAsync(
                        owner, new ReadOnlyMemory<TOperation>(operations, start, indices.Count), indices);
                    if (tasks == null)
                    {
                        await pending.ConfigureAwait(false);
                    }
                    else
                    {
                        tasks[group] = pending.AsTask();
                    }
                }

                if (tasks != null)
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<TOperation>.Shared.Return(operations, clearArray: true);
            }

            async ValueTask RunOwnerAsync(IAsyncNodeManager owner, ReadOnlyMemory<TOperation> slice, List<int> indices)
            {
                try
                {
                    await dispatch(owner, slice).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (rethrowCancellation && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    onFailure(owner, indices, exception);
                }
            }
        }

        /// <summary>
        /// Validates a monitored-item request's target, permissions, monitoring mode, and filter parameters.
        /// </summary>
        internal async ValueTask<ServiceResult?> ValidateMonitoredItemCreateRequestAsync(
            OperationContext operationContext,
            MonitoredItemCreateRequest item,
            CancellationToken cancellationToken = default)
        {
            // check for null structure.
            if (item == null)
            {
                return new ServiceResult(StatusCodes.BadStructureMissing);
            }

            // validate read value id component. Validate also access rights and permissions
            ServiceResult? error = await ValidateReadRequestAsync(
                    operationContext,
                    item.ItemToMonitor,
                    null,
                    true,
                    cancellationToken)
                .ConfigureAwait(false);

            if (ServiceResult.IsBad(error))
            {
                return error;
            }

            // check for valid monitoring mode.
            if ((int)item.MonitoringMode is < 0 or > ((int)MonitoringMode.Reporting))
            {
                return new ServiceResult(StatusCodes.BadMonitoringModeInvalid);
            }

            // check for null structure.
            MonitoringParameters attributes = item.RequestedParameters;

            error = NodeManagerRequestValidation.ValidateMonitoringAttributes(attributes);

            if (ServiceResult.IsBad(error))
            {
                return error;
            }

            // check that no filter is specified for non-value attributes.
            if (item.ItemToMonitor.AttributeId is not Attributes.Value and not Attributes
                .EventNotifier)
            {
                if (!attributes.Filter.IsNull)
                {
                    return new ServiceResult(StatusCodes.BadFilterNotAllowed);
                }
            }
            else
            {
                error = NodeManagerRequestValidation.ValidateMonitoringFilter(attributes.Filter);

                if (ServiceResult.IsBad(error))
                {
                    return error;
                }
            }

            // passed basic validation.
            return null;
        }

        /// <summary>
        /// Validates a call's object and method identifiers and checks permissions for a resolved method.
        /// </summary>
        internal async ValueTask<ServiceResult> ValidateCallRequestItemAsync(
            OperationContext operationContext,
            CallMethodRequest callMethodRequest,
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            (ServiceResult error, _, _, _, _) = await RouteCallAsync(
                    operationContext,
                    callMethodRequest,
                    uniqueNodesReadAttributes,
                    permissionsOnly,
                    cancellationToken)
                .ConfigureAwait(false);
            return error;
        }

        /// <summary>
        /// Whether a call invokes AddComment, Acknowledge or Confirm on the ConditionType node,
        /// which is no condition.
        /// </summary>
        private static bool IsConditionMethodOnConditionType(CallMethodRequest callMethodRequest)
        {
            if (callMethodRequest.ObjectId != ObjectTypeIds.ConditionType)
            {
                return false;
            }

            NodeId methodId = callMethodRequest.MethodId;
            return methodId == MethodIds.ConditionType_AddComment ||
                methodId == MethodIds.AcknowledgeableConditionType_Acknowledge ||
                methodId == MethodIds.AcknowledgeableConditionType_Confirm;
        }

        /// <summary>
        /// Validates and routes one call: resolves the owner and the object once, lets the owner
        /// resolve the method on that object once and, for a client request, checks the Call
        /// permission on the object and on the method.
        /// </summary>
        /// <returns>
        /// The result, and on success the owner, the routed handle, the in-memory node and the
        /// method the owner resolved (<c>null</c> when it found none).
        /// </returns>
        private async ValueTask<(ServiceResult Error, IAsyncNodeManager? Owner, NodeHandle? Handle, NodeState? Node, MethodState? Method)> RouteCallAsync(
            OperationContext context,
            CallMethodRequest callMethodRequest,
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes,
            bool permissionsOnly,
            CancellationToken cancellationToken)
        {
            // check for null structure.
            if (callMethodRequest == null)
            {
                return (StatusCodes.BadStructureMissing, null, null, null, null);
            }

            // check object id.
            if (callMethodRequest.ObjectId.IsNull)
            {
                return (StatusCodes.BadNodeIdInvalid, null, null, null, null);
            }

            // check method id.
            if (callMethodRequest.MethodId.IsNull)
            {
                return (StatusCodes.BadMethodInvalid, null, null, null, null);
            }

            // OPC 10000-9: AddComment, Acknowledge and Confirm called on the ConditionType
            // node instead of a condition fail with Bad_NodeIdInvalid (Mantis 5544/6944).
            if (IsConditionMethodOnConditionType(callMethodRequest))
            {
                return (StatusCodes.BadNodeIdInvalid, null, null, null, null);
            }

            (NodeHandle? handle, IAsyncNodeManager? owner, NodeState? node) =
                await ResolveNodeForValidationAsync(context, callMethodRequest.ObjectId, cancellationToken)
                    .ConfigureAwait(false);

            if (owner == null || (handle == null && node == null))
            {
                return (StatusCodes.BadNodeIdUnknown, null, null, null, null);
            }

            MethodState? method;
            try
            {
                // the owner resolves the method on the routed object without looking it up again,
                // and rejects an object that cannot be the target of a call (Part 4 Table 61).
                method = await owner.FindMethodStateAsync(
                    context,
                    callMethodRequest,
                    handle,
                    node,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                return (new ServiceResult(exception), null, null, null, null);
            }

            if (method != null && IsClientRequest(context))
            {
                // Part 3 §8.55 Call: the Call bit must be granted on the Object (or
                // ObjectType) passed as ObjectId and on the Method. The Object's
                // AccessRestrictions apply as well (Part 3 §8.56).
                ServiceResult objectResult = await ValidatePermissionsAsync(
                        context,
                        callMethodRequest.ObjectId,
                        owner,
                        handle,
                        node,
                        PermissionType.Call,
                        uniqueNodesReadAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (ServiceResult.IsBad(objectResult))
                {
                    return (objectResult, null, null, null, null);
                }

                // check access rights and role permissions of the method that is
                // executed, which can be the declaration on a type definition.
                ServiceResult methodResult = await ValidateMethodPermissionsAsync(
                        context,
                        owner,
                        method,
                        uniqueNodesReadAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (ServiceResult.IsBad(methodResult))
                {
                    return (methodResult, null, null, null, null);
                }
            }

            return (ServiceResult.Good, owner, handle, node, method);
        }

        /// <summary>
        /// Validates the Call permission on the method a Call executes.
        /// </summary>
        /// <remarks>
        /// The object's node manager found <paramref name="method"/>, so it exists even when
        /// its NodeId is not routed to a node manager: a type declaration in a namespace
        /// without an owner, or an instance method that was never indexed. The permissions of
        /// such a method are evaluated on the MethodState itself rather than skipped or
        /// refused.
        /// </remarks>
        private async ValueTask<ServiceResult> ValidateMethodPermissionsAsync(
            OperationContext context,
            IAsyncNodeManager objectOwner,
            MethodState method,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes,
            bool permissionsOnly,
            CancellationToken cancellationToken)
        {
            if (context.Session == null && context.UserIdentity == null && context.ChannelContext == null)
            {
                return StatusCodes.Good;
            }

            (NodeHandle? nodeHandle, IAsyncNodeManager? nodeManager, NodeState? node) =
                await ResolveNodeForValidationAsync(context, method.NodeId, cancellationToken)
                    .ConfigureAwait(false);

            if (nodeManager != null && (nodeHandle != null || node != null))
            {
                return await ValidatePermissionsAsync(
                        context,
                        method.NodeId,
                        nodeManager,
                        nodeHandle,
                        node,
                        PermissionType.Call,
                        uniqueNodesServiceAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            AsyncCustomNodeManager? evaluator =
                objectOwner as AsyncCustomNodeManager ??
                Server.TryGetServerNodeManager() as AsyncCustomNodeManager;
            if (evaluator == null)
            {
                // a legacy owner without an asynchronous evaluator keeps the 2.0 behaviour.
                return StatusCodes.Good;
            }

            return await evaluator.ValidatePermissionsAsync(
                    context,
                    method.NodeId,
                    method,
                    PermissionType.Call,
                    uniqueNodesServiceAttributes,
                    permissionsOnly,
                    m_logger,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Validates an attribute read and the permissions required by its requested attribute.
        /// </summary>
        internal async ValueTask<ServiceResult?> ValidateReadRequestAsync(
            OperationContext operationContext,
            ReadValueId readValueId,
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            ServiceResult? serviceResult = ReadValueId.Validate(readValueId);

            if (ServiceResult.IsGood(serviceResult))
            {
                // check access rights and role permissions
                serviceResult = await ValidatePermissionsAsync(
                        operationContext,
                        readValueId.NodeId,
                        GetReadPermission(readValueId.AttributeId),
                        uniqueNodesReadAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            return serviceResult;
        }

        /// <summary>
        /// The permission a read of the attribute requires: Read for the Value,
        /// ReadRolePermissions for the RolePermissions and Browse for any other attribute.
        /// </summary>
        internal static PermissionType GetReadPermission(uint attributeId)
        {
            return attributeId switch
            {
                Attributes.Value => PermissionType.Read,
                Attributes.RolePermissions => PermissionType.ReadRolePermissions,
                _ => PermissionType.Browse
            };
        }

        /// <summary>
        /// The permission a write of the attribute requires.
        /// </summary>
        internal static PermissionType GetWritePermission(uint attributeId)
        {
            return attributeId switch
            {
                Attributes.Value => PermissionType.Write,
                Attributes.RolePermissions => PermissionType.WriteRolePermissions,
                Attributes.Historizing => PermissionType.WriteHistorizing,
                _ => PermissionType.WriteAttribute
            };
        }

        /// <summary>
        /// Whether the context is a client request, whose permissions are checked; an
        /// internal call without session, identity and secure channel is not checked.
        /// </summary>
        internal static bool IsClientRequest(OperationContext context)
        {
            return context.Session != null || context.UserIdentity != null || context.ChannelContext != null;
        }

        /// <summary>
        /// Routes one operation of a service call: resolves the node manager that owns the
        /// node and the handle of the node once, and for a client request checks the
        /// permission on what was resolved.
        /// </summary>
        /// <remarks>
        /// The routed handle is the handle the owner returned; for an
        /// <see cref="AsyncCustomNodeManager"/> with the default handle lookup the routing
        /// resolves the in-memory node instead, without allocating a handle. A node no node manager resolves is
        /// <see cref="StatusCodes.BadNodeIdUnknown"/>, for client and internal calls alike.
        /// </remarks>
        /// <returns>The error, or the owner and the routed handle or node.</returns>
        private async ValueTask<(ServiceResult? Error, IAsyncNodeManager? Owner, NodeHandle? Handle, NodeState? Node)> RouteAsync(
            OperationContext context,
            NodeId nodeId,
            PermissionType permission,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes,
            bool permissionsOnly,
            CancellationToken cancellationToken)
        {
            (NodeHandle? handle, IAsyncNodeManager? owner, NodeState? node) =
                await ResolveNodeForValidationAsync(context, nodeId, cancellationToken).ConfigureAwait(false);

            if (owner == null || (handle == null && node == null))
            {
                return (StatusCodes.BadNodeIdUnknown, null, null, null);
            }

            if (IsClientRequest(context))
            {
                ServiceResult result = await ValidatePermissionsAsync(
                        context,
                        nodeId,
                        owner,
                        handle,
                        node,
                        permission,
                        uniqueNodesServiceAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (ServiceResult.IsBad(result))
                {
                    return (result, null, null, null);
                }
            }

            return (null, owner, handle, node);
        }

        /// <summary>
        /// Validates an attribute write and the permissions required by its target attribute.
        /// </summary>
        internal async ValueTask<ServiceResult?> ValidateWriteRequestAsync(
            OperationContext operationContext,
            WriteValue writeValue,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            ServiceResult? serviceResult = WriteValue.Validate(writeValue);

            if (ServiceResult.IsGood(serviceResult))
            {
                PermissionType requestedPermission = PermissionType.WriteAttribute; //any attribute other than Value, RolePermissions or Historizing
                if (writeValue.AttributeId == Attributes.RolePermissions)
                {
                    requestedPermission = PermissionType.WriteRolePermissions;
                }
                else if (writeValue.AttributeId == Attributes.Historizing)
                {
                    requestedPermission = PermissionType.WriteHistorizing;
                }
                else if (writeValue.AttributeId == Attributes.Value)
                {
                    requestedPermission = PermissionType.Write;
                }

                // check access rights and permissions
                serviceResult = await ValidatePermissionsAsync(
                        operationContext,
                        writeValue.NodeId,
                        requestedPermission,
                        uniqueNodesServiceAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            return serviceResult;
        }

        /// <summary>
        /// Validates a history read target and its historical read permissions.
        /// </summary>
        internal async ValueTask<ServiceResult?> ValidateHistoryReadRequestAsync(
            OperationContext operationContext,
            HistoryReadValueId historyReadValueId,
            CancellationToken cancellationToken = default)
        {
            ServiceResult? serviceResult = HistoryReadValueId.Validate(historyReadValueId);

            if (ServiceResult.IsGood(serviceResult))
            {
                // check access rights and permissions
                serviceResult = await ValidatePermissionsAsync(
                        operationContext,
                        historyReadValueId.NodeId,
                        PermissionType.ReadHistory,
                        null,
                        true,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            return serviceResult;
        }

        /// <summary>
        /// Validates historical update details and the permissions required by the update operation.
        /// </summary>
        internal async ValueTask<ServiceResult?> ValidateHistoryUpdateRequestAsync(
            OperationContext operationContext,
            HistoryUpdateDetails historyUpdateDetails,
            CancellationToken cancellationToken = default)
        {
            ServiceResult? serviceResult = HistoryUpdateDetails.Validate(historyUpdateDetails);

            if (ServiceResult.IsGood(serviceResult))
            {
                // check access rights and permissions
                PermissionType requiredPermission = NodeManagerRequestValidation.DetermineHistoryAccessPermission(
                    historyUpdateDetails);
                serviceResult = await ValidatePermissionsAsync(
                    operationContext,
                    historyUpdateDetails.NodeId,
                    requiredPermission,
                    null,
                    true,
                    cancellationToken).ConfigureAwait(false);
            }

            return serviceResult;
        }

        /// <summary>
        /// Validates permissions and access restrictions for a node identified by its NodeId.
        /// </summary>
        internal async ValueTask<ServiceResult> ValidatePermissionsAsync(
            OperationContext context,
            NodeId nodeId,
            PermissionType requestedPermision,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            if (context.Session != null || context.UserIdentity != null || context.ChannelContext != null)
            {
                (NodeHandle? nodeHandle, IAsyncNodeManager? nodeManager, NodeState? node) =
                    await ResolveNodeForValidationAsync(context, nodeId, cancellationToken)
                        .ConfigureAwait(false);

                return await ValidatePermissionsAsync(
                        context,
                        nodeId,
                        nodeManager,
                        nodeHandle,
                        node,
                        requestedPermision,
                        uniqueNodesServiceAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            return StatusCodes.Good;
        }

        /// <summary>
        /// Resolves a node for a permission check like
        /// <see cref="GetManagerHandleAsync(OperationContext, NodeId, CancellationToken)"/>, but
        /// returns the in-memory node of an <see cref="AsyncCustomNodeManager"/> with the default
        /// handle lookup without allocating a handle.
        /// </summary>
        internal async ValueTask<(NodeHandle? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> ResolveNodeForValidationAsync(
            OperationContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
            INodeManagerHandleLookup? lookup = HandleLookup;
            // like GetManagerHandleAsync: a node override comes before the custom lookup, which may
            // still return the node it replaces.
            if (lookup is null || snapshot.NodeOverrides.ContainsKey(nodeId))
            {
                return await ResolveNodeOrHandleAsync(nodeId, snapshot, context.Execution.Readiness, findNode: true,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            (NodeHandle? handle, IAsyncNodeManager? nodeManager) =
                await GetCustomManagerHandleAsync(lookup, context, nodeId, snapshot, context.Execution.Readiness, cancellationToken)
                    .ConfigureAwait(false);
            return (handle, nodeManager, null);
        }

        /// <summary>
        /// Validates the permissions of a node that
        /// <see cref="ResolveNodeForValidationAsync"/> resolved: the in-memory node, or the handle.
        /// </summary>
        private ValueTask<ServiceResult> ValidatePermissionsAsync(
            OperationContext context,
            NodeId nodeId,
            IAsyncNodeManager? nodeManager,
            NodeHandle? nodeHandle,
            NodeState? node,
            PermissionType requestedPermission,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes,
            bool permissionsOnly,
            CancellationToken cancellationToken)
        {
            if (node != null)
            {
                return ((AsyncCustomNodeManager)nodeManager!).ValidatePermissionsAsync(
                    context,
                    nodeId,
                    node,
                    requestedPermission,
                    uniqueNodesServiceAttributes,
                    permissionsOnly,
                    m_logger,
                    cancellationToken);
            }

            return ValidatePermissionsAsync(
                context,
                nodeManager,
                nodeHandle,
                requestedPermission,
                uniqueNodesServiceAttributes,
                permissionsOnly,
                cancellationToken);
        }

        /// <summary>
        /// Validates permissions and access restrictions using an already resolved node handle.
        /// </summary>
        internal async ValueTask<ServiceResult> ValidatePermissionsAsync(
            OperationContext context,
            IAsyncNodeManager? nodeManager,
            NodeHandle? nodeHandle,
            PermissionType requestedPermision,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            (ServiceResult result, _) = await ValidatePermissionsAndGetMetadataAsync(
                context,
                nodeManager,
                nodeHandle,
                requestedPermision,
                uniqueNodesServiceAttributes,
                permissionsOnly,
                metadataRequired: false,
                cancellationToken).ConfigureAwait(false);
            return result;
        }

        /// <summary>
        /// Retrieves node metadata and validates session-specific permissions and access restrictions.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A call without a session, user identity or secure channel is an internal call and
        /// is not checked. A client request fails closed: when no node manager resolves the
        /// node, or the node manager returns no metadata for it, the result is
        /// <see cref="StatusCodes.BadNodeIdUnknown"/> rather than Good, so permissions are never
        /// skipped for a node the operation may still reach. Null metadata means the node does
        /// not exist (see <see cref="IAsyncNodeManager.GetNodeMetadataAsync"/>).
        /// </para>
        /// <para>
        /// With <paramref name="metadataRequired"/> a resolved node without metadata returns
        /// Good and <c>null</c> metadata, and the caller maps that to its own result
        /// (for example <see cref="StatusCodes.BadSourceNodeIdInvalid"/>).
        /// </para>
        /// </remarks>
        internal async ValueTask<(ServiceResult result, NodeMetadata? metadata)>
            ValidatePermissionsAndGetMetadataAsync(
                OperationContext context,
                IAsyncNodeManager? nodeManager,
                NodeHandle? nodeHandle,
                PermissionType requestedPermission,
                Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes,
                bool permissionsOnly,
                bool metadataRequired,
                CancellationToken cancellationToken)
        {
            bool clientRequest =
                context.Session != null ||
                context.UserIdentity != null ||
                context.ChannelContext != null;

            if (nodeManager == null || nodeHandle == null)
            {
                return (clientRequest ? StatusCodes.BadNodeIdUnknown : StatusCodes.Good, null);
            }

            if (!clientRequest && !metadataRequired)
            {
                return (StatusCodes.Good, null);
            }

            // Most callers only need the verdict: validate on the stack instead of
            // materializing NodeMetadata for every node of the request.
            if (!metadataRequired && nodeManager is AsyncCustomNodeManager customNodeManager)
            {
                try
                {
                    (bool handled, ServiceResult? verdict) = await customNodeManager.TryValidatePermissionsAsync(
                            context,
                            nodeHandle,
                            requestedPermission,
                            uniqueNodesServiceAttributes,
                            permissionsOnly,
                            m_logger,
                            validateAccessRestrictions: true,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (handled)
                    {
                        return (verdict!, null);
                    }
                }
                catch (ServiceResultException exception)
                {
                    return (new ServiceResult(exception), null);
                }
            }

            // First attempt to retrieve just the Permission metadata with or without cache optimization
            // If it happens that nodemanager does not fully implement GetPermissionMetadata,
            // fallback to GetNodeMetadataAsync
            NodeMetadata? nodeMetadata;
            if (permissionsOnly)
            {
                // a request with one operation has no cache, but the interface promises one.
                uniqueNodesServiceAttributes ??= [];
            }
            try
            {
                nodeMetadata = await nodeManager.GetPermissionMetadataAsync(
                        context,
                        nodeHandle,
                        BrowseResultMask.NodeClass,
                        uniqueNodesServiceAttributes!,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);

                // If GetPermissionMetadataAsync returns null, or a caller needs a NodeClass
                // that the optimized metadata path did not populate, read the full metadata.
                if (nodeMetadata == null ||
                    (metadataRequired && nodeMetadata.NodeClass == NodeClass.Unspecified))
                {
                    NodeMetadata? fullMetadata = await nodeManager.GetNodeMetadataAsync(
                            context,
                            nodeHandle,
                            BrowseResultMask.NodeClass,
                            cancellationToken)
                        .ConfigureAwait(false);
                    nodeMetadata = fullMetadata ?? nodeMetadata;
                }
            }
            catch (ServiceResultException exception)
            {
                return (new ServiceResult(exception), null);
            }

            if (nodeMetadata == null)
            {
                return (metadataRequired ? StatusCodes.Good : StatusCodes.BadNodeIdUnknown, null);
            }

            return (
                ValidatePermissionMetadata(context, nodeMetadata, requestedPermission),
                nodeMetadata);
        }

        /// <summary>
        /// Validates role permissions and access restrictions from the supplied node metadata.
        /// </summary>
        internal ServiceResult ValidatePermissionMetadata(
            OperationContext context,
            NodeMetadata nodeMetadata,
            PermissionType requestedPermission)
        {
            ServiceResult result = NodeManagerRequestValidation.ValidateRolePermissions(
                Server,
                context,
                nodeMetadata,
                requestedPermission,
                m_logger);
            return ServiceResult.IsGood(result)
                ? NodeManagerRequestValidation.ValidateAccessRestrictions(
                    context,
                    nodeMetadata,
                    requestedPermission)
                : result;
        }

        /// <summary>
        /// Disposes a browse continuation point unless responsibility has been transferred to another owner.
        /// </summary>
        private sealed class ContinuationPointOwner : IDisposable
        {
            /// <summary>
            /// Takes responsibility for disposing the supplied browse continuation point.
            /// </summary>
            public ContinuationPointOwner(ContinuationPoint point)
            {
                Point = point;
            }

            /// <summary>
            /// Gets the browse continuation point whose disposal responsibility can be transferred.
            /// </summary>
            public ContinuationPoint Point { get; }

            /// <summary>
            /// Transfers the continuation point to the caller without disposing it.
            /// </summary>
            public ContinuationPoint Detach()
            {
                m_owned = false;
                return Point;
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                if (m_owned)
                {
                    m_owned = false;
                    Point.Dispose();
                }
            }

            /// <summary>
            /// Indicates that this wrapper still owns disposal of the continuation point.
            /// </summary>
            private bool m_owned = true;
        }

        /// <summary>
        /// Changes event subscriptions through an owner, reporting failures while preserving request cancellation.
        /// </summary>
        private async ValueTask<ServiceResult> DispatchEventSubscriptionAsync(
            IAsyncNodeManager owner,
            IEventMonitoredItem monitoredItem,
            Func<bool, AllEventsBinding?, CancellationToken, ValueTask<ServiceResult>> operation,
            bool allEvents,
            bool unsubscribe,
            CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ServiceResult result;
                if (allEvents && m_nodeManagers.Revision.TryGetGeneration(owner, out NodeManagerGeneration? generation))
                {
                    result = await m_eventSources.GenerationReconciler.ChangeAllEventsSubscriptionAsync(
                        generation!,
                        monitoredItem,
                        operation,
                        unsubscribe,
                        cancellationToken).ConfigureAwait(false) ??
                        ServiceResult.Good;
                }
                else
                {
                    result = await operation(unsubscribe, null, cancellationToken).ConfigureAwait(false) ?? ServiceResult.Good;
                }
                if (allEvents && result.StatusCode == StatusCodes.BadNotSupported)
                {
                    return ServiceResult.Good;
                }
                if (ServiceResult.IsBad(result))
                {
                    m_logger.MonitoredItemOwnerDispatchFailed(result.GetServiceResultException(), owner.GetType().Name);
                }
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return GetMonitoredItemDispatchFailure(owner, ex);
            }
        }

        /// <summary>
        /// Releases a deleted item's binding on a retired generation. Failed releases are reported to the
        /// client and keep the item alive until retirement retries the binding.
        /// </summary>
        private async ValueTask<ServiceResult> ReleaseRetiringEventBindingAsync(
            OperationContext context,
            uint subscriptionId,
            NodeManagerGeneration generation,
            IEventMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            IAsyncNodeManager owner = generation.NodeManager;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ServiceResult result = await m_eventSources.GenerationReconciler.ChangeAllEventsSubscriptionAsync(
                    generation,
                    monitoredItem,
                    (remove, binding, ct) => AllEventsSubscriptionDispatch.SubscribeToAllEventsAsync(
                        owner, context, subscriptionId, monitoredItem, remove, binding, ct),
                    unsubscribe: true,
                    cancellationToken).ConfigureAwait(false) ??
                    ServiceResult.Good;
                if (result.StatusCode == StatusCodes.BadNotSupported)
                {
                    return ServiceResult.Good;
                }
                if (ServiceResult.IsBad(result))
                {
                    m_logger.MonitoredItemOwnerDispatchFailed(result.GetServiceResultException(), owner.GetType().Name);
                }
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return GetMonitoredItemDispatchFailure(owner, ex);
            }
        }

        /// <summary>
        /// Logs an owner-dispatch exception and converts it to a monitored-item service error.
        /// </summary>
        private ServiceResult GetMonitoredItemDispatchFailure(IAsyncNodeManager? owner, Exception exception)
        {
            m_logger.MonitoredItemOwnerDispatchFailed(exception, owner?.GetType().Name ?? "Unresolved");
            return ServiceResult.Create(exception, StatusCodes.BadUnexpectedError,
                "The node manager could not complete the monitored-item operation.");
        }

        /// <summary>
        /// The result the dispatcher presets for every operation it routes to an owner. An
        /// operation that still holds this instance after the owner returned was left alone
        /// by the owner, which is <see cref="StatusCodes.BadNodeIdUnknown"/>.
        /// </summary>
        private static readonly ServiceResult s_nodeIdUnknown = new(StatusCodes.BadNodeIdUnknown);

        /// <summary>
        /// The result the dispatcher presets for every monitored item it passes to its owner;
        /// an item that still holds this instance was left alone by the owner.
        /// </summary>
        private static readonly ServiceResult s_monitoredItemIdInvalid = new(StatusCodes.BadMonitoredItemIdInvalid);

        private readonly MonitoredItemIdFactory m_monitoredItemIdFactory = new();
        private readonly NodeManagerRoutingTable m_nodeManagers;
        private readonly ILogger m_logger;

        /// <summary>
        /// Server-wide queue and sampling limits for items without a bound source.
        /// </summary>
        private readonly ServerConfiguration m_configuration;

        /// <summary>
        /// Validates the event filter of a monitored item.
        /// </summary>
        /// <remarks>
        /// CreateMonitoredItems and ModifyMonitoredItems report an invalid filter as
        /// Bad_MonitoredItemFilterInvalid (Part 4 §5.13.2.4, §5.13.3.4). Rejected select clauses
        /// are reported in the filter result while the item is still created or modified, as long
        /// as one clause is valid (Part 4 §7.22.3); their event fields are returned as null.
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="filter">The event filter.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The error, or null for an accepted filter, and the filter result to return
        /// if there is one.</returns>
        private async ValueTask<(ServiceResult? Error, EventFilterResult? Result)> ValidateEventFilterAsync(
            OperationContext context,
            EventFilter filter,
            CancellationToken cancellationToken)
        {
            if (ExceedsSelectClauseLimit(filter))
            {
                return (StatusCodes.BadMonitoredItemFilterInvalid, null);
            }

            EventFilter.Result result = filter.Validate(
                new FilterContext(Server.NamespaceUris, Server.TypeTree, context, Server.Telemetry));
            await EventFieldTypeValidation.RejectIndexRangesOnScalarFieldsAsync(
                filter,
                result,
                Server.DefaultSystemContext,
                Server.TypeTree,
                (typeId, ct) => FindNodeInAddressSpaceAsync(context, typeId, ct),
                cancellationToken).ConfigureAwait(false);

            bool rejected = ServiceResult.IsBad(result.Status);
            return (
                rejected
                    ? new ServiceResult(StatusCodes.BadMonitoredItemFilterInvalid, result.Status.LocalizedText)
                    : null,
                rejected || result.HasSelectClauseErrors
                    ? result.ToEventFilterResult(context.DiagnosticsMask, context.StringTable, m_logger)
                    : null);
        }

        /// <summary>
        /// Returns whether an event filter has more select clauses than the server accepts
        /// (<see cref="ServerConfiguration.MaxSelectClauseParameters"/>, zero for no limit).
        /// </summary>
        private bool ExceedsSelectClauseLimit(EventFilter filter)
        {
            int maxSelectClauses = m_configuration.MaxSelectClauseParameters;
            return maxSelectClauses > 0 && filter.SelectClauses.Count > maxSelectClauses;
        }

        /// <summary>
        /// The custom handle lookup installed through the master's explicit opt-in, or <c>null</c>.
        /// </summary>
        private INodeManagerHandleLookup? m_handleLookup;

        /// <summary>
        /// The event-generation state dispatch may use; never the master node manager itself.
        /// </summary>
        private readonly IEventGenerationSource m_eventSources;

        /// <summary>
        /// The maximum number of continuation points per Browse request; 0 means no limit.
        /// </summary>
        private readonly uint m_maxContinuationPointsPerBrowse;
    }

    /// <summary>
    /// Provides source-generated diagnostic messages for node manager service dispatcher.
    /// </summary>
    internal static partial class NodeManagerServiceDispatcherLog
    {
        /// <summary>
        /// Logs a browse-target resolution failure while remaining references continue to be processed.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="exception">The exception that caused the failure.</param>
        /// <param name="targetId">The identifier of the reference target that could not be resolved.</param>
        [LoggerMessage(EventId = ServerEventIds.NodeManagerServiceDispatcher, Level = LogLevel.Warning,
            Message = "Could not resolve browse target {TargetId}; continuing with the remaining references.")]
        public static partial void BrowseReferenceTargetFailed(
            this ILogger logger, Exception exception, ExpandedNodeId targetId);

        /// <summary>
        /// Logs failure to release a continuation point from an unsuccessful history-read request.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="exception">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.NodeManagerServiceDispatcher + 1, Level = LogLevel.Warning,
            Message = "Could not release a history continuation point of a failed HistoryRead request.")]
        public static partial void HistoryContinuationReleaseFailed(
            this ILogger logger, Exception exception);

        /// <summary>
        /// Reports a failed optional projection without retrying the application method.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.NodeManagerServiceDispatcher + 2, Level = LogLevel.Warning,
            Message = "A method's response budget fallback failed; retaining its original outputs.")]
        public static partial void ResponseBudgetFallbackFailed(this ILogger logger, Exception exception);
    }
}
