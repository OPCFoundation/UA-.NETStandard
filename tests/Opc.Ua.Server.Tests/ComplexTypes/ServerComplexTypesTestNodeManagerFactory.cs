// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// <see cref="IAsyncNodeManagerFactory"/> for the
    /// <see cref="ServerComplexTypesTestNodeManager"/> so it can be plugged into
    /// a server through the standard node manager factory collection.
    /// </summary>
    internal sealed class ServerComplexTypesTestNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris => [ServerComplexTypesTestNodeManager.NamespaceUri];

        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            IServerInternal server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Ownership of the node manager is transferred to the server.
#pragma warning disable CA2000 // Ownership of the node manager is transferred to the server.
            return new ValueTask<IAsyncNodeManager>(new ServerComplexTypesTestNodeManager(server, configuration));
#pragma warning restore CA2000
        }
    }
}
