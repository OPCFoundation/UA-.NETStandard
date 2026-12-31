// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Schema;

namespace Opc.Ua
{
    /// <summary>
    /// Manages the custom types resolved from an OPC UA type source
    /// (a client session or a server address space). Loads the custom
    /// types into an <see cref="IEncodeableFactory"/> to allow for
    /// decoding and encoding of custom enumeration types and structured
    /// types, using dynamically built stand-in encodeables (no reflection
    /// emit, NativeAOT friendly).
    /// </summary>
    /// <remarks>
    /// Support for V1.03 dictionaries and all V1.04 data type definitions
    /// with the following known restrictions:
    /// - Support only for V1.03 structured types which can be mapped to the V1.04
    /// structured type definition. Unsupported V1.03 types are ignored.
    /// - Concrete Structure-backed sub-types of the abstract <c>OptionSet</c>
    /// DataType are supported. UInteger-backed <c>IsOptionSet</c> DataTypes
    /// are left opaque (their wire form is the plain unsigned integer).
    /// </remarks>
    public class ComplexTypeSystem : IDisposable
    {
        /// <summary>
        /// an internal limit to prevent the retry
        /// datatype loader mechanism to loop forever
        /// </summary>
        internal const int MaxLoopCount = 100;

        /// <summary>
        /// an internal limit for supertype walks to prevent
        /// a cyclic HasSubtype hierarchy to loop forever
        /// </summary>
        internal const int MaxSuperTypes = 100;

        /// <summary>
        /// Maximum attempts per discovery lookup when model changes invalidate the result.
        /// </summary>
        internal const int MaxDiscoveryAttempts = 3;

        /// <summary>
        /// The data type systems that were loaded
        /// </summary>
        public NodeIdDictionary<DataDictionary> DataTypeSystem
            => m_complexTypeResolver.DataTypeSystem;

        /// <summary>
        /// Initializes the type system with a complex type resolver to load the custom types.
        /// </summary>
        public ComplexTypeSystem(
            IComplexTypeResolver complexTypeResolver,
            ITelemetryContext telemetry)
            : this(complexTypeResolver, new DefaultComplexTypeFactory(), telemetry)
        {
        }

        /// <summary>
        /// Initializes the type system with a complex type resolver to load the custom types.
        /// </summary>
        public ComplexTypeSystem(
            IComplexTypeResolver complexTypeResolver,
            IComplexTypeFactory complexTypeBuilderFactory,
            ITelemetryContext telemetry)
            : this(complexTypeResolver, complexTypeBuilderFactory, telemetry, ownsResolver: false)
        {
        }

        /// <summary>
        /// Initializes the type system with a complex type resolver to load the custom types.
        /// </summary>
        /// <param name="complexTypeResolver">The resolver the types are loaded through.</param>
        /// <param name="complexTypeBuilderFactory">The factory that builds the types.</param>
        /// <param name="telemetry">The telemetry context.</param>
        /// <param name="ownsResolver"><see langword="true"/> to dispose
        /// <paramref name="complexTypeResolver"/>, if it is disposable, when
        /// this type system is disposed. Resolvers passed to the other
        /// constructors stay with the caller.</param>
        public ComplexTypeSystem(
            IComplexTypeResolver complexTypeResolver,
            IComplexTypeFactory complexTypeBuilderFactory,
            ITelemetryContext telemetry,
            bool ownsResolver)
        {
            m_complexTypeResolver = complexTypeResolver;
            m_complexTypeBuilderFactory = complexTypeBuilderFactory;
            m_logger = telemetry.CreateLogger<ComplexTypeSystem>();
            m_ownsResolver = ownsResolver;
        }

        /// <summary>
        /// Releases the resolver when this type system owns it. Types already
        /// loaded stay registered in the encodeable factory.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes the resolver if this type system owns it.
        /// </summary>
        /// <param name="disposing">True when called from <see cref="Dispose()"/>.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing && m_ownsResolver && m_complexTypeResolver is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        /// <summary>
        /// Load a single custom type with subtypes.
        /// </summary>
        /// <remarks>
        /// Uses inverse references on the server to find the super type(s).
        /// If the new structure contains a type dependency to a yet
        /// unknown type, it loads also the dependent type(s).
        /// For servers without DataTypeDefinition support, all
        /// custom types are loaded.
        /// </remarks>
        public async Task<IType?> LoadTypeAsync(
            ExpandedNodeId nodeId,
            bool subTypes = false,
            bool throwOnError = false,
            CancellationToken ct = default)
        {
            try
            {
                // add fast path, if no subTypes are requested
                if (!subTypes)
                {
                    IType? systemType = GetSystemType(nodeId);
                    if (systemType != null)
                    {
                        return systemType;
                    }
                }

                using var load = new TypeLoad(m_complexTypeResolver);
                IList<INode> subTypeNodes = (await m_complexTypeResolver
                    .LoadDataTypesAsync(nodeId, subTypes, true, ct: ct)
                    .ConfigureAwait(false))
                    .ToList();
                List<INode> subTypeNodesWithoutKnownTypes = RemoveKnownTypes(subTypeNodes);

                if (subTypeNodesWithoutKnownTypes.Count > 0)
                {
                    IList<INode> serverEnumTypes = [];
                    List<INode> serverStructTypes = [];
                    foreach (INode node in subTypeNodesWithoutKnownTypes)
                    {
                        await AddEnumerationOrStructureTypeAsync(
                            node,
                            serverEnumTypes,
                            serverStructTypes,
                            ct)
                            .ConfigureAwait(false);
                    }

                    serverStructTypes = RemoveKnownTypes(serverStructTypes);
                    bool dataTypeDefinitionsLoaded = false;
                    if (!DisableDataTypeDefinition)
                    {
                        await load.PrefetchEncodingsAsync(serverStructTypes, ct).ConfigureAwait(false);
                        dataTypeDefinitionsLoaded = await LoadBaseDataTypesAsync(
                            load,
                            serverEnumTypes,
                            serverStructTypes,
                            ct).ConfigureAwait(false);
                    }
                    if (!dataTypeDefinitionsLoaded && !DisableDataTypeDictionary)
                    {
                        _ = await LoadDictionaryDataTypesAsync(load, null, null, ct)
                            .ConfigureAwait(false);
                    }
                }
                // Commit the changes to the factory
                m_complexTypeResolver.FactoryBuilder.Commit();
                return GetSystemType(nodeId);
            }
            catch (Exception ex)
            {
                m_logger.FailedToLoadCustomType(ex, nodeId);
                if (throwOnError)
                {
                    throw;
                }
                return null;
            }
        }

        /// <summary>
        /// Load all custom types of a namespace.
        /// </summary>
        /// <remarks>
        /// If a new type in the namespace contains a type dependency to an
        /// unknown type in another namespace, it loads also the dependent type(s).
        /// For servers without DataTypeDefinition support all
        /// custom types are loaded.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        public async Task<bool> LoadNamespaceAsync(
            string ns,
            bool throwOnError = false,
            CancellationToken ct = default)
        {
            try
            {
                int index = m_complexTypeResolver.NamespaceUris.GetIndex(ns);
                if (index < 0)
                {
                    throw new ServiceResultException(
                        $"Bad argument {ns}. Namespace not found.");
                }
                ushort nameSpaceIndex = (ushort)index;
                using var load = new TypeLoad(m_complexTypeResolver);
                IList<INode> allEnumTypes = (await m_complexTypeResolver
                    .LoadDataTypesAsync(DataTypeIds.Enumeration, ct: ct)
                    .ConfigureAwait(false)).ToList();
                IList<INode> allStructTypes = (await m_complexTypeResolver
                    .LoadDataTypesAsync(DataTypeIds.Structure, true, ct: ct)
                    .ConfigureAwait(false)).ToList();
                // filter for namespace
                IList<INode> serverEnumTypes = [.. allEnumTypes.Where(
                    rd => rd.NodeId.NamespaceIndex == nameSpaceIndex)];
                List<INode> serverStructTypes = RemoveKnownTypes(
                    [.. allStructTypes.Where(rd => rd.NodeId.NamespaceIndex == nameSpaceIndex)]);
                // load types
                bool allTypesLoaded = false;
                if (!DisableDataTypeDefinition)
                {
                    await load.PrefetchEncodingsAsync(serverStructTypes, ct).ConfigureAwait(false);
                    allTypesLoaded = await LoadBaseDataTypesAsync(
                        load,
                        serverEnumTypes,
                        serverStructTypes,
                        ct).ConfigureAwait(false);
                }
                if (!allTypesLoaded)
                {
                    if (DisableDataTypeDictionary)
                    {
                        return false;
                    }
                    allTypesLoaded = await LoadDictionaryDataTypesAsync(load, allEnumTypes, allStructTypes, ct)
                        .ConfigureAwait(false);
                }
                // Commit the changes to the factory
                m_complexTypeResolver.FactoryBuilder.Commit();
                return allTypesLoaded;
            }
            catch (Exception ex)
            {
                m_logger.FailedToLoadCustomTypeNamespace(ex, ns);
                if (throwOnError)
                {
                    throw;
                }
                return false;
            }
        }

        /// <summary>
        /// Load all custom types from a server into the session system type factory.
        /// </summary>
        /// <remarks>
        /// The loader follows the following strategy:
        /// - Load all DataType nodes of the Enumeration subtypes.
        /// - Load all DataType nodes of the Structure subtypes.
        /// - Create all enumerated custom types using the DataTypeDefinion attribute, if available.
        /// - Create all remaining enumerated custom types using the EnumValues or EnumStrings property, if available.
        /// - Create all structured types using the DataTypeDefinion attribute, if available.
        /// if there are type definitions remaining
        /// - Load the binary schema dictionaries with type definitions.
        /// - Create all remaining enumerated custom types using the dictionaries.
        /// - Convert all structured types in the dictionaries to the DataTypeDefinion attribute, if possible.
        /// - Create all structured types from the dictionaries using the converted DataTypeDefinion attribute.
        /// </remarks>
        /// <returns>true if all DataTypes were loaded.</returns>
        public async ValueTask<bool> LoadAsync(
            bool onlyEnumTypes = false,
            bool throwOnError = false,
            CancellationToken ct = default)
        {
            try
            {
                using var load = new TypeLoad(m_complexTypeResolver);
                IList<INode> serverEnumTypes = (await m_complexTypeResolver
                    .LoadDataTypesAsync(DataTypeIds.Enumeration, ct: ct)
                    .ConfigureAwait(false)).ToList();
                List<INode>? allStructTypes = onlyEnumTypes
                    ? null
                    : (await m_complexTypeResolver
                        .LoadDataTypesAsync(DataTypeIds.Structure, true, ct: ct)
                        .ConfigureAwait(false)).ToList();
                bool allTypesLoaded = false;
                if (!DisableDataTypeDefinition)
                {
                    List<INode> serverStructTypes = allStructTypes == null ? [] : RemoveKnownTypes(allStructTypes);
                    await load.PrefetchEncodingsAsync(serverStructTypes, ct).ConfigureAwait(false);
                    allTypesLoaded = await LoadBaseDataTypesAsync(
                        load,
                        serverEnumTypes,
                        serverStructTypes,
                        ct).ConfigureAwait(false);
                }
                if (!allTypesLoaded && !DisableDataTypeDictionary)
                {
                    allTypesLoaded = await LoadDictionaryDataTypesAsync(
                        load,
                        serverEnumTypes,
                        allStructTypes,
                        ct).ConfigureAwait(false);
                }
                // Commit the changes to the factory
                m_complexTypeResolver.FactoryBuilder.Commit();
                return allTypesLoaded;
            }
            catch (Exception ex)
            {
                m_logger.FailedToLoadCustomTypes(ex);
                if (throwOnError)
                {
                    throw;
                }
                return false;
            }
        }

