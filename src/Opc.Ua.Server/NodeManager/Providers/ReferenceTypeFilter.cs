// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The reference types an operation asks for. A type the type tree does not know can belong to a
    /// raw provider, which is asked once per operation. So is the provider of a supertype that the type
    /// tree keeps for a type in memory.
    /// </summary>
    /// <param name="typeTree">The type tree of the server.</param>
    /// <param name="getServer">Gets the server, to find the provider of a type.</param>
    /// <param name="context">The operation.</param>
    /// <param name="referenceTypeId">The type to look for, or a null NodeId for all.</param>
    /// <param name="includeSubtypes">Whether its subtypes match too.</param>
    /// <param name="logger">Gets the lookups that fail.</param>
    internal sealed class ReferenceTypeFilter(
        TypeTable typeTree,
        Func<IServerInternal> getServer,
        OperationContext? context,
        NodeId referenceTypeId,
        bool includeSubtypes,
        ILogger logger)
    {
        /// <summary>
        /// Creates the context for the browser of an in-memory node. A browser cannot wait for a
        /// provider, so with this context it also returns the references for whose type the type tree
        /// cannot tell, and the caller asks a filter about each reference.
        /// </summary>
        /// <returns>
        /// The context, or <c>null</c> when no reference needs a filter: the operation asks for one
        /// type or for all, or no raw provider serves.
        /// </returns>
        public static ServerSystemContext? CreateBrowserContext(
            ServerSystemContext systemContext,
            OperationContext context,
            NodeId referenceTypeId,
            bool includeSubtypes)
        {
            if (!includeSubtypes || referenceTypeId.IsNull ||
                !ProviderTypeHierarchy.HasProviders(systemContext.Server, context))
            {
                return null;
            }
            ServerSystemContext browserContext = systemContext.Copy();
            browserContext.TypeTable = new BrowserTypeTable(
                systemContext.TypeTable, systemContext.Server.TypeTree);
            return browserContext;
        }

        /// <summary>
        /// Whether the operation asks for references of a type.
        /// </summary>
        /// <exception cref="ServiceResultException">The lookups cost more than the request may.</exception>
        public ValueTask<bool> MatchesAsync(NodeId typeId, CancellationToken cancellationToken)
        {
            if (referenceTypeId.IsNull || referenceTypeId == typeId)
            {
                return new ValueTask<bool>(true);
            }
            if (!includeSubtypes)
            {
                return new ValueTask<bool>(false);
            }
            return typeTree.IsOwnTypeOf(typeId, referenceTypeId) is { } isTypeOf
                ? new ValueTask<bool>(isTypeOf)
                : IsSubtypeAsync(typeId, cancellationToken);
        }

        private async ValueTask<bool> IsSubtypeAsync(NodeId typeId, CancellationToken cancellationToken)
        {
            if (m_subtypes.TryGetValue(typeId, out bool isSubtype))
            {
                return isSubtype;
            }
            try
            {
                isSubtype = await ProviderTypeHierarchy
                    .IsTypeOfAsync(getServer(), context, typeId, referenceTypeId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
                when (context?.Execution.TranslateBudget is not { IsExceeded: true })
            {
                // one type that fails does not hide the references of the others.
                cancellationToken.ThrowIfCancellationRequested();
                logger.ReferenceTargetResolutionFailed(exception, typeId);
            }
            m_subtypes[typeId] = isSubtype;
            return isSubtype;
        }

        /// <summary>
        /// The type tree for a browser, which takes a type for a subtype when a provider has to tell.
        /// </summary>
        private sealed class BrowserTypeTable(ITypeTable types, TypeTable typeTree) : ITypeTable
        {
            /// <inheritdoc/>
            public bool IsTypeOf(ExpandedNodeId subTypeId, ExpandedNodeId superTypeId)
            {
                return types.IsTypeOf(subTypeId, superTypeId) || !types.IsKnown(subTypeId);
            }

            /// <inheritdoc/>
            public bool IsTypeOf(NodeId subTypeId, NodeId superTypeId)
            {
                return types.IsTypeOf(subTypeId, superTypeId) ||
                    !types.IsKnown(subTypeId) ||
                    typeTree.IsOwnTypeOf(subTypeId, superTypeId) == null;
            }

            /// <inheritdoc/>
            public bool IsKnown(ExpandedNodeId typeId)
            {
                return types.IsKnown(typeId);
            }

            /// <inheritdoc/>
            public bool IsKnown(NodeId typeId)
            {
                return types.IsKnown(typeId);
            }

            /// <inheritdoc/>
            public NodeId FindSuperType(ExpandedNodeId typeId)
            {
                return types.FindSuperType(typeId);
            }

            /// <inheritdoc/>
            public NodeId FindSuperType(NodeId typeId)
            {
                return types.FindSuperType(typeId);
            }

            /// <inheritdoc/>
            public Task<NodeId> FindSuperTypeAsync(ExpandedNodeId typeId, CancellationToken ct = default)
            {
                return types.FindSuperTypeAsync(typeId, ct);
            }

            /// <inheritdoc/>
            public Task<NodeId> FindSuperTypeAsync(NodeId typeId, CancellationToken ct = default)
            {
                return types.FindSuperTypeAsync(typeId, ct);
            }

            /// <inheritdoc/>
            public ArrayOf<NodeId> FindSubTypes(ExpandedNodeId typeId)
            {
                return types.FindSubTypes(typeId);
            }

            /// <inheritdoc/>
            public QualifiedName FindReferenceTypeName(NodeId referenceTypeId)
            {
                return types.FindReferenceTypeName(referenceTypeId);
            }

            /// <inheritdoc/>
            public NodeId FindReferenceType(QualifiedName browseName)
            {
                return types.FindReferenceType(browseName);
            }

            /// <inheritdoc/>
            public bool IsEncodingOf(ExpandedNodeId encodingId, ExpandedNodeId datatypeId)
            {
                return types.IsEncodingOf(encodingId, datatypeId);
            }

            /// <inheritdoc/>
            public bool IsEncodingFor(NodeId expectedTypeId, ExtensionObject value)
            {
                return types.IsEncodingFor(expectedTypeId, value);
            }

            /// <inheritdoc/>
            public bool IsEncodingFor(NodeId expectedTypeId, Variant value)
            {
                return types.IsEncodingFor(expectedTypeId, value);
            }

            /// <inheritdoc/>
            public NodeId FindDataTypeId(ExpandedNodeId encodingId)
            {
                return types.FindDataTypeId(encodingId);
            }

            /// <inheritdoc/>
            public NodeId FindDataTypeId(NodeId encodingId)
            {
                return types.FindDataTypeId(encodingId);
            }
        }

        private readonly Dictionary<NodeId, bool> m_subtypes = [];
    }
}
