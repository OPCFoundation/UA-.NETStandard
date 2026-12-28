// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua;
using Opc.Ua.Server;

namespace FlatTagServer
{
    /// <summary>
    /// Assigns the dotted tag paths this sample is addressed by, such as
    /// <c>s=Pump1.Identification.Manufacturer</c>.
    /// </summary>
    /// <remarks>
    /// The Thing Descriptions of the aggregating client spell these identifiers
    /// out. The factory decorates the one of the server, which assigns every
    /// identifier this rule does not cover.
    /// </remarks>
    public sealed class TagPathNodeIdFactory : IRebasableNodeIdFactory
    {
        /// <summary>
        /// Creates the factory.
        /// </summary>
        /// <param name="inner">The factory for the nodes without a tag path.</param>
        /// <exception cref="ArgumentNullException"><paramref name="inner"/> is <c>null</c>.</exception>
        public TagPathNodeIdFactory(IRebasableNodeIdFactory inner)
        {
            m_inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        /// <inheritdoc/>
        public NodeIdAssignmentMode Mode => m_inner.Mode;

        /// <inheritdoc/>
        public ushort DefaultNamespaceIndex => m_inner.DefaultNamespaceIndex;

        /// <inheritdoc/>
        public bool DetectsCollisions => m_inner.DetectsCollisions;

        /// <inheritdoc/>
        public NodeId New(ISystemContext context, NodeState node)
        {
            string? browseName = node?.BrowseName.Name;
            if (string.IsNullOrEmpty(browseName) || HasChosenNodeId(node!))
            {
                return m_inner.New(context, node!);
            }

            if (node is BaseInstanceState { Parent: NodeState parent } &&
                parent.NodeId.NamespaceIndex == DefaultNamespaceIndex &&
                parent.NodeId.IdType == IdType.String)
            {
                browseName = parent.NodeId.IdentifierAsString + "." + browseName;
            }
            return new NodeId(browseName!, DefaultNamespaceIndex);
        }

        /// <inheritdoc/>
        public IRebasableNodeIdFactory WithDefaultNamespaceIndex(ushort defaultNamespaceIndex)
        {
            return new TagPathNodeIdFactory(m_inner.WithDefaultNamespaceIndex(defaultNamespaceIndex));
        }

        /// <inheritdoc/>
        public IRebasableNodeIdFactory WithMode(NodeIdAssignmentMode mode)
        {
            return new TagPathNodeIdFactory(m_inner.WithMode(mode));
        }

        /// <inheritdoc/>
        public IRebasableNodeIdFactory WithCollisionDetection(bool detectCollisions)
        {
            return new TagPathNodeIdFactory(m_inner.WithCollisionDetection(detectCollisions));
        }

        /// <inheritdoc/>
        public NodeId NextCounterNodeId()
        {
            return m_inner.NextCounterNodeId();
        }

        /// <inheritdoc/>
        public NodeId CreateChildNodeId(
            NodeId parentNodeId,
            QualifiedName browseName,
            ushort namespaceIndex,
            NamespaceTable namespaceUris)
        {
            return m_inner.CreateChildNodeId(parentNodeId, browseName, namespaceIndex, namespaceUris);
        }

        /// <summary>
        /// Whether the node already has an identifier that the inner factory
        /// keeps: the supervision signals name their tag and their condition
        /// themselves, and an assignment pass can visit a node again.
        /// </summary>
        private bool HasChosenNodeId(NodeState node)
        {
            return !node.NodeId.IsNull &&
                (node.NodeId.NamespaceIndex == DefaultNamespaceIndex ||
                    node is not BaseInstanceState { Parent: not null });
        }

        private readonly IRebasableNodeIdFactory m_inner;
    }
}
