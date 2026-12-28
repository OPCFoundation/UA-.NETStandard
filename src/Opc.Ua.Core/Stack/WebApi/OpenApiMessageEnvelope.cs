// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.IO;
using System.Text.Json;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// The message envelope of the OpenAPI mapping for protocols other than HTTPS, such as the
    /// <c>opcua+openapi</c> WebSocket sub-protocol (OPC 10000-6 G.3 and §7.5.2).
    /// </summary>
    /// <remarks>
    /// The envelope names the Service with the NodeId of the DataType of the request or
    /// response in the <c>ServiceId</c>, followed by the <c>LocaleIds</c> of a request and the
    /// message in the <c>Body</c>. HTTPS has the path of the URL and the Accept-Language header
    /// for that, so its messages are sent without the envelope, see <see cref="WebApiBodyCodec"/>.
    /// </remarks>
    internal static class OpenApiMessageEnvelope
    {
        /// <summary>
        /// Whether a message has the envelope: a <c>ServiceId</c>, but no <c>UaTypeId</c>. The
        /// other JSON messages have a <c>UaTypeId</c>, also a SessionlessInvoke envelope, whose
        /// <c>ServiceId</c> is a number. The decoder accepts a number for a NodeId as well.
        /// </summary>
        /// <param name="message">The UTF-8 encoded message. Reading stops at the first
        /// malformed token.</param>
        /// <param name="context">The message context, whose nesting limit the decoder
        /// applies as well.</param>
        public static bool IsEnvelope(ReadOnlySpan<byte> message, IServiceMessageContext context)
        {
            bool hasServiceId = false;
            try
            {
                var reader = new Utf8JsonReader(message, new JsonReaderOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    MaxDepth = context.MaxEncodingNestingLevels
                });
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                {
                    return false;
                }
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("UaTypeId"))
                    {
                        return false;
                    }
                    bool isServiceId = reader.ValueTextEquals("ServiceId");
                    if (!reader.Read())
                    {
                        break;
                    }
                    if (isServiceId)
                    {
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            return true;
                        }
                        // the UaTypeId of a SessionlessInvoke envelope may follow
                        hasServiceId = reader.TokenType == JsonTokenType.Number;
                    }
                    reader.Skip();
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // malformed: the decoder reports it
            }
            return hasServiceId;
        }

        /// <summary>
        /// Decodes the message in an envelope.
        /// </summary>
        /// <typeparam name="T">The kind of message to accept.</typeparam>
        /// <param name="message">The UTF-8 encoded message.</param>
        /// <param name="context">The message context.</param>
        /// <param name="localeIds">The locales for the response, most preferred first. They
        /// are untrusted input.</param>
        /// <param name="options">The decoder options; <c>null</c> for the defaults.</param>
        /// <exception cref="ServiceResultException">The message is not such an envelope.</exception>
        public static T Decode<T>(
            byte[] message,
            IServiceMessageContext context,
            out ArrayOf<string?> localeIds,
            JsonDecoderOptions? options = null)
            where T : IEncodeable
        {
            // check that the max message size was not exceeded.
            if (context.MaxMessageSize > 0 && context.MaxMessageSize < message.Length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    context.MaxMessageSize,
                    message.Length);
            }

            using var decoder = new JsonDecoder(new ReadOnlySequence<byte>(message), context, options);
            NodeId serviceId = decoder.ReadNodeId("ServiceId");
            localeIds = decoder.ReadStringArray("LocaleIds");
            if (decoder.GetPropertyElement("Body").ValueKind != JsonValueKind.Object)
            {
                // the decoder reads a missing structure as one with default values
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "The message for Service {0} has no body.",
                    serviceId);
            }
            return decoder.ReadEncodeable<T>("Body", serviceId);
        }

        /// <summary>
        /// Encodes a message with the envelope.
        /// </summary>
        /// <param name="message">The request or response.</param>
        /// <param name="localeIds">The locales for the response to a request. A response has
        /// none.</param>
        /// <param name="context">The message context.</param>
        /// <exception cref="ServiceResultException">The message exceeds an encoding limit.</exception>
        public static byte[] Encode(
            IEncodeable message,
            ArrayOf<string?> localeIds,
            IServiceMessageContext context)
        {
            using var memory = new MemoryStream();
            using (var encoder = new JsonEncoder(memory, context, JsonEncoderOptions.Compact))
            {
                encoder.EncodeMessageWithServiceId(message, localeIds);
            }
            return memory.ToArray();
        }
    }
}
