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
        IComplexTypeLoadScope? BeginLoad();

        /// <summary>
        /// Reads missing encoding metadata for the structures selected for registration.
        /// </summary>
        ValueTask PrefetchIncompleteEncodingsAsync(List<INode> types, CancellationToken ct);
    }

    /// <summary>
    /// Interface for the complex type builder.
    /// </summary>
    public interface IComplexTypeResolver
    {
        /// <summary>
        /// Gets the table of namespace uris known to the server.
        /// </summary>
        NamespaceTable NamespaceUris { get; }

        /// <summary>
        /// Gets the factory used to create encodeable objects that the server
        /// understands.
        /// </summary>
        IEncodeableFactoryBuilder FactoryBuilder { get; }

        /// <summary>
        /// The loaded data type dictionaries
        /// </summary>
        NodeIdDictionary<DataDictionary> DataTypeSystem { get; }

        /// <summary>
        /// Loads all dictionaries of the OPC binary or Xml schema type system.
        /// </summary>
        /// <param name="dataTypeSystem">The type system. Defaults to OPC Binary
        /// schema.</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        Task<IReadOnlyDictionary<NodeId, DataDictionary>> LoadDataTypeSystem(
            NodeId dataTypeSystem = default,
            CancellationToken ct = default);

        /// <summary>
        /// Browse for the type and encoding id for a dictionary component.
        /// </summary>
        /// <remarks>
        /// According to Part 5 Annex D, servers shall provide the bi-directional
        /// references between data types, data type encodings, data type description
        /// and data type dictionary.
        /// To find the typeId and encodingId for a dictionary type definition:
        /// i) inverse browse the description to get the encodingid
        /// ii) from the description inverse browse for encoding
        /// to get the subtype typeid
        /// iii) load the DataType node
        /// </remarks>
        /// <returns>type id, encoding id and data type node if successful,
        /// null otherwise</returns>
        Task<(
            ExpandedNodeId typeId,
            ExpandedNodeId encodingId,
            DataTypeNode? dataTypeNode
        )> BrowseTypeIdsForDictionaryComponentAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default);

        /// <summary>
        /// Browse for the encodings of a datatype list.
        /// </summary>
        /// <remarks>
        /// Is called to allow for caching of encoding information on the client.
        /// </remarks>
        Task<ArrayOf<NodeId>> BrowseForEncodingsAsync(
            ArrayOf<ExpandedNodeId> nodeIds,
            string[] supportedEncodings,
            CancellationToken ct = default);

        /// <summary>
        /// Browse for the encodings of a type.
        /// </summary>
        /// <remarks>
        /// Browse for binary encoding of a structure datatype.
        /// </remarks>
        Task<(
            ArrayOf<NodeId> encodings,
            ExpandedNodeId binaryEncodingId,
            ExpandedNodeId xmlEncodingId
        )> BrowseForEncodingsAsync(
            ExpandedNodeId nodeId,
            string[] supportedEncodings,
            CancellationToken ct = default);

        /// <summary>
        /// Load all subTypes and optionally nested subtypes of a type definition.
        /// Filter for all subtypes or only subtypes outside the default namespace.
        /// </summary>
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
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>Returns null if the node does not exist.</returns>
        Task<INode?> FindAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default);

        /// <summary>
        /// Reads the enum type array of a enum type definition node.
        /// </summary>
        /// <remarks>
        /// The enum array is stored as the Value in the property
        /// reference of the enum type NodeId
        /// </remarks>
        /// <param name="nodeId">The enum type nodeId which has an enum array in
        /// the property.</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>
        /// The value of the nodeId, which can be an array of
        /// <see cref="ExtensionObject"/> or of <see cref="LocalizedText"/>.
        /// <c>null</c> if the enum type array does not exist.
        /// </returns>
        Task<Variant> GetEnumTypeArrayAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default);

        /// <summary>
        /// Returns the immediate supertype for the type.
        /// </summary>
        /// <param name="typeId">The type identifier.</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>The immediate supertype identifier for
        /// <paramref name="typeId"/></returns>
        Task<NodeId> FindSuperTypeAsync(
            NodeId typeId,
            CancellationToken ct = default);
    }
}
