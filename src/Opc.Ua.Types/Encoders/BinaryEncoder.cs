// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Opc.Ua.Buffers;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Encodes objects in a stream using the UA Binary encoding.
    /// </summary>
    public sealed class BinaryEncoder : IEncoder
    {
        /// <summary>
        /// Creates an encoder that writes to a memory buffer.
        /// </summary>
        public BinaryEncoder(IServiceMessageContext context)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            // Use a clearing buffer so any sensitive data written during
            // encoding (e.g. encoded secrets / credentials via EncryptedSecret)
            // is zeroed when the pooled buffer is returned to the shared
            // ArrayPool, instead of being exposed to the next pool consumer.
            m_ownedBufferWriter = new ArrayPoolBufferWriter<byte>(clearArray: true);
            m_bufferWriter = m_ownedBufferWriter;
            m_leaveOpen = false;
            m_nestingLevel = 0;
        }

        /// <summary>
        /// Creates an encoder that writes to a buffer writer.
        /// </summary>
        /// <remarks>
        /// The encoder writes value after value into the memory the writer hands out
        /// and advances the writer once that memory is full, so the writer holds all
        /// encoded bytes only after <see cref="Close"/> or <see cref="Dispose()"/>.
        /// </remarks>
        /// <param name="writer">The buffer writer to which the encoder writes.</param>
        /// <param name="context">The message context to use for the encoding.</param>
        public BinaryEncoder(
            IBufferWriter<byte> writer,
            IServiceMessageContext context)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_bufferWriter = writer ?? throw new ArgumentNullException(nameof(writer));
            m_leaveOpen = false;
            m_nestingLevel = 0;
        }

        /// <summary>
        /// Creates an encoder that writes to a fixed size memory buffer.
        /// </summary>
        public BinaryEncoder(
            byte[] buffer,
            int start,
            int count,
            IServiceMessageContext context)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_ostrm = new MemoryStream(buffer, start, count);
            m_writer = new BinaryWriter(m_ostrm);
            m_leaveOpen = false;
            m_nestingLevel = 0;
        }

        /// <summary>
        /// Creates an encoder that writes to the stream.
        /// </summary>
        /// <param name="stream">The stream to which the encoder writes.</param>
        /// <param name="context">The message context to use for the encoding.</param>
        /// <param name="leaveOpen">If the stream should be left open on dispose.</param>
        public BinaryEncoder(
            Stream stream,
            IServiceMessageContext context,
            bool leaveOpen)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_ostrm = stream ?? throw new ArgumentNullException(nameof(stream));
            m_writer = new BinaryWriter(m_ostrm, Encoding.UTF8, leaveOpen);
            m_leaveOpen = leaveOpen;
            m_nestingLevel = 0;
        }

        /// <summary>
        /// Creates an encoder that writes through a writer it borrows: disposing or closing the
        /// encoder flushes the writer but neither disposes it nor its stream. The channels keep
        /// one writer per thread over the stream they encode messages to, and create an encoder
        /// for every message.
        /// </summary>
        /// <param name="writer">The writer, over the stream the encoder writes to.</param>
        /// <param name="context">The message context to use for the encoding.</param>
        internal BinaryEncoder(BinaryWriter writer, IServiceMessageContext context)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_writer = writer ?? throw new ArgumentNullException(nameof(writer));
            m_ostrm = writer.BaseStream;
            m_leaveOpen = true;
            m_borrowsWriter = true;
            m_nestingLevel = 0;
        }

        /// <summary>
        /// Creates an encoder that a channel thread lends to one message at a time, through
        /// <see cref="BeginMessage"/> and <see cref="EndMessage"/>, and that writes through
        /// a writer it borrows. Until the first <see cref="BeginMessage"/> and after every
        /// <see cref="EndMessage"/> the encoder is closed: any use throws
        /// <see cref="ObjectDisposedException"/>.
        /// </summary>
        /// <remarks>
        /// The public state stays immutable for the code that holds the encoder: the
        /// <see cref="Context"/> and the destination only change between two messages,
        /// while no code holds the encoder. Code that keeps a reference to the encoder
        /// beyond the message it was passed for breaks this contract, as it would by
        /// keeping any encoder beyond its <see cref="Dispose"/>; debug builds assert that
        /// a lent encoder is only used on the thread that it is lent to.
        /// </remarks>
        /// <param name="writer">The writer, over the stream the messages are encoded to.</param>
        /// <param name="context">The message context of the first message.</param>
        internal static BinaryEncoder CreateMessageEncoder(BinaryWriter writer, IServiceMessageContext context)
        {
            return new BinaryEncoder(writer, context)
            {
                m_messageWriter = writer,
                m_writer = null,
                m_closed = true
            };
        }

        /// <summary>
        /// Creates an encoder that a channel thread lends to one message at a time, like
        /// <see cref="CreateMessageEncoder(BinaryWriter, IServiceMessageContext)"/>, and that
        /// writes into the memory of a buffer writer. <see cref="EndMessage"/> advances the
        /// writer past what the message wrote.
        /// </summary>
        /// <param name="writer">The buffer writer the messages are encoded to.</param>
        /// <param name="context">The message context of the first message.</param>
        internal static BinaryEncoder CreateMessageEncoder(IBufferWriter<byte> writer, IServiceMessageContext context)
        {
            return new BinaryEncoder(writer, context)
            {
                m_messageBufferWriter = writer,
                m_bufferWriter = null,
                m_closed = true
            };
        }

        /// <summary>
        /// Lends an encoder created with <see cref="CreateMessageEncoder(BinaryWriter, IServiceMessageContext)"/>
        /// to a message: it writes to the writer it was created with, with the context of the message
        /// and no mapping tables, at nesting level zero.
        /// </summary>
        /// <exception cref="InvalidOperationException">The encoder was not created
        /// with CreateMessageEncoder, or is lent to a message already.</exception>
        internal void BeginMessage(IServiceMessageContext context)
        {
            if ((m_messageWriter == null && m_messageBufferWriter == null) || !m_closed)
            {
                throw new InvalidOperationException("The encoder cannot be lent to a message.");
            }

            if (!ReferenceEquals(Context, context))
            {
                Context = context ?? throw new ArgumentNullException(nameof(context));
                m_logger = null;
            }

            if (m_messageBufferWriter != null)
            {
                // every message counts its position from its start.
                m_bufferWriter = m_messageBufferWriter;
                m_segment = null;
                m_segmentStart = 0;
                m_segmentPosition = 0;
                m_segmentEnd = 0;
                m_bufferPosition = 0;
            }
            else
            {
                m_writer = m_messageWriter;
                m_ostrm = m_messageWriter!.BaseStream;
            }
            m_namespaceMappings = null;
            m_serverMappings = null;
            m_writtenNamespaceUris = null;
            m_writtenServerUris = null;
            m_undefinedIndexesAreUnknown = false;
            m_translatesBodies = false;
            m_nestingLevel = 0;
            m_closed = false;
#if DEBUG
            m_lentToThread = Environment.CurrentManagedThreadId;
#endif
        }

        /// <summary>
        /// Ends the message an encoder was lent to with <see cref="BeginMessage"/>: flushes
        /// the writer and closes the encoder until it is lent again.
        /// </summary>
        internal void EndMessage()
        {
            if (m_messageBufferWriter != null && m_bufferWriter != null)
            {
                try
                {
                    // advance the writer past the bytes of the message.
                    CommitBuffer();
                }
                finally
                {
                    m_bufferWriter = null;
                    m_segment = null;
                    m_closed = true;
                }
            }

            // closed first: the encoder is closed even if flushing throws.
            BinaryWriter? writer = m_writer;
            m_writer = null;
            m_namespaceMappings = null;
            m_serverMappings = null;
            m_writtenNamespaceUris = null;
            m_writtenServerUris = null;
            m_closed = true;
            m_logger = null;
#if DEBUG
            m_lentToThread = 0;
#endif
            writer?.Flush();
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            CommitBuffer();

            if (m_writer != null)
            {
                m_writer.Flush();
                if (!m_borrowsWriter)
                {
                    m_writer.Dispose();
                }
                m_writer = null!;
            }

            if (!m_leaveOpen)
            {
                m_ostrm?.Dispose();
                m_ostrm = null!;
            }

            m_ownedBufferWriter?.Dispose();
            m_ownedBufferWriter = null;
            m_bufferWriter = null;
        }

        /// <summary>
        /// Initializes the tables used to map namespace and server uris during encoding.
        /// </summary>
        /// <param name="namespaceUris">The namespaces URIs referenced by the data being encoded.</param>
        /// <param name="serverUris">The server URIs referenced by the data being encoded.</param>
        public void SetMappingTables(NamespaceTable? namespaceUris, StringTable? serverUris)
        {
            m_namespaceMappings = null;

            if (namespaceUris != null && Context.NamespaceUris != null)
            {
                m_namespaceMappings = namespaceUris.CreateMapping(Context.NamespaceUris, false);
            }

            m_serverMappings = null;

            if (serverUris != null && Context.ServerUris != null)
            {
                m_serverMappings = serverUris.CreateMapping(Context.ServerUris, false);
            }
            // the message can have more indexes than the mappings
            m_writtenNamespaceUris = namespaceUris;
            m_writtenServerUris = serverUris;
            m_undefinedIndexesAreUnknown = false;
            m_translatesBodies = false;
        }

        /// <summary>
        /// Writes the fields of a value whose namespace and server indexes are those of another
        /// context than the one of this encoder.
        /// </summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="value">The value.</param>
        /// <param name="context">The context the value belongs to.</param>
        /// <param name="namespaceMappings">The namespace index to write for each index in
        /// <paramref name="context"/>, <see cref="IndexMapping.Unknown"/> for the indexes beyond its end;
        /// <c>null</c> to write the indexes as they are.</param>
        /// <param name="serverMappings">The server index to write for each index in
        /// <paramref name="context"/>, like <paramref name="namespaceMappings"/>.</param>
        /// <param name="definedNamespaces">The number of namespace indexes the value can use if
        /// <paramref name="context"/> got others since the value was created; <c>null</c> if it can use
        /// all of them. A mapping changes an index from there on to
        /// <see cref="IndexMapping.Unknown"/>. Only a type, which has a URI, can use its index.</param>
        /// <param name="definedServers">The number of server indexes the value can use, like
        /// <paramref name="definedNamespaces"/>.</param>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadEncodingError"/>
        /// if there is a mapping and the value has an ExtensionObject whose body cannot be decoded to
        /// translate the indexes in it, or if the value has an ExtensionObject whose type is in a
        /// namespace that has no index in the message.</exception>
        internal void WriteFields<T>(
            T value,
            IServiceMessageContext context,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            int? definedNamespaces = null,
            int? definedServers = null) where T : IEncodeable
        {
            IServiceMessageContext outerContext = Context;
            ushort[]? outerNamespaceMappings = m_namespaceMappings;
            ushort[]? outerServerMappings = m_serverMappings;
            StringTable? outerWrittenNamespaceUris = m_writtenNamespaceUris;
            StringTable? outerWrittenServerUris = m_writtenServerUris;
            bool outerUndefinedIndexesAreUnknown = m_undefinedIndexesAreUnknown;
            bool outerTranslatesBodies = m_translatesBodies;
            int outerDefinedNamespaces = m_definedNamespaces;
            int outerDefinedServers = m_definedServers;
            int outerTypeNamespaces = m_typeNamespaces;
            DefinedIndexMappings? outerDefinedMappings = m_definedMappings;
            try
            {
                Context = context;
                m_namespaceMappings = namespaceMappings;
                m_serverMappings = serverMappings;
                m_writtenNamespaceUris = null;
                m_writtenServerUris = null;
                m_undefinedIndexesAreUnknown = true;
                // also a mapping that keeps its indexes changes those beyond its end
                m_translatesBodies = namespaceMappings != null || serverMappings != null;
                m_definedNamespaces = definedNamespaces ?? int.MaxValue;
                m_definedServers = definedServers ?? int.MaxValue;
                m_typeNamespaces = namespaceMappings?.Length ?? m_definedNamespaces;
                m_definedMappings = null;
                value.Encode(this);
            }
            finally
            {
                Context = outerContext;
                m_namespaceMappings = outerNamespaceMappings;
                m_serverMappings = outerServerMappings;
                m_writtenNamespaceUris = outerWrittenNamespaceUris;
                m_writtenServerUris = outerWrittenServerUris;
                m_undefinedIndexesAreUnknown = outerUndefinedIndexesAreUnknown;
                m_translatesBodies = outerTranslatesBodies;
                m_definedNamespaces = outerDefinedNamespaces;
                m_definedServers = outerDefinedServers;
                m_typeNamespaces = outerTypeNamespaces;
                m_definedMappings = outerDefinedMappings;
            }
        }

        /// <summary>
        /// Finds the namespace and server indexes a value uses.
        /// </summary>
        /// <param name="value">The value.</param>
        /// <param name="context">The context the value belongs to.</param>
        /// <param name="namespaces">Set to <c>true</c> at each namespace index in the value. An
        /// index beyond the end is left out.</param>
        /// <param name="servers">Set to <c>true</c> at each server index in the value, like
        /// <paramref name="namespaces"/>.</param>
        /// <remarks>
        /// Works for every value an encoder can write, also for one that only the JSON encoder can.
        /// </remarks>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadEncodingError"/>
        /// if the value has an ExtensionObject whose body cannot be decoded and may have indexes.
        /// </exception>
        internal static void FindIndexes(
            IEncodeable value,
            IServiceMessageContext context,
            bool[] namespaces,
            bool[] servers)
        {
            // what is written is not needed, so it is not kept
            using var encoder = new BinaryEncoder(Stream.Null, context, leaveOpen: true);
            // empty mappings keep every index
            encoder.m_namespaceMappings = [];
            encoder.m_serverMappings = [];
            encoder.m_usedNamespaces = namespaces;
            encoder.m_usedServers = servers;
            encoder.m_translatesBodies = true;
            encoder.m_definedNamespaces = namespaces.Length;
            encoder.m_definedServers = servers.Length;
            value.Encode(encoder);
        }

        /// <summary>
        /// Completes writing and returns the buffer (if available).
        /// </summary>
        public byte[]? CloseAndReturnBuffer()
        {
            Close();

            if (m_ostrm is MemoryStream memoryStream)
            {
                return memoryStream.ToArray();
            }

            if (m_ownedBufferWriter != null)
            {
                return GetOwnedBuffer();
            }

            return null;
        }

        /// <summary>
        /// Completes writing and returns the buffer as base64 encoded string.
        /// </summary>
        public string? CloseAndReturnText()
        {
            Close();

            if (m_ostrm is MemoryStream memoryStream)
            {
                return Convert.ToBase64String(memoryStream.ToArray());
            }

            if (m_ownedBufferWriter != null)
            {
                byte[] buffer = GetOwnedBuffer();
                return Convert.ToBase64String(buffer);
            }

            return null;
        }

        /// <summary>
        /// Completes writing and returns position in the stream.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        public int Close()
        {
            CommitBuffer();

            if (m_writer == null)
            {
                if (m_closed)
                {
                    throw new ObjectDisposedException(nameof(BinaryEncoder));
                }

                m_closed = true;
                return m_bufferPosition;
            }

            int position = (int)m_writer.BaseStream.Position;
            m_writer.Flush();
            if (!m_borrowsWriter)
            {
                m_writer.Dispose();
            }

            // Clear the reference so a following Dispose() does not flush a
            // writer that is already disposed - which throws for every owned
            // stream that is not a MemoryStream.
            m_writer = null!;
            m_closed = true;
            return position;
        }

        /// <summary>
        /// Gets or sets the position in the stream.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        public int Position
        {
            get
            {
                if (m_writer != null)
                {
                    return (int)m_writer.BaseStream.Position;
                }

                if (m_closed)
                {
                    throw new ObjectDisposedException(nameof(BinaryEncoder));
                }

                return m_bufferPosition;
            }

            set
            {
                if (m_writer != null)
                {
                    m_writer.Seek(value, SeekOrigin.Begin);
                    return;
                }

                SeekBuffer(value);
            }
        }

        /// <summary>
        /// Writes raw bytes to the stream.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is <c>null</c>.</exception>
        public void WriteRawBytes(byte[] buffer, int offset, int count)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            WriteBytes(buffer.AsSpan(offset, count));
        }

