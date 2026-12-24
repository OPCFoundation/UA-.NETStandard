// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Fetches one dependency frontier in input order without expanding subtypes.
    /// Resolvers without this capability use individual <see cref="IComplexTypeResolver.FindAsync"/> calls.
    /// </summary>
    internal interface IExactTypeResolver
    {
        /// <summary>
        /// Reads the requested nodes directly in the current discovery scope.
        /// </summary>
        /// <param name="nodeIds">Local DataType identifiers to look up without browsing subtypes.</param>
        /// <param name="ct">Cancels the lookup.</param>
        /// <returns>One node per input identifier, in input order, including duplicate positions.</returns>
        ValueTask<ArrayOf<INode>> FindDataTypesAsync(ArrayOf<NodeId> nodeIds, CancellationToken ct);
    }

    /// <summary>
    /// Keeps discovery results available for one load without extending the lifetime of the session cache.
    /// </summary>
    internal interface IComplexTypeLoadScope : IDisposable
    {
        /// <summary>
        /// Gets the current generation of discovery data.
        /// </summary>
        /// <value>A version that changes when previously discovered metadata becomes invalid.</value>
        long Generation { get; }
    }

    /// <summary>
    /// Provides a generation-aware scope for one complex type load.
    /// </summary>
    internal interface IComplexTypeLoadScopeProvider
    {
        /// <summary>
        /// Starts an isolated discovery scope, if the resolver supports one.
        /// </summary>
        /// <returns>A scope the caller must dispose, or <see langword="null"/> for unscoped discovery.</returns>
        IComplexTypeLoadScope? BeginLoad();

        /// <summary>
        /// Reads missing encoding metadata for the structures selected for registration.
        /// </summary>
        /// <param name="types">The structure DataType nodes selected by the loader.</param>
        /// <param name="ct">Cancels the metadata reads.</param>
        /// <returns>A task that completes when the prefetch has finished.</returns>
        ValueTask PrefetchIncompleteEncodingsAsync(List<INode> types, CancellationToken ct);
    }

    /// <summary>
    /// Resolves DataType nodes, encodings and dictionaries used to build complex types.
    /// </summary>
    public interface IComplexTypeResolver
    {
        /// <summary>
        /// Gets the namespace table used for discovery.
        /// </summary>
        /// <value>The mapping between local namespace indexes and namespace URIs.</value>
        NamespaceTable NamespaceUris { get; }

        /// <summary>
        /// Gets the builder used to register discovered types.
        /// </summary>
        /// <value>The builder for this resolver's target type factory.</value>
        IEncodeableFactoryBuilder FactoryBuilder { get; }

        /// <summary>
        /// Gets the data type dictionaries already loaded by this resolver.
        /// </summary>
        /// <value>The loaded dictionaries keyed by their local dictionary node identifiers.</value>
        NodeIdDictionary<DataDictionary> DataTypeSystem { get; }

        /// <summary>
        /// Loads the dictionaries of the selected OPC Binary Schema or XML Schema type system.
        /// </summary>
        /// <param name="dataTypeSystem">The type system node, or the null NodeId for OPC Binary Schema.</param>
        /// <param name="ct">Cancels dictionary discovery and reading.</param>
        /// <returns>The loaded dictionaries keyed by node identifier, empty if none were loaded.</returns>
        Task<IReadOnlyDictionary<NodeId, DataDictionary>> LoadDataTypeSystem(
            NodeId dataTypeSystem = default,
            CancellationToken ct = default);

        /// <summary>
        /// Resolves a dictionary component to its encoding and owning DataType.
        /// </summary>
        /// <param name="nodeId">The dictionary component's DataTypeDescription node identifier.</param>
        /// <param name="ct">Cancels the reference and node lookups.</param>
        /// <returns>
        /// The DataType identifier, encoding identifier and DataType node. The identifiers are null IDs
        /// for an unresolved reference chain, and the node is <see langword="null"/> if unavailable.
        /// </returns>
        /// <remarks>
        /// Follow inverse HasDescription to the encoding, then inverse HasEncoding to the DataType
        /// (OPC UA Part 5, Annex D).
        /// </remarks>
        Task<(
            ExpandedNodeId typeId,
            ExpandedNodeId encodingId,
            DataTypeNode? dataTypeNode
        )> BrowseTypeIdsForDictionaryComponentAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default);

        /// <summary>
        /// Browses encodings for several DataTypes so the resolver can cache the results together.
        /// </summary>
        /// <param name="nodeIds">The DataType identifiers to browse.</param>
        /// <param name="supportedEncodings">The encoding browse names to include.</param>
        /// <param name="ct">Cancels the browse operation.</param>
        /// <returns>The combined list of matching local encoding identifiers, not one entry per DataType.</returns>
        Task<ArrayOf<NodeId>> BrowseForEncodingsAsync(
            ArrayOf<ExpandedNodeId> nodeIds,
            string[] supportedEncodings,
            CancellationToken ct = default);

        /// <summary>
        /// Browses the encodings of one DataType.
        /// </summary>
        /// <param name="nodeId">The DataType identifier to browse.</param>
        /// <param name="supportedEncodings">The encoding browse names to include in the local identifier list.</param>
        /// <param name="ct">Cancels the browse operation.</param>
        /// <returns>
        /// The matching local identifiers and the expanded default binary and XML encoding identifiers.
        /// A missing default encoding is represented by a null identifier.
        /// </returns>
        Task<(
            ArrayOf<NodeId> encodings,
            ExpandedNodeId binaryEncodingId,
            ExpandedNodeId xmlEncodingId
        )> BrowseForEncodingsAsync(
            ExpandedNodeId nodeId,
            string[] supportedEncodings,
            CancellationToken ct = default);

        /// <summary>
        /// Loads DataTypes beneath a starting node in the type hierarchy.
        /// </summary>
        /// <param name="dataType">The identifier of the starting DataType.</param>
        /// <param name="nestedSubTypes">Whether to follow subtypes recursively rather than just one level.</param>
        /// <param name="addRootNode">Whether to include the starting node in the result.</param>
        /// <param name="filterUATypes">Whether to omit subtypes in namespace zero.</param>
        /// <param name="ct">Cancels traversal of the hierarchy.</param>
        /// <returns>The discovered nodes that match the requested depth and namespace filter.</returns>
        Task<ArrayOf<INode>> LoadDataTypesAsync(
            ExpandedNodeId dataType,
            bool nestedSubTypes = false,
            bool addRootNode = false,
            bool filterUATypes = true,
            CancellationToken ct = default);

        /// <summary>
        /// Finds a node in the node set.
        /// </summary>
        /// <param name="nodeId">The node identifier.</param>
        /// <param name="ct">Cancels the lookup.</param>
        /// <returns>The matching node, or <see langword="null"/> if the node does not exist.</returns>
        Task<INode?> FindAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default);

        /// <summary>
        /// Reads the enumeration values or labels exposed as a property of a DataType.
        /// </summary>
        /// <param name="nodeId">The identifier of the enumeration or option set DataType.</param>
        /// <param name="ct">Cancels the property lookup and read.</param>
        /// <returns>
        /// A Variant containing an array of <see cref="ExtensionObject"/> or <see cref="LocalizedText"/>,
        /// or <see cref="Variant.Null"/> if the property is unavailable.
        /// </returns>
        Task<Variant> GetEnumTypeArrayAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default);

        /// <summary>
        /// Returns the immediate supertype for the type.
        /// </summary>
        /// <param name="typeId">The type identifier.</param>
        /// <param name="ct">Cancels the supertype lookup.</param>
        /// <returns>The immediate supertype identifier, or a null NodeId if there is no supertype.</returns>
        Task<NodeId> FindSuperTypeAsync(
            NodeId typeId,
            CancellationToken ct = default);
    }
}
