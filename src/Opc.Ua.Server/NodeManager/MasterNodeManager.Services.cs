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
    /// Exposes the master's server-wide capabilities through <see cref="IMasterNodeManagerServices"/>, so the
    /// server's components depend on the capability they use instead of on this class.
    /// </summary>
    public partial class MasterNodeManager : IMasterNodeManagerServices
    {
        NodeIdReservations IManagedNodeHost.NodeIds => m_nodeManagers.NodeIds;

        IDisposable? IManagedNodeHost.TryAcquireRetainedNodeDependency(AsyncCustomNodeManager owner, NodeState node)
        {
            return TryAcquireRetainedNodeDependency(owner, node);
        }

        bool IManagedNodeHost.CloseRetainedNodeDependencyAdmission(IAsyncNodeManager owner, bool allowExistingHolds)
        {
            return m_nodeManagers.CloseRetainedNodeDependencyAdmission(owner, allowExistingHolds);
        }

        IDisposable? IManagedNodeHost.BeginManagedNodeMutation(IAsyncNodeManager owner, ArrayOf<NodeId> nodeIds)
        {
            return BeginManagedNodeMutation(owner, nodeIds);
        }

        ValueTask<NodeIdReservations.Reservation> IManagedNodeHost.ReserveManagedNodeIdsAsync(
            AsyncCustomNodeManager owner,
            ArrayOf<NodeId> nodeIds,
            Dictionary<NodeId, NodeState> nodes,
            CancellationToken cancellationToken)
        {
            return ReserveManagedNodeIdsAsync(owner, nodeIds, nodes, cancellationToken);
        }

        NodeState? IManagedNodeHost.IndexManagedNode(
            IAsyncNodeManager owner,
            NamespaceTable namespaces,
            PredefinedNodeDictionary dictionary,
            NodeState node,
            NodeId serviceReservation)
        {
            return IndexManagedNode(owner, namespaces, dictionary, node, serviceReservation);
        }

        NodeState? IManagedNodeHost.ReplaceManagedNode(
            IAsyncNodeManager owner, PredefinedNodeDictionary dictionary, NodeId nodeId, NodeState node)
        {
            return ReplaceManagedNode(owner, dictionary, nodeId, node);
        }

        bool IManagedNodeHost.TryRemoveManagedNode(
            IAsyncNodeManager owner, PredefinedNodeDictionary dictionary, NodeState node)
        {
            return TryRemoveManagedNode(owner, dictionary, node);
        }

        void IManagedNodeHost.ReleaseDeletedManagedNodes(
            AsyncCustomNodeManager owner,
            NamespaceTable namespaces,
            PredefinedNodeDictionary dictionary,
            List<NodeState> nodes)
        {
            ReleaseDeletedManagedNodes(owner, namespaces, dictionary, nodes);
        }

        ValueTask<bool> IManagedNodeHost.TryAddManagedNodeReferenceAsync(
            AsyncCustomNodeManager owner,
            NodeState target,
            LocalReference reference,
            CancellationToken cancellationToken)
        {
            return TryAddManagedNodeReferenceAsync(owner, target, reference, cancellationToken);
        }

        ValueTask<bool?> IManagedNodeHost.TryRemoveManagedNodeReferenceAsync(
            AsyncCustomNodeManager owner,
            LocalReference reference,
            CancellationToken cancellationToken)
        {
            return TryRemoveManagedNodeReferenceAsync(owner, reference, cancellationToken);
        }

        ValueTask IManagedNodeHost.RemoveManagedNodeReferencesAsync(
            AsyncCustomNodeManager owner,
            List<LocalReference> referencesToRemove,
            NodeManagerCallbackPermit? callbackPermit,
            CancellationToken cancellationToken)
        {
            return RemoveManagedNodeReferencesAsync(owner, referencesToRemove, callbackPermit, cancellationToken);
        }

        void IManagedNodeHost.DeferTypeRemoval(NodeId typeId, long registrationVersion)
        {
            DeferTypeRemoval(typeId, registrationVersion);
        }

        IAsyncNodeManager? IRootNotifierHost.GetPublishedRootNotifierOwner(AsyncCustomNodeManager owner)
        {
            return GetPublishedRootNotifierOwner(owner);
        }

        ValueTask<bool> IRootNotifierHost.PublishManagedRootNotifierReferenceAsync(
            AsyncCustomNodeManager owner,
            IAsyncNodeManager registeredFacade,
            NodeState notifier,
            CancellationToken cancellationToken)
        {
            return PublishManagedRootNotifierReferenceAsync(owner, registeredFacade, notifier, cancellationToken);
        }

        ValueTask IRootNotifierHost.RemoveWithdrawnRootNotifierReferenceAsync(
            AsyncCustomNodeManager owner,
            IAsyncNodeManager registeredFacade,
            NodeId notifierId,
            CancellationToken cancellationToken)
        {
            return RemoveWithdrawnRootNotifierReferenceAsync(owner, registeredFacade, notifierId, cancellationToken);
        }

        ValueTask<ServiceResult> IHistoryContinuationAdmission.CaptureHistoryContinuationAsync(
            OperationContext context,
            HistorianContinuationState state,
            bool validateSource,
            CancellationToken cancellationToken)
        {
            return CaptureHistoryContinuationAsync(context, state, validateSource, cancellationToken);
        }

        NodeManagerEventSources ISourceGenerationRouting.EventSources => EventSources;

        NodeManagerMetrics ISourceGenerationRouting.Metrics => Metrics;

        bool IPooledReadHost.PoolsReadResults => PoolsReadResults;

        ValueTask<(ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnosticInfos)> IPooledReadHost.ReadPooledAsync(
            OperationContext context,
            double maxAge,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<ReadValueId> nodesToRead,
            ReadResultBuffer buffer,
            CancellationToken cancellationToken)
        {
            return ReadPooledAsync(context, maxAge, timestampsToReturn, nodesToRead, buffer, cancellationToken);
        }

        bool ISessionActivationHost.NotifiesRegisteredSessions => NotifiesRegisteredSessions;

        ValueTask ISessionActivationHost.NotifyRegisteredSessionActivatedAsync(
            OperationContext context,
            ISession session,
            CancellationToken cancellationToken,
            bool unchangedIdentity)
        {
            return NotifyRegisteredSessionActivatedAsync(context, session, cancellationToken, unchangedIdentity);
        }

        void IAddressSpaceDecisionGuard.ThrowIfDecisionReservesAddressSpace(NodeManagerDecisionContext? context)
        {
            ThrowIfDecisionReservesAddressSpace(context);
        }
    }
}
