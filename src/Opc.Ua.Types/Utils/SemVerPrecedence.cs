// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// Compares the numeric and prerelease parts shared by strict and legacy SemVer parsing.
    /// </summary>
    internal static class SemVerPrecedence
    {
        /// <summary>
        /// Compares validated ASCII decimal values without narrowing to a machine integer.
        /// </summary>
        internal static int CompareDecimal(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
        {
            while (!left.IsEmpty && left[0] == '0')
            {
                left = left[1..];
            }
            while (!right.IsEmpty && right[0] == '0')
            {
                right = right[1..];
            }
            int length = left.Length.CompareTo(right.Length);
            return length != 0 ? length : Math.Sign(left.SequenceCompareTo(right));
        }

        /// <summary>
        /// Compares dot-separated prerelease identifiers in SemVer precedence order.
        /// </summary>
        internal static int ComparePrerelease(string left, string right)
        {
            string[] leftIds = left.Split('.');
            string[] rightIds = right.Split('.');
            int count = Math.Min(leftIds.Length, rightIds.Length);
            for (int i = 0; i < count; i++)
            {
                string l = leftIds[i];
                string r = rightIds[i];
                bool leftNumeric = IsAsciiDecimal(l);
                bool rightNumeric = IsAsciiDecimal(r);
                int comparison = (leftNumeric, rightNumeric) switch
                {
                    (true, true) => CompareDecimal(l.AsSpan(), r.AsSpan()),
                    (true, false) => -1,
                    (false, true) => 1,
                    _ => Math.Sign(string.CompareOrdinal(l, r))
                };
                if (comparison != 0)
                {
                    return comparison;
                }
            }
            return leftIds.Length.CompareTo(rightIds.Length);
        }

        /// <summary>
        /// Checks for a non-empty sequence of ASCII digits.
        /// </summary>
        internal static bool IsAsciiDecimal(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
            {
                return false;
            }
            foreach (char c in value)
            {
                if (c is < '0' or > '9')
                {
                    return false;
                }
            }
            return true;
        }
    }
}
