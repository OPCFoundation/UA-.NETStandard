// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The handle a node manager returns for a NodeId it owns.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A NodeHandle is created by <see cref="IAsyncNodeManager.GetManagerHandleAsync"/> and
    /// passed back to the node manager by the master node manager (browse, metadata,
    /// permission and event subscription calls, continuation points and monitored items).
    /// A handle that is not <see cref="Validated"/> only contains information found by
    /// parsing the NodeId; validating it finds the <see cref="NodeState"/> that is used to
    /// access the Node.
    /// </para>
    /// <para>
    /// A node manager that needs its own per-node state derives a class from NodeHandle or
    /// keeps the state in <see cref="ParsedNodeId"/>. A handle passed to a node manager can
    /// come from another node manager: check ownership before casting it to a derived type.
    /// </para>
    /// </remarks>
    public class NodeHandle
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="NodeHandle"/> class.
        /// </summary>
        public NodeHandle()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="NodeHandle"/> class.
        /// </summary>
        /// <param name="nodeId">The node id.</param>
        /// <param name="node">The node.</param>
        public NodeHandle(NodeId nodeId, NodeState node)
        {
            NodeId = nodeId;
            Validated = true;
            Node = node;
        }

        /// <summary>
        /// The NodeId provided by the client.
        /// </summary>
        public NodeId NodeId { get; set; }

        /// <summary>
        /// The parsed identifier (must not be null if Validated == False).
        /// </summary>
        public object ParsedNodeId { get; set; } = null!;

        /// <summary>
        /// A unique string identifier for the root of a complex object tree.
        /// </summary>
        public NodeId RootId { get; set; }

        /// <summary>
        /// A path to a component within the tree identified by the root id.
        /// </summary>
        public string ComponentPath { get; set; } = null!;

        /// <summary>
        /// An index associated with the handle.
        /// </summary>
        /// <remarks>
        /// This is used to keep track of the position in the complete list of Nodes provided by the Client.
        /// </remarks>
        public int Index { get; set; }

        /// <summary>
        /// Whether the handle has been validated.
        /// </summary>
        /// <remarks>
        /// When validation is complete the Node property must have a valid object.
        /// </remarks>
        public bool Validated { get; set; }

        /// <summary>
        /// An object that can be used to access the Node identified by the NodeId.
        /// </summary>
        /// <remarks>
        /// Not set until after the handle is validated.
        /// </remarks>
        public NodeState Node { get; set; } = null!;

        /// <summary>
        /// An object that can be used to manage the items which are monitoring the node.
        /// </summary>
        public MonitoredNode2 MonitoredNode { get; set; } = null!;

        /// <summary>
        /// The nodes an overridden handle lookup put into its cache, handed to the
        /// validation of the handle; <c>null</c> once consumed or when the lookup cached none.
        /// </summary>
        internal IDictionary<NodeId, NodeState>? LookupCache { get; set; }
    }
}
