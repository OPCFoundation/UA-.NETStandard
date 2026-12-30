// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.IO;

namespace Opc.Ua
{
    /// <summary>
    /// Extensions for encoders to encode or decode session-less messages.
    /// </summary>
    [Obsolete("The JSON of this type is not the SessionlessInvoke envelope of OPC 10000-4 §6.3. " +
        "Use SessionlessClient to invoke Services without a Session.")]
    public static class SessionLessMessage
    {
        /// <summary>
        /// Decodes a session-less message from a json.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/>
        /// is <c>null</c>.</exception>
        public static IEncodeable DecodeAsJson(
            byte[] buffer,
            IServiceMessageContext context)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            // check that the max message size was not exceeded before parsing.
            if (context.MaxMessageSize > 0 && context.MaxMessageSize < buffer.Length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    context.MaxMessageSize,
                    buffer.Length);
            }

            using var decoder = new JsonDecoder(new ReadOnlySequence<byte>(buffer), context);
            // decode the actual message.
            var message = new SessionLessServiceMessage();
            message.Decode(decoder);
            return message.Message!;
        }

        /// <summary>
        /// Encodes a session-less message to a buffer.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="message"/>
        /// is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        public static void EncodeAsJson(
            IEncodeable message,
            Stream stream,
            IServiceMessageContext context,
            bool leaveOpen)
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
            var encoder = new JsonEncoder(stream, context, JsonEncoderOptions.Verbose);
            try
            {
                long start = stream.Position;

                // write the message.
                var envelope = new SessionLessServiceMessage
                {
                    NamespaceUris = context.NamespaceUris,
                    ServerUris = context.ServerUris,
                    Message = message
                };

                envelope.Encode(encoder);

                // flush buffered data to the stream before checking size.
                encoder.Close();

                // check that the max message size was not exceeded.
                if (context.MaxMessageSize > 0 &&
                    context.MaxMessageSize < (int)(stream.Position - start))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "MaxMessageSize {0} < {1}",
                        context.MaxMessageSize,
                        (int)(stream.Position - start));
                }
            }
            finally
            {
                if (leaveOpen)
                {
                    stream.Position = 0;
                }
                else
                {
                    stream.Dispose();
                }
                encoder.Dispose();
            }
        }

        /// <summary>
        /// Decodes a session-less message from a buffer.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/>
        /// is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        public static IEncodeable DecodeAsBinary(
            byte[] buffer,
            IServiceMessageContext context)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            using var decoder = new BinaryDecoder(buffer, context);
            // read the node id.
            NodeId typeId = decoder.ReadNodeId(null);

            // convert to absolute node id.
            var absoluteId = NodeId.ToExpandedNodeId(typeId, context.NamespaceUris);

            // lookup message session-less envelope type.
            Type? actualType = decoder.Context.Factory.GetSystemType(absoluteId);

            if (actualType == null || actualType != typeof(SessionlessInvokeRequestType))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Cannot decode session-less service message with type id: {0}.",
                    absoluteId);
            }

            // decode the actual message.
            var message = new SessionLessServiceMessage();

            message.Decode(decoder);

            decoder.Close();

            return message.Message!;
        }

        /// <summary>
        /// Encodes a session-less message to a buffer.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/>
        /// is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        public static void EncodeAsBinary(
            IEncodeable message,
            Stream stream,
            IServiceMessageContext context,
            bool leaveOpen)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            // create encoder.
            using var encoder = new BinaryEncoder(stream, context, leaveOpen);
            long start = encoder.Position;

            // write the type id.
            encoder.WriteNodeId(null, DataTypeIds.SessionlessInvokeRequestType);

            // write the message.
            var envelope = new SessionLessServiceMessage
            {
                NamespaceUris = context.NamespaceUris,
                ServerUris = context.ServerUris,
                Message = message ?? throw new ArgumentNullException(nameof(message))
            };

            envelope.Encode(encoder);

            // check that the max message size was not exceeded.
            if (context.MaxMessageSize > 0 &&
                context.MaxMessageSize < (int)(encoder.Position - start))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    context.MaxMessageSize,
                    (int)(encoder.Position - start));
            }
        }
    }
}
