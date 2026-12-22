// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Decides which Nodes and References are in a View for one Browse of a Node.
    /// </summary>
    /// <remarks>
    /// Every Node of a View is accessible from the View Node (OPC 10000-3, 5.4), so a Node is
    /// in the View when hierarchical References lead from the View Node to it. The Node is
    /// followed upwards through its inverse References, which visits its few ancestors and not
    /// the whole content of the View. A View may organize Nodes of other node managers without
    /// adding an inverse Reference to them, so the References of the View Node and of its own
    /// child Nodes are followed downwards.
    /// </remarks>
    internal sealed class ViewMembership
    {
        private readonly IServerInternal m_server;
        private readonly ServerSystemContext m_context;
        private readonly HashSet<NodeId> m_members;
        private readonly HashSet<NodeId> m_outside = [];

        private ViewMembership(IServerInternal server, ServerSystemContext context, NodeState view)
        {
            m_server = server;
            m_context = context;
            m_members = [view.NodeId];
        }

        /// <summary>
        /// Creates the membership of a View.
        /// </summary>
        /// <returns>The membership, or <c>null</c> when nothing is filtered: no View is
        /// requested, or its owner does not hold the View Node in memory.</returns>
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
            NodeState? view = await server.NodeManager.ResolveNodeInAddressSpaceAsync(
                context.OperationContext, viewId, cancellationToken).ConfigureAwait(false);
            if (view == null)
            {
                return null;
            }

            var membership = new ViewMembership(server, context, view);
            var organizers = new Queue<NodeState>();
            var children = new List<BaseInstanceState>();
            organizers.Enqueue(view);
            while (organizers.Count > 0)
            {
                NodeState organizer = organizers.Dequeue();
                await membership.AddTargetsAsync(organizer, cancellationToken).ConfigureAwait(false);
                children.Clear();
                organizer.GetChildren(context, children);
                foreach (BaseInstanceState child in children)
                {
                    organizers.Enqueue(child);
                }
            }
            return membership;
        }

        /// <summary>
        /// Checks if a Reference of a Node of the View is in the View.
        /// </summary>
        public ValueTask<bool> ContainsReferenceAsync(IReference reference, CancellationToken cancellationToken)
        {
            // the target of a forward hierarchical Reference is accessible through its source.
            if (!reference.IsInverse &&
                m_server.TypeTree.IsTypeOf(reference.ReferenceTypeId, ReferenceTypeIds.HierarchicalReferences))
            {
                return new ValueTask<bool>(true);
            }
            var targetId = ExpandedNodeId.ToNodeId(reference.TargetId, m_server.NamespaceUris);
            return targetId.IsNull
                ? new ValueTask<bool>(false)
                : ContainsNodeAsync(targetId, (reference as NodeStateReference)?.Target, cancellationToken);
        }

        /// <summary>
        /// Checks if a Node is in the View.
        /// </summary>
        /// <param name="nodeId">The NodeId of the Node.</param>
        /// <param name="node">The Node, if the caller has it.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public async ValueTask<bool> ContainsNodeAsync(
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
                current ??= await m_server.NodeManager.ResolveNodeInAddressSpaceAsync(
                    m_context.OperationContext, currentId, cancellationToken).ConfigureAwait(false);
                if (current == null)
                {
                    continue;
                }

                using INodeBrowser browser = Browse(current, BrowseDirection.Inverse);
                while (await browser.NextAsync(cancellationToken).ConfigureAwait(false) is { } reference)
                {
                    var parentId = ExpandedNodeId.ToNodeId(reference.TargetId, m_server.NamespaceUris);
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

            // none of the ancestors is in the View either.
            m_outside.UnionWith(visited);
            return false;
        }

        private async ValueTask AddTargetsAsync(NodeState organizer, CancellationToken cancellationToken)
        {
            using INodeBrowser browser = Browse(organizer, BrowseDirection.Forward);
            while (await browser.NextAsync(cancellationToken).ConfigureAwait(false) is { } reference)
            {
                var targetId = ExpandedNodeId.ToNodeId(reference.TargetId, m_server.NamespaceUris);
                if (!targetId.IsNull)
                {
                    m_members.Add(targetId);
                }
            }
        }

        private INodeBrowser Browse(NodeState node, BrowseDirection direction)
        {
            return node.CreateBrowser(
                m_context,
                null,
                ReferenceTypeIds.HierarchicalReferences,
                true,
                direction,
                default,
                null,
                true);
        }
    }
}
