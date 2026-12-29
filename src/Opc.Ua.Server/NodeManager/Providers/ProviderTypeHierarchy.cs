// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The type hierarchy with the types of raw providers. The server keeps no <see cref="NodeState"/>
    /// of those, so its type tree does not know them, and the host asks their provider.
    /// </summary>
    internal static class ProviderTypeHierarchy
    {
        /// <summary>
        /// The number of supertypes a lookup follows: a malformed address space can have a circular
        /// type hierarchy.
        /// </summary>
        public const int MaxDepth = 100;

        /// <summary>
        /// Finds the supertype of a type with the routes of the operation.
        /// </summary>
        /// <returns>The supertype, or a null NodeId when there is none.</returns>
        /// <exception cref="ServiceResultException">The provider of the type cannot tell it.</exception>
        public static async ValueTask<NodeId> FindSuperTypeAsync(
            IServerInternal server,
            OperationContext? context,
            NodeId typeId,
            CancellationToken cancellationToken)
        {
            if (server.TypeTree.IsKnown(typeId))
            {
                return server.TypeTree.FindSuperType(typeId);
            }
            (NodeHandle? handle, IAsyncNodeManager? owner) = await server.NodeManager
                .ResolveManagerHandleAsync(context, typeId, cancellationToken)
                .ConfigureAwait(false);
            return handle != null && owner is NodeProviderNodeManager host
                ? await host.FindSuperTypeAsync(handle, cancellationToken).ConfigureAwait(false)
                : NodeId.Null;
        }

        /// <summary>
        /// Whether a type is another one or a subtype of it.
        /// </summary>
        /// <exception cref="ServiceResultException">The provider of a type cannot tell its supertype.</exception>
        public static async ValueTask<bool> IsTypeOfAsync(
            IServerInternal server,
            OperationContext? context,
            NodeId typeId,
            NodeId superTypeId,
            CancellationToken cancellationToken)
        {
            for (int depth = 0; depth < MaxDepth && !typeId.IsNull; depth++)
            {
                if (typeId == superTypeId)
                {
                    return true;
                }
                if (server.TypeTree.IsKnown(typeId))
                {
                    // the type tree also knows all supertypes of a type it knows.
                    return server.TypeTree.IsTypeOf(typeId, superTypeId);
                }
                typeId = await FindSuperTypeAsync(server, context, typeId, cancellationToken).ConfigureAwait(false);
            }
            return false;
        }
    }
}
