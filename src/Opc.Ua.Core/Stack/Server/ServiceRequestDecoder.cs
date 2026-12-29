// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Buffers;

namespace Opc.Ua
{
    /// <summary>
    /// Decodes the messages a server receives: Service requests, with or without a
    /// SessionlessInvoke envelope.
    /// </summary>
    internal static class ServiceRequestDecoder
    {
        /// <summary>
        /// Decodes a binary encoded request.
        /// </summary>
        /// <param name="message">The message.</param>
        /// <param name="context">The message context.</param>
        public static IServiceRequest FromBinary(byte[] message, IServiceMessageContext context)
        {
            return BinaryDecoder.DecodeMessage<IServiceRequest>(
                new ReadOnlySequence<byte>(message),
                context,
                SessionlessInvokeRequest.Create);
        }

        /// <summary>
        /// Decodes a JSON encoded request.
        /// </summary>
        /// <param name="message">The UTF-8 encoded message.</param>
        /// <param name="context">The message context.</param>
        public static IServiceRequest FromJson(byte[] message, IServiceMessageContext context)
        {
            return JsonDecoder.DecodeMessage<IServiceRequest>(
                message,
                context,
                SessionlessInvokeRequest.Create);
        }
    }
}
