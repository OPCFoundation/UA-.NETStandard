// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;

namespace Opc.Ua.Client.ComplexTypes
{
    /// <summary>
    /// Implements the complex type resolver for a Session using a cache.
    /// </summary>
    public class NodeCacheResolver :
        IComplexTypeResolver,
        IComplexTypeLoadScopeProvider,
        IExactTypeResolver,
        IDisposable
    {
        /// <summary>
        /// Initializes the type resolver with a session to load the custom type information.
        /// </summary>
        public NodeCacheResolver(ISession session, ITelemetryContext telemetry)
            : this(session, new NodeCache(
                new NodeCacheContext(session),
                telemetry), telemetry)
        {
            m_ownsNodeCache = true;
        }

        /// <summary>
        /// Initializes the type resolver with a session and lru cache to load the
        /// custom type information with the specified expiry.
        /// </summary>
        public NodeCacheResolver(
            ISession session,
            TimeSpan cacheExpiry,
            ITelemetryContext telemetry)
            : this(session, new NodeCache(
                new NodeCacheContext(session),
                telemetry,
                cacheExpiry), telemetry)
        {
            m_ownsNodeCache = true;
        }

        /// <summary>
        /// Initializes the type resolver with a lru node cache.
        /// </summary>
        public NodeCacheResolver(
            ISession session,
            TimeSpan cacheExpiry,
            int capacity,
            ITelemetryContext telemetry)
            : this(session, new NodeCache(
                new NodeCacheContext(session),
                telemetry,
                cacheExpiry,
                capacity), telemetry)
        {
            m_ownsNodeCache = true;
        }

        /// <summary>
        /// Initializes the type resolver with a session and node cache to load the
        /// custom type information with the specified expiry and cache size.
        /// </summary>
        public NodeCacheResolver(
            ISession session,
            INodeCache nodeCache,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider = null)
            : this(session, nodeCache, telemetry, session.Factory.Builder)
        {
            m_timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <summary>
        /// Uses a caller-owned cache and stages registrations on a private factory, not the session.
        /// </summary>
        internal NodeCacheResolver(
            ISession session,
            INodeCache nodeCache,
            ITelemetryContext telemetry,
            IEncodeableFactoryBuilder factoryBuilder)
        {
            m_timeProvider = TimeProvider.System;
            m_session = session;
            m_nodeCache = nodeCache;
            m_logger = telemetry.CreateLogger<NodeCacheResolver>();
            FactoryBuilder = factoryBuilder ?? throw new ArgumentNullException(nameof(factoryBuilder));
        }

        /// <inheritdoc/>
        public NamespaceTable NamespaceUris => m_session.NamespaceUris;

        /// <inheritdoc/>
        public IEncodeableFactoryBuilder FactoryBuilder { get; }

        /// <inheritdoc/>
        public NodeIdDictionary<DataDictionary> DataTypeSystem { get; } = [];

        /// <summary>
        /// Limits the private on-demand resolver's legacy metadata. Manual and full loads remain unrestricted.
        /// </summary>
        internal int? MaxDictionaryTypes { get; init; }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes the node cache this resolver created for itself. A cache
        /// supplied by the caller is left alone - it is theirs to dispose.
        /// Without this the cache (and the Meter it registers) roots up to its
        /// capacity in nodes for the lifetime of the process.
        /// </summary>
        /// <param name="disposing">True when called from <see cref="Dispose()"/>.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing && m_ownsNodeCache && m_nodeCache is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        /// <inheritdoc/>
        IComplexTypeLoadScope? IComplexTypeLoadScopeProvider.BeginLoad()
        {
            return (m_nodeCache as NodeCache)?.BeginDiscovery() as IComplexTypeLoadScope;
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyDictionary<NodeId, DataDictionary>> LoadDataTypeSystem(
            NodeId dataTypeSystem = default,
            CancellationToken ct = default)
        {
            if (dataTypeSystem.IsNull)
            {
                dataTypeSystem = ObjectIds.OPCBinarySchema_TypeSystem;
            }
            else if (!Utils.IsEqual(dataTypeSystem, ObjectIds.OPCBinarySchema_TypeSystem) &&
                !Utils.IsEqual(dataTypeSystem, ObjectIds.XmlSchema_TypeSystem))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNodeIdInvalid,
                    $"{nameof(dataTypeSystem)} does not refer to a valid data dictionary.");
            }

            // find the dictionary for the description.
#pragma warning disable IDE0008 // Use explicit type
            var references = ArrayOf<INode>.Empty;
            try
            {
                references = await FindReferencesAsync(
                    dataTypeSystem,
                    ReferenceTypeIds.HasComponent,
                    false,
                    ct)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException sre)
                when (sre.StatusCode == StatusCodes.BadNodeIdUnknown)
            {
                // A server without the type system node at all is the same
                // case as one exposing it empty: no dictionaries to load.
            }
#pragma warning restore IDE0008 // Use explicit type

            if (references.Count == 0)
            {
                // Allow empty data type systems on newer servers that do not support dictionaries.
                m_logger.TypeSystemServerDoesNotContain();
                return DataTypeSystem;
            }

            // batch read all encodings and namespaces
            ArrayOf<ExpandedNodeId> referenceNodeIds = references.ConvertAll(r => r.NodeId);

            // Warm the cache for every dictionary with one batched browse,
            // then resolve each dictionary's NamespaceUri property on its own.
            // The batched call returns one flat list across all dictionaries,
            // so pairing it positionally with the input list mismatches as
            // soon as a dictionary exposes no - or more than one - property.
            await FindReferencesAsync(
                    referenceNodeIds,
                    ReferenceTypeIds.HasProperty,
                    false,
                    ct)
                .ConfigureAwait(false);

            var namespaceNodeList = new List<INode>(referenceNodeIds.Count);
            var namespaceOwners = new List<NodeId>(referenceNodeIds.Count);
            foreach (ExpandedNodeId dictionaryNodeId in referenceNodeIds.ToList())
            {
                ArrayOf<INode> properties;
                try
                {
                    properties = await FindReferencesAsync(
                        dictionaryNodeId,
                        ReferenceTypeIds.HasProperty,
                        false,
                        ct)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException exception) when (CanSkipDictionary(exception))
                {
                    ct.ThrowIfCancellationRequested();
                    m_logger.DictionaryLoadErrorDictionaryDitionaryIdErrorMessage(
                        dictionaryNodeId, exception.Message);
                    references = references.Filter(reference => reference.NodeId != dictionaryNodeId);
                    continue;
                }
                foreach (INode property in properties.ToList())
                {
                    if (property.BrowseName == BrowseNames.NamespaceUri)
                    {
                        namespaceNodeList.Add(property);
                        namespaceOwners.Add(
                            ExpandedNodeId.ToNodeId(dictionaryNodeId, NamespaceUris));
                        break;
                    }
                }
            }
            var namespaceNodes = namespaceNodeList.ToArrayOf();

            // read all schema definitions
            ArrayOf<NodeId> referenceExpandedNodeIds = references
                .ConvertAll(r => ExpandedNodeId.ToNodeId(r.NodeId, NamespaceUris))
                .Filter(n => n.NamespaceIndex != 0);

            IDictionary<NodeId, byte[]> schemas = MaxDictionaryTypes is int budget
                ? await ReadBoundedDictionariesAsync(referenceExpandedNodeIds, budget, ct).ConfigureAwait(false)
                : await ReadDictionariesAsync(referenceExpandedNodeIds, ct).ConfigureAwait(false);

            // read namespace property values
            var namespaces = new Dictionary<NodeId, string>();

            ArrayOf<DataValue> nameSpaceValues = await GetValuesAsync(
                namespaceNodes.ConvertAll(n => n.NodeId),
                ct)
                .ConfigureAwait(false);

            // build the namespace dictionary
            for (int ii = 0; ii < nameSpaceValues.Count; ii++)
            {
                if (StatusCode.IsNotBad(nameSpaceValues[ii].StatusCode))
                {
                    // servers may optimize space by not returning a dictionary
                    if (!nameSpaceValues[ii].WrappedValue.IsNull)
                    {
                        if (nameSpaceValues[ii].WrappedValue.TryGetValue(out string ns))
                        {
                            namespaces[namespaceOwners[ii]] = ns;
                            continue;
                        }
                        nameSpaceValues = nameSpaceValues.ReplaceItem(
                            nameSpaceValues[ii].WithStatus(StatusCodes.BadEncodingError),
                            ii);
                    }
                }
                m_logger.FailedLoadNamespaceNamespaceNodeIdStatusCode(
                    namespaceNodes[ii].NodeId,
                    nameSpaceValues[ii].StatusCode);
            }

            // build the namespace/schema import dictionary
            var imports = new Dictionary<string, byte[]>();
            foreach (INode r in references)
            {
                var nodeId = ExpandedNodeId.ToNodeId(r.NodeId, NamespaceUris);
                if (schemas.TryGetValue(nodeId, out byte[]? schema) &&
                    namespaces.TryGetValue(nodeId, out string? ns))
                {
                    imports[ns] = schema;
                }
            }

            // read all type dictionaries in the type system
            foreach (INode r in references.ToList())
            {
                ct.ThrowIfCancellationRequested();
                var dictionaryId = ExpandedNodeId.ToNodeId(r.NodeId, NamespaceUris);
                if (dictionaryId.NamespaceIndex == 0 || DataTypeSystem.ContainsKey(dictionaryId))
                {
                    continue;
                }
                if (!schemas.TryGetValue(dictionaryId, out byte[]? schema) && MaxDictionaryTypes.HasValue)
                {
                    // Failed the bounded scan. Retrying here would bypass the declaration budget.
                    continue;
                }
                try
                {
                    var dictionaryToLoad = new DataDictionary();
                    await LoadDictionaryAsync(
                        dictionaryToLoad,
                        dictionaryId,
                        dictionaryId.ToString(),
                        schema,
                        schema == null ? null : imports,
                        ct).ConfigureAwait(false);
                    DataTypeSystem[dictionaryId] = dictionaryToLoad;
                }
                catch (Exception ex) when (CanSkipDictionary(ex))
                {
                    ct.ThrowIfCancellationRequested();
                    m_logger.DictionaryLoadErrorDictionaryDitionaryIdErrorMessage(r.NodeId, ex.Message);
                }
            }
            return DataTypeSystem;
        }

        /// <inheritdoc/>
        public async Task<ArrayOf<NodeId>> BrowseForEncodingsAsync(
            ArrayOf<ExpandedNodeId> nodeIds,
            string[] supportedEncodings,
            CancellationToken ct = default)
        {
            // cache type encodings
            ArrayOf<INode> encodings = await FindReferencesAsync(
                nodeIds,
                ReferenceTypeIds.HasEncoding,
                false,
                ct)
                .ConfigureAwait(false);

            // A failed target read can leave a nameless placeholder or a null entry.
            encodings = encodings.Filter(r => r is { BrowseName.Name.Length: > 0 });

            // cache dictionary descriptions
            await FindReferencesAsync(
                encodings.ConvertAll(r => r.NodeId),
                ReferenceTypeIds.HasDescription,
                false,
                ct)
                .ConfigureAwait(false);

            return encodings
                .Filter(r => supportedEncodings.Contains(r.BrowseName.Name))
                .ConvertAll(r => ExpandedNodeId.ToNodeId(r.NodeId, NamespaceUris));
        }

        /// <inheritdoc/>
        public async Task<(
            ArrayOf<NodeId> encodings,
            ExpandedNodeId binaryEncodingId,
            ExpandedNodeId xmlEncodingId
        )> BrowseForEncodingsAsync(
            ExpandedNodeId nodeId,
            string[] supportedEncodings,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var ids = new List<NodeId>();
            ExpandedNodeId binary = default;
            ExpandedNodeId xml = default;
            int encodingCount = 0;

            // A complete HasEncoding description saves a Read and Browse of the encoding object.
            if (m_nodeCache is NodeCache cache &&
                cache.TryGetDiscoveredReferences(
                    ExpandedNodeId.ToNodeId(nodeId, NamespaceUris),
                    out ArrayOf<ReferenceDescription> discovered) &&
                !NeedsEncodingRead(cache, discovered))
            {
                foreach (ReferenceDescription reference in discovered)
                {
                    if (IsEncoding(reference))
                    {
                        AddEncoding(reference.NodeId, reference.BrowseName.Name!);
                    }
                }
            }
            else
            {
                ArrayOf<INode> references = await FindReferencesAsync(
                    nodeId, ReferenceTypeIds.HasEncoding, false, ct).ConfigureAwait(false);
                foreach (INode reference in references)
                {
                    if (reference is { BrowseName.Name.Length: > 0 })
                    {
                        AddEncoding(reference.NodeId, reference.BrowseName.Name);
                    }
                    else if (reference is not null)
                    {
                        m_logger.UnresolvedEncodingTarget(nodeId, reference.NodeId);
                    }
                }
            }
            return (ids.ToArrayOf(), NormalizeExpandedNodeId(binary), NormalizeExpandedNodeId(xml));

            void AddEncoding(ExpandedNodeId id, string name)
            {
                if (MaxDictionaryTypes.HasValue && ++encodingCount > kMaxEncodingsPerType)
                {
                    throw DictionaryLimitExceeded();
                }
                if (binary.IsNull && name == BrowseNames.DefaultBinary)
                {
                    binary = id;
                }
                if (xml.IsNull && name == BrowseNames.DefaultXml)
                {
                    xml = id;
                }
                if (supportedEncodings.Contains(name))
                {
                    ids.Add(ExpandedNodeId.ToNodeId(id, NamespaceUris));
                }
            }
        }

        /// <inheritdoc/>
        public async Task<(
            ExpandedNodeId typeId,
            ExpandedNodeId encodingId,
            DataTypeNode? dataTypeNode
        )> BrowseTypeIdsForDictionaryComponentAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default)
        {
            ExpandedNodeId encodingId = await FindDictionaryOwnerAsync(
                nodeId, ReferenceTypeIds.HasDescription, ct).ConfigureAwait(false);
            if (!encodingId.IsNull)
            {
                ExpandedNodeId typeId = await FindDictionaryOwnerAsync(
                    encodingId, ReferenceTypeIds.HasEncoding, ct).ConfigureAwait(false);
                if (!typeId.IsNull)
                {
                    var node = await GetNodeAsync(typeId, ct).ConfigureAwait(false) as DataTypeNode;
                    return (NormalizeExpandedNodeId(typeId), NormalizeExpandedNodeId(encodingId), node);
                }
            }
            return (default, default, null);
        }

