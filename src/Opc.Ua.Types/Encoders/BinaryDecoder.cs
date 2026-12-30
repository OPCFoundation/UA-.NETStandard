// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Decodes objects from a UA Binary encoded stream.
    /// </summary>
    public partial class BinaryDecoder : IDecoder
    {
        /// <summary>
        /// Creates a decoder that reads from a memory buffer.
        /// </summary>
        public BinaryDecoder(
            byte[] buffer,
            IServiceMessageContext context)
            : this(buffer, 0, buffer?.Length ?? 0, context)
        {
        }

        /// <summary>
        /// Creates a decoder that reads from an ArraySegment.
        /// </summary>
        public BinaryDecoder(
            ArraySegment<byte> buffer,
            IServiceMessageContext context)
            : this(buffer.Array!, buffer.Offset, buffer.Count, context)
        {
        }

        /// <summary>
        /// Creates a decoder that reads from a memory buffer.
        /// </summary>
        public BinaryDecoder(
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
            // the checks of the stream over the buffer, which is created on demand now
            if (start < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(start));
            }
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }
            if (buffer.Length - start < count)
            {
                throw new ArgumentException("The range exceeds the buffer.", nameof(count));
            }
            m_buffer = new ReadOnlyMemory<byte>(buffer, start, count);
            m_inputLength = count;
            m_hasBuffer = true;
            // Decoding reads the buffer directly; the stream over it is only created when
            // BaseStream exposes it (see CreateBufferReader).
            m_reader = null!;
        }

        /// <summary>
        /// Creates a decoder that reads from a sequence of buffers, for example
        /// the chunks of a message.
        /// </summary>
        /// <remarks>
        /// The buffers are read where they are: a value that spans two buffers
        /// is read across the boundary, and the buffers are not gathered into
        /// one first. The buffers must not change while the decoder reads them.
        /// </remarks>
        /// <exception cref="ServiceResultException">with
        /// <see cref="StatusCodes.BadEncodingLimitsExceeded"/> for a sequence
        /// longer than <see cref="int.MaxValue"/> bytes.</exception>
        public BinaryDecoder(
            ReadOnlySequence<byte> buffers,
            IServiceMessageContext context)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_inputLength = CheckMessageLength(buffers.Length);
            m_hasBuffer = true;
            m_reader = null!;
            if (buffers.IsSingleSegment)
            {
                m_buffer = buffers.First;
                return;
            }

            var segments = new List<ReadOnlyMemory<byte>>();
            foreach (ReadOnlyMemory<byte> segment in buffers)
            {
                if (!segment.IsEmpty)
                {
                    segments.Add(segment);
                }
            }
            InitializeSegments(segments.ToArray(), segments.Count);
        }

        /// <summary>
        /// Creates a decoder that reads from the chunks a message was received
        /// in, see <see cref="BinaryDecoder(ReadOnlySequence{byte}, IServiceMessageContext)"/>.
        /// </summary>
        internal BinaryDecoder(
            IReadOnlyList<ArraySegment<byte>> chunks,
            IServiceMessageContext context)
        {
            if (chunks == null)
            {
                throw new ArgumentNullException(nameof(chunks));
            }
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_hasBuffer = true;
            m_reader = null!;
            InitializeChunks(chunks);
        }

        /// <summary>
        /// Starts reading at the first of the non-empty <paramref name="chunks"/>.
        /// </summary>
        /// <exception cref="ServiceResultException">with
        /// <see cref="StatusCodes.BadEncodingLimitsExceeded"/> for chunks
        /// longer than <see cref="int.MaxValue"/> bytes.</exception>
        private void InitializeChunks(IReadOnlyList<ArraySegment<byte>> chunks)
        {
            long length = 0;
            int count = 0;
            for (int ii = 0; ii < chunks.Count; ii++)
            {
                if (chunks[ii].Count > 0)
                {
                    length += chunks[ii].Count;
                    count++;
                }
            }
            m_inputLength = CheckMessageLength(length);

            // a thread decoder keeps the table from message to message.
            ReadOnlyMemory<byte>[]? segments = m_segmentTable;
            if (segments == null || segments.Length < count)
            {
                segments = new ReadOnlyMemory<byte>[count];
                m_segmentTable = segments;
            }
            count = 0;
            for (int ii = 0; ii < chunks.Count; ii++)
            {
                ArraySegment<byte> chunk = chunks[ii];
                if (chunk.Count > 0)
                {
                    segments[count++] = new ReadOnlyMemory<byte>(chunk.Array, chunk.Offset, chunk.Count);
                }
            }
            InitializeSegments(segments, count);
        }

        /// <summary>
        /// Starts reading at the first <paramref name="count"/> of
        /// <paramref name="segments"/>, none of
        /// which is empty. One segment is read like a single buffer.
        /// </summary>
        private void InitializeSegments(ReadOnlyMemory<byte>[] segments, int count)
        {
            if (count == 0)
            {
                return;
            }
            m_buffer = segments[0];
            if (count > 1)
            {
                m_segments = segments;
                m_segmentCount = count;
            }
        }

        /// <summary>
        /// Creates a decoder that reads from a stream.
        /// </summary>
        /// <remarks>
        /// Forward-only streams are supported. Binary ExtensionObject bodies on
        /// these streams must have a length so recovery can buffer only that body.
        /// </remarks>
        public BinaryDecoder(
            Stream stream,
            IServiceMessageContext context,
            bool leaveOpen = false)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }
            if (!stream.CanRead)
            {
                throw new ArgumentException("Stream must be readable.");
            }
            Context = context ?? throw new ArgumentNullException(nameof(context));
            if (!stream.CanSeek)
            {
                stream = new PositionTrackingStream(stream);
            }
            m_reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen);
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                // return the units reserved but not used.
                if (m_recoveries != null && m_encodeablesLeft > 0)
                {
                    m_recoveries!.ReleaseEncodeables(m_encodeablesLeft);
                    m_encodeablesLeft = 0;
                }
                m_reader?.Dispose();
                m_reader = null!;
                ReturnStraddleBuffer();
            }
        }

        /// <summary>
        /// Initializes the tables used to map namespace and server uris during decoding.
        /// </summary>
        /// <param name="namespaceUris">The namespaces URIs referenced by the data being decoded.</param>
        /// <param name="serverUris">The server URIs referenced by the data being decoded.</param>
        public void SetMappingTables(NamespaceTable? namespaceUris, StringTable? serverUris)
        {
            m_namespaceMappings = null;

            if (namespaceUris != null && Context.NamespaceUris != null)
            {
                m_namespaceMappings = Context.NamespaceUris.CreateMapping(namespaceUris, false);
            }

            m_serverMappings = null;
            m_undefinedIndexesAreUnknown = false;
            m_keepsMappingsWithBodies = false;

            if (serverUris != null && Context.ServerUris != null)
            {
                m_serverMappings = Context.ServerUris.CreateMapping(serverUris, false);
            }
        }

        /// <summary>
        /// Sets already resolved mappings of the namespace and server indexes. An index
        /// beyond the end of its mapping becomes <see cref="IndexMapping.Unknown"/>.
        /// </summary>
        /// <param name="namespaceMappings">The namespace index for each index in the data.</param>
        /// <param name="serverMappings">The server index for each index in the data.</param>
        /// <param name="keepWithBodies">Whether an ExtensionObject whose body is not decoded keeps
        /// the mappings. Its body can be decoded later then, but it cannot be encoded before its
        /// type is known, unless its indexes are those of the context.</param>
        internal void SetIndexMappings(
            ushort[] namespaceMappings,
            ushort[] serverMappings,
            bool keepWithBodies = false)
        {
            m_namespaceMappings = namespaceMappings;
            m_serverMappings = serverMappings;
            m_undefinedIndexesAreUnknown = true;
            m_keepsMappingsWithBodies = keepWithBodies;
        }

        /// <summary>
        /// The number of bytes left to decode, or -1 if unknown.
        /// </summary>
        internal long RemainingLength => GetRemainingLength();

        /// <summary>
        /// Reads the bytes that are left to decode.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/>
        /// if their number is unknown.</exception>
        internal byte[] ReadRemainingBytes()
        {
            long remaining = GetRemainingLength();
            if (remaining is < 0 or > int.MaxValue)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "The end of the message is not known.");
            }
            return SafeReadBytes((int)remaining);
        }

        /// <summary>
        /// Decodes the binary body of an ExtensionObject in a message of another encoding.
        /// </summary>
        /// <typeparam name="T">The type to decode the body as.</typeparam>
        /// <param name="bytes">The body, which has to be used up.</param>
        /// <param name="typeId">The type id of the ExtensionObject.</param>
        /// <param name="context">The context of the message.</param>
        /// <param name="namespaceMappings">The namespace mappings of the message.</param>
        /// <param name="serverMappings">The server mappings of the message.</param>
        /// <param name="nestingLevel">The nesting level of the ExtensionObject.</param>
        /// <param name="recoveries">What the bodies of the message share, if anything.</param>
        /// <param name="undefinedIndexesAreUnknown">Whether the indexes beyond the mappings
        /// become <see cref="IndexMapping.Unknown"/>.</param>
        /// <param name="keepsMappingsWithBodies">Whether an ExtensionObject in the body whose own
        /// body is not decoded keeps the mappings.</param>
        /// <exception cref="ServiceResultException"></exception>
        internal static T DecodeBody<T>(
            ByteString bytes,
            ExpandedNodeId typeId,
            IServiceMessageContext context,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            uint nestingLevel,
            DecoderRecoveries? recoveries,
            bool undefinedIndexesAreUnknown,
            bool keepsMappingsWithBodies)
            where T : IEncodeable
        {
            byte[] body = bytes.ToArray();
            using var decoder = new BinaryDecoder(body, context);
            decoder.InheritDecodingState(
                namespaceMappings,
                serverMappings,
                nestingLevel,
                body.Length,
                recoveries,
                undefinedIndexesAreUnknown,
                keepsMappingsWithBodies);
            T value = decoder.ReadEncodeable<T>(null, typeId);
            if (decoder.Position != body.Length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Binary UaBody of type {0} has {1} unused byte(s).",
                    typeId,
                    body.Length - decoder.Position);
            }
            return value;
        }

        /// <summary>
        /// Adopts already resolved mapping tables and the current nesting depth
        /// from an outer decoder. Used when an ExtensionObject body is decoded
        /// from inside another decoder - the nested body is part of the same
        /// message and must share both.
        /// </summary>
        /// <param name="namespaceMappings">The outer namespace mappings.</param>
        /// <param name="serverMappings">The outer server mappings.</param>
        /// <param name="nestingLevel">The outer nesting level.</param>
        /// <param name="bodyEnd">
        /// The end of the ExtensionObject body when the whole buffer of this
        /// decoder is such a body, -1 when unknown.
        /// </param>
        /// <param name="recoveries">The recoveries of the response, if shared.</param>
        /// <param name="undefinedIndexesAreUnknown">Whether the outer decoder maps the indexes
        /// beyond its mappings to <see cref="IndexMapping.Unknown"/>.</param>
        /// <param name="keepsMappingsWithBodies">Whether an ExtensionObject whose body is not
        /// decoded keeps the mappings.</param>
        internal void InheritDecodingState(
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            uint nestingLevel,
            int bodyEnd = -1,
            DecoderRecoveries? recoveries = null,
            bool undefinedIndexesAreUnknown = false,
            bool keepsMappingsWithBodies = false)
        {
            m_namespaceMappings = namespaceMappings;
            m_serverMappings = serverMappings;
            m_undefinedIndexesAreUnknown = undefinedIndexesAreUnknown;
            m_keepsMappingsWithBodies = keepsMappingsWithBodies;
            m_nestingLevel = nestingLevel;
            m_bodyEnd = bodyEnd;
            m_recoveries = recoveries;

            // the decoders of the bodies of one message share their count, from
            // which this decoder has reserved nothing yet.
            if (recoveries != null)
            {
                m_encodeablesLeft = 0;
            }
        }

        /// <summary>
        /// Checks the depth before decoding a NodeState child. Root nodes have depth
        /// zero, and the node hierarchy does not consume the quota for encoded values.
        /// </summary>
        internal ChildNodeScope EnterChildNode()
        {
            uint childDepth = m_nodeDepth + 1;
            CheckNestingLevel(childDepth);
            EncodingLimits.EnsureSufficientStack();
            m_nodeDepth = childDepth;
            return new ChildNodeScope(this);
        }

        /// <summary>
        /// Completes reading and closes the stream.
        /// </summary>
        public void Close()
        {
            m_reader?.Close();
        }

        /// <summary>
        /// Returns the current position in the stream.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public int Position
        {
            get
            {
                // A buffer decoder knows its position without exposing a stream over the
                // buffer, which would make every later read synchronize with it.
                if (m_hasBuffer && (!m_baseStreamExposed || m_reader != null))
                {
                    SynchronizeBufferPosition();
                    return m_segmentStart + m_bufferPosition;
                }

                Stream stream = BaseStream;
                if (stream?.CanSeek != true && stream is not PositionTrackingStream)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError,
                        "Stream does not support seeking.");
                }
                long position = stream?.Position ?? 0;
                if (position is > int.MaxValue or < int.MinValue)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError,
                        "Stream Position exceeds int.MaxValue or int.MinValue.");
                }
                return (int)position;
            }
        }

        /// <summary>
        /// Gets the stream that the decoder is reading from.
        /// </summary>
        public Stream BaseStream
        {
            get
            {
                if (m_hasBuffer && !m_baseStreamExposed)
                {
                    m_reader ??= CreateBufferReader();
                    m_reader.BaseStream.Position = m_bufferPosition;
                    m_synchronizedStreamPosition = m_bufferPosition;
                    m_baseStreamExposed = true;
                }

                return m_reader?.BaseStream!;
            }
        }

        /// <summary>
        /// Creates the reader over the buffer of a buffer decoder, the first time
        /// <see cref="BaseStream"/> exposes the stream; until then every read goes to the
        /// buffer directly and the stream position is never used.
        /// </summary>
        private BinaryReader CreateBufferReader()
        {
            if (m_segments != null || !MemoryMarshal.TryGetArray(m_buffer, out ArraySegment<byte> segment))
            {
                // a stream needs one array: gather the buffers into one, the
                // only time the buffers of a sequence are copied.
                GatherSegments();
                MemoryMarshal.TryGetArray(m_buffer, out segment);
            }
            return new BinaryReader(new MemoryStream(segment.Array!, segment.Offset, segment.Count, false));
        }

        /// <summary>
        /// Copies the buffers of the input into one array and continues reading
        /// there, at the same position.
        /// </summary>
        private void GatherSegments()
        {
            int position = m_segmentStart + m_bufferPosition;
            byte[] buffer = new byte[m_inputLength];
            if (m_segments != null)
            {
                int offset = 0;
                for (int ii = 0; ii < m_segmentCount; ii++)
                {
                    ReadOnlyMemory<byte> segment = m_segments[ii];
                    segment.Span.CopyTo(buffer.AsSpan(offset));
                    offset += segment.Length;
                }
            }
            else
            {
                m_buffer.Span.CopyTo(buffer);
            }
            m_segments = null;
            m_segmentIndex = 0;
            m_segmentStart = 0;
            m_buffer = buffer;
            m_bufferPosition = position;
        }

        /// <summary>
        /// Reads whatever is left of the ExtensionObject body currently being
        /// decoded.
        /// </summary>
        /// <remarks>
        /// Almost every encodeable knows where each of its fields ends, because
        /// every field is either fixed width or carries its own length. The
        /// <c>Decimal</c> of OPC 10000-6 5.1.10 is the built-in exception: its
        /// unscaled value is a run of raw octets whose count is the
        /// ExtensionObject <c>Length</c> minus the two bytes of <c>Scale</c>,
        /// so the field cannot be read without knowing the extent of the body
        /// that contains it. <see cref="Decimal.Decode"/> is the only caller,
        /// and this stays internal so it remains the only one.
        /// </remarks>
        /// <param name="maxLength">The largest number of bytes the caller
        /// accepts, checked before anything is read; 0 for no limit.</param>
        /// <param name="bytes">The rest of the body.</param>
        /// <returns>
        /// <c>false</c> when no body is being decoded or the writer did not
        /// fill in its length, in which case the extent is unknown and nothing
        /// is read.
        /// </returns>
        /// <exception cref="ServiceResultException">with
        /// <see cref="StatusCodes.BadEncodingLimitsExceeded"/> when the rest of
        /// the body is longer than <paramref name="maxLength"/>.</exception>
        internal bool TryReadRemainingBodyBytes(int maxLength, out byte[] bytes)
        {
            if (m_bodyEnd < 0)
            {
                bytes = [];
                return false;
            }

            // A declared Length shorter than what the encodeable has already
            // consumed leaves nothing behind it. Subtracting would hand a
            // negative count to the reader, which answers with an exception no
            // caller of ReadExtensionObject expects and which therefore escapes
            // as something other than BadDecodingError. An empty run says the
            // same thing and lets the caller reject it in its own terms.
            int remaining = m_bodyEnd - Position;
            if (maxLength > 0 && remaining > maxLength)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "ExtensionObject body remainder of {0} bytes exceeds the limit of {1}.",
                    remaining,
                    maxLength);
            }
            bytes = remaining > 0 ? SafeReadBytes(remaining) : [];
            return true;
        }

        /// <summary>
        /// Decodes a message from a stream.
        /// </summary>
        /// <typeparam name="T">The type of the message to read</typeparam>
        public static T DecodeMessage<T>(
            Stream stream,
            IServiceMessageContext context) where T : IEncodeable
        {
            using var decoder = new BinaryDecoder(stream, context);
            return decoder.DecodeMessage<T>();
        }

        /// <summary>
        /// Decodes a message from a buffer.
        /// </summary>
        /// <typeparam name="T">The type of the message to read</typeparam>
        public static T DecodeMessage<T>(
            byte[] buffer,
            IServiceMessageContext context) where T : IEncodeable
        {
            using var decoder = new BinaryDecoder(buffer, context);
            return decoder.DecodeMessage<T>();
        }

        /// <summary>
        /// Decodes a message from a sequence of buffers, for example the chunks
        /// of a message.
        /// </summary>
        /// <remarks>
        /// The buffers are decoded where they are, a value that spans two of
        /// them is read across the boundary. The decoded message does not
        /// reference the buffers.
        /// </remarks>
        /// <typeparam name="T">The type of the message to read</typeparam>
        public static T DecodeMessage<T>(
            ReadOnlySequence<byte> buffers,
            IServiceMessageContext context) where T : IEncodeable
        {
            using var decoder = new BinaryDecoder(buffers, context);
            return decoder.DecodeMessage<T>();
        }

        /// <summary>
        /// Decodes a message from the chunks it was received in, see
        /// <see cref="DecodeMessage{T}(ReadOnlySequence{byte}, IServiceMessageContext)"/>.
        /// </summary>
        /// <typeparam name="T">The type of the message to read</typeparam>
        internal static T DecodeMessage<T>(
            IReadOnlyList<ArraySegment<byte>> chunks,
            IServiceMessageContext context) where T : IEncodeable
        {
            using var decoder = new BinaryDecoder(chunks, context);
            return decoder.DecodeMessage<T>();
        }

        /// <summary>
        /// Decodes a message from a sequence of buffers that may be one of the
        /// messages <paramref name="createMessage"/> creates.
        /// </summary>
        /// <typeparam name="T">The type of the message to read</typeparam>
        internal static T DecodeMessage<T>(
            ReadOnlySequence<byte> buffers,
            IServiceMessageContext context,
            Func<NodeId, IEncodeable?> createMessage) where T : IEncodeable
        {
            using var decoder = new BinaryDecoder(buffers, context);
            return decoder.DecodeMessage<T>(createMessage);
        }

        /// <summary>
        /// Checks the length of a message in a sequence of buffers.
        /// </summary>
        /// <exception cref="ServiceResultException">with
        /// <see cref="StatusCodes.BadEncodingLimitsExceeded"/> for a message
        /// longer than <see cref="int.MaxValue"/> bytes.</exception>
        private static int CheckMessageLength(long length)
        {
            if (length > int.MaxValue)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "The message of {0} bytes is too long to decode.",
                    length);
            }
            return (int)length;
        }

        /// <summary>
        /// Decodes a message in one buffer with a decoder the thread keeps for the
        /// messages it decodes, one at a time: the channels decode every message they
        /// receive in a single chunk this way.
        /// </summary>
        /// <remarks>
        /// The decoder is lent to the message only while it is decoded and never
        /// observed in two states by the code that holds it: <see cref="Context"/> and
        /// the buffer change between two messages, while no code holds the decoder.
        /// Once the message is decoded the decoder reads from an empty buffer, so a
        /// reference kept beyond the message reads nothing, and debug builds assert that
        /// a lent decoder is only used on the thread that it is lent to. A message
        /// decoded while the thread's decoder is lent, or after decoding failed, gets a
        /// decoder of its own.
        /// </remarks>
        /// <typeparam name="T">The type of the message.</typeparam>
        /// <param name="buffer">The buffer that holds the message.</param>
        /// <param name="context">The message context.</param>
        /// <param name="createMessage">See <see cref="DecodeMessage{T}(Func{NodeId, IEncodeable})"/>.</param>
        /// <param name="tokenCache">For a service request, the authentication token of
        /// the previous request of the channel, which the request reuses if it carries
        /// the same one. The caller decodes one message at a time with it.</param>
        internal static T DecodeMessageWithThreadDecoder<T>(
            ArraySegment<byte> buffer,
            IServiceMessageContext context,
            Func<NodeId, IEncodeable?>? createMessage = null,
            AuthenticationTokenCache? tokenCache = null)
            where T : IEncodeable
        {
            BinaryDecoder? decoder = t_messageDecoder;
            if (decoder == null)
            {
                decoder = new BinaryDecoder(buffer, context);
            }
            else
            {
                t_messageDecoder = null;
                decoder.BeginMessage(buffer, context);
            }

            decoder.m_tokenCache = tokenCache;
            return DecodeLentMessage<T>(decoder, createMessage);
        }

        /// <summary>
        /// Decodes a message from the chunks it was received in with the decoder
        /// of the thread, see
        /// <see cref="DecodeMessageWithThreadDecoder{T}(ArraySegment{byte}, IServiceMessageContext, Func{NodeId, IEncodeable}, AuthenticationTokenCache)"/>.
        /// </summary>
        /// <typeparam name="T">The type of the message.</typeparam>
        /// <param name="chunks">The chunks that hold the message.</param>
        /// <param name="context">The message context.</param>
        /// <param name="createMessage">See <see cref="DecodeMessage{T}(Func{NodeId, IEncodeable})"/>.</param>
        /// <param name="tokenCache">For a service request, the authentication token of
        /// the previous request of the channel, which the request reuses if it carries
        /// the same one. The caller decodes one message at a time with it.</param>
        internal static T DecodeMessageWithThreadDecoder<T>(
            IReadOnlyList<ArraySegment<byte>> chunks,
            IServiceMessageContext context,
            Func<NodeId, IEncodeable?>? createMessage = null,
            AuthenticationTokenCache? tokenCache = null)
            where T : IEncodeable
        {
            if (chunks.Count == 1)
            {
                return DecodeMessageWithThreadDecoder<T>(chunks[0], context, createMessage, tokenCache);
            }

            BinaryDecoder? decoder = t_messageDecoder;
            if (decoder == null)
            {
                decoder = new BinaryDecoder(chunks, context);
            }
            else
            {
                t_messageDecoder = null;
                decoder.BeginMessage(chunks, context);
            }

            decoder.m_tokenCache = tokenCache;
            return DecodeLentMessage<T>(decoder, createMessage);
        }

        /// <summary>
        /// Decodes the message the decoder was lent to and gives the decoder back
        /// to the thread.
        /// </summary>
        /// <typeparam name="T">The type of the message.</typeparam>
        private static T DecodeLentMessage<T>(
            BinaryDecoder decoder,
            Func<NodeId, IEncodeable?>? createMessage) where T : IEncodeable
        {
            T message;
            try
            {
                message = decoder.DecodeMessage<T>(createMessage);
            }
            catch
            {
                // a decoder that failed is dropped: it may be left in any state.
                decoder.Dispose();
                throw;
            }

            decoder.EndMessage();
            t_messageDecoder = decoder;
            return message;
        }

        /// <summary>
        /// Lends the decoder of the thread, or a new one while it is lent, to a body
        /// in <paramref name="buffer"/>. Give it back with
        /// <see cref="ReturnThreadDecoder"/>, or after a failure with
        /// <see cref="DropThreadDecoder"/>.
        /// </summary>
        internal static BinaryDecoder RentThreadDecoder(
            ArraySegment<byte> buffer,
            IServiceMessageContext context)
        {
            BinaryDecoder? decoder = t_messageDecoder;
            if (decoder == null)
            {
                return new BinaryDecoder(buffer, context);
            }
            t_messageDecoder = null;
            decoder.BeginMessage(buffer, context);
            return decoder;
        }

        /// <summary>
        /// Gives a decoder from <see cref="RentThreadDecoder"/> back to the thread.
        /// </summary>
        internal static void ReturnThreadDecoder(BinaryDecoder decoder)
        {
            decoder.EndMessage();
            t_messageDecoder = decoder;
        }

        /// <summary>
        /// Drops a decoder from <see cref="RentThreadDecoder"/> that failed: it may be
        /// left in any state.
        /// </summary>
        internal static void DropThreadDecoder(BinaryDecoder decoder)
        {
            decoder.Dispose();
        }

        /// <summary>
        /// Lends the decoder of the thread to a message in a buffer.
        /// </summary>
        private void BeginMessage(ArraySegment<byte> buffer, IServiceMessageContext context)
        {
            if (!ReferenceEquals(Context, context))
            {
                Context = context ?? throw new ArgumentNullException(nameof(context));
                m_logger = null;
            }
            if (buffer.Array == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            m_buffer = new ReadOnlyMemory<byte>(buffer.Array, buffer.Offset, buffer.Count);
            m_inputLength = buffer.Count;
#if DEBUG
            m_lentToThread = Environment.CurrentManagedThreadId;
#endif
        }

        /// <summary>
        /// Lends the decoder of the thread to a message in several chunks.
        /// </summary>
        private void BeginMessage(
            IReadOnlyList<ArraySegment<byte>> chunks,
            IServiceMessageContext context)
        {
            if (!ReferenceEquals(Context, context))
            {
                Context = context ?? throw new ArgumentNullException(nameof(context));
                m_logger = null;
            }
            if (chunks == null)
            {
                throw new ArgumentNullException(nameof(chunks));
            }

            InitializeChunks(chunks);
#if DEBUG
            m_lentToThread = Environment.CurrentManagedThreadId;
#endif
        }

        /// <summary>
        /// Returns the units the decoder reserved, drops the reader over the buffer if
        /// the base stream was exposed, and resets the state of the decoder to that of a
        /// new decoder over an empty buffer.
        /// </summary>
        private void EndMessage()
        {
            if (m_recoveries != null && m_encodeablesLeft > 0)
            {
                m_recoveries.ReleaseEncodeables(m_encodeablesLeft);
            }
            m_reader?.Dispose();
            m_reader = null!;
            m_buffer = default;
            if (m_segmentTable != null)
            {
                // the table keeps no chunk of a message that was released, and
                // only a table of a few chunks is kept for the next message.
                if (m_segmentTable.Length > kMaxRetainedSegments)
                {
                    m_segmentTable = null;
                }
                else
                {
                    Array.Clear(m_segmentTable, 0, m_segmentTable.Length);
                }
            }
            m_segments = null;
            m_segmentCount = 0;
            m_segmentIndex = 0;
            m_segmentStart = 0;
            m_inputLength = 0;
            ReturnStraddleBuffer();
            // A thread must not hold a request's origin after returning its decoder.
            if (Context is ServiceMessageContext { ExtensionObjectCapturePolicy: not null })
            {
                Context = null!;
            }
            m_logger = null;
            m_namespaceMappings = null;
            m_serverMappings = null;
            m_undefinedIndexesAreUnknown = false;
            m_keepsMappingsWithBodies = false;
            m_bufferPosition = 0;
            m_synchronizedStreamPosition = 0;
            m_nestingLevel = 0;
            m_nodeDepth = 0;
            m_bodyEnd = -1;
            m_tokenCache = null;
            m_tokenPosition = 0;
            m_recoveries = null;
            m_encodeablesLeft = kEncodeableAllowance;
            m_preallocatedBytes = 0;
            m_baseStreamExposed = false;
            RentedArrays = null;
#if DEBUG
            m_lentToThread = 0;
#endif
        }

        /// <summary>
        /// Asserts that a decoder lent to a message is used on the thread it was lent
        /// on: a reference kept beyond the message would read a later message.
        /// </summary>
        [Conditional("DEBUG")]
        private void AssertUsedByMessageThread()
        {
#if DEBUG
            Debug.Assert(
                m_lentToThread == 0 || m_lentToThread == Environment.CurrentManagedThreadId,
                "A decoder lent to a message is used outside that message.");
#endif
        }

        [ThreadStatic]
        private static BinaryDecoder? t_messageDecoder;
        private AuthenticationTokenCache? m_tokenCache;
        private int m_tokenPosition;
        private uint m_rentedArraysNestingLevel;
#if DEBUG
        private int m_lentToThread;
#endif

        /// <summary>
        /// Loads a string table from a binary stream.
        /// </summary>
        public bool LoadStringTable(StringTable stringTable)
        {
            int count = ReadArrayLength(4);

            if (count < 0)
            {
                return false;
            }

            for (int ii = 0; ii < count; ii++)
            {
                string? value = ReadString(null);
                if (string.IsNullOrEmpty(value))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "String table entry {0} is null or empty.",
                        ii);
                }
                stringTable.Append(value!);
            }

            return true;
        }

        /// <inheritdoc/>
        public EncodingType EncodingType => EncodingType.Binary;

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
        public T DecodeMessage<T>() where T : IEncodeable
        {
            return DecodeMessage<T>(null);
        }

        /// <summary>
        /// Decodes a message that may be one of the messages
        /// <paramref name="createMessage"/> creates.
        /// </summary>
        /// <remarks>
        /// Such a type is accepted as the message only. Were it registered with the
        /// factory, it could also be decoded from an ExtensionObject inside a message.
        /// </remarks>
        /// <typeparam name="T">The type of the message to read</typeparam>
        /// <param name="createMessage">Returns the instance to decode a message with the
        /// encoding id into, or <c>null</c> to use the type the factory knows.</param>
        internal T DecodeMessage<T>(Func<NodeId, IEncodeable?>? createMessage) where T : IEncodeable
        {
            int start = Position;

            // read the node id.
            NodeId typeId = ReadNodeId(null);

            if (m_tokenCache != null)
            {
                // a request starts with its header, and the header with the token.
                m_tokenPosition = Position;
            }

            // read the message.
            T message;
            if (createMessage?.Invoke(typeId) is T created)
            {
                CountEncodeable();
                CheckAndIncrementNestingLevel();
                try
                {
                    created.Decode(this);
                }
                finally
                {
                    m_nestingLevel--;
                }
                message = created;
            }
            else
            {
                // convert to absolute node id.
                message = ReadEncodeable<T>(
                    null, NodeId.ToExpandedNodeId(typeId, Context.NamespaceUris));
            }

            // check that the max message size was not exceeded.
            int messageLength = Position - start;
            if (Context.MaxMessageSize > 0 && Context.MaxMessageSize < messageLength)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    Context.MaxMessageSize,
                    messageLength);
            }

            // return the message.
            return message;
        }

        /// <inheritdoc/>
        public bool ReadBoolean(string? fieldName)
        {
            return SafeReadBoolean();
        }

        /// <inheritdoc/>
        public sbyte ReadSByte(string? fieldName)
        {
            return SafeReadSByte();
        }

        /// <inheritdoc/>
        public byte ReadByte(string? fieldName)
        {
            return SafeReadByte();
        }

        /// <inheritdoc/>
        public short ReadInt16(string? fieldName)
        {
            return SafeReadInt16();
        }

        /// <inheritdoc/>
        public ushort ReadUInt16(string? fieldName)
        {
            return SafeReadUInt16();
        }

        /// <inheritdoc/>
        public int ReadInt32(string? fieldName)
        {
            return SafeReadInt32();
        }

        /// <inheritdoc/>
        public uint ReadUInt32(string? fieldName)
        {
            return SafeReadUInt32();
        }

        /// <inheritdoc/>
        public long ReadInt64(string? fieldName)
        {
            return SafeReadInt64();
        }

        /// <inheritdoc/>
        public ulong ReadUInt64(string? fieldName)
        {
            return SafeReadUInt64();
        }

        /// <inheritdoc/>
        public float ReadFloat(string? fieldName)
        {
            return SafeReadFloat();
        }

        /// <inheritdoc/>
        public double ReadDouble(string? fieldName)
        {
            return SafeReadDouble();
        }

        /// <inheritdoc/>
        public string? ReadString(string? fieldName)
        {
            return ReadString(fieldName, Context.MaxStringLength);
        }

        /// <summary>
        /// Reads a string from the stream (throws an exception if
        /// its length is invalid or exceeds the limit specified).
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public string? ReadString(string? fieldName, int maxStringLength)
        {
            int length = SafeReadInt32();

            if (length < 0)
            {
                return null;
            }

            if (length == 0)
            {
                return string.Empty;
            }

            if (maxStringLength > 0 && maxStringLength < length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxStringLength {0} < {1}",
                    maxStringLength,
                    length);
            }

            // length is always >= 1 here
            if (m_hasBuffer)
            {
                // decoded from the message buffer, without copying the bytes first.
                return DecodeUtf8String(SafeReadSpan(length, nameof(ReadString)));
            }

