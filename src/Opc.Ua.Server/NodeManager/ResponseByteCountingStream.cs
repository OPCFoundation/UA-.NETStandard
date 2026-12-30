// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Measures binary encoding without buffering its bytes and stops at the supplied limit.
    /// </summary>
    internal sealed class ResponseByteCountingStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => m_length;

        public override long Position
        {
            get => m_position;
            set => m_position = value;
        }

        /// <summary>
        /// The position writes may not pass.
        /// </summary>
        public long Limit { get; set; } = long.MaxValue;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            m_position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => m_position + offset,
                _ => m_length + offset
            };
            return m_position;
        }

        public override void SetLength(long value)
        {
            m_length = value;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Advance(count);
        }

#if NET
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Advance(buffer.Length);
        }
#endif

        public override void WriteByte(byte value)
        {
            Advance(1);
        }

        private void Advance(int count)
        {
            if (count > Limit - m_position)
            {
                throw new ServiceResultException(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "The value exceeds the response size limit.");
            }
            m_position += count;
            if (m_position > m_length)
            {
                m_length = m_position;
            }
        }

        private long m_length;
        private long m_position;
    }
}
