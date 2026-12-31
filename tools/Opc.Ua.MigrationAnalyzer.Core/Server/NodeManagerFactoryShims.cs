// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The 2.0.3 synchronous node manager interface, restored as a name for
    /// an <see cref="IAsyncNodeManager"/>.
    /// </summary>
    /// <remarks>
    /// The 2.0.3 synchronous service members are not restored: they used the
    /// <c>Processed</c> claim flag and <c>ReadValueId.Handle</c>, which 2.1
    /// removed. <see cref="CustomNodeManager2"/> implements this interface,
    /// so a 2.0.3 <see cref="INodeManagerFactory"/> that creates a
    /// <see cref="CustomNodeManager2"/> subclass builds. A class that
    /// implemented the 2.0.3 interface directly must implement
    /// <see cref="IAsyncNodeManager"/>.
    /// </remarks>
    [Obsolete(MigrationShim.Removed +
        "Implement IAsyncNodeManager, or derive from AsyncCustomNodeManager." +
        MigrationShim.NodeManagerGuide)]
    public interface INodeManager : IAsyncNodeManager
    {
    }

    /// <summary>
    /// The 2.0.3 synchronous node manager factory.
    /// </summary>
    [Obsolete(MigrationShim.Removed + "Implement IAsyncNodeManagerFactory." + MigrationShim.NodeManagerGuide)]
    public interface INodeManagerFactory
    {
        /// <summary>
        /// Creates the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        INodeManager Create(IServerInternal server, ApplicationConfiguration configuration);

        /// <summary>
        /// The namespaces of the node manager.
        /// </summary>
        ArrayOf<string> NamespacesUris { get; }
    }

    /// <summary>
    /// Migration shims that register a 2.0.3 <see cref="INodeManagerFactory"/>
    /// as an <see cref="IAsyncNodeManagerFactory"/>.
    /// </summary>
    public static class NodeManagerFactoryShims
    {
        private const string kRegistration = MigrationShim.Removed +
            "Register an IAsyncNodeManagerFactory with AddNodeManager(IAsyncNodeManagerFactory)." +
            MigrationShim.NodeManagerGuide;

        extension(INodeManagerFactory factory)
        {
            // AsAsync is the 2.0.3 name of the adapter, not an asynchronous call.
#pragma warning disable RCS1047 // Remove suffix 'Async' from non-asynchronous method name
            /// <summary>
            /// Wraps the factory as an <see cref="IAsyncNodeManagerFactory"/>.
            /// The same factory always returns the same wrapper, so it can be
            /// removed again.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Implement IAsyncNodeManagerFactory." + MigrationShim.NodeManagerGuide)]
            public IAsyncNodeManagerFactory AsAsync()
            {
                if (factory == null)
                {
                    throw new ArgumentNullException(nameof(factory));
                }
                return s_adapters.GetValue(factory, f => new Adapter(f));
            }
#pragma warning restore RCS1047
        }

        extension(IStandardServer server)
        {
            /// <summary>
            /// Registers a 2.0.3 node manager factory.
            /// </summary>
            /// <param name="nodeManagerFactory">The factory.</param>
            [Obsolete(kRegistration)]
            public void AddNodeManager(INodeManagerFactory nodeManagerFactory)
            {
                Require(server).AddNodeManager(nodeManagerFactory.AsAsync());
            }

            /// <summary>
            /// Removes a 2.0.3 node manager factory registered with
            /// <c>AddNodeManager(INodeManagerFactory)</c>.
            /// </summary>
            /// <param name="nodeManagerFactory">The factory.</param>
            [Obsolete(kRegistration)]
            public void RemoveNodeManager(INodeManagerFactory nodeManagerFactory)
            {
                Require(server).RemoveNodeManager(nodeManagerFactory.AsAsync());
            }
        }

        private static T Require<T>(T value) where T : class
        {
            return value ?? throw new ArgumentNullException(nameof(value));
        }

        private static readonly ConditionalWeakTable<INodeManagerFactory, Adapter> s_adapters = new();

        private sealed class Adapter : IAsyncNodeManagerFactory
        {
            public Adapter(INodeManagerFactory factory)
            {
                m_factory = factory;
            }

            public ArrayOf<string> NamespacesUris => m_factory.NamespacesUris;

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                INodeManager nodeManager = m_factory.Create(server.GetServer(), configuration) ??
                    throw new InvalidOperationException(
                        $"{m_factory.GetType().FullName}.Create returned no node manager.");
                return new ValueTask<IAsyncNodeManager>(nodeManager);
            }

            private readonly INodeManagerFactory m_factory;
        }
    }
}