#if NET6_0_OR_GREATER
            const int maxStackAlloc = 1024;
            if (length > maxStackAlloc)
            {
                // Do not rent a declared length the message cannot hold.
                CheckRemainingBytes(length, nameof(ReadString));
            }
            byte[]? buffer = null;
            try
            {
                Span<byte> bytes =
                    length <= maxStackAlloc
                        ? stackalloc byte[length]
                        : (buffer = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);

                // throws decoding error if length is not met
                int utf8StringLength = SafeReadCharBytes(bytes);
                return DecodeUtf8String(bytes[..utf8StringLength]);
            }
            finally
            {
                if (buffer != null)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
#else
            // Does not allocate a declared length the message cannot hold.
            CheckRemainingBytes(length, nameof(ReadString));
            if (GetRemainingLength() < 0)
            {
                // The remaining bytes are unknown: grow with the bytes read.
                byte[] bytes = SafeReadStreamBytes(length, nameof(ReadString));
                return DecodeUtf8String(bytes, bytes.Length);
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                int read = ReadFromReader(buffer, length);
                if (read != length)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Reading {0} bytes of {1} reached end of stream after {2} bytes.",
                        length,
                        nameof(ReadString),
                        read);
                }
                return DecodeUtf8String(buffer, length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
#endif
        }

