// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Historian
{
    /// <summary>
    /// The historians of a server. A node manager can bring its own historian; the historian
    /// registry of the server serves the nodes of the others.
    /// </summary>
    internal static class ServerHistorians
    {
        /// <summary>
        /// Returns the historian of a node, selected as the History services select it: the one
        /// of the node manager that owns the node, or else the one of the registry.
        /// </summary>
        public static async ValueTask<IHistorianProvider?> ResolveAsync(
            IServerInternal server,
            OperationContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            if (server.NodeManager is { } nodeManager)
            {
                (NodeHandle? handle, IAsyncNodeManager? owner, NodeState? node) = await nodeManager
                    .ResolveNodeAsync(context, nodeId, cancellationToken)
                    .ConfigureAwait(false);
                if (owner is AsyncCustomNodeManager manager)
                {
                    IHistorianProvider? provider = (node ?? handle?.Node) is { } state
                        ? manager.ResolveHistorianProvider(state)
                        : manager.DefinedHistorian;
                    if (provider != null)
                    {
                        return provider;
                    }
                }
            }
            return (server as IHistorianRegistryProvider)?.HistorianRegistry.Resolve(nodeId);
        }

        /// <summary>
        /// Returns the historians of the registry and of the definitions of the node managers, each
        /// one once. Historians that are equal are still different ones, as in the registry.
        /// </summary>
        public static ArrayOf<IHistorianProvider> GetAll(IServerInternal server)
        {
            var providers = new List<IHistorianProvider>();
            if (server is IHistorianRegistryProvider registry)
            {
                foreach (IHistorianProvider provider in registry.HistorianRegistry.Providers)
                {
                    providers.Add(provider);
                }
            }
            if (server.NodeManager?.AsyncNodeManagers is { } nodeManagers)
            {
                foreach (IAsyncNodeManager owner in nodeManagers)
                {
                    if (owner is AsyncCustomNodeManager { DefinedHistorian: { } provider } &&
                        !providers.Exists(known => ReferenceEquals(known, provider)))
                    {
                        providers.Add(provider);
                    }
                }
            }
            return providers.ToArrayOf();
        }
    }
}
