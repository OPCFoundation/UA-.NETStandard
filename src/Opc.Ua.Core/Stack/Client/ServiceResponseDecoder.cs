// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.IO;

namespace Opc.Ua
{
    /// <summary>
    /// Decodes the messages a client receives: Service responses, with or without a
    /// SessionlessInvoke envelope.
    /// </summary>
    internal static class ServiceResponseDecoder
    {
        /// <summary>
        /// Decodes a binary encoded response.
        /// </summary>
        /// <param name="message">The message. The stream ends where the message ends.</param>
        /// <param name="context">The message context.</param>
        public static IServiceResponse FromBinary(Stream message, IServiceMessageContext context)
        {
            if (!message.CanSeek)
            {
                // the envelope has no length, so its body ends where the message does
                using var memory = new MemoryStream();
                message.CopyTo(memory);
                memory.Position = 0;
                return FromBinary(memory, context);
            }
            using var decoder = new BinaryDecoder(message, context);
            return decoder.DecodeMessage<IServiceResponse>(SessionlessInvokeResponse.Create);
        }

        /// <summary>
        /// Decodes a JSON encoded response.
        /// </summary>
        /// <param name="message">The UTF-8 encoded message.</param>
        /// <param name="context">The message context.</param>
        public static IServiceResponse FromJson(byte[] message, IServiceMessageContext context)
        {
            return JsonDecoder.DecodeMessage<IServiceResponse>(
                message,
                context,
                SessionlessInvokeResponse.Create);
        }
    }
}
