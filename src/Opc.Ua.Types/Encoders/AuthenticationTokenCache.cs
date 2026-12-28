// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
#if NET5_0_OR_GREATER
using System.Security.Cryptography;
#endif

namespace Opc.Ua
{
    /// <summary>
    /// The last opaque authentication token decoded on a secure channel. Every request
    /// of a session carries the same token, so it is decoded into a new object only
    /// when it changes.
    /// </summary>
    /// <remarks>
    /// The cache only saves the allocation: the token it returns always equals the bytes
    /// that were received, and it says nothing about whether the token is valid. It is not
    /// thread safe, the channel decodes one request at a time. The tokens it returns are
    /// immutable and can be shared by requests that are processed in parallel.
    /// </remarks>
    internal sealed class AuthenticationTokenCache
    {
        /// <summary>
        /// The longest token that is kept, in bytes. The tokens of the server have 32
        /// bytes. A client can send any token before it has a session, and must not make
        /// the channel hold on to a large one.
        /// </summary>
        public const int MaxTokenLength = 128;

        /// <summary>
        /// Returns the token with the identifier and the namespace index: the last one if
        /// it is the same, otherwise a new one, which replaces the last one.
        /// </summary>
        public NodeId GetOrAdd(ReadOnlySpan<byte> identifier, ushort namespaceIndex)
        {
            if (m_token.NamespaceIndex != namespaceIndex || !FixedTimeEquals(m_identifier, identifier))
            {
                byte[] bytes = identifier.ToArray();
                m_token = new NodeId(ByteString.From(bytes), namespaceIndex);
                m_identifier = bytes;
            }
            return m_token;
        }

        /// <summary>
        /// Compares the identifiers in a time that does not depend on where they differ:
        /// the token is a secret, and sessions of several users can share a channel.
        /// </summary>
#if NET5_0_OR_GREATER
        private static bool FixedTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        {
            return CryptographicOperations.FixedTimeEquals(left, right);
        }
#else
        private static bool FixedTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        {
            if (left.Length != right.Length)
            {
                return false;
            }

            int different = 0;
            for (int ii = 0; ii < left.Length; ii++)
            {
                different |= left[ii] ^ right[ii];
            }
            return different == 0;
        }
#endif

        private byte[] m_identifier = [];
        private NodeId m_token;
    }
}
