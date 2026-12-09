// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;

namespace Opc.Ua
{
    /// <summary>
    /// Lends a <see cref="BinaryDecoder"/> pooled buffers for the large
    /// ByteStrings and arrays of fixed-width numbers it decodes, and returns
    /// them to the pool when the decoded values are no longer used.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set it as the <see cref="BinaryDecoder.BufferLease"/> of a decoder.
    /// Every ByteString, binary ExtensionObject body and numeric array of at
    /// least <see cref="MinimumLength"/> bytes the decoder copies then goes
    /// into a buffer rented from <see cref="ArrayPool{T}.Shared"/> instead of
    /// a new array.
    /// </para>
    /// <para>
    /// <see cref="ReturnAll"/> or <see cref="Dispose"/> clears the buffers
    /// and returns them to the pool: a value decoded into one of them must
    /// not be used afterwards. Copy a value that outlives the lease first,
    /// for example with <c>ToArray()</c>. The lease can be reused after it
    /// returned its buffers. It is not thread-safe.
    /// </para>
    /// </remarks>
    public sealed class DecoderBufferLease : IDisposable
    {
        /// <summary>
        /// The default <see cref="MinimumLength"/>.
        /// </summary>
        public const int DefaultMinimumLength = 1024;

        /// <summary>
        /// Creates a lease for the values of at least
        /// <paramref name="minimumLength"/> bytes.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="minimumLength"/>
        /// is less than 1.</exception>
        public DecoderBufferLease(int minimumLength = DefaultMinimumLength)
        {
            if (minimumLength < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minimumLength));
            }
            MinimumLength = minimumLength;
        }

        /// <summary>
        /// The bytes a value has at least to be decoded into a rented buffer.
        /// </summary>
        public int MinimumLength { get; }

        /// <summary>
        /// The number of buffers rented and not yet returned.
        /// </summary>
        public int Count => m_rented.Count;

        /// <summary>
        /// Clears the rented buffers and returns them to the pool.
        /// </summary>
        public void ReturnAll()
        {
            for (int ii = 0; ii < m_rented.Count; ii++)
            {
                RentedBuffer rented = m_rented[ii];
                rented.Return(rented.Buffer, rented.Length);
            }
            m_rented.Clear();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            ReturnAll();
        }

        /// <summary>
        /// Rents a buffer of at least <paramref name="length"/> values, which
        /// <see cref="ReturnAll"/> returns.
        /// </summary>
        /// <typeparam name="T">The numeric element type.</typeparam>
        internal T[] Rent<T>(int length) where T : unmanaged
        {
            T[] buffer = ArrayPool<T>.Shared.Rent(length);
            m_rented.Add(new RentedBuffer(buffer, length, Returner<T>.Return));
            return buffer;
        }

        private readonly struct RentedBuffer
        {
            public RentedBuffer(Array buffer, int length, Action<Array, int> returnBuffer)
            {
                Buffer = buffer;
                Length = length;
                Return = returnBuffer;
            }

            public Array Buffer { get; }
            public int Length { get; }
            public Action<Array, int> Return { get; }
        }

        private static class Returner<T> where T : unmanaged
        {
            // Clears the values the decoder wrote, which may be secrets. The
            // rest of the buffer was never part of a decoded value.
            public static readonly Action<Array, int> Return = (buffer, length) =>
            {
                var values = (T[])buffer;
                Array.Clear(values, 0, length);
                ArrayPool<T>.Shared.Return(values);
            };
        }

        private readonly List<RentedBuffer> m_rented = [];
    }
}
