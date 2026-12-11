// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server node manager: the single owner of namespace 0 and of the server's
    /// diagnostics namespace. The server features it hosts are typed services reached
    /// through the properties of this interface.
    /// </summary>
    public interface IServerNodeManager : IAsyncNodeManager, INodeIdFactory, IAddressSpaceEditorProvider
    {
        /// <summary>
        /// The Part 5 §6.3.3-§6.3.6 server, session and subscription diagnostics.
        /// </summary>
        IServerDiagnostics Diagnostics { get; }

        /// <summary>
        /// The server capabilities: aggregate functions, modelling rules, conformance units,
        /// history capabilities and the Server object EventNotifier.
        /// </summary>
        IServerCapabilitiesRegistry Capabilities { get; }

        /// <summary>
        /// The OPC UA Part 12 server configuration hosted by this manager, or
        /// <see langword="null"/> when the server has no push configuration.
        /// </summary>
        IServerConfigurationService? ServerConfiguration { get; }

        /// <summary>
        /// The namespace metadata of <c>Server/Namespaces</c>, or <see langword="null"/> when
        /// this manager does not host it.
        /// </summary>
        INamespaceMetadataService? NamespaceMetadata { get; }

        /// <summary>
        /// Finds the specified and checks if it is of the expected type.
        /// </summary>
        /// <typeparam name="T">Type of node state</typeparam>
        /// <returns>Returns null if not found or not of the correct type.</returns>
        T FindPredefinedNode<T>(NodeId nodeId) where T : NodeState;
    }
}
