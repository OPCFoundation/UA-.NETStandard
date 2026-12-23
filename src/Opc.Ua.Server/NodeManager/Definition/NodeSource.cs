// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Describes where the predefined nodes of an <see cref="AddressSpaceDefinition"/>
    /// come from.
    /// </summary>
    /// <remarks>
    /// A source holds no node instances: it creates them when the definition is
    /// activated, so the definition itself stays immutable.
    /// </remarks>
    public abstract class NodeSource
    {
        /// <summary>
        /// Prevents derivation outside the server assembly.
        /// </summary>
        private protected NodeSource()
        {
        }

        /// <summary>
        /// A short description of the source, used in diagnostics.
        /// </summary>
        public abstract string Description { get; }

        /// <summary>
        /// Creates the root nodes of the source.
        /// </summary>
        /// <param name="context">The system context of the activating manager.</param>
        /// <param name="cancellationToken">Cancels loading.</param>
        /// <returns>The root nodes, in the order they are registered.</returns>
        public abstract ValueTask<NodeStateCollection> LoadAsync(
            ISystemContext context,
            CancellationToken cancellationToken);

        /// <summary>
        /// A source that calls a synchronous factory, such as the generated
        /// <c>NodeStateCollection.Add{Model}(context)</c> extension.
        /// </summary>
        /// <param name="factory">Creates the root nodes.</param>
        /// <param name="description">An optional description for diagnostics.</param>
        /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <c>null</c>.</exception>
        public static NodeSource FromFactory(
            Func<ISystemContext, NodeStateCollection> factory,
            string? description = null)
        {
            if (factory == null)
            {
                throw new ArgumentNullException(nameof(factory));
            }
            return new FactorySource(factory, description ?? "factory");
        }

        /// <summary>
        /// A source that calls an asynchronous factory.
        /// </summary>
        /// <param name="factory">Creates the root nodes.</param>
        /// <param name="description">An optional description for diagnostics.</param>
        /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <c>null</c>.</exception>
        public static NodeSource FromAsyncFactory(
            Func<ISystemContext, CancellationToken, ValueTask<NodeStateCollection>> factory,
            string? description = null)
        {
            if (factory == null)
            {
                throw new ArgumentNullException(nameof(factory));
            }
            return new AsyncFactorySource(factory, description ?? "async factory");
        }

        /// <summary>
        /// A source that loads an embedded node set resource (<c>.uanodes</c> or
        /// NodeSet XML) through <see cref="NodeStateCollection.LoadFromResource"/>.
        /// </summary>
        /// <param name="assembly">The assembly that embeds the resource.</param>
        /// <param name="resourcePath">The resource path.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="assembly"/> or <paramref name="resourcePath"/> is <c>null</c>.
        /// </exception>
        public static NodeSource FromResource(Assembly assembly, string resourcePath)
        {
            if (assembly == null)
            {
                throw new ArgumentNullException(nameof(assembly));
            }
            if (string.IsNullOrEmpty(resourcePath))
            {
                throw new ArgumentNullException(nameof(resourcePath));
            }
            return new ResourceSource(assembly, resourcePath);
        }

        private sealed class FactorySource : NodeSource
        {
            public FactorySource(Func<ISystemContext, NodeStateCollection> factory, string description)
            {
                m_factory = factory;
                Description = description;
            }

            public override string Description { get; }

            public override ValueTask<NodeStateCollection> LoadAsync(
                ISystemContext context,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new ValueTask<NodeStateCollection>(m_factory(context) ?? []);
            }

            private readonly Func<ISystemContext, NodeStateCollection> m_factory;
        }

        private sealed class AsyncFactorySource : NodeSource
        {
            public AsyncFactorySource(
                Func<ISystemContext, CancellationToken, ValueTask<NodeStateCollection>> factory,
                string description)
            {
                m_factory = factory;
                Description = description;
            }

            public override string Description { get; }

            public override async ValueTask<NodeStateCollection> LoadAsync(
                ISystemContext context,
                CancellationToken cancellationToken)
            {
                return await m_factory(context, cancellationToken).ConfigureAwait(false) ?? [];
            }

            private readonly Func<ISystemContext, CancellationToken, ValueTask<NodeStateCollection>> m_factory;
        }

        private sealed class ResourceSource : NodeSource
        {
            public ResourceSource(Assembly assembly, string resourcePath)
            {
                m_assembly = assembly;
                m_resourcePath = resourcePath;
            }

            public override string Description => m_resourcePath;

            public override ValueTask<NodeStateCollection> LoadAsync(
                ISystemContext context,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var nodes = new NodeStateCollection();
                nodes.LoadFromResource(context, m_resourcePath, m_assembly, true);
                return new ValueTask<NodeStateCollection>(nodes);
            }

            private readonly Assembly m_assembly;
            private readonly string m_resourcePath;
        }
    }
}
