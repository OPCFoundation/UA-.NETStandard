// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Opc.Ua
{
    /// <summary>
    /// Reads a range of a byte array as values of a fixed-width numeric type,
    /// so a decoded array can reference the received bytes instead of a copy.
    /// </summary>
    /// <remarks>
    /// The bytes are read in the byte order of the process and need not be
    /// aligned for <typeparamref name="T"/>: use it only where unaligned
    /// reads are supported and the wire order is the process order.
    /// </remarks>
    /// <typeparam name="T">The numeric element type.</typeparam>
    internal sealed class ReinterpretedMemoryManager<T> : MemoryManager<T>
        where T : unmanaged
    {
        /// <summary>
        /// Reads <paramref name="bytes"/>, whose length is a multiple of the
        /// size of <typeparamref name="T"/>, as values.
        /// </summary>
        public ReinterpretedMemoryManager(ArraySegment<byte> bytes)
        {
            m_bytes = bytes;
        }

        /// <inheritdoc/>
        public override Span<T> GetSpan()
        {
            return MemoryMarshal.Cast<byte, T>(m_bytes.AsSpan());
        }

        /// <inheritdoc/>
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            int offset = checked(elementIndex * Unsafe.SizeOf<T>());
            if (elementIndex < 0 || offset > m_bytes.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(elementIndex));
            }
            return new Memory<byte>(
                m_bytes.Array,
                m_bytes.Offset + offset,
                m_bytes.Count - offset).Pin();
        }

        /// <inheritdoc/>
        public override void Unpin()
        {
            // The handle returned by Pin unpins the array itself.
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            // The array belongs to the caller.
        }

        private readonly ArraySegment<byte> m_bytes;
    }
}
