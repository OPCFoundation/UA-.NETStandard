// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Interface of the main node manager factory which helps creating main
    /// node managers used by the server.
    /// </summary>
    public interface IMainNodeManagerFactory
    {
        /// <summary>
        /// Creates the server node manager: the single owner of namespace 0 and the server's
        /// diagnostics namespace, which hosts the server configuration and namespace metadata.
        /// </summary>
        /// <returns>The server node manager.</returns>
        IDiagnosticsNodeManager CreateServerNodeManager();

        /// <summary>
        /// Creates the core node manager.
        /// </summary>
        /// <param name="dynamicNamespaceIndex">The namespace index of the dynamic namespace.</param>
        /// <returns>The core node manager</returns>
        ICoreNodeManager CreateCoreNodeManager(ushort dynamicNamespaceIndex);
    }
}
