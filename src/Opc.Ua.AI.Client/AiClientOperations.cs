// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.AI.Client
{
    internal sealed class AIClientOperations
    {
        public const int DefaultChunkSize = 4096;

        public AIClientOperations(ISession session, ITelemetryContext telemetry)
        {
            Session = session ?? throw new ArgumentNullException(nameof(session));
            Telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
            RegisterEncodeableTypes(session);
        }

        public ISession Session { get; }

        public ITelemetryContext Telemetry { get; }

        /// <summary>
        /// Selects the session that can return typed outputs before either method-id attempt.
        /// </summary>
        internal ISessionClient TypedOutputSession => ObjectTypeClient.RequireTypedOutputs(Session);

        public bool TryGetAINamespaceIndex(out ushort namespaceIndex)
        {
            int index = Session.NamespaceUris.GetIndex(Namespaces.AI);
            if (index < 0)
            {
                namespaceIndex = 0;
                return false;
            }
            namespaceIndex = (ushort)index;
            return true;
        }

        public NodeId AINamespaceType(uint identifier)
        {
            return TryGetAINamespaceIndex(out ushort ns)
                ? new NodeId(identifier, ns)
                : NodeId.Null;
        }

        public async ValueTask<ArrayOf<ReferenceDescription>> BrowseAsync(
            NodeId nodeId,
            NodeId referenceTypeId,
            BrowseDirection direction,
            uint nodeClassMask,
            CancellationToken cancellationToken)
        {
            if (nodeId.IsNull)
            {
                return ArrayOf<ReferenceDescription>.Empty;
            }
            (ArrayOf<ArrayOf<ReferenceDescription>> results, ArrayOf<ServiceResult> errors) =
                await Session.ManagedBrowseAsync(
                    requestHeader: null,
                    view: null,
                    nodesToBrowse: [nodeId],
                    maxResultsToReturn: 0,
                    browseDirection: direction,
                    referenceTypeId: referenceTypeId,
                    includeSubtypes: true,
                    nodeClassMask: nodeClassMask,
                    ct: cancellationToken).ConfigureAwait(false);
            if (errors.Count > 0 && ServiceResult.IsBad(errors[0]))
            {
                return ArrayOf<ReferenceDescription>.Empty;
            }
            return results.Count > 0 ? results[0] : ArrayOf<ReferenceDescription>.Empty;
        }

        public ValueTask<ArrayOf<ReferenceDescription>> BrowseHierarchicalObjectsAsync(
            NodeId nodeId, CancellationToken cancellationToken)
        {
            return BrowseAsync(
                nodeId,
                global::Opc.Ua.ReferenceTypeIds.HierarchicalReferences,
                BrowseDirection.Forward,
                (uint)NodeClass.Object,
                cancellationToken);
        }

        public async ValueTask<ArrayOf<NodeId>> DiscoverInstancesAsync(
            NodeId root, NodeId typeDefinition, CancellationToken cancellationToken)
        {
            if (root.IsNull || typeDefinition.IsNull)
            {
                return ArrayOf<NodeId>.Empty;
            }
            ArrayOf<ReferenceDescription> references = await BrowseHierarchicalObjectsAsync(
                root, cancellationToken).ConfigureAwait(false);
            var matches = new List<NodeId>();
            for (int ii = 0; ii < references.Count; ii++)
            {
                ReferenceDescription reference = references[ii];
                NodeId typeDef = ExpandedNodeId.ToNodeId(
                    reference.TypeDefinition, Session.NamespaceUris);
                NodeId child = ExpandedNodeId.ToNodeId(reference.NodeId, Session.NamespaceUris);
                if (typeDef.IsNull || child.IsNull)
                {
                    continue;
                }
                if (typeDef == typeDefinition ||
                    await Session.NodeCache.IsTypeOfAsync(
                        typeDef, typeDefinition, cancellationToken).ConfigureAwait(false))
                {
                    matches.Add(child);
                }
            }
            return matches.ToArrayOf();
        }

        public async ValueTask<ArrayOf<NodeId>> ResolveChildrenAsync(
            NodeId parent,
            ArrayOf<string> browseNames,
            CancellationToken cancellationToken)
        {
            if (!TryGetAINamespaceIndex(out ushort ns))
            {
                var nulls = new List<NodeId>(browseNames.Count);
                for (int ii = 0; ii < browseNames.Count; ii++)
                {
                    nulls.Add(NodeId.Null);
                }
                return nulls.ToArrayOf();
            }
            return await ResolveChildrenAsync(parent, browseNames, ns, cancellationToken)
                .ConfigureAwait(false);
        }

        public async ValueTask<ArrayOf<NodeId>> ResolveChildrenAsync(
            NodeId parent,
            ArrayOf<string> browseNames,
            ushort namespaceIndex,
            CancellationToken cancellationToken)
        {
            if (parent.IsNull)
            {
                return CreateNullNodes(browseNames.Count);
            }
            var paths = new List<BrowsePath>(browseNames.Count);
            for (int ii = 0; ii < browseNames.Count; ii++)
            {
                paths.Add(CreateBrowsePath(parent, browseNames[ii], namespaceIndex));
            }
            TranslateBrowsePathsToNodeIdsResponse response = await Session
                .TranslateBrowsePathsToNodeIdsAsync(
                    null, paths.ToArrayOf(), cancellationToken).ConfigureAwait(false);
            var results = new List<NodeId>(browseNames.Count);
            for (int ii = 0; ii < response.Results.Count; ii++)
            {
                BrowsePathResult result = response.Results[ii];
                results.Add(StatusCode.IsGood(result.StatusCode) && result.Targets.Count > 0
                    ? ExpandedNodeId.ToNodeId(result.Targets[0].TargetId, Session.NamespaceUris)
                    : NodeId.Null);
            }
            while (results.Count < browseNames.Count)
            {
                results.Add(NodeId.Null);
            }
            return results.ToArrayOf();
        }

        public async ValueTask<NodeId> ResolveChildAsync(
            NodeId parent,
            string browseName,
            CancellationToken cancellationToken)
        {
            ArrayOf<NodeId> nodes = await ResolveChildrenAsync(
                parent, [browseName], cancellationToken).ConfigureAwait(false);
            return nodes.Count > 0 ? nodes[0] : NodeId.Null;
        }

        public async ValueTask<NodeId> ResolveChildAsync(
            NodeId parent,
            string browseName,
            ushort namespaceIndex,
            CancellationToken cancellationToken)
        {
            ArrayOf<NodeId> nodes = await ResolveChildrenAsync(
                parent, [browseName], namespaceIndex, cancellationToken).ConfigureAwait(false);
            return nodes.Count > 0 ? nodes[0] : NodeId.Null;
        }

        public async ValueTask<NodeId> FollowReferenceAsync(
            NodeId source,
            uint referenceTypeIdentifier,
            CancellationToken cancellationToken)
        {
            NodeId referenceType = AINamespaceType(referenceTypeIdentifier);
            if (source.IsNull || referenceType.IsNull)
            {
                return NodeId.Null;
            }
            ArrayOf<ReferenceDescription> references = await BrowseAsync(
                source,
                referenceType,
                BrowseDirection.Forward,
                0,
                cancellationToken).ConfigureAwait(false);
            return references.Count > 0
                ? ExpandedNodeId.ToNodeId(references[0].NodeId, Session.NamespaceUris)
                : NodeId.Null;
        }

        public async ValueTask<DataValue> ReadValueAsync(
            NodeId nodeId, CancellationToken cancellationToken)
        {
            if (nodeId.IsNull)
            {
                return DataValue.Null;
            }
            return await Session.ReadValueAsync(nodeId, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<ArrayOf<DataValue>> ReadValuesAsync(
            ArrayOf<NodeId> nodeIds, CancellationToken cancellationToken)
        {
            var reads = new List<ReadValueId>(nodeIds.Count);
            for (int ii = 0; ii < nodeIds.Count; ii++)
            {
                if (!nodeIds[ii].IsNull)
                {
                    reads.Add(new ReadValueId
                    {
                        NodeId = nodeIds[ii],
                        AttributeId = Attributes.Value
                    });
                }
            }
            if (reads.Count == 0)
            {
                return ArrayOf<DataValue>.Empty;
            }
            ArrayOf<ReadValueId> nodesToRead = reads.ToArrayOf();
            ReadResponse response = await Session.ReadAsync(
                null, 0, TimestampsToReturn.Both, nodesToRead, cancellationToken)
                .ConfigureAwait(false);
            ClientBase.ValidateResponse(response.Results, nodesToRead);
            return response.Results;
        }

        public async ValueTask<ArrayOf<Variant>> CallAsync(
            NodeId objectId,
            string methodBrowseName,
            ArrayOf<Variant> inputArguments,
            CancellationToken cancellationToken,
            ISessionClient? typedSession = null)
        {
            CallResponse response = await CallForResponseAsync(
                objectId, methodBrowseName, inputArguments, typedSession, cancellationToken).ConfigureAwait(false);
            return response.Results[0].OutputArguments;
        }

        public async ValueTask<ArrayOf<Variant>> CallInNamespaceAsync(
            NodeId objectId,
            string methodBrowseName,
            ushort namespaceIndex,
            ArrayOf<Variant> inputArguments,
            CancellationToken cancellationToken)
        {
            NodeId methodId = await ResolveChildAsync(
                objectId, methodBrowseName, namespaceIndex, cancellationToken).ConfigureAwait(false);
            CallResponse response = await CallResolvedAsync(
                objectId, methodId, inputArguments, cancellationToken).ConfigureAwait(false);
            return response.Results[0].OutputArguments;
        }

        public async ValueTask WriteFileAsync(
            FileTypeClient file,
            ByteString content,
            int chunkSize,
            CancellationToken cancellationToken)
        {
            if (file is null)
            {
                throw new ArgumentNullException(nameof(file));
            }
            ValidateChunkSize(chunkSize);
            const byte writeEraseExisting = 6;
            uint handle;
            try
            {
                handle = await file.OpenOwnedAsync(writeEraseExisting, cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadNodeIdUnknown ||
                ex.StatusCode == StatusCodes.BadMethodInvalid)
            {
                // Only a rejected Open can fall back. Reopening after Write or Close erases committed data.
                await WriteFileAsync(file.ObjectId, content, chunkSize, cancellationToken).ConfigureAwait(false);
                return;
            }
            await WriteBytesAndCloseAsync(new FileTransfer(file, handle), content, chunkSize, cancellationToken)
                .ConfigureAwait(false);
        }

        public async ValueTask WriteFileAsync(
            FileTypeClient file,
            Stream content,
            int chunkSize,
            CancellationToken cancellationToken)
        {
            if (file is null)
            {
                throw new ArgumentNullException(nameof(file));
            }
            if (content is null)
            {
                throw new ArgumentNullException(nameof(content));
            }
            if (!content.CanRead)
            {
                throw new ArgumentException("Stream must be readable.", nameof(content));
            }
            ValidateChunkSize(chunkSize);
            const byte writeEraseExisting = 6;
            uint handle = await file.OpenOwnedAsync(writeEraseExisting, cancellationToken)
                .ConfigureAwait(false);
            var transfer = new FileTransfer(file, handle);
            await transfer.RunAsync(async () =>
            {
                byte[] buffer = new byte[chunkSize];
                while (true)
                {
                    int read = await content.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    await transfer.WriteAsync(ByteString.From(buffer.AsSpan(0, read)), cancellationToken)
                        .ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        public async ValueTask<ByteString> ReadFileAsync(
            FileTypeClient file,
            int chunkSize,
            CancellationToken cancellationToken)
        {
            if (file is null)
            {
                throw new ArgumentNullException(nameof(file));
            }
            using MemoryStream stream = new();
            await ReadFileAsync(file, stream, chunkSize, cancellationToken).ConfigureAwait(false);
            return ByteString.From(stream.ToArray());
        }

        public async ValueTask<ByteString> ReadFileAsync(
            NodeId file,
            int chunkSize,
            CancellationToken cancellationToken)
        {
            ValidateChunkSize(chunkSize);
            const byte readMode = 1;
            FileTransfer transfer = await OpenInstanceFileAsync(file, readMode, cancellationToken)
                .ConfigureAwait(false);
            using MemoryStream buffer = new();
            await ReadAndCloseAsync(transfer, buffer, chunkSize, cancellationToken).ConfigureAwait(false);
            return ByteString.From(buffer.ToArray());
        }

        public async ValueTask ReadFileAsync(
            FileTypeClient file,
            Stream destination,
            int chunkSize,
            CancellationToken cancellationToken)
        {
            if (file is null)
            {
                throw new ArgumentNullException(nameof(file));
            }
            if (destination is null)
            {
                throw new ArgumentNullException(nameof(destination));
            }
            if (!destination.CanWrite)
            {
                throw new ArgumentException("Stream must be writable.", nameof(destination));
            }
            ValidateChunkSize(chunkSize);
            const byte readMode = 1;
            uint handle = await file.OpenOwnedAsync(readMode, cancellationToken).ConfigureAwait(false);
            await ReadAndCloseAsync(new FileTransfer(file, handle), destination, chunkSize, cancellationToken)
                .ConfigureAwait(false);
        }

        public static string? ReadString(DataValue value)
        {
            return value.WrappedValue.TryGetValue(out string? text) ? text : null;
        }

        public static ByteString ReadByteString(DataValue value)
        {
            return value.WrappedValue.TryGetValue(out ByteString bytes) ? bytes : ByteString.Empty;
        }

        public static bool ReadBoolean(DataValue value)
        {
            return value.WrappedValue.TryGetValue(out bool result) && result;
        }

        public static ulong ReadUInt64(DataValue value)
        {
            return value.WrappedValue.TryGetValue(out ulong result) ? result : 0;
        }

        public static uint ReadUInt32(DataValue value)
        {
            return value.WrappedValue.TryGetValue(out uint result) ? result : 0;
        }

        public static double ReadDouble(DataValue value)
        {
            return value.WrappedValue.TryGetValue(out double result) ? result : 0;
        }

        public static DateTimeUtc ReadDateTime(DataValue value)
        {
            return value.WrappedValue.TryGetValue(out DateTimeUtc result) ? result : default;
        }

        public static bool TryReadEnum<TEnum>(DataValue value, out TEnum result)
            where TEnum : struct, Enum
        {
            if (value.WrappedValue.TryGetValue(out int intValue))
            {
                result = (TEnum)Enum.ToObject(typeof(TEnum), intValue);
                return true;
            }
            if (value.WrappedValue.TryGetValue(out uint uintValue))
            {
                result = (TEnum)Enum.ToObject(typeof(TEnum), uintValue);
                return true;
            }
            result = default;
            return false;
        }

        public static bool TryReadNodeId(DataValue value, out NodeId nodeId)
        {
            if (value.WrappedValue.TryGetValue(out NodeId candidate))
            {
                nodeId = candidate;
                return !nodeId.IsNull;
            }
            nodeId = NodeId.Null;
            return false;
        }

        /// <summary>
        /// Retains the instance method response until the caller has projected its typed outputs.
        /// </summary>
        internal async ValueTask<CallResponse> CallForResponseAsync(
            NodeId objectId, string methodBrowseName, ArrayOf<Variant> inputArguments,
            ISessionClient? typedSession, CancellationToken cancellationToken)
        {
            if (typedSession != null && !ReferenceEquals(typedSession, TypedOutputSession))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState);
            }
            NodeId methodId = await ResolveChildAsync(
                objectId, methodBrowseName, cancellationToken).ConfigureAwait(false);
            return await CallResolvedAsync(
                objectId, methodId, inputArguments, cancellationToken, typedSession).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads an optional array without treating an explicitly captured value as an absent field.
        /// </summary>
        /// <typeparam name="T">The expected structure type.</typeparam>
        internal static ArrayOf<T> ReadStructureArray<T>(
            ArrayOf<NodeId> nodes, ArrayOf<DataValue> values, IServiceMessageContext context, ref int cursor, int index)
            where T : class, IEncodeable
        {
            if (nodes[index].IsNull)
            {
                return ArrayOf<T>.Empty;
            }
            Variant value = values[cursor++].WrappedValue;
            ExtensionObjectResolution.RequireTypedValue(value);
            return value.TryGetValue(out ArrayOf<T> array, context) ? array : ArrayOf<T>.Empty;
        }

        private async ValueTask WriteFileAsync(
            NodeId file,
            ByteString content,
            int chunkSize,
            CancellationToken cancellationToken)
        {
            ValidateChunkSize(chunkSize);
            const byte writeEraseExisting = 6;
            FileTransfer transfer = await OpenInstanceFileAsync(file, writeEraseExisting, cancellationToken)
                .ConfigureAwait(false);
            await WriteBytesAndCloseAsync(transfer, content, chunkSize, cancellationToken).ConfigureAwait(false);
        }

        private static ValueTask WriteBytesAndCloseAsync(
            FileTransfer file, ByteString content, int chunkSize, CancellationToken ct)
        {
            return file.RunAsync(async () =>
            {
                ByteString bytes = content.Copy();
                for (int offset = 0; offset < bytes.Length;)
                {
                    int take = Math.Min(chunkSize, bytes.Length - offset);
                    await file.WriteAsync(bytes.Slice(offset, take), ct).ConfigureAwait(false);
                    offset += take;
                }
            });
        }

        private static ValueTask ReadAndCloseAsync(
            FileTransfer file, Stream destination, int chunkSize, CancellationToken ct)
        {
            return file.RunAsync(async () =>
            {
                while (true)
                {
                    ByteString chunk = await file.ReadAsync(chunkSize, ct).ConfigureAwait(false);
                    if (chunk.IsEmpty)
                    {
                        break;
                    }
                    await destination.WriteAsync(chunk.Memory, ct).ConfigureAwait(false);
                    if (chunk.Length < chunkSize)
                    {
                        break;
                    }
                }
            });
        }

        private async ValueTask<FileTransfer> OpenInstanceFileAsync(
            NodeId file, byte mode, CancellationToken ct)
        {
            NodeId open = await ResolveChildAsync(file, global::Opc.Ua.BrowseNames.Open, 0, ct)
                .ConfigureAwait(false);
            NodeId close = await ResolveChildAsync(file, global::Opc.Ua.BrowseNames.Close, 0, ct)
                .ConfigureAwait(false);
            if (open.IsNull || close.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadMethodInvalid);
            }
            var proxy = new FileTypeClient(Session, file, Telemetry);
            uint handle = await proxy.OpenOwnedAsync(mode, open, close, allowAdditionalOutputs: true, ct)
                .ConfigureAwait(false);
            return new FileTransfer(proxy, handle, this, close);
        }

        private static ArrayOf<NodeId> CreateNullNodes(int count)
        {
            var nulls = new List<NodeId>(count);
            for (int ii = 0; ii < count; ii++)
            {
                nulls.Add(NodeId.Null);
            }
            return nulls.ToArrayOf();
        }

        private async ValueTask<CallResponse> CallResolvedAsync(
            NodeId objectId,
            NodeId methodId,
            ArrayOf<Variant> inputArguments,
            CancellationToken cancellationToken,
            ISessionClient? typedSession = null)
        {
            if (methodId.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadMethodInvalid);
            }
            var request = new CallMethodRequest
            {
                ObjectId = objectId,
                MethodId = methodId,
                InputArguments = inputArguments
            };
            if (typedSession != null && !ReferenceEquals(typedSession, TypedOutputSession))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState);
            }
            CallResponse response = await (typedSession ?? Session).CallAsync(null, [request], cancellationToken)
                .ConfigureAwait(false);
            CallMethodResult result = response.Results[0];
            if (StatusCode.IsBad(result.StatusCode))
            {
                throw new ServiceResultException(result.StatusCode);
            }
            return response;
        }

        private static BrowsePath CreateBrowsePath(
            NodeId parent, string browseName, ushort namespaceIndex)
        {
            return new BrowsePath
            {
                StartingNode = parent,
                RelativePath = new RelativePath
                {
                    Elements =
                    [
                        new RelativePathElement
                        {
                            ReferenceTypeId = global::Opc.Ua.ReferenceTypeIds.HierarchicalReferences,
                            IsInverse = false,
                            IncludeSubtypes = true,
                            TargetName = new QualifiedName(browseName, namespaceIndex)
                        }
                    ]
                }
            };
        }

        private static void ValidateChunkSize(int chunkSize)
        {
            if (chunkSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be positive.");
            }
        }

        private static void RegisterEncodeableTypes(ISession session)
        {
            RegisterEncodeableTypes(session.Factory);
            if (!ReferenceEquals(session.MessageContext.Factory, session.Factory))
            {
                RegisterEncodeableTypes(session.MessageContext.Factory);
            }
        }

        private static void RegisterEncodeableTypes(IEncodeableFactory factory)
        {
            var probe = new CapabilityDataType();
            if (!factory.TryGetEncodeableType(probe.BinaryEncodingId, out _))
            {
                factory.Builder.AddOpcUaAI().Commit();
            }
        }

        /// <summary>
        /// Keeps the method family chosen at Open for the whole transfer, including compensating Close.
        /// </summary>
        private sealed class FileTransfer
        {
            /// <summary>
            /// Associates a handle with the proxy or instance methods that opened it.
            /// </summary>
            public FileTransfer(FileTypeClient file, uint handle, AIClientOperations? instance = null,
                NodeId closeId = default)
            {
                m_file = file;
                m_handle = handle;
                m_instance = instance;
                m_closeId = closeId;
            }

            /// <summary>
            /// Closes once, retaining the original transfer error if cleanup fails.
            /// </summary>
            public async ValueTask RunAsync(Func<ValueTask> transfer)
            {
                try
                {
                    await transfer().ConfigureAwait(false);
                }
                catch
                {
                    await m_file.CloseAfterFailureAsync(m_handle, m_closeId).ConfigureAwait(false);
                    throw;
                }
                if (m_instance == null)
                {
                    await m_file.CloseAsync(m_handle, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await m_instance.CallResolvedAsync(m_file.ObjectId, m_closeId, [Variant.From(m_handle)],
                        CancellationToken.None).ConfigureAwait(false);
                }
            }

            /// <summary>
            /// Writes a single chunk without reopening the remote file.
            /// </summary>
            public async ValueTask WriteAsync(ByteString chunk, CancellationToken ct)
            {
                if (m_instance == null)
                {
                    await m_file.WriteAsync(m_handle, chunk, ct).ConfigureAwait(false);
                    return;
                }
                await m_instance.CallInNamespaceAsync(m_file.ObjectId, global::Opc.Ua.BrowseNames.Write, 0,
                    [Variant.From(m_handle), Variant.From(chunk)], ct).ConfigureAwait(false);
            }

            /// <summary>
            /// Reads a chunk or preserves the completed method if its output cannot be projected.
            /// </summary>
            public async ValueTask<ByteString> ReadAsync(int chunkSize, CancellationToken ct)
            {
                if (m_instance == null)
                {
                    return await m_file.ReadAsync(m_handle, chunkSize, ct).ConfigureAwait(false);
                }
                NodeId read = await m_instance.ResolveChildAsync(
                    m_file.ObjectId, global::Opc.Ua.BrowseNames.Read, 0, ct).ConfigureAwait(false);
                CallResponse response = await m_instance.CallResolvedAsync(m_file.ObjectId, read,
                    [Variant.From(m_handle), Variant.From(chunkSize)], ct).ConfigureAwait(false);
                ArrayOf<Variant> outputs = response.Results[0].OutputArguments;
                if (outputs.Count == 0 || !outputs[0].TryGetValue(out ByteString chunk))
                {
                    throw new MethodOutputException(response, new ServiceResultException(
                        StatusCodes.BadDecodingError, "FileType.Read did not return a ByteString."));
                }
                return chunk;
            }

            private readonly FileTypeClient m_file;
            private readonly uint m_handle;
            private readonly AIClientOperations? m_instance;
            private readonly NodeId m_closeId;
        }
    }
}