#if NET6_0_OR_GREATER
        /// <summary>
        /// Decodes an UTF-8 string from the message buffer, without the zero
        /// bytes that may terminate it.
        /// </summary>
        private static string DecodeUtf8String(ReadOnlySpan<byte> bytes)
        {
            int utf8StringLength = bytes.Length;
            while (utf8StringLength > 0 && bytes[utf8StringLength - 1] == 0)
            {
                utf8StringLength--;
            }

            // short strings repeat across the values of a message (event source names,
            // messages, locales, string node ids): reuse the instance decoded last.
            return utf8StringLength <= DecodedStringCache.MaxUtf8Length
                ? DecodedStringCache.GetOrAdd(bytes[..utf8StringLength])
                : Encoding.UTF8.GetString(bytes[..utf8StringLength]);
        }
#else
        /// <summary>
        /// Decodes an UTF-8 string from the message buffer through a pooled
        /// array, there is no span overload of Encoding.GetString here.
        /// </summary>
        private static string DecodeUtf8String(ReadOnlySpan<byte> bytes)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(bytes.Length);
            try
            {
                bytes.CopyTo(buffer);
                return DecodeUtf8String(buffer, bytes.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Decodes the first <paramref name="count"/> bytes as UTF-8 string.
        /// </summary>
        private static string DecodeUtf8String(byte[] bytes, int count)
        {
            // If 0 terminated, decrease length to remove 0 terminators before converting to string
            int utf8StringLength = count;
            while (utf8StringLength > 0 && bytes[utf8StringLength - 1] == 0)
            {
                utf8StringLength--;
            }
            return Encoding.UTF8.GetString(bytes, 0, utf8StringLength);
        }

        /// <summary>
        /// Reads up to <paramref name="count"/> bytes like BinaryReader.ReadBytes,
        /// that is until the count is read or the stream ends, without
        /// allocating the result.
        /// </summary>
        /// <returns>The number of bytes read.</returns>
        private int ReadFromReader(byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = m_reader.Read(buffer, total, count - total);
                if (read == 0)
                {
                    break;
                }
                total += read;
            }
            return total;
        }

        /// <summary>
        /// Reads up to the length of <paramref name="destination"/> bytes like
        /// BinaryReader.ReadBytes through a pooled buffer.
        /// </summary>
        /// <returns>The number of bytes read.</returns>
        private int ReadFromReader(Span<byte> destination)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(destination.Length, kMaxPooledReadLength));
            try
            {
                int total = 0;
                while (total < destination.Length)
                {
                    int read = ReadFromReader(
                        buffer,
                        Math.Min(buffer.Length, destination.Length - total));
                    if (read == 0)
                    {
                        break;
                    }
                    buffer.AsSpan(0, read).CopyTo(destination.Slice(total));
                    total += read;
                }
                return total;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private const int kMaxPooledReadLength = 64 * 1024;
#endif

        /// <inheritdoc/>
        public DateTimeUtc ReadDateTime(string? fieldName)
        {
            return new DateTimeUtc(SafeReadInt64());
        }

        /// <inheritdoc/>
        public Uuid ReadGuid(string? fieldName)
        {
            const int kGuidLength = 16;
            Span<byte> bytes = stackalloc byte[kGuidLength];
            ReadRawBytes(bytes);
#if NET6_0_OR_GREATER
            return new Uuid(new Guid(bytes));
#else
            // the layout of Guid(byte[]): little endian a, b and c then d to k.
            return new Uuid(new Guid(
                BinaryPrimitives.ReadInt32LittleEndian(bytes),
                BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(4)),
                BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(6)),
                bytes[8],
                bytes[9],
                bytes[10],
                bytes[11],
                bytes[12],
                bytes[13],
                bytes[14],
                bytes[15]));
