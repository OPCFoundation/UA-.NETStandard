// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Migration shim that registers a 2.0.3 <see cref="INodeManagerFactory"/>
    /// on the server builder.
    /// </summary>
    public static class OpcUaServerBuilderNodeManagerShims
    {
        extension(IOpcUaServerBuilder builder)
        {
            /// <summary>
            /// Registers a 2.0.3 node manager factory.
            /// </summary>
            /// <param name="factory">The factory.</param>
            /// <exception cref="ArgumentNullException">
            /// <paramref name="factory"/> compares equal to <see langword="null"/>.
            /// </exception>
            [Obsolete(MigrationShim.Removed +
                "Register an IAsyncNodeManagerFactory with AddNodeManager(IAsyncNodeManagerFactory)." +
                MigrationShim.NodeManagerGuide)]
            public IOpcUaServerBuilder AddNodeManager(INodeManagerFactory factory)
            {
                if (factory == null)
                {
                    throw new ArgumentNullException(nameof(factory));
                }
                return builder.AddNodeManager(factory.AsAsync());
            }
        }
    }
}