        /// <summary>
        /// Get the types defined in this type system.
        /// </summary>
        public IReadOnlyList<XmlQualifiedName> GetDefinedTypes()
        {
            return [.. m_complexTypeBuilderFactory.GetTypes().Select(c => c.XmlName)];
        }

        /// <summary>
        /// Returns data types node ids for everything that was defined.
        /// </summary>
        public IEnumerable<ExpandedNodeId> GetDefinedDataTypeIds()
        {
            return m_dataTypeDefinitionCache.Keys.Select(nodeId =>
                NodeId.ToExpandedNodeId(nodeId, m_complexTypeResolver.NamespaceUris));
        }

        /// <summary>
        /// Registers the data type definitions loaded by this complex type system for schema generation.
        /// </summary>
        /// <param name="registry">The registry to populate.</param>
        /// <returns>The registry to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="registry"/> is <c>null</c>.</exception>
        public DataTypeDefinitionRegistry RegisterDataTypeDefinitions(DataTypeDefinitionRegistry registry)
        {
            if (registry == null)
            {
                throw new ArgumentNullException(nameof(registry));
            }

            foreach (KeyValuePair<NodeId, DataTypeDefinition> entry in m_dataTypeDefinitionCache)
            {
                NodeId nodeId = entry.Key;
                string namespaceUri = m_complexTypeResolver.NamespaceUris.GetString(nodeId.NamespaceIndex) ??
                    string.Empty;
                QualifiedName browseName = m_dataTypeBrowseNameCache.TryGetValue(
                    nodeId,
                    out QualifiedName cachedBrowseName)
                    ? cachedBrowseName
                    : new QualifiedName(nodeId.ToString(), nodeId.NamespaceIndex);

                // only Structure-backed OptionSet subtypes are loaded with an IsOptionSet
                // EnumDefinition; UInteger-backed OptionSets are left opaque.
                registry.Add(new UaTypeDescription(
                    new ExpandedNodeId(nodeId),
                    browseName,
                    entry.Value,
                    namespaceUri,
                    isStructureOptionSet: entry.Value is EnumDefinition { IsOptionSet: true }));
            }

            return registry;
        }

        /// <summary>
        /// Get the data type definition and dependent definitions for a data type node id.
        /// Recursive through the cache to find all dependent types for structures fields
        /// contained in the cache.
        /// </summary>
        public NodeIdDictionary<DataTypeDefinition> GetDataTypeDefinitionsForDataType(
            ExpandedNodeId dataTypeId)
        {
            var dataTypeDefinitions = new NodeIdDictionary<DataTypeDefinition>();

            var dataTypeNodeId = ExpandedNodeId.ToNodeId(
                dataTypeId,
                m_complexTypeResolver.NamespaceUris);
            if (!dataTypeNodeId.IsNull)
            {
                CollectAllDataTypeDefinitions(dataTypeNodeId, dataTypeDefinitions);
            }

            return dataTypeDefinitions;

            void CollectAllDataTypeDefinitions(
                NodeId nodeId,
                NodeIdDictionary<DataTypeDefinition> collect)
            {
                if (nodeId.IsNull)
                {
                    return;
                }

                if (m_dataTypeDefinitionCache.TryGetValue(
                    nodeId,
                    out DataTypeDefinition? dataTypeDefinition))
                {
                    collect[nodeId] = dataTypeDefinition;

                    if (dataTypeDefinition is StructureDefinition structureDefinition)
                    {
                        foreach (StructureField field in structureDefinition.Fields)
                        {
                            if (!IsRecursiveDataType(nodeId, field.DataType) &&
                                !collect.ContainsKey(field.DataType))
                            {
                                CollectAllDataTypeDefinitions(field.DataType, collect);
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Clear references in datatype cache.
        /// </summary>
        public void ClearDataTypeCache()
        {
            m_dataTypeDefinitionCache.Clear();
            m_dataTypeBrowseNameCache.Clear();
        }

        /// <summary>
        /// Disable the use of DataTypeDefinition to create the complex type definition.
        /// </summary>
        public bool DisableDataTypeDefinition { get; set; }

        /// <summary>
        /// Disable the use of DataType Dictionaries to create the complex type definition.
        /// </summary>
        public bool DisableDataTypeDictionary { get; set; }

        /// <summary>
        /// Loads exact DataTypes and their inline dependencies into the resolver's candidate factory.
        /// The caller must discard the candidate and its builder if the load fails.
        /// </summary>
        internal Task LoadExactTypesAsync(ArrayOf<ExpandedNodeId> dataTypeIds, CancellationToken ct)
        {
            return LoadExactTypesAsync(dataTypeIds, maxTypesPerLoad: 4096, ct);
        }

        /// <summary>
        /// Bounds the number of distinct cold nodes across all dependency frontiers, including aliases.
        /// No subtype sweep or dictionary fallback is permitted on this path.
        /// </summary>
        internal Task LoadExactTypesAsync(
            ArrayOf<ExpandedNodeId> dataTypeIds,
            int maxTypesPerLoad,
            CancellationToken ct)
        {
            return LoadOnDemandAsync(dataTypeIds, maxTypesPerLoad, allowDictionaryFallback: false, ct);
        }

        /// <summary>
        /// Tries the requested definitions first. A demand load can also stage the server's
        /// dictionaries when a required type has no DataTypeDefinition.
        /// </summary>
        internal async Task LoadOnDemandAsync(
            ArrayOf<ExpandedNodeId> dataTypeIds,
            int maxTypesPerLoad,
            bool allowDictionaryFallback,
            CancellationToken ct,
            DiscoveryBudget? discovery = null)
        {
            ct.ThrowIfCancellationRequested();
            NamespaceTable namespaces = m_complexTypeResolver.NamespaceUris;
            var pending = new HashSet<NodeId>();
            var required = new Dictionary<NodeId, bool>();
            discovery ??= new DiscoveryBudget(maxTypesPerLoad);
            foreach (ExpandedNodeId id in dataTypeIds)
            {
                Include(GetLocalTypeId(id, namespaces), inline: true);
            }
            if (pending.Count == 0)
            {
                return;
            }
            if (DisableDataTypeDefinition)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported, "DataTypeDefinition is disabled.");
            }

            using var load = new TypeLoad(m_complexTypeResolver, discovery);
            var enums = new List<INode>();
            var structures = new List<INode>();
            for (int depth = 0; pending.Count > 0; depth++)
            {
                ct.ThrowIfCancellationRequested();
                if (depth >= MaxLoopCount)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadEncodingLimitsExceeded, "DataType dependency hierarchy is too deep.");
                }

                var ids = pending.ToArrayOf();
                pending.Clear();
                ArrayOf<INode> nodes = default;
                if (m_complexTypeResolver is IExactTypeResolver bulk)
                {
                    nodes = await bulk.FindDataTypesAsync(ids, ct).ConfigureAwait(false);
                    if (nodes.Count != ids.Count)
                    {
                        throw new ServiceResultException(StatusCodes.BadUnexpectedError, "Incomplete DataType batch.");
                    }
                }
                for (int i = 0; i < ids.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    NodeId id = ids[i];
                    INode? node = nodes.IsNull
                        ? await m_complexTypeResolver.FindAsync(id, ct).ConfigureAwait(false)
                        : nodes[i];
                    if (node is not DataTypeNode type ||
                        type.NodeId != id ||
                        string.IsNullOrEmpty(type.BrowseName.Name))
                    {
                        throw new ServiceResultException(StatusCodes.BadNodeIdUnknown, $"DataType {id} unavailable.");
                    }

                    // A subtype-capable field needs only its wire classification. If another field
                    // later requires that same type inline, include its definition at that frontier.
                    pending.Remove(id);
                    NodeId baseType = await FindBaseTypeAsync(id, ct, discovery).ConfigureAwait(false);
                    if (baseType == DataTypeIds.Enumeration)
                    {
                        required[id] = true;
                        enums.Add(type);
                    }
                    else if (baseType == DataTypeIds.Structure && required[id])
                    {
                        if (type.IsAbstract)
                        {
                            throw new DataTypeNotSupportedException(id, "An inline structure must be concrete.");
                        }
                        structures.Add(type);
                        if (GetStructureDefinition(type) is StructureDefinition definition)
                        {
                            bool allowSubtypes = IsAllowSubTypes(definition);
                            foreach (StructureField field in definition.Fields)
                            {
                                Include(
                                    GetLocalTypeId(field.DataType, namespaces),
                                    inline: !allowSubtypes || !field.IsOptional, parent: id);
                            }
                        }
                    }
                }
            }

            // Start at the deepest frontier. The shared retry loop handles dependencies between
            // roots at the same depth; a cycle that makes no progress must not commit partial work.
            structures.Reverse();
            await load.PrefetchEncodingsAsync(structures, ct).ConfigureAwait(false);
            _ = await LoadBaseEnumDataTypesAsync(enums, ct).ConfigureAwait(false);
            _ = await LoadBaseStructureDataTypesAsync(load, structures, ct).ConfigureAwait(false);
            if (allowDictionaryFallback &&
                !DisableDataTypeDictionary &&
                (enums.Exists(NeedsDictionary) || structures.Exists(NeedsDictionary)))
            {
                ct.ThrowIfCancellationRequested();
                _ = await LoadDictionaryDataTypesAsync(load, null, null, ct).ConfigureAwait(false);
                // A modern parent can depend on a dictionary-only field type.
                _ = await LoadBaseStructureDataTypesAsync(load, structures, ct).ConfigureAwait(false);
            }
            foreach (INode node in enums.Concat(structures))
            {
                if (GetSystemType(node.NodeId) == null)
                {
                    throw new DataTypeNotSupportedException(node.NodeId, "DataType definition unavailable or cyclic.");
                }
            }
            ct.ThrowIfCancellationRequested();
            if (load.InitialGeneration != load.Generation)
            {
                throw new UnstableTypeDiscoveryException();
            }
            m_complexTypeResolver.FactoryBuilder.Commit();

            bool NeedsDictionary(INode node)
            {
                return node is DataTypeNode { DataTypeDefinition.IsNull: true } &&
                    GetSystemType(node.NodeId) == null;
            }

            void Include(NodeId id, bool inline, NodeId parent = default)
            {
                if (GetKnownFieldType(id) != null)
                {
                    return;
                }
                discovery.Charge(id, parent);
                if (required.TryGetValue(id, out bool isRequired) && (isRequired || !inline))
                {
                    return;
                }
                required[id] = inline;
                pending.Add(id);
            }
        }

        /// <summary>
        /// Resolves a type or encoding against the current namespace table without appending mappings.
        /// </summary>
        internal static NodeId GetLocalTypeId(ExpandedNodeId id, NamespaceTable namespaces)
        {
            var localId = ExpandedNodeId.ToNodeId(id, namespaces);
            if (id.ServerIndex != 0 ||
                localId.IsNull ||
                string.IsNullOrEmpty(namespaces.GetString(localId.NamespaceIndex)))
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid, $"Invalid local type identifier {id}.");
            }
            return localId;
        }

