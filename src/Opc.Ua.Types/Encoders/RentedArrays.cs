// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;

namespace Opc.Ua
{
    /// <summary>
    /// The arrays a decoder rented from <see cref="ArrayPool{T}.Shared"/> for one
    /// decoded value. <see cref="ReturnRentedArrays"/> gives them back once nothing
    /// reads the value any more; arrays that are never returned are left to the
    /// garbage collector, which the shared pool tolerates. The owner of the value
    /// derives from this class, so that recording the arrays of a value that rents
    /// one array, as a notification does, allocates nothing.
    /// </summary>
    internal class RentedArrays
    {
        /// <summary>
        /// The number of arrays recorded and not yet returned or forgotten.
        /// </summary>
        public int Count => m_first == null ? 0 : 1 + (m_more?.Count ?? 0);

        /// <summary>
        /// Records an array rented from <see cref="ArrayPool{T}.Shared"/>, of which
        /// the decoder wrote the first <paramref name="length"/> elements: those are
        /// cleared when it is returned, so that a pooled array keeps nothing of the
        /// value, neither references nor bytes.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="array">The rented array.</param>
        /// <param name="length">The elements the decoder wrote.</param>
        public void Add<T>(T[] array, int length)
        {
            if (m_first == null)
            {
                m_first = new Entry(array, length, Returner<T>.Return);
                return;
            }
            (m_more ??= []).Add(new Entry(array, length, Returner<T>.Return));
        }

        /// <summary>
        /// Returns every recorded array, cleared, and forgets them.
        /// </summary>
        public void ReturnRentedArrays()
        {
            if (m_first is Entry first)
            {
                first.Returner(first.Array, first.Length);
            }
            if (m_more != null)
            {
                foreach (Entry entry in m_more)
                {
                    entry.Returner(entry.Array, entry.Length);
                }
            }
            ForgetRentedArrays();
        }

        /// <summary>
        /// Forgets the recorded arrays without returning them, for a value that
        /// may still be read. The garbage collector takes them with the value.
        /// </summary>
        public void ForgetRentedArrays()
        {
            m_first = null;
            m_more?.Clear();
        }

        private readonly record struct Entry(Array Array, int Length, Action<Array, int> Returner);

        private static class Returner<T>
        {
            public static readonly Action<Array, int> Return = (array, length) =>
            {
                var values = (T[])array;
                Array.Clear(values, 0, length);
                ArrayPool<T>.Shared.Return(values);
            };
        }

        private Entry? m_first;
        private List<Entry>? m_more;
    }
}
