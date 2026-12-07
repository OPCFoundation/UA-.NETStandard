// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The namespace metadata of the server, hosted by the server node manager that owns
    /// <c>Server/Namespaces</c>: lookup and creation of <see cref="NamespaceMetadataState"/> nodes and
    /// the <see cref="DefaultPermissionsChanged"/> notification. The behaviour lives in
    /// <see cref="NamespaceMetadataRegistry"/>; this service also answers the synchronous and
    /// asynchronous metadata lookups (<see cref="INamespaceMetadataSnapshot"/>,
    /// <see cref="INamespaceMetadataSource"/>) of <see cref="NamespaceDefaultPermissionReader"/>.
    /// </summary>
    public sealed class NamespaceMetadataService :
        INamespaceMetadataService,
        INamespaceMetadataHost,
        INamespaceMetadataSnapshot,
        INamespaceMetadataSource,
        INamespaceDefaultPermissionCacheProvider
    {
        /// <summary>
        /// Creates the namespace metadata of the server whose <c>Server/Namespaces</c> node is owned
        /// by <paramref name="host"/>.
        /// </summary>
        internal NamespaceMetadataService(AsyncCustomNodeManager host, ILogger logger)
        {
            m_host = host;
            m_registry = new NamespaceMetadataRegistry(this, logger);
        }

        /// <inheritdoc/>
        NamespaceDefaultPermissionCache INamespaceDefaultPermissionCacheProvider.DefaultPermissionCache
            => m_registry.DefaultPermissionCache;

        /// <inheritdoc/>
        public event EventHandler? DefaultPermissionsChanged
        {
            add => m_registry.DefaultPermissionsChanged += value;
            remove => m_registry.DefaultPermissionsChanged -= value;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Returns <c>null</c> when the namespace is described by a
        /// <c>NamespaceMetadataType</c> Object that is not a
        /// <see cref="NamespaceMetadataState"/>, e.g. one created by an untyped
        /// NodeSet import.
        /// </remarks>
        public ValueTask<NamespaceMetadataState?> GetNamespaceMetadataStateAsync(
            string namespaceUri,
            CancellationToken cancellationToken = default)
        {
            return m_registry.GetAsync(namespaceUri, cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Returns <c>null</c> when the namespace is described by a
        /// <c>NamespaceMetadataType</c> Object that is not a
        /// <see cref="NamespaceMetadataState"/>, e.g. one created by an untyped
        /// NodeSet import.
        /// </remarks>
        public ValueTask<NamespaceMetadataState?> GetNamespaceMetadataStateAsync(
            ushort namespaceIndex,
            CancellationToken cancellationToken = default)
        {
            return m_registry.GetAsync(namespaceIndex, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask<NamespaceMetadataState?> CreateNamespaceMetadataStateAsync(
            string namespaceUri,
            CancellationToken cancellationToken = default)
        {
            return m_registry.CreateAsync(namespaceUri, cancellationToken);
        }

        /// <summary>
        /// Starts tracking the metadata nodes under <c>Server/Namespaces</c>.
        /// </summary>
        internal void Attach(ISystemContext context)
        {
            m_registry.Attach(context);
        }

        /// <summary>
        /// Stops tracking the metadata nodes.
        /// </summary>
        internal void Detach()
        {
            m_registry.Detach();
        }

        /// <summary>
        /// Drops the metadata lookup cache after a reference of <c>Server/Namespaces</c> changed
        /// without a <c>StateChanged</c> event, e.g. when another node manager links its
        /// <see cref="NamespaceMetadataState"/> there, and re-reads the references.
        /// </summary>
        internal ValueTask ReferencesChangedAsync(CancellationToken cancellationToken)
        {
            m_registry.Invalidate();
            return m_registry.PrimeReferencesAsync(cancellationToken);
        }

        /// <summary>
        /// Gets the metadata Object of <paramref name="namespaceUri"/>, typed
        /// or untyped, or <c>null</c> when the namespace has none.
        /// </summary>
        internal ValueTask<NamespaceMetadataNode?> GetNamespaceMetadataNodeAsync(
            string namespaceUri,
            CancellationToken cancellationToken = default)
        {
            return m_registry.GetNodeAsync(namespaceUri, cancellationToken);
        }

        /// <summary>
        /// Gets the metadata Object of <paramref name="namespaceUri"/>, typed or
        /// untyped, and creates a <see cref="NamespaceMetadataState"/> only when
        /// the namespace has none; <c>null</c> when it cannot be created. While an
        /// untyped metadata Object whose <c>NamespaceUri</c> cannot be resolved yet
        /// may describe the namespace, its incomplete view is returned and nothing
        /// is created.
        /// </summary>
        internal ValueTask<NamespaceMetadataNode?> GetOrCreateNamespaceMetadataNodeAsync(
            string namespaceUri,
            CancellationToken cancellationToken = default)
        {
            return m_registry.GetOrCreateNodeAsync(namespaceUri, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask<NamespaceMetadataNode?> INamespaceMetadataSource.GetNamespaceMetadataNodeAsync(
            ushort namespaceIndex,
            CancellationToken cancellationToken)
        {
            return m_registry.GetNodeAsync(namespaceIndex, cancellationToken);
        }

        /// <inheritdoc/>
        bool INamespaceMetadataSnapshot.TryGetNamespaceMetadataState(
            ushort namespaceIndex,
            out NamespaceMetadataNode? state)
        {
            return m_registry.TryGetSnapshot(namespaceIndex, out state);
        }

        /// <inheritdoc/>
        ServerSystemContext INamespaceMetadataHost.SystemContext => m_host.SystemContext;

        /// <inheritdoc/>
        ushort INamespaceMetadataHost.NamespaceIndex => m_host.NamespaceIndex;

        /// <inheritdoc/>
        NamespacesState? INamespaceMetadataHost.FindServerNamespacesNode()
        {
            return m_host.FindPredefinedNode<NamespacesState>(ObjectIds.Server_Namespaces);
        }

        /// <inheritdoc/>
        ValueTask INamespaceMetadataHost.AddPredefinedNodeAsync(NodeState node, CancellationToken cancellationToken)
        {
            return new ValueTask(m_host.AddressSpace.AddNodeAsync(node, cancellationToken).AsTask());
        }

        private readonly AsyncCustomNodeManager m_host;
        private readonly NamespaceMetadataRegistry m_registry;
    }
}