        /// <summary>
        /// Load listed custom types from dictionaries
        /// into the sessions system type factory.
        /// </summary>
        /// <remarks>
        /// Loads all custom types at this time to avoid
        /// complexity when resolving type dependencies.
        /// </remarks>
        private async Task<bool> LoadDictionaryDataTypesAsync(
            TypeLoad load,
            IList<INode>? allEnumTypes,
            IList<INode>? allStructTypes,
            CancellationToken ct = default)
        {
            IReadOnlyDictionary<NodeId, DataDictionary> typeSystem = await m_complexTypeResolver
                .LoadDataTypeSystem(ct: ct)
                .ConfigureAwait(false);
            if (typeSystem.Count == 0)
            {
                return true;
            }
            if (load.Discovery?.Limit is int limit &&
                typeSystem.Values.Sum(d => (long)(d.TypeDictionary?.Items?.Length ?? 0)) > limit)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                    "The legacy data type dictionaries exceed the type discovery limit.");
            }

            if (!load.Exact ||
                typeSystem.Values.Any(d =>
                    d.TypeDictionary?.Items?.Any(item => item is Schema.Binary.EnumeratedType) == true))
            {
                allEnumTypes ??= (await m_complexTypeResolver.LoadDataTypesAsync(DataTypeIds.Enumeration, ct: ct)
                    .ConfigureAwait(false)).ToList();
            }
            allEnumTypes ??= [];
            // Exact loads resolve each dictionary component through its own encoding reference.
            // Do not walk the entire Structure tree just to warm the encoding cache.
            if (!load.Exact)
            {
                allStructTypes ??= (await m_complexTypeResolver.LoadDataTypesAsync(DataTypeIds.Structure, true, ct: ct)
                    .ConfigureAwait(false)).ToList();
                await load.PrefetchDictionaryEncodingsAsync(allStructTypes, ct).ConfigureAwait(false);
            }
            var typeDictionary = new Dictionary<XmlQualifiedName, NodeId>();

            // strip known types from list
            List<INode> serverEnumTypes = RemoveKnownTypes(allEnumTypes);

            // sort dictionaries with import dependencies to the end of the list
            var sortedTypeSystem = typeSystem.OrderBy(t => t.Value.TypeDictionary?.Import?.Length)
                .ToList();

            bool allTypesLoaded = true;

            // create custom types for all dictionaries
            foreach (KeyValuePair<NodeId, DataDictionary> dictionaryId in sortedTypeSystem)
            {
                try
                {
                    DataDictionary dictionary = dictionaryId.Value;
                    if (dictionary.TypeDictionary == null ||
                        dictionary.TypeDictionary.Items == null)
                    {
                        continue;
                    }
                    string? targetDictionaryNamespace = dictionary.TypeDictionary.TargetNamespace;
                    // TargetNamespace is nullable on the imported XSD type; an OPC UA type
                    // dictionary always carries one when it reaches this code path.
                    int targetNamespaceIndex = m_complexTypeResolver.NamespaceUris
                        .GetIndex(targetDictionaryNamespace!);
                    var structureList = new List<Schema.Binary.TypeDescription>();
                    var enumList = new List<Schema.Binary.TypeDescription>();

                    // split into enumeration and structure types and sort
                    // types with dependencies to the end of the list.
                    SplitAndSortDictionary(dictionary, structureList, enumList);

                    // create assembly for all types in the same module
                    // See note above: targetDictionaryNamespace is required here.
                    IComplexTypeBuilder complexTypeBuilder = m_complexTypeBuilderFactory.Create(
                        targetDictionaryNamespace!,
                        targetNamespaceIndex,
                        dictionary.Name);

                    // Add all unknown enumeration types in dictionary
                    await AddEnumTypesAsync(
                            complexTypeBuilder,
                            typeDictionary,
                            enumList,
                            allEnumTypes,
                            serverEnumTypes,
                            load.Discovery,
                            ct)
                        .ConfigureAwait(false);

                    // handle structures
                    int loopCounter = 0;
                    int lastStructureCount = 0;
                    while (
                        structureList.Count > 0 &&
                        structureList.Count != lastStructureCount &&
                        loopCounter < MaxLoopCount)
                    {
                        loopCounter++;
                        lastStructureCount = structureList.Count;
                        var retryStructureList = new List<Schema.Binary.TypeDescription>();
                        // build structured types
                        foreach (Schema.Binary.TypeDescription item in structureList)
                        {
                            if (item is Schema.Binary.StructuredType structuredObject)
                            {
                                NodeId nodeId = dictionary.DataTypes
                                    .FirstOrDefault(d => d.Value.Name == item.Name)
                                    .Key;
                                if (nodeId.IsNull)
                                {
                                    m_logger.SkipTypeDataTypeNodeNotFound(item.Name);
                                    continue;
                                }

                                // find the data type node and the binary encoding id
                                long generation = load.Generation;
                                (ExpandedNodeId typeId, ExpandedNodeId binaryEncodingId, DataTypeNode? dataTypeNode) =
                                    await m_complexTypeResolver
                                        .BrowseTypeIdsForDictionaryComponentAsync(nodeId, ct)
                                        .ConfigureAwait(false);

                                if (dataTypeNode == null)
                                {
                                    m_logger.SkipTypeDataTypeNodeNotFound(item.Name);
                                    continue;
                                }

                                if (GetSystemType(typeId) != null)
                                {
                                    XmlQualifiedName qName =
                                        structuredObject.QName
                                        ?? new XmlQualifiedName(
                                            structuredObject.Name,
                                            targetDictionaryNamespace);
                                    typeDictionary[qName] = ExpandedNodeId.ToNodeId(
                                        typeId,
                                        m_complexTypeResolver.NamespaceUris);
                                    m_logger.SkipTypeAlreadyExists(item.Name);
                                    continue;
                                }

                                load.Discovery?.Charge(dataTypeNode.NodeId);
                                List<ExpandedNodeId>? missingTypeIds;
                                IEncodeableType? complexType;
                                try
                                {
                                    var source = new DictionaryStructure(
                                        nodeId, generation, binaryEncodingId, structuredObject, typeDictionary);
                                    (complexType, missingTypeIds) = await BuildAndRegisterTypeAsync(
                                            load,
                                            complexTypeBuilder,
                                            dataTypeNode,
                                            null,
                                            typeId,
                                            source,
                                            ct)
                                        .ConfigureAwait(false);
                                }
                                catch (DataTypeNotSupportedException typeNotSupportedException)
                                {
                                    m_logger.SkipTypeNotSupportedException(typeNotSupportedException, item.Name);
                                    continue;
                                }

                                if (complexType != null)
                                {
                                    XmlQualifiedName qName = structuredObject.QName
                                        ?? new XmlQualifiedName(structuredObject.Name, targetDictionaryNamespace);
                                    typeDictionary[qName] = ExpandedNodeId.ToNodeId(
                                        typeId, m_complexTypeResolver.NamespaceUris);
                                }
                                else
                                {
                                    retryStructureList.Add(item);
                                    m_logger.SkipTypeMissingDependencies(
                                        item.Name,
                                        missingTypeIds == null ?
                                            string.Empty :
                                            string.Join(",", [.. missingTypeIds.Select(id => id.ToString())]));
                                }
                            }
                        }
                        structureList = retryStructureList;
                    }
                    allTypesLoaded = allTypesLoaded && structureList.Count == 0;
                }
                catch (ServiceResultException ex) when (load.IsDiscoveryFailure(ex))
                {
                    // A changing model or exhausted budget affects the load, not just this dictionary.
                    throw;
                }
                catch (ServiceResultException sre)
                {
                    m_logger.ProcessDictionaryError(sre, dictionaryId.Value.Name);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    // a malformed dictionary from the server must only disable its own
                    // types, not abort loading the types of every other dictionary.
                    m_logger.ProcessDictionaryError(ex, dictionaryId.Value.Name);
                    allTypesLoaded = false;
                }
            }
            return allTypesLoaded;
        }

        /// <summary>
        /// Load all custom types with DataTypeDefinition into the type factory.
        /// </summary>
        /// <returns>true if all types were loaded, false otherwise</returns>
        private async Task<bool> LoadBaseDataTypesAsync(
            TypeLoad load,
            IList<INode> serverEnumTypes,
            IList<INode> serverStructTypes,
            CancellationToken ct = default)
        {
            IList<INode> enumTypesToDoList = [];
            IList<INode> structTypesToDoList = [];

            bool repeatDataTypeLoad;
            do
            {
                // strip known types
                serverEnumTypes = RemoveKnownTypes(serverEnumTypes);
                serverStructTypes = RemoveKnownTypes(serverStructTypes);

                repeatDataTypeLoad = false;
                try
                {
                    enumTypesToDoList = await LoadBaseEnumDataTypesAsync(serverEnumTypes, ct)
                        .ConfigureAwait(false);
                    structTypesToDoList = await LoadBaseStructureDataTypesAsync(
                        load,
                        serverStructTypes,
                        ct)
                        .ConfigureAwait(false);
                }
                catch (DataTypeNotFoundException dtnfex)
                {
                    m_logger.DataTypeNotFound(dtnfex.Message);
                    foreach (ExpandedNodeId nodeId in dtnfex.NodeIds.ToList())
                    {
                        // add missing types to list
                        INode? dataTypeNode = await m_complexTypeResolver.FindAsync(nodeId, ct)
                            .ConfigureAwait(false);
                        if (dataTypeNode != null)
                        {
                            await AddEnumerationOrStructureTypeAsync(
                                    dataTypeNode,
                                    serverEnumTypes,
                                    serverStructTypes,
                                    ct)
                                .ConfigureAwait(false);
                            repeatDataTypeLoad = true;
                        }
                        else
                        {
                            m_logger.DataTypeNotFoundById(nodeId);
                        }
                    }
                }
            } while (repeatDataTypeLoad);

            // all types loaded
            if (enumTypesToDoList.Count == 0 && structTypesToDoList.Count == 0)
            {
                return true;
            }

            // Provide some diagnostics so users understand why types could not be serialized.
            if (enumTypesToDoList.Count > 0)
            {
                m_logger.EnumTypesNotLoaded(enumTypesToDoList.Count);
                if (enumTypesToDoList.Count < 10 && m_logger.IsEnabled(LogLevel.Information))
                {
                    m_logger.MissingEnumTypes(string.Join(", ", enumTypesToDoList.Select(e => e.BrowseName)));
                }
            }
            if (structTypesToDoList.Count > 0)
            {
                m_logger.StructureTypesNotLoaded(structTypesToDoList.Count);
                if (structTypesToDoList.Count < 10 && m_logger.IsEnabled(LogLevel.Information))
                {
                    m_logger.MissingStructureTypes(string.Join(", ", structTypesToDoList.Select(e => e.BrowseName)));
                }
            }
            return false;
        }

        /// <summary>
        /// Load all custom types with DataTypeDefinition into the type factory.
        /// </summary>
        /// <returns>true if all types were loaded, false otherwise</returns>
        private async Task<IList<INode>> LoadBaseEnumDataTypesAsync(
            IList<INode> serverEnumTypes,
            CancellationToken ct = default)
        {
            // strip known types
            serverEnumTypes = RemoveKnownTypes(serverEnumTypes);

            // add new enum Types for all namespaces
            var enumTypesToDoList = new List<INode>();
            int namespaceCount = m_complexTypeResolver.NamespaceUris.Count;

            // create enumeration types for all namespaces
            for (uint i = 0; i < namespaceCount; i++)
            {
                IComplexTypeBuilder? complexTypeBuilder = null;
                var enumTypes = serverEnumTypes.Where(node => node.NodeId.NamespaceIndex == i)
                    .ToList();
                if (enumTypes.Count != 0)
                {
                    if (complexTypeBuilder == null)
                    {
                        string? targetNamespace = m_complexTypeResolver.NamespaceUris.GetString(i);
                        // GetString returns null only for unknown indexes; namespace index i
                        // is iterated over the live NamespaceUris collection so a registered
                        // namespace always exists at this index.
                        complexTypeBuilder = m_complexTypeBuilderFactory.Create(
                            targetNamespace!,
                            (int)i);
                    }
                    foreach (INode enumType in enumTypes)
                    {
                        IEnumeratedType? newType = await AddEnumTypeAsync(
                            complexTypeBuilder,
                            enumType as DataTypeNode,
                            ct)
                            .ConfigureAwait(false);
                        if (newType != null)
                        {
                            // match namespace and add to type factory
                            AddEncodeableType(enumType.NodeId, newType);
                        }
                        else
                        {
                            enumTypesToDoList.Add(enumType);
                        }
                    }
                }
            }

            // all types loaded, return remaining
            return enumTypesToDoList;
        }

        /// <summary>
        /// Load all structure custom types with DataTypeDefinition into the type factory.
        /// </summary>
        /// <returns>true if all types were loaded, false otherwise</returns>
        private async Task<IList<INode>> LoadBaseStructureDataTypesAsync(
            TypeLoad load,
            IList<INode> serverStructTypes,
            CancellationToken ct = default)
        {
            // strip known types
            serverStructTypes = RemoveKnownTypes(serverStructTypes);

            // add new enum Types for all namespaces
            int namespaceCount = m_complexTypeResolver.NamespaceUris.Count;

            bool retryAddStructType;
            var structTypesToDoList = new List<INode>();
            IList<INode> structTypesWorkList = serverStructTypes;

            // create structured types for all namespaces
            int loopCounter = 0;
            do
            {
                loopCounter++;
                retryAddStructType = false;
                for (uint i = 0; i < namespaceCount; i++)
                {
                    IComplexTypeBuilder? complexTypeBuilder = null;
                    var structTypes = structTypesWorkList.Where(
                        node => node.NodeId.NamespaceIndex == i).ToList();
                    if (structTypes.Count != 0)
                    {
                        if (complexTypeBuilder == null)
                        {
                            string? targetNamespace = m_complexTypeResolver.NamespaceUris
                                .GetString(i);
                            // GetString returns null only for unknown indexes; namespace index i
                            // iterates over the live NamespaceUris collection so a registered
                            // namespace always exists at this index.
                            complexTypeBuilder = m_complexTypeBuilderFactory.Create(
                                targetNamespace!,
                                (int)i);
                        }
                        foreach (INode? structType in structTypes)
                        {
                            IType? newType = null;
                            if (structType is not DataTypeNode dataTypeNode ||
                                dataTypeNode.IsAbstract)
                            {
                                continue;
                            }

                            StructureDefinition? structureDefinition = GetStructureDefinition(
                                dataTypeNode);
                            if (structureDefinition != null)
                            {
                                List<ExpandedNodeId>? missingTypeIds;
                                (newType, missingTypeIds) = await BuildAndRegisterTypeAsync(
                                        load,
                                        complexTypeBuilder,
                                        dataTypeNode,
                                        structureDefinition,
                                        structType.NodeId,
                                        dictionary: null,
                                        ct)
                                    .ConfigureAwait(false);
                                try
                                {
                                    if (!load.Exact && missingTypeIds?.Count > 0)
                                    {
                                        var missingTypeIdsFromWorkList
                                            = new List<ExpandedNodeId>();
                                        foreach (ExpandedNodeId missingTypeId in missingTypeIds)
                                        {
                                            INode? typeMatch = structTypesWorkList
                                                .FirstOrDefault(n =>
                                                    n.NodeId == missingTypeId);
                                            if (typeMatch == null)
                                            {
                                                missingTypeIdsFromWorkList.Add(missingTypeId);
                                            }
                                        }
                                        foreach (ExpandedNodeId id in missingTypeIdsFromWorkList)
                                        {
                                            if (!structTypesToDoList.Any(n => n.NodeId == id))
                                            {
                                                INode? todo = await m_complexTypeResolver.FindAsync(id, ct)
                                                        .ConfigureAwait(false);
                                                if (todo != null)
                                                {
                                                    structTypesToDoList.Add(todo);
                                                    retryAddStructType = true;
                                                }
                                            }
                                            else
                                            {
                                                retryAddStructType = true;
                                            }
                                        }
                                    }
                                }
                                catch (DataTypeNotSupportedException)
                                {
                                    m_logger.SkipTypeNotSupported(dataTypeNode.BrowseName.Name);
                                }
                                catch (Exception ex) when (ex is not UnstableTypeDiscoveryException
                                    and not OperationCanceledException)
                                {
                                    // Retry the missing dependency on the next pass.
                                    retryAddStructType = true;
                                }
                            }

                            if (newType == null)
                            {
                                if (structureDefinition != null)
                                {
                                    structTypesToDoList.Add(structType);
                                    retryAddStructType = true;
                                }
                                else if (await IsOptionSetSubtypeAsync(structType.NodeId, ct)
                                    .ConfigureAwait(false))
                                {
                                    // Concrete Structure-backed sub-type of the
                                    // abstract OptionSet DataType. The wire
                                    // format is the inherited Value/ValidBits
                                    // ByteStrings; field semantics come from an
                                    // EnumDefinition or the OptionSetValues
                                    // property.
                                    try
                                    {
                                        (newType, _) = await BuildAndRegisterTypeAsync(
                                                load,
                                                complexTypeBuilder,
                                                dataTypeNode,
                                                null,
                                                structType.NodeId,
                                                dictionary: null,
                                                ct)
                                            .ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (!load.Exact &&
                                        ex is NotSupportedException or DataTypeNotSupportedException)
                                    {
                                        // a type the builder cannot create must not abort
                                        // the load of the other types of the batch. Other
                                        // failures (for example of the resolver) propagate.
                                        m_logger.SkipTypeNotSupportedException(
                                            ex,
                                            dataTypeNode.BrowseName.Name);
                                        continue;
                                    }
                                    if (newType == null)
                                    {
                                        m_logger.SkipOptionSetSubType(dataTypeNode.BrowseName.Name);
                                    }
                                }
                                else
                                {
                                    // A non-abstract Structure subtype without a valid
                                    // DataTypeDefinition cannot be materialized by this path.
                                    // Skip silently so the overall load is not marked as failed
                                    // when the server exposes such unresolvable types.
                                    m_logger.SkipTypeNoDataTypeDefinition(dataTypeNode.BrowseName.Name);
                                }
                            }
                        }
                    }
                }
                // due to type dependencies, retry missing types until there is no more progress
                if (retryAddStructType &&
                    structTypesWorkList.Count != structTypesToDoList.Count &&
                    loopCounter < MaxLoopCount)
                {
                    structTypesWorkList = structTypesToDoList;
                    structTypesToDoList = [];
                }
                else
                {
                    break;
                }
            } while (retryAddStructType);

            // all types loaded
            return structTypesToDoList;
        }

        /// <summary>
        /// Return the structure definition from a DataTypeDefinition
        /// </summary>
        private static StructureDefinition? GetStructureDefinition(DataTypeNode dataTypeNode)
        {
            if (dataTypeNode.DataTypeDefinition.TryGetValue(
                out StructureDefinition? structureDefinition))
            {
                // Validate the DataTypeDefinition structure,
                // but not if the type is supported
                // TryGetValue<T> returning true implies structureDefinition is non-null
                // but its signature lacks [NotNullWhen(true)].
                if (structureDefinition!.Fields.IsNull ||
                    structureDefinition.BaseDataType.IsNull ||
                    structureDefinition.BinaryEncodingId.IsNull)
                {
                    return null;
                }
                // Validate the structure according to Part3, Table 36
                foreach (StructureField field in structureDefinition.Fields)
                {
                    // validate if the DataTypeDefinition is correctly
                    // filled out, some servers don't do it yet...
                    if (field.BinaryEncodingId.IsNull ||
                        field.DataType.IsNull ||
                        field.TypeId.IsNull ||
                        field.Name == null)
                    {
                        return null;
                    }
                    if (field.ValueRank is not (ValueRanks.Scalar or >= ValueRanks.OneDimension))
                    {
                        return null;
                    }
                }
                return structureDefinition;
            }
            return null;
        }

        /// <summary>
        /// Helper to ensure the expanded nodeId contains a valid namespaceUri.
        /// </summary>
        /// <param name="expandedNodeId">The expanded nodeId.</param>
        /// <returns>The normalized expanded nodeId.</returns>
        private ExpandedNodeId NormalizeExpandedNodeId(ExpandedNodeId expandedNodeId)
        {
            var nodeId = ExpandedNodeId.ToNodeId(
                expandedNodeId,
                m_complexTypeResolver.NamespaceUris);
            return NodeId.ToExpandedNodeId(nodeId, m_complexTypeResolver.NamespaceUris);
        }

        /// <summary>
        /// Add data type to enumeration or structure base type list depending on supertype.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async Task AddEnumerationOrStructureTypeAsync(
            INode dataTypeNode,
            IList<INode> serverEnumTypes,
            IList<INode> serverStructTypes,
            CancellationToken ct = default)
        {
            var id = ExpandedNodeId.ToNodeId(
                dataTypeNode.NodeId,
                m_complexTypeResolver.NamespaceUris);
            NodeId baseType = await FindBaseTypeAsync(id, ct).ConfigureAwait(false);
            if (baseType == DataTypeIds.Enumeration)
            {
                serverEnumTypes.Insert(0, dataTypeNode);
            }
            else if (baseType == DataTypeIds.Structure)
            {
                serverStructTypes.Insert(0, dataTypeNode);
            }
        }

        private async Task<NodeId> FindBaseTypeAsync(
            NodeId id, CancellationToken ct, DiscoveryBudget? discovery = null)
        {
            NodeId superType = id;
            int iterations = 0;
            while (true)
            {
                // bound the walk: a cyclic HasSubtype chain from the server must not spin forever.
                if (iterations++ >= MaxSuperTypes)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNodeIdInvalid,
                        $"SuperType hierarchy of {id} is too deep or cyclic.");
                }
                ct.ThrowIfCancellationRequested();
                superType = await m_complexTypeResolver.FindSuperTypeAsync(superType, ct)
                    .ConfigureAwait(false);
                if (superType.IsNull)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNodeIdInvalid,
                        $"SuperType for {id} not found.");
                }
                if (TypeInfo.GetBuiltInType(superType) != BuiltInType.Null)
                {
                    return superType;
                }
                ChargeCustomAncestor(discovery, id, superType);
            }
        }

        private void ChargeCustomAncestor(DiscoveryBudget? discovery, NodeId id, NodeId superType)
        {
            if (discovery != null && (superType.NamespaceIndex != 0 || GetKnownFieldType(superType) == null))
            {
                // A registered custom codec does not supply the server's HasSubtype edge.
                discovery.ChargeAncestor(id, superType);
            }
        }

        /// <summary>
        /// Remove all known types in the type factory from a list of DataType nodes.
        /// </summary>
        private List<INode> RemoveKnownTypes(IList<INode> nodeList)
        {
            return [.. nodeList.Where(node => GetSystemType(node.NodeId) == null).Distinct()];
        }

        /// <summary>
        /// Get the factory system type for an expanded node id.
        /// </summary>
        private IType? GetSystemType(ExpandedNodeId nodeId)
        {
            if (!nodeId.IsAbsolute)
            {
                nodeId = NormalizeExpandedNodeId(nodeId);
            }

            // TODO: get everything including system types.
            // return TypeInfo.GetSystemType(nodeId, m_complexTypeResolver.FactoryBuilder);

            if (m_complexTypeResolver.FactoryBuilder.TryGetType(nodeId, out IType? type))
            {
                return type;
            }
            return null;
        }

        /// <summary>
        /// Add an enum type defined in a binary schema dictionary.
        /// </summary>
        private async Task AddEnumTypesAsync(
            IComplexTypeBuilder complexTypeBuilder,
            Dictionary<XmlQualifiedName, NodeId> typeDictionary,
            IList<Schema.Binary.TypeDescription> enumList,
            IList<INode> allEnumerationTypes,
            IList<INode> enumerationTypes,
            DiscoveryBudget? discovery,
            CancellationToken ct = default)
        {
            foreach (Schema.Binary.TypeDescription item in enumList)
            {
                IType? newType = null;
                DataTypeNode? enumDescription = null;
                var enumType =
                    enumerationTypes.FirstOrDefault(node =>
                        node.BrowseName.Name == item.Name &&
                        (
                            node.BrowseName.NamespaceIndex == complexTypeBuilder
                                .TargetNamespaceIndex ||
                            complexTypeBuilder.TargetNamespaceIndex == -1)
                    ) as DataTypeNode;
                if (enumType != null)
                {
                    discovery?.Charge(enumType.NodeId);
                    enumDescription = enumType;

                    // try dictionary enum definition
                    if (item is Schema.Binary.EnumeratedType enumeratedObject)
                    {
                        // 1. use Dictionary entry
                        // EnumeratedType.Name is nullable on the imported schema; valid OPC UA
                        // enumerated types always carry a name.
                        var enumDefinition = enumeratedObject.ToEnumDefinition(
                            enumeratedObject.Name!);

                        if (enumDefinition != null)
                        {
                            // Add EnumDefinition to cache
                            AddDataTypeDefinitionToCache(
                                enumType.NodeId,
                                enumType.BrowseName,
                                enumDefinition);

                            newType = complexTypeBuilder.AddEnumType(
                                QualifiedName.From(enumeratedObject.Name!),
                                enumDefinition);
                        }
                    }
                    if (newType == null)
                    {
                        // 2. use node cache
                        var dataTypeNode =
                            await m_complexTypeResolver.FindAsync(enumType.NodeId, ct)
                                .ConfigureAwait(false) as
                            DataTypeNode;
                        newType = await AddEnumTypeAsync(complexTypeBuilder, dataTypeNode, ct)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    enumDescription =
                        allEnumerationTypes.FirstOrDefault(node =>
                            node.BrowseName.Name == item.Name &&
                            (
                                node.BrowseName.NamespaceIndex == complexTypeBuilder
                                    .TargetNamespaceIndex ||
                                complexTypeBuilder.TargetNamespaceIndex == -1)
                        ) as DataTypeNode;
                }
                if (enumDescription != null)
                {
                    var qName = new XmlQualifiedName(item.Name, complexTypeBuilder.TargetNamespace);
                    typeDictionary[qName] = enumDescription.NodeId;
                }
                if (newType != null)
                {
                    // match namespace and add to type factory
                    AddEncodeableType(enumType?.NodeId ?? default, newType);
                }
            }
        }

        /// <summary>
        /// Helper to add new type with absolute ExpandedNodeId.
        /// </summary>
        private void AddEncodeableType(ExpandedNodeId nodeId, IType type)
        {
            if (nodeId.IsNull || type == null)
            {
                return;
            }

            ExpandedNodeId internalNodeId = NormalizeExpandedNodeId(nodeId);
            m_logger.AddingType(type.XmlName, internalNodeId);

            switch (type)
            {
                case IEncodeableType encodeableType:
                    m_complexTypeResolver.FactoryBuilder.AddEncodeableType(
                        internalNodeId,
                        encodeableType);
                    break;
                case IEnumeratedType enumeratedType:
                    m_complexTypeResolver.FactoryBuilder.AddEnumeratedType(
                        internalNodeId,
                        enumeratedType);
                    break;
            }
        }

        /// <summary>
        /// Add an enum type defined in a DataType node.
        /// </summary>
        private async Task<IEnumeratedType?> AddEnumTypeAsync(
            IComplexTypeBuilder complexTypeBuilder,
            DataTypeNode? enumTypeNode,
            CancellationToken ct = default)
        {
            IEnumeratedType? newType = null;
            if (enumTypeNode != null)
            {
                QualifiedName name = enumTypeNode.BrowseName;

                // 1. use DataTypeDefinition
                if (DisableDataTypeDefinition ||
                    !enumTypeNode.DataTypeDefinition.TryGetValue(
                        out EnumDefinition? enumDefinition))
                {
                    // browse for EnumFields or EnumStrings property
                    Variant enumTypeArray = await m_complexTypeResolver
                        .GetEnumTypeArrayAsync(enumTypeNode.NodeId, ct)
                        .ConfigureAwait(false);
                    if (enumTypeArray.TryGetValue(out ArrayOf<ExtensionObject> extensionObject))
                    {
                        // 2. use EnumValues
                        // QualifiedName.Name is nullable but the enum type was resolved by
                        // browse name and always carries a non-null Name here.
                        enumDefinition = extensionObject.ToEnumDefinition(name.Name!);
                    }
                    else if (enumTypeArray.TryGetValue(out ArrayOf<LocalizedText> localizedText))
                    {
                        // 3. use EnumStrings
                        // See note above: name.Name is required.
                        enumDefinition = localizedText.ToEnumDefinition(name.Name!);
                    }
                    else
                    {
                        // 4. Give up
                        enumDefinition = null;
                    }
                }

                if (enumDefinition != null)
                {
                    // Add EnumDefinition to cache
                    AddDataTypeDefinitionToCache(
                        enumTypeNode.NodeId,
                        name,
                        enumDefinition);

                    newType = complexTypeBuilder.AddEnumType(name, enumDefinition);
                }
            }
            return newType;
        }

        /// <summary>
        /// Inputs for converting a legacy dictionary component with its current encoding.
        /// </summary>
        private sealed record DictionaryStructure(
            NodeId ComponentId,
            long Generation,
            ExpandedNodeId BinaryId,
            Schema.Binary.StructuredType Description,
            Dictionary<XmlQualifiedName, NodeId> Types);

        private StructureDefinition GetDictionaryDefinition(
            DictionaryStructure dictionary,
            DataTypeNode node,
            ExpandedNodeId binaryId)
        {
            if (!DisableDataTypeDefinition && GetStructureDefinition(node) is StructureDefinition definition)
            {
                return definition;
            }
            try
            {
                return dictionary.Description.ToStructureDefinition(
                    binaryId,
                    dictionary.Types,
                    m_complexTypeResolver.NamespaceUris,
                    node.NodeId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException
                and not DataTypeNotSupportedException)
            {
                // A malformed dictionary description only skips this component.
                throw new DataTypeNotSupportedException(node.NodeId, ex.Message, ex);
            }
        }

        /// <summary>
        /// Reload the work-list entry. A stable node without a usable definition can still
        /// be resolved by the normal dictionary fallback.
        /// </summary>
        private async ValueTask<(DataTypeNode? Node, StructureDefinition? Definition)> RefreshDefinitionAsync(
            ExpandedNodeId typeId,
            DictionaryStructure? dictionary,
            EncodingSnapshot encodings,
            CancellationToken ct)
        {
            if (dictionary != null)
            {
                (ExpandedNodeId currentId, ExpandedNodeId binaryId, DataTypeNode? node) = await m_complexTypeResolver
                    .BrowseTypeIdsForDictionaryComponentAsync(dictionary.ComponentId, ct).ConfigureAwait(false);
                if (currentId != typeId || node == null || !encodings.IsCurrent)
                {
                    return default;
                }
                ExpandedNodeId encoding = encodings.BinaryId.IsNull ? binaryId : encodings.BinaryId;
                return (node, GetDictionaryDefinition(dictionary, node, encoding));
            }

            if (await m_complexTypeResolver.FindAsync(typeId, ct).ConfigureAwait(false)
                is not DataTypeNode { IsAbstract: false } currentNode)
            {
                return default;
            }
            StructureDefinition? definition = GetStructureDefinition(currentNode);
            if (definition == null && !await IsOptionSetSubtypeAsync(typeId, ct).ConfigureAwait(false))
            {
                return default;
            }
            return (currentNode, definition);
        }

        /// <summary>
        /// Keep the definition, encoding IDs and field resolution in the same discovery generation.
        /// </summary>
        private async ValueTask<(IEncodeableType? Type, List<ExpandedNodeId>? MissingTypes)> BuildAndRegisterTypeAsync(
            TypeLoad load,
            IComplexTypeBuilder builder,
            DataTypeNode node,
            StructureDefinition? definition,
            ExpandedNodeId typeId,
            DictionaryStructure? dictionary,
            CancellationToken ct)
        {
            ExpandedNodeId normalizedId = dictionary != null ? typeId : NormalizeExpandedNodeId(typeId);
            long definitionGeneration = dictionary?.Generation ?? load.InitialGeneration;
            for (int attempt = 0; attempt < MaxDiscoveryAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                EncodingSnapshot encodings = await load.GetEncodingsAsync(typeId, ct).ConfigureAwait(false);
                if (!encodings.IsCurrent)
                {
                    continue;
                }

                // The work list can predate an invalidation even on this type's first attempt.
                if (encodings.Generation != definitionGeneration)
                {
                    (DataTypeNode? currentNode, definition) = await RefreshDefinitionAsync(
                        typeId, dictionary, encodings, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!encodings.IsCurrent)
                    {
                        continue;
                    }
                    if (currentNode == null)
                    {
                        return (null, null);
                    }
                    node = currentNode;
                }
                else if (dictionary != null)
                {
                    ExpandedNodeId encoding = encodings.BinaryId.IsNull ? dictionary.BinaryId : encodings.BinaryId;
                    definition = GetDictionaryDefinition(dictionary, node, encoding);
                }

                IEncodeableType? type;
                DataTypeDefinition? resolvedDefinition;
                List<ExpandedNodeId>? missingTypes = null;
                try
                {
                    if (definition != null)
                    {
                        (type, missingTypes, resolvedDefinition) = await AddStructuredTypeAsync(
                            builder, definition, node.BrowseName, normalizedId, encodings, load.Discovery, ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        (type, resolvedDefinition) = await AddOptionSetTypeAsync(
                            builder, node, normalizedId, encodings, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (!load.IsDiscoveryFailure(ex) &&
                    ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!encodings.IsCurrent)
                    {
                        continue;
                    }
                    if (load.Exact || dictionary != null || definition == null)
                    {
                        throw;
                    }
                    if (ex is DataTypeNotSupportedException)
                    {
                        m_logger.SkipTypeNotSupported(node.BrowseName.Name);
                    }
                    // A current structure can still have missing dependencies.
                    return (null, null);
                }

                if (!encodings.IsCurrent || ct.IsCancellationRequested)
                {
                    if (type != null && m_complexTypeBuilderFactory is IDiscardableTypeFactory factory)
                    {
                        factory.DiscardType(node.BrowseName, type);
                    }
                    ct.ThrowIfCancellationRequested();
                    continue;
                }
                if (type != null && resolvedDefinition != null)
                {
                    foreach (NodeId encodingId in encodings.Ids)
                    {
                        AddEncodeableType(encodingId, type);
                    }
                    AddEncodeableType(typeId, type);
                    AddDataTypeDefinitionToCache(node.NodeId, node.BrowseName, resolvedDefinition);
                    (m_complexTypeBuilderFactory as IDiscardableTypeFactory)?.CommitType(node.BrowseName, type);
                }
                return (type, missingTypes);
            }
            throw new UnstableTypeDiscoveryException();
        }

        /// <summary>
        /// Add an OptionSet type defined in a DataType node whose wire
        /// format is the inherited <c>Value</c>/<c>ValidBits</c>
        /// ByteStrings of the abstract <c>OptionSet</c> DataType.
        /// </summary>
        private async Task<(IEncodeableType? Type, EnumDefinition? Definition)> AddOptionSetTypeAsync(
            IComplexTypeBuilder complexTypeBuilder,
            DataTypeNode dataTypeNode,
            ExpandedNodeId typeId,
            EncodingSnapshot encodings,
            CancellationToken ct = default)
        {
            QualifiedName name = dataTypeNode.BrowseName;

            // 1. use DataTypeDefinition
            if (DisableDataTypeDefinition ||
                !dataTypeNode.DataTypeDefinition.TryGetValue(
                    out EnumDefinition? enumDefinition))
            {
                // 2. fall back to OptionSetValues property (LocalizedText[])
                Variant enumTypeArray = await m_complexTypeResolver
                    .GetEnumTypeArrayAsync(dataTypeNode.NodeId, ct)
                    .ConfigureAwait(false);
                if (enumTypeArray.TryGetValue(out ArrayOf<LocalizedText> localizedText))
                {
                    // QualifiedName.Name is nullable but the option-set type was resolved by
                    // browse name and always carries a non-null Name here.
                    enumDefinition = localizedText.ToEnumDefinition(name.Name!);
                }
                else
                {
                    enumDefinition = null;
                }
            }

            if (enumDefinition == null || !encodings.IsCurrent)
            {
                return default;
            }

            // Mark as OptionSet (bit positions rather than ordinal values).
            if (!enumDefinition.IsOptionSet)
            {
                enumDefinition = (EnumDefinition)enumDefinition.Clone();
                enumDefinition.IsOptionSet = true;
            }

            try
            {
                IEncodeableType optionSetType = complexTypeBuilder.AddOptionSetType(
                    name,
                    typeId,
                    encodings.BinaryId,
                    encodings.XmlId,
                    enumDefinition);
                return (optionSetType, enumDefinition);
            }
            catch
            {
                (m_complexTypeBuilderFactory as IDiscardableTypeFactory)?.DiscardType(name, null);
                throw;
            }
        }

        /// <summary>
        /// Returns <c>true</c> if <paramref name="dataTypeId"/> is a
        /// concrete sub-type of the abstract <c>OptionSet</c> DataType.
        /// </summary>
        private async Task<bool> IsOptionSetSubtypeAsync(
            ExpandedNodeId dataTypeId,
            CancellationToken ct)
        {
            var superType = ExpandedNodeId.ToNodeId(
                dataTypeId,
                m_complexTypeResolver.NamespaceUris);
            int iterations = 0;

            // bound the walk: a cyclic HasSubtype chain from the server must not spin forever.
            while (!superType.IsNull && iterations++ < MaxSuperTypes)
            {
                ct.ThrowIfCancellationRequested();
                superType = await m_complexTypeResolver
                    .FindSuperTypeAsync(superType, ct)
                    .ConfigureAwait(false);
                if (superType == DataTypeIds.OptionSet)
                {
                    return true;
                }
                if (superType == DataTypeIds.Structure ||
                    superType == DataTypeIds.Enumeration ||
                    TypeInfo.GetBuiltInType(superType) != BuiltInType.Null)
                {
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// Add structured type to assembly with StructureDefinition.
        /// </summary>
        private async Task<(
            IEncodeableType? Type,
            List<ExpandedNodeId>? MissingTypes,
            StructureDefinition Definition
        )> AddStructuredTypeAsync(
            IComplexTypeBuilder complexTypeBuilder,
            StructureDefinition structureDefinition,
            QualifiedName typeName,
            ExpandedNodeId complexTypeId,
            EncodingSnapshot encodings,
            DiscoveryBudget? discovery,
            CancellationToken ct = default)
        {
            // init missing type list
            List<ExpandedNodeId>? missingTypes = null;

            var localDataTypeId = ExpandedNodeId.ToNodeId(
                complexTypeId,
                m_complexTypeResolver.NamespaceUris);
            bool allowSubTypes = IsAllowSubTypes(structureDefinition);

            // field types are resolved to their built-in super types on copies of the
            // fields: the declared definition is owned by the (cached) DataType node.
            ArrayOf<StructureField> declaredFields = structureDefinition.Fields;
            var resolvedFields = new StructureField[declaredFields.Count];
            bool fieldsResolved = false;

            // OPC 10000-6 5.2.7: the EncodingMask has one bit per optional field,
            // so a structure with more than 32 optional fields cannot be encoded.
            if (structureDefinition.StructureType == StructureType.StructureWithOptionalFields)
            {
                int optionalFields = 0;
                foreach (StructureField field in declaredFields)
                {
                    if (field.IsOptional &&
                        ++optionalFields > Encoders.StructureWithOptionalFields.MaxOptionalFields)
                    {
                        throw new DataTypeNotSupportedException(
                            complexTypeId,
                            "The structure definition has more than " +
                            $"{Encoders.StructureWithOptionalFields.MaxOptionalFields} optional fields.");
                    }
                }
            }

            // check all types
            var typeList = new List<IType?>();
            for (int ii = 0; ii < declaredFields.Count; ii++)
            {
                if (string.IsNullOrEmpty(declaredFields[ii].Name))
                {
                    // the type builders need a name for every field; skip only this type.
                    throw new DataTypeNotSupportedException(
                        complexTypeId,
                        "The structure definition contains a field without a name.");
                }

                var field = (StructureField)declaredFields[ii].Clone();
                resolvedFields[ii] = field;
                IType? fieldType = await GetFieldTypeAsync(field, allowSubTypes, localDataTypeId, discovery, ct)
                    .ConfigureAwait(false);
                fieldsResolved |= field.DataType != declaredFields[ii].DataType;
                if (fieldType?.Type == null &&
                    !IsRecursiveDataType(localDataTypeId, field.DataType))
                {
                    if (missingTypes == null)
                    {
                        missingTypes = [field.DataType];
                    }
                    else if (!missingTypes.Contains(field.DataType))
                    {
                        missingTypes.Add(field.DataType);
                    }
                }
                else
                {
                    typeList.Add(fieldType);
                }
            }

            // Reflection.Emit cannot redefine a type in the same module. Discard stale field
            // resolution before touching the builder or the definition cache.
            if (missingTypes != null || !encodings.IsCurrent)
            {
                return (null, missingTypes, structureDefinition);
            }

            if (fieldsResolved)
            {
                // the generated type (and its cached definition) uses the resolved field types.
                structureDefinition = (StructureDefinition)structureDefinition.Clone();
                structureDefinition.Fields = resolvedFields;
            }

            try
            {
                IEncodeableType type = EmitStructure(
                    complexTypeBuilder,
                    structureDefinition,
                    typeName,
                    complexTypeId,
                    encodings,
                    typeList,
                    allowSubTypes);
                return (type, missingTypes, structureDefinition);
            }
            catch
            {
                // DefineType can reserve the name even if the builder never returns a type.
                (m_complexTypeBuilderFactory as IDiscardableTypeFactory)?.DiscardType(typeName, null);
                throw;
            }
        }

        private IEncodeableType EmitStructure(
            IComplexTypeBuilder complexTypeBuilder,
            StructureDefinition structureDefinition,
            QualifiedName typeName,
            ExpandedNodeId complexTypeId,
            EncodingSnapshot encodings,
            List<IType?> typeList,
            bool allowSubTypes)
        {
            IComplexTypeFieldBuilder fieldBuilder = complexTypeBuilder.AddStructuredType(typeName, structureDefinition);

            fieldBuilder.AddTypeIdAttribute(complexTypeId, encodings.BinaryId, encodings.XmlId);

            int order = 1;
            List<IType?>.Enumerator typeListEnumerator = typeList.GetEnumerator();
            foreach (StructureField field in structureDefinition.Fields)
            {
                _ = typeListEnumerator.MoveNext();

                // check for recursive data type:
                //    field has the same data type as the parent structure
                var nodeId = ExpandedNodeId.ToNodeId(
                    complexTypeId,
                    m_complexTypeResolver.NamespaceUris);
                bool isRecursiveDataType = IsRecursiveDataType(nodeId, field.DataType);
                if (isRecursiveDataType)
                {
                    fieldBuilder.AddField(
                        field,
                        fieldBuilder.GetStructureType(),
                        order,
                        allowSubTypes);
                }
                else
                {
                    fieldBuilder.AddField(
                        field,
                        typeListEnumerator.Current,
                        order,
                        allowSubTypes);
                }
                order++;
            }

            return fieldBuilder.CreateType();
        }

        private void AddDataTypeDefinitionToCache(
            NodeId typeId,
            QualifiedName browseName,
            DataTypeDefinition definition)
        {
            m_dataTypeDefinitionCache[typeId] = definition;
            m_dataTypeBrowseNameCache[typeId] = browseName;
        }

        private static bool IsAllowSubTypes(StructureDefinition structureDefinition)
        {
            switch (structureDefinition.StructureType)
            {
                case StructureType.UnionWithSubtypedValues:
                case StructureType.StructureWithSubtypedValues:
                    return true;
                case StructureType.Structure:
                case StructureType.StructureWithOptionalFields:
                case StructureType.Union:
                    return false;
                default:
                    Debug.Fail($"Unexpected StructureType {structureDefinition.StructureType}.");
                    return false;
            }
        }

        private async Task<bool> IsAbstractTypeAsync(
            NodeId fieldDataType,
            CancellationToken ct = default)
        {
            var dataTypeNode =
                await m_complexTypeResolver.FindAsync(fieldDataType, ct)
                    .ConfigureAwait(false) as DataTypeNode;
            return dataTypeNode?.IsAbstract == true;
        }

        private static bool IsRecursiveDataType(NodeId structureDataType, NodeId fieldDataType)
        {
            return fieldDataType.Equals(structureDataType);
        }

        private IType? GetKnownFieldType(NodeId dataType)
        {
            return dataType.NamespaceIndex == 0
                ? TypeInfo.GetSystemType(dataType, m_complexTypeResolver.FactoryBuilder)
                : GetSystemType(dataType);
        }

        /// <summary>
        /// Determine the type of a field in a StructureField definition.
        /// </summary>
        /// <exception cref="DataTypeNotSupportedException"></exception>
        private async Task<IType?> GetFieldTypeAsync(
            StructureField field,
            bool allowSubTypes,
            NodeId parent,
            DiscoveryBudget? discovery,
            CancellationToken ct = default)
        {
            if (field.ValueRank is not ValueRanks.Scalar and < ValueRanks.OneDimension)
            {
                throw new DataTypeNotSupportedException(
                    field.DataType,
                    $"The ValueRank {field.ValueRank} is not supported.");
            }

            IType? fieldType = GetKnownFieldType(field.DataType);

            if (fieldType == null)
            {
                if (discovery != null && field.DataType.IsNull)
                {
                    // A forward reference in a legacy dictionary has no ID to charge or browse until a retry.
                    return null;
                }
                // Dictionary components can supply modern definitions that the exact frontier never visited.
                discovery?.Charge(field.DataType, parent);
                NodeId superType = await GetBuiltInSuperTypeAsync(
                    field.DataType,
                    allowSubTypes,
                    field.IsOptional,
                    discovery,
                    ct)
                    .ConfigureAwait(false);
                if (!superType.IsNull)
                {
                    field.DataType = superType;
                    return await GetFieldTypeAsync(field, allowSubTypes, parent, discovery, ct).ConfigureAwait(false);
                }
                return null;
            }
            return fieldType;
        }

        /// <summary>
        /// Find superType for a datatype.
        /// </summary>
        /// <exception cref="DataTypeNotSupportedException"></exception>
        private async Task<NodeId> GetBuiltInSuperTypeAsync(
            NodeId dataType,
            bool allowSubTypes,
            bool isOptional,
            DiscoveryBudget? discovery,
            CancellationToken ct = default)
        {
            int iterations = 0;
            NodeId superType = dataType;
            while (iterations++ < MaxSuperTypes)
            {
                superType = await m_complexTypeResolver.FindSuperTypeAsync(superType, ct)
                    .ConfigureAwait(false);
                if (superType.IsNull)
                {
                    return default;
                }
                if (superType.NamespaceIndex == 0)
                {
                    if (superType == DataTypeIds.Enumeration && dataType.NamespaceIndex == 0)
                    {
                        // enumerations of namespace 0 in a structure
                        // which are not in the type system are encoded as UInt32
                        return DataTypeIds.UInt32;
                    }
                    if (superType == DataTypeIds.Enumeration)
                    {
                        return default;
                    }
                    else if (superType == DataTypeIds.Structure)
                    {
                        // throw on invalid combinations of allowSubTypes, isOptional and abstract types
                        // in such case the encoding as ExtensionObject is undetermined and not specified
                        if ((dataType != DataTypeIds.Structure) &&
                            ((allowSubTypes && !isOptional) || !allowSubTypes) &&
                            await IsAbstractTypeAsync(dataType, ct).ConfigureAwait(false))
                        {
                            throw new DataTypeNotSupportedException(
                                "Invalid definition of a abstract subtype of a structure.");
                        }

                        if (allowSubTypes && isOptional)
                        {
                            return superType;
                        }
                        return default;
                    }
                    // end search if a valid BuiltInType is found. Treat type as opaque.
                    else if (superType.TryGetValue(out uint id) &&
                        id >= (uint)BuiltInType.Boolean &&
                        id <= (uint)BuiltInType.DiagnosticInfo)
                    {
                        return superType;
                    }
                    // no valid supertype found
                    else if (superType == DataTypeIds.BaseDataType)
                    {
                        break;
                    }
                }
                ChargeCustomAncestor(discovery, dataType, superType);
            }
            return default;
        }

        /// <summary>
        /// Split the dictionary types into a list of structures and enumerations.
        /// Sort the structures by dependencies, with structures with dependent
        /// types at the end of the list, so they can be added to the factory in order.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="ArgumentException"></exception>
        private static void SplitAndSortDictionary(
            DataDictionary dictionary,
            List<Schema.Binary.TypeDescription> structureList,
            List<Schema.Binary.TypeDescription> enumList)
        {
            if (dictionary.TypeDictionary == null)
            {
                throw new ArgumentException("Type dictionary in dictionary was not validated");
            }

            // TypeDictionary.Items is nullable on the imported XSD type but the validation
            // at the top of this method (TypeDictionary != null) guarantees we have items
            // to iterate; an empty type dictionary is filtered by the caller.
            foreach (Schema.Binary.TypeDescription item in dictionary.TypeDictionary.Items!)
            {
                if (item is Schema.Binary.StructuredType structuredObject)
                {
                    // StructuredType.Field and FieldType.TypeName are both nullable on the
                    // imported schema and a dictionary that failed validation is still used,
                    // so a structure without fields or a field without a type is tolerated here.
                    IEnumerable<Schema.Binary.FieldType> dependentFields =
                        (structuredObject.Field ?? [])
                        .Where(f =>
                            f.TypeName?.Namespace == dictionary.TypeDictionary.TargetNamespace);
                    if (!dependentFields.Any())
                    {
                        structureList.Insert(0, structuredObject);
                    }
                    else
                    {
                        structureList.Add(structuredObject);
                    }
                }
                else if (item is Schema.Binary.EnumeratedType)
                {
                    enumList.Add(item);
                }
                else if (item is Schema.Binary.OpaqueType)
                {
                    // no need to handle Opaque types
                }
                else
                {
                    throw ServiceResultException.Unexpected(
                        "Unexpected Type in binary schema: {0}.",
                        item.GetType().Name);
                }
            }
        }

        /// <summary>
        /// The IDs used for type attributes and factory registration belong to one discovery generation.
        /// </summary>
        internal readonly record struct EncodingSnapshot(
            ArrayOf<NodeId> Ids,
            ExpandedNodeId BinaryId,
            ExpandedNodeId XmlId,
            IComplexTypeLoadScope? Scope = null,
            long Generation = 0)
        {
            /// <summary>
            /// Whether the IDs are still valid after asynchronous field resolution.
            /// </summary>
            public bool IsCurrent => Scope == null || Scope.Generation == Generation;
        }

        /// <summary>
        /// Counts each type once, retaining the classification path separately from codec dependencies.
        /// </summary>
        internal sealed class DiscoveryBudget
        {
            /// <summary>
            /// Creates the budget for one exact load.
            /// </summary>
            internal DiscoveryBudget(int limit)
            {
                Limit = limit;
            }

            /// <summary>
            /// Maximum distinct types per load and maximum entries in the legacy dictionaries.
            /// </summary>
            internal int Limit { get; }

            /// <summary>
            /// Charges a root, field dependency or ancestor before allowing more discovery.
            /// Records the declared field identifier before normalization to a built-in wire type.
            /// </summary>
            internal void Charge(NodeId id, NodeId parent = default)
            {
                if (m_discovered.Add(id) && m_discovered.Count > Limit)
                {
                    throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                        "Too many DataTypes in the dependency closure.");
                }
                if (!parent.IsNull)
                {
                    AddEdge(m_fields ??= [], parent, id);
                }
            }

            /// <summary>
            /// Records custom ancestors so loading a parent of a cached field cannot bypass the limit.
            /// </summary>
            internal void ChargeAncestor(NodeId type, NodeId ancestor)
            {
                Charge(ancestor);
                AddEdge(m_ancestors ??= [], type, ancestor);
            }

            /// <summary>
            /// Returns the classification costs of this type and its fields, including unregistered aliases.
            /// </summary>
            internal ArrayOf<NodeId> GetClassificationDependencies(NodeId type)
            {
                HashSet<NodeId>? path = null;
                m_ancestors?.TryGetValue(type, out path);
                if (m_fields == null || !m_fields.TryGetValue(type, out HashSet<NodeId>? fields))
                {
                    return path == null ? [] : [.. path];
                }
                var dependencies = new HashSet<NodeId>(fields);
                if (path != null)
                {
                    dependencies.UnionWith(path);
                }
                foreach (NodeId field in fields)
                {
                    if (m_ancestors != null && m_ancestors.TryGetValue(field, out HashSet<NodeId>? ancestors))
                    {
                        dependencies.UnionWith(ancestors);
                    }
                }
                return [.. dependencies];
            }

            private static void AddEdge(Dictionary<NodeId, HashSet<NodeId>> edges, NodeId type, NodeId dependency)
            {
                if (!edges.TryGetValue(type, out HashSet<NodeId>? targets))
                {
                    targets = [];
                    edges.Add(type, targets);
                }
                targets.Add(dependency);
            }

            private readonly HashSet<NodeId> m_discovered = [];
            private Dictionary<NodeId, HashSet<NodeId>>? m_ancestors;
            private Dictionary<NodeId, HashSet<NodeId>>? m_fields;
        }

        /// <summary>
        /// Reuse encoding lookups across dependency retries and the dictionary fallback, but not across loads.
        /// </summary>
        private sealed class TypeLoad : IDisposable
        {
            public TypeLoad(IComplexTypeResolver resolver, DiscoveryBudget? discovery = null)
            {
                m_resolver = resolver;
                m_scope = (resolver as IComplexTypeLoadScopeProvider)?.BeginLoad();
                InitialGeneration = Generation;
                m_generation = InitialGeneration;
                Discovery = discovery;
            }

            /// <summary>
            /// The shared discovery budget for an exact load, or null for a full load.
            /// </summary>
            public DiscoveryBudget? Discovery { get; }

            public bool Exact => Discovery != null;

            public long InitialGeneration { get; }

            public long Generation => m_scope?.Generation ?? 0;

            public void Dispose()
            {
                m_scope?.Dispose();
            }

            /// <summary>
            /// Identifies failures that must not be retried or skipped as a single invalid component.
            /// </summary>
            public bool IsDiscoveryFailure(Exception exception)
            {
                return exception is UnstableTypeDiscoveryException ||
                    (Exact &&
                        exception is ServiceResultException error &&
                        error.StatusCode == StatusCodes.BadEncodingLimitsExceeded);
            }

            public async ValueTask PrefetchEncodingsAsync(List<INode> types, CancellationToken ct)
            {
                if (types.Count == 0)
                {
                    return;
                }
                if (m_scope != null && m_resolver is IComplexTypeLoadScopeProvider provider)
                {
                    await provider.PrefetchIncompleteEncodingsAsync(types, ct).ConfigureAwait(false);
                    return;
                }
                await PrefetchEncodingsCoreAsync(types, ct).ConfigureAwait(false);
            }

            public async ValueTask PrefetchDictionaryEncodingsAsync(IList<INode> types, CancellationToken ct)
            {
                if (types.Count == 0)
                {
                    return;
                }
                await PrefetchEncodingsCoreAsync(types, ct).ConfigureAwait(false);
            }

            public async ValueTask<EncodingSnapshot> GetEncodingsAsync(ExpandedNodeId typeId, CancellationToken ct)
            {
                var localId = ExpandedNodeId.ToNodeId(typeId, m_resolver.NamespaceUris);
                ExpandedNodeId key = localId.IsNull ? typeId : localId;
                long generation = RefreshGeneration();
                if (m_scope != null && m_encodings.TryGetValue(key, out EncodingSnapshot cached))
                {
                    return cached;
                }

                var (ids, binary, xml) = await m_resolver.BrowseForEncodingsAsync(typeId, s_supportedEncodings, ct)
                    .ConfigureAwait(false);
                var snapshot = new EncodingSnapshot(ids, binary, xml, m_scope, generation);
                if (m_scope != null && snapshot.IsCurrent)
                {
                    m_encodings.Add(key, snapshot);
                }
                return snapshot;
            }

            private async ValueTask PrefetchEncodingsCoreAsync(IList<INode> types, CancellationToken ct)
            {
                for (int attempt = 0; attempt < MaxDiscoveryAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    long generation = RefreshGeneration();
                    var typeIds = new List<ExpandedNodeId>(types.Count);
                    var keys = new List<ExpandedNodeId>(types.Count);
                    foreach (INode type in types)
                    {
                        var localId = ExpandedNodeId.ToNodeId(type.NodeId, m_resolver.NamespaceUris);
                        ExpandedNodeId key = localId.IsNull ? type.NodeId : localId;
                        if (m_scope != null && !m_prefetchedEncodings.Add(key))
                        {
                            continue;
                        }
                        typeIds.Add(type.NodeId);
                        keys.Add(key);
                    }
                    if (typeIds.Count == 0)
                    {
                        if (m_scope != null && m_scope.Generation != generation)
                        {
                            continue;
                        }
                        return;
                    }

                    try
                    {
                        _ = await m_resolver.BrowseForEncodingsAsync(
                            typeIds.ToArrayOf(),
                            s_supportedEncodings,
                            ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        if (m_scope != null)
                        {
                            foreach (ExpandedNodeId key in keys)
                            {
                                m_prefetchedEncodings.Remove(key);
                            }
                        }
                        throw;
                    }

                    if (m_scope == null || m_scope.Generation == generation)
                    {
                        return;
                    }
                }
                throw new UnstableTypeDiscoveryException();
            }

            private long RefreshGeneration()
            {
                long generation = Generation;
                if (generation != m_generation)
                {
                    m_encodings.Clear();
                    m_prefetchedEncodings.Clear();
                    m_generation = generation;
                }
                return generation;
            }

            private readonly IComplexTypeResolver m_resolver;
            private readonly IComplexTypeLoadScope? m_scope;
            private readonly Dictionary<ExpandedNodeId, EncodingSnapshot> m_encodings = [];
            private readonly HashSet<ExpandedNodeId> m_prefetchedEncodings = [];
            private long m_generation;
        }

        private readonly ILogger m_logger;
        private readonly IComplexTypeResolver m_complexTypeResolver;
        private readonly bool m_ownsResolver;
        private readonly IComplexTypeFactory m_complexTypeBuilderFactory;
        private readonly NodeIdDictionary<DataTypeDefinition> m_dataTypeDefinitionCache = [];
        private readonly NodeIdDictionary<QualifiedName> m_dataTypeBrowseNameCache = [];

        private static readonly string[] s_supportedEncodings =
        [
            BrowseNames.DefaultBinary,
            BrowseNames.DefaultXml
        ];
    }

    /// <summary>
    /// A type load could not obtain a stable result from the cache or resolver.
    /// </summary>
    internal sealed class UnstableTypeDiscoveryException() : ServiceResultException(
        StatusCodes.BadInvalidState,
        "The address space changed repeatedly during type discovery. Retry the type load.");

    /// <summary>
    /// Source-generated log messages for <see cref="ComplexTypeSystem"/>.
    /// </summary>
    internal static partial class ComplexTypeSystemLog
    {
        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 0, Level = LogLevel.Error,
            Message = "Failed to load the custom type {NodeId}.")]
        public static partial void FailedToLoadCustomType(
            this ILogger logger,
            Exception exception,
            ExpandedNodeId nodeId);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 1, Level = LogLevel.Error,
            Message = "Failed to load the custom type namespace {Namespace}.")]
        public static partial void FailedToLoadCustomTypeNamespace(
            this ILogger logger,
            Exception exception,
            string @namespace);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 2, Level = LogLevel.Error,
            Message = "Failed to load the custom types.")]
        public static partial void FailedToLoadCustomTypes(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 3, Level = LogLevel.Error,
            Message = "Skip the type definition of {DataType} because the data type node was not found.")]
        public static partial void SkipTypeDataTypeNodeNotFound(this ILogger logger, string? dataType);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 4, Level = LogLevel.Information,
            Message = "Skip the type definition of {DataType} because the type already exists.")]
        public static partial void SkipTypeAlreadyExists(this ILogger logger, string? dataType);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 5, Level = LogLevel.Error,
            Message = "Skipped the type definition of {DataType} because it is not supported.")]
        public static partial void SkipTypeNotSupported(this ILogger logger, string? dataType);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 6, Level = LogLevel.Error,
            Message = "Skip the type definition of {DataType}.")]
        public static partial void SkipTypeError(this ILogger logger, Exception exception, string? dataType);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 7, Level = LogLevel.Information,
            Message = "Skipped the type definition of {DataType} because it is not supported.")]
        public static partial void SkipTypeNotSupportedException(
            this ILogger logger,
            Exception exception,
            string? dataType);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 8, Level = LogLevel.Trace,
            Message = "Skipped the type definition of {DataType}, missing {MissingTypeIds}. Retry in next round.")]
        public static partial void SkipTypeMissingDependencies(
            this ILogger logger,
            string? dataType,
            string missingTypeIds);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 9, Level = LogLevel.Error,
            Message = "Unexpected error processing ditionary {DictionaryName}.")]
        public static partial void ProcessDictionaryError(
            this ILogger logger,
            Exception exception,
            string? dictionaryName);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 10, Level = LogLevel.Warning,
            Message = "Data type not found: {Message}")]
        public static partial void DataTypeNotFound(this ILogger logger, [SensitiveText] string message);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 11, Level = LogLevel.Warning,
            Message = "Datatype {NodeId} was not found.")]
        public static partial void DataTypeNotFoundById(this ILogger logger, ExpandedNodeId nodeId);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 12, Level = LogLevel.Warning,
            Message = "{TodoCount} enum types could not be loaded from the server.")]
        public static partial void EnumTypesNotLoaded(this ILogger logger, int todoCount);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 13, Level = LogLevel.Information,
            Message = "Missing enum types: {MissingEnumTypes}")]
        public static partial void MissingEnumTypes(this ILogger logger, string missingEnumTypes);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 14, Level = LogLevel.Warning,
            Message = "{TodoCount} structure types could not be loaded from the server.")]
        public static partial void StructureTypesNotLoaded(this ILogger logger, int todoCount);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 15, Level = LogLevel.Information,
            Message = "Missing structure types: {MissingStructureTypes}")]
        public static partial void MissingStructureTypes(this ILogger logger, string missingStructureTypes);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 16, Level = LogLevel.Information,
            Message = "Skipped OptionSet sub-type {DataType} because no EnumDefinition or " +
                "OptionSetValues property was found.")]
        public static partial void SkipOptionSetSubType(this ILogger logger, string? dataType);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 17, Level = LogLevel.Information,
            Message = "Skipped the type definition of {DataType} because no DataTypeDefinition is available.")]
        public static partial void SkipTypeNoDataTypeDefinition(this ILogger logger, string? dataType);

        [LoggerMessage(EventId = CoreSchemaEventIds.ComplexTypeSystem + 18, Level = LogLevel.Debug,
            Message = "Adding Type {DataType} as: {NodeId}")]
        public static partial void AddingType(
            this ILogger logger,
            XmlQualifiedName dataType,
            ExpandedNodeId nodeId);
    }
}