#endif
        }

        /// <inheritdoc/>
        public ByteString ReadByteString(string? fieldName)
        {
            return ReadByteString(Context.MaxByteStringLength);
        }

        /// <summary>
        /// Reads a byte string from the stream.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public ByteString ReadByteString(int maxByteStringLength)
        {
            int length = ReadByteStringLength(maxByteStringLength);
            return length < 0 ? default : ReadByteStringBytes(length);
        }

        /// <summary>
        /// Reads the length of a ByteString, which is negative for a null one, and
        /// checks it against the limit.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ReadByteStringLength(int maxByteStringLength)
        {
            int length = SafeReadInt32(nameof(ReadByteString));

            if (maxByteStringLength > 0 && maxByteStringLength < length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxByteStringLength {0} < {1}",
                    maxByteStringLength,
                    length);
            }

            return length;
        }

        /// <summary>
        /// Reads the <paramref name="length"/> bytes of a ByteString.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ByteString ReadByteStringBytes(int length)
        {
            return ByteString.From(SafeReadBytes(length));
        }

        private ByteString ReadBatchBody()
        {
            int length = ReadByteStringLength(Context.MaxByteStringLength);
            if (length < 0)
            {
                return default;
            }
            if (length > m_captureSpace.Length && m_captureSlotsLeft > 1)
            {
                // A shorter body can leave a few unused bytes. Start a new block when the
                // next body will not fit, without copying the slices already handed out.
                int available = (int)Math.Min(m_captureBlockLimit, GetRemainingLength());
                int slots = Math.Min(m_captureSlotsLeft, available / length);
                if (slots > 1)
                {
                    m_captureSpace = new byte[length * slots];
                }
            }
            if (m_captureSlotsLeft > 0)
            {
                // Only observed bytes justify growth, including a large first body stored separately.
                m_captureSlotsLeft--;
                m_captureBlockLimit += Math.Min(length, kMaxPreallocatedArrayBytes - m_captureBlockLimit);
            }
            if (length == 0 || length > m_captureSpace.Length)
            {
                return ReadByteStringBytes(length);
            }
            Memory<byte> body = m_captureSpace[..length];
            SafeReadBytes(body.Span);
            m_captureSpace = m_captureSpace[length..];
            return new ByteString(body);
        }

        /// <inheritdoc/>
        public XmlElement ReadXmlElement(string? fieldName)
        {
            ByteString bytes = ReadByteString(Context.MaxStringLength);

            if (bytes.IsEmpty)
            {
                return default;
            }

            // If 0 terminated, decrease length before converting to string
            int utf8StringLength = bytes.Length;
            while (utf8StringLength > 0 && bytes[utf8StringLength - 1] == 0)
            {
                utf8StringLength--;
            }
            string xmlString = Encoding.UTF8.GetString(bytes.ToArray(), 0, utf8StringLength);
            EncodingLimits.CheckXmlElementDepth(
                xmlString,
                EncodingLimits.GetMaxXmlElementDepth(Context, m_nestingLevel));
            return XmlElement.From(xmlString);
        }

        /// <inheritdoc/>
        public NodeId ReadNodeId(string? fieldName)
        {
            byte encodingByte = SafeReadByte();

            ReadNodeIdBody(encodingByte, out NodeId value);

            if (m_namespaceMappings != null)
            {
                return value.WithNamespaceIndex(IndexMapping.Map(
                    m_namespaceMappings, value.NamespaceIndex, m_undefinedIndexesAreUnknown));
            }

            return value;
        }

        /// <inheritdoc/>
        public ExpandedNodeId ReadExpandedNodeId(string? fieldName)
        {
            byte encodingByte = SafeReadByte();

            ReadNodeIdBody(encodingByte, out NodeId body);
            var expandedNodeId = new ExpandedNodeId(body);

            // read the namespace uri if present.
            if ((encodingByte & 0x80) != 0)
            {
                string? namespaceUri = ReadString(null);
                expandedNodeId = expandedNodeId.WithNamespaceUri(namespaceUri);
            }

            // read the server index if present.
            if ((encodingByte & 0x40) != 0)
            {
                uint serverIndex = SafeReadUInt32();
                expandedNodeId = expandedNodeId.WithServerIndex(serverIndex);
            }

            // Part 6 5.2.2.10: when the NamespaceUri is present the encoded
            // NamespaceIndex is 0 and carries no meaning, so there is no index
            // to map. WithNamespaceIndex would also discard the decoded uri.
            if (m_namespaceMappings != null &&
                string.IsNullOrEmpty(expandedNodeId.NamespaceUri))
            {
                expandedNodeId = expandedNodeId.WithNamespaceIndex(IndexMapping.Map(
                    m_namespaceMappings, expandedNodeId.NamespaceIndex, m_undefinedIndexesAreUnknown));
            }

            if (m_serverMappings != null)
            {
                expandedNodeId = expandedNodeId.WithServerIndex(IndexMapping.Map(
                    m_serverMappings, expandedNodeId.ServerIndex, m_undefinedIndexesAreUnknown));
            }

            return expandedNodeId;
        }

        /// <inheritdoc/>
        public StatusCode ReadStatusCode(string? fieldName)
        {
            return SafeReadUInt32();
        }

        /// <inheritdoc/>
        public DiagnosticInfo? ReadDiagnosticInfo(string? fieldName)
        {
            return ReadDiagnosticInfo(0);
        }

        /// <inheritdoc/>
        public QualifiedName ReadQualifiedName(string? fieldName)
        {
            ushort namespaceIndex = ReadUInt16(null);
            string? name = ReadString(null);

            if (m_namespaceMappings != null)
            {
                namespaceIndex = IndexMapping.Map(
                    m_namespaceMappings, namespaceIndex, m_undefinedIndexesAreUnknown);
            }

            return new QualifiedName(name, namespaceIndex);
        }

        /// <inheritdoc/>
        public LocalizedText ReadLocalizedText(string? fieldName)
        {
            // read the encoding byte.
            byte encodingByte = SafeReadByte();

            string? text = null;
            string? locale = null;

            // read the fields of the diagnostic info structure.
            if ((encodingByte & (byte)LocalizedTextEncodingBits.Locale) != 0)
            {
                locale = ReadString(null);
            }

            if ((encodingByte & (byte)LocalizedTextEncodingBits.Text) != 0)
            {
                text = ReadString(null);
            }

            return new LocalizedText(locale, text);
        }

        /// <inheritdoc/>
        public Variant ReadVariant(string? fieldName)
        {
            CheckAndIncrementNestingLevel();

            try
            {
                byte encodingByte = SafeReadByte();
                int typeId = encodingByte & (byte)VariantArrayEncodingBits.TypeMask;

                // The built-in type ids 26 through 31 are reserved: decoders
                // shall accept them and assume the value is a ByteString
                // (OPC 10000-6 5.2.2.16). The ids 26-29 the SDK assigns to its
                // pseudo types (Number, Integer, UInteger, Enumeration) are
                // never written to the wire (Enumeration is sent as Int32).
                if (typeId is >= kFirstReservedVariantTypeId and <= kLastReservedVariantTypeId)
                {
                    typeId = (int)BuiltInType.ByteString;
                }

                // Only a mask of 0 is a NULL without further fields; with the
                // array bit set, ArrayLength (and ArrayDimensions) are present
                // (OPC 10000-6 5.2.2.16). A Null element has no bytes, so
                // consume and bound them to stay in sync and return NULL.
                if (typeId == (int)BuiltInType.Null &&
                    (encodingByte & (byte)VariantArrayEncodingBits.Array) != 0)
                {
                    ReadArrayLength(0);
                    if ((encodingByte & (byte)VariantArrayEncodingBits.ArrayDimensions) != 0)
                    {
                        ReadInt32Array(null);
                    }
                    return Variant.Null;
                }

                var typeInfo = TypeInfo.Create(
                    (BuiltInType)typeId,
                    (encodingByte & (byte)VariantArrayEncodingBits.Array) == 0 ?
                        ValueRanks.Scalar :
                    (encodingByte & (byte)VariantArrayEncodingBits.ArrayDimensions) == 0 ?
                        ValueRanks.OneDimension :
                        ValueRanks.TwoDimensions);
                return ReadVariantValue(typeInfo, false);
            }
            finally
            {
                m_nestingLevel--;
            }
        }

        /// <inheritdoc/>
        public DataValue ReadDataValue(string? fieldName)
        {
            // read the encoding byte.
            byte encodingByte = SafeReadByte();

            if (encodingByte == 0)
            {
                // BinaryEncoder writes a single zero byte when IsNull is
                // true (i.e. the value was default(DataValue)). Round-trip
                // that as DataValue.Null so callers can distinguish
                // "absent" from "explicitly empty".
                return DataValue.Null;
            }

            // read the fields of the DataValue structure into locals so the
            // DataValue is constructed once instead of via a chain of
            // intermediate "With..." struct copies.
            Variant wrappedValue = Variant.Null;
            uint statusCode = 0;
            DateTimeUtc sourceTimestamp = DateTimeUtc.MinValue;
            DateTimeUtc serverTimestamp = DateTimeUtc.MinValue;
            ushort sourcePicoseconds = 0;
            ushort serverPicoseconds = 0;

            if ((encodingByte & (byte)DataValueEncodingBits.Value) != 0)
            {
                wrappedValue = ReadVariant(null);
            }

            if ((encodingByte & (byte)DataValueEncodingBits.StatusCode) != 0)
            {
                statusCode = SafeReadUInt32();
            }

            // Picoseconds without their timestamp are read and ignored, and
            // values >= 10000 are treated as 9999 (OPC 10000-6 5.2.2.17).
            bool hasTimestamp = (encodingByte &
                (byte)DataValueEncodingBits.SourceTimestamp) != 0;
            if (hasTimestamp)
            {
                sourceTimestamp = ReadDateTime(null);
            }
            if ((encodingByte & (byte)DataValueEncodingBits.SourcePicoseconds) != 0)
            {
                ushort picoseconds = ReadUInt16(null);
                if (hasTimestamp)
                {
                    sourcePicoseconds = Math.Min(picoseconds, kMaxPicoseconds);
                }
            }

            hasTimestamp = (encodingByte & (byte)DataValueEncodingBits.ServerTimestamp) != 0;
            if (hasTimestamp)
            {
                serverTimestamp = ReadDateTime(null);
            }
            if ((encodingByte & (byte)DataValueEncodingBits.ServerPicoseconds) != 0)
            {
                ushort picoseconds = ReadUInt16(null);
                if (hasTimestamp)
                {
                    serverPicoseconds = Math.Min(picoseconds, kMaxPicoseconds);
                }
            }

            return DataValue.FromStored(
                wrappedValue,
                statusCode,
                sourceTimestamp,
                serverTimestamp,
                sourcePicoseconds,
                serverPicoseconds);
        }

        /// <inheritdoc/>
        public ExtensionObject ReadExtensionObject(string? fieldName)
        {
            return ReadExtensionObject(fieldName, inVariant: false);
        }

        /// <summary>
        /// Copies a body that is decoded on first use into a rented buffer.
        /// </summary>
        private ExtensionObject ReadDeferredExtensionObject(
            ExpandedNodeId typeId,
            IEncodeableType activator,
            int length)
        {
            // the eager path enforces the limit when it starts on the body, and a body
            // without nested structures would never reach another check.
            CheckNestingLevel(m_nestingLevel);

            // never rent a length the input cannot satisfy.
            CheckRemainingBytes(length, nameof(ReadExtensionObject));
            if (Context.MaxMessageSize > 0 && Context.MaxMessageSize < length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize exceeded in ExtensionObject: {0} < {1}",
                    Context.MaxMessageSize,
                    length);
            }
            // the deferred body counts its encodeables with this message, and
            // this decoder counts the body itself as the eager path does.
            CountEncodeable();
            DecoderRecoveries shared = ShareEncodeableCount();
            byte[] buffer = DeferredExtensionObjectBody.Rent(length);
            try
            {
                ReadRawBytes(buffer.AsSpan(0, length));
            }
            catch
            {
                DeferredExtensionObjectBody.Return(buffer);
                throw;
            }
            return new ExtensionObject(
                typeId,
                new DeferredExtensionObjectBody(
                    typeId,
                    buffer,
                    length,
                    activator,
                    Context,
                    m_nestingLevel + 1,
                    shared));
        }

        /// <summary>
        /// Decodes a binary body on seekable input, retaining the original
        /// namespace-zero failure and bounded recovery policy.
        /// </summary>
        private ExtensionObject ReadBinaryExtensionObject(
            NodeId typeId,
            ExtensionObject extension,
            IEncodeableType? activator,
            int length)
        {
            // save the current position.
            int start = Position;

            // create instance of type.
            IEncodeable? encodeable = null;
            if (activator != null && length >= -1)
            {
                encodeable = activator.CreateInstance();
            }

            // process known type.
            if (encodeable != null)
            {
                bool resetStream = true;
                string errorMessage = string.Empty;
                Exception? exception = null;
                uint nestingLevel = m_nestingLevel;
                CountEncodeable();

                // Publish the extent of this body for the duration of the call.
                // A type whose last field has no self-describing length - the
                // Decimal of OPC 10000-6 5.1.10 is the one built-in case -
                // cannot otherwise know where its value ends, because the count
                // is carried by the ExtensionObject Length rather than by the
                // field. Nested bodies save and restore it like the nesting
                // level below.
                int bodyEnd = m_bodyEnd;
                m_bodyEnd = length >= 0 ? start + length : -1;

                CheckAndIncrementNestingLevel();

                try
                {
                    // decode body.
                    ExtensionObjectCaptureBase.DecodeFields(this, ref encodeable);

                    // verify the decoder did not exceed the length of the encodeable object
                    int used = Position - start;
                    if (length >= 0 && length != used)
                    {
                        errorMessage = "Length mismatch";
                        exception = null;
                    }
                    else
                    {
                        // success!
                        resetStream = false;
                    }
                }
                catch (EndOfStreamException eofStream)
                {
                    errorMessage = "End of stream";
                    exception = eofStream;
                }
                catch (ServiceResultException sre) when (
                    sre.StatusCode == StatusCodes.BadDecodingError)
                {
                    // BadEncodingLimitsExceeded is not caught: like in the XML
                    // branch a limit breach must not be downgraded into keeping
                    // the over limit body, which a consumer later decodes with a
                    // fresh decoder whose nesting level starts at 0.
                    errorMessage = sre.Message;
                    exception = sre;
                }
                finally
                {
                    m_nestingLevel = nestingLevel;
                    m_bodyEnd = bodyEnd;
                }

                if (resetStream)
                {
                    // type was known but decoding failed,
                    // reset stream to return ExtensionObject if configured to do so!
                    // decoding failure of a known type in ns=0 is always a decoding error.
                    if (typeId.NamespaceIndex == 0 ||
                        !ShareEncodeableCount().TryReserve(Context.MaxDecoderRecoveries))
                    {
                        throw exception
                            ?? ServiceResultException.Create(
                                StatusCodes.BadDecodingError,
                                "{0}, failed to decode encodeable type '{1}', NodeId='{2}'.",
                                errorMessage,
                                activator!.XmlName,
                                extension.TypeId);
                    }

                    if (m_recoveries!.TryLogFailure())
                    {
                        // log the error only once to avoid flooding the log.
                        Logger.DecodeEncodeableRecovered(
                            exception,
                            errorMessage,
                            activator!.XmlName,
                            extension.TypeId);
                    }

                    // reset the stream to the begin of the ExtensionObject body.
                    SetPosition(start);
                    encodeable = null;
                }
            }

            // process unknown type.
            if (encodeable == null)
            {
                // figure out how long the object is.
                if (length < 0)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Cannot determine length of unknown extension object body with type '{0}'.",
                        extension.TypeId);
                }

                // check the length.
                if (Context.MaxByteStringLength > 0 && Context.MaxByteStringLength < length)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "MaxByteStringLength exceeded in ExtensionObject: {0} < {1}",
                        Context.MaxByteStringLength,
                        length);
                }

                if (m_undefinedIndexesAreUnknown && !m_keepsMappingsWithBodies && length > 0)
                {
                    IndexMapping.CheckEncodedBody(
                        extension.TypeId, Context, m_namespaceMappings, m_serverMappings);
                }

                // read the bytes of the body.
                extension = new ExtensionObject(
                    extension.TypeId,
                    ReadByteStringBytes(length));
                return m_keepsMappingsWithBodies
                    ? extension.WithIndexMappings(Context, m_namespaceMappings, m_serverMappings)
                    : extension;
            }

            // any unread data indicates a decoding error.
            if (length >= 0)
            {
                long unused = length - (Position - start);
                if (unused > 0)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Cannot skip {0} bytes of unknown extension object body with type '{1}'.",
                        unused,
                        extension.TypeId);
                }
            }
            return new ExtensionObject(extension.TypeId, encodeable);
        }

        /// <inheritdoc/>
        public T ReadEncodeable<T>(string? fieldName, ExpandedNodeId encodeableTypeId)
            where T : IEncodeable
        {
            if (!Context.Factory.TryGetEncodeableType(
                encodeableTypeId,
                out IEncodeableType? activator))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Cannot decode type '{0}'.",
                    encodeableTypeId);
            }

            return ReadRegisteredEncodeable<T>(encodeableTypeId, activator);
        }

        private T ReadRegisteredEncodeable<T>(ExpandedNodeId encodeableTypeId, IEncodeableType activator)
            where T : IEncodeable
        {
            if (activator.CreateInstance() is not T encodeable)
            {
                // The type id comes from the wire and need not name a T at all.
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Type '{0}' is not a {1}.",
                    encodeableTypeId,
                    typeof(T).Name);
            }
            CountEncodeable();
            CheckAndIncrementNestingLevel();
            try
            {
                ExtensionObjectCaptureBase.DecodeFields(this, ref encodeable);
            }
            finally
            {
                m_nestingLevel--;
            }
            return encodeable;
        }

        /// <inheritdoc/>
        public T ReadEncodeable<T>(string? fieldName) where T : IEncodeable, new()
        {
            CountEncodeable();
            CheckAndIncrementNestingLevel();
            var encodeable = new T();
            try
            {
                ExtensionObjectCaptureBase.DecodeFields(this, ref encodeable);
            }
            finally
            {
                m_nestingLevel--;
            }
            return encodeable;
        }

        /// <summary>
        /// Reads a structure field into <paramref name="existing"/> instead of a new
        /// instance, when it is exactly a <typeparamref name="T"/>. The generated
        /// <c>Decode</c> of a structure passes the instance that its own initialization
        /// created for the field, which no other object references, so decoding a
        /// structure does not allocate the default value of the field only to replace it.
        /// The limits are checked as for <see cref="ReadEncodeable{T}(string)"/>.
        /// </summary>
        /// <typeparam name="T">The type of the field.</typeparam>
        /// <param name="fieldName">The name of the field.</param>
        /// <param name="existing">The current value of the field, or null.</param>
        public T ReadEncodeableInto<T>(string? fieldName, T? existing)
            where T : class, IEncodeable, new()
        {
            if (existing == null || existing.GetType() != typeof(T))
            {
                return ReadEncodeable<T>(fieldName);
            }
            CountEncodeable();
            CheckAndIncrementNestingLevel();
            try
            {
                ExtensionObjectCaptureBase.DecodeFields(this, ref existing);
            }
            finally
            {
                m_nestingLevel--;
            }
            return existing;
        }

        /// <summary>
        /// When set, the arrays of structures that the decoder reads at the nesting
        /// level of <see cref="RentStructureArrays"/> are rented from
        /// <see cref="ArrayPool{T}.Shared"/> and recorded here, so that their owner can
        /// return them once nothing reads the decoded value any more. Arrays nested
        /// deeper, such as those in the value of a Variant, are allocated as usual: a
        /// copy of a notification by value keeps them. Used for the deferred bodies of
        /// Publish notifications only.
        /// </summary>
        internal RentedArrays? RentedArrays { get; private set; }

        /// <summary>
        /// Rents the arrays of structures read at the current nesting level into
        /// <paramref name="rentedArrays"/> until the message ends.
        /// </summary>
        internal void RentStructureArrays(RentedArrays rentedArrays)
        {
            RentedArrays = rentedArrays;
            m_rentedArraysNestingLevel = m_nestingLevel;
        }

        /// <summary>
        /// Reads an array of structures into a rented array, when the array may be
        /// allocated at its full length. The limits that apply to an allocated array
        /// apply unchanged: the length is validated before, and an array that would
        /// exceed the preallocation budget is read as usual.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <typeparam name="TReader">Reads a single element.</typeparam>
        private ArrayOf<T> ReadRentedArray<T, TReader>(
            RentedArrays rentedArrays,
            TReader reader,
            [CallerMemberName] string callerMemberName = "")
            where TReader : struct, IElementReader<T>
        {
            int length = ReadArrayLength(reader.MinElementSize, callerMemberName);
            if (length == -1)
            {
                return default;
            }
            if (length == 0)
            {
                return ArrayOf.Empty<T>();
            }
            long bytes = (long)length * Unsafe.SizeOf<T>();
            if (GetInitialArrayCapacity<T>(length) < length)
            {
                long remaining = GetRemainingLength();
                if (remaining < 0 ||
                    m_preallocatedBytes + bytes > kMaxPreallocatedBytesPerRemainingByte * remaining)
                {
                    return ReadArrayElements<T, TReader>(length, reader);
                }
            }

            T[] values = ArrayPool<T>.Shared.Rent(length);
            rentedArrays.Add(values, length);
            long preallocatedBytes = m_preallocatedBytes;
            m_preallocatedBytes = preallocatedBytes + bytes;
            try
            {
                for (int ii = 0; ii < length; ii++)
                {
                    values[ii] = reader.Read(this);
                }
            }
            finally
            {
                m_preallocatedBytes = preallocatedBytes;
            }
            // not AsMemory: its Memory to ReadOnlyMemory conversion can be
            // miscompiled by the optimizing .NET Framework JIT, see ArrayOf(T[]).
            return new ArrayOf<T>(new ReadOnlyMemory<T>(values, 0, length));
        }

        /// <inheritdoc/>
        public T ReadEncodeableAsExtensionObject<T>(string? fieldName)
            where T : IEncodeable
        {
            return ReadExtensionObject(fieldName, inVariant: false, typed: true)
                .GetTypedBody<T>(Context, m_keepsMappingsWithBodies);
        }

        /// <inheritdoc/>
        public T ReadEnumerated<T>(string? fieldName) where T : struct, Enum
        {
            return EnumHelper.Int32ToEnum<T>(SafeReadInt32());
        }

        /// <inheritdoc/>
        public EnumValue ReadEnumerated(string? fieldName)
        {
            return EnumValue.From(SafeReadInt32());
        }

        /// <inheritdoc/>
        public ArrayOf<bool> ReadBooleanArray(string? fieldName)
        {
            return ReadArray<bool, BooleanElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<sbyte> ReadSByteArray(string? fieldName)
        {
            return ReadFixedWidthArray<sbyte>();
        }

        /// <inheritdoc/>
        public ArrayOf<byte> ReadByteArray(string? fieldName)
        {
            return ReadFixedWidthArray<byte>();
        }

        /// <inheritdoc/>
        public ArrayOf<short> ReadInt16Array(string? fieldName)
        {
            return ReadFixedWidthArray<short>();
        }

        /// <inheritdoc/>
        public ArrayOf<ushort> ReadUInt16Array(string? fieldName)
        {
            return ReadFixedWidthArray<ushort>();
        }

        /// <inheritdoc/>
        public ArrayOf<int> ReadInt32Array(string? fieldName)
        {
            return ReadFixedWidthArray<int>();
        }

        /// <inheritdoc/>
        public ArrayOf<uint> ReadUInt32Array(string? fieldName)
        {
            return ReadFixedWidthArray<uint>();
        }

        /// <inheritdoc/>
        public ArrayOf<long> ReadInt64Array(string? fieldName)
        {
            return ReadFixedWidthArray<long>();
        }

        /// <inheritdoc/>
        public ArrayOf<ulong> ReadUInt64Array(string? fieldName)
        {
            return ReadFixedWidthArray<ulong>();
        }

        /// <inheritdoc/>
        public ArrayOf<float> ReadFloatArray(string? fieldName)
        {
            return ReadFixedWidthArray<float>();
        }

        /// <inheritdoc/>
        public ArrayOf<double> ReadDoubleArray(string? fieldName)
        {
            return ReadFixedWidthArray<double>();
        }

        /// <inheritdoc/>
        public ArrayOf<string?> ReadStringArray(string? fieldName)
        {
            return ReadArray<string?, StringElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<DateTimeUtc> ReadDateTimeArray(string? fieldName)
        {
            return ReadArray<DateTimeUtc, DateTimeElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<Uuid> ReadGuidArray(string? fieldName)
        {
            return ReadArray<Uuid, GuidElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<ByteString> ReadByteStringArray(string? fieldName)
        {
            return ReadArray<ByteString, ByteStringElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<XmlElement> ReadXmlElementArray(string? fieldName)
        {
            return ReadArray<XmlElement, XmlElementElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<NodeId> ReadNodeIdArray(string? fieldName)
        {
            return ReadArray<NodeId, NodeIdElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<ExpandedNodeId> ReadExpandedNodeIdArray(string? fieldName)
        {
            return ReadArray<ExpandedNodeId, ExpandedNodeIdElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<StatusCode> ReadStatusCodeArray(string? fieldName)
        {
            return ReadArray<StatusCode, StatusCodeElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<DiagnosticInfo?> ReadDiagnosticInfoArray(string? fieldName)
        {
            return ReadArray<DiagnosticInfo?, DiagnosticInfoElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<QualifiedName> ReadQualifiedNameArray(string? fieldName)
        {
            return ReadArray<QualifiedName, QualifiedNameElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<LocalizedText> ReadLocalizedTextArray(string? fieldName)
        {
            return ReadArray<LocalizedText, LocalizedTextElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<Variant> ReadVariantArray(string? fieldName)
        {
            return ReadArray<Variant, VariantElementReader>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<DataValue> ReadDataValueArray(string? fieldName)
        {
            return Context is ServiceMessageContext { BatchBinaryCaptures: true } &&
                m_hasBuffer && m_captureBlockLimit == 0 && fieldName == "Results"
                ? ReadCapturedResults()
                : ReadArray<DataValue, DataValueElementReader>(default);
        }

        private ArrayOf<DataValue> ReadCapturedResults()
        {
            var reader = new DataValueElementReader();
            int length = ReadArrayLength(reader.MinElementSize, nameof(ReadDataValueArray));
            if (length < 0)
            {
                return default;
            }
            m_captureSlotsLeft = length;
            m_captureBlockLimit = 512;
            try
            {
                return ReadArrayElements<DataValue, DataValueElementReader>(length, reader);
            }
            finally
            {
                m_captureSlotsLeft = 0;
                m_captureBlockLimit = 0;
                m_captureSpace = default;
            }
        }

        /// <inheritdoc/>
        public ArrayOf<ExtensionObject> ReadExtensionObjectArray(string? fieldName)
        {
            return ReadArray<ExtensionObject, ExtensionObjectElementReader>(new(fieldName, false));
        }

        /// <inheritdoc/>
        public ArrayOf<T> ReadEncodeableArray<T>(string? fieldName,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            // An encodeable can encode to no bytes at all, only the
            // MaxArrayLength limit applies to its element count.
            return ReadArray<T, EncodeableByTypeIdElementReader<T>>(new(encodeableTypeId));
        }

        /// <inheritdoc/>
        public MatrixOf<T> ReadEncodeableMatrix<T>(string? fieldName,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.2.5
            // An encodeable can encode to no bytes at all, only the
            // MaxArrayLength limit applies to its element count.
            return ReadInlineMatrix<T, EncodeableByTypeIdElementReader<T>>(
                encodeableTypeId,
                new(encodeableTypeId));
        }

        /// <inheritdoc/>
        public MatrixOf<T> ReadEncodeableMatrix<T>(string? fieldName)
            where T : IEncodeable, new()
        {
            // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.2.5
            return ReadInlineMatrix<T, EncodeableElementReader<T>>(typeof(T).Name, default);
        }

        /// <inheritdoc/>
        public ArrayOf<T> ReadEncodeableArrayAsExtensionObjects<T>(string? fieldName)
            where T : IEncodeable
        {
            return ReadArray<T, EncodeableAsExtensionObjectElementReader<T>>(new(fieldName));
        }

        /// <inheritdoc/>
        public ArrayOf<T> ReadEncodeableArray<T>(string? fieldName)
            where T : IEncodeable, new()
        {
            RentedArrays? rentedArrays = RentedArrays;
            if (rentedArrays != null && m_nestingLevel == m_rentedArraysNestingLevel)
            {
                return ReadRentedArray<T, EncodeableElementReader<T>>(rentedArrays, default);
            }
            return ReadArray<T, EncodeableElementReader<T>>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<T> ReadEnumeratedArray<T>(string? fieldName) where T : struct, Enum
        {
            return ReadArray<T, EnumeratedElementReader<T>>(default);
        }

        /// <inheritdoc/>
        public ArrayOf<EnumValue> ReadEnumeratedArray(string? fieldName)
        {
            return ReadArray<EnumValue, EnumValueElementReader>(default);
        }

        /// <inheritdoc/>
        public Variant ReadVariantValue(string? fieldName, TypeInfo typeInfo)
        {
            return ReadVariantValue(typeInfo, true);
        }

        /// <inheritdoc/>
        public uint ReadSwitchField(IList<string> switches, out string? fieldName)
        {
            fieldName = null;
            return ReadUInt32("SwitchField");
        }

        /// <inheritdoc/>
        public uint ReadEncodingMask(IList<string> masks)
        {
            return ReadUInt32("EncodingMask");
        }

        /// <inheritdoc/>
        public bool HasField(string fieldName)
        {
            return true;
        }

        /// <summary>
        /// Read variant value which is the content of the variant.
        /// </summary>
        /// <returns></returns>
        /// <exception cref="ServiceResultException"></exception>
        private Variant ReadVariantValue(TypeInfo typeInfo, bool readRawValue)
        {
            if (typeInfo.IsUnknown)
            {
                return default;
            }

            // Each form is read by its own method. A Variant nested in a Variant
            // array, a DataValue or an ExtensionObject recurses through here, and a
            // single method holding the temporaries of all three switches made every
            // nesting level cost several KB of stack.
            if (typeInfo.IsScalar)
            {
                return ReadScalarVariantValue(typeInfo);
            }
            if (typeInfo.IsArray)
            {
                return ReadArrayVariantValue(typeInfo);
            }
            if (readRawValue)
            {
                // A multi-dimensional structure field is an inline matrix.
                // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.2.5
                return ReadInlineMatrix(typeInfo);
            }
            return ReadMatrixVariantValue(typeInfo);
        }

        /// <summary>
        /// Reads the value of a scalar Variant.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private Variant ReadScalarVariantValue(TypeInfo typeInfo)
        {
            switch (typeInfo.BuiltInType)
            {
                case BuiltInType.Null:
                    return Variant.Null;
                case BuiltInType.Boolean:
                    return Variant.From(SafeReadBoolean());
                case BuiltInType.SByte:
                    return Variant.From(SafeReadSByte());
                case BuiltInType.Byte:
                    return Variant.From(SafeReadByte());
                case BuiltInType.Int16:
                    return Variant.From(SafeReadInt16());
                case BuiltInType.UInt16:
                    return Variant.From(SafeReadUInt16());
                case BuiltInType.Int32:
                    return Variant.From(SafeReadInt32());
                case BuiltInType.Enumeration:
                    return Variant.From(ReadEnumerated(null));
                case BuiltInType.UInt32:
                    return Variant.From(SafeReadUInt32());
                case BuiltInType.Int64:
                    return Variant.From(SafeReadInt64());
                case BuiltInType.UInt64:
                    return Variant.From(SafeReadUInt64());
                case BuiltInType.Float:
                    return Variant.From(SafeReadFloat());
                case BuiltInType.Double:
                    return Variant.From(SafeReadDouble());
                case BuiltInType.String:
                    return Variant.From(ReadString(null)!);
                case BuiltInType.DateTime:
                    return Variant.From(ReadDateTime(null));
                case BuiltInType.Guid:
                    return Variant.From(ReadGuid(null));
                case BuiltInType.ByteString:
                    return Variant.From(ReadByteString(null));
                case BuiltInType.XmlElement:
                    return Variant.From(ReadXmlElement(null));
                case BuiltInType.NodeId:
                    return Variant.From(ReadNodeId(null));
                case BuiltInType.ExpandedNodeId:
                    return Variant.From(ReadExpandedNodeId(null));
                case BuiltInType.StatusCode:
                    return Variant.From(ReadStatusCode(null));
                case BuiltInType.QualifiedName:
                    return Variant.From(ReadQualifiedName(null));
                case BuiltInType.LocalizedText:
                    return Variant.From(ReadLocalizedText(null));
                case BuiltInType.ExtensionObject:
                    return Variant.From(ReadExtensionObject(null, inVariant: true));
                case BuiltInType.DataValue:
                    return Variant.From(ReadDataValue(null));
                case BuiltInType.Variant:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                case BuiltInType.DiagnosticInfo:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unsupported built in type for Variant content ({0}).",
                        typeInfo);
                default:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unexpected scalar built in type ({0}).",
                        typeInfo);
            }
        }

        /// <summary>
        /// Reads the value of a one-dimensional Variant array.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private Variant ReadArrayVariantValue(TypeInfo typeInfo)
        {
            switch (typeInfo.BuiltInType)
            {
                case BuiltInType.Null:
                    return Variant.Null;
                case BuiltInType.Boolean:
                    return Variant.From(ReadBooleanArray(null));
                case BuiltInType.SByte:
                    return Variant.From(ReadSByteArray(null));
                case BuiltInType.Byte:
                    return Variant.From(ReadByteArray(null));
                case BuiltInType.Int16:
                    return Variant.From(ReadInt16Array(null));
                case BuiltInType.UInt16:
                    return Variant.From(ReadUInt16Array(null));
                case BuiltInType.Int32:
                    return Variant.From(ReadInt32Array(null));
                case BuiltInType.Enumeration:
                    return Variant.From(ReadEnumeratedArray(null));
                case BuiltInType.UInt32:
                    return Variant.From(ReadUInt32Array(null));
                case BuiltInType.Int64:
                    return Variant.From(ReadInt64Array(null));
                case BuiltInType.UInt64:
                    return Variant.From(ReadUInt64Array(null));
                case BuiltInType.Float:
                    return Variant.From(ReadFloatArray(null));
                case BuiltInType.Double:
                    return Variant.From(ReadDoubleArray(null));
                case BuiltInType.String:
#pragma warning disable CS8620 // Argument cannot be used due to differences in nullability
                    return Variant.From(ReadStringArray(null));
#pragma warning restore CS8620
                case BuiltInType.DateTime:
                    return Variant.From(ReadDateTimeArray(null));
                case BuiltInType.Guid:
                    return Variant.From(ReadGuidArray(null));
                case BuiltInType.ByteString:
                    return Variant.From(ReadByteStringArray(null));
                case BuiltInType.XmlElement:
                    return Variant.From(ReadXmlElementArray(null));
                case BuiltInType.NodeId:
                    return Variant.From(ReadNodeIdArray(null));
                case BuiltInType.ExpandedNodeId:
                    return Variant.From(ReadExpandedNodeIdArray(null));
                case BuiltInType.StatusCode:
                    return Variant.From(ReadStatusCodeArray(null));
                case BuiltInType.QualifiedName:
                    return Variant.From(ReadQualifiedNameArray(null));
                case BuiltInType.LocalizedText:
                    return Variant.From(ReadLocalizedTextArray(null));
                case BuiltInType.ExtensionObject:
                    return Variant.From(ReadArray<ExtensionObject, ExtensionObjectElementReader>(new(null, true)));
                case BuiltInType.DataValue:
#pragma warning disable CS8620 // Argument cannot be used due to differences in nullability
                    return Variant.From(ReadDataValueArray(null));
#pragma warning restore CS8620
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                case BuiltInType.Variant:
                    return Variant.From(ReadVariantArray(null));
                case BuiltInType.DiagnosticInfo:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unsupported built in type for Variant array content ({0}).",
                        typeInfo);
                default:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unexpected array built in type ({0}).",
                        typeInfo);
            }
        }

        /// <summary>
        /// Reads the value of a Variant matrix: the flattened elements followed
        /// by the dimensions.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private Variant ReadMatrixVariantValue(TypeInfo typeInfo)
        {
            // read the dimensions for variant encoding after the array.
            // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.2.2.16
            int[] ReadDims()
            {
                return ReadInt32Array(null).ToArray() ?? [];
            }

            static MatrixOf<T> ToMatrix<T>(
                ArrayOf<T> values,
                int[] dimensions,
                TypeInfo typeInfo)
            {
                MatrixOf.ThrowIfRankNotSupported(dimensions.Length);
                if (!MatrixOf.IsValidMatrix(dimensions, values.Count))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Variant matrix ArrayDimensions [{0}] are inconsistent with {1} element(s) ({2}).",
                        string.Join(",", dimensions),
                        values.Count,
                        typeInfo);
                }

                try
                {
                    return values.ToMatrix(dimensions);
                }
                catch (ArgumentException)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Variant matrix ArrayDimensions [{0}] are inconsistent with {1} element(s) ({2}).",
                        string.Join(",", dimensions),
                        values.Count,
                        typeInfo);
                }
            }

            switch (typeInfo.BuiltInType)
            {
                case BuiltInType.Null:
                    return Variant.Null;
                case BuiltInType.Boolean:
                    return Variant.From(ToMatrix(
                        ReadBooleanArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.SByte:
                    return Variant.From(ToMatrix(
                        ReadSByteArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.Byte:
                    return Variant.From(ToMatrix(
                        ReadByteArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.Int16:
                    return Variant.From(ToMatrix(
                        ReadInt16Array(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.UInt16:
                    return Variant.From(ToMatrix(
                        ReadUInt16Array(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.Int32:
                    return Variant.From(ToMatrix(
                        ReadInt32Array(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.Enumeration:
                    return Variant.From(ToMatrix(
                        ReadEnumeratedArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.UInt32:
                    return Variant.From(ToMatrix(
                        ReadUInt32Array(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.Int64:
                    return Variant.From(ToMatrix(
                        ReadInt64Array(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.UInt64:
                    return Variant.From(ToMatrix(
                        ReadUInt64Array(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.Float:
                    return Variant.From(ToMatrix(
                        ReadFloatArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.Double:
                    return Variant.From(ToMatrix(
                        ReadDoubleArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.String:
#pragma warning disable CS8620 // Argument cannot be used due to differences in nullability
                    return Variant.From(ToMatrix(
                        ReadStringArray(null),
                        ReadDims(),
                        typeInfo));
#pragma warning restore CS8620
                case BuiltInType.DateTime:
                    return Variant.From(ToMatrix(
                        ReadDateTimeArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.Guid:
                    return Variant.From(ToMatrix(
                        ReadGuidArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.ByteString:
                    return Variant.From(ToMatrix(
                        ReadByteStringArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.XmlElement:
                    return Variant.From(ToMatrix(
                        ReadXmlElementArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.NodeId:
                    return Variant.From(ToMatrix(
                        ReadNodeIdArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.ExpandedNodeId:
                    return Variant.From(ToMatrix(
                        ReadExpandedNodeIdArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.StatusCode:
                    return Variant.From(ToMatrix(
                        ReadStatusCodeArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.QualifiedName:
                    return Variant.From(ToMatrix(
                        ReadQualifiedNameArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.LocalizedText:
                    return Variant.From(ToMatrix(
                        ReadLocalizedTextArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.ExtensionObject:
                    return Variant.From(ToMatrix(
                        ReadArray<ExtensionObject, ExtensionObjectElementReader>(new(null, true)),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.DataValue:
#pragma warning disable CS8620 // Argument cannot be used due to differences in nullability
                    return Variant.From(ToMatrix(
                        ReadDataValueArray(null),
                        ReadDims(),
                        typeInfo));
#pragma warning restore CS8620
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                case BuiltInType.Variant:
                    return Variant.From(ToMatrix(
                        ReadVariantArray(null),
                        ReadDims(),
                        typeInfo));
                case BuiltInType.DiagnosticInfo:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unsupported built in type for Variant matrix content ({0}).",
                        typeInfo);
                default:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unexpected matrix built in type ({0}).",
                        typeInfo);
            }
        }

        /// <summary>
        /// Reads the value of a multi-dimensional structure field encoded
        /// with the inline matrix representation of OPC 10000-6 5.2.5
        /// Table 28.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private Variant ReadInlineMatrix(TypeInfo typeInfo)
        {
            switch (typeInfo.BuiltInType)
            {
                case BuiltInType.Null:
                    return Variant.Null;
                case BuiltInType.Boolean:
                    return Variant.From(
                        ReadInlineMatrix<bool, BooleanElementReader>(typeInfo, default));
                case BuiltInType.SByte:
                    return Variant.From(ReadInlineMatrixFixed<sbyte>(typeInfo));
                case BuiltInType.Byte:
                    return Variant.From(ReadInlineMatrixFixed<byte>(typeInfo));
                case BuiltInType.Int16:
                    return Variant.From(ReadInlineMatrixFixed<short>(typeInfo));
                case BuiltInType.UInt16:
                    return Variant.From(ReadInlineMatrixFixed<ushort>(typeInfo));
                case BuiltInType.Int32:
                    return Variant.From(ReadInlineMatrixFixed<int>(typeInfo));
                case BuiltInType.Enumeration:
                    return Variant.From(
                        ReadInlineMatrix<EnumValue, EnumValueElementReader>(typeInfo, default));
                case BuiltInType.UInt32:
                    return Variant.From(ReadInlineMatrixFixed<uint>(typeInfo));
                case BuiltInType.Int64:
                    return Variant.From(ReadInlineMatrixFixed<long>(typeInfo));
                case BuiltInType.UInt64:
                    return Variant.From(ReadInlineMatrixFixed<ulong>(typeInfo));
                case BuiltInType.Float:
                    return Variant.From(ReadInlineMatrixFixed<float>(typeInfo));
                case BuiltInType.Double:
                    return Variant.From(ReadInlineMatrixFixed<double>(typeInfo));
                case BuiltInType.String:
#pragma warning disable CS8620 // Argument cannot be used due to differences in nullability
                    return Variant.From(
                        ReadInlineMatrix<string?, StringElementReader>(typeInfo, default));
#pragma warning restore CS8620
                case BuiltInType.DateTime:
                    return Variant.From(
                        ReadInlineMatrix<DateTimeUtc, DateTimeElementReader>(typeInfo, default));
                case BuiltInType.Guid:
                    return Variant.From(
                        ReadInlineMatrix<Uuid, GuidElementReader>(typeInfo, default));
                case BuiltInType.ByteString:
                    return Variant.From(
                        ReadInlineMatrix<ByteString, ByteStringElementReader>(typeInfo, default));
                case BuiltInType.XmlElement:
                    return Variant.From(
                        ReadInlineMatrix<XmlElement, XmlElementElementReader>(typeInfo, default));
                case BuiltInType.NodeId:
                    return Variant.From(
                        ReadInlineMatrix<NodeId, NodeIdElementReader>(typeInfo, default));
                case BuiltInType.ExpandedNodeId:
                    return Variant.From(
                        ReadInlineMatrix<ExpandedNodeId, ExpandedNodeIdElementReader>(typeInfo, default));
                case BuiltInType.StatusCode:
                    return Variant.From(
                        ReadInlineMatrix<StatusCode, StatusCodeElementReader>(typeInfo, default));
                case BuiltInType.QualifiedName:
                    return Variant.From(
                        ReadInlineMatrix<QualifiedName, QualifiedNameElementReader>(typeInfo, default));
                case BuiltInType.LocalizedText:
                    return Variant.From(
                        ReadInlineMatrix<LocalizedText, LocalizedTextElementReader>(typeInfo, default));
                case BuiltInType.ExtensionObject:
                    return Variant.From(
                        ReadInlineMatrix<ExtensionObject, ExtensionObjectElementReader>(typeInfo, new(null, true)));
                case BuiltInType.DataValue:
#pragma warning disable CS8620 // Argument cannot be used due to differences in nullability
                    return Variant.From(
                        ReadInlineMatrix<DataValue, DataValueElementReader>(typeInfo, default));
#pragma warning restore CS8620
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                case BuiltInType.Variant:
                    return Variant.From(
                        ReadInlineMatrix<Variant, VariantElementReader>(typeInfo, default));
                case BuiltInType.DiagnosticInfo:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unsupported built in type for inline matrix content ({0}).",
                        typeInfo);
                default:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unexpected inline matrix built in type ({0}).",
                        typeInfo);
            }
        }

        /// <summary>
        /// Reads an inline matrix (OPC 10000-6 5.2.5 Table 28): the Int32
        /// dimensions array followed by the product of the dimensions values
        /// without a length prefix. A null dimensions array is a null matrix
        /// and a dimension &lt;= 0 an empty matrix without values. The
        /// dimensions are attacker controlled: fewer than 2 dimensions, an
        /// overflowing product, a product beyond
        /// <see cref="IServiceMessageContext.MaxArrayLength"/> or beyond the
        /// remaining bytes of the message are rejected before the values are
        /// allocated.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <typeparam name="TReader">Reads a single element.</typeparam>
        /// <param name="description">The field type, for diagnostics.</param>
        /// <param name="reader">Reads a single element.</param>
        /// <exception cref="ServiceResultException"></exception>
        private MatrixOf<T> ReadInlineMatrix<T, TReader>(object description, TReader reader)
            where TReader : struct, IElementReader<T>
        {
            int[]? dimensions = ReadInt32Array(null).ToArray();
            if (dimensions == null)
            {
                return default;
            }
            int count = GetInlineMatrixElementCount(dimensions, reader.MinElementSize, description);
            if (count == 0)
            {
                return new MatrixOf<T>(Array.Empty<T>(), dimensions);
            }
            return new MatrixOf<T>(ReadArrayElements<T, TReader>(count, reader), dimensions);
        }

        /// <summary>
        /// Reads an inline matrix of a fixed width primitive type, whose
        /// values follow the dimensions as one block.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <exception cref="ServiceResultException"></exception>
        private MatrixOf<T> ReadInlineMatrixFixed<T>(object description)
            where T : unmanaged
        {
            int[]? dimensions = ReadInt32Array(null).ToArray();
            if (dimensions == null)
            {
                return default;
            }
            int count = GetInlineMatrixElementCount(
                dimensions,
                Unsafe.SizeOf<T>(),
                description);
            return new MatrixOf<T>(
                count == 0 ? Array.Empty<T>() : ReadFixedWidthArray<T>(count),
                dimensions);
        }

        /// <summary>
        /// Validates the dimensions of an inline matrix read from the wire and
        /// returns the number of values that follow them. A dimension
        /// &lt;= 0 means no values are encoded (OPC 10000-6 5.2.5 Table 28),
        /// it is normalized to 0 in place.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private int GetInlineMatrixElementCount(
            int[] dimensions,
            int minElementSize,
            object description)
        {
            MatrixOf.ThrowIfRankNotSupported(dimensions.Length);
            if (dimensions.Length < 2)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Inline matrix has {0} dimension(s), at least 2 are required ({1}).",
                    dimensions.Length,
                    description);
            }

            MatrixOf.NormalizeInlineMatrixDimensions(dimensions);

            // The dimensions are bounded also when the matrix is empty: the
            // product of the non zero dimensions (which bounds each single
            // dimension) must neither overflow nor exceed MaxArrayLength, or
            // a consumer materializing the shape (Array.CreateInstance) of
            // e.g. [100000,100000,0] runs out of memory.
            if (!MatrixOf.TryGetInlineMatrixElementCount(
                dimensions,
                out int count,
                out int shapeLength))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Inline matrix dimensions [{0}] exceed the maximum number of elements ({1}).",
                    string.Join(",", dimensions),
                    description);
            }

            if (Context.MaxArrayLength > 0 && Context.MaxArrayLength < shapeLength)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxArrayLength exceeded in inline matrix: {0} < {1} ({2})",
                    Context.MaxArrayLength,
                    shapeLength,
                    description);
            }

            // A populated matrix read for a structure field must have the
            // rank the field declares (like the XML and JSON decoders).
            if (description is TypeInfo typeInfo &&
                !MatrixOf.HasInlineMatrixRank(dimensions, count, typeInfo))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Inline matrix dimensions [{0}] do not have the rank of the field ({1}).",
                    string.Join(",", dimensions),
                    typeInfo);
            }

            if (count == 0)
            {
                return 0;
            }

            // Each element takes at least minElementSize bytes: reject a
            // matrix the remaining message cannot hold before allocating it.
            long remaining = GetRemainingLength();
            if (minElementSize > 0 && remaining >= 0 && (long)count * minElementSize > remaining)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Inline matrix dimensions [{0}] need at least {1} bytes, only {2} remain ({3}).",
                    string.Join(",", dimensions),
                    (long)count * minElementSize,
                    remaining,
                    description);
            }
            return count;
        }

        /// <summary>
        /// The number of bytes left to decode, or -1 if unknown.
        /// </summary>
        private long GetRemainingLength()
        {
            if (m_hasBuffer)
            {
                SynchronizeBufferPosition();
                return Math.Max(0, m_inputLength - m_segmentStart - m_bufferPosition);
            }
            Stream stream = m_reader.BaseStream;
            return stream.CanSeek ? Math.Max(0, stream.Length - stream.Position) : -1;
        }

        /// <summary>
        /// Reads a DiagnosticInfo from the stream.
        /// Limits the InnerDiagnosticInfo nesting level.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private DiagnosticInfo? ReadDiagnosticInfo(int depth)
        {
            if (depth > DiagnosticInfo.MaxInnerDepth)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "Maximum nesting level of InnerDiagnosticInfo was exceeded");
            }

            CheckAndIncrementNestingLevel();

            try
            {
                // read the encoding byte.
                byte encodingByte = SafeReadByte();

                // check if the diagnostic info is null.
                if (encodingByte == 0)
                {
                    return null;
                }

                var value = new DiagnosticInfo();

                // read the fields of the diagnostic info structure.
                if ((encodingByte & (byte)DiagnosticInfoEncodingBits.SymbolicId) != 0)
                {
                    value.SymbolicId = ReadDiagnosticInfoIndex(nameof(DiagnosticInfo.SymbolicId));
                }

                if ((encodingByte & (byte)DiagnosticInfoEncodingBits.NamespaceUri) != 0)
                {
                    value.NamespaceUri = ReadDiagnosticInfoIndex(nameof(DiagnosticInfo.NamespaceUri));
                }

                if ((encodingByte & (byte)DiagnosticInfoEncodingBits.Locale) != 0)
                {
                    value.Locale = ReadDiagnosticInfoIndex(nameof(DiagnosticInfo.Locale));
                }

                if ((encodingByte & (byte)DiagnosticInfoEncodingBits.LocalizedText) != 0)
                {
                    value.LocalizedText = ReadDiagnosticInfoIndex(nameof(DiagnosticInfo.LocalizedText));
                }

                if ((encodingByte & (byte)DiagnosticInfoEncodingBits.AdditionalInfo) != 0)
                {
                    value.AdditionalInfo = ReadString(null);
                }

                if ((encodingByte & (byte)DiagnosticInfoEncodingBits.InnerStatusCode) != 0)
                {
                    value.InnerStatusCode = ReadStatusCode(null);
                }

                if ((encodingByte & (byte)DiagnosticInfoEncodingBits.InnerDiagnosticInfo) != 0)
                {
                    value.InnerDiagnosticInfo = ReadDiagnosticInfo(depth + 1) ??
                        new DiagnosticInfo();
                }

                return value;
            }
            finally
            {
                m_nestingLevel--;
            }
        }

        private int ReadDiagnosticInfoIndex(string fieldName)
        {
            int value = SafeReadInt32();
            if (value < -1)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "The DiagnosticInfo {0} index is invalid: {1}.",
                    fieldName,
                    value);
            }

            return value;
        }

        /// <summary>
        /// Reads the length of an array. The length is attacker controlled:
        /// besides <see cref="IServiceMessageContext.MaxArrayLength"/> a length
        /// whose elements (of at least <paramref name="minElementSize"/> bytes
        /// each) the remaining message cannot hold is rejected before anything
        /// is allocated for them.
        /// </summary>
        /// <param name="minElementSize">The minimum number of bytes a single
        /// element takes on the wire, 0 when an element can be empty.</param>
        /// <param name="callerMemberName">The caller, for diagnostics.</param>
        /// <exception cref="ServiceResultException"></exception>
        private int ReadArrayLength(
            int minElementSize,
            [CallerMemberName] string callerMemberName = "")
        {
            int length = SafeReadInt32();

            if (length < 0)
            {
                return -1;
            }

            if (Context.MaxArrayLength > 0 && Context.MaxArrayLength < length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxArrayLength exceeded in {0}: {1} < {2}",
                    callerMemberName,
                    Context.MaxArrayLength,
                    length);
            }

            long remaining = GetRemainingLength();
            if (minElementSize > 0 && remaining >= 0 && (long)length * minElementSize > remaining)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Array length {0} in {1} needs at least {2} bytes, only {3} remain.",
                    length,
                    callerMemberName,
                    (long)length * minElementSize,
                    remaining);
            }

            return length;
        }

        /// <summary>
        /// Reads an array whose elements are read one by one.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <typeparam name="TReader">Reads a single element.</typeparam>
        /// <param name="reader">Reads a single element.</param>
        /// <param name="callerMemberName">The caller, for diagnostics.</param>
        /// <exception cref="ServiceResultException"></exception>
        private ArrayOf<T> ReadArray<T, TReader>(
            TReader reader,
            [CallerMemberName] string callerMemberName = "")
            where TReader : struct, IElementReader<T>
        {
            int length = ReadArrayLength(reader.MinElementSize, callerMemberName);

            if (length == -1)
            {
                return default;
            }

            return ReadArrayElements<T, TReader>(length, reader);
        }

        /// <summary>
        /// Reads <paramref name="length"/> elements into an array. The
        /// remaining bytes check of the length does not bound what a nested
        /// element allocates: every level of a Variant, DataValue or
        /// ExtensionObject array nested in the first element of its parent is
        /// checked against the same remaining bytes.
        /// The array is allocated at its full length only while all arrays
        /// allocated this way and still being read, this one included, take
        /// at most <see cref="kMaxPreallocatedBytesPerRemainingByte"/> bytes
        /// per remaining message byte, so a chain of nested length prefixes
        /// shares one budget instead of multiplying it. Otherwise the array
        /// starts at <see cref="kMaxPreallocatedArrayBytes"/> and grows as
        /// the elements are read, which keeps the memory held by such a chain
        /// proportional to the elements actually decoded.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <typeparam name="TReader">Reads a single element.</typeparam>
        /// <param name="length">The validated number of elements.</param>
        /// <param name="reader">Reads a single element.</param>
        private T[] ReadArrayElements<T, TReader>(int length, TReader reader)
            where TReader : struct, IElementReader<T>
        {
            // an empty array is immutable: all share one instance.
            if (length == 0)
            {
                return [];
            }

            int capacity = GetInitialArrayCapacity<T>(length);
            if (capacity < length)
            {
                long bytes = (long)length * Unsafe.SizeOf<T>();
                long remaining = GetRemainingLength();
                if (remaining >= 0 &&
                    m_preallocatedBytes + bytes <= kMaxPreallocatedBytesPerRemainingByte * remaining)
                {
                    return ReadPreallocatedArrayElements<T, TReader>(length, bytes, reader);
                }
            }

            var values = new T[capacity];
            for (int ii = 0; ii < length; ii++)
            {
                if (ii == values.Length)
                {
                    Array.Resize(ref values, (int)Math.Min(length, 2L * values.Length));
                }
                values[ii] = reader.Read(this);
            }
            return values;
        }

        /// <summary>
        /// Reads <paramref name="length"/> elements into an array allocated
        /// at its full length of <paramref name="bytes"/> bytes, which count
        /// against the preallocation budget of nested arrays until the last
        /// element is read.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <typeparam name="TReader">Reads a single element.</typeparam>
        private T[] ReadPreallocatedArrayElements<T, TReader>(
            int length,
            long bytes,
            TReader reader)
            where TReader : struct, IElementReader<T>
        {
            var values = new T[length];
            long preallocatedBytes = m_preallocatedBytes;
            m_preallocatedBytes = preallocatedBytes + bytes;
            try
            {
                for (int ii = 0; ii < values.Length; ii++)
                {
                    values[ii] = reader.Read(this);
                }
            }
            finally
            {
                m_preallocatedBytes = preallocatedBytes;
            }
            return values;
        }

        /// <summary>
        /// The number of elements to allocate up front for an array of
        /// <paramref name="length"/> elements that is grown while reading.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        private static int GetInitialArrayCapacity<T>(int length)
        {
            int maxElements = Math.Max(1, kMaxPreallocatedArrayBytes / Unsafe.SizeOf<T>());
            return Math.Min(length, maxElements);
        }

        /// <summary>
        /// Reads a length prefixed array of a fixed-width unmanaged numeric type.
        /// </summary>
        /// <typeparam name="T">The unmanaged element type.</typeparam>
        /// <param name="callerMemberName">The caller, for diagnostics.</param>
        /// <exception cref="ServiceResultException"></exception>
        private ArrayOf<T> ReadFixedWidthArray<T>(
            [CallerMemberName] string callerMemberName = "")
            where T : unmanaged
        {
            int length = ReadArrayLength(Unsafe.SizeOf<T>(), callerMemberName);

            if (length == -1)
            {
                return default;
            }

            return ReadFixedWidthArray<T>(length);
        }

        /// <summary>
        /// Reads a fixed-width unmanaged numeric array from raw little-endian bytes.
        /// </summary>
        /// <typeparam name="T">The unmanaged element type.</typeparam>
        /// <param name="length">The number of elements to read, checked
        /// against the remaining bytes by the caller.</param>
        private T[] ReadFixedWidthArray<T>(int length) where T : unmanaged
        {
            if (length == 0)
            {
                return [];
            }

            // The caller verified the length against the remaining bytes. If
            // they are unknown the array grows with the bytes actually read.
            int capacity = GetRemainingLength() >= 0
                ? length
                : GetInitialArrayCapacity<T>(length);
            var values = new T[capacity];
            int read = 0;
            while (true)
            {
                ReadRawBytes(MemoryMarshal.AsBytes(values.AsSpan(read)));
                read = values.Length;
                if (read == length)
                {
                    break;
                }
                Array.Resize(ref values, (int)Math.Min(length, 2L * read));
            }

            if (!BitConverter.IsLittleEndian)
            {
                ReverseFixedWidthElements<T>(values);
            }

            return values;
        }

        private static void ReverseFixedWidthElements<T>(Span<T> values) where T : unmanaged
        {
            int size = Unsafe.SizeOf<T>();
            Span<byte> bytes = MemoryMarshal.AsBytes(values);
            for (int offset = 0; offset < bytes.Length; offset += size)
            {
                bytes.Slice(offset, size).Reverse();
            }
        }

        /// <summary>
        /// Reads the body of a node id.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void ReadNodeIdBody(byte encodingByte, out NodeId value)
        {
            ushort namespaceIndex;
            switch ((NodeIdEncodingBits)(encodingByte & 0x3F))
            {
                case NodeIdEncodingBits.TwoByte:
                    value = new NodeId(SafeReadByte());
                    break;
                case NodeIdEncodingBits.FourByte:
                    namespaceIndex = SafeReadByte();
                    value = new NodeId(SafeReadUInt16(), namespaceIndex);
                    break;
                case NodeIdEncodingBits.Numeric:
                    namespaceIndex = SafeReadUInt16();
                    value = new NodeId(SafeReadUInt32(), namespaceIndex);
                    break;
                case NodeIdEncodingBits.String:
                    namespaceIndex = SafeReadUInt16();
                    value = new NodeId(ReadString(null) ?? string.Empty, namespaceIndex);
                    break;
                case NodeIdEncodingBits.Guid:
                    namespaceIndex = SafeReadUInt16();
                    value = new NodeId((Guid)ReadGuid(null), namespaceIndex);
                    break;
                case NodeIdEncodingBits.ByteString:
                    namespaceIndex = SafeReadUInt16();
                    value = m_tokenCache != null && IsAuthenticationTokenBody()
                        ? ReadAuthenticationTokenBody(m_tokenCache, namespaceIndex)
                        : new NodeId(ReadByteString(null), namespaceIndex);
                    break;
                default:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Invalid encoding byte (0x{0:X2}) for NodeId.",
                        encodingByte);
            }
        }

        /// <summary>
        /// Whether the opaque node id being read is the authentication token of the
        /// request: it is the one that starts where the request starts.
        /// </summary>
        private bool IsAuthenticationTokenBody()
        {
            // the position is zero until the type id was read, which can be opaque too.
            // the encoding byte and the namespace index were read.
            return m_tokenPosition > 0 &&
                Position == m_tokenPosition + sizeof(byte) + sizeof(ushort);
        }

        /// <summary>
        /// Reads the identifier of an opaque authentication token, with the limits of
        /// any other ByteString, and reuses the last token of the channel if the bytes
        /// are the same.
        /// </summary>
        /// <remarks>
        /// A token that spans buffers is not looked up: comparing it would need a copy in
        /// the pooled straddle buffer, which is returned without being cleared.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        private NodeId ReadAuthenticationTokenBody(AuthenticationTokenCache cache, ushort namespaceIndex)
        {
            int length = ReadByteStringLength(Context.MaxByteStringLength);
            if (length is <= 0 or > AuthenticationTokenCache.MaxTokenLength ||
                length > GetSegmentAvailable())
            {
                return new NodeId(length < 0 ? default : ReadByteStringBytes(length), namespaceIndex);
            }
            return cache.GetOrAdd(SafeReadSpan(length, nameof(ReadByteStringBytes)), namespaceIndex);
        }

        /// <summary>
        /// Try to read contiguous buffer bytes for optimized bulk decoders.
        /// </summary>
        /// <param name="length">The number of bytes to read.</param>
        /// <param name="bytes">The buffer span, if this decoder is buffer backed.</param>
        /// <param name="functionName">The name of the calling function.</param>
        /// <returns>True if the bytes were read from the buffer; otherwise false for stream-backed decoders.</returns>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadBufferBytes(
            int length,
            out ReadOnlySpan<byte> bytes,
            [CallerMemberName] string? functionName = null)
        {
            if (!m_hasBuffer)
            {
                bytes = default;
                return false;
            }

            bytes = SafeReadSpan(length, functionName);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ReadRawBytes(Span<byte> destination, [CallerMemberName] string? functionName = null)
        {
            if (destination.Length == 0)
            {
                return;
            }

            if (m_hasBuffer)
            {
                ReadBufferBytes(destination, functionName);
                return;
            }

            int offset = 0;
            while (offset < destination.Length)
            {
                int length;
#if NET6_0_OR_GREATER
                length = m_reader.Read(destination[offset..]);
#else
                length = ReadFromReader(destination[offset..]);
#endif

                if (length == 0)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Reading {0} bytes of {1} reached end of stream after {2} bytes.",
                        destination.Length,
                        functionName ?? string.Empty,
                        offset);
                }

                offset += length;
            }
        }

        /// <summary>
        /// Read bytes from stream and validate the length of the returned buffer.
        /// Throws decoding error if less than the expected number of bytes were read.
        /// </summary>
        /// <param name="length">The number of bytes to read.</param>
        /// <param name="functionName">The name of the calling function.</param>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte[] SafeReadBytes(int length, [CallerMemberName] string? functionName = null)
        {
            if (length == 0)
            {
                return [];
            }

            if (m_hasBuffer)
            {
                SynchronizeBufferPosition();
                if (length <= GetSegmentAvailable())
                {
                    return SafeReadSpan(length, functionName).ToArray();
                }

                // the bytes span buffers: copy them into the result directly,
                // which checks the length before it is allocated.
                CheckBufferRemaining(length, functionName);
                byte[] bytes = new byte[length];
                CopyAcrossSegments(bytes, functionName);
                return bytes;
            }

            return SafeReadStreamBytes(length, functionName);
        }

        /// <summary>
        /// Reads bytes from the stream, see <see cref="SafeReadBytes(int, string?)"/>.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        private byte[] SafeReadStreamBytes(int length, string? functionName)
        {
            // BinaryReader.ReadBytes allocates the requested length before it
            // reads: never hand it a length the stream cannot satisfy.
            CheckRemainingBytes(length, functionName);
            if (GetRemainingLength() >= 0)
            {
                byte[] bytes = m_reader.ReadBytes(length);
                if (bytes.Length != length)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Reading {0} bytes of {1} reached end of stream after {2} bytes.",
                        length,
                        functionName ?? string.Empty,
                        bytes.Length);
                }
                return bytes;
            }

            // The remaining bytes are unknown: grow with the bytes read.
            byte[] buffer = new byte[GetInitialArrayCapacity<byte>(length)];
            int read = 0;
            while (true)
            {
                ReadRawBytes(buffer.AsSpan(read), functionName);
                read = buffer.Length;
                if (read == length)
                {
                    return buffer;
                }
                Array.Resize(ref buffer, (int)Math.Min(length, 2L * read));
            }
        }

        /// <summary>
        /// Rejects a length prefixed value of <paramref name="length"/> bytes
        /// that the rest of the message cannot hold, before the caller
        /// allocates anything for it.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        private void CheckRemainingBytes(int length, string? functionName)
        {
            long remaining = GetRemainingLength();
            if (remaining >= 0 && length > remaining)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Reading {0} bytes of {1} reached end of stream after {2} bytes.",
                    length,
                    functionName ?? string.Empty,
                    remaining);
            }
        }

        /// <summary>
        /// Read bytes into a caller-provided span.
        /// </summary>
        /// <param name="bytes">The destination span.</param>
        /// <param name="functionName">The name of the calling function.</param>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SafeReadBytes(
            Span<byte> bytes,
            [CallerMemberName] string? functionName = null)
        {
            if (bytes.Length == 0)
            {
                return;
            }

            if (m_hasBuffer)
            {
                _ = SafeReadBufferBytes(bytes, functionName);
                return;
            }

            ReadRawBytes(bytes, functionName);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int SafeReadBufferBytes(Span<byte> bytes, string? functionName)
        {
            ReadBufferBytes(bytes, functionName);
            return bytes.Length;
        }

        /// <summary>
        /// Copies the next bytes of a buffer decoder into
        /// <paramref name="destination"/>, across buffers if needed.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ReadBufferBytes(Span<byte> destination, string? functionName)
        {
            SynchronizeBufferPosition();

            int length = destination.Length;
            if (length <= GetSegmentAvailable())
            {
                m_buffer.Span.Slice(m_bufferPosition, length).CopyTo(destination);
                m_bufferPosition += length;
                SynchronizeBaseStreamPosition();
                return;
            }

            CheckBufferRemaining(length, functionName);
            CopyAcrossSegments(destination, functionName);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ReadOnlySpan<byte> SafeReadSpan(int length, string? functionName)
        {
            AssertUsedByMessageThread();
            SynchronizeBufferPosition();

            if (length > GetSegmentAvailable())
            {
                CheckBufferRemaining(length, functionName);
                return ReadStraddledSpan(length, functionName);
            }

            ReadOnlySpan<byte> bytes = m_buffer.Span.Slice(m_bufferPosition, length);
            m_bufferPosition += length;
            SynchronizeBaseStreamPosition();
            return bytes;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ReadOnlySpan<byte> SafeReadPrimitiveSpan(
            int length,
            string dataTypeName,
            string? functionName)
        {
            AssertUsedByMessageThread();
            SynchronizeBufferPosition();

            if (length > GetSegmentAvailable())
            {
                if (m_segments == null || length > GetRemainingLength())
                {
                    throw CreateDecodingError(dataTypeName, functionName);
                }
                return ReadStraddledSpan(length, functionName);
            }

            ReadOnlySpan<byte> bytes = m_buffer.Span.Slice(m_bufferPosition, length);
            m_bufferPosition += length;
            SynchronizeBaseStreamPosition();
            return bytes;
        }

        /// <summary>
        /// The bytes left in the buffer the decoder is reading.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int GetSegmentAvailable()
        {
            return m_bufferPosition <= m_buffer.Length
                ? m_buffer.Length - m_bufferPosition
                : 0;
        }

        /// <summary>
        /// Rejects a read of <paramref name="length"/> bytes that the rest of
        /// the buffers cannot hold.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        private void CheckBufferRemaining(int length, string? functionName)
        {
            long remaining = GetRemainingLength();
            if (length > remaining)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Reading {0} bytes of {1} reached end of stream after {2} bytes.",
                    length,
                    functionName ?? string.Empty,
                    remaining);
            }
        }

        /// <summary>
        /// Reads <paramref name="length"/> contiguous bytes that do not fit in
        /// what is left of the current buffer, which the caller checked the rest
        /// of the buffers hold. A value that starts in the next buffer is read
        /// from there; one that spans two buffers is copied into the straddle
        /// buffer, which holds it until the next read that straddles.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private ReadOnlySpan<byte> ReadStraddledSpan(int length, string? functionName)
        {
            while (m_bufferPosition >= m_buffer.Length)
            {
                MoveToNextSegment();
            }

            if (length <= m_buffer.Length - m_bufferPosition)
            {
                ReadOnlySpan<byte> bytes = m_buffer.Span.Slice(m_bufferPosition, length);
                m_bufferPosition += length;
                return bytes;
            }

            byte[]? straddle = m_straddleBuffer;
            if (straddle == null || straddle.Length < length)
            {
                ReturnStraddleBuffer();
                m_straddleBuffer = straddle =
                    ArrayPool<byte>.Shared.Rent(Math.Max(length, kMinStraddleBufferSize));
            }
            Span<byte> span = straddle.AsSpan(0, length);
            CopyAcrossSegments(span, functionName);
            return span;
        }

        /// <summary>
        /// Copies the next bytes into <paramref name="destination"/> buffer by
        /// buffer, after the caller checked that the buffers hold them.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void CopyAcrossSegments(Span<byte> destination, string? functionName)
        {
            int copied = 0;
            while (copied < destination.Length)
            {
                int available = m_buffer.Length - m_bufferPosition;
                if (available <= 0)
                {
                    if (m_segments == null || m_segmentIndex + 1 >= m_segmentCount)
                    {
                        // the caller checked the length: this is a defect.
                        throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "Reading {0} bytes of {1} reached end of stream after {2} bytes.",
                            destination.Length,
                            functionName ?? string.Empty,
                            copied);
                    }
                    MoveToNextSegment();
                    continue;
                }
                int count = Math.Min(available, destination.Length - copied);
                m_buffer.Span.Slice(m_bufferPosition, count).CopyTo(destination[copied..]);
                m_bufferPosition += count;
                copied += count;
            }
            SynchronizeBaseStreamPosition();
        }

        /// <summary>
        /// Continues reading at the start of the next buffer.
        /// </summary>
        private void MoveToNextSegment()
        {
            m_segmentStart += m_buffer.Length;
            m_buffer = m_segments![++m_segmentIndex];
            m_bufferPosition = 0;
        }

        /// <summary>
        /// Moves to the buffer that holds <paramref name="position"/>.
        /// </summary>
        private void SeekSegment(int position)
        {
            ReadOnlyMemory<byte>[] segments = m_segments!;
            if (position < m_segmentStart)
            {
                m_segmentIndex = 0;
                m_segmentStart = 0;
                m_buffer = segments[0];
            }
            while (position - m_segmentStart > m_buffer.Length &&
                m_segmentIndex + 1 < m_segmentCount)
            {
                MoveToNextSegment();
            }
            m_bufferPosition = position - m_segmentStart;
        }

        private void ReturnStraddleBuffer()
        {
            if (m_straddleBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(m_straddleBuffer);
                m_straddleBuffer = null;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SynchronizeBufferPosition()
        {
            if (!m_baseStreamExposed)
            {
                return;
            }

            long position = m_reader.BaseStream.Position;
            if (position == m_synchronizedStreamPosition)
            {
                return;
            }

            if (position > int.MaxValue)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "Stream Position exceeds int.MaxValue or int.MinValue.");
            }

            m_bufferPosition = (int)position;
            m_synchronizedStreamPosition = position;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SynchronizeBaseStreamPosition()
        {
            if (!m_baseStreamExposed)
            {
                return;
            }

            m_reader.BaseStream.Position = m_bufferPosition;
            m_synchronizedStreamPosition = m_bufferPosition;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetPosition(int position)
        {
            if (m_hasBuffer)
            {
                if (m_segments != null)
                {
                    SeekSegment(position);
                    return;
                }
                m_bufferPosition = position;
                if (m_baseStreamExposed)
                {
                    m_reader.BaseStream.Position = position;
                    m_synchronizedStreamPosition = position;
                }
                return;
            }

            m_reader.BaseStream.Position = position;
        }

#if NET6_0_OR_GREATER
        /// <summary>
        /// Read char bytes from the stream and validate the length of the returned buffer.
        /// Throws decoding error if less than the expected number of bytes were read.
        /// </summary>
        /// <param name="bytes">A Span with the number of Utf8 characters to read.</param>
        /// <param name="functionName">The name of the calling function.</param>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int SafeReadCharBytes(
            Span<byte> bytes,
            [CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return SafeReadBufferBytes(bytes, functionName);
            }

            ReadRawBytes(bytes, functionName);
            return bytes.Length;
        }
#endif

        /// <summary>
        /// Safe version of <see cref="ReadBoolean"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool SafeReadBoolean([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return SafeReadPrimitiveSpan(1, nameof(ReadBoolean), functionName)[0] != 0;
            }

            try
            {
                return m_reader.ReadBoolean();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadBoolean), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadSByte"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private sbyte SafeReadSByte([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return unchecked((sbyte)SafeReadPrimitiveSpan(1, nameof(ReadSByte), functionName)[0]);
            }

            try
            {
                return m_reader.ReadSByte();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadSByte), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadByte"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte SafeReadByte([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return SafeReadPrimitiveSpan(1, nameof(ReadByte), functionName)[0];
            }

            try
            {
                return m_reader.ReadByte();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadByte), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadInt16"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private short SafeReadInt16([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return BinaryPrimitives.ReadInt16LittleEndian(
                    SafeReadPrimitiveSpan(sizeof(short), nameof(ReadInt16), functionName));
            }

            try
            {
                return m_reader.ReadInt16();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadInt16), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadUInt16"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort SafeReadUInt16([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return BinaryPrimitives.ReadUInt16LittleEndian(
                    SafeReadPrimitiveSpan(sizeof(ushort), nameof(ReadUInt16), functionName));
            }

            try
            {
                return m_reader.ReadUInt16();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadUInt16), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadInt32"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int SafeReadInt32([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return BinaryPrimitives.ReadInt32LittleEndian(
                    SafeReadPrimitiveSpan(sizeof(int), nameof(ReadInt32), functionName));
            }

            try
            {
                return m_reader.ReadInt32();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadInt32), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadUInt32"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint SafeReadUInt32([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return BinaryPrimitives.ReadUInt32LittleEndian(
                    SafeReadPrimitiveSpan(sizeof(uint), nameof(ReadUInt32), functionName));
            }

            try
            {
                return m_reader.ReadUInt32();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadUInt32), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadInt64"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long SafeReadInt64([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return BinaryPrimitives.ReadInt64LittleEndian(
                    SafeReadPrimitiveSpan(sizeof(long), nameof(ReadInt64), functionName));
            }

            try
            {
                return m_reader.ReadInt64();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadInt64), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadUInt64"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong SafeReadUInt64([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                return BinaryPrimitives.ReadUInt64LittleEndian(
                    SafeReadPrimitiveSpan(sizeof(ulong), nameof(ReadUInt64), functionName));
            }

            try
            {
                return m_reader.ReadUInt64();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadUInt64), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadInt64"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float SafeReadFloat([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                int bits = BinaryPrimitives.ReadInt32LittleEndian(
                    SafeReadPrimitiveSpan(sizeof(float), nameof(ReadFloat), functionName));
                return Unsafe.As<int, float>(ref bits);
            }

            try
            {
                return m_reader.ReadSingle();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadFloat), functionName);
            }
        }

        /// <summary>
        /// Safe version of <see cref="ReadUInt64"></see> which returns a ServiceResultException on error.
        /// </summary>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private double SafeReadDouble([CallerMemberName] string? functionName = null)
        {
            if (m_hasBuffer)
            {
                long bits = BinaryPrimitives.ReadInt64LittleEndian(
                    SafeReadPrimitiveSpan(sizeof(double), nameof(ReadDouble), functionName));
                return Unsafe.As<long, double>(ref bits);
            }

            try
            {
                return m_reader.ReadDouble();
            }
            catch (EndOfStreamException)
            {
                throw CreateDecodingError(nameof(ReadDouble), functionName);
            }
        }

        /// <summary>
        /// Throws a BadDecodingError for the specific dataType and function.
        /// </summary>
        /// <param name="dataTypeName">The datatype which reached the end of the stream.</param>
        /// <param name="functionName">The property which tried to read the datatype.</param>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadDecodingError"/></exception>
        private static ServiceResultException CreateDecodingError(
            string dataTypeName,
            string? functionName)
        {
            return ServiceResultException.Create(
                StatusCodes.BadDecodingError,
                "Reading {0} in {1} reached end of stream.",
                dataTypeName,
                functionName ?? string.Empty);
        }

        /// <summary>
        /// Counts one decoded encodeable against the limit of the message: the
        /// larger of <see cref="IServiceMessageContext.MaxMessageSize"/> and the
        /// input length, plus <see cref="kEncodeableAllowance"/>. A structure can
        /// encode to zero bytes, so neither the remaining input nor the nesting
        /// level bounds how many of them one message decodes. The decoders of
        /// the bodies of one message share their count, see
        /// <see cref="DecoderRecoveries"/>.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CountEncodeable()
        {
            if (--m_encodeablesLeft < 0)
            {
                CountEncodeableSlow();
            }
        }

        /// <summary>
        /// Continues the count beyond the allowance, or beyond the units a decoder
        /// that shares its count reserved: reserves <see cref="kEncodeableReservation"/>
        /// further units from the shared count. Dispose returns the units a decoder
        /// reserved but did not use.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CountEncodeableSlow()
        {
            if (m_recoveries == null)
            {
                // the allowance is used up: the shared count continues it, and
                // knows the limit of the message as its input grows.
                ShareEncodeableCount();
                return;
            }
            DecoderRecoveries shared = m_recoveries!;
            int limit = GetEncodeableLimit();
            if (shared.TryCountEncodeables(kEncodeableReservation, limit))
            {
                m_encodeablesLeft += kEncodeableReservation;
                return;
            }
            if (shared.TryCountEncodeables(1, limit))
            {
                m_encodeablesLeft++;
                return;
            }

            // a later count fails again.
            m_encodeablesLeft++;
            ThrowEncodeableLimitExceeded(limit);
        }

        /// <summary>
        /// Moves the count of this decoder to the shared count before a decoder
        /// of a body of this message counts there too, and raises the shared
        /// limit to the limit of this decoder, which grows with the input read
        /// from a stream. Later counts of this decoder reserve units from the
        /// shared count.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private DecoderRecoveries ShareEncodeableCount()
        {
            int limit = GetEncodeableLimit();
            DecoderRecoveries? shared = m_recoveries;
            if (shared == null)
            {
                // the allowance is a constant, so what is left of it tells the count.
                shared = new DecoderRecoveries();
                shared.RaiseEncodeableLimit(limit);
                if (!shared.TryCountEncodeables(kEncodeableAllowance - m_encodeablesLeft, limit))
                {
                    ThrowEncodeableLimitExceeded(limit);
                }
                m_encodeablesLeft = 0;
                m_recoveries = shared;
            }
            else
            {
                shared.RaiseEncodeableLimit(limit);

                // the units this decoder reserved ahead go back, so that the
                // decoder it hands off to can count up to the limit.
                if (m_encodeablesLeft > 0)
                {
                    shared.ReleaseEncodeables(m_encodeablesLeft);
                    m_encodeablesLeft = 0;
                }
            }
            return shared;
        }

        /// <summary>
        /// Throws when a message decodes more encodeables than its limit.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static void ThrowEncodeableLimitExceeded(int limit)
        {
            throw ServiceResultException.Create(
                StatusCodes.BadEncodingLimitsExceeded,
                "The message decodes more than {0} encodeables.",
                limit);
        }

        /// <summary>
        /// The most encodeables this decoder may decode.
        /// </summary>
        private int GetEncodeableLimit()
        {
            return GetEncodeableLimit(Context, GetInputLength());
        }

        /// <summary>
        /// The most encodeables a message of <paramref name="inputLength"/> bytes
        /// may decode.
        /// </summary>
        internal static int GetEncodeableLimit(IServiceMessageContext context, long inputLength)
        {
            int maxMessageSize = context.MaxMessageSize;
            long limit = maxMessageSize > 0 ? maxMessageSize : DefaultEncodingLimits.MaxMessageSize;
            return (int)Math.Min(Math.Max(limit, inputLength) + kEncodeableAllowance, int.MaxValue);
        }

        private ExtensionObject ReadExtensionObject(string? fieldName, bool inVariant, bool typed = false)
        {
            // read type id.
            NodeId typeId = ReadNodeId(null);

            // convert to absolute node id.
            var extension = new ExtensionObject(
                NodeId.ToExpandedNodeId(typeId, Context.NamespaceUris));

            if (!typeId.IsNull && extension.TypeId.IsNull)
            {
                Logger.CannotDeserializeExtensionObject(typeId);
            }

            // read encoding.
            byte encoding = SafeReadByte();

            // nothing more to do for empty bodies.
            if (encoding == (byte)ExtensionObjectEncoding.None)
            {
                return extension;
            }

            if (encoding is
                not ((byte)ExtensionObjectEncoding.Binary) and
                not ((byte)ExtensionObjectEncoding.Xml))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Invalid encoding byte (0x{0:X2}) for ExtensionObject.",
                    encoding);
            }

            // A sessionless request must translate its indexes before the service sees the body.
            if (!m_undefinedIndexesAreUnknown && ExtensionObjectCaptureBase.TrySelectPolicy(
                this, extension.TypeId, fieldName, inVariant, typed, out IExtensionObjectCapturePolicy? policy))
            {
                CheckNestingLevel(m_nestingLevel);
                if (encoding == (byte)ExtensionObjectEncoding.Binary)
                {
                    ByteString bytes = m_captureSlotsLeft > 1 || !m_captureSpace.IsEmpty
                        ? ReadBatchBody()
                        : ReadByteString(Context.MaxByteStringLength);
                    if (bytes.IsNull)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadDecodingError,
                            "Cannot retain a binary ExtensionObject without a known length.");
                    }
                    return ExtensionObject.FromCapture(new ExtensionObjectCapture(
                        extension.TypeId, bytes, policy,
                        new(this, m_nestingLevel, m_namespaceMappings, m_serverMappings), ShareEncodeableCount()));
                }

                XmlElement xml = ReadXmlElement(null);
                if (xml.IsEmpty)
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError, "Missing XML body.");
                }
                return ExtensionObject.FromCapture(new XmlDecoder.ExtensionObjectCapture(
                    extension.TypeId, xml, policy,
                    new(this, m_nestingLevel, m_namespaceMappings, m_serverMappings), ShareEncodeableCount()));
            }

            // check for known type.
            if (!Context.Factory.TryGetEncodeableType(
                extension.TypeId,
                out IEncodeableType? activator))
            {
                Logger.ActivatorNotFound();
                // Continue without registered type by reading the binary blob for later.
            }

            // check for XML bodies.
            if (encoding == (byte)ExtensionObjectEncoding.Xml)
            {
                extension = new ExtensionObject(
                    extension.TypeId,
                    ReadXmlElement(null));

                // attempt to decode a known type.
                if (activator != null && !extension.IsNull)
                {
                    XmlElement element = extension.TryGetAsXml(out XmlElement xe) ? xe : default;
                    using var xmlDecoder = new XmlDecoder(element, Context);
                    xmlDecoder.InheritDecodingState(
                        m_namespaceMappings,
                        m_serverMappings,
                        m_nestingLevel,
                        ShareEncodeableCount(),
                        m_undefinedIndexesAreUnknown,
                        m_keepsMappingsWithBodies);
                    try
                    {
                        // A body that does not parse as an element is malformed input.
                        System.Xml.XmlElement xmlElement = element.AsXmlElement() ??
                            throw ServiceResultException.Create(
                                StatusCodes.BadDecodingError,
                                "The XML body of ExtensionObject {0} is not an XML element.",
                                extension.TypeId);
                        xmlDecoder.PushNamespace(xmlElement.NamespaceURI);
                        IEncodeable body = xmlDecoder.ReadEncodeable<IEncodeable>(
                            xmlElement.LocalName,
                            extension.TypeId);
                        xmlDecoder.PopNamespace();

                        // update body, preserve the wire encoding TypeId.
                        extension = new ExtensionObject(extension.TypeId, body);

                        xmlDecoder.Close();
                    }
                    catch (Exception e) when (
                        e is not ServiceResultException sre ||
                        sre.StatusCode != StatusCodes.BadEncodingLimitsExceeded)
                    {
                        // An encoding limit breach must not be downgraded into a
                        // successful decode that keeps the over limit raw body.
                        // Otherwise the policy of a binary body applies: a known
                        // type in ns=0 must decode, other types are kept raw only
                        // up to MaxDecoderRecoveries times and logged once, so a
                        // message cannot flood the log with its own content.
                        if (typeId.NamespaceIndex == 0 ||
                            !ShareEncodeableCount().TryReserve(Context.MaxDecoderRecoveries))
                        {
                            if (e is ServiceResultException)
                            {
                                throw;
                            }
                            throw ServiceResultException.Create(
                                StatusCodes.BadDecodingError,
                                e,
                                "Failed to decode encodeable type '{0}' encoded as Xml, NodeId='{1}'.",
                                activator.XmlName,
                                extension.TypeId);
                        }

                        if (m_recoveries!.TryLogFailure())
                        {
                            Logger.CouldNotDecodeKnownTypeXml(activator.XmlName, e.Message);
                        }
                    }
                }

                if (m_keepsMappingsWithBodies)
                {
                    return extension.WithIndexMappings(Context, m_namespaceMappings, m_serverMappings);
                }
                if (m_undefinedIndexesAreUnknown && extension.Encoding == ExtensionObjectEncoding.Xml)
                {
                    IndexMapping.CheckEncodedBody(
                        extension.TypeId, Context, m_namespaceMappings, m_serverMappings);
                }
                return extension;
            }

            // Get the length.
            // Allow a length of -1 to support legacy devices that don't fill the length correctly
            int length = SafeReadInt32();

            // A notification body is only needed when it is dispatched: keep the bytes
            // flat until then, so that messages waiting for dispatch cost the GC nothing.
            // A forward-only stream cannot tell that the length is available up front.
            if (activator != null &&
                length > 0 &&
                DeferredExtensionObjectBody.IsDeferred(Context, typeId) &&
                m_namespaceMappings == null &&
                m_serverMappings == null &&
                (m_hasBuffer || BaseStream.CanSeek))
            {
                return ReadDeferredExtensionObject(extension.TypeId, activator, length);
            }
            if (!m_hasBuffer && !BaseStream.CanSeek)
            {
                if (length < 0)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "An ExtensionObject on a forward-only stream must have a known body length.");
                }
                if (activator == null && Context.MaxByteStringLength > 0 && Context.MaxByteStringLength < length)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "MaxByteStringLength exceeded in ExtensionObject: {0} < {1}",
                        Context.MaxByteStringLength,
                        length);
                }
                if (activator != null && Context.MaxMessageSize > 0 && Context.MaxMessageSize < length)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "MaxMessageSize exceeded in ExtensionObject replay: {0} < {1}",
                        Context.MaxMessageSize,
                        length);
                }

                // Only this length-delimited body needs replay for recovery.
                // Keep the enclosing stream forward-only and grow the body
                // buffer with bytes actually read. Known structures retain
                // field limits; opaque and recovered bodies retain the ByteString limit.
                byte[] body = SafeReadStreamBytes(length, nameof(ReadExtensionObject));
                using var bodyDecoder = new BinaryDecoder(body, Context);
                bodyDecoder.InheritDecodingState(
                    m_namespaceMappings,
                    m_serverMappings,
                    m_nestingLevel,
                    body.Length,
                    ShareEncodeableCount(),
                    m_undefinedIndexesAreUnknown,
                    m_keepsMappingsWithBodies);
                return bodyDecoder.ReadBinaryExtensionObject(typeId, extension, activator, length);
            }

            return ReadBinaryExtensionObject(typeId, extension, activator, length);
        }

        /// <summary>
        /// The length of the input, or the number of bytes read so far when the
        /// input is a forward-only stream.
        /// </summary>
        private long GetInputLength()
        {
            if (m_hasBuffer)
            {
                return m_inputLength;
            }
            Stream? stream = m_reader?.BaseStream;
            if (stream == null)
            {
                return 0;
            }
            return stream.CanSeek ? stream.Length : stream.Position;
        }

        /// <summary>
        /// Test and increment the nesting level.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckAndIncrementNestingLevel()
        {
            CheckNestingLevel(m_nestingLevel);
            EncodingLimits.EnsureSufficientStack();
            m_nestingLevel++;
        }

        /// <summary>
        /// Test the nesting level.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckNestingLevel(uint nestingLevel)
        {
            if (nestingLevel > Context.MaxEncodingNestingLevels)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "Maximum nesting level of {0} was exceeded",
                    Context.MaxEncodingNestingLevels);
            }
        }

        /// <summary>
        /// Restores the parent node's depth when decoding its child finishes.
        /// </summary>
        internal readonly ref struct ChildNodeScope(BinaryDecoder decoder)
        {
            /// <summary>
            /// Leaves the child node even when decoding fails.
            /// </summary>
            public void Dispose()
            {
                decoder.m_nodeDepth--;
            }
        }

        /// <summary>
        /// Counts bytes consumed from readable non-seekable input without
        /// buffering or claiming seek support.
        /// </summary>
        private sealed class PositionTrackingStream(Stream source) : Stream
        {
            public override bool CanRead => source.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => m_position;
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = source.Read(buffer, offset, count);
                m_position += read;
                return read;
            }

            public override int ReadByte()
            {
                int value = source.ReadByte();
                if (value >= 0)
                {
                    m_position++;
                }
                return value;
            }

            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    source.Dispose();
                }
                base.Dispose(disposing);
            }

            private long m_position;
        }

        private BinaryReader m_reader;
        private ushort[]? m_namespaceMappings;
        private ushort[]? m_serverMappings;
        private bool m_undefinedIndexesAreUnknown;
        private bool m_keepsMappingsWithBodies;
        // The buffer being read, one of m_segments when the input is a sequence
        // of buffers, and the position in it. m_segmentStart is the position of
        // the buffer in the input.
        private ReadOnlyMemory<byte> m_buffer;
        private int m_bufferPosition;
        private ReadOnlyMemory<byte>[]? m_segments;
        private int m_segmentCount;
        // The segments table of a thread decoder, reused for every message.
        private ReadOnlyMemory<byte>[]? m_segmentTable;
        private int m_segmentIndex;
        private int m_segmentStart;
        private int m_inputLength;

        // Holds a value read as one span that spans two buffers, see ReadStraddledSpan.
        private byte[]? m_straddleBuffer;
        private const int kMinStraddleBufferSize = 64;
        private long m_synchronizedStreamPosition;
        private uint m_nestingLevel;
        private uint m_nodeDepth;

        // The end position of the ExtensionObject body being decoded, or -1
        // when none is. See TryReadRemainingBodyBytes.
        private int m_bodyEnd = -1;

        // Shared with the decoders of the bodies of the same response, and set
        // once this decoder counts its encodeables there.
        private DecoderRecoveries? m_recoveries;

        // The encodeables this decoder may decode before it checks again: what is
        // left of the allowance, which every message may decode, or of the units
        // reserved from the count in m_recoveries once that is set. See
        // CountEncodeable.
        private int m_encodeablesLeft = kEncodeableAllowance;

        /// <summary>
        /// The encodeables a message may decode beyond the larger of its maximum
        /// size and its input length, enough for an array of the default
        /// maximum length of empty structures.
        /// </summary>
        internal const int kEncodeableAllowance = 1 << 17;

        // The units a decoder that shares its count reserves at once.
        private const int kEncodeableReservation = 64;

        // The most bytes allocated up front for an array read element by
        // element, see ReadArrayElements. Below the large object heap limit.
        private const int kMaxPreallocatedArrayBytes = 16 * 1024;

        // The bytes of all arrays allocated at their full length and still
        // being read, and the most bytes they may take per remaining message
        // byte, see ReadArrayElements.
        private long m_preallocatedBytes;
        private int m_captureSlotsLeft;
        private int m_captureBlockLimit;
        private Memory<byte> m_captureSpace;
        private const int kMaxPreallocatedBytesPerRemainingByte = 8;
        private const int kMaxRetainedSegments = 256;

        // The reserved Variant built-in type ids, OPC 10000-6 5.2.2.16.
        private const int kFirstReservedVariantTypeId = 26;
        private const int kLastReservedVariantTypeId = 31;

        // The largest valid DataValue picoseconds value, OPC 10000-6 5.2.2.17.
        private const ushort kMaxPicoseconds = 9999;
        private readonly bool m_hasBuffer;
        private bool m_baseStreamExposed;
        private ILogger Logger => m_logger ??= Context.Telemetry.CreateLogger<BinaryDecoder>();
        private ILogger? m_logger;

        /// <summary>
        /// Retains a UA Binary body, including one embedded in a JSON or XML envelope.
        /// </summary>
        internal sealed class ExtensionObjectCapture : ExtensionObjectCaptureBase
        {
            /// <summary>
            /// Takes ownership of the bytes and shares the message's binary work budget.
            /// </summary>
            internal ExtensionObjectCapture(
                ExpandedNodeId typeId, ByteString bytes, IExtensionObjectCapturePolicy policy,
                ExtensionObjectCaptureState state = default, DecoderRecoveries? recoveries = null)
                : base(new ExtensionObject(typeId, bytes), bytes.Length, policy, state)
            {
                m_recoveries = recoveries;
            }

            /// <inheritdoc/>
            protected override IEncodeable? DecodeBody(IServiceMessageContext context, IEncodeableType activator)
            {
                return Raw.TryGetAsBinary(out ByteString binary) && !binary.IsNull
                    ? DecodeBinary(binary, context, activator, this)
                    : null;
            }

            /// <summary>
            /// Reads one complete binary body. Legacy probes use their supplied activator
            /// without inheriting a message budget. A body with the indexes of other tables
            /// supplies its <paramref name="mapped"/> state instead of a capture.
            /// </summary>
            internal static IEncodeable? DecodeBinary(
                ByteString binary, IServiceMessageContext context, IEncodeableType activator,
                ExtensionObjectCapture? capture = null, MappedExtensionObjectBody? mapped = null)
            {
                ReadOnlyMemory<byte> memory = binary;
                if (!MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment))
                {
                    segment = new ArraySegment<byte>(memory.ToArray());
                }
                if (capture == null)
                {
                    using var probe = new BinaryDecoder(segment, context);
                    // The end of the body is passed on, because a Decimal has no length of its own.
                    probe.InheritDecodingState(
                        mapped?.NamespaceMappings,
                        mapped?.ServerMappings,
                        nestingLevel: 0,
                        bodyEnd: binary.Length,
                        undefinedIndexesAreUnknown: mapped != null,
                        keepsMappingsWithBodies: mapped != null);
                    IEncodeable probed = activator.CreateInstance();
                    probed.Decode(probe);
                    return probe.Position == binary.Length ? probed : null;
                }

                BinaryDecoder decoder = RentThreadDecoder(segment, context);
                IEncodeable value;
                try
                {
                    decoder.InheritDecodingState(
                        capture.NamespaceMappings, capture.ServerMappings, capture.NestingLevel,
                        binary.Length, capture.m_recoveries?.ForDecode(capture.IsReplay));
                    value = decoder.ReadRegisteredEncodeable<IEncodeable>(capture.Raw.TypeId, activator);
                    // Part 6 5.2.2.15: the entire body must belong to this value.
                    if (decoder.Position != binary.Length)
                    {
                        DropThreadDecoder(decoder);
                        return null;
                    }
                }
                catch
                {
                    DropThreadDecoder(decoder);
                    throw;
                }
                ReturnThreadDecoder(decoder);
                return value;
            }

            private readonly DecoderRecoveries? m_recoveries;
        }
    }
}