#if NET6_0_OR_GREATER
        /// <summary>
        /// Writes raw bytes to the stream.
        /// </summary>
        public void WriteRawBytes(ReadOnlySpan<byte> buffer)
        {
            WriteBytes(buffer);
        }
#endif

        /// <summary>
        /// Encodes a message in a buffer.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
        public static byte[] EncodeMessage(IEncodeable message, IServiceMessageContext context)
        {
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            // create encoder.
            using var encoder = new BinaryEncoder(context);
            // encode message
            encoder.EncodeMessage(message, message.BinaryEncodingId);

            // close encoder.
            return encoder.CloseAndReturnBuffer()!;
        }

        /// <summary>
        /// Encodes a message in a stream.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="message"/> is <c>null</c>.</exception>
        public static void EncodeMessage(
            IEncodeable message,
            Stream stream,
            IServiceMessageContext context,
            bool leaveOpen)
        {
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }
            // create encoder.
            using var encoder = new BinaryEncoder(stream, context, leaveOpen);
            // encode message
            encoder.EncodeMessage(message, message.TypeId);
        }

        /// <inheritdoc/>
        public void EncodeMessage<T>(T message, ExpandedNodeId encodeableTypeId)
            where T : IEncodeable
        {
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            int start = Position;

            // convert the namespace uri to an index.
            var typeId = ExpandedNodeId.ToNodeId(message.BinaryEncodingId, Context.NamespaceUris);

            // write the type id.
            WriteNodeId(null, typeId);

            // write the message.
            WriteEncodeable(null, message, encodeableTypeId);

            // check that the max message size was not exceeded.
            if (Context.MaxMessageSize > 0 &&
                Context.MaxMessageSize < Position - start)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    Context.MaxMessageSize,
                    Position - start);
            }
        }

        /// <inheritdoc/>
        public void EncodeMessage<T>(T message) where T : IEncodeable, new()
        {
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            int start = Position;

            // convert the namespace uri to an index.
            var typeId = ExpandedNodeId.ToNodeId(message.BinaryEncodingId, Context.NamespaceUris);

            // write the type id.
            WriteNodeId(null, typeId);

            // write the message.
            WriteEncodeable(null, message, message.TypeId);

            // check that the max message size was not exceeded.
            if (Context.MaxMessageSize > 0 &&
                Context.MaxMessageSize < Position - start)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    Context.MaxMessageSize,
                    Position - start);
            }
        }

        /// <summary>
        /// Saves a string table from a binary stream.
        /// </summary>
        public void SaveStringTable(StringTable stringTable)
        {
            if (stringTable == null || stringTable.Count <= 1)
            {
                WriteInt32(null, -1);
                return;
            }

            WriteInt32(null, stringTable.Count - 1);

            for (uint ii = 1; ii < stringTable.Count; ii++)
            {
                WriteString(null, stringTable.GetString(ii));
            }
        }

        /// <inheritdoc/>
        public EncodingType EncodingType => EncodingType.Binary;

        /// <inheritdoc/>
        public bool CanOmitFields => false;

        /// <inheritdoc/>
        public IServiceMessageContext Context { get; private set; }

        /// <inheritdoc/>
        public void PushNamespace(string namespaceUri)
        {
            // not used in the binary encoding.
        }

        /// <inheritdoc/>
        public void PopNamespace()
        {
            // not used in the binary encoding.
        }

        /// <inheritdoc/>
        public void WriteBoolean(string? fieldName, bool value)
        {
            WriteByteValue(value ? (byte)1 : (byte)0);
        }

        /// <inheritdoc/>
        public void WriteSByte(string? fieldName, sbyte value)
        {
            WriteByteValue(unchecked((byte)value));
        }

        /// <inheritdoc/>
        public void WriteByte(string? fieldName, byte value)
        {
            WriteByteValue(value);
        }

        /// <inheritdoc/>
        public void WriteInt16(string? fieldName, short value)
        {
            Span<byte> buffer = GetSpan(sizeof(short));
            BinaryPrimitives.WriteInt16LittleEndian(buffer, value);
            Advance(sizeof(short));
        }

        /// <inheritdoc/>
        public void WriteUInt16(string? fieldName, ushort value)
        {
            Span<byte> buffer = GetSpan(sizeof(ushort));
            BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
            Advance(sizeof(ushort));
        }

        /// <inheritdoc/>
        public void WriteInt32(string? fieldName, int value)
        {
            Span<byte> buffer = GetSpan(sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
            Advance(sizeof(int));
        }

        /// <inheritdoc/>
        public void WriteUInt32(string? fieldName, uint value)
        {
            Span<byte> buffer = GetSpan(sizeof(uint));
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            Advance(sizeof(uint));
        }

        /// <inheritdoc/>
        public void WriteInt64(string? fieldName, long value)
        {
            Span<byte> buffer = GetSpan(sizeof(long));
            BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
            Advance(sizeof(long));
        }

        /// <inheritdoc/>
        public void WriteUInt64(string? fieldName, ulong value)
        {
            Span<byte> buffer = GetSpan(sizeof(ulong));
            BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
            Advance(sizeof(ulong));
        }

        /// <inheritdoc/>
        public void WriteFloat(string? fieldName, float value)
        {
            Span<byte> buffer = GetSpan(sizeof(float));
            BinaryPrimitives.WriteInt32LittleEndian(buffer, SingleToInt32Bits(value));
            Advance(sizeof(float));
        }

        /// <inheritdoc/>
        public void WriteDouble(string? fieldName, double value)
        {
            Span<byte> buffer = GetSpan(sizeof(double));
            BinaryPrimitives.WriteInt64LittleEndian(buffer, DoubleToInt64Bits(value));
            Advance(sizeof(double));
        }

        /// <inheritdoc/>
        public void WriteString(string? fieldName, string? value)
        {
            if (value == null)
            {
                WriteInt32(null, -1);
                return;
            }

            // The limit applies to the encoded length on the wire, which is what
            // BinaryDecoder.ReadString checks. Counting UTF-16 chars here would
            // let a non ASCII string encode and fail to decode.
            EncodingLimits.CheckStringLength(Context.MaxStringLength, value);

            int maxByteCount = Encoding.UTF8.GetMaxByteCount(value.Length);

#if NET5_0_OR_GREATER
            if (m_bufferWriter != null && !m_closed)
            {
                WriteStringToBufferWriter(value, maxByteCount);
                return;
            }

            const int maxStackAllocByteCount = 128;
            if (maxByteCount <= maxStackAllocByteCount)
            {
                Span<byte> encoded = stackalloc byte[maxByteCount];
                int count = Encoding.UTF8.GetBytes(value, encoded);

                // A String is not a ByteString on the wire: write the length
                // and bytes directly so MaxByteStringLength is not applied.
                WriteInt32(null, count);
                WriteBytes(encoded[..count]);
                return;
            }
#endif

#if NET5_0_OR_GREATER
            const int minByteCountPerBuffer = 256;
            const int maxByteCountPerBuffer = 8192;
            if (maxByteCount > maxByteCountPerBuffer)
            {
                using var bufferWriter = new ArrayPoolBufferWriter<byte>(
                    minByteCountPerBuffer,
                    maxByteCountPerBuffer);
                long count = Encoding.UTF8.GetBytes(value.AsSpan(), bufferWriter);
                WriteInt32(null, (int)count);
                foreach (ReadOnlyMemory<byte> segment in bufferWriter.GetReadOnlySequence())
                {
                    WriteBytes(segment.Span);
                }
                return;
            }
#endif
            byte[] encodedBytes = ArrayPool<byte>.Shared.Rent(maxByteCount);
            try
            {
                int count = Encoding.UTF8.GetBytes(value, 0, value.Length, encodedBytes, 0);
                WriteInt32(null, count);
                WriteBytes(encodedBytes.AsSpan(0, count));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(encodedBytes);
            }
        }

#if NET5_0_OR_GREATER
        /// <summary>
        /// Encodes a string as UTF-8 straight into the buffer writer, behind its
        /// length, without an intermediate buffer.
        /// </summary>
        /// <param name="value">The string.</param>
        /// <param name="maxByteCount">The most bytes the string encodes to.</param>
        private void WriteStringToBufferWriter(string value, int maxByteCount)
        {
            // a string is encoded behind room for its length, which is filled in
            // afterwards: one pass over the string and no copy. That takes room for the
            // most bytes the string can encode to: where the writer has not got that
            // at hand, a short string gets it anyway, which a writer over chunks may
            // provide by copying.
            const int maxContiguousByteCount = 1024;
            int required = sizeof(int) + maxByteCount;
            Span<byte> span = GetSpan(sizeof(int) + 1);
            if (span.Length < required && maxByteCount <= maxContiguousByteCount)
            {
                span = GetSpan(required);
            }
            if (span.Length >= required)
            {
                int count = Encoding.UTF8.GetBytes(value, span[sizeof(int)..]);
                BinaryPrimitives.WriteInt32LittleEndian(span, count);
                Advance(sizeof(int) + count);
                return;
            }

            // a long one is counted first, so it can go to the writer in pieces of
            // whatever size the writer has at hand.
            int byteCount = Encoding.UTF8.GetByteCount(value);
            WriteInt32(null, byteCount);
            CommitBuffer();
            long written = Encoding.UTF8.GetBytes(value.AsSpan(), m_bufferWriter!);
            m_bufferPosition += (int)written;
        }
#endif

        /// <inheritdoc/>
        public void WriteDateTime(string? fieldName, DateTimeUtc value)
        {
            WriteInt64(null, value.Value);
        }

        /// <inheritdoc/>
        public void WriteGuid(string? fieldName, Uuid value)
        {
#if NET6_0_OR_GREATER
            Span<byte> bytes = stackalloc byte[16];
            value.Guid.TryWriteBytes(bytes);
            WriteBytes(bytes);
#else
            if (BitConverter.IsLittleEndian)
            {
                // the memory layout of a Guid is the layout of ToByteArray
                // (little endian a, b and c then d to k) on little endian.
                Span<byte> bytes = stackalloc byte[16];
                Unsafe.WriteUnaligned(ref bytes[0], value.Guid);
                WriteBytes(bytes);
                return;
            }
            WriteBytes(value.ToByteArray());
#endif
        }

        /// <inheritdoc/>
        public void WriteByteString(string? fieldName, ByteString value)
        {
            if (value.IsEmpty)
            {
                WriteInt32(null, value.IsNull ? -1 : 0);
                return;
            }

            if (Context.MaxByteStringLength > 0 && Context.MaxByteStringLength < value.Length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxByteStringLength {0} < {1}",
                    Context.MaxByteStringLength,
                    value.Length);
            }

            WriteInt32(null, value.Length);
            WriteBytes(value.Span);
        }

        /// <inheritdoc/>
        public void WriteByteString(string? fieldName, ReadOnlySpan<byte> value)
        {
            // == compares memory reference, comparing to empty means we compare to the default
            // If null array is converted to span the span is default
            if (value == ReadOnlySpan<byte>.Empty)
            {
                WriteInt32(null, -1);
                return;
            }

            if (Context.MaxByteStringLength > 0 && Context.MaxByteStringLength < value.Length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxByteStringLength {0} < {1}",
                    Context.MaxByteStringLength,
                    value.Length);
            }

            WriteInt32(null, value.Length);
            WriteBytes(value);
        }

        /// <summary>
        /// Writes a byte string to the stream.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public void WriteByteString(string? fieldName, ReadOnlySequence<byte> value)
        {
            if (value.IsEmpty)
            {
                WriteInt32(null, -1);
                return;
            }

            if (Context.MaxByteStringLength > 0 && Context.MaxByteStringLength < value.Length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxByteStringLength {0} < {1}",
                    Context.MaxByteStringLength,
                    value.Length);
            }

            WriteInt32(null, (int)value.Length);
            foreach (ReadOnlyMemory<byte> element in value)
            {
                WriteBytes(element.Span);
            }
        }

        /// <inheritdoc/>
        public void WriteXmlElement(string? fieldName, XmlElement value)
        {
            if (value.IsEmpty)
            {
                WriteInt32(null, -1);
                return;
            }

            WriteString(fieldName, value.OuterXml);
        }

        /// <inheritdoc/>
        public void WriteNodeId(string? fieldName, NodeId value)
        {
            // write a null node id.
            if (value.IsNull)
            {
                WriteUInt16(null, 0);
                return;
            }

            IdType idType = value.IdType;
            ushort namespaceIndex = value.NamespaceIndex;

            if (m_namespaceMappings != null)
            {
                namespaceIndex = MapNamespaceIndex(namespaceIndex);
            }

            // get the node encoding.
            byte encoding = GetNodeIdEncoding(idType, in value, namespaceIndex);

            // write the encoding.
            WriteByte(null, encoding);

            // write the node.
            WriteNodeIdBody(encoding, in value, namespaceIndex);
        }

        /// <inheritdoc/>
        public void WriteExpandedNodeId(string? fieldName, ExpandedNodeId value)
        {
            // write a null node id.
            if (value.IsNull)
            {
                WriteUInt16(null, 0);
                return;
            }

            NodeId innerNodeId = value.InnerNodeId;
            string? namespaceUri = value.NamespaceUri;
            uint serverIndex = value.ServerIndex;

            ushort namespaceIndex = value.NamespaceIndex;

            if (m_namespaceMappings != null)
            {
                namespaceIndex = MapNamespaceIndex(namespaceIndex);
            }

            if (m_serverMappings != null)
            {
                serverIndex = MapServerIndex(serverIndex);
            }

            // get the node encoding.
            byte encoding = GetNodeIdEncoding(innerNodeId.IdType, in innerNodeId, namespaceIndex);

            // add the bit indicating a uri string is encoded as well.
            if (!string.IsNullOrEmpty(namespaceUri))
            {
                encoding |= 0x80;
            }

            // add the bit indicating a server index.
            if (serverIndex > 0)
            {
                encoding |= 0x40;
            }

            // write the encoding.
            WriteByte(null, encoding);

            // write the node id.
            WriteNodeIdBody(encoding, in innerNodeId, namespaceIndex);

            // write the namespace uri.
            if ((encoding & 0x80) != 0)
            {
                WriteString(null, namespaceUri);
            }

            // write the server index.
            if ((encoding & 0x40) != 0)
            {
                WriteUInt32(null, serverIndex);
            }
        }

        /// <inheritdoc/>
        public void WriteStatusCode(string? fieldName, StatusCode value)
        {
            WriteUInt32(null, value.Code);
        }

        /// <inheritdoc/>
        public void WriteDiagnosticInfo(string? fieldName, DiagnosticInfo? value)
        {
            WriteDiagnosticInfo(value, 0);
        }

        /// <inheritdoc/>
        public void WriteQualifiedName(string? fieldName, QualifiedName value)
        {
            ushort namespaceIndex = value.NamespaceIndex;

            if (m_namespaceMappings != null)
            {
                namespaceIndex = MapNamespaceIndex(namespaceIndex);
            }

            WriteUInt16(null, namespaceIndex);
            WriteString(null, value.Name);
        }

        /// <inheritdoc/>
        public void WriteLocalizedText(string? fieldName, LocalizedText value)
        {
            // check for null.
            if (value.IsNull)
            {
                WriteByte(null, 0);
                return;
            }

            // calculate the encoding.
            byte encoding = 0;

            if (value.Locale != null)
            {
                encoding |= (byte)LocalizedTextEncodingBits.Locale;
            }

            if (value.Text != null)
            {
                encoding |= (byte)LocalizedTextEncodingBits.Text;
            }

            // write the encoding.
            WriteByte(null, encoding);

            // write the fields.
            if ((encoding & (byte)LocalizedTextEncodingBits.Locale) != 0)
            {
                WriteString(null, value.Locale);
            }

            if ((encoding & (byte)LocalizedTextEncodingBits.Text) != 0)
            {
                WriteString(null, value.Text);
            }
        }

        /// <inheritdoc/>
        public void WriteVariant(string? fieldName, in Variant value)
        {
            // Every Variant counts as a nesting level, also a scalar that
            // cannot nest: BinaryDecoder.ReadVariant counts each one, so an
            // encoder that skipped them could emit a message one level deeper
            // than its own peer accepts.
            TypeInfo typeInfo = value.TypeInfo;
            BuiltInType builtInType = typeInfo.BuiltInType;
            if (typeInfo.IsScalar &&
                builtInType != BuiltInType.DataValue &&
                builtInType != BuiltInType.ExtensionObject)
            {
                // A scalar that cannot nest writes no value below its own
                // level: checking the level is all CheckAndIncrementNestingLevel
                // would do that matters, without the stack check, the
                // increment and the try/finally.
                if (m_nestingLevel > Context.MaxEncodingNestingLevels)
                {
                    throw NestingLevelExceeded();
                }
                WriteVariantValue(in value, typeInfo, false);
                return;
            }

            CheckAndIncrementNestingLevel();

            try
            {
                WriteVariantValue(in value, typeInfo, false);
            }
            finally
            {
                m_nestingLevel--;
            }
        }

        /// <inheritdoc/>
        public void WriteDataValue(string? fieldName, in DataValue value)
        {
            // check for null/default.
            if (value.IsNull)
            {
                WriteByte(null, 0);
                return;
            }

            // calculate the encoding.
            byte encoding = 0;

            Variant wrappedValue = value.WrappedValue;
            if (!wrappedValue.IsNull)
            {
                encoding |= (byte)DataValueEncodingBits.Value;
            }

            uint statusCode = value.StatusCodeValue;
            if (statusCode != 0)
            {
                encoding |= (byte)DataValueEncodingBits.StatusCode;
            }

            DateTimeUtc sourceTimestamp = value.SourceTimestamp;
            ushort sourcePicoseconds = 0;
            if (sourceTimestamp != DateTimeUtc.MinValue)
            {
                encoding |= (byte)DataValueEncodingBits.SourceTimestamp;

                sourcePicoseconds = value.SourcePicoseconds;
                if (sourcePicoseconds != 0)
                {
                    encoding |= (byte)DataValueEncodingBits.SourcePicoseconds;
                }
            }

            DateTimeUtc serverTimestamp = value.ServerTimestamp;
            ushort serverPicoseconds = 0;
            if (serverTimestamp != DateTimeUtc.MinValue)
            {
                encoding |= (byte)DataValueEncodingBits.ServerTimestamp;

                serverPicoseconds = value.ServerPicoseconds;
                if (serverPicoseconds != 0)
                {
                    encoding |= (byte)DataValueEncodingBits.ServerPicoseconds;
                }
            }

            // write the encoding.
            WriteByte(null, encoding);

            // write the fields of the data value structure.
            if ((encoding & (byte)DataValueEncodingBits.Value) != 0)
            {
                WriteVariant(null, wrappedValue);
            }

            if ((encoding & (byte)DataValueEncodingBits.StatusCode) != 0)
            {
                WriteUInt32(null, statusCode);
            }

            if ((encoding & (byte)DataValueEncodingBits.SourceTimestamp) != 0)
            {
                WriteDateTime(null, sourceTimestamp);

                if ((encoding & (byte)DataValueEncodingBits.SourcePicoseconds) != 0)
                {
                    WriteUInt16(null, sourcePicoseconds);
                }
            }

            if ((encoding & (byte)DataValueEncodingBits.ServerTimestamp) != 0)
            {
                WriteDateTime(null, serverTimestamp);

                if ((encoding & (byte)DataValueEncodingBits.ServerPicoseconds) != 0)
                {
                    WriteUInt16(null, serverPicoseconds);
                }
            }
        }

        /// <inheritdoc/>
        public void WriteExtensionObject(string? fieldName, ExtensionObject value)
        {
            value.ValidateForwarding(this, m_namespaceMappings, m_serverMappings);
            if (m_undefinedIndexesAreUnknown)
            {
                value.ValidateTables(
                    isMapped: m_translatesBodies,
                    Math.Min(m_definedNamespaces, Context.NamespaceUris.Count),
                    Math.Min(m_definedServers, Context.ServerUris.Count));
            }
            // check for null.
            if (value.IsNull)
            {
                WriteNodeId(null, NodeId.Null);
                WriteByte(null, (byte)ExtensionObjectEncoding.None);
                return;
            }

            if (m_usedNamespaces != null && value.CapturePolicy != null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingError,
                    "The body of the ExtensionObject {0} has to be resolved to find the indexes in it.",
                    value.TypeId);
            }

            int definedNamespaces = m_definedNamespaces;
            int definedServers = m_definedServers;
            // A JSON body is only decoded to find the indexes in it: this encoder cannot write it.
            if ((m_translatesBodies &&
                    (m_usedNamespaces != null || value.Encoding != ExtensionObjectEncoding.Json)) ||
                value.HasOtherIndexesThan(
                    Context, m_namespaceMappings, m_serverMappings, m_writtenNamespaceUris, m_writtenServerUris))
            {
                // the indexes in an encoded body are not those to write.
                bool isEncoded = value.Encoding != ExtensionObjectEncoding.EncodeableObject;
                if (m_translatesBodies && isEncoded)
                {
                    // the context can have got other indexes since the value was created
                    m_definedMappings ??= new DefinedIndexMappings(m_definedNamespaces, m_definedServers);
                    value = value.WithDefinedIndexes(Context, m_definedMappings, appendUris: false);
                }
                value = value.WithDecodedBody(Context);
                if (isEncoded && value.Encoding == ExtensionObjectEncoding.EncodeableObject)
                {
                    // what the body cannot use is unknown now, so the context has all other indexes
                    definedNamespaces = int.MaxValue;
                    definedServers = int.MaxValue;
                }
            }

            // write the type id.
            ExpandedNodeId typeId = value.TypeId;

            if (value.TryGetValue(out IEncodeable? encodeable))
            {
                typeId = encodeable!.BinaryEncodingId;
            }

            var localTypeId = ExpandedNodeId.ToNodeId(typeId, Context.NamespaceUris);
            bool hasTypeUri = !string.IsNullOrEmpty(typeId.NamespaceUri);
            // The context can know the namespace of the type since the message has its indexes.
            bool isTypeUndefined = hasTypeUri && localTypeId.NamespaceIndex >= m_typeNamespaces;

            if ((localTypeId.IsNull && !typeId.IsNull) || isTypeUndefined)
            {
                if (value.CapturePolicy != null)
                {
                    throw new ServiceResultException(StatusCodes.BadEncodingError, "Unmapped retained TypeId.");
                }
                if ((encodeable != null || isTypeUndefined) && m_usedNamespaces == null)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Cannot encode bodies of type '{0}' in ExtensionObject unless the NamespaceUri ({1}) is in the encoder's NamespaceTable.",
                        encodeable?.GetType().FullName ?? typeId.InnerNodeId.ToString(),
                        typeId.NamespaceUri ?? string.Empty);
                }

                localTypeId = NodeId.Null;
            }

            // the index is that of the URI, whether the value can use it or not
            int outerDefinedNamespaces = m_definedNamespaces;
            m_definedNamespaces = hasTypeUri ? int.MaxValue : outerDefinedNamespaces;
            WriteNodeId(null, localTypeId);
            m_definedNamespaces = outerDefinedNamespaces;

            if (m_usedNamespaces != null)
            {
                if (value.Encoding == ExtensionObjectEncoding.Json)
                {
                    // only JSON can write this body, and it has no indexes.
                    return;
                }
                if (encodeable != null)
                {
                    // JSON writes the DataType and not its binary encoding.
                    WriteNodeId(null, ExpandedNodeId.ToNodeId(encodeable.TypeId, Context.NamespaceUris));
                }
            }

            // determine the encoding type.
            byte encoding;
            if (value.Encoding == ExtensionObjectEncoding.EncodeableObject)
            {
                encoding = (byte)ExtensionObjectEncoding.Binary;
            }
            else
            {
                encoding = (byte)value.Encoding;
            }

            XmlElement xml = default;
            bool isBinary = value.TryGetAsBinary(out ByteString bytes);
            bool isXml = !isBinary && value.TryGetAsXml(out xml);

            // Part 6 5.2.2.15: the Length of an encoded body is the byte count
            // of the body, so a null ByteString or XmlElement body (Length -1)
            // is not a valid body. Encoding 0x00 is "no body is encoded".
            if ((isBinary && bytes.IsNull) || (isXml && xml.IsEmpty))
            {
                WriteByte(null, (byte)ExtensionObjectEncoding.None);
                return;
            }

            // write the encoding type.
            WriteByte(null, encoding);

            // write binary bodies.
            if (isBinary)
            {
                WriteByteString(null, bytes);
                return;
            }

            // write XML bodies.
            if (isXml)
            {
                WriteXmlElement(null, xml);
                return;
            }

            // write encodeable bodies.
            if (encodeable == null)
            {
                if (value.Encoding == ExtensionObjectEncoding.None)
                {
                    // nothing more to do for null bodies == None.
                    return;
                }

                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingError,
                    "Cannot encode extension object '{0}'.",
                    value);
            }

            int outerDefinedServers = m_definedServers;
            m_definedNamespaces = definedNamespaces;
            m_definedServers = definedServers;
            WriteEncodeableBody(encodeable);
            m_definedNamespaces = outerDefinedNamespaces;
            m_definedServers = outerDefinedServers;
        }

        /// <summary>
        /// Writes the length and the fields of a decoded body.
        /// </summary>
        private void WriteEncodeableBody(IEncodeable encodeable)
        {
            // check if it possible to write the extension directly to the stream.
            BinaryWriter? writer = m_writer;
            if (writer?.BaseStream.CanSeek == true)
            {
                long start = writer.BaseStream.Position;

                // write a placeholder for the body length.
                WriteInt32(null, -1);

                // count the body against the nesting budget like the
                // non-seekable path and BinaryDecoder.ReadExtensionObject.
                WriteEncodeable(encodeable);

                // update body length.
                long delta = writer.BaseStream.Position - start;

                writer.Seek((int)-delta, SeekOrigin.Current);
                WriteInt32(null, (int)(delta - 4));
                writer.Seek((int)(delta - 4), SeekOrigin.Current);
            }
            // a buffer writer that can go back takes the body directly as well.
            else if (m_bufferWriter is IPatchableBufferWriter patchable)
            {
                int start = m_bufferPosition;

                // write a placeholder for the body length.
                WriteInt32(null, -1);

                WriteEncodeable(encodeable);

                // update body length.
                int distance = m_bufferPosition - start;
                CommitBuffer();
                Span<byte> lengthBytes = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, distance - sizeof(int));
                patchable.Patch(distance, lengthBytes);
            }
            // must pre-encode and then write the bytes.
            else
            {
                using var encoder = new BinaryEncoder(Context);

                // The nested encoder writes the same payload the seekable path
                // writes inline, so it must see the same namespace/server
                // mappings and continue this encoder's nesting budget.
                encoder.m_namespaceMappings = m_namespaceMappings;
                encoder.m_serverMappings = m_serverMappings;
                encoder.m_writtenNamespaceUris = m_writtenNamespaceUris;
                encoder.m_writtenServerUris = m_writtenServerUris;
                encoder.m_undefinedIndexesAreUnknown = m_undefinedIndexesAreUnknown;
                encoder.m_translatesBodies = m_translatesBodies;
                encoder.m_definedNamespaces = m_definedNamespaces;
                encoder.m_definedServers = m_definedServers;
                encoder.m_typeNamespaces = m_typeNamespaces;
                encoder.m_definedMappings = m_definedMappings;
                encoder.m_usedNamespaces = m_usedNamespaces;
                encoder.m_usedServers = m_usedServers;
                encoder.m_nestingLevel = m_nestingLevel;

                encoder.WriteEncodeable(encodeable);
                byte[] body = encoder.CloseAndReturnBuffer() ?? [];

                // The body length is not a ByteString on the wire: the seekable
                // path above and BinaryDecoder.ReadExtensionObject both write
                // and read a plain Int32 length without applying
                // MaxByteStringLength, so do not apply it here either.
                WriteInt32(null, body.Length);
                WriteBytes(body);
            }
        }

        /// <inheritdoc/>
        public void WriteEncodeable<T>(string? fieldName, T value)
            where T : IEncodeable, new()
        {
            // a value type is never null, and the JIT drops the check for it.
            if (value is null)
            {
                // create a default object if a null object specified.
                value = new T();
            }
            WriteEncodeable(value);
        }

        /// <inheritdoc/>
        public void WriteEncodeable<T>(string? fieldName,
            T value,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            // a value type is never null, and the JIT drops the check for it.
            if (value is null)
            {
                // create a default object if a null object specified.
                if (!Context.Factory.TryGetEncodeableType(encodeableTypeId, out IEncodeableType? activator))
                {
                    throw ServiceResultException.Create(StatusCodes.BadEncodingError,
                        "Cannot create default instance of type T because activator is not registered.");
                }
                value = (T)activator.CreateInstance();
            }
            WriteEncodeable(value);
        }

        /// <inheritdoc/>
        public void WriteEncodeableAsExtensionObject<T>(string? fieldName, T value) where T : IEncodeable
        {
            WriteExtensionObject(fieldName, new ExtensionObject(value));
        }

        /// <inheritdoc/>
        public void WriteEnumerated<T>(string? fieldName, T value) where T : struct, Enum
        {
            WriteInt32(null, EnumHelper.EnumToInt32(value));
        }

        /// <inheritdoc/>
        public void WriteEnumerated(string? fieldName, EnumValue value)
        {
            WriteInt32(null, value.Value);
        }

        /// <inheritdoc/>
        public void WriteBooleanArray(string? fieldName, ArrayOf<bool> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteBoolean(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteSByteArray(string? fieldName, ArrayOf<sbyte> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents (single byte elements, endianness independent).
#if NETSTANDARD2_0 || NETFRAMEWORK
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteSByte(null, values[ii]);
            }
#else
            WriteBytes(MemoryMarshal.AsBytes(values.Span));
#endif
        }

        /// <inheritdoc/>
        public void WriteByteArray(string? fieldName, ArrayOf<byte> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            if (MemoryMarshal.TryGetArray(values.Memory, out ArraySegment<byte> segment) && segment.Array != null)
            {
                WriteBytes(segment.Array.AsSpan(segment.Offset, segment.Count));
            }
            else
            {
                for (int ii = 0; ii < values.Count; ii++)
                {
                    WriteByte(null, values[ii]);
                }
            }
        }

        /// <inheritdoc/>
        public void WriteInt16Array(string? fieldName, ArrayOf<short> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            WriteFixedWidthArray(values.Span);
        }

        /// <inheritdoc/>
        public void WriteUInt16Array(string? fieldName, ArrayOf<ushort> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            WriteFixedWidthArray(values.Span);
        }

        /// <inheritdoc/>
        public void WriteInt32Array(string? fieldName, ArrayOf<int> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            WriteFixedWidthArray(values.Span);
        }

        /// <inheritdoc/>
        public void WriteUInt32Array(string? fieldName, ArrayOf<uint> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            WriteFixedWidthArray(values.Span);
        }

        /// <inheritdoc/>
        public void WriteInt64Array(string? fieldName, ArrayOf<long> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            WriteFixedWidthArray(values.Span);
        }

        /// <inheritdoc/>
        public void WriteUInt64Array(string? fieldName, ArrayOf<ulong> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            WriteFixedWidthArray(values.Span);
        }

        /// <inheritdoc/>
        public void WriteFloatArray(string? fieldName, ArrayOf<float> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            WriteFixedWidthArray(values.Span);
        }

        /// <inheritdoc/>
        public void WriteDoubleArray(string? fieldName, ArrayOf<double> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            WriteFixedWidthArray(values.Span);
        }

        /// <inheritdoc/>
        public void WriteStringArray(string? fieldName, ArrayOf<string> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteString(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteDateTimeArray(string? fieldName, ArrayOf<DateTimeUtc> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteDateTime(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteGuidArray(string? fieldName, ArrayOf<Uuid> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteGuid(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteByteStringArray(string? fieldName, ArrayOf<ByteString> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteByteString(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteXmlElementArray(string? fieldName, ArrayOf<XmlElement> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteXmlElement(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteNodeIdArray(string? fieldName, ArrayOf<NodeId> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteNodeId(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteExpandedNodeIdArray(string? fieldName, ArrayOf<ExpandedNodeId> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteExpandedNodeId(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteStatusCodeArray(string? fieldName, ArrayOf<StatusCode> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteStatusCode(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteDiagnosticInfoArray(string? fieldName, ArrayOf<DiagnosticInfo> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteDiagnosticInfo(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteQualifiedNameArray(string? fieldName, ArrayOf<QualifiedName> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteQualifiedName(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteLocalizedTextArray(string? fieldName, ArrayOf<LocalizedText> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteLocalizedText(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteVariantArray(string? fieldName, ArrayOf<Variant> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            ReadOnlySpan<Variant> span = values.Span;
            for (int ii = 0; ii < span.Length; ii++)
            {
                WriteVariant(null, in span[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteDataValueArray(string? fieldName, ArrayOf<DataValue> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            ReadOnlySpan<DataValue> span = values.Span;
            for (int ii = 0; ii < span.Length; ii++)
            {
                WriteDataValue(null, in span[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteExtensionObjectArray(string? fieldName, ArrayOf<ExtensionObject> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteExtensionObject(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteEncodeableArrayAsExtensionObjects<T>(string? fieldName, ArrayOf<T> values)
            where T : IEncodeable
        {
            WriteExtensionObjectArray(fieldName, values.ConvertAll(v => new ExtensionObject(v)));
        }

        /// <inheritdoc/>
        public void WriteEncodeableArray<T>(string? fieldName, ArrayOf<T> values)
            where T : IEncodeable, new()
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteEncodeable(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteEncodeableArray<T>(string? fieldName,
            ArrayOf<T> values,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteEncodeable(null, values[ii], encodeableTypeId);
            }
        }

        /// <inheritdoc/>
        public void WriteEncodeableMatrix<T>(string? fieldName, MatrixOf<T> values)
            where T : IEncodeable, new()
        {
            // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.2.5
            WriteInlineMatrix(values, false,
                static (e, v) => e.WriteEncodeable(null, v));
        }

        /// <inheritdoc/>
        public void WriteEncodeableMatrix<T>(string? fieldName,
            MatrixOf<T> values,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.2.5
            WriteInlineMatrix(values, false,
                (e, v) => e.WriteEncodeable(null, v, encodeableTypeId));
        }

        /// <inheritdoc/>
        public void WriteEnumeratedArray<T>(string? fieldName, ArrayOf<T> values)
            where T : struct, Enum
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteEnumerated(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteEnumeratedArray(string? fieldName, ArrayOf<EnumValue> values)
        {
            // write length.
            if (WriteArrayLength(values))
            {
                return;
            }

            // write contents.
            for (int ii = 0; ii < values.Count; ii++)
            {
                WriteEnumerated(null, values[ii]);
            }
        }

        /// <inheritdoc/>
        public void WriteVariantValue(string? fieldName, in Variant value)
        {
            WriteVariantValue(in value, true);
        }

        /// <inheritdoc/>
        public void WriteSwitchField(uint switchField, out string? fieldName)
        {
            fieldName = null;
            WriteUInt32("SwitchField", switchField);
        }

        /// <inheritdoc/>
        public void WriteEncodingMask(uint encodingMask)
        {
            WriteUInt32("EncodingMask", encodingMask);
        }

        /// <summary>
        /// Write variant value either in raw mode (just the value)
        /// or with type information.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteVariantValue(in Variant value, bool writeRawValue)
        {
            // Snapshot the type info once; Variant is immutable so repeated
            // value.TypeInfo property reads would each copy the struct.
            WriteVariantValue(in value, value.TypeInfo, writeRawValue);
        }

        /// <summary>
        /// Write variant value with the type info of the value.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteVariantValue(in Variant value, TypeInfo typeInfo, bool writeRawValue)
        {
            BuiltInType builtInType = typeInfo.BuiltInType;

            // check for null.
            if (value.IsNull ||
                typeInfo.IsUnknown ||
                builtInType == BuiltInType.Null)
            {
                if (!writeRawValue)
                {
                    WriteByte(null, 0);
                }
                return;
            }

            // An empty matrix Variant has no valid ArrayDimensions (all must
            // be > 0): "If one or more dimensions has a length <= 0 then the
            // ArrayLength is 0" and the dimensions are omitted, i.e. it is an
            // empty array (OPC 10000-6 5.2.2.16).
            if (!writeRawValue && value.IsEmptyMatrix)
            {
                WriteVariantValue(value.ToEmptyArray(), false);
                return;
            }

            // A multi-dimensional structure field is written as an inline
            // matrix even when the Variant lost the matrix type info (a null
            // or an empty MatrixOf). See OPC 10000-6 5.2.5.
            if (writeRawValue && !typeInfo.IsScalar)
            {
                bool isInlineMatrix = value.IsInlineMatrix(out bool isNullMatrix);
                if (isInlineMatrix || !typeInfo.IsArray)
                {
                    WriteInlineMatrix(in value, builtInType, isNullMatrix);
                    return;
                }
            }

            // encode enums as int32.
            byte encodingByte = (byte)builtInType;
            if (builtInType == BuiltInType.Enumeration)
            {
                encodingByte = (byte)BuiltInType.Int32;
            }

            // Each form is written by its own method. A Variant nested in a Variant
            // array, a DataValue or an ExtensionObject recurses through here, and a
            // single method holding the temporaries of all three switches made every
            // nesting level cost several KB of stack.
            if (typeInfo.IsScalar)
            {
                WriteScalarVariantValue(in value, builtInType, encodingByte, writeRawValue);
            }
            else if (typeInfo.IsArray)
            {
                WriteArrayVariantValue(in value, builtInType, encodingByte, writeRawValue);
            }
            else
            {
                WriteMatrixVariantValue(in value, builtInType, encodingByte);
            }
        }

        /// <summary>
        /// Writes a scalar Variant value.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteScalarVariantValue(
            in Variant value,
            BuiltInType builtInType,
            byte encodingByte,
            bool writeRawValue)
        {
            // Write scalar
            if (!writeRawValue)
            {
                WriteByte(null, encodingByte);
            }
            switch (builtInType)
            {
                case BuiltInType.Boolean:
                    WriteBoolean(null, value.GetBoolean());
                    return;
                case BuiltInType.SByte:
                    WriteSByte(null, value.GetSByte());
                    return;
                case BuiltInType.Byte:
                    WriteByte(null, value.GetByte());
                    return;
                case BuiltInType.Int16:
                    WriteInt16(null, value.GetInt16());
                    return;
                case BuiltInType.UInt16:
                    WriteUInt16(null, value.GetUInt16());
                    return;
                case BuiltInType.Int32:
                    WriteInt32(null, value.GetInt32());
                    return;
                case BuiltInType.UInt32:
                    WriteUInt32(null, value.GetUInt32());
                    return;
                case BuiltInType.Int64:
                    WriteInt64(null, value.GetInt64());
                    return;
                case BuiltInType.UInt64:
                    WriteUInt64(null, value.GetUInt64());
                    return;
                case BuiltInType.Float:
                    WriteFloat(null, value.GetFloat());
                    return;
                case BuiltInType.Double:
                    WriteDouble(null, value.GetDouble());
                    return;
                case BuiltInType.String:
                    WriteString(null, value.GetString());
                    return;
                case BuiltInType.DateTime:
                    WriteDateTime(null, value.GetDateTime());
                    return;
                case BuiltInType.Guid:
                    WriteGuid(null, value.GetGuid());
                    return;
                case BuiltInType.ByteString:
                    WriteByteString(null, value.GetByteString());
                    return;
                case BuiltInType.XmlElement:
                    WriteXmlElement(null, value.GetXmlElement());
                    return;
                case BuiltInType.NodeId:
                    WriteNodeId(null, value.GetNodeId());
                    return;
                case BuiltInType.ExpandedNodeId:
                    WriteExpandedNodeId(null, value.GetExpandedNodeId());
                    return;
                case BuiltInType.StatusCode:
                    WriteStatusCode(null, value.GetStatusCode());
                    return;
                case BuiltInType.QualifiedName:
                    WriteQualifiedName(null, value.GetQualifiedName());
                    return;
                case BuiltInType.LocalizedText:
                    WriteLocalizedText(null, value.GetLocalizedText());
                    return;
                case BuiltInType.ExtensionObject:
                    WriteExtensionObject(null, value.GetExtensionObject());
                    return;
                case BuiltInType.DataValue:
                    WriteDataValue(null, value.GetDataValue());
                    return;
                case BuiltInType.Enumeration:
                    WriteEnumerated(null, value.GetEnumeration());
                    return;
                case BuiltInType.Null:
                case BuiltInType.Variant:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                case BuiltInType.DiagnosticInfo:
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Unexpected type encountered while encoding a Variant: {0}",
                        builtInType);
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected BuiltInType {builtInType}");
            }
        }

        /// <summary>
        /// Writes a one-dimensional Variant array value.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteArrayVariantValue(
            in Variant value,
            BuiltInType builtInType,
            byte encodingByte,
            bool writeRawValue)
        {
            // Write arrays

            if (!writeRawValue)
            {
                WriteByte(
                    null,
                    (byte)(encodingByte | (byte)VariantArrayEncodingBits.Array));
            }

            switch (builtInType)
            {
                case BuiltInType.Boolean:
                    WriteBooleanArray(null, value.GetBooleanArray());
                    break;
                case BuiltInType.SByte:
                    WriteSByteArray(null, value.GetSByteArray());
                    break;
                case BuiltInType.Byte:
                    WriteByteArray(null, value.GetByteArray());
                    break;
                case BuiltInType.Int16:
                    WriteInt16Array(null, value.GetInt16Array());
                    break;
                case BuiltInType.UInt16:
                    WriteUInt16Array(null, value.GetUInt16Array());
                    break;
                case BuiltInType.Int32:
                    WriteInt32Array(null, value.GetInt32Array());
                    break;
                case BuiltInType.UInt32:
                    WriteUInt32Array(null, value.GetUInt32Array());
                    break;
                case BuiltInType.Int64:
                    WriteInt64Array(null, value.GetInt64Array());
                    break;
                case BuiltInType.UInt64:
                    WriteUInt64Array(null, value.GetUInt64Array());
                    break;
                case BuiltInType.Float:
                    WriteFloatArray(null, value.GetFloatArray());
                    break;
                case BuiltInType.Double:
                    WriteDoubleArray(null, value.GetDoubleArray());
                    break;
                case BuiltInType.String:
                    WriteStringArray(null, value.GetStringArray());
                    break;
                case BuiltInType.DateTime:
                    WriteDateTimeArray(null, value.GetDateTimeArray());
                    break;
                case BuiltInType.Guid:
                    WriteGuidArray(null, value.GetGuidArray());
                    break;
                case BuiltInType.ByteString:
                    WriteByteStringArray(null, value.GetByteStringArray());
                    break;
                case BuiltInType.XmlElement:
                    WriteXmlElementArray(null, value.GetXmlElementArray());
                    break;
                case BuiltInType.NodeId:
                    WriteNodeIdArray(null, value.GetNodeIdArray());
                    break;
                case BuiltInType.ExpandedNodeId:
                    WriteExpandedNodeIdArray(null, value.GetExpandedNodeIdArray());
                    break;
                case BuiltInType.StatusCode:
                    WriteStatusCodeArray(null, value.GetStatusCodeArray());
                    break;
                case BuiltInType.QualifiedName:
                    WriteQualifiedNameArray(null, value.GetQualifiedNameArray());
                    break;
                case BuiltInType.LocalizedText:
                    WriteLocalizedTextArray(null, value.GetLocalizedTextArray());
                    break;
                case BuiltInType.ExtensionObject:
                    WriteExtensionObjectArray(null, value.GetExtensionObjectArray());
                    break;
                case BuiltInType.DataValue:
                    WriteDataValueArray(null, value.GetDataValueArray());
                    break;
                case BuiltInType.Enumeration:
                    WriteEnumeratedArray(null, value.GetEnumerationArray());
                    break;
                case BuiltInType.Variant:
                    WriteVariantArray(null, value.GetVariantArray());
                    break;
                case BuiltInType.DiagnosticInfo:
                case BuiltInType.Null:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Unexpected type encountered while encoding a Variant: {0}",
                        builtInType);
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected BuiltInType {builtInType}");
            }
        }

        /// <summary>
        /// Writes a Variant matrix value (Variant encoding, OPC 10000-6 5.2.2.16).
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteMatrixVariantValue(
            in Variant value,
            BuiltInType builtInType,
            byte encodingByte)
        {
            WriteByte(null, (byte)(
                encodingByte |
                (byte)VariantArrayEncodingBits.Array |
                (byte)VariantArrayEncodingBits.ArrayDimensions));
            int[] dim;
            switch (builtInType)
            {
                case BuiltInType.Boolean:
                {
                    MatrixOf<bool> matrix = value.GetBooleanMatrix();
                    WriteBooleanArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.SByte:
                {
                    MatrixOf<sbyte> matrix = value.GetSByteMatrix();
                    WriteSByteArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Byte:
                {
                    MatrixOf<byte> matrix = value.GetByteMatrix();
                    WriteByteArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Int16:
                {
                    MatrixOf<short> matrix = value.GetInt16Matrix();
                    WriteInt16Array(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.UInt16:
                {
                    MatrixOf<ushort> matrix = value.GetUInt16Matrix();
                    WriteUInt16Array(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Int32:
                {
                    MatrixOf<int> matrix = value.GetInt32Matrix();
                    WriteInt32Array(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Enumeration:
                {
                    MatrixOf<EnumValue> matrix = value.GetEnumerationMatrix();
                    WriteEnumeratedArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.UInt32:
                {
                    MatrixOf<uint> matrix = value.GetUInt32Matrix();
                    WriteUInt32Array(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Int64:
                {
                    MatrixOf<long> matrix = value.GetInt64Matrix();
                    WriteInt64Array(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.UInt64:
                {
                    MatrixOf<ulong> matrix = value.GetUInt64Matrix();
                    WriteUInt64Array(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Float:
                {
                    MatrixOf<float> matrix = value.GetFloatMatrix();
                    WriteFloatArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Double:
                {
                    MatrixOf<double> matrix = value.GetDoubleMatrix();
                    WriteDoubleArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.String:
                {
                    MatrixOf<string> matrix = value.GetStringMatrix();
                    WriteStringArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.DateTime:
                {
                    MatrixOf<DateTimeUtc> matrix = value.GetDateTimeMatrix();
                    WriteDateTimeArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Guid:
                {
                    MatrixOf<Uuid> matrix = value.GetGuidMatrix();
                    WriteGuidArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.ByteString:
                {
                    MatrixOf<ByteString> matrix = value.GetByteStringMatrix();
                    WriteByteStringArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.XmlElement:
                {
                    MatrixOf<XmlElement> matrix = value.GetXmlElementMatrix();
                    WriteXmlElementArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.NodeId:
                {
                    MatrixOf<NodeId> matrix = value.GetNodeIdMatrix();
                    WriteNodeIdArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.ExpandedNodeId:
                {
                    MatrixOf<ExpandedNodeId> matrix = value.GetExpandedNodeIdMatrix();
                    WriteExpandedNodeIdArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.StatusCode:
                {
                    MatrixOf<StatusCode> matrix = value.GetStatusCodeMatrix();
                    WriteStatusCodeArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.QualifiedName:
                {
                    MatrixOf<QualifiedName> matrix = value.GetQualifiedNameMatrix();
                    WriteQualifiedNameArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.LocalizedText:
                {
                    MatrixOf<LocalizedText> matrix = value.GetLocalizedTextMatrix();
                    WriteLocalizedTextArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.ExtensionObject:
                {
                    MatrixOf<ExtensionObject> matrix = value.GetExtensionObjectMatrix();
                    WriteExtensionObjectArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.DataValue:
                {
                    MatrixOf<DataValue> matrix = value.GetDataValueMatrix();
                    WriteDataValueArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.Variant:
                {
                    MatrixOf<Variant> matrix = value.GetVariantMatrix();
                    WriteVariantArray(null, matrix.ToArrayOf(out dim));
                    break;
                }
                case BuiltInType.DiagnosticInfo:
                case BuiltInType.Null:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Unexpected type encountered while encoding a Variant: {0}",
                        value.TypeInfo);
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected BuiltInType {value.TypeInfo}");
            }

            // write the dimensions for variant encoding after the array.
            // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.2.2.16
            ValidateMatrixDimensions(dim);
            WriteInt32Array(null, dim);

            // A multi-dimensional Variant (Part 6 5.2.2.16) must carry
            // ArrayDimensions where every entry is greater than zero and the
            // product equals the flattened element count. Refuse to emit
            // inconsistent dimensions (e.g. a zero dimension produced by an
            // empty matrix) instead of writing wire data a conforming peer
            // must reject with BadDecodingError. This validation is not
            // applied to the inline matrix (Part 6 5.2.5) of structure
            // fields, which may be empty (see WriteInlineMatrix).
            static void ValidateMatrixDimensions(int[] dimensions)
            {
                if (!MatrixOf.IsValidMatrix(dimensions))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Cannot encode a matrix Variant with inconsistent " +
                        "ArrayDimensions [{0}].",
                        string.Join(",", dimensions));
                }
            }
        }

        /// <summary>
        /// Writes the value of a multi-dimensional structure field with the
        /// inline matrix representation of OPC 10000-6 5.2.5 Table 28.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteInlineMatrix(in Variant value, BuiltInType builtInType, bool isNullMatrix)
        {
            // A null inline matrix is the same for every element type.
            if (isNullMatrix)
            {
                WriteInt32(null, -1);
                return;
            }
            switch (builtInType)
            {
                case BuiltInType.Boolean:
                    WriteInlineMatrix(value.GetBooleanMatrix(), isNullMatrix,
                        static (e, v) => e.WriteBoolean(null, v));
                    break;
                case BuiltInType.SByte:
                    WriteInlineMatrixFixed(value.GetSByteMatrix(), isNullMatrix);
                    break;
                case BuiltInType.Byte:
                    WriteInlineMatrixFixed(value.GetByteMatrix(), isNullMatrix);
                    break;
                case BuiltInType.Int16:
                    WriteInlineMatrixFixed(value.GetInt16Matrix(), isNullMatrix);
                    break;
                case BuiltInType.UInt16:
                    WriteInlineMatrixFixed(value.GetUInt16Matrix(), isNullMatrix);
                    break;
                case BuiltInType.Int32:
                    WriteInlineMatrixFixed(value.GetInt32Matrix(), isNullMatrix);
                    break;
                case BuiltInType.Enumeration:
                    // encode enums as int32.
                    WriteInlineMatrix(value.GetEnumerationMatrix(), isNullMatrix,
                        static (e, v) => e.WriteEnumerated(null, v));
                    break;
                case BuiltInType.UInt32:
                    WriteInlineMatrixFixed(value.GetUInt32Matrix(), isNullMatrix);
                    break;
                case BuiltInType.Int64:
                    WriteInlineMatrixFixed(value.GetInt64Matrix(), isNullMatrix);
                    break;
                case BuiltInType.UInt64:
                    WriteInlineMatrixFixed(value.GetUInt64Matrix(), isNullMatrix);
                    break;
                case BuiltInType.Float:
                    WriteInlineMatrixFixed(value.GetFloatMatrix(), isNullMatrix);
                    break;
                case BuiltInType.Double:
                    WriteInlineMatrixFixed(value.GetDoubleMatrix(), isNullMatrix);
                    break;
                case BuiltInType.String:
                    WriteInlineMatrix(value.GetStringMatrix(), isNullMatrix,
                        static (e, v) => e.WriteString(null, v));
                    break;
                case BuiltInType.DateTime:
                    WriteInlineMatrix(value.GetDateTimeMatrix(), isNullMatrix,
                        static (e, v) => e.WriteDateTime(null, v));
                    break;
                case BuiltInType.Guid:
                    WriteInlineMatrix(value.GetGuidMatrix(), isNullMatrix,
                        static (e, v) => e.WriteGuid(null, v));
                    break;
                case BuiltInType.ByteString:
                    WriteInlineMatrix(value.GetByteStringMatrix(), isNullMatrix,
                        static (e, v) => e.WriteByteString(null, v));
                    break;
                case BuiltInType.XmlElement:
                    WriteInlineMatrix(value.GetXmlElementMatrix(), isNullMatrix,
                        static (e, v) => e.WriteXmlElement(null, v));
                    break;
                case BuiltInType.NodeId:
                    WriteInlineMatrix(value.GetNodeIdMatrix(), isNullMatrix,
                        static (e, v) => e.WriteNodeId(null, v));
                    break;
                case BuiltInType.ExpandedNodeId:
                    WriteInlineMatrix(value.GetExpandedNodeIdMatrix(), isNullMatrix,
                        static (e, v) => e.WriteExpandedNodeId(null, v));
                    break;
                case BuiltInType.StatusCode:
                    WriteInlineMatrix(value.GetStatusCodeMatrix(), isNullMatrix,
                        static (e, v) => e.WriteStatusCode(null, v));
                    break;
                case BuiltInType.QualifiedName:
                    WriteInlineMatrix(value.GetQualifiedNameMatrix(), isNullMatrix,
                        static (e, v) => e.WriteQualifiedName(null, v));
                    break;
                case BuiltInType.LocalizedText:
                    WriteInlineMatrix(value.GetLocalizedTextMatrix(), isNullMatrix,
                        static (e, v) => e.WriteLocalizedText(null, v));
                    break;
                case BuiltInType.ExtensionObject:
                    WriteInlineMatrix(value.GetExtensionObjectMatrix(), isNullMatrix,
                        static (e, v) => e.WriteExtensionObject(null, v));
                    break;
                case BuiltInType.DataValue:
                    WriteInlineMatrix(value.GetDataValueMatrix(), isNullMatrix,
                        static (e, v) => e.WriteDataValue(null, v));
                    break;
                case BuiltInType.Variant:
                    WriteInlineMatrix(value.GetVariantMatrix(), isNullMatrix,
                        static (e, v) => e.WriteVariant(null, v));
                    break;
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                    // abstract numbers are Variants (as the decoder reads them)
                    if (!value.TryGetMatrix(out MatrixOf<Variant> numbers, builtInType))
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadEncodingError,
                            "Unexpected value encountered while encoding an inline matrix: {0}",
                            value.TypeInfo);
                    }
                    WriteInlineMatrix(numbers, false,
                        static (e, v) => e.WriteVariant(null, v));
                    break;
                case BuiltInType.DiagnosticInfo:
                case BuiltInType.Null:
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Unexpected type encountered while encoding an inline matrix: {0}",
                        value.TypeInfo);
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected BuiltInType {value.TypeInfo}");
            }
        }

        /// <summary>
        /// Writes an inline matrix (OPC 10000-6 5.2.5 Table 28): the Int32
        /// dimensions array (at least 2 dimensions, -1 for a null matrix)
        /// followed by the product of the dimensions values, each encoded
        /// sequentially without a length prefix. No values follow a null
        /// matrix or a matrix with a zero dimension.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteInlineMatrix<T>(
            MatrixOf<T> matrix,
            bool isNullMatrix,
            Action<BinaryEncoder, T> writeElement)
        {
            if (isNullMatrix || matrix.IsNull)
            {
                WriteInt32(null, -1);
                return;
            }

            ReadOnlySpan<T> values = matrix.Span;
            WriteInlineMatrixDimensions(matrix.Dimensions, values.Length);
            for (int ii = 0; ii < values.Length; ii++)
            {
                writeElement(this, values[ii]);
            }
        }

        /// <summary>
        /// Writes an inline matrix of a fixed width primitive type as the
        /// dimensions followed by the values as one block.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteInlineMatrixFixed<T>(MatrixOf<T> matrix, bool isNullMatrix)
            where T : unmanaged
        {
            if (isNullMatrix || matrix.IsNull)
            {
                WriteInt32(null, -1);
                return;
            }

            ReadOnlySpan<T> values = matrix.Span;
            WriteInlineMatrixDimensions(matrix.Dimensions, values.Length);
            WriteFixedWidthArray(values);
        }

        /// <summary>
        /// Writes the dimensions of an inline matrix (at least two, see
        /// <see cref="MatrixOf.GetInlineMatrixDimensions(int[], int)"/>) after
        /// checking the element count against
        /// <see cref="IServiceMessageContext.MaxArrayLength"/>, the limit the
        /// array encoding of the values enforces and a peer applies when
        /// decoding the matrix.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteInlineMatrixDimensions(int[] dimensions, int count)
        {
            WriteInt32Array(
                null,
                MatrixOf.GetValidatedInlineMatrixDimensions(
                    dimensions,
                    count,
                    Context.MaxArrayLength));
        }

        /// <summary>
        /// Writes a DiagnosticInfo to the stream.
        /// Ignores InnerDiagnosticInfo field if the nesting level
        /// <see cref="DiagnosticInfo.MaxInnerDepth"/> is exceeded.
        /// </summary>
        private void WriteDiagnosticInfo(DiagnosticInfo? value, int depth)
        {
            // check for null.
            if (value == null)
            {
                WriteByte(null, 0);
                return;
            }

            CheckAndIncrementNestingLevel();

            try
            {
                // calculate the encoding.
                byte encoding = 0;

                if (value.SymbolicId >= 0)
                {
                    encoding |= (byte)DiagnosticInfoEncodingBits.SymbolicId;
                }

                if (value.NamespaceUri >= 0)
                {
                    encoding |= (byte)DiagnosticInfoEncodingBits.NamespaceUri;
                }

                if (value.Locale >= 0)
                {
                    encoding |= (byte)DiagnosticInfoEncodingBits.Locale;
                }

                if (value.LocalizedText >= 0)
                {
                    encoding |= (byte)DiagnosticInfoEncodingBits.LocalizedText;
                }

                if (value.AdditionalInfo != null)
                {
                    encoding |= (byte)DiagnosticInfoEncodingBits.AdditionalInfo;
                }

                if (!value.InnerStatusCode.Equals(
                    StatusCodes.Good, StatusCodeComparison.AllBits))
                {
                    encoding |= (byte)DiagnosticInfoEncodingBits.InnerStatusCode;
                }

                if (value.InnerDiagnosticInfo != null)
                {
                    if (depth < DiagnosticInfo.MaxInnerDepth)
                    {
                        encoding |= (byte)DiagnosticInfoEncodingBits.InnerDiagnosticInfo;
                    }
                    else
                    {
                        Logger.InnerDiagnosticInfoDropped(DiagnosticInfo.MaxInnerDepth);
                    }
                }

                // write the encoding.
                WriteByte(null, encoding);

                // write the fields of the diagnostic info structure.
                if ((encoding & (byte)DiagnosticInfoEncodingBits.SymbolicId) != 0)
                {
                    WriteInt32(null, value.SymbolicId);
                }

                if ((encoding & (byte)DiagnosticInfoEncodingBits.NamespaceUri) != 0)
                {
                    WriteInt32(null, value.NamespaceUri);
                }

                if ((encoding & (byte)DiagnosticInfoEncodingBits.Locale) != 0)
                {
                    WriteInt32(null, value.Locale);
                }

                if ((encoding & (byte)DiagnosticInfoEncodingBits.LocalizedText) != 0)
                {
                    WriteInt32(null, value.LocalizedText);
                }

                if ((encoding & (byte)DiagnosticInfoEncodingBits.AdditionalInfo) != 0)
                {
                    WriteString(null, value.AdditionalInfo);
                }

                if ((encoding & (byte)DiagnosticInfoEncodingBits.InnerStatusCode) != 0)
                {
                    WriteStatusCode(null, value.InnerStatusCode);
                }

                if ((encoding & (byte)DiagnosticInfoEncodingBits.InnerDiagnosticInfo) != 0)
                {
                    WriteDiagnosticInfo(value.InnerDiagnosticInfo, depth + 1);
                }
            }
            finally
            {
                m_nestingLevel--;
            }
        }

        /// <summary>
        /// Write the length of an array. Returns true if the array is empty.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <exception cref="ServiceResultException"></exception>
        private bool WriteArrayLength<T>(ArrayOf<T> values)
        {
            // check for null.
            if (values.IsNull)
            {
                WriteInt32(null, -1);
                return true;
            }

            if (Context.MaxArrayLength > 0 && Context.MaxArrayLength < values.Count)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxArrayLength {0} < {1}",
                    Context.MaxArrayLength,
                    values.Count);
            }

            // write length.
            WriteInt32(null, values.Count);
            return values.Count == 0;
        }

        /// <summary>
        /// Writes a fixed-width unmanaged numeric array as raw little-endian
        /// bytes. On little-endian hosts the span is blitted in a single write;
        /// on big-endian hosts each element is byte-reversed to little-endian
        /// (OPC UA binary encoding is always little-endian).
        /// </summary>
        /// <typeparam name="T">The unmanaged element type.</typeparam>
        private void WriteFixedWidthArray<T>(ReadOnlySpan<T> values)
            where T : unmanaged
        {
            if (BitConverter.IsLittleEndian)
            {
                WriteBytes(MemoryMarshal.AsBytes(values));
                return;
            }

            int size = Unsafe.SizeOf<T>();
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(values);
            Span<byte> element = stackalloc byte[16];
            for (int offset = 0; offset < bytes.Length; offset += size)
            {
                Span<byte> slot = element[..size];
                bytes.Slice(offset, size).CopyTo(slot);
                slot.Reverse();
                WriteBytes(slot);
            }
        }

        /// <summary>
        /// Returns the node id encoding byte for a node id value.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static byte GetNodeIdEncoding(IdType idType, in NodeId nodeId, int namespaceIndex)
        {
            NodeIdEncodingBits encoding;
            switch (idType)
            {
                case IdType.String:
                    encoding = NodeIdEncodingBits.String;
                    break;
                case IdType.Guid:
                    encoding = NodeIdEncodingBits.Guid;
                    break;
                case IdType.Opaque:
                    encoding = NodeIdEncodingBits.ByteString;
                    break;
                default:
                    uint id = nodeId.NumericIdentifier;

                    if (id <= byte.MaxValue && namespaceIndex == 0)
                    {
                        encoding = NodeIdEncodingBits.TwoByte;
                        break;
                    }

                    if (id <= ushort.MaxValue && namespaceIndex <= byte.MaxValue)
                    {
                        encoding = NodeIdEncodingBits.FourByte;
                        break;
                    }

                    encoding = NodeIdEncodingBits.Numeric;
                    break;
            }

            return (byte)encoding;
        }

        /// <summary>
        /// Writes the body of a node id to the stream.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteNodeIdBody(byte encoding, in NodeId nodeId, ushort namespaceIndex)
        {
            // write the node id.
            switch ((NodeIdEncodingBits)(0x3F & encoding))
            {
                case NodeIdEncodingBits.TwoByte:
                    WriteByte(null, unchecked((byte)nodeId.NumericIdentifier));
                    break;
                case NodeIdEncodingBits.FourByte:
                    WriteByte(null, Convert.ToByte(namespaceIndex));
                    WriteUInt16(null, unchecked((ushort)nodeId.NumericIdentifier));
                    break;
                case NodeIdEncodingBits.Numeric:
                    WriteUInt16(null, namespaceIndex);
                    WriteUInt32(null, nodeId.NumericIdentifier);
                    break;
                case NodeIdEncodingBits.String:
                    WriteUInt16(null, namespaceIndex);
                    WriteString(null, nodeId.StringIdentifier);
                    break;
                case NodeIdEncodingBits.Guid:
                    WriteUInt16(null, namespaceIndex);
                    WriteGuid(null, nodeId.GuidIdentifier);
                    break;
                case NodeIdEncodingBits.ByteString:
                    WriteUInt16(null, namespaceIndex);
                    WriteByteString(null, nodeId.OpaqueIdentifier);
                    break;
            }
        }

        /// <summary>
        /// Write encodeable
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="value"></param>
        private void WriteEncodeable<T>(T value) where T : IEncodeable
        {
            CheckAndIncrementNestingLevel();
            try
            {
                // encode the object.
                value.Encode(this);
            }
            finally
            {
                m_nestingLevel--;
            }
        }

        /// <summary>
        /// Test and increment the nesting level.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CheckAndIncrementNestingLevel()
        {
            if (m_nestingLevel > Context.MaxEncodingNestingLevels)
            {
                throw NestingLevelExceeded();
            }
            EncodingLimits.EnsureSufficientStack();
            m_nestingLevel++;
        }

        private ServiceResultException NestingLevelExceeded()
        {
            return ServiceResultException.Create(
                StatusCodes.BadEncodingLimitsExceeded,
                "Maximum nesting level of {0} was exceeded",
                Context.MaxEncodingNestingLevels);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int SingleToInt32Bits(float value)
        {
            return Unsafe.As<float, int>(ref value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long DoubleToInt64Bits(double value)
        {
            return Unsafe.As<double, long>(ref value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteByteValue(byte value)
        {
            Span<byte> buffer = GetSpan(sizeof(byte));
            buffer[0] = value;
            Advance(sizeof(byte));
        }

        /// <summary>
        /// Asserts that an encoder lent to a message is used on the thread it was lent
        /// on: a reference kept beyond the message would write into a later message.
        /// </summary>
        [Conditional("DEBUG")]
        private void AssertUsedByMessageThread()
        {
#if DEBUG
            Debug.Assert(
                m_lentToThread == 0 || m_lentToThread == Environment.CurrentManagedThreadId,
                "An encoder lent to a message is used outside that message.");
#endif
        }

        /// <summary>
        /// Returns the index to write for a namespace index. Only called if there are mappings.
        /// </summary>
        private ushort MapNamespaceIndex(ushort index)
        {
            if (index >= m_definedNamespaces)
            {
                return IndexMapping.Unknown;
            }
            if (m_usedNamespaces != null && index < m_usedNamespaces.Length)
            {
                m_usedNamespaces[index] = true;
            }
            return IndexMapping.Map(m_namespaceMappings, index, m_undefinedIndexesAreUnknown);
        }

        /// <summary>
        /// Returns the index to write for a server index. Only called if there are mappings.
        /// </summary>
        private uint MapServerIndex(uint index)
        {
            if (index >= (uint)m_definedServers)
            {
                return IndexMapping.Unknown;
            }
            if (m_usedServers != null && index < (uint)m_usedServers.Length)
            {
                m_usedServers[index] = true;
            }
            return IndexMapping.Map(m_serverMappings, index, m_undefinedIndexesAreUnknown);
        }

        private void WriteBytes(ReadOnlySpan<byte> value)
        {
            if (m_closed)
            {
                throw new ObjectDisposedException(nameof(BinaryEncoder));
            }
            AssertUsedByMessageThread();

            if (value.IsEmpty)
            {
                // GetSpan(0) means "any buffer" to an IBufferWriter and may
                // rent a whole new chunk; nothing to write.
                return;
            }

            if (m_bufferWriter != null)
            {
                // Copy in pieces of whatever the writer has at hand: a writer over
                // fixed size chunks (the send buffers of a channel) would otherwise
                // need a contiguous scratch buffer for a value larger than its rest.
                Span<byte> destination = GetSpan(1);
                while (destination.Length < value.Length)
                {
                    value[..destination.Length].CopyTo(destination);
                    Advance(destination.Length);
                    value = value[destination.Length..];
                    destination = GetSpan(1);
                }
                value.CopyTo(destination);
                Advance(value.Length);
                return;
            }

            m_writer!.Write(value);
        }

        /// <summary>
        /// Gets the span the next value is written to, at least
        /// <paramref name="sizeHint"/> bytes long.
        /// </summary>
        /// <remarks>
        /// A buffer writer hands out an array segment, which the encoder keeps and
        /// writes value after value into; it advances the writer only when it needs the
        /// next segment and when it is closed, see <see cref="CommitBuffer"/>, rather than
        /// calling the writer for every value.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Span<byte> GetSpan(int sizeHint)
        {
            int available = m_segmentEnd - m_segmentPosition;
            if (m_segment != null && available >= sizeHint)
            {
                return m_segment.AsSpan(m_segmentPosition, available);
            }

            return GetSpanSlow(sizeHint);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private Span<byte> GetSpanSlow(int sizeHint)
        {
            if (m_closed)
            {
                throw new ObjectDisposedException(nameof(BinaryEncoder));
            }
            AssertUsedByMessageThread();

            if (m_bufferWriter != null)
            {
                CommitBuffer();
                Memory<byte> memory = m_bufferWriter.GetMemory(sizeHint);
                if (MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment))
                {
                    m_segment = segment.Array;
                    m_segmentStart = m_segmentPosition = segment.Offset;
                    m_segmentEnd = segment.Offset + segment.Count;
                    return segment.AsSpan();
                }

                // memory that is no array is written to and advanced value by value.
                return memory.Span;
            }

            m_scratchBuffer ??= new byte[16];
            return m_scratchBuffer.AsSpan(0, sizeHint);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Advance(int count)
        {
            if (m_segment != null)
            {
                m_segmentPosition += count;
                m_bufferPosition += count;
                return;
            }

            AdvanceSlow(count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void AdvanceSlow(int count)
        {
            if (m_bufferWriter != null)
            {
                m_bufferWriter.Advance(count);
                m_bufferPosition += count;
                return;
            }

            m_writer!.Write(m_scratchBuffer!, 0, count);
        }

        /// <summary>
        /// Advances the buffer writer past the bytes written to the segment the
        /// encoder holds, and lets go of the segment. Anything that uses the buffer
        /// writer directly, or reads what it holds, commits first.
        /// </summary>
        private void CommitBuffer()
        {
            if (m_segment == null)
            {
                return;
            }

            int written = m_segmentPosition - m_segmentStart;
            m_segment = null;
            m_segmentStart = m_segmentPosition = m_segmentEnd = 0;
            if (written > 0)
            {
                m_bufferWriter!.Advance(written);
            }
        }

        private void SeekBuffer(int value)
        {
            CommitBuffer();

            if (m_closed)
            {
                throw new ObjectDisposedException(nameof(BinaryEncoder));
            }

            if (value == m_bufferPosition)
            {
                return;
            }

            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            if (m_ownedBufferWriter == null)
            {
                throw new NotSupportedException("The position of an external buffer writer cannot be changed.");
            }

            ReadOnlySequence<byte> sequence = m_ownedBufferWriter.GetReadOnlySequence();
            byte[] buffer = new byte[m_bufferPosition];
            sequence.CopyTo(buffer);
            m_ownedBufferWriter.Dispose();
            m_ownedBufferWriter = null;
            m_bufferWriter = null;
            m_bufferPosition = 0;
            m_ostrm = new MemoryStream();
            m_ostrm.Write(buffer, 0, buffer.Length);
            m_ostrm.Position = value;
            m_writer = new BinaryWriter(m_ostrm);
        }

        private byte[] GetOwnedBuffer()
        {
            ReadOnlySequence<byte> sequence = m_ownedBufferWriter!.GetReadOnlySequence();
            byte[] buffer = new byte[m_bufferPosition];
            sequence.CopyTo(buffer);
            return buffer;
        }

        private ILogger Logger => m_logger ??= Context.Telemetry.CreateLogger<BinaryEncoder>();
        private ILogger? m_logger;
        private Stream? m_ostrm;
        private BinaryWriter? m_writer;
        private BinaryWriter? m_messageWriter;
        private IBufferWriter<byte>? m_messageBufferWriter;
#if DEBUG
        private int m_lentToThread;
#endif
        private IBufferWriter<byte>? m_bufferWriter;
        private ArrayPoolBufferWriter<byte>? m_ownedBufferWriter;
        private byte[]? m_scratchBuffer;
        private byte[]? m_segment;
        private int m_segmentStart;
        private int m_segmentPosition;
        private int m_segmentEnd;
        private int m_bufferPosition;
        private bool m_closed;
        private readonly bool m_leaveOpen;
        private readonly bool m_borrowsWriter;
        private ushort[]? m_namespaceMappings;
        private ushort[]? m_serverMappings;
        private StringTable? m_writtenNamespaceUris;
        private StringTable? m_writtenServerUris;
        private bool m_undefinedIndexesAreUnknown;
        private bool m_translatesBodies;
        // the first namespace and server index the value cannot use, and the first namespace
        // index the message cannot have for a type
        private int m_definedNamespaces = int.MaxValue;
        private int m_definedServers = int.MaxValue;
        private int m_typeNamespaces = int.MaxValue;
        private DefinedIndexMappings? m_definedMappings;
        private bool[]? m_usedNamespaces;
        private bool[]? m_usedServers;
        private uint m_nestingLevel;
    }

    /// <summary>
    /// The possible values for the node id encoding byte.
    /// </summary>
    internal enum NodeIdEncodingBits
    {
        TwoByte = 0x00,
        FourByte = 0x01,
        Numeric = 0x02,
        String = 0x03,
        Guid = 0x04,
        ByteString = 0x05
    }

    /// <summary>
    /// The possible values for the diagnostic info encoding byte.
    /// </summary>
    [Flags]
    internal enum DiagnosticInfoEncodingBits
    {
        None = 0,
        SymbolicId = 0x01,
        NamespaceUri = 0x02,
        LocalizedText = 0x04,
        Locale = 0x08,
        AdditionalInfo = 0x10,
        InnerStatusCode = 0x20,
        InnerDiagnosticInfo = 0x40
    }

    /// <summary>
    /// The possible values for the localized text encoding byte.
    /// </summary>
    [Flags]
    internal enum LocalizedTextEncodingBits
    {
        None = 0,
        Locale = 0x01,
        Text = 0x02
    }

    /// <summary>
    /// The possible values for the data value encoding byte.
    /// </summary>
    [Flags]
    internal enum DataValueEncodingBits
    {
        None = 0,
        Value = 0x01,
        StatusCode = 0x02,
        SourceTimestamp = 0x04,
        ServerTimestamp = 0x08,
        SourcePicoseconds = 0x10,
        ServerPicoseconds = 0x20
    }

    /// <summary>
    /// The possible values for the data value encoding byte.
    /// </summary>
    [Flags]
    internal enum ExtensionObjectEncodingBits
    {
        None = 0,
        TypeId = 0x01,
        BinaryBody = 0x02,
        XmlBody = 0x04
    }

    /// <summary>
    /// The possible values for Variant encoding bits.
    /// </summary>
    [Flags]
    internal enum VariantArrayEncodingBits : byte
    {
        None = 0,
        TypeBit0 = 0x01,
        TypeBit1 = 0x02,
        TypeBit2 = 0x04,
        TypeBit3 = 0x08,
        TypeBit4 = 0x10,
        TypeBit5 = 0x20,
        TypeMask = TypeBit0 | TypeBit1 | TypeBit2 | TypeBit3 | TypeBit4 | TypeBit5,
        ArrayDimensions = 0x40,
        Array = 0x80
    }
}
