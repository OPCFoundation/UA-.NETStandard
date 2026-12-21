// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
#pragma warning disable CS0618, UA0032 // Implements the obsolete IPredefinedNodeSubtypeReplacer for existing callers.
    /// <summary>
    /// The 2.0 address space helpers, kept as <c>[Obsolete]</c> forwarders to
    /// <see cref="AddressSpace"/>.
    /// </summary>
    /// <remarks>
    /// Each member keeps the model change behaviour of the 2.0 member: the helpers that
    /// registered predefined nodes emitted no model change event, <c>AddNodeAsync</c>,
    /// <c>CreateNodeAsync</c> and <c>DeleteNodeAsync</c> did. Like every editor
    /// operation they throw <see cref="InvalidOperationException"/> when called from an
    /// instance hook, a node hook or <see cref="OnPredefinedNodeAdded"/>. The removed
    /// activation overrides have no forwarder: the migration analyzer reports them.
    /// </remarks>
    public partial class AsyncCustomNodeManager : IPredefinedNodeSubtypeReplacer
#pragma warning restore CS0618, UA0032
    {
        /// <summary>
        /// Adds an already constructed node subtree and keeps its NodeIds.
        /// </summary>
        /// <remarks>
        /// Forwards to <see cref="IAddressSpaceEditor.AddNodeAsync(NodeState, AddNodeOptions, CancellationToken)"/>
        /// with <see cref="AddNodeOptions.EmitModelChange"/> <c>false</c>.
        /// </remarks>
        /// <param name="node">The pre-built node subtree to register.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="node"/> is <c>null</c>.</exception>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.AddPredefinedNodeAsync,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.AddPredefinedNodeAsync)]
#endif
        public async ValueTask AddPredefinedNodeAsync(
            NodeState node,
            CancellationToken cancellationToken = default)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }

            await AddressSpace.AddNodeAsync(node, s_noModelChange, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a node subtree synchronously and keeps its NodeIds.
        /// </summary>
        /// <remarks>
        /// Forwards to <see cref="IAddressSpaceEditor.AddNode(NodeState, AddNodeOptions)"/>
        /// with <see cref="AddNodeOptions.EmitModelChange"/> <c>false</c>.
        /// </remarks>
        /// <param name="node">The node subtree to register.</param>
        /// <exception cref="ArgumentNullException"><paramref name="node"/> is <c>null</c>.</exception>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.AddNode,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.AddNode)]
#endif
        public void AddNode(NodeState node)
        {
            AddressSpace.AddNode(node, s_noModelChange);
        }

        /// <summary>
        /// Adds a node subtree synchronously and keeps its NodeIds.
        /// </summary>
        /// <remarks>
        /// Forwards to <see cref="IAddressSpaceEditor.AddNode(NodeState, AddNodeOptions)"/>
        /// with <see cref="AddNodeOptions.EmitModelChange"/> <c>false</c>.
        /// </remarks>
        /// <param name="node">The node subtree to register.</param>
        /// <exception cref="ArgumentNullException"><paramref name="node"/> is <c>null</c>.</exception>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.AddNode,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.AddNode)]
#endif
        protected internal void AddPredefinedNodeSynchronously(NodeState node)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }

            AddressSpace.AddNode(node, s_noModelChange);
        }

        /// <summary>
        /// Adds an instance and its children under an optional parent of this manager,
        /// assigning new NodeIds.
        /// </summary>
        /// <remarks>
        /// Forwards to <see cref="IAddressSpaceEditor.AddNodeAsync(NodeState, AddNodeOptions, CancellationToken)"/>
        /// with <see cref="AddNodeOptions.ParentId"/> and <see cref="NodeIdAssignment.Assign"/>; emits a
        /// model change event after activation. The editor uses <see cref="SystemContext"/>.
        /// </remarks>
        /// <param name="context">Ignored.</param>
        /// <param name="parentId">An optional parent identifier; the parent must be a node of this manager.</param>
        /// <param name="instance">The instance to add.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The node id of the node that was added.</returns>
        /// <exception cref="ServiceResultException">The parent is not a node of this manager.</exception>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.AddNodeAsync,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.AddNodeAsync)]
#endif
        public async ValueTask<NodeId> AddNodeAsync(
            ServerSystemContext context,
            NodeId parentId,
            BaseInstanceState instance,
            CancellationToken cancellationToken = default)
        {
            // the 2.0 helper only accepted a parent of this manager; the editor would
            // link a foreign parent instead.
            if (!parentId.IsNull && Find(parentId) == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNodeIdUnknown,
                    "Cannot find parent with id: {0}",
                    parentId);
            }

            NodeState active = await AddressSpace.AddNodeAsync(
                instance,
                new AddNodeOptions { ParentId = parentId, NodeIds = NodeIdAssignment.Assign },
                cancellationToken).ConfigureAwait(false);
            return active.NodeId;
        }

        /// <summary>
        /// Creates an instance from its type under an optional parent of this manager and adds it.
        /// </summary>
        /// <remarks>
        /// Forwards to <see cref="IAddressSpaceEditor.CreateInstanceAsync"/>; emits a model change
        /// event after activation. The NodeIds are created with a copy of
        /// <see cref="SystemContext"/> for <paramref name="context"/>, as in 2.0.
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="parentId">An optional parent identifier.</param>
        /// <param name="referenceTypeId">The reference type from the parent.</param>
        /// <param name="browseName">The browse name.</param>
        /// <param name="instance">The instance to create.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The new node id.</returns>
        /// <exception cref="ServiceResultException">The parent does not exist.</exception>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.CreateNodeAsync,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.CreateNodeAsync)]
