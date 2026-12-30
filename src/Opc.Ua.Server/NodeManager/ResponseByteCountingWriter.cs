// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Measures JSON encoding without keeping its bytes and stops at the supplied limit. The
    /// JSON writer hands over its bytes each time its buffer is full, so a value past the
    /// limit is not buffered in full.
    /// </summary>
    internal sealed class ResponseByteCountingWriter : IBufferWriter<byte>
    {
        /// <summary>
        /// The total number of bytes that may be written.
        /// </summary>
        public long Limit { get; set; } = long.MaxValue;

        /// <inheritdoc/>
        public void Advance(int count)
        {
            if (count > Limit - m_written)
            {
                throw LimitExceeded();
            }
            m_written += count;
        }

        /// <inheritdoc/>
        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            // the JSON writer asks for three bytes per character of a string, which takes at
            // least one: a string that cannot fit is refused before its buffer is allocated.
            if (sizeHint > kMinBufferSize && (sizeHint - kMinBufferSize) / 3 > Limit - m_written)
            {
                throw LimitExceeded();
            }
            // the bytes already written are not needed any more.
            if (m_buffer.Length < Math.Max(sizeHint, kMinBufferSize))
            {
                m_buffer = new byte[Math.Max(sizeHint, kMinBufferSize)];
            }
            return m_buffer;
        }

        /// <inheritdoc/>
        public Span<byte> GetSpan(int sizeHint = 0)
        {
            return GetMemory(sizeHint).Span;
        }

        private static ServiceResultException LimitExceeded()
        {
            return new ServiceResultException(
                StatusCodes.BadEncodingLimitsExceeded,
                "The value exceeds the response size limit.");
        }

        private const int kMinBufferSize = 4096;
        private byte[] m_buffer = [];
        private long m_written;
    }
}
