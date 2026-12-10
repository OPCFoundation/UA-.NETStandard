// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server.AliasNames;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The services hosted by the owner of namespace 0: the diagnostics
    /// (<see cref="ServerDiagnosticsService"/>), the capabilities
    /// (<see cref="ServerCapabilitiesService"/>), the server configuration
    /// (<see cref="ServerConfigurationService"/>) and the namespace metadata
    /// (<see cref="NamespaceMetadataService"/>). The services own no nodes. This manager loads
    /// namespace 0 once, lets them replace and bind the nodes they implement, registers the nodes
    /// they create and forwards the monitoring, session and shutdown notifications they need.
    /// </summary>
    public partial class ServerNodeManager : INodeManagerShutdown, IKeyCredentialPushHost
    {
        /// <summary>
        /// The server, session and subscription diagnostics hosted by this manager.
        /// </summary>
        public ServerDiagnosticsService Diagnostics => m_diagnostics;

        /// <summary>
        /// The server capabilities hosted by this manager.
        /// </summary>
        public ServerCapabilitiesService Capabilities => m_capabilities;

        /// <inheritdoc/>
        IServerDiagnostics IServerNodeManager.Diagnostics => m_diagnostics;

        /// <inheritdoc/>
        IServerCapabilitiesRegistry IServerNodeManager.Capabilities => m_capabilities;

        /// <summary>
        /// The server configuration hosted by this manager, or <see langword="null"/> when the
        /// manager was created without push configuration.
        /// </summary>
        public ServerConfigurationService? ServerConfiguration => m_serverConfiguration;

        /// <summary>
        /// The namespace metadata of <c>Server/Namespaces</c>.
        /// </summary>
        public NamespaceMetadataService NamespaceMetadata => m_namespaceMetadata;

        /// <inheritdoc/>
        IServerConfigurationService? IServerNodeManager.ServerConfiguration => m_serverConfiguration;

        /// <inheritdoc/>
        INamespaceMetadataService? IServerNodeManager.NamespaceMetadata => m_namespaceMetadata;

        /// <inheritdoc/>
        /// <remarks>
        /// Another node manager links its <see cref="NamespaceMetadataState"/> to
        /// <c>Server/Namespaces</c> this way, which raises no <c>StateChanged</c> event, so the
        /// namespace metadata re-reads the references.
        /// </remarks>
        public override async ValueTask AddReferencesAsync(
            IDictionary<NodeId, IList<IReference>> references,
            CancellationToken cancellationToken = default)
        {
            await base.AddReferencesAsync(references, cancellationToken).ConfigureAwait(false);

            if (references != null && references.ContainsKey(ObjectIds.Server_Namespaces))
            {
                await m_namespaceMetadata.ReferencesChangedAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public override async ValueTask<ServiceResult> DeleteReferenceAsync(
            NodeHandle sourceHandle,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            bool deleteBidirectional,
            CancellationToken cancellationToken = default)
        {
            ServiceResult result = await base.DeleteReferenceAsync(
                sourceHandle,
                referenceTypeId,
                isInverse,
                targetId,
                deleteBidirectional,
                cancellationToken).ConfigureAwait(false);

            if (ServiceResult.IsGood(result))
            {
                await m_namespaceMetadata.ReferencesChangedAsync(cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Per OPC UA Part 12 §7.10.2, an abandoned PushManagement transaction must not block
        /// every other Session indefinitely: the server configuration cancels the transaction
        /// the closing Session owns and closes its TrustList write handles.
        /// </remarks>
        public override async ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            m_serverConfiguration?.SessionClosing(sessionId);

            await base.SessionClosingAsync(context, sessionId, deleteSubscriptions, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Drains the deferred server configuration effects before the address space is torn
        /// down (see <see cref="MasterNodeManager.ShutdownAsync"/>).
        /// </summary>
        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            await PrepareForShutdownAsync().ConfigureAwait(false);
            await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        ValueTask INodeManagerShutdown.PrepareForShutdownAsync()
        {
            return PrepareForShutdownAsync();
        }

        /// <summary>
        /// Registers a node the server configuration created, linking it to a parent another
        /// node manager owns through <paramref name="externalReferences"/>.
        /// </summary>
        internal ValueTask AddServerNodeAsync(
            ISystemContext context,
            NodeState node,
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken)
        {
            return AddPredefinedNodeAsync(context, node, externalReferences, cancellationToken);
        }

        /// <summary>
        /// Makes a node the server configuration created a root event notifier.
        /// </summary>
        internal ValueTask AddServerRootNotifierAsync(NodeState notifier, CancellationToken cancellationToken)
        {
            return AddRootNotifierAsync(notifier, cancellationToken);
        }

        /// <inheritdoc/>
        NodeState? IKeyCredentialPushHost.FindPredefinedNode(NodeId nodeId)
        {
            return FindPredefinedNode<NodeState>(nodeId);
        }

        /// <inheritdoc/>
        ValueTask IKeyCredentialPushHost.AddPredefinedNodeAsync(NodeState node, CancellationToken cancellationToken)
        {
            return AddPredefinedNodeAsync(node, cancellationToken);
        }

        /// <inheritdoc/>
        async ValueTask IKeyCredentialPushHost.DeleteNodeAsync(NodeState node, CancellationToken cancellationToken)
        {
            await DeleteNodeAsync(SystemContext, node.NodeId, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Stops the server configuration's alarm and user-management work and drains its
        /// deferred effects.
        /// </summary>
        private ValueTask PrepareForShutdownAsync()
        {
            return m_serverConfiguration?.PrepareForShutdownAsync() ?? default;
        }

        private readonly AliasNameServerOptions m_aliasNameOptions;
        private readonly NamespaceMetadataService m_namespaceMetadata;
        private readonly ServerConfigurationService? m_serverConfiguration;
    }
}