        /// <inheritdoc/>
        public async Task<ArrayOf<INode>> LoadDataTypesAsync(
            ExpandedNodeId dataType,
            bool nestedSubTypes = false,
            bool addRootNode = false,
            bool filterUATypes = true,
            CancellationToken ct = default)
        {
            var result = new List<INode>();
            var nodesToBrowse = new List<ExpandedNodeId> { dataType };
            long startTimestamp = m_timeProvider.GetTimestamp();
            if (addRootNode)
            {
                INode? rootNode = await GetNodeAsync(dataType, ct).ConfigureAwait(false);
                if (rootNode is not DataTypeNode)
                {
                    throw new ServiceResultException("Root Node is not a DataType node.");
                }
                result.Add(rootNode);
            }

            var visited = new HashSet<ExpandedNodeId>();
            if (dataType != ExpandedNodeId.Null)
            {
                visited.Add(dataType);
            }

            while (nodesToBrowse.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
#pragma warning disable IDE0008 // Use explicit type
                var response = await FindReferencesAsync(
                    nodesToBrowse,
                    ReferenceTypeIds.HasSubtype,
                    false,
                    ct)
                    .ConfigureAwait(false);
#pragma warning restore IDE0008 // Use explicit type

                var nextNodesToBrowse = new List<ExpandedNodeId>();
                foreach (INode reference in response.ToList())
                {
                    if (!visited.Add(reference.NodeId))
                    {
                        continue;
                    }
                    if (MaxDictionaryTypes is int limit &&
                        reference.NodeId.NamespaceIndex != 0 &&
                        result.Count >= limit)
                    {
                        throw DictionaryLimitExceeded();
                    }
                    if (nestedSubTypes)
                    {
                        nextNodesToBrowse.Add(reference.NodeId);
                    }
                    if (filterUATypes)
                    {
                        // filter out default namespace
                        if (reference.NodeId.NamespaceIndex != 0)
                        {
                            result.Add(reference);
                        }
                    }
                    else
                    {
                        result.Add(reference);
                    }
                }
                nodesToBrowse = nextNodesToBrowse;
            }
            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.LoadDataTypesReturnsCountNodesDurationMs(
                    result.Count,
                    (long)m_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds);
            }
            return result;
        }

        /// <inheritdoc/>
        public async Task<Variant> GetEnumTypeArrayAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default)
        {
            // find the property reference for the enum type
#pragma warning disable IDE0008 // Use explicit type
            var references = await FindReferencesAsync(
                nodeId,
                ReferenceTypeIds.HasProperty,
                false,
                ct)
                .ConfigureAwait(false);
#pragma warning restore IDE0008 // Use explicit type

            foreach (string wellKnownName in s_enumDefinitionPropertyNames)
            {
                foreach (INode property in references.ToList())
                {
                    if (property.BrowseName.Name == wellKnownName)
                    {
                        DataValue value = await GetValueAsync(property.NodeId, ct)
                            .ConfigureAwait(false);
                        return value.IsNull ? default : value.WrappedValue;
                    }
                }
            }
            return default;
        }

        /// <inheritdoc/>
        public Task<NodeId> FindSuperTypeAsync(NodeId typeId, CancellationToken ct = default)
        {
            return GetSuperTypeAsync(typeId, ct).AsTask();
        }

        /// <inheritdoc/>
        public async Task<INode?> FindAsync(ExpandedNodeId nodeId, CancellationToken ct = default)
        {
            return await GetNodeAsync(nodeId, ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        ValueTask<ArrayOf<INode>> IExactTypeResolver.FindDataTypesAsync(ArrayOf<NodeId> nodeIds, CancellationToken ct)
        {
            return m_nodeCache.GetNodesAsync(nodeIds, ct);
        }

        /// <summary>
        /// Resolves each encoding to its unique local DataType, preserving duplicate inputs and their order.
        /// </summary>
        internal Task<ArrayOf<ExpandedNodeId>> ResolveEncodingIdsAsync(
            ArrayOf<ExpandedNodeId> encodingIds,
            CancellationToken ct)
        {
            return ResolveEncodingIdsAsync(encodingIds, allowDataTypeIds: false, ct);
        }

        /// <summary>
        /// XML can carry the DataType itself. In that case a missing inverse reference returns a null
        /// slot for the caller to verify as a DataType. A browse failure is never a missing reference.
        /// </summary>
        internal async Task<ArrayOf<ExpandedNodeId>> ResolveEncodingIdsAsync(
            ArrayOf<ExpandedNodeId> encodingIds,
            bool allowDataTypeIds,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (encodingIds.Count == 0)
            {
                return [];
            }

            var sources = new List<NodeId>();
            var positions = new Dictionary<NodeId, int>();
            var indices = new int[encodingIds.Count];
            for (int i = 0; i < encodingIds.Count; i++)
            {
                NodeId id = ComplexTypeSystem.GetLocalTypeId(encodingIds[i], NamespaceUris);
                if (!positions.TryGetValue(id, out int index))
                {
                    index = sources.Count;
                    positions.Add(id, index);
                    sources.Add(id);
                }
                indices[i] = index;
            }

            // INodeCache.GetReferencesAsync flattens the results, losing missing or ambiguous owners.
            var browser = new Browser(m_session, new BrowserOptions
            {
                BrowseDirection = BrowseDirection.Inverse,
                ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                IncludeSubtypes = false,
                NodeClassMask = (int)NodeClass.DataType
            });
            ResultSet<ArrayOf<ReferenceDescription>> results =
                await browser.BrowseAsync(sources.ToArrayOf(), ct).ConfigureAwait(false);
            var owners = new ExpandedNodeId[sources.Count];
            for (int i = 0; i < sources.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!ServiceResult.IsGood(results.Errors[i]))
                {
                    throw new ServiceResultException(results.Errors[i]);
                }
                NodeId owner = default;
                foreach (ReferenceDescription reference in results.Results[i])
                {
                    if (reference is not { IsForward: false, NodeClass: NodeClass.DataType } ||
                        reference.ReferenceTypeId != ReferenceTypeIds.HasEncoding)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadTypeMismatch, $"Invalid encoding owner for {sources[i]}.");
                    }
                    NodeId id = ComplexTypeSystem.GetLocalTypeId(reference.NodeId, NamespaceUris);
                    if (!owner.IsNull && id != owner)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadTypeMismatch, $"Multiple encoding owners for {sources[i]}.");
                    }
                    owner = id;
                }
                if (owner.IsNull && !allowDataTypeIds)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNodeIdUnknown, $"Missing encoding owner for {sources[i]}.");
                }
                owners[i] = NodeId.ToExpandedNodeId(owner, NamespaceUris);
            }
            return Array.ConvertAll(indices, index => owners[index]);
        }

        /// <summary>
        /// Helper to load a DataDictionary by its NodeId.
        /// </summary>
        internal async Task<DataDictionary> LoadDictionaryAsync(
            NodeId dictionaryId,
            string name,
            CancellationToken ct = default)
        {
            var dictionaryToLoad = new DataDictionary();
            await LoadDictionaryAsync(
                dictionaryToLoad,
                dictionaryId,
                name,
                ct: ct).ConfigureAwait(false);
            return dictionaryToLoad;
        }

        /// <summary>
        /// Reads the contents of a data dictionary directly from the server.
        /// </summary>
        internal async Task<byte[]> ReadDictionaryAsync(
            NodeId dictionaryId,
            CancellationToken ct = default)
        {
            ArrayOf<ReadValueId> itemsToRead =
            [
                new ReadValueId
                {
                    NodeId = dictionaryId,
                    AttributeId = Attributes.Value,
                    IndexRange = null,
                    DataEncoding = default
                }
            ];
            // read value.
            try
            {
                ReadResponse readResult = await m_session
                    .ReadAsync(null, 0, TimestampsToReturn.Neither, itemsToRead, ct)
                    .ConfigureAwait(false);

                ResponseHeader responseHeader = readResult.ResponseHeader;
                ArrayOf<DataValue> values = readResult.Results;
                ArrayOf<DiagnosticInfo> diagnosticInfos = readResult.DiagnosticInfos;

                ClientBase.ValidateResponse(values, itemsToRead);
                ClientBase.ValidateDiagnosticInfos(diagnosticInfos, itemsToRead);

                // check for error.
                if (StatusCode.IsBad(values[0].StatusCode))
                {
                    ServiceResult result = ClientBase.GetResult(
                        values[0].StatusCode,
                        0,
                        diagnosticInfos,
                        responseHeader);
                    throw new ServiceResultException(result);
                }

                // return as a byte array.
                return values[0].WrappedValue.GetByteString().ToArray();
            }
            catch (ServiceResultException ex) when
                (ex.StatusCode == StatusCodes.BadEncodingLimitsExceeded)
            {
                // Fall back to reading the byte string in chunks.
                try
                {
                    ByteString result = await m_session.ReadByteStringInChunksAsync(dictionaryId, ct)
                        .ConfigureAwait(false);
                    return result.ToArray();
                }
                catch (Exception error) when (CanSkipDictionary(error))
                {
                    ct.ThrowIfCancellationRequested();
                    ExceptionDispatchInfo.Capture(ex).Throw();
                    throw;
                }
            }
        }

        /// <summary>
        /// Reads the contents of multiple data dictionaries directly from the server.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal async Task<IDictionary<NodeId, byte[]>> ReadDictionariesAsync(
            ArrayOf<NodeId> dictionaryIds,
            CancellationToken ct)
        {
            var result = new Dictionary<NodeId, byte[]>();
            if (dictionaryIds.IsEmpty)
            {
                return result;
            }

            try
            {
                // create item to read.
                ArrayOf<ReadValueId> itemsToRead = dictionaryIds
                    .ConvertAll(nodeId => new ReadValueId
                    {
                        NodeId = nodeId,
                        AttributeId = Attributes.Value,
                        IndexRange = null,
                        DataEncoding = default
                    });

                // read values.
                ReadResponse readResponse = await m_session
                    .ReadAsync(null, 0, TimestampsToReturn.Neither, itemsToRead, ct)
                    .ConfigureAwait(false);

                ArrayOf<DataValue> values = readResponse.Results;
                ArrayOf<DiagnosticInfo> diagnosticInfos = readResponse.DiagnosticInfos;
                ResponseHeader response = readResponse.ResponseHeader;
                ClientBase.ValidateResponse(values, itemsToRead);
                ClientBase.ValidateDiagnosticInfos(diagnosticInfos, itemsToRead);

                int ii = 0;
                foreach (NodeId nodeId in dictionaryIds.ToList())
                {
                    // check for error.
                    if (StatusCode.IsBad(values[ii].StatusCode))
                    {
                        if (values[ii].StatusCode == StatusCodes.BadEncodingLimitsExceeded)
                        {
                            // Fall back to reading the byte string in chunks.
                            ByteString chunkedReadResult =
                                await m_session.ReadByteStringInChunksAsync(nodeId, ct)
                                    .ConfigureAwait(false);
                            result[nodeId] = chunkedReadResult.ToArray();
                        }
                        else
                        {
                            m_logger.DictionaryLoadErrorDictionaryDitionaryIdErrorMessage(
                                NodeId.ToExpandedNodeId(nodeId, NamespaceUris),
                                values[ii].StatusCode.ToString());
                        }
                    }
                    else
                    {
                        // return as a byte array.
                        result[nodeId] = values[ii].WrappedValue.GetByteString().ToArray();
                    }
                    ii++;
                }
                return result;
            }
            catch (Exception ex) when (CanSkipDictionary(ex))
            {
                foreach (NodeId nodeId in dictionaryIds.ToList())
                {
                    try
                    {
                        result[nodeId] = await ReadDictionaryAsync(nodeId, ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception readEx) when (CanSkipDictionary(readEx))
                    {
                        m_logger.DictionaryLoadErrorDictionaryDitionaryIdErrorMessage(
                            NodeId.ToExpandedNodeId(nodeId, NamespaceUris),
                            readEx.Message);
                    }
                }
                return result;
            }
        }

        private static ServiceResultException DictionaryLimitExceeded()
        {
            return new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                "The legacy data type dictionaries exceed the type discovery limit.");
        }

        /// <summary>
        /// Full discovery is best effort. Lazy discovery can skip invalid dictionary data,
        /// but must propagate session failures, cancellation and exhausted limits.
        /// </summary>
        private bool CanSkipDictionary(Exception error)
        {
            if (error is OperationCanceledException or UnstableTypeDiscoveryException or OutOfMemoryException)
            {
                return false;
            }
            if (!MaxDictionaryTypes.HasValue)
            {
                return true;
            }

            if (error is not ServiceResultException serviceError)
            {
                return error is XmlException or InvalidDataException or FormatException or
                    ArgumentException or InvalidOperationException;
            }
            uint code = serviceError.StatusCode.CodeBits;
            return code == StatusCodes.BadUserAccessDenied ||
                code == StatusCodes.BadNotReadable ||
                code == StatusCodes.BadSecurityModeInsufficient ||
                code == StatusCodes.BadNodeIdUnknown ||
                code == StatusCodes.BadNodeIdInvalid ||
                code == StatusCodes.BadNodeClassInvalid ||
                code == StatusCodes.BadAttributeIdInvalid ||
                code == StatusCodes.BadNotSupported ||
                code == StatusCodes.BadNoData ||
                code == StatusCodes.BadTypeMismatch ||
                code == StatusCodes.BadEncodingError ||
                code == StatusCodes.BadDecodingError;
        }

        private async Task<IDictionary<NodeId, byte[]>> ReadBoundedDictionariesAsync(
            ArrayOf<NodeId> ids, int remaining, CancellationToken ct)
        {
            // Imports need the complete set of schemas. Stop at the first excess declaration
            // before retaining another schema or constructing the schema object graph.
            var schemas = new Dictionary<NodeId, byte[]>();
            for (int i = 0; i < ids.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    byte[] bytes = await ReadDictionaryAsync(ids[i], ct).ConfigureAwait(false);
                    int length = Array.IndexOf<byte>(bytes, 0);
                    using var stream = new MemoryStream(bytes, 0, length < 0 ? bytes.Length : length, writable: false);
                    using var reader = XmlReader.Create(stream, CoreUtils.DefaultXmlReaderSettings());
                    while (reader.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (reader.NodeType == XmlNodeType.Element &&
                            reader.Depth == 1 &&
                            reader.LocalName is "StructuredType" or "EnumeratedType" or "OpaqueType" &&
                            --remaining < 0)
                        {
                            throw DictionaryLimitExceeded();
                        }
                    }
                    schemas.Add(ids[i], bytes);
                }
                catch (Exception error) when (CanSkipDictionary(error))
                {
                    // Declarations already scanned still count even if a later element is malformed.
                    ct.ThrowIfCancellationRequested();
                    m_logger.DictionaryLoadErrorDictionaryDitionaryIdErrorMessage(
                        NodeId.ToExpandedNodeId(ids[i], NamespaceUris), error.Message);
                }
            }
            return schemas;
        }

        /// <summary>
        /// Loads the dictionary identified by the node id.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="dictionaryId"/>
        /// is <c>NodeId.Null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        private async Task LoadDictionaryAsync(
            DataDictionary dictionaryToLoad,
            NodeId dictionaryId,
            string name,
            byte[]? schema = null,
            Dictionary<string, byte[]>? imports = null,
            CancellationToken ct = default)
        {
            if (dictionaryId.IsNull)
            {
                throw new ArgumentException("NodeId.Null is invalid dictionary.", nameof(dictionaryId));
            }

            await AddTypeSystemAsync(dictionaryToLoad, dictionaryId, ct).ConfigureAwait(false);

            if (schema == null || schema.Length == 0)
            {
                schema = await ReadDictionaryAsync(dictionaryId, ct).ConfigureAwait(false);
            }

            if (schema == null || schema.Length == 0)
            {
                throw ServiceResultException.Unexpected("Cannot parse empty data dictionary.");
            }

            // Interoperability: some server may return a null terminated dictionary string
            int zeroTerminator = Array.IndexOf<byte>(schema, 0);
            if (zeroTerminator >= 0)
            {
                // adjust length
                Array.Resize(ref schema, zeroTerminator);
            }

            dictionaryToLoad.Validate(schema, m_logger, imports);
            if (MaxDictionaryTypes.HasValue &&
                dictionaryToLoad.TypeSystemId == ObjectIds.OPCBinarySchema_TypeSystem &&
                dictionaryToLoad.TypeDictionary == null)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError, "Cannot parse binary data dictionary.");
            }

            await AddDataTypesAsync(dictionaryToLoad, dictionaryId, ct).ConfigureAwait(false);

            dictionaryToLoad.DictionaryId = dictionaryId;
            dictionaryToLoad.Name = name;
        }

        /// <summary>
        /// Retrieves the type system for the dictionary.
        /// </summary>
        private async Task AddTypeSystemAsync(
            DataDictionary dictionaryToLoad,
            NodeId dictionaryId,
            CancellationToken ct)
        {
            INode? typeSystem = null;
            if (MaxDictionaryTypes.HasValue && m_nodeCache is NodeCache)
            {
                ExpandedNodeId id = await FindDictionaryOwnerAsync(
                    dictionaryId, ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                if (!id.IsNull)
                {
                    typeSystem = await GetNodeAsync(id, ct).ConfigureAwait(false);
                }
            }
            else
            {
                ArrayOf<INode> references = await FindReferencesAsync(
                    dictionaryId, ReferenceTypeIds.HasComponent, true, ct).ConfigureAwait(false);
                if (references.Count == 1 || (!MaxDictionaryTypes.HasValue && references.Count > 0))
                {
                    typeSystem = references[0];
                }
            }
            if (typeSystem != null)
            {
                dictionaryToLoad.TypeSystemId = ExpandedNodeId.ToNodeId(typeSystem.NodeId, NamespaceUris);
                dictionaryToLoad.TypeSystemName = typeSystem.ToString();
            }
            else if (MaxDictionaryTypes.HasValue)
            {
                throw new ServiceResultException(StatusCodes.BadTypeMismatch,
                    "The dictionary has no unique type system.");
            }
        }

        /// <summary>
        /// Retrieves the data types in the dictionary.
        /// </summary>
        /// <remarks>
        /// In order to allow for fast Linq matching of dictionary
        /// QNames with the data type nodes, the BrowseName of
        /// the DataType node is replaced with Value string.
        /// </remarks>
        private async Task AddDataTypesAsync(
            DataDictionary dictionaryToLoad,
            NodeId dictionaryId,
            CancellationToken ct)
        {
#pragma warning disable IDE0008 // Use explicit type
            var references = await FindReferencesAsync(
                dictionaryId,
                ReferenceTypeIds.HasComponent,
                false,
                ct)
                .ConfigureAwait(false);
#pragma warning restore IDE0008 // Use explicit type

            // read the value to get the names that are used in the dictionary
            ArrayOf<DataValue> values = await GetValuesAsync(
                references.ConvertAll(node => node.NodeId),
                ct)
                .ConfigureAwait(false);
            Debug.Assert(values.Count == references.Count);
            int ii = 0;
            foreach (INode reference in references)
            {
                DataValue value = values[ii++];
                var datatypeId = ExpandedNodeId.ToNodeId(reference.NodeId, NamespaceUris);
                if (!datatypeId.IsNull &&
                    StatusCode.IsGood(value.StatusCode) &&
                    value.WrappedValue.TryGetValue(out string dictName))
                {
                    dictionaryToLoad.DataTypes[datatypeId] = new QualifiedName(
                        dictName,
                        datatypeId.NamespaceIndex);
                }
            }
        }

        private static bool IsEncoding(ReferenceDescription reference)
        {
            return reference.IsForward &&
                reference.ReferenceTypeId == ReferenceTypeIds.HasEncoding &&
                !reference.NodeId.IsNull;
        }

        private static bool NeedsEncodingRead(NodeCache cache, ArrayOf<ReferenceDescription> references)
        {
            foreach (ReferenceDescription reference in references)
            {
                if (IsEncoding(reference) && !cache.IsEncodingNameCurrent(reference))
                {
                    return true;
                }
            }
            return false;
        }

        /// <inheritdoc/>
        async ValueTask IComplexTypeLoadScopeProvider.PrefetchIncompleteEncodingsAsync(
            List<INode> types,
            CancellationToken ct)
        {
            if (m_nodeCache is not NodeCache cache)
            {
                return;
            }
            List<NodeId>? targets = null;
            foreach (INode type in types)
            {
                if (type is not DataTypeNode { IsAbstract: false } dataType ||
                    !cache.TryGetDiscoveredReferences(dataType.NodeId, out ArrayOf<ReferenceDescription> references) ||
                    !NeedsEncodingRead(cache, references))
                {
                    continue;
                }
                int encodingCount = 0;
                foreach (ReferenceDescription reference in references)
                {
                    if (IsEncoding(reference))
                    {
                        if (MaxDictionaryTypes.HasValue && ++encodingCount > kMaxEncodingsPerType)
                        {
                            throw DictionaryLimitExceeded();
                        }
                        (targets ??= []).Add(ExpandedNodeId.ToNodeId(reference.NodeId, cache.NamespaceUris));
                    }
                }
            }
            if (targets != null)
            {
                await cache.GetNodesAsync(targets.ToArrayOf(), ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Helper to ensure the expanded nodeId contains a valid namespaceUri.
        /// </summary>
        /// <param name="expandedNodeId">The expanded nodeId.</param>
        /// <returns>The normalized expanded nodeId.</returns>
        private ExpandedNodeId NormalizeExpandedNodeId(ExpandedNodeId expandedNodeId)
        {
            var nodeId = ExpandedNodeId.ToNodeId(expandedNodeId, NamespaceUris);
            return NodeId.ToExpandedNodeId(nodeId, NamespaceUris);
        }

        /// <summary>
        /// Get the super type of the specified type id.
        /// </summary>
        private ValueTask<NodeId> GetSuperTypeAsync(NodeId typeId, CancellationToken ct)
        {
            return m_nodeCache.FindSuperTypeAsync(typeId, ct);
        }

        /// <summary>
        /// Get the node identified by the expanded node id.
        /// </summary>
        private ValueTask<INode> GetNodeAsync(ExpandedNodeId nodeId, CancellationToken ct)
        {
            return m_nodeCache.GetNodeAsync(nodeId, ct);
        }

        /// <summary>
        /// Reads the value of a node identified by the expanded node id.
        /// </summary>
        private async Task<DataValue> GetValueAsync(ExpandedNodeId nodeId, CancellationToken ct)
        {
            return await m_nodeCache.GetValueAsync(nodeId, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Get values for a collection of node Ids.
        /// </summary>
        private ValueTask<ArrayOf<DataValue>> GetValuesAsync(
            ArrayOf<ExpandedNodeId> nodeIds,
            CancellationToken ct)
        {
            return m_nodeCache.GetValuesAsync(nodeIds, ct);
        }

        /// <summary>
        /// A second inverse reference means the owner is ambiguous. Stop before reading
        /// either target and release any unfinished browse.
        /// </summary>
        private async ValueTask<ExpandedNodeId> FindDictionaryOwnerAsync(
            ExpandedNodeId nodeId, NodeId referenceTypeId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!MaxDictionaryTypes.HasValue || m_nodeCache is not NodeCache cache)
            {
                ArrayOf<INode> references = await FindReferencesAsync(
                    nodeId, referenceTypeId, true, ct).ConfigureAwait(false);
                return references.Count == 1 ? references[0].NodeId : default;
            }

            var source = ExpandedNodeId.ToNodeId(nodeId, NamespaceUris);
            if (source.IsNull)
            {
                return default;
            }
            NodeId owner = default;
            if (cache.TryGetDiscoveredReferences(source, out ArrayOf<ReferenceDescription> discovered))
            {
                foreach (ReferenceDescription reference in discovered)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!reference.IsForward && reference.ReferenceTypeId == referenceTypeId && !TrySetOwner(reference))
                    {
                        return default;
                    }
                }
            }
            else
            {
                await foreach (ReferenceDescription reference in m_session.EnumerateReferencesAsync(
                    source, referenceTypeId, BrowseDirection.Inverse, includeSubtypes: false, pageSize: 2, ct: ct)
                    .ConfigureAwait(false))
                {
                    if (reference.IsForward || reference.ReferenceTypeId != referenceTypeId || !TrySetOwner(reference))
                    {
                        return default;
                    }
                }
            }
            return owner;

            bool TrySetOwner(ReferenceDescription reference)
            {
                if (!owner.IsNull)
                {
                    return false;
                }
                owner = ExpandedNodeId.ToNodeId(reference.NodeId, NamespaceUris);
                return !owner.IsNull;
            }
        }

        /// <summary>
        /// Returns the references of the specified node that meet the criteria specified.
        /// </summary>
        private ValueTask<ArrayOf<INode>> FindReferencesAsync(
            ExpandedNodeId nodeId,
            NodeId referenceTypeId,
            bool isInverse,
            CancellationToken ct)
        {
            if (MaxDictionaryTypes.HasValue && !isInverse)
            {
                return FindReferencesAsync([nodeId], referenceTypeId, isInverse, ct);
            }
            return m_nodeCache.GetReferencesAsync(nodeId, referenceTypeId, isInverse, false, ct);
        }

        /// <summary>
        /// Returns the references of the specified nodes that meet the criteria specified.
        /// </summary>
        private ValueTask<ArrayOf<INode>> FindReferencesAsync(
            ArrayOf<ExpandedNodeId> nodeIds,
            NodeId referenceTypeId,
            bool isInverse,
            CancellationToken ct)
        {
            if (MaxDictionaryTypes is int maximum &&
                m_nodeCache is NodeCache cache &&
                !isInverse &&
                (referenceTypeId == ReferenceTypeIds.HasComponent ||
                    referenceTypeId == ReferenceTypeIds.HasSubtype ||
                    referenceTypeId == ReferenceTypeIds.HasProperty ||
                    referenceTypeId == ReferenceTypeIds.HasEncoding ||
                    referenceTypeId == ReferenceTypeIds.HasDescription))
            {
                ArrayOf<NodeId> sources = nodeIds.ConvertAll(id => ExpandedNodeId.ToNodeId(id, NamespaceUris));
                Func<ReferenceDescription, bool>? include = null;
                if (referenceTypeId == ReferenceTypeIds.HasEncoding ||
                    referenceTypeId == ReferenceTypeIds.HasDescription)
                {
                    maximum = sources.Count > int.MaxValue / kMaxEncodingsPerType
                        ? int.MaxValue : sources.Count * kMaxEncodingsPerType;
                }
                else if (referenceTypeId == ReferenceTypeIds.HasProperty)
                {
                    // Metadata properties are not DataTypes. Only hydrate the fields the resolver reads.
                    include = static r => r.BrowseName.IsNull ||
                        r.BrowseName.Name == BrowseNames.NamespaceUri ||
                        s_enumDefinitionPropertyNames.Contains(r.BrowseName.Name, StringComparer.Ordinal);
                    int perSource = s_enumDefinitionPropertyNames.Length + 1;
                    maximum = sources.Count > int.MaxValue / perSource ? int.MaxValue : sources.Count * perSource;
                }
                else if (referenceTypeId == ReferenceTypeIds.HasSubtype ||
                    (sources.Count == 1 && sources[0] == ObjectIds.OPCBinarySchema_TypeSystem))
                {
                    include = static r => r.NodeId.NamespaceIndex != 0 || r.NodeId.IsAbsolute;
                }
                return cache.GetBoundedReferencesAsync(sources, referenceTypeId, false, maximum, include, ct);
            }
            return m_nodeCache.GetReferencesAsync(
                nodeIds,
                [referenceTypeId],
                isInverse,
                false,
                ct);
        }

        /// <summary>
        /// Allow the standard binary, XML and JSON encodings plus vendor alternatives.
        /// </summary>
        private const int kMaxEncodingsPerType = 16;

        private static readonly string[] s_enumDefinitionPropertyNames =
        [
            "EnumValues",
            "EnumStrings",
            "OptionSetValues"
        ];

        private readonly INodeCache m_nodeCache;

        /// <summary>
        /// True when <see cref="m_nodeCache"/> was created by one of this
        /// type's convenience constructors and therefore has to be disposed
        /// with the resolver.
        /// </summary>
        private readonly bool m_ownsNodeCache;
        private readonly ISession m_session;
        private readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;
    }

    /// <summary>
    /// Source-generated log messages for <see cref="NodeCacheResolver"/>.
    /// </summary>
    internal static partial class NodeCacheResolverLog
    {
        [LoggerMessage(EventId = ClientEventIds.NodeCacheResolver + 0, Level = LogLevel.Warning,
            Message = "Type system on server does not contain any data types.")]
        public static partial void TypeSystemServerDoesNotContain(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.NodeCacheResolver + 1, Level = LogLevel.Warning,
            Message = "Failed to load namespace {NamespaceNodeId}: {StatusCode}")]
        public static partial void FailedLoadNamespaceNamespaceNodeIdStatusCode(
            this ILogger logger,
            ExpandedNodeId namespaceNodeId,
            StatusCode statusCode);

        [LoggerMessage(EventId = ClientEventIds.NodeCacheResolver + 2, Level = LogLevel.Error,
            Message = "Dictionary load error for Dictionary {DitionaryId} : {ErrorMessage}")]
        public static partial void DictionaryLoadErrorDictionaryDitionaryIdErrorMessage(
            this ILogger logger,
            ExpandedNodeId ditionaryId,
            [SensitiveText] string errorMessage);

        [LoggerMessage(EventId = ClientEventIds.NodeCacheResolver + 3, Level = LogLevel.Information,
            Message = "LoadDataTypes returns {Count} nodes in {Duration}ms")]
        public static partial void LoadDataTypesReturnsCountNodesDurationMs(
            this ILogger logger,
            int count,
            long duration);

        /// <summary>
        /// Reports an encoding target with no browse name and its owning data type.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.NodeCacheResolver + 4, Level = LogLevel.Warning,
            Message = "DataType {DataTypeId}: skipping HasEncoding target {EncodingId} because it has no browse name.")]
        public static partial void UnresolvedEncodingTarget(
            this ILogger logger,
            ExpandedNodeId dataTypeId,
            ExpandedNodeId encodingId);
    }
}
