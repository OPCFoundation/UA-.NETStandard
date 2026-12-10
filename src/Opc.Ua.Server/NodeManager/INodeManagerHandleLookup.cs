// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A custom node handle lookup that service dispatch consults before the namespace routing
    /// table, for example to route nodes to a proxy node manager that no namespace registers.
    /// </summary>
    /// <remarks>
    /// Install a lookup explicitly with <see cref="MasterNodeManager.SetHandleLookup"/>. Service
    /// dispatch does not detect overrides by type. A lookup that does not handle a node falls back
    /// to <see cref="MasterNodeManager.ResolveManagerHandleAsync"/>, which resolves through the
    /// routing image and readiness of the operation context it receives.
    /// <para>
    /// A result whose owner is a NodeManager in the operation's routing image is subject to the same
    /// readiness admission as a routed result. A result whose owner the routing table does not know
    /// (an external proxy) is returned as is.
    /// </para>
    /// </remarks>
    public interface INodeManagerHandleLookup
    {
        /// <summary>
        /// Resolves a node's handle and owning node manager for an operation.
        /// </summary>
        /// <param name="context">The operation selecting routes, or <c>null</c> for live routing.</param>
        /// <param name="nodeId">The node to resolve.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The handle and owning manager, or <c>(null, null)</c> when the node is unknown.</returns>
        ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)> GetManagerHandleAsync(
            OperationContext? context,
            NodeId nodeId,
            CancellationToken cancellationToken = default);
    }
}
