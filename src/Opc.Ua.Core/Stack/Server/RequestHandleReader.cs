// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text.Json;

namespace Opc.Ua
{
    /// <summary>
    /// Reads the RequestHandle of a request message that could not be decoded,
    /// so the ServiceFault returned for it can echo the handle: OPC 10000-4
    /// §7.33 says the requestHandle in the ResponseHeader of a ServiceFault
    /// should be set to what was provided in the RequestHeader even if the
    /// request was not valid.
    /// </summary>
    /// <remarks>
    /// Every service request starts with its RequestHeader, whose first fields
    /// are authenticationToken (NodeId), timestamp (UtcTime) and requestHandle
    /// (IntegerId) (OPC 10000-4 §7.32). Only those leading fields are read, so a
    /// request that fails anywhere, for example on a string above MaxStringLength,
    /// still yields its handle. The methods are best effort
    /// and return 0 when the handle cannot be read.
    /// </remarks>
    internal static class RequestHandleReader
    {
        /// <summary>
        /// Reads the RequestHandle from a binary encoded request message: the
        /// encoding NodeId followed by the request body (OPC 10000-6 §5.2.9).
        /// </summary>
        /// <remarks>
        /// The NodeIds before the handle are skipped by their encoded length
        /// (OPC 10000-6 §5.2.2.9) rather than decoded, so a request that was
        /// rejected because its AuthenticationToken exceeds MaxStringLength or
        /// MaxByteStringLength still yields the handle.
        /// </remarks>
        /// <param name="message">The message body.</param>
        /// <returns>The RequestHandle, or 0 if it cannot be read.</returns>
        public static uint FromBinary(Stream? message)
        {
            if (message == null)
            {
                return 0;
            }

            try
            {
                return SkipEncodingId(message) &&
                    SkipNodeId(message) && // RequestHeader.AuthenticationToken
                    Skip(message, 8) && // RequestHeader.Timestamp
                    TryReadUInt32(message, out uint requestHandle)
                    ? requestHandle
                    : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <inheritdoc cref="FromBinary(Stream)"/>
        public static uint FromBinary(byte[]? message)
        {
            return message == null ? 0 : FromBinary(new ArraySegment<byte>(message));
        }

        /// <inheritdoc cref="FromBinary(Stream)"/>
        public static uint FromBinary(ArraySegment<byte> message)
        {
            if (message.Array == null)
            {
                return 0;
            }

            using var stream = new MemoryStream(message.Array, message.Offset, message.Count, writable: false);
            return FromBinary(stream);
        }

        /// <summary>
        /// Reads the RequestHandle from a JSON encoded request message, the
        /// <c>RequestHeader.RequestHandle</c> member of the body, which follows
        /// the UaTypeId inline (OPC 10000-6 §5.4.9, §5.4.2.16). In a SessionlessInvoke
        /// request it is in the Body field (OPC 10000-4 §6.3.2).
        /// Reading stops at the first malformed token.
        /// </summary>
        /// <param name="message">The UTF-8 encoded message.</param>
        /// <param name="context">The message context, whose nesting limit the decoder
        /// applies as well.</param>
        /// <returns>The RequestHandle, or 0 if it cannot be read.</returns>
        public static uint FromJson(ReadOnlySpan<byte> message, IServiceMessageContext context)
        {
            return FromJson(message, context, "RequestHeader", SessionlessInvokeRequest.IsEnvelope);
        }

        /// <summary>
        /// Reads the RequestHandle from a JSON encoded request in the envelope of the OpenAPI
        /// mapping, which has the request in its Body field (OPC 10000-6 G.3).
        /// </summary>
        /// <param name="message">The UTF-8 encoded message.</param>
        /// <param name="context">The message context, whose nesting limit the decoder
        /// applies as well.</param>
        /// <returns>The RequestHandle, or 0 if it cannot be read.</returns>
        public static uint FromOpenApiEnvelope(ReadOnlySpan<byte> message, IServiceMessageContext context)
        {
            return FromJson(message, context, "RequestHeader", _ => true, isEnvelope: true);
        }

        /// <summary>
        /// Reads the RequestHandle from the ResponseHeader of a JSON response.
        /// </summary>
        /// <param name="message">The UTF-8 encoded message.</param>
        /// <param name="context">The message context, whose nesting limit the decoder
        /// applies as well.</param>
        public static uint FromJsonResponse(ReadOnlySpan<byte> message, IServiceMessageContext context)
        {
            return FromJson(message, context, "ResponseHeader", SessionlessInvokeResponse.IsEnvelope);
        }

        private static uint FromJson(
            ReadOnlySpan<byte> message,
            IServiceMessageContext context,
            string headerName,
            Func<NodeId, bool> isEnvelopeType,
            bool? isEnvelope = null)
        {
            // The fields are in any order: the handles are kept until the type is known. A
            // message whose type cannot be read is not taken for an envelope.
            uint? handle = null;
            uint? bodyHandle = null;

            try
            {
                var reader = new Utf8JsonReader(message, new JsonReaderOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    MaxDepth = context.MaxEncodingNestingLevels
                });

                // The object at each of the first nesting levels: kMessage,
                // kHeader or kOther. The Body of a SessionlessInvoke envelope
                // is the message and starts one level deeper.
                Span<int> scopes = stackalloc int[3];
                int depth = -1;
                int nextScope = kOther;

                while (reader.Read())
                {
                    switch (reader.TokenType)
                    {
                        case JsonTokenType.StartObject:
                        case JsonTokenType.StartArray:
                            depth++;
                            if (depth < scopes.Length)
                            {
                                scopes[depth] = reader.TokenType != JsonTokenType.StartObject
                                    ? kOther
                                    : depth == 0 ? kMessage : nextScope;
                            }
                            nextScope = kOther;
                            break;
                        case JsonTokenType.EndObject:
                        case JsonTokenType.EndArray:
                            depth--;
                            nextScope = kOther;
                            break;
                        case JsonTokenType.PropertyName:
                            nextScope = kOther;
                            if (depth < 0 || depth >= scopes.Length)
                            {
                                break;
                            }
                            if (scopes[depth] == kMessage && reader.ValueTextEquals(headerName))
                            {
                                nextScope = kHeader;
                            }
                            else if (depth == 0 && scopes[depth] == kMessage && reader.ValueTextEquals("Body"))
                            {
                                nextScope = kMessage;
                            }
                            else if (depth == 0 && scopes[depth] == kMessage && reader.ValueTextEquals("UaTypeId"))
                            {
                                nextScope = kTypeId;
                            }
                            else if (scopes[depth] == kHeader && reader.ValueTextEquals("RequestHandle"))
                            {
                                nextScope = kHandle;
                            }
                            break;
                        default:
                            if (nextScope == kTypeId)
                            {
                                isEnvelope = isEnvelopeType(ReadTypeId(ref reader));
                            }
                            else if (nextScope == kHandle)
                            {
                                uint value = 0;
                                if (reader.TokenType == JsonTokenType.Number)
                                {
                                    _ = reader.TryGetUInt32(out value);
                                }
                                if (depth == 1)
                                {
                                    handle = value;
                                }
                                else
                                {
                                    bodyHandle = value;
                                }
                            }
                            nextScope = kOther;
                            if (isEnvelope != null && (isEnvelope.Value ? bodyHandle : handle) is { } found)
                            {
                                return found;
                            }
                            break;
                    }
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // malformed: what was read before may be enough
            }

            return (isEnvelope == true ? bodyHandle : handle) ?? 0;
        }

        /// <summary>
        /// Reads the UaTypeId of a message; null if it is none of the OPC UA namespace.
        /// </summary>
        private static NodeId ReadTypeId(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.Number)
            {
                return reader.TryGetUInt32(out uint identifier) ? new NodeId(identifier) : NodeId.Null;
            }
            return reader.TokenType == JsonTokenType.String &&
                reader.ValueSpan.Length <= kMaxTypeIdLength &&
                ExpandedNodeId.TryParse(reader.GetString()!, out ExpandedNodeId typeId) &&
                (string.IsNullOrEmpty(typeId.NamespaceUri) || typeId.NamespaceUri == Namespaces.OpcUa)
                ? typeId.InnerNodeId
                : NodeId.Null;
        }

        /// <summary>
        /// Skips what precedes the RequestHeader: the encoding id of the request and, for
        /// a SessionlessInvoke request, the fields of the envelope (OPC 10000-4 §6.3.2).
        /// </summary>
        private static bool SkipEncodingId(Stream stream)
        {
            int encoding = stream.ReadByte();
            uint identifier;
            switch (encoding)
            {
                case 0x01: // four byte: namespace (byte), identifier (UInt16)
                    int namespaceIndex = stream.ReadByte();
                    int low = stream.ReadByte();
                    int high = stream.ReadByte();
                    if (high < 0)
                    {
                        return false;
                    }
                    identifier = namespaceIndex == 0 ? (uint)(low | (high << 8)) : 0;
                    break;
                case 0x02: // numeric: namespace (UInt16), identifier (UInt32)
                    int namespaceLow = stream.ReadByte();
                    int namespaceHigh = stream.ReadByte();
                    if (!TryReadUInt32(stream, out identifier))
                    {
                        return false;
                    }
                    if ((namespaceLow | namespaceHigh) != 0)
                    {
                        identifier = 0;
                    }
                    break;
                default:
                    return SkipNodeIdBody(stream, encoding);
            }

            return !SessionlessInvokeRequest.IsEnvelope(identifier) ||
                (Skip(stream, 4) && // urisVersion
                    SkipStringArray(stream) && // namespaceUris
                    SkipStringArray(stream) && // serverUris
                    SkipStringArray(stream) && // localeIds
                    Skip(stream, 4)); // serviceId
        }

        private static bool SkipStringArray(Stream stream)
        {
            if (!TryReadUInt32(stream, out uint count))
            {
                return false;
            }
            // a negative length is a null array or string
            for (int ii = 0; ii < (int)count; ii++)
            {
                if (!TryReadUInt32(stream, out uint length) ||
                    ((int)length > 0 && !Skip(stream, (int)length)))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Skips a NodeId (OPC 10000-6 §5.2.2.9). The ExpandedNodeId flags are
        /// not valid for a NodeId and end the read.
        /// </summary>
        private static bool SkipNodeId(Stream stream)
        {
            return SkipNodeIdBody(stream, stream.ReadByte());
        }

        private static bool SkipNodeIdBody(Stream stream, int encoding)
        {
            switch (encoding)
            {
                case 0x00: // two byte: identifier
                    return Skip(stream, 1);
                case 0x01: // four byte: namespace (byte), identifier (UInt16)
                    return Skip(stream, 3);
                case 0x02: // numeric: namespace (UInt16), identifier (UInt32)
                    return Skip(stream, 6);
                case 0x04: // guid: namespace (UInt16), identifier (Guid)
                    return Skip(stream, 18);
                case 0x03: // string: namespace (UInt16), identifier (String)
                case 0x05: // opaque: namespace (UInt16), identifier (ByteString)
                    if (!Skip(stream, 2) || !TryReadUInt32(stream, out uint length))
                    {
                        return false;
                    }
                    // -1 encodes a null string
                    return length == uint.MaxValue ||
                        (length <= int.MaxValue && Skip(stream, (int)length));
                default:
                    return false;
            }
        }

        private static bool Skip(Stream stream, int count)
        {
            if (stream.CanSeek)
            {
                if (stream.Length - stream.Position < count)
                {
                    return false;
                }
                stream.Seek(count, SeekOrigin.Current);
                return true;
            }

            byte[] scratch = new byte[Math.Min(count, 4096)];
            while (count > 0)
            {
                int read = stream.Read(scratch, 0, Math.Min(count, scratch.Length));
                if (read <= 0)
                {
                    return false;
                }
                count -= read;
            }
            return true;
        }

        private static bool TryReadUInt32(Stream stream, out uint value)
        {
            value = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                int next = stream.ReadByte();
                if (next < 0)
                {
                    return false;
                }
                value |= (uint)next << shift;
            }
            return true;
        }

        private const int kOther = 0;
        private const int kMessage = 1;
        private const int kHeader = 2;
        private const int kTypeId = 3;
        private const int kHandle = 4;

        /// <summary>
        /// Longer than the UaTypeId of a message of the OPC UA namespace.
        /// </summary>
        private const int kMaxTypeIdLength = 128;
    }
}
