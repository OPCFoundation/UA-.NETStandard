// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Opc.Ua
{
    /// <summary>
    /// Values that are held already, to count what several values share only once.
    /// </summary>
    /// <remarks>
    /// Shared are the same value, views of the same array, and texts with the same string or
    /// translations. The set is kept per thread, so using it usually does not allocate.
    /// </remarks>
    internal sealed class RetainedValues : IDisposable
    {
        private RetainedValues()
        {
        }

        /// <summary>
        /// Returns an empty set, to be disposed after use.
        /// </summary>
        public static RetainedValues Rent()
        {
            RetainedValues values = t_values ?? new RetainedValues();
            t_values = null;
            return values;
        }

        /// <summary>
        /// Adds a value.
        /// </summary>
        /// <param name="value">The value.</param>
        public void Hold(in Variant value)
        {
            object? reference = value.StoredReference;
            if (reference == null || !m_held.Add(reference))
            {
                return;
            }
            if (TryGetText(value, out LocalizedText text))
            {
                TryHold(text.StoredText);
                TryHold(text.StoredTranslation);
            }
            else
            {
                TryHold(RetainedSizeEncoder.BufferOf(value));
            }
        }

        /// <summary>
        /// Adds a value and returns the number of bytes it refers to that were not held yet.
        /// </summary>
        /// <param name="value">The value.</param>
        public long Add(in Variant value)
        {
            object? reference = value.StoredReference;
            if (reference == null || !m_held.Add(reference))
            {
                return 0;
            }
            if (TryGetText(value, out LocalizedText text))
            {
                return RetainedSizeEncoder.kObjectSize + Unsafe.SizeOf<LocalizedText>() +
                    RetainedSizeEncoder.Estimate(text, TryHold(text.StoredText), TryHold(text.StoredTranslation));
            }
            object? buffer = RetainedSizeEncoder.BufferOf(value);
            return buffer == null || ReferenceEquals(buffer, reference) || TryHold(buffer)
                ? RetainedSizeEncoder.Estimate(value)
                : kViewSize;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (m_held.Count <= kMaxRetainedValues)
            {
                m_held.Clear();
                t_values = this;
            }
        }

        private bool TryHold(object? reference)
        {
            return reference != null && m_held.Add(reference);
        }

        private static bool TryGetText(in Variant value, out LocalizedText text)
        {
            text = default;
            return value.TypeInfo.IsScalar &&
                value.TypeInfo.BuiltInType == BuiltInType.LocalizedText &&
                value.TryGetValue(out text);
        }

        /// <summary>
        /// Compares by identity: equal strings are different objects.
        /// </summary>
        private sealed class IdentityComparer : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object? x, object? y)
            {
                return ReferenceEquals(x, y);
            }

            int IEqualityComparer<object>.GetHashCode(object obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }

        /// <summary>
        /// The size of a view of an array without the array.
        /// </summary>
        private const int kViewSize = 64;

        /// <summary>
        /// The largest set a thread keeps for the next use.
        /// </summary>
        private const int kMaxRetainedValues = 1024;

        [ThreadStatic]
        private static RetainedValues? t_values;

        private readonly HashSet<object> m_held = new(new IdentityComparer());
    }
}