#endif
        public ValueTask<NodeId> CreateNodeAsync(
            ServerSystemContext context,
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance,
            CancellationToken cancellationToken = default)
        {
            return EditorCreateInstanceAsync(
                parentId,
                referenceTypeId,
                browseName,
                instance,
                cancellationToken,
                context != null ? SystemContext.Copy(context) : null);
        }

        /// <summary>
        /// Deletes a node and all of its children.
        /// </summary>
        /// <remarks>
        /// Forwards to <see cref="IAddressSpaceEditor.RemoveNodeAsync(NodeId, CancellationToken)"/>;
        /// emits a model change event after activation.
        /// </remarks>
        /// <param name="context">Ignored.</param>
        /// <param name="nodeId">The root to remove.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Whether the node existed and was removed.</returns>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.DeleteNodeAsync,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.DeleteNodeAsync)]
#endif
        public ValueTask<bool> DeleteNodeAsync(
            ServerSystemContext context,
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return AddressSpace.RemoveNodeAsync(nodeId, cancellationToken);
        }

        /// <summary>
        /// Deletes a node and all of its children, choosing whether a model change event is emitted.
        /// </summary>
        /// <remarks>
        /// Forwards to <see cref="IAddressSpaceEditor.RemoveNodeAsync(NodeId, RemoveNodeOptions, CancellationToken)"/>.
        /// </remarks>
        /// <param name="context">Ignored.</param>
        /// <param name="nodeId">The root to remove.</param>
        /// <param name="emitModelChange">Whether a model change event is emitted after activation.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Whether the node existed and was removed.</returns>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.DeleteNodeAsync,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.DeleteNodeAsync)]
#endif
        public ValueTask<bool> DeleteNodeAsync(
            ServerSystemContext context,
            NodeId nodeId,
            bool emitModelChange,
            CancellationToken cancellationToken)
        {
            return AddressSpace.RemoveNodeAsync(
                nodeId,
                emitModelChange ? RemoveNodeOptions.Default : s_removeNoModelChange,
                cancellationToken);
        }

        /// <summary>
        /// Replaces an indexed instance with another instance, typically a subtype, that
        /// keeps its NodeId, browse name and parent.
        /// </summary>
        /// <remarks>
        /// Runs the replacement of <see cref="IAddressSpaceEditor.ReplaceInstanceAsync"/> with
        /// <paramref name="context"/>.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="existingNode">The indexed instance to replace.</param>
        /// <param name="newInstance">The replacement instance.</param>
        /// <param name="newChildNodeIds">
        /// Optional well-known NodeIds, keyed by BrowseName, for children that only exist on
        /// <paramref name="newInstance"/>.
        /// </param>
        /// <param name="onReplaced">Optional callback invoked with <paramref name="newInstance"/>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The registered replacement instance.</returns>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.ReplacePredefinedInstanceSubtypeAsync,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.ReplacePredefinedInstanceSubtypeAsync)]
