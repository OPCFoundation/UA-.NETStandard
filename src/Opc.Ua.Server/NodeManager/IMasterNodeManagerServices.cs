// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server-wide NodeId reservation table and managed-node index that the master node manager keeps for
    /// every hosted manager, including a manager that is staged behind a facade.
    /// </summary>
    internal interface IManagedNodeHost
    {
        /// <summary>
        /// Gets the server's reservation table for direct writes to a hosted predefined node index.
        /// </summary>
        NodeIdReservations NodeIds { get; }

        /// <summary>
        /// Retains the exact indexed node and serving generation if they still own the route.
        /// </summary>
        IDisposable? TryAcquireRetainedNodeDependency(AsyncCustomNodeManager owner, NodeState node);

        /// <summary>
        /// Closes new acquisitions for a registered owner, allowing existing holds to drain only on shutdown.
        /// </summary>
        bool CloseRetainedNodeDependencyAdmission(IAsyncNodeManager owner, bool allowExistingHolds = false);

        /// <summary>
        /// Reserves an owner's node set against dependency acquisition during asynchronous mutation.
        /// </summary>
        IDisposable? BeginManagedNodeMutation(IAsyncNodeManager owner, ArrayOf<NodeId> nodeIds);

        /// <summary>
        /// Reserves a materialized instance's identifiers before its owner initializes external state.
        /// </summary>
        /// <param name="owner">The manager that materializes the instance.</param>
        /// <param name="nodeIds">The identifiers to reserve.</param>
        /// <param name="nodes">The instance's nodes by identifier.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The reservation, which the owner releases if it does not publish the nodes.</returns>
        ValueTask<NodeIdReservations.Reservation> ReserveManagedNodeIdsAsync(
            AsyncCustomNodeManager owner,
            ArrayOf<NodeId> nodeIds,
            Dictionary<NodeId, NodeState> nodes,
            CancellationToken cancellationToken);

        /// <summary>
        /// Indexes an in-memory node without displacing a foreign reservation.
        /// </summary>
        /// <param name="owner">The manager that owns the node.</param>
        /// <param name="namespaces">The owner's namespace table.</param>
        /// <param name="dictionary">The owner's predefined nodes.</param>
        /// <param name="node">The node to index.</param>
        /// <param name="serviceReservation">The NodeId an AddNodes request reserved for the node, if any.</param>
        /// <returns>The other instance the node displaced from the dictionary, if any.</returns>
        NodeState? IndexManagedNode(
            IAsyncNodeManager owner,
            NamespaceTable namespaces,
            PredefinedNodeDictionary dictionary,
            NodeState node,
            NodeId serviceReservation = default);

        /// <summary>
        /// Replaces the indexed node unless an accepted dependent retains its exact identity.
        /// </summary>
        NodeState? ReplaceManagedNode(
            IAsyncNodeManager owner, PredefinedNodeDictionary dictionary, NodeId nodeId, NodeState node);

        /// <summary>
        /// Removes the exact indexed instance unless a dependent retains its identifier.
        /// </summary>
        bool TryRemoveManagedNode(IAsyncNodeManager owner, PredefinedNodeDictionary dictionary, NodeState node);

        /// <summary>
        /// Releases claims for the exact instances explicitly removed from a live address space.
        /// </summary>
        /// <param name="owner">The manager that owned the nodes.</param>
        /// <param name="namespaces">The owner's namespace table.</param>
        /// <param name="dictionary">The owner's predefined nodes.</param>
        /// <param name="nodes">The removed nodes.</param>
        void ReleaseDeletedManagedNodes(
            AsyncCustomNodeManager owner,
            NamespaceTable namespaces,
            PredefinedNodeDictionary dictionary,
            List<NodeState> nodes);

        /// <summary>
        /// Adds a live reference to every in-memory source owner and records its contribution.
        /// </summary>
        /// <param name="owner">The manager that adds the reference.</param>
        /// <param name="target">The reference target.</param>
        /// <param name="reference">The reference.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>False when the source requires the opaque-owner path.</returns>
        ValueTask<bool> TryAddManagedNodeReferenceAsync(
            AsyncCustomNodeManager owner,
            NodeState target,
            LocalReference reference,
            CancellationToken cancellationToken);

        /// <summary>
        /// Removes one reference between nodes that stay from every in-memory source owner
        /// and forgets its contribution.
        /// </summary>
        /// <param name="owner">The manager that removes the reference.</param>
        /// <param name="reference">The reference.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>
        /// Whether a source held the reference, or null when the owner is not published or a
        /// source requires the opaque-owner path.
        /// </returns>
        ValueTask<bool?> TryRemoveManagedNodeReferenceAsync(
            AsyncCustomNodeManager owner,
            LocalReference reference,
            CancellationToken cancellationToken);

        /// <summary>
        /// Removes references a managed node contributed to other managers.
        /// </summary>
        /// <param name="owner">The manager that removes the references.</param>
        /// <param name="referencesToRemove">The references to remove.</param>
        /// <param name="callbackPermit">
        /// The admission of the internal flow that calls this method while it holds mutation admission, if any.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask RemoveManagedNodeReferencesAsync(
            AsyncCustomNodeManager owner,
            List<LocalReference> referencesToRemove,
            NodeManagerCallbackPermit? callbackPermit,
            CancellationToken cancellationToken);

        /// <summary>
        /// Schedules removal of a type registration reserved by a lifecycle decision.
        /// </summary>
        /// <param name="typeId">The type to remove.</param>
        /// <param name="registrationVersion">The registration version that added the type.</param>
        void DeferTypeRemoval(NodeId typeId, long registrationVersion);
    }

    /// <summary>
    /// Publishes and withdraws the Server object's HasNotifier references to hosted managers' root notifiers.
    /// </summary>
    internal interface IRootNotifierHost
    {
        /// <summary>
        /// Resolves a root's published owner while preserving exact prepared-facade ownership.
        /// </summary>
        /// <param name="owner">The manager that owns the root notifier.</param>
        /// <returns>The published manager or facade, or null when the owner is not published.</returns>
        IAsyncNodeManager? GetPublishedRootNotifierOwner(AsyncCustomNodeManager owner);

        /// <summary>
        /// Publishes a current root's Server reference under address-space mutation admission.
        /// </summary>
        /// <param name="owner">The manager that owns the root notifier.</param>
        /// <param name="registeredFacade">The published manager or facade of the owner.</param>
        /// <param name="notifier">The root notifier.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Whether the reference was published.</returns>
        ValueTask<bool> PublishManagedRootNotifierReferenceAsync(
            AsyncCustomNodeManager owner,
            IAsyncNodeManager registeredFacade,
            NodeState notifier,
            CancellationToken cancellationToken);

        /// <summary>
        /// Removes a withdrawn private root reference without disturbing another published owner.
        /// </summary>
        /// <param name="owner">The manager that owned the root notifier.</param>
        /// <param name="registeredFacade">The published facade of the owner.</param>
        /// <param name="notifierId">The withdrawn root notifier.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask RemoveWithdrawnRootNotifierReferenceAsync(
            AsyncCustomNodeManager owner,
            IAsyncNodeManager registeredFacade,
            NodeId notifierId,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Admits history continuation points against the serving routing view.
    /// </summary>
    internal interface IHistoryContinuationAdmission
    {
        /// <summary>
        /// Captures the node managers a history continuation depends on.
        /// </summary>
        /// <param name="context">The operation whose routing view owns the read.</param>
        /// <param name="state">The continuation state to capture.</param>
        /// <param name="validateSource">Whether the source manager must still be published.</param>
        /// <param name="cancellationToken">The token used to cancel the operation.</param>
        /// <returns>Good if captured or not required; otherwise the reason it cannot be captured.</returns>
        ValueTask<ServiceResult> CaptureHistoryContinuationAsync(
            OperationContext context,
            HistorianContinuationState state,
            bool validateSource,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Resolves the generation of monitored-item and event sources against the master's routing image,
    /// including forwarded, legacy and hidden sources.
    /// </summary>
    internal interface ISourceGenerationRouting
    {
        /// <summary>
        /// Gets the event and data-change sources of the hosted managers.
        /// </summary>
        NodeManagerEventSources EventSources { get; }

        /// <summary>
        /// Gets the instruments of the hosted managers.
        /// </summary>
        NodeManagerMetrics Metrics { get; }
    }

    /// <summary>
    /// Reads through a pooled result buffer that the Read response returns once it is encoded.
    /// </summary>
    internal interface IPooledReadHost
    {
        /// <summary>
        /// Gets whether a Read service call may read through <see cref="ReadPooledAsync"/>.
        /// </summary>
        bool PoolsReadResults { get; }

        /// <summary>
        /// Reads into a rented buffer of one entry per node to read.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="maxAge">The maximum age of the values.</param>
        /// <param name="timestampsToReturn">The timestamps to return.</param>
        /// <param name="nodesToRead">The nodes to read.</param>
        /// <param name="buffer">The rented buffer, returned when the read fails.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The values, held by the buffer, and the diagnostics.</returns>
        ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> ReadPooledAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            ReadResultBuffer buffer,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Notifies hosted managers of an activated session, once per published generation.
    /// </summary>
    internal interface ISessionActivationHost
    {
        /// <summary>
        /// Gets whether ActivateSession may notify through <see cref="NotifyRegisteredSessionActivatedAsync"/>
        /// instead of the public <see cref="IMasterNodeManager.SessionActivatedAsync"/>.
        /// </summary>
        bool NotifiesRegisteredSessions { get; }

        /// <summary>
        /// Notifies the published generations that have not bound the session yet.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="session">The activated session.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="unchangedIdentity">Whether the activation kept the session's identity.</param>
        ValueTask NotifyRegisteredSessionActivatedAsync(
            OperationContext context,
            ISession session,
            CancellationToken cancellationToken,
            bool unchangedIdentity = false);
    }

    /// <summary>
    /// Answers whether a published manager resolves a node.
    /// </summary>
    internal interface INodeMaterializationQuery
    {
        /// <summary>
        /// Determines whether a NodeManager resolves a handle for the node.
        /// </summary>
        /// <param name="nodeId">The node to look up.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>True if a NodeManager resolves a handle for the node.</returns>
        ValueTask<bool> IsNodeMaterializedAsync(NodeId nodeId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Rejects address-space mutation from a durable decision that reserves the address space.
    /// </summary>
    internal interface IAddressSpaceDecisionGuard
    {
        /// <summary>
        /// Rejects address-space mutation from the exact decision whose reservation it would wait for.
        /// </summary>
        /// <param name="context">The decision, if any.</param>
        /// <exception cref="System.InvalidOperationException">The decision reserves the address space.</exception>
        void ThrowIfDecisionReservesAddressSpace(NodeManagerDecisionContext? context);
    }

    /// <summary>
    /// The capabilities the stack's master node manager offers the server beyond <see cref="IMasterNodeManager"/>.
    /// </summary>
    /// <remarks>
    /// The master binds itself to its server when it is created, and <see cref="ServerInternalBinding"/> resolves
    /// each capability while that master is the server's bound <see cref="IServerInternal.NodeManager"/>. A server
    /// whose master is a custom <see cref="IMasterNodeManager"/> has none of them, and callers fall back to the
    /// public members.
    /// </remarks>
    internal interface IMasterNodeManagerServices :
        IMasterNodeManager,
        IManagedNodeHost,
        IRootNotifierHost,
        IHistoryContinuationAdmission,
        ISourceGenerationRouting,
        IPooledReadHost,
        ISessionActivationHost,
        INodeMaterializationQuery,
        IAddressSpaceDecisionGuard
    {
    }
}
