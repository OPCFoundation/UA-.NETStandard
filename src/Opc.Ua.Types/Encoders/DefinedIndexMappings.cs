// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// The mappings that keep the indexes a value can use, for the encoded bodies in it. The other
    /// indexes are <see cref="IndexMapping.Unknown"/>. The mappings are as long as the tables, so
    /// they are only created when a body needs them, and once for all bodies of a message.
    /// </summary>
    /// <param name="namespaces">The number of namespace indexes the value can use.</param>
    /// <param name="servers">The number of server indexes the value can use.</param>
    internal sealed class DefinedIndexMappings(int namespaces, int servers)
    {
        /// <summary>
        /// Returns the mapping for the namespace indexes.
        /// </summary>
        /// <param name="context">The context the value belongs to.</param>
        public ushort[] GetNamespaces(IServiceMessageContext context)
        {
            return m_namespaces ??= IndexMapping.CreateIdentity(
                Math.Min(namespaces, context.NamespaceUris.Count));
        }

        /// <summary>
        /// Returns the mapping for the server indexes.
        /// </summary>
        /// <param name="context">The context the value belongs to.</param>
        public ushort[] GetServers(IServiceMessageContext context)
        {
            return m_servers ??= IndexMapping.CreateIdentity(Math.Min(servers, context.ServerUris.Count));
        }

        private ushort[]? m_namespaces;
        private ushort[]? m_servers;
    }
}
