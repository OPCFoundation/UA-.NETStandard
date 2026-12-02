// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Describes one call of
    /// <see cref="AsyncCustomNodeManager.AddPredefinedNodeAsync(ISystemContext, NodeState, PredefinedNodeRegistration, System.Threading.CancellationToken)"/>
    /// within the registration of a subtree.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The framework creates the registration for the root of a subtree and derives one for
    /// every child it registers, so the state travels with the call instead of with the
    /// asynchronous flow. An override passes the value it received on to the base
    /// implementation unchanged.
    /// </para>
    /// <para>
    /// Code that starts a new registration passes <see cref="TopLevel"/>. A registration
    /// started from inside another one, for a node that is not a child of it, is a new
    /// registration too.
    /// </para>
    /// </remarks>
    public sealed class PredefinedNodeRegistration
    {
        /// <summary>
        /// Creates a registration.
        /// </summary>
        private PredefinedNodeRegistration(
            bool isNested,
            NodeId reservedNodeId,
            bool notifiesAddressSpace)
        {
            IsNested = isNested;
            ReservedNodeId = reservedNodeId;
            NotifiesAddressSpace = notifiesAddressSpace;
        }

        /// <summary>
        /// The registration of the root of a new subtree.
        /// </summary>
        public static PredefinedNodeRegistration TopLevel { get; } =
            new(isNested: false, NodeId.Null, notifiesAddressSpace: true);

        /// <summary>
        /// Whether the node is a child registered as part of an enclosing registration.
        /// </summary>
        /// <remarks>
        /// Only the root of a subtree announces the subtree to the local address space; the
        /// children travel with it.
        /// </remarks>
        public bool IsNested { get; }

        /// <summary>
        /// The NodeId an AddNodes request reserved for the root of the subtree, or
        /// <see cref="NodeId.Null"/> when the registration was not started by AddNodes.
        /// </summary>
        /// <remarks>
        /// While it is set, indexing never replaces a node that is already registered:
        /// the identifiers of the subtree derive from a NodeId the client may choose.
        /// </remarks>
        public NodeId ReservedNodeId { get; }

        /// <summary>
        /// Whether the registration announces the node to the local address space.
        /// </summary>
        /// <remarks>
        /// False for nested registrations and for registrations the local address space
        /// drives itself, which announces the node once the registration completes.
        /// </remarks>
        internal bool NotifiesAddressSpace { get; }

        /// <summary>
        /// Creates the registration of a child of the node this registration describes.
        /// </summary>
        /// <returns>A nested registration that keeps the AddNodes reservation.</returns>
        public PredefinedNodeRegistration ForChild()
        {
            if (IsNested)
            {
                return this;
            }
            if (ReservedNodeId.IsNull)
            {
                return s_nested;
            }
            return new(isNested: true, ReservedNodeId, notifiesAddressSpace: false);
        }

        /// <summary>
        /// The registration of a subtree created by the AddNodes service.
        /// </summary>
        /// <param name="reservedNodeId">The NodeId reserved for the root of the subtree.</param>
        internal static PredefinedNodeRegistration ForAddNodes(NodeId reservedNodeId)
        {
            return new(isNested: false, reservedNodeId, notifiesAddressSpace: true);
        }

        /// <summary>
        /// The registration of a subtree added through the local address space, which
        /// announces the node itself once the registration completes.
        /// </summary>
        internal static PredefinedNodeRegistration FromAddressSpace { get; } =
            new(isNested: false, NodeId.Null, notifiesAddressSpace: false);

        private static readonly PredefinedNodeRegistration s_nested =
            new(isNested: true, NodeId.Null, notifiesAddressSpace: false);
    }
}
