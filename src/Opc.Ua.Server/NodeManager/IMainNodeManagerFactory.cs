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
        /// Creates the configuration node manager. It owns the OPC 10000-12
        /// <c>ServerConfiguration</c>, <c>KeyCredentialConfiguration</c> and
        /// <c>UserManagement</c> subtrees of the OPC UA namespace.
        /// </summary>
        /// <returns>The configuration node manager.</returns>
        IConfigurationNodeManager CreateConfigurationNodeManager();

        /// <summary>
        /// Creates the diagnostics node manager, which hosts the rest of the OPC UA
        /// namespace and the diagnostics namespace.
        /// </summary>
        /// <returns>
        /// The diagnostics node manager, or <see langword="null"/> when the manager
        /// returned by <see cref="CreateConfigurationNodeManager"/> also serves as the
        /// diagnostics node manager.
        /// </returns>
        IDiagnosticsNodeManager? CreateDiagnosticsNodeManager();

        /// <summary>
        /// Creates the core node manager.
        /// </summary>
        /// <param name="dynamicNamespaceIndex">The namespace index of the dynamic namespace.</param>
        /// <returns>The core node manager</returns>
        ICoreNodeManager CreateCoreNodeManager(ushort dynamicNamespaceIndex);
    }
}
