// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Stores the type tree for a server.
    /// </summary>
    public partial class TypeTable : ITypeTable
    {
        /// <summary>
        /// Initializes the type table with default values.
        /// </summary>
        /// <param name="namespaceUris">The namespace URIs.</param>
        public TypeTable(NamespaceTable namespaceUris)
        {
            m_namespaceUris = namespaceUris;
        }

        /// <inheritdoc/>
        /// <param name="typeId">The type identifier.</param>
        public bool IsKnown(ExpandedNodeId typeId)
        {
            if (typeId.IsNull || typeId.ServerIndex != 0)
            {
                return false;
            }

            var localId = ExpandedNodeId.ToNodeId(typeId, m_namespaceUris);

            if (localId.IsNull)
            {
                return false;
            }

            lock (m_lock)
            {
                return m_nodes.ContainsKey(localId);
            }
        }

        /// <inheritdoc/>
        /// <param name="typeId">The type identifier.</param>
        public bool IsKnown(NodeId typeId)
        {
            if (typeId.IsNull)
            {
                return false;
            }

            lock (m_lock)
            {
                return m_nodes.ContainsKey(typeId);
            }
        }

        /// <inheritdoc/>
        /// <param name="typeId">The type identifier.</param>
        public NodeId FindSuperType(ExpandedNodeId typeId)
        {
            if (typeId.IsNull || typeId.ServerIndex != 0)
            {
                return NodeId.Null;
            }

            var localId = ExpandedNodeId.ToNodeId(typeId, m_namespaceUris);

            if (localId.IsNull)
            {
                return NodeId.Null;
            }

            lock (m_lock)
            {
                if (!m_nodes.TryGetValue(localId, out TypeInfo? typeInfo))
                {
                    return NodeId.Null;
                }

                if (typeInfo.SuperType != null)
                {
                    return typeInfo.SuperType.NodeId;
                }

                return NodeId.Null;
            }
        }

        /// <inheritdoc/>
        /// <param name="typeId">The type identifier.</param>
        public NodeId FindSuperType(NodeId typeId)
        {
            if (typeId.IsNull)
            {
                return NodeId.Null;
            }

            lock (m_lock)
            {
                if (!m_nodes.TryGetValue(typeId, out TypeInfo? typeInfo))
                {
                    return NodeId.Null;
                }

                if (typeInfo.SuperType != null)
                {
                    return typeInfo.SuperType.NodeId;
                }

                return NodeId.Null;
            }
        }

        /// <inheritdoc/>
        public Task<NodeId> FindSuperTypeAsync(ExpandedNodeId typeId, CancellationToken ct)
        {
            return Task.FromResult(FindSuperType(typeId));
        }

        /// <inheritdoc/>
        public Task<NodeId> FindSuperTypeAsync(NodeId typeId, CancellationToken ct)
        {
            return Task.FromResult(FindSuperType(typeId));
        }

        /// <inheritdoc/>
        /// <param name="typeId">The type identifier.</param>
        public ArrayOf<NodeId> FindSubTypes(ExpandedNodeId typeId)
        {
            var subtypes = new List<NodeId>();

            if (typeId.IsNull)
            {
                return subtypes;
            }

            var localId = ExpandedNodeId.ToNodeId(typeId, m_namespaceUris);

            if (localId.IsNull)
            {
                return subtypes;
            }

            lock (m_lock)
            {
                if (m_nodes.TryGetValue(localId, out TypeInfo? typeInfo))
                {
                    typeInfo.GetSubtypes(subtypes);
                }

                return subtypes;
            }
        }

        /// <inheritdoc/>
        /// <param name="subTypeId">The sub type identifier.</param>
        /// <param name="superTypeId">The super type identifier.</param>
        public bool IsTypeOf(ExpandedNodeId subTypeId, ExpandedNodeId superTypeId)
        {
            if (subTypeId.IsNull || subTypeId.ServerIndex != 0)
            {
                return false;
            }

            if (superTypeId.IsNull || superTypeId.ServerIndex != 0)
            {
                return false;
            }

            // check for exact match.
            if (subTypeId == superTypeId)
            {
                return true;
            }

            var startId = ExpandedNodeId.ToNodeId(subTypeId, m_namespaceUris);

            if (startId.IsNull)
            {
                return false;
            }

            var targetId = ExpandedNodeId.ToNodeId(superTypeId, m_namespaceUris);

            if (targetId.IsNull)
            {
                return false;
            }

            if (startId == targetId)
            {
                return true;
            }

            lock (m_lock)
            {
                if (!m_nodes.TryGetValue(startId, out TypeInfo? typeInfo))
                {
                    return false;
                }

                return typeInfo.IsTypeOf(targetId);
            }
        }

        /// <inheritdoc/>
        /// <param name="subTypeId">The sub type identifier.</param>
        /// <param name="superTypeId">The super type identifier.</param>
        public bool IsTypeOf(NodeId subTypeId, NodeId superTypeId)
        {
            // check for null.
            if (subTypeId.IsNull || superTypeId.IsNull)
            {
                return false;
            }

            // check for exact match.
            if (subTypeId == superTypeId)
            {
                return true;
            }

            lock (m_lock)
            {
                if (!m_nodes.TryGetValue(subTypeId, out TypeInfo? typeInfo))
                {
                    return false;
                }

                return typeInfo.IsTypeOf(superTypeId);
            }
        }

        /// <inheritdoc/>
        /// <param name="referenceTypeId">The reference type identifier.</param>
        public QualifiedName FindReferenceTypeName(NodeId referenceTypeId)
        {
            lock (m_lock)
            {
                if (!m_nodes.TryGetValue(referenceTypeId, out TypeInfo? typeInfo))
                {
                    return default;
                }

                return typeInfo.BrowseName;
            }
        }

        /// <inheritdoc/>
        /// <param name="browseName">The browse name.</param>
        public NodeId FindReferenceType(QualifiedName browseName)
        {
            // check for empty name.
            if (browseName.IsNull)
            {
                return default;
            }

            lock (m_lock)
            {
                if (!m_referenceTypes.TryGetValue(browseName, out TypeInfo? typeInfo))
                {
                    return default;
                }

                return typeInfo.NodeId;
            }
        }

        /// <inheritdoc/>
        /// <param name="encodingId">The encoding identifier.</param>
        /// <param name="datatypeId">The datatype identifier.</param>
        public bool IsEncodingOf(ExpandedNodeId encodingId, ExpandedNodeId datatypeId)
        {
            // check for invalid ids.
            if (encodingId.IsNull || datatypeId.IsNull)
            {
                return false;
            }

            var localId = ExpandedNodeId.ToNodeId(encodingId, m_namespaceUris);

            if (localId.IsNull)
            {
                return false;
            }

            var localTypeId = ExpandedNodeId.ToNodeId(datatypeId, m_namespaceUris);

            if (localTypeId.IsNull)
            {
                return false;
            }

            lock (m_lock)
            {
                // lookup the immediate basetype of the subtype.

                if (!m_encodings.TryGetValue(localId, out TypeInfo? typeInfo))
                {
                    return false;
                }

                // the encoding is a representation of the expected datatype id.
                if (localTypeId == typeInfo.NodeId)
                {
                    return true;
                }

                // check if the encoding is a representation of a subtype of the expected datatype id.
                TypeInfo? superTypeInfo = typeInfo.SuperType;

                while (superTypeInfo != null)
                {
                    if (!superTypeInfo.Deleted && superTypeInfo.NodeId == localTypeId)
                    {
                        return true;
                    }

                    superTypeInfo = superTypeInfo.SuperType;
                }

                // no match.
                return false;
            }
        }

        /// <inheritdoc/>
        /// <param name="expectedTypeId">The expected type identifier.</param>
        /// <param name="value">The extension object.</param>
        public bool IsEncodingFor(NodeId expectedTypeId, ExtensionObject value)
        {
            // no match on null values.
            if (value.IsNull)
            {
                return false;
            }

            // In-memory encodeable bodies carry their DataTypeId directly,
            // while decoded binary/xml bodies carry the encoding NodeId.
            // Accept the direct DataTypeId (or one of its subtypes) before
            // consulting the encoding map.
            if (IsTypeOf(value.TypeId, expectedTypeId))
            {
                return true;
            }

            // may still match if the extension type is an encoding for the expected type.
            if (IsEncodingOf(value.TypeId, expectedTypeId))
            {
                return true;
            }

            // no match.
            return false;
        }

        /// <inheritdoc/>
        /// <param name="expectedTypeId">The expected type identifier.</param>
        /// <param name="value">The value whose encoding is checked.</param>
        public bool IsEncodingFor(NodeId expectedTypeId, Variant value)
        {
            // null actual datatype matches nothing.
            if (value.IsNull)
            {
                return false;
            }

            // null expected datatype matches everything.
            if (expectedTypeId.IsNull)
            {
                return true;
            }

            // get the actual datatype.
            NodeId actualTypeId = Ua.TypeInfo.GetDataTypeId(value, m_namespaceUris);

            // value is valid if the expected datatype is same as or a supertype of the actual datatype
            // for example: expected datatype of 'Integer' matches an actual datatype of 'UInt32'.
            if (IsTypeOf(actualTypeId, expectedTypeId))
            {
                return true;
            }

            // allow matches non-structure values where the actual datatype is a supertype of the expected datatype.
            // for example: expected datatype of 'UtcTime' matches an actual datatype of 'DateTime'.
            if (actualTypeId != DataTypeIds.Structure)
            {
                return IsTypeOf(expectedTypeId, actualTypeId);
            }

            // for structure types must try to determine the subtype.

            if (value.TryGetValue(out ExtensionObject extension))
            {
                return IsEncodingFor(expectedTypeId, extension);
            }

            // every element in an array must match.

            if (value.TryGetValue(out ArrayOf<ExtensionObject> extensions))
            {
                for (int ii = 0; ii < extensions.Count; ii++)
                {
                    if (!IsEncodingFor(expectedTypeId, extensions.Span[ii]))
                    {
                        return false;
                    }
                }

                return true;
            }

            // can only get here if the value is an unrecognized data type.
            return false;
        }

        /// <inheritdoc/>
        /// <param name="encodingId">The encoding identifier.</param>
        public NodeId FindDataTypeId(ExpandedNodeId encodingId)
        {
            var localId = ExpandedNodeId.ToNodeId(encodingId, m_namespaceUris);

            if (localId.IsNull)
            {
                return NodeId.Null;
            }

            lock (m_lock)
            {
                if (!m_encodings.TryGetValue(localId, out TypeInfo? typeInfo))
                {
                    return NodeId.Null;
                }

                return typeInfo.NodeId;
            }
        }

        /// <inheritdoc/>
        /// <param name="encodingId">The encoding identifier.</param>
        public NodeId FindDataTypeId(NodeId encodingId)
        {
            lock (m_lock)
            {
                if (!m_encodings.TryGetValue(encodingId, out TypeInfo? typeInfo))
                {
                    return NodeId.Null;
                }

                return typeInfo.NodeId;
            }
        }

        /// <summary>
        /// Removes all types from the tree.
        /// </summary>
        public void Clear()
        {
            lock (m_lock)
            {
                EnsureMutable();
                EnsureWritableGraph();
                m_revision++;
                m_nodes.Clear();
                m_encodings.Clear();
                m_referenceTypes.Clear();
            }
        }

        /// <summary>
        /// Adds a node to the type table if it is a type and does not already exist. If it exists references are updated.
        /// </summary>
        /// <param name="node">The node.</param>
        /// <exception cref="ServiceResultException"></exception>
        public void Add(ILocalNode node)
        {
            // ignore null.
            if (node == null || node.NodeId.IsNull)
            {
                return;
            }

            // ignore non-types.
            if ((
                    (int)node.NodeClass &
                    (
                        (int)NodeClass.ObjectType |
                        (int)NodeClass.VariableType |
                        (int)NodeClass.ReferenceType |
                        (int)NodeClass.DataType)
                ) == 0)
            {
                return;
            }

            NodeId localsuperTypeId = default;

            // find the supertype.
            ExpandedNodeId superTypeId = node.References
                .FindTarget(ReferenceTypeIds.HasSubtype, true, false, null, 0);

            if (!superTypeId.IsNull)
            {
                localsuperTypeId = ExpandedNodeId.ToNodeId(superTypeId, m_namespaceUris);

                if (localsuperTypeId.IsNull)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadNodeIdInvalid,
                        "A valid supertype identifier is required.");
                }
            }

            lock (m_lock)
            {
                EnsureMutable();
                EnsureWritableGraph();
                // lookup the supertype.
                TypeInfo? superTypeInfo = null;

                if (!localsuperTypeId.IsNull &&
                    !m_nodes.TryGetValue(localsuperTypeId, out superTypeInfo))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadNodeIdInvalid,
                        "A valid supertype identifier is required.");
                }

                IList<IReference> encodings = node.References
                    .Find(ReferenceTypeIds.HasEncoding, false, false, null);
                for (int ii = 0; ii < encodings.Count; ii++)
                {
                    NodeId encodingId = ExpandedNodeId.ToNodeId(
                        encodings[ii].TargetId, m_namespaceUris);
                    if (m_encodings.TryGetValue(encodingId, out TypeInfo? encodingOwner) &&
                        encodingOwner.NodeId != node.NodeId &&
                        ShouldRejectCandidateConflict(encodingOwner.NodeId))
                    {
                        throw new InvalidOperationException(
                            $"Encoding '{encodingId}' cannot identify multiple data types.");
                    }
                }

                if (m_nodes.TryGetValue(node.NodeId, out TypeInfo? capturedType) &&
                    ShouldRejectCandidateConflict(node.NodeId))
                {
                    NodeId capturedSuperTypeId = capturedType.SuperType?.NodeId ?? NodeId.Null;
                    NodeId proposedSuperTypeId = superTypeInfo?.NodeId ?? NodeId.Null;
                    bool conflictingReferenceName =
                        ((int)node.NodeClass & (int)NodeClass.ReferenceType) != 0 &&
                        !capturedType.BrowseName.IsNull &&
                        capturedType.BrowseName != node.BrowseName;
                    if (capturedSuperTypeId != proposedSuperTypeId || conflictingReferenceName)
                    {
                        throw new InvalidOperationException(
                            $"Type '{node.NodeId}' cannot be redefined within a prepared candidate.");
                    }
                }

                // create the type info.
                TrackStagedRegistration(node.NodeId);
                m_revision++;
                if (!m_nodes.TryGetValue(node.NodeId, out TypeInfo? typeInfo))
                {
                    typeInfo = new TypeInfo();
                    m_nodes.Add(node.NodeId, typeInfo);
                    TrackCandidateType(node.NodeId);
                }
                TypeInfo? previousSuperType = typeInfo.SuperType;

                // update the info.
                typeInfo.NodeId = node.NodeId;
                typeInfo.SuperType = superTypeInfo;
                typeInfo.Deleted = false;
                typeInfo.IsBorrowed = false;
                typeInfo.RegistrationVersion = Interlocked.Increment(ref s_nextRegistrationVersion);

                // add to supertype.
                superTypeInfo?.AddSubType(typeInfo);
                if (!ReferenceEquals(previousSuperType, superTypeInfo))
                {
                    // re-parented: detach from the previous supertype (as AddSubtype does).
                    DetachFrom(previousSuperType, node.NodeId);
                }

                // remove the encodings.
                if (typeInfo.Encodings != null)
                {
                    foreach (NodeId encoding in typeInfo.Encodings)
                    {
                        m_encodings.Remove(encoding);
                    }
                }

                // any new encodings.
                if (encodings.Count > 0)
                {
                    typeInfo.Encodings = new NodeId[encodings.Count];

                    for (int ii = 0; ii < encodings.Count; ii++)
                    {
                        typeInfo.Encodings[ii] = ExpandedNodeId.ToNodeId(
                            encodings[ii].TargetId,
                            m_namespaceUris);
                        m_encodings[typeInfo.Encodings[ii]] = typeInfo;
                    }
                }

                // add reference type.
                if (((int)node.NodeClass & (int)NodeClass.ReferenceType) != 0)
                {
                    RemoveReferenceName(typeInfo);
                    typeInfo.BrowseName = node.BrowseName;

                    m_referenceTypes[node.BrowseName] = typeInfo;
                }
            }
        }

        /// <summary>
        /// Adds type to the table. A browse name is only required if it is a ReferenceType.
        /// </summary>
        /// <param name="subTypeId">The sub type identifier.</param>
        /// <param name="superTypeId">The super type identifier.</param>
        /// <remarks>
        /// Updates the any existing entry.
        /// </remarks>
        public void AddSubtype(NodeId subTypeId, NodeId superTypeId)
        {
            AddSubtype(subTypeId, superTypeId, default);
        }

        /// <summary>
        /// Adds type to the table. A browse name is only required if it is a ReferenceType.
        /// </summary>
        /// <param name="subTypeId">The sub type identifier.</param>
        /// <param name="superTypeId">The super type identifier.</param>
        /// <param name="browseName">Name of the browse.</param>
        /// <remarks>
        /// Updates the any existing entry.
        /// </remarks>
        public void AddReferenceSubtype(
            NodeId subTypeId,
            NodeId superTypeId,
            QualifiedName browseName)
        {
            AddSubtype(subTypeId, superTypeId, browseName);
        }

        /// <summary>
        /// Adds an encoding for an existing data type. Registering the
        /// same encoding again is a no-op that still succeeds.
        /// </summary>
        /// <param name="dataTypeId">The data type identifier.</param>
        /// <param name="encodingId">The encoding identifier.</param>
        public bool AddEncoding(NodeId dataTypeId, ExpandedNodeId encodingId)
        {
            var localId = ExpandedNodeId.ToNodeId(encodingId, m_namespaceUris);

            if (localId.IsNull)
            {
                return false;
            }

            lock (m_lock)
            {
                if (!m_nodes.TryGetValue(dataTypeId, out TypeInfo? typeInfo))
                {
                    return false;
                }
                if (m_encodings.TryGetValue(localId, out TypeInfo? encodingOwner) &&
                    encodingOwner.NodeId != dataTypeId &&
                    ShouldRejectCandidateConflict(encodingOwner.NodeId))
                {
                    throw new InvalidOperationException(
                        $"Encoding '{localId}' cannot identify multiple data types.");
                }

                if (typeInfo.Encodings is not null &&
                    System.Array.IndexOf(typeInfo.Encodings, localId) >= 0 &&
                    m_encodings.TryGetValue(localId, out TypeInfo? existing) &&
                    ReferenceEquals(existing, typeInfo))
                {
                    return true;
                }
                EnsureMutable();
                EnsureWritableGraph();
                TrackStagedRegistration(dataTypeId);
                typeInfo = m_nodes[dataTypeId];
                if (typeInfo.Encodings == null)
                {
                    typeInfo.Encodings = [localId];
                }
                else if (System.Array.IndexOf(typeInfo.Encodings, localId) < 0)
                {
                    var encodings = new NodeId[typeInfo.Encodings.Length + 1];
                    System.Array.Copy(typeInfo.Encodings, encodings, typeInfo.Encodings.Length);
                    encodings[^1] = localId;
                    typeInfo.Encodings = encodings;
                }

                m_revision++;
                m_encodings[localId] = typeInfo;
                return true;
            }
        }

        /// <summary>
        /// Adds type to the table. A browse name is only required if it is a ReferenceType.
        /// </summary>
        /// <param name="subTypeId">The sub type identifier.</param>
        /// <param name="superTypeId">The super type identifier.</param>
        /// <param name="browseName">Name of the browse.</param>
        /// <remarks>
        /// Updates the any existing entry.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        private void AddSubtype(NodeId subTypeId, NodeId superTypeId, QualifiedName browseName)
        {
            lock (m_lock)
            {
                EnsureMutable();
                EnsureWritableGraph();
                // lookup the supertype.
                TypeInfo? superTypeInfo = null;

                if (!superTypeId.IsNull &&
                    !m_nodes.TryGetValue(superTypeId, out superTypeInfo))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadNodeIdInvalid,
                        "A valid supertype identifier is required.");
                }

                if (ShouldRejectCandidateConflict(subTypeId) &&
                    m_nodes.TryGetValue(subTypeId, out TypeInfo? capturedType) &&
                    ((capturedType.SuperType?.NodeId ?? NodeId.Null) !=
                        (superTypeInfo?.NodeId ?? NodeId.Null) ||
                    (!browseName.IsNull && !capturedType.BrowseName.IsNull &&
                        capturedType.BrowseName != browseName)))
                {
                    throw new InvalidOperationException(
                        $"Type '{subTypeId}' cannot be redefined within a prepared candidate.");
                }

                // create the type info.
                TrackStagedRegistration(subTypeId);
                m_revision++;
                if (!m_nodes.TryGetValue(subTypeId, out TypeInfo? typeInfo))
                {
                    typeInfo = new TypeInfo();
                    m_nodes.Add(subTypeId, typeInfo);
                    TrackCandidateType(subTypeId);
                }
                TypeInfo? previousSuperType = typeInfo.SuperType;

                // update the info.
                typeInfo.NodeId = subTypeId;
                typeInfo.SuperType = superTypeInfo;
                typeInfo.Deleted = false;
                typeInfo.IsBorrowed = false;
                typeInfo.RegistrationVersion = Interlocked.Increment(ref s_nextRegistrationVersion);

                // add to supertype.
                superTypeInfo?.AddSubType(typeInfo);
                if (!ReferenceEquals(previousSuperType, superTypeInfo))
                {
                    DetachFrom(previousSuperType, subTypeId);
                }

                // remove the encodings.
                if (typeInfo.Encodings != null)
                {
                    foreach (NodeId encoding in typeInfo.Encodings)
                    {
                        m_encodings.Remove(encoding);
                    }
                    typeInfo.Encodings = null;
                }

                // add reference type.
                if (!browseName.IsNull)
                {
                    typeInfo.BrowseName = browseName;
                    m_referenceTypes[browseName] = typeInfo;
                }
            }
        }

        /// <summary>
        /// Removes a subtype.
        /// </summary>
        /// <param name="typeId">The type identifier.</param>
        public void Remove(ExpandedNodeId typeId)
        {
            if (typeId.IsNull || typeId.ServerIndex != 0)
            {
                return;
            }

            var localId = ExpandedNodeId.ToNodeId(typeId, m_namespaceUris);

            if (localId.IsNull)
            {
                return;
            }

            lock (m_lock)
            {
                // remove type.

                if (!m_nodes.ContainsKey(localId))
                {
                    return;
                }

                EnsureMutable();
                RemoveRegistration(localId);
            }
        }

        /// <summary>
        /// Gets the version of a type registration, or zero when it is absent.
        /// </summary>
        internal long GetRegistrationVersion(NodeId typeId)
        {
            if (typeId.IsNull)
            {
                return 0;
            }
            lock (m_lock)
            {
                return m_nodes.TryGetValue(typeId, out TypeInfo? typeInfo)
                    ? typeInfo.RegistrationVersion
                    : 0;
            }
        }

        /// <summary>
        /// Removes a captured registration unless publication currently reserves it.
        /// A later registration with the same identifier is left unchanged.
        /// </summary>
        /// <returns>False only when the captured registration is reserved by a publication.</returns>
        internal bool TryRemoveRegistration(NodeId typeId, long registrationVersion)
        {
            if (typeId.IsNull || registrationVersion == 0)
            {
                return true;
            }
            lock (m_lock)
            {
                if (!m_nodes.TryGetValue(typeId, out TypeInfo? typeInfo) ||
                    typeInfo.RegistrationVersion != registrationVersion)
                {
                    return true;
                }
                if (m_publicationPending)
                {
                    return false;
                }
                RemoveRegistration(typeId);
                return true;
            }
        }

        /// <summary>
        /// Removes a registration while the storage lock is held.
        /// </summary>
        private void RemoveRegistration(NodeId typeId)
        {
            // Keeps the captured serving version when a candidate removes and later re-adds a type.
            TrackStagedRegistration(typeId);
            EnsureWritableGraph();
            TypeInfo typeInfo = m_nodes[typeId];
            m_revision++;
            m_nodes.Remove(typeId);
            typeInfo.Deleted = true;
            if (typeInfo is { HasSubTypes: true, SuperType: { } superType })
            {
                // it still links its subtypes to its supertypes.
                superType.RemovedSubTypes++;
            }
            DetachFrom(typeInfo.SuperType, typeId);
            if (typeInfo.Encodings != null)
            {
                for (int ii = 0; ii < typeInfo.Encodings.Length; ii++)
                {
                    m_encodings.Remove(typeInfo.Encodings[ii]);
                }
            }
            RemoveReferenceName(typeInfo);
        }

        /// <summary>
        /// Removes the name of a ReferenceType, unless another type has taken it over.
        /// </summary>
        private void RemoveReferenceName(TypeInfo typeInfo)
        {
            if (!typeInfo.BrowseName.IsNull &&
                m_referenceTypes.TryGetValue(typeInfo.BrowseName, out TypeInfo? named) &&
                ReferenceEquals(named, typeInfo))
            {
                m_referenceTypes.Remove(typeInfo.BrowseName);
            }
        }

        /// <summary>
        /// Finds the supertype of a type that is about to be registered, and first adds the types its
        /// owner does not register: such a type leaves the table with the last one that derives from it.
        /// The table keeps the supertype until the registration has taken effect, so other changes in
        /// the meantime do not remove it.
        /// </summary>
        /// <param name="knownTypeId">The first supertype the table should know.</param>
        /// <param name="types">
        /// The types that lead from there to the supertype, each with the name of a ReferenceType, or
        /// null. Those the table knows stay as they are.
        /// </param>
        /// <param name="borrowed">
        /// Lets the table remove the supertype once it is disposed. Null for a type whose owner
        /// registers it.
        /// </param>
        /// <returns><c>false</c> when the table does not know <paramref name="knownTypeId"/>.</returns>
        internal bool TryBorrow(
            NodeId knownTypeId,
            IEnumerable<(NodeId TypeId, QualifiedName ReferenceTypeName)> types,
            out IDisposable? borrowed)
        {
            borrowed = null;
            lock (m_lock)
            {
                if (knownTypeId.IsNull || !m_nodes.ContainsKey(knownTypeId))
                {
                    return false;
                }
                NodeId superTypeId = knownTypeId;
                foreach ((NodeId typeId, QualifiedName browseName) in types)
                {
                    if (!m_nodes.ContainsKey(typeId))
                    {
                        AddSubtype(
                            typeId,
                            superTypeId,
                            browseName.IsNull || m_referenceTypes.ContainsKey(browseName) ? default : browseName);
                        m_nodes[typeId].IsBorrowed = true;
                    }
                    superTypeId = typeId;
                }
                if (m_nodes[superTypeId].IsBorrowed)
                {
                    borrowed = new BorrowedType(this, m_storage, superTypeId);
                }
                return true;
            }
        }

        /// <summary>
        /// Whether a type is in the table only because of <see cref="TryBorrow"/>. Its owner does not
        /// register it, and can have another supertype for it by now.
        /// </summary>
        internal bool IsBorrowed(NodeId typeId)
        {
            if (typeId.IsNull)
            {
                return false;
            }
            lock (m_lock)
            {
                return m_nodes.TryGetValue(typeId, out TypeInfo? typeInfo) && typeInfo.IsBorrowed;
            }
        }

        /// <summary>
        /// Whether a type is another one or a subtype of it, according to the types whose owners register
        /// them.
        /// </summary>
        /// <returns>
        /// <c>null</c> when the table does not know the type, or when that depends on the supertype of a
        /// type for which <see cref="IsBorrowed"/> is <c>true</c>.
        /// </returns>
        internal bool? IsOwnTypeOf(NodeId subTypeId, NodeId superTypeId)
        {
            if (subTypeId.IsNull || superTypeId.IsNull)
            {
                return false;
            }
            if (subTypeId == superTypeId)
            {
                return true;
            }
            lock (m_lock)
            {
                if (!m_nodes.TryGetValue(subTypeId, out TypeInfo? typeInfo))
                {
                    return null;
                }
                for (; typeInfo != null; typeInfo = typeInfo.SuperType)
                {
                    if (typeInfo.Deleted)
                    {
                        continue;
                    }
                    if (typeInfo.NodeId == superTypeId)
                    {
                        return true;
                    }
                    if (typeInfo.IsBorrowed)
                    {
                        return null;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Removes a type from the subtypes of a supertype while the storage lock is held.
        /// </summary>
        private void DetachFrom(TypeInfo? superType, NodeId typeId)
        {
            if (superType?.Unlink(typeId) is { } remaining)
            {
                RemoveUnusedBorrowed(remaining);
            }
        }

        private void RemoveUnusedBorrowed(TypeInfo typeInfo)
        {
            if (typeInfo is { IsBorrowed: true, Deleted: false, HasSubTypes: false } &&
                !m_storage.IsKept(typeInfo.NodeId))
            {
                RemoveRegistration(typeInfo.NodeId);
            }
        }

        /// <summary>
        /// Removes a type nothing keeps any more once no type derives from it. The table does not change
        /// while a publication reserves it, so the type is removed when the reservation ends.
        /// </summary>
        private void RemoveReleased(NodeId typeId)
        {
            if (m_publicationPending)
            {
                m_storage.Released.Add(typeId);
            }
            else if (m_nodes.TryGetValue(typeId, out TypeInfo? typeInfo))
            {
                RemoveUnusedBorrowed(typeInfo);
            }
        }

        /// <summary>
        /// Keeps a type of <see cref="TryBorrow"/> in the table until it is disposed.
        /// </summary>
        private sealed class BorrowedType : IDisposable
        {
            /// <summary>
            /// Keeps the type; the caller holds the storage lock.
            /// </summary>
            public BorrowedType(TypeTable table, Storage storage, NodeId typeId)
            {
                m_table = table;
                m_storage = storage;
                m_typeId = typeId;
                storage.Keep(typeId);
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_storage, null) is not { } storage)
                {
                    return;
                }
                lock (storage.Gate)
                {
                    storage.Release(m_typeId);
                }
                // a staging table can share the storage of the serving one by now.
                lock (m_table.m_lock)
                {
                    m_table.RemoveReleased(m_typeId);
                }
            }

            private readonly TypeTable m_table;
            private readonly NodeId m_typeId;
            private Storage? m_storage;
        }

        /// <summary>
        /// Stores the information about an indexed type.
        /// </summary>
        private class TypeInfo
        {
            public bool Deleted;

            /// <summary>
            /// Whether the type is in the table for its subtypes only; see <see cref="TryBorrow"/>.
            /// </summary>
            public bool IsBorrowed;

            /// <summary>The identity of the most recent registration of this type.</summary>
            public long RegistrationVersion;
            public NodeId NodeId = NodeId.Null;
            public QualifiedName BrowseName = QualifiedName.Null;
            public TypeInfo? SuperType;
            public NodeId[]? Encodings;
            public NodeIdDictionary<TypeInfo>? SubTypes;

            /// <summary>
            /// The number of its subtypes that were removed while other types derived from them. Those
            /// types still derive from this one.
            /// </summary>
            public int RemovedSubTypes;

            /// <summary>
            /// Whether any type derives from this one, also through types that were removed.
            /// </summary>
            public bool HasSubTypes => SubTypes != null || RemovedSubTypes != 0;

            /// <summary>
            /// Checks if the type is a subtype of the specified node.
            /// </summary>
            /// <param name="nodeId">The node identifier.</param>
            /// <returns>
            /// <c>true</c> if this node is type of the specified NodeId otherwise, <c>false</c>.
            /// </returns>
            public bool IsTypeOf(NodeId nodeId)
            {
                TypeInfo? typeInfo = SuperType;

                while (typeInfo != null)
                {
                    if (!typeInfo.Deleted && typeInfo.NodeId == nodeId)
                    {
                        return true;
                    }

                    typeInfo = typeInfo.SuperType;
                }

                return false;
            }

            /// <summary>
            /// Adds a subtype to the type table.
            /// </summary>
            /// <param name="subType">The subtype</param>
            public void AddSubType(TypeInfo subType)
            {
                if (subType != null)
                {
                    SubTypes ??= [];

                    SubTypes[subType.NodeId] = subType;
                }
            }

            /// <summary>
            /// Remove subtype.
            /// </summary>
            /// <param name="subtypeId">The subtype identifier.</param>
            public void RemoveSubType(NodeId subtypeId)
            {
                if (!subtypeId.IsNull && SubTypes != null)
                {
                    SubTypes.Remove(subtypeId);

                    if (SubTypes.Count == 0)
                    {
                        SubTypes = null;
                    }
                }
            }

            /// <summary>
            /// Removes a subtype. A removed type without any subtypes left links nothing to its own
            /// supertype any more.
            /// </summary>
            /// <returns>
            /// The next supertype that is still registered; or a removed one that other types still derive
            /// from, or null.
            /// </returns>
            public TypeInfo? Unlink(NodeId subtypeId)
            {
                RemoveSubType(subtypeId);
                TypeInfo? typeInfo = this;
                while (typeInfo is { Deleted: true, HasSubTypes: false })
                {
                    typeInfo = typeInfo.SuperType;
                    if (typeInfo != null)
                    {
                        typeInfo.RemovedSubTypes--;
                    }
                }
                return typeInfo;
            }

            /// <summary>
            /// Adds the subtypes to the list.
            /// </summary>
            /// <param name="nodeIds">The node identifiers.</param>
            public void GetSubtypes(List<NodeId> nodeIds)
            {
                if (SubTypes == null)
                {
                    return;
                }

                nodeIds.AddRange(SubTypes.Keys);
            }
        }

        /// <summary>The process-wide sequence for type registration identities.</summary>
        private static long s_nextRegistrationVersion;
        private Lock m_lock => m_storage.Gate;
        private readonly NamespaceTable m_namespaceUris;
        private SortedDictionary<QualifiedName, TypeInfo> m_referenceTypes => m_storage.References;
        private NodeIdDictionary<TypeInfo> m_nodes => m_storage.Nodes;
        private NodeIdDictionary<TypeInfo> m_encodings => m_storage.Encodings;
    }
}