#endif
        public async ValueTask<BaseInstanceState> ReplacePredefinedInstanceSubtypeAsync(
            ISystemContext context,
            BaseInstanceState existingNode,
            BaseInstanceState newInstance,
            IReadOnlyDictionary<QualifiedName, NodeId>? newChildNodeIds = null,
            Action<BaseInstanceState>? onReplaced = null,
            CancellationToken cancellationToken = default)
        {
            using EditScope scope = await EnterEditAsync(cancellationToken).ConfigureAwait(false);
            return await ReplaceInstanceCoreAsync(
                context ?? SystemContext,
                existingNode,
                newInstance,
                newChildNodeIds,
                onReplaced,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a reference from a node of another manager to an indexed node of this manager.
        /// </summary>
        /// <remarks>
        /// Serialized with the editor; emits no model change event, as in 2.0.
        /// </remarks>
        /// <param name="target">The indexed node owned by this manager.</param>
        /// <param name="sourceId">The identifier of the source node, owned by another manager.</param>
        /// <param name="referenceTypeId">The reference type from the source to the target.</param>
        /// <param name="isInverse">Whether the reference from the source is inverse.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.AddReferenceAsync,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.AddReferenceAsync)]
#endif
        public ValueTask AddExternalReferenceAsync(
            NodeState target,
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            CancellationToken cancellationToken = default)
        {
            return AddReferenceFromNodeGatedAsync(
                target, sourceId, referenceTypeId, isInverse, requireExternalSource: true, cancellationToken);
        }

        /// <summary>
        /// Adds a reference from a local or external source to an indexed node of this manager.
        /// </summary>
        /// <remarks>
        /// Serialized with the editor; emits no model change event, as in 2.0.
        /// </remarks>
        /// <param name="target">The indexed node owned by this manager.</param>
        /// <param name="sourceId">The identifier of the source node.</param>
        /// <param name="referenceTypeId">The reference type from the source to the target.</param>
        /// <param name="isInverse">Whether the reference from the source is inverse.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.AddReferenceAsync,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.AddReferenceAsync)]
#endif
        public ValueTask AddReferenceFromNodeAsync(
            NodeState target,
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            CancellationToken cancellationToken = default)
        {
            return AddReferenceFromNodeGatedAsync(
                target, sourceId, referenceTypeId, isInverse, requireExternalSource: false, cancellationToken);
        }

        /// <summary>
        /// Sets the namespaces the manager owns and adds them to the server namespace table.
        /// </summary>
        /// <remarks>
        /// Call it from the constructor only: the master node manager routes the namespaces
        /// the manager owns when it is registered.
        /// </remarks>
        /// <param name="namespaceUris">The namespace URIs, the default first.</param>
        /// <exception cref="ArgumentNullException"><paramref name="namespaceUris"/> is <c>null</c>.</exception>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.SetNamespaces,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.SetNamespaces)]
#endif
        protected void SetNamespaces(params string[] namespaceUris)
        {
            if (namespaceUris == null)
            {
                throw new ArgumentNullException(nameof(namespaceUris));
            }

            ReplaceNamespaces([.. namespaceUris]);
        }

        /// <summary>
        /// Sets the namespaces the manager owns by their index in the server namespace table.
        /// </summary>
        /// <remarks>
        /// Call it from the constructor only: the master node manager routes the namespaces
        /// the manager owns when it is registered.
        /// </remarks>
        /// <param name="namespaceIndexes">The namespace indexes, the default first.</param>
        /// <exception cref="ArgumentNullException"><paramref name="namespaceIndexes"/> is <c>null</c>.</exception>
#if NET5_0_OR_GREATER
        [Obsolete(AddressSpaceDeprecation.SetNamespaces,
            DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
            UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
        [Obsolete(AddressSpaceDeprecation.SetNamespaces)]
#endif
        protected void SetNamespaceIndexes(ushort[] namespaceIndexes)
        {
            if (namespaceIndexes == null)
            {
                throw new ArgumentNullException(nameof(namespaceIndexes));
            }

            string[] namespaceUris = new string[namespaceIndexes.Length];
            for (int ii = 0; ii < namespaceIndexes.Length; ii++)
            {
                namespaceUris[ii] = Server.NamespaceUris.GetString(namespaceIndexes[ii])!;
            }

            ReplaceNamespaces(namespaceUris);
        }

        private async ValueTask AddReferenceFromNodeGatedAsync(
            NodeState target,
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            bool requireExternalSource,
            CancellationToken cancellationToken)
        {
            using EditScope scope = await EnterEditAsync(cancellationToken).ConfigureAwait(false);
            IDictionary<NodeId, IList<IReference>>? externalReferences = m_activationExternalReferences;
            if (externalReferences != null)
            {
                // during activation the external end is staged for the host, so a failed
                // activation leaves no reference to a rolled-back node in other managers.
                StageReferenceFromNode(
                    target,
                    sourceId,
                    referenceTypeId,
                    isInverse,
                    requireExternalSource,
                    externalReferences);
                return;
            }

            await AddReferenceFromNodeCoreAsync(
                target,
                sourceId,
                referenceTypeId,
                isInverse,
                requireExternalSource,
                cancellationToken).ConfigureAwait(false);
        }

        private void StageReferenceFromNode(
            NodeState target,
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            bool requireExternalSource,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            if (target is null)
            {
                throw new ArgumentNullException(nameof(target));
            }
            if (sourceId.IsNull)
            {
                throw new ArgumentException(
                    requireExternalSource ? "An external source NodeId is required." : "A source NodeId is required.",
                    nameof(sourceId));
            }
            if (referenceTypeId.IsNull)
            {
                throw new ArgumentException("A reference type NodeId is required.", nameof(referenceTypeId));
            }
            if (!ReferenceEquals(Find(target.NodeId), target))
            {
                throw new ArgumentException(
                    "The target must be an indexed node owned by this manager.", nameof(target));
            }
            NodeState? localSource = Find(sourceId);
            if (requireExternalSource && localSource is not null)
            {
                throw new ArgumentException("The source node must be owned by another node manager.", nameof(sourceId));
            }

            target.AddReferenceIfMissing(referenceTypeId, !isInverse, sourceId);
            if (localSource != null)
            {
                localSource.AddReferenceIfMissing(referenceTypeId, isInverse, target.NodeId);
            }
            else
            {
                AddExternalReference(sourceId, referenceTypeId, isInverse, target.NodeId, externalReferences);
            }
        }

        private static readonly AddNodeOptions s_noModelChange = new() { EmitModelChange = false };
        private static readonly RemoveNodeOptions s_removeNoModelChange = new() { EmitModelChange = false };
    }
}
