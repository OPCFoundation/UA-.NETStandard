// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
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
        /// Whether a raw provider serves the operation, which can have types the type tree does not know.
        /// </summary>
        public static bool HasProviders(IServerInternal server, OperationContext? context)
        {
            if (context?.Execution.RoutingSnapshot is { } snapshot)
            {
                return snapshot.HasProviders;
            }
            // the server has no node managers yet while it creates them.
            if (server.NodeManager is not { AsyncNodeManagers: { } nodeManagers })
            {
                return false;
            }
            foreach (IAsyncNodeManager nodeManager in nodeManagers)
            {
                if (nodeManager is NodeProviderNodeManager)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Adds a type of a raw provider and its supertypes to the type tree, for a type in memory that
        /// derives from it. They leave the type tree with the last type that needs them. A type that no
        /// provider has is left out. The provider can be one that is added or replaced together with the
        /// type, when it comes first.
        /// </summary>
        /// <returns>
        /// Keeps the type in the type tree until it is disposed, which the caller does once the type
        /// that derives from it is registered; null when there is nothing to keep.
        /// </returns>
        /// <exception cref="ServiceResultException">The provider of a type cannot tell its supertype.</exception>
        public static async ValueTask<IDisposable?> AddToTypeTreeAsync(
            IServerInternal server,
            NodeId typeId,
            CancellationToken cancellationToken)
        {
            // from the supertype last found to the type.
            var types = new Stack<(NodeId TypeId, QualifiedName ReferenceTypeName)>();
            IDisposable? borrowed;
            while (!server.TypeTree.TryBorrow(typeId, types, out borrowed))
            {
                if (typeId.IsNull ||
                    types.Count == MaxDepth ||
                    await FindTypeAsync(server, typeId, cancellationToken).ConfigureAwait(false) is not { } type)
                {
                    return null;
                }
                types.Push((typeId, type.ReferenceTypeName));
                typeId = type.SuperTypeId;
            }
            return borrowed;
        }

        /// <summary>
        /// Asks for a type first the providers that are prepared but not published yet, then the published one.
        /// </summary>
        /// <returns>The type, or null when no provider has it.</returns>
        private static async ValueTask<ProviderType?> FindTypeAsync(
            IServerInternal server,
            NodeId typeId,
            CancellationToken cancellationToken)
        {
            if (await FindPreparedTypeAsync(server, typeId, cancellationToken).ConfigureAwait(false) is { } type)
            {
                return type;
            }
            return await FindPublishedTypeAsync(server, null, typeId, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Asks the providers for a type that the change of a candidate prepares together with it.
        /// </summary>
        /// <returns>The type, or null when none of them has it.</returns>
        private static async ValueTask<ProviderType?> FindPreparedTypeAsync(
            IServerInternal server,
            NodeId typeId,
            CancellationToken cancellationToken)
        {
            if (server is not ChangePreparer.StagingServer staging)
            {
                return null;
            }
            string? namespaceUri = server.NamespaceUris.GetString(typeId.NamespaceIndex);
            foreach (NodeProviderNodeManager prepared in staging.PreparedProviders)
            {
                if (prepared.NamespaceUris.Contains(namespaceUri) &&
                    await prepared.FindTypeAsync(typeId, cancellationToken).ConfigureAwait(false) is { } type)
                {
                    return type;
                }
            }
            return null;
        }

        /// <summary>
        /// Finds the supertype of a type with the routes of the operation. A provider that is asked
        /// for it does the work of a lookup, which is charged to the budget of the operation. It is asked
        /// also for a type that the type tree keeps for a type in memory: a provider that has replaced
        /// another one can have another supertype for it.
        /// </summary>
        /// <returns>The supertype, or a null NodeId when there is none.</returns>
        /// <exception cref="ServiceResultException">
        /// The provider of the type cannot tell it, or the request looks up more than it may.
        /// </exception>
        public static async ValueTask<NodeId> FindSuperTypeAsync(
            IServerInternal server,
            OperationContext? context,
            NodeId typeId,
            CancellationToken cancellationToken)
        {
            if (server.TypeTree.IsKnown(typeId) && !server.TypeTree.IsBorrowed(typeId))
            {
                return server.TypeTree.FindSuperType(typeId);
            }
            if (context?.Execution.TranslateBudget?.TryCharge(1) == false)
            {
                throw new ServiceResultException(StatusCodes.BadQueryTooComplex);
            }
            return (await FindPublishedTypeAsync(server, context, typeId, cancellationToken)
                .ConfigureAwait(false))?.SuperTypeId ?? server.TypeTree.FindSuperType(typeId);
        }

        /// <summary>
        /// The type itself, or else its first supertype, from which on the type tree knows all supertypes. A
        /// type of a raw provider is none of these, also when the type tree knows it: a type in memory can
        /// keep it there with the supertype it had at a provider that is replaced since. Its provider tells
        /// the supertype it has now.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="context">The operation whose routes find the types.</param>
        /// <param name="typeId">The type.</param>
        /// <param name="unrouted">
        /// The provider to ask first for its own types, when the server does not route requests to it yet.
        /// </param>
        /// <param name="cancellationToken">Cancels the lookup.</param>
        /// <returns>The type, or a null NodeId when the type tree knows none.</returns>
        /// <exception cref="ServiceResultException">The provider of a type cannot tell its supertype.</exception>
        public static async ValueTask<NodeId> FindKnownTypeAsync(
            IServerInternal server,
            OperationContext? context,
            NodeId typeId,
            NodeProviderNodeManager? unrouted,
            CancellationToken cancellationToken)
        {
            // the first type after the last one of a provider.
            NodeId known = NodeId.Null;
            for (int depth = 0; depth < MaxDepth && !typeId.IsNull; depth++)
            {
                bool isKnown = server.TypeTree.IsKnown(typeId);
                if (isKnown && typeId.NamespaceIndex == 0)
                {
                    // the hierarchy of the standard types is fixed.
                    return known.IsNull ? typeId : known;
                }
                ProviderType? provided = unrouted == null
                    ? null
                    : await unrouted.FindTypeAsync(typeId, cancellationToken).ConfigureAwait(false) ??
                        await FindPreparedTypeAsync(server, typeId, cancellationToken).ConfigureAwait(false);
                provided ??= await FindPublishedTypeAsync(server, context, typeId, cancellationToken)
                    .ConfigureAwait(false);
                if (provided is { } type)
                {
                    known = NodeId.Null;
                    typeId = type.SuperTypeId;
                    continue;
                }
                if (!isKnown)
                {
                    return NodeId.Null;
                }
                if (known.IsNull)
                {
                    known = typeId;
                }
                typeId = server.TypeTree.FindSuperType(typeId);
            }
            return known;
        }

        /// <summary>
        /// A type when a raw provider serves the type for the operation, or else null.
        /// </summary>
        /// <exception cref="ServiceResultException">The provider of the type cannot tell its supertype.</exception>
        private static async ValueTask<ProviderType?> FindPublishedTypeAsync(
            IServerInternal server,
            OperationContext? context,
            NodeId typeId,
            CancellationToken cancellationToken)
        {
            (NodeHandle? handle, IAsyncNodeManager? owner) = await server.NodeManager
                .ResolveManagerHandleAsync(context, typeId, cancellationToken)
                .ConfigureAwait(false);
            return handle != null && owner is NodeProviderNodeManager host
                ? await host.FindTypeAsync(handle, cancellationToken).ConfigureAwait(false)
                : null;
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
                if (server.TypeTree.IsOwnTypeOf(typeId, superTypeId) is { } isTypeOf)
                {
                    return isTypeOf;
                }
                typeId = await FindSuperTypeAsync(server, context, typeId, cancellationToken).ConfigureAwait(false);
            }
            return false;
        }
    }

    /// <summary>
    /// What the type hierarchy needs to know about a type of a raw provider.
    /// </summary>
    /// <param name="SuperTypeId">The supertype, or a null NodeId when it has none.</param>
    /// <param name="ReferenceTypeName">The BrowseName of a ReferenceType, or a null name.</param>
    internal readonly record struct ProviderType(NodeId SuperTypeId, QualifiedName ReferenceTypeName);
}
