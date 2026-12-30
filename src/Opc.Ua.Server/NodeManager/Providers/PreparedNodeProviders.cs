// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The raw providers of a batch of changes that are prepared but not published yet, in the order of the
    /// batch. The server has no routes to them before the publication.
    /// </summary>
    internal sealed class PreparedNodeProviders
    {
        /// <summary>
        /// The hosts of the providers. The array does not change; another one replaces it.
        /// </summary>
        public NodeProviderNodeManager[] Hosts => Volatile.Read(ref m_hosts);

        /// <summary>
        /// Adds a prepared node manager when it hosts a raw provider. The batch prepares one at a time.
        /// </summary>
        public void Add(IAsyncNodeManager nodeManager)
        {
            if (nodeManager is NodeProviderNodeManager host)
            {
                Volatile.Write(ref m_hosts, [.. m_hosts, host]);
            }
        }

        private NodeProviderNodeManager[] m_hosts = [];
    }
}
