// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Gds.Client
{
    /// <summary>
    /// Migration shims for the <see cref="OnboardingClient"/> members removed
    /// in 2.1.
    /// </summary>
    public static class OnboardingClientShims
    {
        private const string kTickets = MigrationShim.Removed +
            "EncodedTicket is a String subtype. Pass ArrayOf<string> instead." + MigrationShim.Guide;

        extension(OnboardingClient client)
        {
            /// <summary>
            /// Registers UTF-8 encoded tickets.
            /// </summary>
            /// <exception cref="DecoderFallbackException">A ticket is not
            /// valid UTF-8.</exception>
            [Obsolete(kTickets)]
            public ValueTask<ArrayOf<StatusCode>> RegisterTicketsAsync(
                ArrayOf<ByteString> tickets,
                CancellationToken ct = default)
            {
                return client.RegisterTicketsAsync(DecodeTickets(tickets), ct);
            }

            /// <summary>
            /// Unregisters UTF-8 encoded tickets.
            /// </summary>
            /// <exception cref="DecoderFallbackException">A ticket is not
            /// valid UTF-8.</exception>
            [Obsolete(kTickets)]
            public ValueTask<ArrayOf<StatusCode>> UnregisterTicketsAsync(
                ArrayOf<ByteString> tickets,
                CancellationToken ct = default)
            {
                return client.UnregisterTicketsAsync(DecodeTickets(tickets), ct);
            }
        }

        /// <summary>
        /// Rejects invalid UTF-8 instead of silently changing signed ticket
        /// content, as 2.0 did.
        /// </summary>
        private static ArrayOf<string> DecodeTickets(ArrayOf<ByteString> tickets)
        {
            if (tickets.IsNull)
            {
                return ArrayOf<string>.Null;
            }
            var utf8 = new UTF8Encoding(false, true);
            string[] decoded = new string[tickets.Count];
            for (int i = 0; i < tickets.Count; i++)
            {
                if (!tickets[i].IsNull)
                {
                    decoded[i] = utf8.GetString(tickets[i].ToArray());
                }
            }
            return decoded;
        }
    }
}
