// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The InMemory tier: a <see cref="NodeState"/> address space configured entirely by
    /// its <see cref="AddressSpaceDefinition"/> - node sources, instance and node hooks,
    /// value and method bindings, middleware, observers and the historian - without
    /// subclassing.
    /// </summary>
    /// <remarks>
    /// Everything <see cref="AsyncCustomNodeManager"/> does (routing, permissions, push-first
    /// monitoring, model change events, the address space editor through
    /// <see cref="AsyncCustomNodeManager.AddressSpace"/>) applies. Use the raw tier
    /// (<see cref="INodeProvider"/>) for backends without node objects, and the simple
    /// tier (<see cref="SimpleNodeProvider"/>) for a few variables and methods.
    /// </remarks>
    public sealed class InMemoryNodeManager : AsyncCustomNodeManager
    {
        /// <summary>
        /// Creates a manager that owns <paramref name="namespaceUris"/>.
        /// </summary>
        /// <param name="context">The context the host created for the manager.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="define">Describes the address space (called once, before activation).</param>
        /// <param name="namespaceUris">The namespaces the manager owns; the first is its default.</param>
        /// <exception cref="ArgumentNullException"><paramref name="define"/> is <c>null</c>.</exception>
        public InMemoryNodeManager(
            INodeProviderContext context,
            ApplicationConfiguration configuration,
            Action<AddressSpaceDefinitionBuilder> define,
            params string[] namespaceUris)
            : this(context, configuration, ValueSamplingPolicy.Auto, define, namespaceUris)
        {
        }

        /// <summary>
        /// Creates a manager that owns <paramref name="namespaceUris"/>.
        /// </summary>
        /// <param name="context">The context the host created for the manager.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="samplingPolicy">Which data-change items the shared sampler polls.</param>
        /// <param name="define">Describes the address space (called once, before activation).</param>
        /// <param name="namespaceUris">The namespaces the manager owns; the first is its default.</param>
        /// <exception cref="ArgumentNullException"><paramref name="define"/> is <c>null</c>.</exception>
        public InMemoryNodeManager(
            INodeProviderContext context,
            ApplicationConfiguration configuration,
            ValueSamplingPolicy samplingPolicy,
            Action<AddressSpaceDefinitionBuilder> define,
            params string[] namespaceUris)
            : base(context, configuration, samplingPolicy, namespaceUris)
        {
            m_define = define ?? throw new ArgumentNullException(nameof(define));
        }

        /// <summary>
        /// A factory that creates an <see cref="InMemoryNodeManager"/> per host context.
        /// </summary>
        /// <param name="define">Describes the address space of each manager.</param>
        /// <param name="namespaceUris">The namespaces the manager owns; the first is its default.</param>
        /// <exception cref="ArgumentNullException"><paramref name="define"/> is <c>null</c>.</exception>
        public static IAsyncNodeManagerFactory CreateFactory(
            Action<AddressSpaceDefinitionBuilder> define,
            params string[] namespaceUris)
        {
            return CreateFactory(ValueSamplingPolicy.Auto, define, namespaceUris);
        }

        /// <summary>
        /// A factory that creates an <see cref="InMemoryNodeManager"/> per host context.
        /// </summary>
        /// <param name="samplingPolicy">Which data-change items the shared sampler polls.</param>
        /// <param name="define">Describes the address space of each manager.</param>
        /// <param name="namespaceUris">The namespaces the manager owns; the first is its default.</param>
        /// <exception cref="ArgumentNullException"><paramref name="define"/> is <c>null</c>.</exception>
        public static IAsyncNodeManagerFactory CreateFactory(
            ValueSamplingPolicy samplingPolicy,
            Action<AddressSpaceDefinitionBuilder> define,
            params string[] namespaceUris)
        {
            if (define == null)
            {
                throw new ArgumentNullException(nameof(define));
            }
            return new Factory(samplingPolicy, define, namespaceUris);
        }

        /// <inheritdoc/>
        protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
        {
            base.DefineAddressSpace(definition);
            m_define(definition);
        }

        private sealed class Factory(
            ValueSamplingPolicy samplingPolicy,
            Action<AddressSpaceDefinitionBuilder> define,
            string[] namespaceUris) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => namespaceUris;

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
#pragma warning disable CA2000 // the server owns the returned manager.
                return new ValueTask<IAsyncNodeManager>(
                    new InMemoryNodeManager(server, configuration, samplingPolicy, define, namespaceUris));
#pragma warning restore CA2000
            }
        }

        private readonly Action<AddressSpaceDefinitionBuilder> m_define;
    }
}
