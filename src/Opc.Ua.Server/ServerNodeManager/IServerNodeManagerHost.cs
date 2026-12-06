// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// What the services hosted by the <see cref="ServerNodeManager"/>
    /// (<see cref="ServerDiagnosticsService"/>, <see cref="ServerCapabilitiesService"/>) need from
    /// the node manager that owns their nodes: its context, its predefined nodes and its
    /// address-space operation gate.
    /// </summary>
    internal interface IServerNodeManagerHost
    {
        /// <summary>
        /// The server the node manager belongs to.
        /// </summary>
        IServerInternal Server { get; }

        /// <summary>
        /// The node manager itself, the key of its routing read image.
        /// </summary>
        IAsyncNodeManager NodeManager { get; }

        /// <summary>
        /// The node manager's system context.
        /// </summary>
        ServerSystemContext SystemContext { get; }

        /// <summary>
        /// The index of the server's diagnostics namespace, in which the session and
        /// subscription diagnostics nodes get their ids.
        /// </summary>
        ushort DiagnosticsNamespaceIndex { get; }

        /// <summary>
        /// Finds a predefined node of the expected type, or <c>null</c>.
        /// </summary>
        /// <typeparam name="T">The expected type of the node.</typeparam>
        T FindPredefinedNode<T>(NodeId nodeId) where T : NodeState;

        /// <summary>
        /// Whether the node manager has a predefined node with the id.
        /// </summary>
        bool ContainsPredefinedNode(NodeId nodeId);

        /// <summary>
        /// Creates a new instance and assigns unique identifiers to all children.
        /// </summary>
        ValueTask<NodeId> CreateNodeAsync(
            ServerSystemContext context,
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance,
            CancellationToken cancellationToken);

        /// <summary>
        /// Adds a node and its children to the predefined nodes.
        /// </summary>
        ValueTask AddPredefinedNodeAsync(NodeState node, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes a node and all of its children.
        /// </summary>
        ValueTask<bool> DeleteNodeAsync(ServerSystemContext context, NodeId nodeId, CancellationToken cancellationToken);

        /// <summary>
        /// Tracks an operation of the node manager without acquiring address-space access.
        /// </summary>
        ServerNodeManager.HostOperation BeginOperation();

        /// <summary>
        /// Tracks an operation and acquires address-space access unless the node manager is
        /// stopping. The caller releases the access with <see cref="ExitAddressSpace"/> and
        /// then disposes the operation.
        /// </summary>
        ValueTask<ServerNodeManager.HostOperation> EnterAddressSpaceAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Releases the address-space access acquired by <see cref="EnterAddressSpaceAsync"/>.
        /// </summary>
        void ExitAddressSpace();

        /// <summary>
        /// Releases the server lock (<c>Server/LockServer</c>) if the session holds it.
        /// Called under the address-space access.
        /// </summary>
        void ReleaseServerLock(NodeId sessionId);
    }
}
