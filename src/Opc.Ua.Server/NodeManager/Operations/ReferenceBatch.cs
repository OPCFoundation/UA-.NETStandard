// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One validated item of an AddReferences or DeleteReferences request: the change of the
    /// source node, and what is needed for the inverse reference and for undoing the change.
    /// </summary>
    /// <typeparam name="TItem">The request item type.</typeparam>
    internal sealed class ReferenceChange<TItem>
    {
        /// <summary>
        /// Creates the change of one request item.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        /// <param name="item">The item for the owner of the source node.</param>
        /// <param name="sourceOwner">The node manager that owns the source node.</param>
        /// <param name="sourceHandle">The handle of the source node.</param>
        /// <param name="sourceMetadata">The metadata of the source node.</param>
        /// <param name="targetOwner">The owner of a target in this server, or <c>null</c>.</param>
        /// <param name="targetHandle">The handle of the target.</param>
        /// <param name="targetMetadata">The metadata of the target.</param>
        /// <param name="targetNodeId">The NodeId of a target in this server, or null.</param>
        public ReferenceChange(
            int index,
            TItem item,
            IAsyncNodeManager sourceOwner,
            NodeHandle sourceHandle,
            NodeMetadata? sourceMetadata,
            IAsyncNodeManager? targetOwner,
            NodeHandle? targetHandle,
            NodeMetadata? targetMetadata,
            NodeId targetNodeId)
        {
            Source = new NodeManagementChange<TItem>(
                index, item, sourceOwner, sourceHandle, StatusCodes.BadSourceNodeIdInvalid);
            SourceMetadata = sourceMetadata;
            TargetOwner = targetOwner;
            TargetHandle = targetHandle;
            TargetMetadata = targetMetadata;
            TargetNodeId = targetNodeId;
        }

        /// <summary>
        /// The change of the source node.
        /// </summary>
        public NodeManagementChange<TItem> Source { get; }

        /// <summary>
        /// The metadata of the source node.
        /// </summary>
        public NodeMetadata? SourceMetadata { get; }

        /// <summary>
        /// The owner of the target when the inverse reference is changed as well, or <c>null</c>.
        /// </summary>
        public IAsyncNodeManager? TargetOwner { get; }

        /// <summary>
        /// The handle of the target.
        /// </summary>
        public NodeHandle? TargetHandle { get; }

        /// <summary>
        /// The metadata of the target.
        /// </summary>
        public NodeMetadata? TargetMetadata { get; }

        /// <summary>
        /// The NodeId of a target in this server, or null.
        /// </summary>
        public NodeId TargetNodeId { get; }
    }

    /// <summary>
    /// The items of an AddReferences or DeleteReferences request that do not depend on each
    /// other, so that the owners can change all source nodes first and all targets afterwards
    /// with the same results as one item after the other.
    /// </summary>
    /// <typeparam name="TItem">The request item type.</typeparam>
    internal sealed class ReferenceBatch<TItem>
    {
        /// <summary>
        /// The changes, in request order.
        /// </summary>
        public List<ReferenceChange<TItem>> Changes { get; } = [];

        /// <summary>
        /// Whether the result of an item can depend on an item of the batch.
        /// </summary>
        /// <remarks>
        /// That is the case when it changes the same reference, or uses a node of the batch in the
        /// other role, or when it shares a node and the data model restricts the references of the
        /// node (one type definition, no hierarchical reference from a property).
        /// </remarks>
        /// <param name="sourceId">The source node of the item.</param>
        /// <param name="targetId">The target in this server, or null.</param>
        /// <param name="isForward">The direction of the reference.</param>
        /// <param name="isConstrained">Whether the data model restricts the reference type.</param>
        public bool DependsOn(NodeId sourceId, NodeId targetId, bool isForward, bool isConstrained)
        {
            if (Changes.Count == 0)
            {
                return false;
            }
            bool hasTarget = !targetId.IsNull;
            if (m_targets.Contains(sourceId) ||
                (hasTarget && (m_sources.Contains(targetId) || m_edges.Contains((sourceId, targetId)))))
            {
                return true;
            }
            return (isConstrained || m_isConstrained || isForward != m_isForward) &&
                (m_sources.Contains(sourceId) || (hasTarget && m_targets.Contains(targetId)));
        }

        /// <summary>
        /// Adds an item that does not depend on the batch.
        /// </summary>
        /// <param name="change">The change.</param>
        /// <param name="sourceId">The source node of the item.</param>
        /// <param name="isForward">The direction of the reference.</param>
        /// <param name="isConstrained">Whether the data model restricts the reference type.</param>
        public void Add(ReferenceChange<TItem> change, NodeId sourceId, bool isForward, bool isConstrained)
        {
            if (Changes.Count == 0)
            {
                m_isForward = isForward;
            }
            // both directions in one batch are treated like a restricted reference type.
            m_isConstrained |= isConstrained || isForward != m_isForward;
            Changes.Add(change);
            m_sources.Add(sourceId);
            if (!change.TargetNodeId.IsNull)
            {
                m_targets.Add(change.TargetNodeId);
                m_edges.Add((sourceId, change.TargetNodeId));
            }
        }

        /// <summary>
        /// Starts the next batch.
        /// </summary>
        public void Clear()
        {
            Changes.Clear();
            m_sources.Clear();
            m_targets.Clear();
            m_edges.Clear();
            m_isConstrained = false;
        }

        private readonly HashSet<NodeId> m_sources = [];
        private readonly HashSet<NodeId> m_targets = [];
        private readonly HashSet<(NodeId Source, NodeId Target)> m_edges = [];
        private bool m_isForward;
        private bool m_isConstrained;
    }
}
