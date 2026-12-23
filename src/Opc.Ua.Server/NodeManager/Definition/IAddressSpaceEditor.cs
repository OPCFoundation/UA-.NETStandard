// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// How <see cref="IAddressSpaceEditor.AddNodeAsync(NodeState, AddNodeOptions, System.Threading.CancellationToken)"/> treats the NodeIds of a
    /// subtree.
    /// </summary>
    public enum NodeIdAssignment
    {
        /// <summary>
        /// Keep the caller's NodeIds. Missing ones, namespace-0 declaration ids and
        /// ids that collide with a type declaration are assigned by the manager's
        /// NodeId factory.
        /// </summary>
        Preserve = 0,

        /// <summary>
        /// Assign new NodeIds to the whole subtree (<c>NodeState.AssignNodeIds</c>)
        /// and update the references inside it.
        /// </summary>
        Assign = 1
    }

    /// <summary>
    /// Options of <see cref="IAddressSpaceEditor.AddNodeAsync(NodeState, AddNodeOptions, System.Threading.CancellationToken)"/>.
    /// </summary>
    public sealed record class AddNodeOptions
    {
        /// <summary>
        /// The defaults: preserve NodeIds, no parent, model change per manager policy.
        /// </summary>
        public static AddNodeOptions Default { get; } = new();

        /// <summary>
        /// The parent to attach the node to. A parent owned by this manager adopts
        /// the node as a child; a parent owned by another manager receives a forward
        /// reference of <see cref="ReferenceTypeId"/>. Null keeps the node's own
        /// parent linkage.
        /// </summary>
        public NodeId ParentId { get; init; }

        /// <summary>
        /// The reference type from the parent; <c>HasComponent</c> when null and the
        /// node does not carry one.
        /// </summary>
        public NodeId ReferenceTypeId { get; init; }

        /// <summary>
        /// How NodeIds are treated.
        /// </summary>
        public NodeIdAssignment NodeIds { get; init; }

        /// <summary>
        /// Whether to emit a model change event. Null follows
        /// <see cref="AsyncCustomNodeManager.ModelChangeEmissionEnabled"/>. Never emitted
        /// during activation.
        /// </summary>
        public bool? EmitModelChange { get; init; }
    }

    /// <summary>
    /// Options of <see cref="IAddressSpaceEditor.RemoveNodeAsync(NodeId, RemoveNodeOptions, System.Threading.CancellationToken)"/>.
    /// </summary>
    public sealed record class RemoveNodeOptions
    {
        /// <summary>
        /// The defaults.
        /// </summary>
        public static RemoveNodeOptions Default { get; } = new();

        /// <summary>
        /// Whether to emit a model change event. Null follows
        /// <see cref="AsyncCustomNodeManager.ModelChangeEmissionEnabled"/>.
        /// </summary>
        public bool? EmitModelChange { get; init; }
    }

    /// <summary>
    /// Options of <see cref="IAddressSpaceEditor.ReplaceInstanceAsync"/>.
    /// </summary>
    public sealed record class ReplaceInstanceOptions
    {
        /// <summary>
        /// The defaults.
        /// </summary>
        public static ReplaceInstanceOptions Default { get; } = new();

        /// <summary>
        /// Well-known NodeIds, keyed by BrowseName, for children that exist only on
        /// the replacement.
        /// </summary>
        public IReadOnlyDictionary<QualifiedName, NodeId>? NewChildNodeIds { get; init; }

        /// <summary>
        /// Called with the replacement once it is attached, to update a typed slot on
        /// the parent.
        /// </summary>
        public System.Action<BaseInstanceState>? OnReplaced { get; init; }
    }

    /// <summary>
    /// The one way to change a node manager's address space once its
    /// <see cref="AddressSpaceDefinition"/> is activated (and from the configure steps
    /// of the activation).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every operation keeps the address space consistent: subtrees run the
    /// manager's instance hooks and are indexed (NodeId policy, type tree, root
    /// notifiers); references to and from nodes of other managers are published
    /// through their owners (staged for the host during activation); removal
    /// releases monitored items, root notifiers and the references other managers
    /// hold; model change events are emitted after activation; the fluent
    /// dispatcher sees every added and removed node.
    /// </para>
    /// <para>
    /// Operations on one manager are serialized. Calling the editor from an instance
    /// hook or from <c>OnPredefinedNodeAdded</c> is a re-entrant edit and throws
    /// <see cref="System.InvalidOperationException"/>.
    /// </para>
    /// </remarks>
    public interface IAddressSpaceEditor
    {
        /// <summary>
        /// The node with the NodeId, or null.
        /// </summary>
        NodeState? Find(NodeId nodeId);

        /// <summary>
        /// Adds a node and its children, keeping their NodeIds.
        /// </summary>
        /// <param name="node">The subtree root.</param>
        /// <param name="cancellationToken">Cancels the add.</param>
        /// <returns>The registered root: <paramref name="node"/> or its replacement by an instance hook.</returns>
        ValueTask<NodeState> AddNodeAsync(
            NodeState node,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Adds a node and its children.
        /// </summary>
        /// <param name="node">The subtree root.</param>
        /// <param name="options">Options.</param>
        /// <param name="cancellationToken">Cancels the add.</param>
        /// <returns>The registered root: <paramref name="node"/> or its replacement by an instance hook.</returns>
        ValueTask<NodeState> AddNodeAsync(
            NodeState node,
            AddNodeOptions options,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Adds a node and its children synchronously, for callers that cannot
        /// await. Instance hooks must complete synchronously, a parent of another
        /// manager is not supported, and the resolution of monitored-item sources
        /// other managers left pending is skipped.
        /// </summary>
        /// <param name="node">The subtree root.</param>
        /// <param name="options">Options; null for the defaults.</param>
        /// <returns>The registered root.</returns>
        NodeState AddNode(NodeState node, AddNodeOptions? options = null);

        /// <summary>
        /// Creates an instance from its type (<c>BaseInstanceState.Create</c>) under a
        /// parent of this manager and adds it.
        /// </summary>
        /// <param name="parentId">The parent, or null.</param>
        /// <param name="referenceTypeId">The reference type from the parent.</param>
        /// <param name="browseName">The browse name.</param>
        /// <param name="instance">The instance to create.</param>
        /// <param name="cancellationToken">Cancels the add.</param>
        /// <returns>The NodeId of the new instance.</returns>
        ValueTask<NodeId> CreateInstanceAsync(
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes a node and its children.
        /// </summary>
        /// <returns>Whether the node existed and was removed.</returns>
        ValueTask<bool> RemoveNodeAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes a node and its children.
        /// </summary>
        /// <returns>Whether the node existed and was removed.</returns>
        ValueTask<bool> RemoveNodeAsync(
            NodeId nodeId,
            RemoveNodeOptions options,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes a node and its children only while the manager still indexes this
        /// instance under its NodeId, so a removal never deletes a replacement that
        /// another edit published under the same NodeId in between.
        /// </summary>
        /// <param name="node">The instance to remove.</param>
        /// <param name="options">Options; null for the defaults.</param>
        /// <param name="cancellationToken">Cancels the removal.</param>
        /// <returns>
        /// Whether the instance was indexed and removed; <c>false</c> when the NodeId is
        /// unknown or indexes another instance.
        /// </returns>
        ValueTask<bool> RemoveNodeAsync(
            NodeState node,
            RemoveNodeOptions? options = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Replaces an instance with another (typically a subtype) under the same
        /// NodeId, keeping the NodeIds and values of the children both share.
        /// </summary>
        /// <returns>The registered replacement.</returns>
        ValueTask<BaseInstanceState> ReplaceInstanceAsync(
            BaseInstanceState existing,
            BaseInstanceState replacement,
            ReplaceInstanceOptions? options = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Adds a reference. Either end may be owned by another manager; the end this
        /// manager owns must exist.
        /// </summary>
        /// <param name="sourceId">The source node.</param>
        /// <param name="referenceTypeId">The reference type.</param>
        /// <param name="isInverse">Whether the reference is inverse as seen from the source.</param>
        /// <param name="targetId">The target node.</param>
        /// <param name="cancellationToken">Cancels the add.</param>
        ValueTask AddReferenceAsync(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes a reference in both directions.
        /// </summary>
        /// <returns>Whether a reference was removed.</returns>
        ValueTask<bool> RemoveReferenceAsync(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId,
            CancellationToken cancellationToken = default);
    }
}
