// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Decides which Nodes and References are in a View for one Browse of a Node, including
    /// the pages read with BrowseNext.
    /// </summary>
    /// <remarks>
    /// Every Node of a View is accessible from the View Node (OPC 10000-3, 5.4), so a Node is
    /// in the View when hierarchical References lead from the View Node to it. The Node is
    /// followed upwards through its inverse References, which visits its few ancestors and not
    /// the whole content of the View. A View may organize Nodes of other node managers without
    /// adding an inverse Reference to them, so the References of the View Node and of its own
    /// child Nodes are followed downwards when the way up does not lead to the View Node.
    /// This is done once and kept for the following pages. Only NodeIds are kept, so a saved
    /// continuation point does not hold on to a routing view or its node managers.
    /// The class is not thread safe.
    /// </remarks>
    internal sealed class ViewMembership
    {
        private readonly IServerInternal m_server;
        private readonly NodeId m_viewId;
        private readonly HashSet<NodeId> m_members;
        private readonly HashSet<NodeId> m_outside = [];
        private bool m_expanded;

        private ViewMembership(IServerInternal server, NodeId viewId)
        {
            m_server = server;
            m_viewId = viewId;
            m_members = [viewId];
        }

        /// <summary>
        /// Creates the membership of a View.
        /// </summary>
        /// <returns>The membership, or <c>null</c> when nothing is filtered: no View is
        /// requested, or its owner does not provide the state of the View Node.</returns>
        public static ValueTask<ViewMembership?> CreateAsync(
            IServerInternal server,
            ServerSystemContext context,
            ViewDescription? view,
            CancellationToken cancellationToken)
        {
            return ViewDescription.IsDefault(view)
                ? default
                : CreateCoreAsync(server, context, view!.ViewId, cancellationToken);
        }

        private static async ValueTask<ViewMembership?> CreateCoreAsync(
            IServerInternal server,
            ServerSystemContext context,
            NodeId viewId,
            CancellationToken cancellationToken)
        {
            var membership = new ViewMembership(server, viewId);
            NodeState? view = await membership.ResolveAsync(context, viewId, cancellationToken).ConfigureAwait(false);
            return view == null ? null : membership;
        }

        /// <summary>
        /// Checks if a Reference of a Node of the View is in the View.
        /// </summary>
        public ValueTask<bool> ContainsReferenceAsync(
            ServerSystemContext context,
            IReference reference,
            CancellationToken cancellationToken)
        {
            // the target of a forward hierarchical Reference is accessible through its source.
            if (!reference.IsInverse &&
                m_server.TypeTree.IsTypeOf(reference.ReferenceTypeId, ReferenceTypeIds.HierarchicalReferences))
            {
                return new ValueTask<bool>(true);
            }
            NodeId targetId = ToLocalId(reference.TargetId);
            return targetId.IsNull
                ? new ValueTask<bool>(false)
                : ContainsNodeAsync(
                    context, targetId, (reference as NodeStateReference)?.Target, cancellationToken);
        }

        /// <summary>
        /// Checks if a Node is in the View.
        /// </summary>
        /// <param name="context">The context of the current request.</param>
        /// <param name="nodeId">The NodeId of the Node.</param>
        /// <param name="node">The Node, if the caller has it.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public async ValueTask<bool> ContainsNodeAsync(
            ServerSystemContext context,
            NodeId nodeId,
            NodeState? node,
            CancellationToken cancellationToken)
        {
            if (m_members.Contains(nodeId))
            {
                return true;
            }
            if (m_outside.Contains(nodeId))
            {
                return false;
            }

            var visited = new HashSet<NodeId> { nodeId };
            var pending = new Queue<(NodeId NodeId, NodeState? Node)>();
            pending.Enqueue((nodeId, node));
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (NodeId currentId, NodeState? current) = pending.Dequeue();
                current ??= await ResolveAsync(context, currentId, cancellationToken).ConfigureAwait(false);
                if (current == null)
                {
                    continue;
                }

                using INodeBrowser browser = Browse(context, current, BrowseDirection.Inverse);
                while (await browser.NextAsync(cancellationToken).ConfigureAwait(false) is { } reference)
                {
                    NodeId parentId = ToLocalId(reference.TargetId);
                    if (parentId.IsNull)
                    {
                        continue;
                    }
                    if (m_members.Contains(parentId))
                    {
                        m_members.Add(nodeId);
                        return true;
                    }
                    if (!m_outside.Contains(parentId) && visited.Add(parentId))
                    {
                        pending.Enqueue((parentId, (reference as NodeStateReference)?.Target));
                    }
                }
            }

            if (!m_expanded)
            {
                await ExpandAsync(context, cancellationToken).ConfigureAwait(false);
                if (visited.Overlaps(m_members))
                {
                    m_members.Add(nodeId);
                    return true;
                }
            }

            // none of the ancestors is in the View either.
            m_outside.UnionWith(visited);
            return false;
        }

        /// <summary>
        /// Adds the targets of the View Node and of its own child Nodes to the members.
        /// </summary>
        private async ValueTask ExpandAsync(ServerSystemContext context, CancellationToken cancellationToken)
        {
            var visited = new HashSet<NodeId> { m_viewId };
            var organizers = new Queue<NodeState>();
            var children = new List<BaseInstanceState>();
            NodeState? view = await ResolveAsync(context, m_viewId, cancellationToken).ConfigureAwait(false);
            if (view != null)
            {
                organizers.Enqueue(view);
            }
            while (organizers.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                NodeState organizer = organizers.Dequeue();
                using (INodeBrowser browser = Browse(context, organizer, BrowseDirection.Forward))
                {
                    while (await browser.NextAsync(cancellationToken).ConfigureAwait(false) is { } reference)
                    {
                        NodeId targetId = ToLocalId(reference.TargetId);
                        if (!targetId.IsNull)
                        {
                            m_members.Add(targetId);
                        }
                    }
                }
                children.Clear();
                organizer.GetChildren(context, children);
                foreach (BaseInstanceState child in children)
                {
                    if (!child.NodeId.IsNull && !visited.Add(child.NodeId))
                    {
                        continue;
                    }
                    // another node manager may have replaced the child.
                    NodeState? current = ((INodeStateReferenceView)context).IsOverridden(child.NodeId)
                        ? await ResolveAsync(context, child.NodeId, cancellationToken).ConfigureAwait(false)
                        : child;
                    if (current != null)
                    {
                        organizers.Enqueue(current);
                    }
                }
            }
            m_expanded = true;
        }

        /// <summary>
        /// Finds a Node through the routes of the request. A node manager that creates its Nodes
        /// on demand creates the Node.
        /// </summary>
        private async ValueTask<NodeState?> ResolveAsync(
            ServerSystemContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            (NodeHandle? handle, IAsyncNodeManager? nodeManager) = await m_server.NodeManager
                .ResolveManagerHandleAsync(context.OperationContext, nodeId, cancellationToken).ConfigureAwait(false);
            if (handle == null)
            {
                return null;
            }
            return handle.Node == null && nodeManager is AsyncCustomNodeManager owner
                ? await owner.ResolveHandleAsync(context.OperationContext, handle, cancellationToken)
                    .ConfigureAwait(false)
                : handle.Node;
        }

        /// <summary>
        /// Returns the NodeId of a target in this server, or a null NodeId for a target in
        /// another server, which must not be confused with the local Node of the same NodeId.
        /// </summary>
        private NodeId ToLocalId(ExpandedNodeId targetId)
        {
            return targetId.ServerIndex != 0
                ? NodeId.Null
                : ExpandedNodeId.ToNodeId(targetId, m_server.NamespaceUris);
        }

        private static INodeBrowser Browse(ServerSystemContext context, NodeState node, BrowseDirection direction)
        {
            // the wrapper removes the Node of a target that another node manager has replaced.
            return OverrideNodeBrowser.Wrap(
                node.CreateBrowser(
                    context,
                    null,
                    ReferenceTypeIds.HierarchicalReferences,
                    true,
                    direction,
                    default,
                    null,
                    true),
                context.OperationContext?.RoutingSnapshot);
        }
    }
}
