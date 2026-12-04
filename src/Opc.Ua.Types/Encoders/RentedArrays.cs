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
        /// Records an array rented from <see cref="ArrayPool{T}.Shared"/>.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="array">The rented array.</param>
        public void Add<T>(T[] array)
        {
            if (m_first == null)
            {
                m_first = array;
                m_firstReturner = Returner<T>.Return;
                return;
            }
            (m_more ??= []).Add(new Entry(array, Returner<T>.Return));
        }

        /// <summary>
        /// Returns every recorded array, cleared, and forgets them.
        /// </summary>
        public void ReturnRentedArrays()
        {
            if (m_first != null)
            {
                m_firstReturner!(m_first);
            }
            if (m_more != null)
            {
                foreach (Entry entry in m_more)
                {
                    entry.Returner(entry.Array);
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
            m_firstReturner = null;
            m_more?.Clear();
        }

        private readonly record struct Entry(Array Array, Action<Array> Returner);

        private static class Returner<T>
        {
            // cleared so that a pooled array keeps nothing of the value alive.
            public static readonly Action<Array> Return =
                array => ArrayPool<T>.Shared.Return((T[])array, clearArray: true);
        }

        private Array? m_first;
        private Action<Array>? m_firstReturner;
        private List<Entry>? m_more;
    }
}
