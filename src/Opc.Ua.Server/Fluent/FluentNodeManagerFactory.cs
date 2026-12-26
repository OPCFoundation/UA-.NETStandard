// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Creates fluent node managers from a delegate, for address spaces that need no
    /// subclass of <see cref="FluentNodeManagerBase"/>.
    /// </summary>
    /// <remarks>
    /// Pass a fluent callback to create a few nodes in one namespace, or a definition
    /// callback to use everything an <see cref="AddressSpaceDefinition"/> offers: NodeSets
    /// and generated nodes, instance and node hooks, observers, a historian and, through
    /// <c>ConfigureFluent</c>, the fluent builder.
    /// </remarks>
    public sealed class FluentNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <summary>
        /// Creates a factory for the nodes <paramref name="build"/> adds.
        /// </summary>
        /// <param name="namespaceUri">The namespace the manager owns.</param>
        /// <param name="build">Creates and places every node.</param>
        /// <exception cref="ArgumentException"><paramref name="namespaceUri"/> is empty.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="build"/> is <c>null</c>.</exception>
        public FluentNodeManagerFactory(string namespaceUri, Action<INodeManagerBuilder> build)
            : this(namespaceUri, build, null)
        {
        }

        /// <summary>
        /// Creates a factory for the address space <paramref name="define"/> describes.
        /// </summary>
        /// <param name="define">
        /// Describes the address space; called once for each manager, before its activation.
        /// </param>
        /// <param name="namespaceUris">The namespaces the manager owns; the first is its default.</param>
        /// <exception cref="ArgumentException">
        /// <paramref name="namespaceUris"/> is empty or has an empty entry.
        /// </exception>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public FluentNodeManagerFactory(
            Action<AddressSpaceDefinitionBuilder> define,
            params string[] namespaceUris)
        {
            m_define = define ?? throw new ArgumentNullException(nameof(define));
            if (namespaceUris == null)
            {
                throw new ArgumentNullException(nameof(namespaceUris));
            }
            if (namespaceUris.Length == 0)
            {
                throw new ArgumentException("A namespace URI is required.", nameof(namespaceUris));
            }
            foreach (string namespaceUri in namespaceUris)
            {
                if (string.IsNullOrWhiteSpace(namespaceUri))
                {
                    throw new ArgumentException("Namespace URI must not be empty.", nameof(namespaceUris));
                }
            }
            m_namespaceUris = [.. namespaceUris];
        }

        internal FluentNodeManagerFactory(
            string namespaceUri,
            Action<INodeManagerBuilder> build,
            string? rootBrowseName)
        {
            if (string.IsNullOrWhiteSpace(namespaceUri))
            {
                throw new ArgumentException("Namespace URI must not be empty.", nameof(namespaceUri));
            }
            if (rootBrowseName != null && string.IsNullOrWhiteSpace(rootBrowseName))
            {
                throw new ArgumentException(
                    "Root browse name must not be empty.",
                    nameof(rootBrowseName));
            }
            if (build == null)
            {
                throw new ArgumentNullException(nameof(build));
            }
            m_namespaceUris = [namespaceUri];
            m_define = definition => definition.ConfigureFluent(builder =>
            {
                // Staged before the build delegate runs, so it can parent nodes to
                // the root by NodeId or reach it by browse path.
                if (rootBrowseName != null)
                {
                    builder.Add(CreateRootFolder(builder.DefaultNamespaceIndex, rootBrowseName));
                }
                build(builder);
            });
        }

        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris => m_namespaceUris;

        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ILogger logger = server.Telemetry.CreateLogger<FluentNodeManager>();
#pragma warning disable CA2000 // Ownership transfers to the master node manager.
            var manager = new FluentNodeManager(server, configuration, logger, m_define, m_namespaceUris);
#pragma warning restore CA2000
            return new ValueTask<IAsyncNodeManager>(manager);
        }

        /// <summary>
        /// Builds the root folder with an explicit string NodeId, which stays
        /// the address clients browse. The builder supplies the inverse
        /// Organizes reference to the Objects folder.
        /// </summary>
        private static FolderState CreateRootFolder(
            ushort namespaceIndex,
            string browseName)
        {
            return new FolderState(null)
            {
                NodeId = new NodeId(browseName, namespaceIndex),
                BrowseName = new QualifiedName(browseName, namespaceIndex),
                DisplayName = new LocalizedText(browseName),
                TypeDefinitionId = ObjectTypeIds.FolderType
            };
        }

        private readonly Action<AddressSpaceDefinitionBuilder> m_define;
        private readonly string[] m_namespaceUris;
    }

    /// <summary>
    /// The fluent node manager of <see cref="FluentNodeManagerFactory"/>.
    /// </summary>
    internal sealed class FluentNodeManager : FluentNodeManagerBase
    {
        public FluentNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            ILogger logger,
            Action<AddressSpaceDefinitionBuilder> define,
            string[] namespaceUris)
            : base(server, configuration, logger, namespaceUris)
        {
            m_define = define ?? throw new ArgumentNullException(nameof(define));
        }

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            m_define(definition);
        }

        private readonly Action<AddressSpaceDefinitionBuilder> m_define;
    }
}
