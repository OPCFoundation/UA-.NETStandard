// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618, UA0031 // Dispatch still serves the legacy GetManagerHandle(out INodeManager) lookup.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NotificationDispatchLease = Opc.Ua.Server.MasterNodeManager.NotificationDispatchLease;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Routes OPC UA session service calls (Browse, TranslateBrowsePaths, Read, Write,
    /// Call, history access, and monitored item operations) to the NodeManagers that own
    /// the requested Nodes, together with the per request validation that dispatch needs.
    /// <para>
    /// Boundary contract: this class depends on the read-only routing snapshot
    /// (<see cref="NodeManagerRoutingTable"/> reads), the server context, and the
    /// notification-dispatch lease accessors that <see cref="MasterNodeManager"/>
    /// exposes for retired generations. It must not acquire lifecycle semaphores,
    /// mutate routing state, or use <see cref="IDynamicNodeManagerHost"/> - lifecycle
    /// coordination stays with <see cref="MasterNodeManager"/>, whose private mutation
    /// state is inaccessible from here by construction. Calls back into
    /// <see cref="MasterNodeManager"/> public virtual methods (handle resolution) keep
    /// subclass overrides effective for internal dispatch.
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
        /// The work one browse path may cost: node expansions plus the targets they yield.
        /// </summary>
        internal const int MaxTranslateBrowsePathWork = 100_000;

        /// <summary>
        /// The work one TranslateBrowsePathsToNodeIds request may cost over all of its paths.
        /// </summary>
        internal const int MaxTranslateBrowsePathsRequestWork = 1_000_000;

        /// <summary>
        /// The remaining work of one TranslateBrowsePathsToNodeIds request.
        /// </summary>
        private sealed class TranslateBrowsePathBudget
        {
            public TranslateBrowsePathBudget(int remaining)
            {
                Remaining = remaining;
            }

            public int Remaining { get; set; }
        }

        /// <summary>
        /// Initializes the dispatcher over the owning master node manager's routing table.
        /// </summary>
        public NodeManagerServiceDispatcher(
            MasterNodeManager owner,
            NodeManagerRoutingTable nodeManagers,
            IServerInternal server,
            ServerConfiguration configuration,
            ILogger logger)
        {
            m_owner = owner ?? throw new ArgumentNullException(nameof(owner));
            m_nodeManagers = nodeManagers ?? throw new ArgumentNullException(nameof(nodeManagers));
            Server = server ?? throw new ArgumentNullException(nameof(server));
            m_configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            m_logger = logger ?? throw new ArgumentNullException(nameof(logger));
            // Delegates bind to the most derived override, so the declaring type identifies an override point
            // that a derived master actually replaced. The context overload is preferred; the obsolete
            // context-free overload is honored only when it is the one replaced.
            Func<OperationContext?, NodeId, CancellationToken,
                ValueTask<(object? handle, IAsyncNodeManager? nodeManager)>> contextLookup =
                owner.GetManagerHandleAsync;
            Func<NodeId, CancellationToken, ValueTask<(object? handle, IAsyncNodeManager? nodeManager)>> legacyLookup =
                owner.GetManagerHandleAsync;
            if (contextLookup.Method.DeclaringType != typeof(MasterNodeManager))
            {
                m_handleLookupOverride = contextLookup;
            }
            else if (legacyLookup.Method.DeclaringType != typeof(MasterNodeManager))
            {
                m_handleLookupOverride = (_, nodeId, cancellationToken) => legacyLookup(nodeId, cancellationToken);
            }
        }

        /// <summary>
        /// The server the owning master node manager belongs to.
        /// </summary>
        private IServerInternal Server { get; }

        /// <summary>
        /// Selects the operation's view without consulting execution-context metadata images.
        /// </summary>
        /// <param name="context">The operation selecting routes.</param>
        /// <returns>The explicit view, or live routing for internal work without a service scope.</returns>
        private NodeManagerRoutingTable.RoutingSnapshot GetRouting(OperationContext context)
        {
            return context.RoutingSnapshot ?? m_nodeManagers.Revision;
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
        internal OperationContext.RoutingScope CaptureRouting(OperationContext context)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            return context.CaptureRouting(m_nodeManagers);
        }

        /// <summary>
        /// Resolves a handle through the explicit operation view.
        /// </summary>
        /// <param name="context">The operation selecting routes.</param>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        internal ValueTask<(object? handle, IAsyncNodeManager? nodeManager)> GetManagerHandleAsync(
            OperationContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
            return m_handleLookupOverride is null || snapshot.NodeOverrides.ContainsKey(nodeId)
                ? ResolveManagerHandleAsync(nodeId, snapshot, context.Readiness, cancellationToken)
                : GetOverriddenManagerHandleAsync(context, nodeId, snapshot, context.Readiness, cancellationToken);
        }

        /// <summary>
        /// Honors a derived master's lookup override without crossing managed routing revisions.
        /// </summary>
        /// <remarks>
        /// The context overload receives the operation context, so an override that delegates to the base
        /// lookup resolves through the operation's routing image and readiness. An override of the obsolete
        /// context-free overload receives no context; its base delegation resolves on live routing.
        /// </remarks>
        /// <param name="context">The operation selecting routes.</param>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="snapshot">The view selecting eligible owners.</param>
        /// <param name="readiness">The operation's initializer, if any.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        private async ValueTask<(object? handle, IAsyncNodeManager? nodeManager)> GetOverriddenManagerHandleAsync(
            OperationContext context,
            NodeId nodeId,
            NodeManagerRoutingTable.RoutingSnapshot snapshot,
            NodeManagerReadinessScope? readiness,
            CancellationToken cancellationToken)
        {
            (object? handle, IAsyncNodeManager? nodeManager) result =
                await m_handleLookupOverride!(context, nodeId, cancellationToken).ConfigureAwait(false);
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
        /// Resolves a node's handle and owning synchronous node manager through the namespace routing table.
        /// </summary>
        internal object? GetManagerHandle(NodeId nodeId, out INodeManager? nodeManager)
        {
            object? handle;
            nodeManager = null;

            // null node ids have no manager.
            if (nodeId.IsNull)
            {
                return null;
            }

            // use the namespace index to select the node manager.
            int index = nodeId.NamespaceIndex;
            NodeManagerRoutingTable.RoutingSnapshot snapshot = m_nodeManagers.Revision;
            var routing = m_nodeManagers.GetDispatchView(snapshot);
            if (snapshot.NodeOverrides.TryGetValue(nodeId, out IAsyncNodeManager? overrideManager))
            {
                if (!CanDispatchTo(snapshot, overrideManager, null))
                {
                    return null;
                }
                nodeManager = overrideManager.SyncNodeManager;
                return nodeManager.GetManagerHandle(nodeId);
            }

            // check if node managers are registered - use the core node manager if unknown.
            if (!routing.NamespaceManagers.TryGetValue(index, out IReadOnlyList<IAsyncNodeManager>? nodeManagers))
            {
                // Routing is withdrawn before disposal callbacks release their remaining node references.
                if (routing.NodeManagers.Length < 2)
                {
                    return null;
                }
                if (!CanDispatchTo(snapshot, routing.NodeManagers[1], null))
                {
                    return null;
                }
                INodeManager core = routing.NodeManagers[1].SyncNodeManager;
                handle = core.GetManagerHandle(nodeId);

                if (handle != null)
                {
                    nodeManager = core;
                    return handle;
                }
                return null;
            }

            foreach (IAsyncNodeManager asyncNodeManager in nodeManagers!)
            {
                if (!CanDispatchTo(snapshot, asyncNodeManager, null))
                {
                    continue;
                }
                handle = asyncNodeManager.SyncNodeManager.GetManagerHandle(nodeId);

                if (handle != null)
                {
                    nodeManager = asyncNodeManager.SyncNodeManager;
                    return handle;
                }
            }

            // node not recognized.
            return null;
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
        internal ValueTask<(object? handle, IAsyncNodeManager? nodeManager)> ResolveManagerHandleCoreAsync(
            OperationContext? context,
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return context is null
                ? ResolveManagerHandleAsync(nodeId, null, null, cancellationToken)
                : ResolveManagerHandleAsync(nodeId, GetRouting(context), context.Readiness, cancellationToken);
        }

        /// <summary>
        /// Resolves a node through explicitly selected namespace routes, or live routes when no view is supplied.
        /// </summary>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="snapshot">The explicit routing view, or null for live routing.</param>
        /// <param name="readiness">The operation's initializer, if any.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, if found.</returns>
        private ValueTask<(object? handle, IAsyncNodeManager? nodeManager)> ResolveManagerHandleAsync(
            NodeId nodeId,
            NodeManagerRoutingTable.RoutingSnapshot? snapshot,
            NodeManagerReadinessScope? readiness,
            CancellationToken cancellationToken)
        {
            ValueTask<(object? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> pending =
                ResolveNodeOrHandleAsync(nodeId, snapshot, readiness, findNode: false, cancellationToken);
            if (pending.IsCompletedSuccessfully)
            {
                (object? handle, IAsyncNodeManager? nodeManager, _) = pending.Result;
                return new ValueTask<(object?, IAsyncNodeManager?)>((handle, nodeManager));
            }
            return AwaitHandleAsync(pending);

            static async ValueTask<(object? handle, IAsyncNodeManager? nodeManager)> AwaitHandleAsync(
                ValueTask<(object? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> pending)
            {
                (object? handle, IAsyncNodeManager? nodeManager, _) = await pending.ConfigureAwait(false);
                return (handle, nodeManager);
            }
        }

        /// <summary>
        /// Resolves a node like <see cref="ResolveManagerHandleAsync"/>; with
        /// <paramref name="findNode"/>, an <see cref="AsyncCustomNodeManager"/> with the default
        /// handle lookup returns its in-memory node instead of a new handle (see
        /// <see cref="AsyncCustomNodeManager.FindNodeWithDefaultLookup"/>).
        /// </summary>
        private async ValueTask<(object? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> ResolveNodeOrHandleAsync(
            NodeId nodeId,
            NodeManagerRoutingTable.RoutingSnapshot? snapshot,
            NodeManagerReadinessScope? readiness,
            bool findNode,
            CancellationToken cancellationToken)
        {
            object? handle;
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

            // check if node managers are registered - use the core node manager if unknown.
            if (!routing.NamespaceManagers.TryGetValue(index, out IReadOnlyList<IAsyncNodeManager>? nodeManagers))
            {
                if (routing.NodeManagers.Length < 2)
                {
                    return (null, null, null);
                }
                IAsyncNodeManager core = routing.NodeManagers[1];
                if (!CanDispatchTo(snapshot, core, readiness))
                {
                    return (null, null, null);
                }
                if ((node = FindNode(core, nodeId, findNode)) != null)
                {
                    return (null, core, node);
                }
                handle = await core.GetManagerHandleAsync(nodeId, cancellationToken)
                    .ConfigureAwait(false);

                if (handle != null)
                {
                    return (handle, core, null);
                }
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);
            bool diagnosticsExist = false;
            var results = new List<BrowsePathResult>(browsePaths.Count);
            var diagnosticInfos = new List<DiagnosticInfo>(browsePaths.Count);
            var budget = new TranslateBrowsePathBudget(MaxTranslateBrowsePathsRequestWork);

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
                new TranslateBrowsePathBudget(MaxTranslateBrowsePathWork),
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

            if (budget.Remaining <= 0)
            {
                return StatusCodes.BadQueryTooComplex;
            }

            // check for valid start node.
            (object? sourceHandle, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
                context,
                browsePath!.StartingNode,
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
                result!.Targets = targets;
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
            object? sourceHandle,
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
            int pathWork = 0;
            HashSet<(ExpandedNodeId Target, int Index)>? visited = null;
            var pending = new Stack<(IAsyncNodeManager? Manager, object? Handle, ExpandedNodeId Target, int Index)>();
            pending.Push((nodeManager, sourceHandle, default, index));
            while (pending.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                StatusCode operationStatus = context.OperationStatus;
                if (StatusCode.IsBad(operationStatus))
                {
                    return operationStatus;
                }
                (IAsyncNodeManager? manager, object? handle, ExpandedNodeId nextTarget, int nextIndex) = pending.Pop();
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
                foreach (NodeId externalTarget in externalTargetIds)
                {
                    var description = new ReferenceDescription();
                    await UpdateReferenceDescriptionAsync(
                            context, externalTarget, NodeClass.Unspecified, BrowseResultMask.BrowseName,
                            description, cancellationToken)
                        .ConfigureAwait(false);
                    if (description.BrowseName == element.TargetName && !targetIds.Contains(externalTarget))
                    {
                        targetIds.Add(externalTarget);
                    }
                }

                // charge the expansion and every target it produced.
                int work = 1 + targetIds.Count + externalTargetIds.Count;
                pathWork += work;
                budget.Remaining -= work;
                if (pathWork > MaxTranslateBrowsePathWork || budget.Remaining < 0)
                {
                    return StatusCodes.BadQueryTooComplex;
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
                        (object? targetHandle, IAsyncNodeManager? targetNodeManager) = await GetManagerHandleAsync(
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);

            // the timestamp/version checks are service level results (OPC 10000-4, 5.9.2.3).
            ViewDescriptionValidator.ValidateParameters(view);

            if (view != null && !view.ViewId.IsNull)
            {
                (object? viewHandle, IAsyncNodeManager? viewManager) =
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
            bool hasResponseBudget = context.ResponseBytesRemaining >= 0;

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
                        LimitReferencesPerNode(maxReferencesPerNode, context.ResponseBytesRemaining),
                        m_owner.MaxContinuationPointsPerBrowse == 0 ||
                        continuationPointsAssigned < m_owner.MaxContinuationPointsPerBrowse,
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
                    !context.TryChargeResponse(ResponseSizeEstimator.Estimate(result.References)))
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

                if (nodesList[i] is ReadValueId readValueId)
                {
                    nodeId = readValueId.NodeId;
                }
                else if (nodesList[i] is WriteValue writeValue)
                {
                    nodeId = writeValue.NodeId;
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);

            bool diagnosticsExist = false;
            var results = new List<BrowseResult>(continuationPoints.Count);
            var diagnosticInfos = new List<DiagnosticInfo>(continuationPoints.Count);

            uint continuationPointsAssigned = 0;
            bool hasResponseBudget = context.ResponseBytesRemaining >= 0;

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

                        if (ServiceResult.IsGood(error) && !releaseContinuationPoints && cp is not null)
                        {
                            // the restored page keeps the limit of its Browse: an earlier page of
                            // this response can have used most of the budget.
                            cp.MaxResultsToReturn = LimitReferencesPerNode(
                                cp.MaxResultsToReturn, context.ResponseBytesRemaining);
                            ContinuationPoint fetching = cp;
                            cp = null;
                            try
                            {
                                var page = await FetchReferencesAsync(
                                    context,
                                    m_owner.MaxContinuationPointsPerBrowse == 0 ||
                                    continuationPointsAssigned < m_owner.MaxContinuationPointsPerBrowse,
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
                        !context.TryChargeResponse(ResponseSizeEstimator.Estimate(result.References)))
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
            (object? handle, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
                context, nodeToBrowse!.NodeId, cancellationToken)
                .ConfigureAwait(false);

            if (handle == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            if (!nodeToBrowse.ReferenceTypeId.IsNull &&
                (!Server.TypeTree.IsKnown(nodeToBrowse.ReferenceTypeId) ||
                    !Server.TypeTree.IsTypeOf(nodeToBrowse.ReferenceTypeId, ReferenceTypeIds.References)))
            {
                return StatusCodes.BadReferenceTypeIdInvalid;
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

                    var referencesToKeep = new List<ReferenceDescription>(referenceList.Count);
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
                        referencesToKeep.Add(reference);
                    }
                    referenceList = referencesToKeep;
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
        private DataValue TranslateValue(OperationContext context, DataValue value)
        {
            ResourceManager? resourceManager = Server.ResourceManager;
            ArrayOf<string> preferredLocales = context.PreferredLocales;
            if (resourceManager == null ||
                preferredLocales.Count == 0 ||
                !ResourceManager.CanTranslateValue(value.WrappedValue))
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
                (object? handle, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
                    context, targetId, cancellationToken)
                    .ConfigureAwait(false);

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

                // check nodeclass filter.
                if (nodeClassMask != NodeClass.Unspecified &&
                    ((int)metadata.NodeClass & (int)nodeClassMask) == 0)
                {
                    return false;
                }

                // update attributes.
                description.NodeId = metadata.NodeId;

                description.SetTargetAttributes(
                    resultMask,
                    metadata.NodeClass,
                    metadata.BrowseName,
                    metadata.DisplayName,
                    metadata.TypeDefinition);

                description.Unfiltered = false;

                return true;
            }
            catch (ServiceResultException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                m_logger.BrowseReferenceTargetFailed(exception, targetId);
                return false;
            }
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
                context?.RoutingSnapshot ?? m_nodeManagers.Revision;
            NodeManagerReadinessScope? readiness = context?.Readiness;
            if (snapshot.NodeOverrides.TryGetValue(nodeId, out IAsyncNodeManager? overrideManager))
            {
                if (!CanDispatchTo(snapshot, overrideManager, readiness))
                {
                    return null;
                }
                return (await overrideManager.GetManagerHandleAsync(nodeId, cancellationToken)
                    .ConfigureAwait(false) as NodeHandle)?.Node;
            }
            foreach (IAsyncNodeManager nodeManager in snapshot.VisibleNodeManagers)
            {
                if (!CanDispatchTo(snapshot, nodeManager, readiness))
                {
                    continue;
                }
                if ((await nodeManager.GetManagerHandleAsync(nodeId, cancellationToken).ConfigureAwait(false))
                    is not NodeHandle handle)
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
            NodeOperationState[]? states = null;
            try
            {
                using OperationContext.RoutingScope requestRouting = CaptureRouting(context);
                if (maxAge < 0)
                {
                    throw new ServiceResultException(StatusCodes.BadMaxAgeInvalid);
                }

                if (timestampsToReturn is < TimestampsToReturn.Source or > TimestampsToReturn.Neither)
                {
                    throw new ServiceResultException(StatusCodes.BadTimestampsToReturnInvalid);
                }

                // The node managers fill the results by index, so arrays serve as the result
                // lists and become the response arrays without a copy, or the response carries
                // the pooled buffer. The node managers see lists of exactly one entry per node.
                // The diagnostics array is only allocated for the first operation diagnostic.
                bool diagnosticsExist = false;
                DataValue[] values;
                IList<DataValue> valueList;
                ServiceResult[] errors;
                IList<ServiceResult> errorList;
                DiagnosticInfo[]? diagnosticInfos = null;

                // a request with more than one node caches the permission attributes of the node
                // of the previous value: clients read the attributes of a node one after another,
                // and a cache of every node of the request costs a dictionary sized for it.
                Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes;
                if (buffer == null)
                {
                    valueList = values = new DataValue[nodesToRead.Count];
                    errorList = errors = new ServiceResult[nodesToRead.Count];
                    uniqueNodesReadAttributes = nodesToRead.Count > 1 ? new Dictionary<NodeId, Variant[]>(1) : null;
                }
                else
                {
                    if (buffer.Count != nodesToRead.Count)
                    {
                        throw new ArgumentException(
                            "The buffer must have one entry per node to read.", nameof(buffer));
                    }
                    values = buffer.Values;
                    valueList = buffer.ValueList;
                    errors = buffer.Errors;
                    errorList = buffer.ErrorList;
                    uniqueNodesReadAttributes = nodesToRead.Count > 1 ? buffer.AttributeCache : null;
                }

                bool validItems = false;
                states = NodeOperationState.Rent(nodesToRead.Count);

                m_logger.MasterNodeManagerReadCountCount(nodesToRead.Count);

                (IAsyncNodeManager[] dispatchOrder,
                    IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> namespaceManagers) =
                    m_nodeManagers.GetDispatchView(context.RoutingSnapshot);
                var routes = new NamespaceRoutes();

                for (int ii = 0; ii < nodesToRead.Count; ii++)
                {
                    if (uniqueNodesReadAttributes != null &&
                        !uniqueNodesReadAttributes.ContainsKey(nodesToRead[ii].NodeId))
                    {
                        uniqueNodesReadAttributes.Clear();
                    }

                    // pre-validate and pre-parse parameter.
                    errors[ii] = (await ValidateReadRequestAsync(
                        context,
                        nodesToRead[ii],
                        states,
                        ii,
                        uniqueNodesReadAttributes,
                        permissionsOnly: uniqueNodesReadAttributes == null,
                        routeHandle: true,
                        cancellationToken)
                        .ConfigureAwait(false))!;

                    // return error status.
                    if (ServiceResult.IsBad(errors[ii]))
                    {
                        states[ii].Processed = true;
                    }
                    // found at least one valid item.
                    else
                    {
                        states[ii].Processed = false;
                        validItems = true;
                        routes.Include(namespaceManagers, nodesToRead[ii].NodeId);
                    }
                }

                // call each node manager that serves the namespace of a valid item.
                if (validItems)
                {
                    NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
                    // the values kept for the response are charged against the response byte
                    // budget of the service while they are read: by the node managers that
                    // charge their values themselves, and here for the others.
                    int count = nodesToRead.Count;
                    bool[]? unread = context.ResponseBytesRemaining >= 0
                        ? System.Buffers.ArrayPool<bool>.Shared.Rent(count)
                        : null;
                    try
                    {
                        if (snapshot.NodeOverrides.Count != 0)
                        {
                            await ReadWithOverridesAsync(
                                snapshot, dispatchOrder, routes, context, maxAge, nodesToRead, states, values,
                                valueList, errorList, unread, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            // the common case captures nothing: a closure here would be allocated by every Read.
                            foreach (IAsyncNodeManager nodeManager in dispatchOrder)
                            {
                                if (!routes.Includes(nodeManager) ||
                                    !CanDispatchTo(snapshot, nodeManager, context.Readiness))
                                {
                                    continue;
                                }

                                await ReadWithBudgetAsync(
                                    nodeManager, context, maxAge, nodesToRead, states, values, valueList, errorList,
                                    unread, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        if (unread != null)
                        {
                            System.Buffers.ArrayPool<bool>.Shared.Return(unread);
                        }
                    }
                }

                // process results.
                for (int ii = 0; ii < nodesToRead.Count; ii++)
                {
                    DataValue value = values[ii];

                    // set an error code for nodes that were not handled by any node manager.
                    if (!states[ii].Processed)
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
                            (diagnosticInfos ??= new DiagnosticInfo[nodesToRead.Count])[ii] =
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
                    value = values[ii] = TranslateValue(context, value);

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
            finally
            {
                if (states != null)
                {
                    NodeOperationState.Return(states, nodesToRead.Count);
                }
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
            List<HistoryReadResult> results,
            CancellationToken cancellationToken = default)
        {
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);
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
            bool diagnosticsExist = false;
            var diagnosticInfos = new List<DiagnosticInfo>(nodesToRead.Count);

            // pre-validate items.
            bool validItems = false;
            bool eventFilterTooLarge =
                details is ReadEventDetails { Filter: { } readEventFilter } &&
                ExceedsSelectClauseLimit(readEventFilter);
            // create empty list of errors.
            var errors = new List<ServiceResult>(nodesToRead.Count);
            for (int ii = 0; ii < nodesToRead.Count; ii++)
            {
                errors.Add(null!);
            }

            for (int ii = 0; ii < nodesToRead.Count; ii++)
            {
                // Limit permission restrictions to Client initiated service call
                HistoryReadResult? result = null;
                DiagnosticInfo? diagnosticInfo = null;

                if (!nodesToRead[ii].ContinuationPoint.IsEmpty &&
                    context.Session?.ContinuationPoints is SessionContinuationPoints holder)
                {
                    if (eventFilterTooLarge && !releaseContinuationPoints)
                    {
                        // a resumed read passes the filter of the request on to the node
                        // manager, so the limit applies here too. The point cannot be
                        // resumed with this filter, so it is released rather than kept.
                        holder.ReleaseHistory(nodesToRead[ii].ContinuationPoint);
                        result = new HistoryReadResult();
                        errors[ii] = StatusCodes.BadEventFilterInvalid;
                    }
                    else
                    {
                        (result, errors[ii]) = await ReadHistoryContinuationAsync(
                            context, holder, nodesToRead[ii], clientTokens, historyRequest, details!, timestampsToReturn,
                            releaseContinuationPoints, ii, nodesToRead.Count, cancellationToken).ConfigureAwait(false);
                    }
                    nodesToRead[ii].Processed = true;
                    if (ServiceResult.IsBad(errors[ii]))
                    {
                        result.StatusCode = errors[ii].StatusCode;
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            diagnosticInfo = ServerUtils.CreateDiagnosticInfo(Server, context, errors[ii], m_logger);
                            diagnosticsExist = true;
                        }
                    }
                    results.Add(result);
                    diagnosticInfos.Add(diagnosticInfo!);
                    continue;
                }

                // pre-validate and pre-parse parameter.
                errors[ii] = (await ValidateHistoryReadRequestAsync(context, nodesToRead[ii], cancellationToken)
                    .ConfigureAwait(false))!;

                // the event filter is kept by the continuation points of the request, so its
                // select clauses are limited for every node manager, legacy ones included.
                if (eventFilterTooLarge && !ServiceResult.IsBad(errors[ii]))
                {
                    errors[ii] = StatusCodes.BadEventFilterInvalid;
                }

                // return error status.
                if (ServiceResult.IsBad(errors[ii]))
                {
                    nodesToRead[ii].Processed = true;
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
                    nodesToRead[ii].Processed = false;
                    validItems = true;
                }

                results.Add(result!);
                diagnosticInfos.Add(diagnosticInfo!);
            }

            // call each node manager.
            if (validItems)
            {
                NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
                if (snapshot.NodeOverrides.Count != 0)
                {
                    await DispatchOverridesAsync(
                        snapshot, nodesToRead, static item => item.NodeId,
                        static item => item.Processed, static (item, value) => item.Processed = value,
                        DispatchHistoryAsync, context.Readiness).ConfigureAwait(false);
                }
                foreach (IAsyncNodeManager nodeManager in snapshot.VisibleNodeManagers)
                {
                    if (!CanDispatchTo(snapshot, nodeManager, context.Readiness))
                    {
                        continue;
                    }
                    await DispatchWithoutOverridesAsync(
                        snapshot, nodesToRead, static item => item.NodeId,
                        static item => item.Processed, static (item, value) => item.Processed = value,
                        () => DispatchHistoryAsync(nodeManager)).ConfigureAwait(false);
                }

                async ValueTask DispatchHistoryAsync(IAsyncNodeManager nodeManager)
                {
                    var pending = new bool[nodesToRead.Count];
                    for (int ii = 0; ii < pending.Length; ii++)
                    {
                        pending[ii] = !nodesToRead[ii].Processed;
                    }
                    SessionContinuationPoints? continuationPoints = !releaseContinuationPoints
                        ? context.Session?.ContinuationPoints as SessionContinuationPoints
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
                        context, context.HistoryFlow.WithDispatch(historyDispatch)))
                    {
                        await nodeManager.HistoryReadAsync(
                            callbackContext,
                            details!,
                            timestampsToReturn,
                            releaseContinuationPoints,
                            nodesToRead,
                            results,
                            errors,
                            cancellationToken).ConfigureAwait(false);
                    }
                    if (continuationPoints is not null &&
                        currentRequest is not null &&
                        generation is not null &&
                        historyDispatch is not null)
                    {
                        for (int ii = 0; ii < pending.Length; ii++)
                        {
                            if (pending[ii] &&
                                nodesToRead[ii].Processed &&
                                results[ii] is { ContinuationPoint.IsEmpty: false } page &&
                                !continuationPoints.TryBindHistoryResult(
                                    currentRequest, historyDispatch, page.ContinuationPoint, generation))
                            {
                                results[ii] = new HistoryReadResult
                                {
                                    StatusCode = StatusCodes.BadContinuationPointInvalid
                                };
                                errors[ii] = StatusCodes.BadContinuationPointInvalid;
                            }
                        }
                    }
                }

                for (int ii = 0; ii < nodesToRead.Count; ii++)
                {
                    HistoryReadResult result = results[ii];

                    // set an error code for nodes that were not handled by any node manager.
                    if (!nodesToRead[ii].Processed)
                    {
                        nodesToRead[ii].Processed = true;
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

            // clear the diagnostics array if no diagnostics requested or no errors occurred.
            UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);

            return (results, diagnosticInfos);
        }

        /// <summary>
        /// Releases the history continuation points a faulted HistoryRead saved for its
        /// operations, since the response that would carry them is never sent. This includes the
        /// points a node manager saved before it faulted without assigning them to a result.
        /// </summary>
        /// <remarks>
        /// For the built-in session store, an unrecognized result token is reported without
        /// attempting to release a potentially unrelated point by token.
        /// </remarks>
        /// <returns>The cleanup or attribution failures, or null if none were reported.</returns>
        private List<Exception>? ReleaseUnreturnedHistoryContinuationPoints(
            OperationContext context,
            SessionContinuationPoints? sessionContinuationPoints,
            IDisposable? historyRequest,
            HashSet<ByteString>? clientTokens,
            List<HistoryReadResult> results)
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
            for (int ii = 0; ii < results.Count; ii++)
            {
                HistoryReadResult result = results[ii];
                // skip a point the client supplied itself: it was not created by this request.
                if (result == null ||
                    result.ContinuationPoint.IsEmpty ||
                    IsClientSupplied(clientTokens, result) ||
                    sessionContinuationPoints?.IsSavedByHistoryRequest(
                        historyRequest, result.ContinuationPoint) == true)
                {
                    continue;
                }
                if (continuationPoints is SessionContinuationPoints)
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
            NodeOperationState[] states = NodeOperationState.Rent(nodesToWrite.Count);
            try
            {
                return await WriteCoreAsync(context, nodesToWrite, states, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                NodeOperationState.Return(states, nodesToWrite.Count);
            }
        }

        /// <summary>
        /// Validates and dispatches attribute writes with the processing state of the operations in
        /// <paramref name="states"/>.
        /// </summary>
        private async ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> WriteCoreAsync(
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            NodeOperationState[] states,
            CancellationToken cancellationToken)
        {
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);

            int count = nodesToWrite.Count;

            bool diagnosticsExist = false;
            var results = new StatusCode[count];
            DiagnosticInfo[]? diagnosticInfos = null;

            (IAsyncNodeManager[] dispatchOrder,
                IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> namespaceManagers) =
                m_nodeManagers.GetDispatchView(context.RoutingSnapshot);
            var routes = new NamespaceRoutes();

            // add placeholder for each result.
            bool validItems = false;
            ServerSystemContext? auditContext = null;

            for (int ii = 0; ii < count; ii++)
            {
                // pre-validate and pre-parse parameter. Validate also access rights and role permissions
                // without an attribute cache: a Write mostly writes each node once, so the
                // permission attributes are read into the array of the thread, as for one value.
                ServiceResult? error = await ValidateWriteRequestAsync(
                    context,
                    nodesToWrite[ii],
                    states,
                    ii,
                    uniqueNodesServiceAttributes: null,
                    permissionsOnly: true,
                    cancellationToken)
                    .ConfigureAwait(false);

                // return error status.
                if (ServiceResult.IsBad(error))
                {
                    states[ii].Processed = true;
                    results[ii] = error!.Code;

                    // Part 4 §6.5.8: a rejected write (for example Bad_UserAccessDenied)
                    // is a failed invocation and is audited like one.
                    if (Server.Auditing)
                    {
                        Server.ReportAuditWriteUpdateEvent(
                            auditContext ??= Server.DefaultSystemContext.Copy(context),
                            nodesToWrite[ii],
                            default,
                            error!.StatusCode,
                            m_logger);
                    }

                    // add diagnostics if requested.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        (diagnosticInfos ??= new DiagnosticInfo[count])[ii] =
                            ServerUtils.CreateDiagnosticInfo(Server, context, error, m_logger)!;
                        diagnosticsExist = true;
                    }
                }
                // found at least one valid item.
                else
                {
                    states[ii].Processed = false;
                    validItems = true;
                    routes.Include(namespaceManagers, nodesToWrite[ii].NodeId);
                }
            }

            // call each node manager.
            if (validItems)
            {
                var errors = new ServiceResult[count];

                NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
                if (snapshot.NodeOverrides.Count != 0)
                {
                    await DispatchOverridesAsync(
                        snapshot,
                        count,
                        index => nodesToWrite[index].NodeId,
                        states,
                        manager => manager.WriteAsync(context, nodesToWrite, states, errors, cancellationToken),
                        context.Readiness)
                        .ConfigureAwait(false);
                }
                foreach (IAsyncNodeManager nodeManager in dispatchOrder)
                {
                    if (!routes.Includes(nodeManager) ||
                        !CanDispatchTo(GetRouting(context), nodeManager, context.Readiness))
                    {
                        continue;
                    }

                    if (snapshot.NodeOverrides.Count == 0)
                    {
                        await nodeManager.WriteAsync(context, nodesToWrite, states, errors, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await DispatchWithoutOverridesAsync(
                            snapshot,
                            count,
                            index => nodesToWrite[index].NodeId,
                            states,
                            () => nodeManager.WriteAsync(context, nodesToWrite, states, errors, cancellationToken))
                            .ConfigureAwait(false);
                    }
                }

                for (int ii = 0; ii < nodesToWrite.Count; ii++)
                {
                    if (!states[ii].Processed)
                    {
                        errors[ii] = StatusCodes.BadNodeIdUnknown;

                        // no node manager handled the write, so none audited it.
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

                    if (errors[ii] != null && errors[ii].Code != StatusCodes.Good)
                    {
                        results[ii] = errors[ii].Code;

                        // add diagnostics if requested.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            (diagnosticInfos ??= new DiagnosticInfo[count])[ii] = ServerUtils.CreateDiagnosticInfo(
                                Server,
                                context,
                                errors[ii],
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);
            var detailTypes = new List<Type>();
            var nodesToUpdate = new List<HistoryUpdateDetails>();
            var inputErrors = new List<ServiceResult?>();

            // verify that all extension objects in the list have the same type.
            foreach (ExtensionObject details in historyUpdateDetails)
            {
                if (details.IsNull)
                {
                    nodesToUpdate.Add(new UpdateDataDetails());
                    inputErrors.Add(new ServiceResult(
                        StatusCodes.BadStructureMissing));
                    continue;
                }
                if (!details.TryGetValue(out HistoryUpdateDetails? historyUpdateDetail))
                {
                    nodesToUpdate.Add(new UpdateDataDetails());
                    inputErrors.Add(new ServiceResult(
                        StatusCodes.BadHistoryOperationInvalid));
                    continue;
                }
                Type currentType = historyUpdateDetail!.GetType();
                if (!detailTypes.Contains(currentType))
                {
                    detailTypes.Add(currentType);
                }
                nodesToUpdate.Add(historyUpdateDetail);
                inputErrors.Add(null);
            }

            // create result lists.
            bool diagnosticsExist = false;
            var results = new List<HistoryUpdateResult>(nodesToUpdate.Count);
            var diagnosticInfos = new List<DiagnosticInfo>(nodesToUpdate.Count);

            // pre-validate items.
            bool validItems = false;

            // create empty list of errors.
            var errors = new List<ServiceResult>(nodesToUpdate.Count);
            for (int ii = 0; ii < nodesToUpdate.Count; ii++)
            {
                errors.Add(null!);
            }

            ServerSystemContext? historyAuditContext = null;
            for (int ii = 0; ii < nodesToUpdate.Count; ii++)
            {
                HistoryUpdateResult? result = null;
                DiagnosticInfo? diagnosticInfo = null;

                // check the type of details parameter.
                ServiceResult? error;
                if (inputErrors[ii] != null)
                {
                    error = inputErrors[ii];
                }
                // pre-validate and pre-parse parameter.
                else
                {
                    error = await ValidateHistoryUpdateRequestAsync(context, nodesToUpdate[ii], cancellationToken)
                        .ConfigureAwait(false);
                }

                // return error status.
                if (ServiceResult.IsBad(error))
                {
                    nodesToUpdate[ii].Processed = true;
                    result = new HistoryUpdateResult { StatusCode = error!.Code };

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
                    nodesToUpdate[ii].Processed = false;
                    validItems = true;
                }

                results.Add(result!);
                diagnosticInfos.Add(diagnosticInfo!);
            }

            // call each node manager.
            if (validItems)
            {
                foreach (Type detailsType in detailTypes)
                {
                    NodeManagerRoutingTable.RoutingSnapshot routing = GetRouting(context);
                    ArrayOf<HistoryUpdateDetails> updateItems = [.. nodesToUpdate];
                    if (routing.NodeOverrides.Count != 0)
                    {
                        await DispatchOverridesAsync(
                            routing, updateItems, static item => item.NodeId,
                            static item => item.Processed, static (item, value) => item.Processed = value,
                            manager => manager.HistoryUpdateAsync(
                                context, detailsType, nodesToUpdate, results, errors, cancellationToken),
                            context.Readiness)
                            .ConfigureAwait(false);
                    }
                    foreach (IAsyncNodeManager nodeManager in routing.VisibleNodeManagers)
                    {
                        if (!CanDispatchTo(routing, nodeManager, context.Readiness))
                        {
                            continue;
                        }

                        await DispatchWithoutOverridesAsync(
                            routing, updateItems, static item => item.NodeId,
                            static item => item.Processed, static (item, value) => item.Processed = value,
                            () => nodeManager.HistoryUpdateAsync(
                                context, detailsType, nodesToUpdate, results, errors, cancellationToken))
                            .ConfigureAwait(false);
                    }
                }

                for (int ii = 0; ii < nodesToUpdate.Count; ii++)
                {
                    HistoryUpdateResult result = results[ii];

                    // set an error code for nodes that were not handled by any node manager.
                    if (!nodesToUpdate[ii].Processed)
                    {
                        nodesToUpdate[ii].Processed = true;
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);

            bool diagnosticsExist = false;
            var results = new List<CallMethodResult>(methodsToCall.Count);
            var diagnosticInfos = new List<DiagnosticInfo>(methodsToCall.Count);
            var errors = new List<ServiceResult>(methodsToCall.Count);

            PrepareValidationCache(
                methodsToCall,
                out Dictionary<NodeId, Variant[]> uniqueNodesReadAttributes);

            // add placeholder for each result.
            bool validItems = false;
            ServerSystemContext? callAuditContext = null;

            for (int ii = 0; ii < methodsToCall.Count; ii++)
            {
                results.Add(null!);
                errors.Add(null!);

                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                {
                    diagnosticInfos.Add(null!);
                }

                // validate request parameters.
                errors[ii] = await ValidateCallRequestItemAsync(
                    context,
                    methodsToCall[ii],
                    uniqueNodesReadAttributes,
                    // With resolver-based method lookup and an attribute cache, GetPermissionMetadataAsync
                    // reads and caches the required permission attributes without the permissionsOnly shortcut.
                    false,
                    cancellationToken).ConfigureAwait(false);

                if (errors[ii].StatusCode == StatusCodes.BadNodeIdUnknown)
                {
                    NodeManagerRoutingTable.RoutingSnapshot routing = GetRouting(context);
                    if (routing.VisibleNamespaceManagers.TryGetValue(
                        methodsToCall[ii].ObjectId.NamespaceIndex, out var namespaceManagers))
                    {
                        foreach (IAsyncNodeManager nodeManager in namespaceManagers)
                        {
                            if (!CanDispatchTo(routing, nodeManager, context.Readiness))
                            {
                                errors[ii] = StatusCodes.BadServerTooBusy;
                                break;
                            }
                        }
                    }
                }

                if (ServiceResult.IsBad(errors[ii]))
                {
                    methodsToCall[ii].Processed = true;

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
                        diagnosticInfos[ii] = ServerUtils.CreateDiagnosticInfo(
                            Server,
                            context,
                            errors[ii],
                            m_logger)!;
                        diagnosticsExist = true;
                    }

                    continue;
                }

                // found at least one valid item.
                validItems = true;
                methodsToCall[ii].Processed = false;
            }

            // call each node manager.
            if (validItems)
            {
                NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
                if (snapshot.NodeOverrides.Count != 0)
                {
                    await DispatchOverridesAsync(
                        snapshot,
                        methodsToCall,
                        static item => item.ObjectId,
                        static item => item.Processed,
                        static (item, processed) => item.Processed = processed,
                        manager => context.ResponseBudgetExceeded
                            ? default
                            : manager.CallAsync(context, methodsToCall, results, errors, cancellationToken),
                        context.Readiness)
                        .ConfigureAwait(false);
                }
                foreach (IAsyncNodeManager nodeManager in snapshot.VisibleNodeManagers)
                {
                    if (context.ResponseBudgetExceeded)
                    {
                        break;
                    }
                    if (snapshot.NodeOverrides.Count == 0)
                    {
                        await nodeManager.CallAsync(context, methodsToCall, results, errors, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await DispatchWithoutOverridesAsync(
                            snapshot,
                            methodsToCall,
                            static item => item.ObjectId,
                            static item => item.Processed,
                            static (item, processed) => item.Processed = processed,
                            () => nodeManager.CallAsync(
                                context, methodsToCall, results, errors, cancellationToken))
                            .ConfigureAwait(false);
                    }
                }
            }

            // a response that exceeds the response byte budget cannot be sent.
            if (context.ResponseBudgetExceeded)
            {
                throw new ServiceResultException(
                    StatusCodes.BadResponseTooLarge,
                    "The results of the Call exceed the response size limit.");
            }

            for (int ii = 0; ii < methodsToCall.Count; ii++)
            {
                // set an error code for calls that were not handled by any node manager.
                if (!methodsToCall[ii].Processed)
                {
                    results[ii] = new CallMethodResult();
                    errors[ii] = StatusCodes.BadNodeIdUnknown;
                }

                // update the diagnostic info and ensure the status code in the result is the same as the error code.
                if (errors[ii] != null && errors[ii].Code != StatusCodes.Good.Code)
                {
                    if (results[ii] == null)
                    {
                        results[ii] = new CallMethodResult();
                    }

                    results[ii].StatusCode = errors[ii].Code;
                }
                if (MethodCallResultBuilder.HasDiagnosticDetails(errors[ii]) &&
                    (context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                {
                    diagnosticInfos[ii] = ServerUtils.CreateDiagnosticInfo(
                        Server,
                        context,
                        errors[ii],
                        m_logger)!;
                    diagnosticsExist = true;
                }
            }

            // Clear the array only when no requested diagnostic information remains.
            UpdateDiagnostics(context, diagnosticsExist, ref diagnosticInfos);

            return (results, diagnosticInfos);
        }

        /// <summary>
        /// Routes condition refresh requests to the node managers serving the event monitored items.
        /// </summary>
        internal async ValueTask ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);
            IAsyncNodeManager[] activeNodeManagers = [.. GetRouting(context).VisibleNodeManagers];
            NotificationDispatchLease[] dispatches =
                m_owner.GetConditionRefreshDispatches(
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
                MasterNodeManager.DisposeNotificationDispatches(dispatches);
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);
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

            // add placeholder for each result.
            bool validItems = false;

            for (int ii = 0; ii < itemsToCreate.Count; ii++)
            {
                // validate request parameters.
                errors[ii] = (await ValidateMonitoredItemCreateRequestAsync(context, itemsToCreate[ii], cancellationToken)
                    .ConfigureAwait(false))!;

                if (ServiceResult.IsBad(errors[ii]))
                {
                    itemsToCreate[ii].Processed = true;
                    continue;
                }

                // found at least one valid item.
                validItems = true;
                itemsToCreate[ii].Processed = false;
            }

            // call each node manager.
            if (validItems)
            {
                try
                {
                    // create items for event filters.
                    await CreateMonitoredItemsForEventsAsync(
                            context,
                            subscriptionId,
                            publishingInterval,
                            timestampsToReturn,
                            itemsToCreate,
                            errors,
                            filterResults,
                            monitoredItems,
                            createDurable,
                            m_monitoredItemIdFactory,
                            cancellationToken)
                        .ConfigureAwait(false);

                    cancellationToken.ThrowIfCancellationRequested();

                    // create items for data access.
                    NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
                    if (snapshot.NodeOverrides.Count != 0)
                    {
                        await DispatchOverridesAsync(
                            snapshot, itemsToCreate, static item => item.ItemToMonitor.NodeId,
                            static item => item.Processed, static (item, value) => item.Processed = value,
                            DispatchMonitoredItemsAsync, context.Readiness).ConfigureAwait(false);
                    }
                    foreach (IAsyncNodeManager nodeManager in snapshot.VisibleNodeManagers)
                    {
                        if (!CanDispatchTo(snapshot, nodeManager, context.Readiness))
                        {
                            continue;
                        }
                        await DispatchWithoutOverridesAsync(
                            snapshot, itemsToCreate, static item => item.ItemToMonitor.NodeId,
                            static item => item.Processed, static (item, value) => item.Processed = value,
                            () => DispatchMonitoredItemsAsync(nodeManager)).ConfigureAwait(false);
                    }

                    async ValueTask DispatchMonitoredItemsAsync(IAsyncNodeManager nodeManager)
                    {
                        await nodeManager.CreateMonitoredItemsAsync(
                                context,
                                subscriptionId,
                                publishingInterval,
                                timestampsToReturn,
                                itemsToCreate,
                                errors,
                                filterResults,
                                monitoredItems,
                                createDurable,
                                m_monitoredItemIdFactory,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Completed items must still be transferred to the subscription. Only
                    // requests without an item or a prior failure become cancellation results.
                    for (int ii = 0; ii < itemsToCreate.Count; ii++)
                    {
                        if (monitoredItems[ii] is null && ServiceResult.IsGood(errors[ii]))
                        {
                            errors[ii] = StatusCodes.BadRequestCancelledByClient;
                            itemsToCreate[ii].Processed = true;
                        }
                    }
                }

                // fill results for unknown nodes.
                for (int ii = 0; ii < errors.Count; ii++)
                {
                    if (!itemsToCreate[ii].Processed)
                    {
                        errors[ii] = new ServiceResult(StatusCodes.BadNodeIdUnknown);
                    }
                }
            }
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

                if (!itemToCreate.Processed)
                {
                    // all event subscriptions required an event filter.
                    if (!itemToCreate.RequestedParameters.Filter.TryGetValue(out EventFilter? filter))
                    {
                        continue;
                    }

                    itemToCreate.Processed = true;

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

                    // the data encoding has no meaning for event subscriptions.
                    if (!itemToCreate.ItemToMonitor.DataEncoding.IsNull)
                    {
                        errors[ii] = StatusCodes.BadDataEncodingInvalid;
                        continue;
                    }

                    if (ExceedsSelectClauseLimit(filter!))
                    {
                        errors[ii] = StatusCodes.BadEventFilterInvalid;
                        continue;
                    }

                    // validate the event filter.
                    EventFilter.Result result = filter!.Validate(
                        new FilterContext(Server.NamespaceUris, Server.TypeTree, context, Server.Telemetry));

                    if (ServiceResult.IsBad(result.Status))
                    {
                        errors[ii] = result.Status;
                        filterResults[ii] = result.ToEventFilterResult(
                            context.DiagnosticsMask,
                            context.StringTable,
                            m_logger);
                        continue;
                    }

                    // Part 4 §7.22.3: rejected select clauses are reported per clause while
                    // the item is still created (their event fields are returned as null).
                    if (result.HasSelectClauseErrors)
                    {
                        filterResults[ii] = result.ToEventFilterResult(
                            context.DiagnosticsMask,
                            context.StringTable,
                            m_logger);
                    }

                    // check if a valid node.
                    (object? handle, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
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

                    errors[ii] = MasterNodeManager.ValidateRolePermissions(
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
            if (!m_owner.TryGetCurrentGeneration(nodeManager, out NodeManagerGeneration? generation))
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
                return m_owner.GenerationReconciler.ChangeAllEventsSubscriptionAsync(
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
                return await m_owner.GenerationReconciler.ChangeAllEventsSubscriptionAsync(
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
                if (storedItem is not IStoredMonitoredItemInvalidation { IsTerminal: true })
                {
                    continue;
                }
                var monitoredItem = new MonitoredItem(
                    Server,
                    storedItem);
                ((IMonitoredItemGenerationBinding)monitoredItem).Invalidate(terminal: true);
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

                var monitoredItem = new MonitoredItem(
                    Server,
                    storedItem);
                ((IMonitoredItemGenerationBinding)monitoredItem).Invalidate(terminal: false);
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
                    (object? handle, IAsyncNodeManager? nodeManager) = await m_owner.GetManagerHandleAsync(item.NodeId, cancellationToken)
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);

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

            for (int ii = 0; ii < itemsToModify.Count; ii++)
            {
                // check for errors.
                if (ServiceResult.IsBad(errors[ii]) || monitoredItems[ii] == null)
                {
                    itemsToModify[ii].Processed = true;
                    continue;
                }

                // validate request parameters.
                errors[ii] = MasterNodeManager.ValidateMonitoredItemModifyRequest(itemsToModify[ii])!;

                if (ServiceResult.IsBad(errors[ii]))
                {
                    itemsToModify[ii].Processed = true;
                    continue;
                }

                if (monitoredItems[ii] is IMonitoredItemGenerationBinding { IsSourceUnavailable: true } &&
                    (monitoredItems[ii].MonitoredItemType & MonitoredItemTypeMask.DataChange) != 0)
                {
                    itemsToModify[ii].Processed = true;
                    if (monitoredItems[ii] is MonitoredItem unresolved)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        (ServiceResult? error, MonitoringFilterResult? result) =
                            unresolved.ModifyUnresolvedAttributes(
                                context, timestampsToReturn, itemsToModify[ii], m_configuration);
                        errors[ii] = error!;
                        filterResults[ii] = result!;
                    }
                    else
                    {
                        errors[ii] = StatusCodes.BadNotSupported;
                    }
                    continue;
                }

                // found at least one valid item.
                validItems = true;
                itemsToModify[ii].Processed = false;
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
                        errors,
                        filterResults,
                        cancellationToken)
                    .ConfigureAwait(false);

                // let each owning node manager modify the items it created. Data monitored
                // items are dispatched to their recorded owning NodeManager (grouped by
                // owner) rather than to visible routing-table managers only, so items still
                // owned by a shadow-retired generation are handled by that generation.
                await DispatchModifyToOwningNodeManagersAsync(
                        context,
                        timestampsToReturn,
                        monitoredItems,
                        itemsToModify,
                        errors,
                        filterResults,
                        cancellationToken)
                    .ConfigureAwait(false);

                // update results.
                for (int ii = 0; ii < errors.Count; ii++)
                {
                    if (!itemsToModify[ii].Processed)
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
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < itemsToModify.Count; ii++)
            {
                if (itemsToModify[ii].Processed)
                {
                    continue;
                }

                // all event subscriptions are handled by the event manager.
                if (monitoredItems[ii] is not IEventMonitoredItem monitoredItem ||
                    (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) == 0)
                {
                    continue;
                }

                MonitoredItemModifyRequest itemToModify = itemsToModify[ii];
                itemToModify.Processed = true;

                // check for a valid filter.
                if (itemToModify.RequestedParameters.Filter.IsNull)
                {
                    errors[ii] = StatusCodes.BadEventFilterInvalid;
                    continue;
                }

                // all event subscriptions required an event filter.

                if (!itemToModify.RequestedParameters.Filter.TryGetValue(out EventFilter? filter))
                {
                    errors[ii] = StatusCodes.BadEventFilterInvalid;
                    continue;
                }

                if (ExceedsSelectClauseLimit(filter!))
                {
                    errors[ii] = StatusCodes.BadEventFilterInvalid;
                    continue;
                }

                // validate the event filter.
                EventFilter.Result result = filter!.Validate(
                    new FilterContext(Server.NamespaceUris, Server.TypeTree, context, Server.Telemetry));

                if (ServiceResult.IsBad(result.Status))
                {
                    errors[ii] = result.Status;
                    filterResults[ii] = result.ToEventFilterResult(
                        context.DiagnosticsMask,
                        context.StringTable,
                        m_logger);
                    continue;
                }

                // Part 4 §7.22.3: rejected select clauses are reported per clause while
                // the item is still modified (their event fields are returned as null).
                if (result.HasSelectClauseErrors)
                {
                    filterResults[ii] = result.ToEventFilterResult(
                        context.DiagnosticsMask,
                        context.StringTable,
                        m_logger);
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
                        m_owner.GetAllEventNotificationDispatches(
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
                        MasterNodeManager.DisposeNotificationDispatches(dispatches);
                    }
                }
                // only subscribe to the node manager that owns the node.
                else if (monitoredItem is not IMonitoredItemGenerationBinding { IsSourceUnavailable: true })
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(destinationContext);
            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }
            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            var processedItems = new List<bool>(monitoredItems.Count);
            var effectiveTransferOptions = new MonitoredItemTransferOptions
            {
                DeferInitialValues = sendInitialValues ||
                    transferOptions.DeferInitialValues
            };

            // preset results for unknown nodes
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                IMonitoredItem? monitoredItem = monitoredItems[ii];
                bool isDetached = monitoredItem is IMonitoredItemGenerationBinding
                {
                    IsSourceUnavailable: true
                };
                processedItems.Add(
                    monitoredItem == null ||
                    isDetached);
                errors[ii] = isDetached
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadMonitoredItemIdInvalid);
            }

            List<(IAsyncNodeManager Owner, List<int> Indices)>? owners =
                GroupDataMonitoredItemsByOwner(
                    monitoredItems,
                    index => processedItems[index]);
            if (owners is not null)
            {
                foreach ((IAsyncNodeManager owner, List<int> indices) in owners)
                {
                    // Present only this owner's items as unprocessed.
                    bool[] ownedItems = new bool[monitoredItems.Count];
                    for (int ii = 0; ii < ownedItems.Length; ii++)
                    {
                        ownedItems[ii] = true;
                    }
                    foreach (int ii in indices)
                    {
                        ownedItems[ii] = false;
                    }

                    try
                    {
                        await owner.TransferMonitoredItemsAsync(
                                destinationContext,
                                sendInitialValues,
                                monitoredItems,
                                ownedItems,
                                errors,
                                effectiveTransferOptions,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception transferError)
                    {
                        m_logger.MonitoredItemTransferFailedForNodeManager(
                            transferError,
                            owner.GetType().Name);
                        foreach (int ii in indices)
                        {
                            errors[ii] = ServiceResult.Create(
                                transferError,
                                StatusCodes.BadUnexpectedError,
                                string.Empty);
                            ownedItems[ii] = true;
                            processedItems[ii] = true;
                        }
                        continue;
                    }

                    // Merge the owner's processed marks back into the shared list.
                    foreach (int ii in indices)
                    {
                        if (ownedItems[ii])
                        {
                            processedItems[ii] = true;
                        }
                    }
                }
            }

            return new MonitoredItemTransferTransaction(
                sendInitialValues,
                monitoredItems,
                errors);
        }

        private sealed class MonitoredItemTransferTransaction :
            IMonitoredItemTransferTransaction
        {
            public MonitoredItemTransferTransaction(
                bool sendInitialValues,
                IList<IMonitoredItem> monitoredItems,
                IList<ServiceResult> errors)
            {
                m_sendInitialValues = sendInitialValues;
                m_monitoredItems = monitoredItems;
                m_errors = errors;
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
                    if (monitoredItem is IMonitoredItemGenerationBinding
                        {
                            IsSourceUnavailable: true
                        } detachedMonitoredItem)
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);

            if (itemsToDelete == null)
            {
                throw new ArgumentNullException(nameof(itemsToDelete));
            }

            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            var processedItems = new List<bool>(itemsToDelete.Count);

            for (int ii = 0; ii < itemsToDelete.Count; ii++)
            {
                IMonitoredItem? monitoredItem = itemsToDelete[ii];
                bool isDetached = monitoredItem is IMonitoredItemGenerationBinding
                {
                    IsSourceUnavailable: true
                };
                processedItems.Add(
                    ServiceResult.IsBad(errors[ii]) ||
                    monitoredItem == null ||
                    isDetached);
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
                    processedItems,
                    errors,
                    cancellationToken)
                .ConfigureAwait(false);

            // call each owning node manager. Data monitored items are dispatched to their
            // recorded owning NodeManager (grouped by owner) so items owned by a
            // shadow-retired generation are deleted by that generation, draining it.
            await DispatchDataMonitoredItemsToOwningNodeManagersAsync(
                    itemsToDelete,
                    processedItems,
                    errors,
                    (owner, ownedItems) => DeleteMonitoredItemsFromOwnerAsync(
                        owner,
                        context,
                        itemsToDelete,
                        ownedItems,
                        errors,
                        cancellationToken),
                    notifyRetiredGenerationDrain: true,
                    cancellationToken)
                .ConfigureAwait(false);

            // fill results for unknown nodes.
            for (int ii = 0; ii < errors.Count; ii++)
            {
                // Retirement can release the native source after the initial detached check.
                // A subscription that already withdrew this item cannot bind it to a new source.
                if (itemsToDelete[ii] is IMonitoredItemGenerationBinding
                    {
                        IsRemoved: true,
                        IsSourceUnavailable: true
                    } &&
                    (itemsToDelete[ii].MonitoredItemType & MonitoredItemTypeMask.Events) == 0 &&
                    (ServiceResult.IsGood(errors[ii]) || errors[ii].StatusCode == StatusCodes.BadMonitoredItemIdInvalid))
                {
                    errors[ii] = ServiceResult.Good;
                    continue;
                }
                if (!processedItems[ii])
                {
                    errors[ii] = StatusCodes.BadMonitoredItemIdInvalid;
                }
            }
        }

        /// <summary>
        /// Deletes the data monitored items one owning NodeManager holds. The owner is read
        /// from each item before the NodeManager takes its monitored-item lock, so a lifecycle
        /// handoff (Replace or Remove) can release the item's source in between. The
        /// subscription has already removed the item, and the handoff releases a removed item
        /// instead of adopting it, so such an item counts as deleted rather than as
        /// <see cref="StatusCodes.BadMonitoredItemIdInvalid"/>.
        /// </summary>
        private static async ValueTask DeleteMonitoredItemsFromOwnerAsync(
            IAsyncNodeManager owner,
            OperationContext context,
            IList<IMonitoredItem> itemsToDelete,
            IList<bool> ownedItems,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken)
        {
            bool[] offered = new bool[ownedItems.Count];
            for (int ii = 0; ii < offered.Length; ii++)
            {
                offered[ii] = !ownedItems[ii];
            }

            await owner.DeleteMonitoredItemsAsync(
                    context,
                    itemsToDelete,
                    ownedItems,
                    errors,
                    cancellationToken)
                .ConfigureAwait(false);

            for (int ii = 0; ii < offered.Length; ii++)
            {
                if (!offered[ii] ||
                    (ownedItems[ii] && errors[ii]?.StatusCode != StatusCodes.BadMonitoredItemIdInvalid) ||
                    itemsToDelete[ii] is not IMonitoredItemGenerationBinding { IsRemoved: true } ||
                    ReferenceEquals(itemsToDelete[ii].NodeManager, owner))
                {
                    continue;
                }

                // The source moved away from the owner while the delete was in flight.
                ownedItems[ii] = true;
                errors[ii] = ServiceResult.Good;
            }
        }

        /// <summary>
        /// Delete monitored items for event subscriptions.
        /// </summary>
        private async ValueTask DeleteMonitoredItemsForEventsAsync(
            OperationContext context,
            uint subscriptionId,
            IList<IMonitoredItem> monitoredItems,
            List<bool> processedItems,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            bool retiredGenerationDrained = false;
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                if (processedItems[ii])
                {
                    continue;
                }

                // all event subscriptions are handled by the event manager.
                if (monitoredItems[ii] is not IEventMonitoredItem monitoredItem ||
                    (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) == 0)
                {
                    continue;
                }

                IAsyncNodeManager? owningNodeManager = monitoredItem.NodeManager;
                object? sourceHandle = monitoredItem.ManagerHandle;
                processedItems[ii] = true;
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
                        dispatches = m_owner.GetAllEventUnsubscribeDispatches();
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
                        foreach (NodeManagerGeneration retiring in m_owner.RetiringEventGenerations)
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
                        MasterNodeManager.DisposeNotificationDispatches(dispatches);
                    }
                }
            }

            if (retiredGenerationDrained)
            {
                m_owner.NotifyRetiredGenerationDrainObserver();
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
            using OperationContext.RoutingScope requestRouting = CaptureRouting(context);

            if (itemsToModify == null)
            {
                throw new ArgumentNullException(nameof(itemsToModify));
            }

            if (errors == null)
            {
                throw new ArgumentNullException(nameof(errors));
            }

            // call each node manager.
            var processedItems = new List<bool>(itemsToModify.Count);

            for (int ii = 0; ii < itemsToModify.Count; ii++)
            {
                IMonitoredItem? monitoredItem = itemsToModify[ii];
                bool isDetached = monitoredItem is IMonitoredItemGenerationBinding
                {
                    IsSourceUnavailable: true
                };
                processedItems.Add(
                    ServiceResult.IsBad(errors[ii]) ||
                    monitoredItem == null ||
                    isDetached);
                if (isDetached && monitoredItem is not null && ServiceResult.IsGood(errors[ii]))
                {
                    MonitoringMode previousMode =
                        monitoredItem.SetMonitoringMode(monitoringMode);
                    if (monitoringMode == MonitoringMode.Reporting &&
                        previousMode != MonitoringMode.Reporting)
                    {
                        ((IMonitoredItemGenerationBinding)monitoredItem).EnsureLostNodeNotification();
                    }
                    errors[ii] = ServiceResult.Good;
                }
            }

            // delete items for event filters.
            SetMonitoringModeForEvents(
                context,
                monitoringMode,
                itemsToModify,
                processedItems,
                errors,
                cancellationToken);

            // set the monitoring mode on each owning node manager. Data monitored items are
            // dispatched to their recorded owning NodeManager (grouped by owner) so items
            // owned by a shadow-retired generation are handled by that generation.
            await DispatchDataMonitoredItemsToOwningNodeManagersAsync(
                    itemsToModify,
                    processedItems,
                    errors,
                    (owner, ownedItems) => owner.SetMonitoringModeAsync(
                        context,
                        monitoringMode,
                        itemsToModify,
                        ownedItems,
                        errors,
                        cancellationToken),
                    notifyRetiredGenerationDrain: false,
                    cancellationToken)
                .ConfigureAwait(false);

            // fill results for unknown nodes.
            for (int ii = 0; ii < errors.Count; ii++)
            {
                if (!processedItems[ii])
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
            List<bool> processedItems,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                if (processedItems[ii])
                {
                    continue;
                }

                // all event subscriptions are handled by the event manager.
                if (monitoredItems[ii] is not IEventMonitoredItem monitoredItem ||
                    (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) == 0)
                {
                    continue;
                }

                processedItems[ii] = true;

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
        /// Groups the unprocessed data monitored items by their recorded owning
        /// NodeManager (by reference), preserving the original index of each item. Event
        /// items and items already handled (processed) or unknown (null) are skipped.
        /// </summary>
        private static List<(IAsyncNodeManager Owner, List<int> Indices)>?
            GroupDataMonitoredItemsByOwner(
                IList<IMonitoredItem> monitoredItems,
                Func<int, bool> isProcessed)
        {
            List<(IAsyncNodeManager Owner, List<int> Indices)>? owners = null;
            Dictionary<object, int>? ownerIndex = null;
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                if (isProcessed(ii) || monitoredItems[ii] == null)
                {
                    continue;
                }

                IAsyncNodeManager? owner = monitoredItems[ii].NodeManager;
                if (owner is null)
                {
                    continue;
                }

                owners ??= [];
                ownerIndex ??= new Dictionary<object, int>(RefEqualityComparer.Default);
                if (!ownerIndex.TryGetValue(owner, out int group))
                {
                    owners.Add((owner, []));
                    group = owners.Count - 1;
                    ownerIndex[owner] = group;
                }

                owners[group].Indices.Add(ii);
            }

            return owners;
        }

        /// <summary>
        /// Dispatches an ownership-sensitive data monitored item operation to each item's
        /// recorded owning NodeManager rather than to the visible routing-table managers.
        /// Each owner is offered only the items it owns (all other indices are pre-marked
        /// processed) so a same-namespace replacement generation can never claim monitored
        /// items still owned by a shadow-retired generation. Owners that are no longer
        /// registered in the routing table are shadow-retired generations; when
        /// <paramref name="notifyRetiredGenerationDrain"/> is set the registered drain
        /// observer is notified afterwards so retired generations can be torn down once
        /// their monitored items drain.
        /// </summary>
        private async ValueTask DispatchDataMonitoredItemsToOwningNodeManagersAsync(
            IList<IMonitoredItem> monitoredItems,
            List<bool> processedItems,
            IList<ServiceResult> errors,
            Func<IAsyncNodeManager, IList<bool>, ValueTask> dispatch,
            bool notifyRetiredGenerationDrain,
            CancellationToken cancellationToken)
        {
            List<(IAsyncNodeManager Owner, List<int> Indices)>? owners =
                GroupDataMonitoredItemsByOwner(
                    monitoredItems,
                    index => processedItems[index]);
            if (owners is null)
            {
                return;
            }

            bool retiredGenerationDrained = false;
            foreach ((IAsyncNodeManager owner, List<int> indices) in owners)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Present only this owner's items as unprocessed.
                bool[] ownedItems = new bool[monitoredItems.Count];
                for (int ii = 0; ii < ownedItems.Length; ii++)
                {
                    ownedItems[ii] = true;
                }
                foreach (int ii in indices)
                {
                    ownedItems[ii] = false;
                }

                try
                {
                    await dispatch(owner, ownedItems).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ServiceResult failure = GetMonitoredItemDispatchFailure(owner, ex);
                    foreach (int ii in indices)
                    {
                        errors[ii] ??= failure;
                        ownedItems[ii] = true;
                    }
                }

                // Merge the owner's processed marks back into the shared list.
                foreach (int ii in indices)
                {
                    if (ownedItems[ii])
                    {
                        processedItems[ii] = true;
                    }
                }

                if (notifyRetiredGenerationDrain && !m_nodeManagers.Contains(owner))
                {
                    retiredGenerationDrained = true;
                }
            }

            if (retiredGenerationDrained)
            {
                m_owner.NotifyRetiredGenerationDrainObserver();
            }
        }

        /// <summary>
        /// Dispatches Modify to each data monitored item's recorded owning NodeManager.
        /// Modify tracks per-item completion through <see cref="MonitoredItemModifyRequest.Processed"/>
        /// rather than a processed-flag list, so each owner is isolated by temporarily
        /// marking every item it does not own as processed for the duration of its call.
        /// </summary>
        private async ValueTask DispatchModifyToOwningNodeManagersAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            IList<IMonitoredItem> monitoredItems,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterResults,
            CancellationToken cancellationToken)
        {
            List<(IAsyncNodeManager Owner, List<int> Indices)>? owners =
                GroupDataMonitoredItemsByOwner(
                    monitoredItems,
                    index => itemsToModify[index].Processed);
            if (owners is null)
            {
                return;
            }

            foreach ((IAsyncNodeManager owner, List<int> indices) in owners)
            {
                bool[] ownedItems = new bool[monitoredItems.Count];
                foreach (int ii in indices)
                {
                    ownedItems[ii] = true;
                }

                // Temporarily mark every item this owner does not own as processed so it
                // only touches its own items, then restore them for the next owner.
                var masked = new List<int>();
                for (int ii = 0; ii < monitoredItems.Count; ii++)
                {
                    if (!ownedItems[ii] && !itemsToModify[ii].Processed)
                    {
                        itemsToModify[ii].Processed = true;
                        masked.Add(ii);
                    }
                }

                try
                {
                    await owner.ModifyMonitoredItemsAsync(
                            context,
                            timestampsToReturn,
                            monitoredItems,
                            itemsToModify,
                            errors,
                            filterResults,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ServiceResult failure = GetMonitoredItemDispatchFailure(owner, exception);
                    foreach (int index in indices)
                    {
                        errors[index] ??= failure;
                        itemsToModify[index].Processed = true;
                    }
                }
                finally
                {
                    foreach (int ii in masked)
                    {
                        itemsToModify[ii].Processed = false;
                    }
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

            error = MasterNodeManager.ValidateMonitoringAttributes(attributes);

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
                error = MasterNodeManager.ValidateMonitoringFilter(attributes.Filter);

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
            // check for null structure.
            if (callMethodRequest == null)
            {
                return StatusCodes.BadStructureMissing;
            }

            // check object id.
            if (callMethodRequest.ObjectId.IsNull)
            {
                return StatusCodes.BadNodeIdInvalid;
            }

            // check method id.
            if (callMethodRequest.MethodId.IsNull)
            {
                return StatusCodes.BadMethodInvalid;
            }

            (_, IAsyncNodeManager? nodeManager) = await GetManagerHandleAsync(
                operationContext, callMethodRequest.ObjectId, cancellationToken)
                    .ConfigureAwait(false);

            if (nodeManager == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            // Method resolution fallback is provided by the IAsyncNodeManager adapter path.
            MethodState method;
            try
            {
                method = await nodeManager.FindMethodStateAsync(
                    operationContext,
                    callMethodRequest,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                return new ServiceResult(exception);
            }

            if (method != null)
            {
                // Part 3 §8.55 Call: the Call bit must be granted on the Object (or
                // ObjectType) passed as ObjectId and on the Method. The Object's
                // AccessRestrictions apply as well (Part 3 §8.56).
                ServiceResult objectResult = await ValidatePermissionsAsync(
                        operationContext,
                        callMethodRequest.ObjectId,
                        PermissionType.Call,
                        uniqueNodesReadAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (ServiceResult.IsBad(objectResult))
                {
                    return objectResult;
                }

                // check access rights and role permissions of the method that is
                // executed, which can be the declaration on a type definition.
                return await ValidateMethodPermissionsAsync(
                        operationContext,
                        nodeManager,
                        method,
                        uniqueNodesReadAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return StatusCodes.Good;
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

            (object? nodeHandle, IAsyncNodeManager? nodeManager, NodeState? node) =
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
                Server.TryGetCoreNodeManager() as AsyncCustomNodeManager;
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
        internal ValueTask<ServiceResult?> ValidateReadRequestAsync(
            OperationContext operationContext,
            ReadValueId readValueId,
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            return ValidateReadRequestAsync(
                operationContext,
                readValueId,
                null,
                0,
                uniqueNodesReadAttributes,
                permissionsOnly,
                routeHandle: false,
                cancellationToken);
        }

        /// <summary>
        /// Validates an attribute read and the permissions required by its requested attribute,
        /// and with <paramref name="routeHandle"/> keeps the handle of the node for the read
        /// (see <see cref="ValidateReadPermissionsAndRouteHandleAsync"/>). The parsed index range
        /// and the routed handle are kept in the element <paramref name="index"/> of
        /// <paramref name="states"/>, when given.
        /// </summary>
        private async ValueTask<ServiceResult?> ValidateReadRequestAsync(
            OperationContext operationContext,
            ReadValueId readValueId,
            NodeOperationState[]? states,
            int index,
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes,
            bool permissionsOnly,
            bool routeHandle,
            CancellationToken cancellationToken)
        {
            ServiceResult? serviceResult = ReadValueId.Validate(readValueId, out NumericRange parsedIndexRange);
            if (states != null)
            {
                states[index].ParsedIndexRange = parsedIndexRange;
            }

            if (ServiceResult.IsGood(serviceResult))
            {
                //any attribute other than Value or RolePermissions
                PermissionType requestedPermission = PermissionType.Browse;
                if (readValueId.AttributeId == Attributes.RolePermissions)
                {
                    requestedPermission = PermissionType.ReadRolePermissions;
                }
                else if (readValueId.AttributeId == Attributes.Value)
                {
                    requestedPermission = PermissionType.Read;
                }

                if (routeHandle && states != null)
                {
                    return await ValidateReadPermissionsAndRouteHandleAsync(
                            operationContext,
                            readValueId.NodeId,
                            states,
                            index,
                            requestedPermission,
                            uniqueNodesReadAttributes,
                            permissionsOnly,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                // check access rights and role permissions
                serviceResult = await ValidatePermissionsAsync(
                        operationContext,
                        readValueId.NodeId,
                        requestedPermission,
                        uniqueNodesReadAttributes,
                        permissionsOnly,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            return serviceResult;
        }

        /// <summary>
        /// Validates the permissions of a read like
        /// <see cref="ValidatePermissionsAsync(OperationContext, NodeId, PermissionType, Dictionary{NodeId, Variant[]}?, bool, CancellationToken)"/>
        /// and keeps the handle of an in-memory node of an <see cref="AsyncCustomNodeManager"/>
        /// in <see cref="NodeOperationState.Handle"/>, so the node manager reads through it (see
        /// <see cref="AsyncCustomNodeManager.GetRoutedHandle"/>).
        /// </summary>
        /// <remarks>
        /// Only a handle the node manager returned already resolved and validated is routed:
        /// the permission check may validate a handle of a node that is not in memory, which
        /// the read must still validate itself.
        /// </remarks>
        private async ValueTask<ServiceResult> ValidateReadPermissionsAndRouteHandleAsync(
            OperationContext context,
            NodeId nodeId,
            NodeOperationState[] states,
            int index,
            PermissionType requestedPermission,
            Dictionary<NodeId, Variant[]>? uniqueNodesReadAttributes,
            bool permissionsOnly,
            CancellationToken cancellationToken)
        {
            // a handle routed for an earlier read with the same state is stale.
            if (states[index].Handle is NodeHandle { RoutedBy: not null })
            {
                states[index].Handle = null;
            }

            if (context.Session == null && context.UserIdentity == null && context.ChannelContext == null)
            {
                return StatusCodes.Good;
            }

            (object? nodeHandle, IAsyncNodeManager? nodeManager, NodeState? node) =
                await ResolveNodeForValidationAsync(context, nodeId, cancellationToken)
                    .ConfigureAwait(false);

            if (nodeManager is AsyncCustomNodeManager owner &&
                nodeHandle is NodeHandle { Validated: true, Node: not null } resolved &&
                states[index].Handle == null)
            {
                resolved.RoutedBy = owner;
                states[index].Handle = resolved;
            }

            return await ValidatePermissionsAsync(
                    context,
                    nodeId,
                    nodeManager,
                    nodeHandle,
                    node,
                    requestedPermission,
                    uniqueNodesReadAttributes,
                    permissionsOnly,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Validates an attribute write and the permissions required by its target attribute.
        /// </summary>
        internal ValueTask<ServiceResult?> ValidateWriteRequestAsync(
            OperationContext operationContext,
            WriteValue writeValue,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes = null,
            bool permissionsOnly = false,
            CancellationToken cancellationToken = default)
        {
            return ValidateWriteRequestAsync(
                operationContext,
                writeValue,
                null,
                0,
                uniqueNodesServiceAttributes,
                permissionsOnly,
                cancellationToken);
        }

        /// <summary>
        /// Validates an attribute write and the permissions required by its target attribute, and
        /// keeps the parsed index range in the element <paramref name="index"/> of
        /// <paramref name="states"/>, when given.
        /// </summary>
        private async ValueTask<ServiceResult?> ValidateWriteRequestAsync(
            OperationContext operationContext,
            WriteValue writeValue,
            NodeOperationState[]? states,
            int index,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributes,
            bool permissionsOnly,
            CancellationToken cancellationToken)
        {
            ServiceResult? serviceResult = WriteValue.Validate(writeValue, out NumericRange parsedIndexRange);
            if (states != null)
            {
                states[index].ParsedIndexRange = parsedIndexRange;
            }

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
                PermissionType requiredPermission = MasterNodeManager.DetermineHistoryAccessPermission(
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
                (object? nodeHandle, IAsyncNodeManager? nodeManager, NodeState? node) =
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
        private async ValueTask<(object? Handle, IAsyncNodeManager? NodeManager, NodeState? Node)> ResolveNodeForValidationAsync(
            OperationContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            NodeManagerRoutingTable.RoutingSnapshot snapshot = GetRouting(context);
            if (m_handleLookupOverride is null)
            {
                return await ResolveNodeOrHandleAsync(nodeId, snapshot, context.Readiness, findNode: true,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            (object? handle, IAsyncNodeManager? nodeManager) =
                await GetOverriddenManagerHandleAsync(context, nodeId, snapshot, context.Readiness, cancellationToken)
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
            object? nodeHandle,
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
            object? nodeHandle,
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
                object? nodeHandle,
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
            ServiceResult result = MasterNodeManager.ValidateRolePermissions(
                Server,
                context,
                nodeMetadata,
                requestedPermission,
                m_logger);
            return ServiceResult.IsGood(result)
                ? MasterNodeManager.ValidateAccessRestrictions(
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
                if (allEvents && m_owner.TryGetCurrentGeneration(owner, out NodeManagerGeneration? generation))
                {
                    result = await m_owner.GenerationReconciler.ChangeAllEventsSubscriptionAsync(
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
                ServiceResult result = await m_owner.GenerationReconciler.ChangeAllEventsSubscriptionAsync(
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

        private readonly MonitoredItemIdFactory m_monitoredItemIdFactory = new();
        private readonly MasterNodeManager m_owner;
        private readonly NodeManagerRoutingTable m_nodeManagers;
        private readonly ILogger m_logger;

        /// <summary>
        /// Server-wide queue and sampling limits for items without a bound source.
        /// </summary>
        private readonly ServerConfiguration m_configuration;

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
        /// The derived master's lookup override, bound once rather than inspected on a hot path.
        /// </summary>
        private readonly Func<OperationContext?, NodeId, CancellationToken,
            ValueTask<(object? handle, IAsyncNodeManager? nodeManager)>>? m_handleLookupOverride;

        /// <summary>
        /// Reads through the override owners first and then the other node managers without the overrides.
        /// </summary>
        private static async ValueTask ReadWithOverridesAsync(
            NodeManagerRoutingTable.RoutingSnapshot snapshot,
            IAsyncNodeManager[] dispatchOrder,
            NamespaceRoutes routes,
            OperationContext context,
            double maxAge,
            ArrayOf<ReadValueId> nodesToRead,
            NodeOperationState[] states,
            DataValue[] values,
            IList<DataValue> valueList,
            IList<ServiceResult> errorList,
            bool[]? unread,
            CancellationToken cancellationToken)
        {
            await DispatchOverridesAsync(
                snapshot,
                nodesToRead.Count,
                index => nodesToRead[index].NodeId,
                states,
                nodeManager => ReadWithBudgetAsync(
                    nodeManager, context, maxAge, nodesToRead, states, values, valueList, errorList, unread,
                    cancellationToken),
                context.Readiness).ConfigureAwait(false);
            foreach (IAsyncNodeManager nodeManager in dispatchOrder)
            {
                if (!routes.Includes(nodeManager) ||
                    !CanDispatchTo(snapshot, nodeManager, context.Readiness))
                {
                    continue;
                }

                await DispatchWithoutOverridesAsync(
                    snapshot,
                    nodesToRead.Count,
                    index => nodesToRead[index].NodeId,
                    states,
                    () => ReadWithBudgetAsync(
                        nodeManager, context, maxAge, nodesToRead, states, values, valueList, errorList, unread,
                        cancellationToken))
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Reads through one node manager and charges the values it did not charge itself against the
        /// response budget.
        /// </summary>
        private static async ValueTask ReadWithBudgetAsync(
            IAsyncNodeManager nodeManager,
            OperationContext context,
            double maxAge,
            ArrayOf<ReadValueId> nodesToRead,
            NodeOperationState[] states,
            DataValue[] values,
            IList<DataValue> valueList,
            IList<ServiceResult> errorList,
            bool[]? unread,
            CancellationToken cancellationToken)
        {
            int count = nodesToRead.Count;
            long remaining = 0;
            if (unread != null)
            {
                // Snapshot after routing masks are applied, so masked items are never charged.
                for (int ii = 0; ii < count; ii++)
                {
                    unread[ii] = !states[ii].Processed;
                }
                remaining = context.ResponseBytesRemaining;
            }

            await nodeManager.ReadAsync(
                context, maxAge, nodesToRead, states, valueList, errorList, cancellationToken).ConfigureAwait(false);

            if (unread == null)
            {
                return;
            }

            // A manager that left the budget unchanged did not charge its own results.
            if (context.ResponseBytesRemaining == remaining)
            {
                long responseBytes = 0;
                for (int ii = 0; ii < count && responseBytes <= remaining; ii++)
                {
                    if (unread[ii] && states[ii].Processed)
                    {
                        responseBytes += ResponseSizeEstimator.EstimateValue(values[ii]);
                    }
                }
                context.TryChargeResponse(responseBytes);
            }
            if (context.ResponseBudgetExceeded)
            {
                throw new ServiceResultException(
                    StatusCodes.BadResponseTooLarge,
                    "The values of the Read exceed the response size limit.");
            }
        }

        /// <summary>
        /// Dispatches only exact override requests to each owner in the selected routing view, for a
        /// service that keeps the processing state of its operations in <paramref name="states"/>.
        /// </summary>
        private static async ValueTask DispatchOverridesAsync(
            NodeManagerRoutingTable.RoutingSnapshot snapshot,
            int count,
            Func<int, NodeId> nodeId,
            NodeOperationState[] states,
            Func<IAsyncNodeManager, ValueTask> dispatch,
            NodeManagerReadinessScope? readiness)
        {
            foreach (IAsyncNodeManager manager in snapshot.NodeOverrides.Values.Distinct())
            {
                if (!CanDispatchTo(snapshot, manager, readiness))
                {
                    continue;
                }
                var masked = new List<int>();
                bool selected = false;
                for (int ii = 0; ii < count; ii++)
                {
                    if (states[ii].Processed)
                    {
                        continue;
                    }
                    if (snapshot.NodeOverrides.TryGetValue(nodeId(ii), out IAsyncNodeManager? owner) &&
                        ReferenceEquals(owner, manager))
                    {
                        selected = true;
                    }
                    else
                    {
                        states[ii].Processed = true;
                        masked.Add(ii);
                    }
                }
                try
                {
                    if (selected)
                    {
                        await dispatch(manager).ConfigureAwait(false);
                    }
                }
                finally
                {
                    foreach (int index in masked)
                    {
                        states[index].Processed = false;
                    }
                }
            }
        }

        /// <summary>
        /// Excludes exact override requests from the ordinary manager dispatch, for a service that
        /// keeps the processing state of its operations in <paramref name="states"/>.
        /// </summary>
        private static async ValueTask DispatchWithoutOverridesAsync(
            NodeManagerRoutingTable.RoutingSnapshot snapshot,
            int count,
            Func<int, NodeId> nodeId,
            NodeOperationState[] states,
            Func<ValueTask> dispatch)
        {
            if (snapshot.NodeOverrides.Count == 0)
            {
                await dispatch().ConfigureAwait(false);
                return;
            }
            var masked = new List<int>();
            for (int ii = 0; ii < count; ii++)
            {
                if (!states[ii].Processed && snapshot.NodeOverrides.ContainsKey(nodeId(ii)))
                {
                    states[ii].Processed = true;
                    masked.Add(ii);
                }
            }
            try
            {
                await dispatch().ConfigureAwait(false);
            }
            finally
            {
                foreach (int index in masked)
                {
                    states[index].Processed = false;
                }
            }
        }

        /// <summary>
        /// Dispatches only exact override requests to each owner in the selected routing view.
        /// </summary>
        /// <typeparam name="T">The service request item type.</typeparam>
        private static async ValueTask DispatchOverridesAsync<T>(
            NodeManagerRoutingTable.RoutingSnapshot snapshot,
            ArrayOf<T> items,
            Func<T, NodeId> nodeId,
            Func<T, bool> processed,
            Action<T, bool> setProcessed,
            Func<IAsyncNodeManager, ValueTask> dispatch,
            NodeManagerReadinessScope? readiness)
        {
            foreach (IAsyncNodeManager manager in snapshot.NodeOverrides.Values.Distinct())
            {
                if (!CanDispatchTo(snapshot, manager, readiness))
                {
                    continue;
                }
                var masked = new List<T>();
                bool selected = false;
                foreach (T item in items)
                {
                    if (processed(item))
                    {
                        continue;
                    }
                    if (snapshot.NodeOverrides.TryGetValue(nodeId(item), out IAsyncNodeManager? owner) &&
                        ReferenceEquals(owner, manager))
                    {
                        selected = true;
                    }
                    else
                    {
                        setProcessed(item, true);
                        masked.Add(item);
                    }
                }
                try
                {
                    if (selected)
                    {
                        await dispatch(manager).ConfigureAwait(false);
                    }
                }
                finally
                {
                    foreach (T item in masked)
                    {
                        setProcessed(item, false);
                    }
                }
            }
        }

        /// <summary>
        /// Excludes exact override requests from the ordinary manager dispatch.
        /// </summary>
        /// <typeparam name="T">The service request item type.</typeparam>
        private static async ValueTask DispatchWithoutOverridesAsync<T>(
            NodeManagerRoutingTable.RoutingSnapshot snapshot,
            ArrayOf<T> items,
            Func<T, NodeId> nodeId,
            Func<T, bool> processed,
            Action<T, bool> setProcessed,
            Func<ValueTask> dispatch)
        {
            if (snapshot.NodeOverrides.Count == 0)
            {
                await dispatch().ConfigureAwait(false);
                return;
            }
            var masked = new List<T>();
            foreach (T item in items)
            {
                if (!processed(item) && snapshot.NodeOverrides.ContainsKey(nodeId(item)))
                {
                    setProcessed(item, true);
                    masked.Add(item);
                }
            }
            try
            {
                await dispatch().ConfigureAwait(false);
            }
            finally
            {
                foreach (T item in masked)
                {
                    setProcessed(item, false);
                }
            }
        }

        /// <summary>
        /// Collects namespace routes for valid operations in a service call.
        /// </summary>
        /// <remarks>
        /// Every manager registered for a requested namespace is called in dispatch order.
        /// A namespace without a route calls every manager.
        /// </remarks>
        private struct NamespaceRoutes
        {
            /// <summary>
            /// Adds the route of the namespace of a node.
            /// </summary>
            public void Include(
                IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> namespaceManagers,
                NodeId nodeId)
            {
                if (m_all)
                {
                    return;
                }
                if (!namespaceManagers.TryGetValue(nodeId.NamespaceIndex,
                    out IReadOnlyList<IAsyncNodeManager>? route))
                {
                    m_all = true;
                    return;
                }
                if (m_first == null)
                {
                    m_first = route;
                    return;
                }
                if (ReferenceEquals(m_first, route))
                {
                    return;
                }
                m_more ??= [];
                for (int ii = 0; ii < m_more.Count; ii++)
                {
                    if (ReferenceEquals(m_more[ii], route))
                    {
                        return;
                    }
                }
                m_more.Add(route);
            }

            /// <summary>
            /// Returns true if the node manager serves one of the included namespaces.
            /// </summary>
            public readonly bool Includes(IAsyncNodeManager nodeManager)
            {
                if (m_all)
                {
                    return true;
                }
                if (m_first != null && Contains(m_first, nodeManager))
                {
                    return true;
                }
                if (m_more != null)
                {
                    for (int ii = 0; ii < m_more.Count; ii++)
                    {
                        if (Contains(m_more[ii], nodeManager))
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            /// <summary>
            /// Matches by reference: a routing view's namespace routes hold its registered owner objects.
            /// </summary>
            private static bool Contains(IReadOnlyList<IAsyncNodeManager> route, IAsyncNodeManager nodeManager)
            {
                for (int ii = 0; ii < route.Count; ii++)
                {
                    if (ReferenceEquals(route[ii], nodeManager))
                    {
                        return true;
                    }
                }
                return false;
            }

            private bool m_all;
            private IReadOnlyList<IAsyncNodeManager>? m_first;
            private List<IReadOnlyList<IAsyncNodeManager>>? m_more;
        }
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
    }
}
