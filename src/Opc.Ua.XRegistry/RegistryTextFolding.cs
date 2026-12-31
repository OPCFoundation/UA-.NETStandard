// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;

namespace Opc.Ua.XRegistry
{
    /// <summary>
    /// Provides the case-insensitive text comparisons defined by the xRegistry binding.
    /// Do not use these comparisons for exact identifiers, selectors or document identity.
    /// </summary>
    public static partial class RegistryTextFolding
    {
        /// <summary>
        /// Compares tokens and ASCII identifier collisions by folding only A through Z.
        /// </summary>
        public static IEqualityComparer<string> AsciiTokenComparer { get; } = new AsciiComparer();

        /// <summary>
        /// Compares arbitrary model text with Unicode 17 default full case folding, without normalization.
        /// </summary>
        public static IEqualityComparer<string> UnicodeTextComparer { get; } = new UnicodeComparer();

        /// <summary>
        /// Matches folded text against a Core string filter pattern. A star matches zero or more
        /// characters, and a backslash immediately before a star makes it literal.
        /// </summary>
        /// <param name="value">The attribute text, or null if it has no value.</param>
        /// <param name="pattern">The decoded filter value, including any wildcard escapes.</param>
        public static bool MatchesWildcard(string? value, string pattern)
        {
            if (pattern is null)
            {
                throw new ArgumentNullException(nameof(pattern));
            }
            if (value is null)
            {
                return false;
            }

            var segments = new List<string>();
            var literal = new StringBuilder();
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '\\' && i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    literal.Append('*');
                    i++;
                }
                else if (c == '*')
                {
                    segments.Add(FoldUnicode(literal.ToString()));
                    literal.Clear();
                }
                else
                {
                    literal.Append(c);
                }
            }

            string folded = FoldUnicode(value);
            string suffix = FoldUnicode(literal.ToString());
            if (segments.Count == 0)
            {
                return string.Equals(folded, suffix, StringComparison.Ordinal);
            }
            string prefix = segments[0];
            int end = folded.Length - suffix.Length;
            if (prefix.Length > end ||
                !folded.StartsWith(prefix, StringComparison.Ordinal) ||
                !folded.EndsWith(suffix, StringComparison.Ordinal))
            {
                return false;
            }

            int start = prefix.Length;
            for (int i = 1; i < segments.Count; i++)
            {
                string segment = segments[i];
                if (segment.Length == 0)
                {
                    continue;
                }
                int at = folded.IndexOf(segment, start, end - start, StringComparison.Ordinal);
                if (at < 0)
                {
                    return false;
                }
                start = at + segment.Length;
            }
            return true;
        }

        /// <summary>
        /// Compares ASCII tokens without allocating substrings.
        /// </summary>
        internal static bool AsciiTokenEquals(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
        {
            if (left.Length != right.Length)
            {
                return false;
            }
            for (int i = 0; i < left.Length; i++)
            {
                if (FoldAscii(left[i]) != FoldAscii(right[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static char FoldAscii(char value)
        {
            return value is >= 'A' and <= 'Z' ? (char)(value + ('a' - 'A')) : value;
        }

        private static string FoldAscii(string value)
        {
            StringBuilder? folded = null;
            for (int i = 0; i < value.Length; i++)
            {
                char mapped = FoldAscii(value[i]);
                if (folded is null && mapped != value[i])
                {
                    folded = new StringBuilder(value.Length).Append(value, 0, i);
                }
                folded?.Append(mapped);
            }
            return folded?.ToString() ?? value;
        }

        private static string FoldUnicode(string value)
        {
            StringBuilder? folded = null;
            for (int i = 0; i < value.Length;)
            {
                int start = i;
                int scalar = value[i++];
                if (char.IsHighSurrogate((char)scalar) && i < value.Length && char.IsLowSurrogate(value[i]))
                {
                    scalar = char.ConvertToUtf32((char)scalar, value[i++]);
                }
                if (scalar <= 0x7F)
                {
                    char mapped = FoldAscii((char)scalar);
                    if (folded is null && mapped != scalar)
                    {
                        folded = new StringBuilder(value.Length).Append(value, 0, start);
                    }
                    folded?.Append(mapped);
                    continue;
                }

                ReadOnlySpan<int> mapping = FindMapping(scalar);
                if (mapping.IsEmpty)
                {
                    // Unpaired surrogates are not Unicode scalars and are preserved as-is.
                    folded?.Append(value, start, i - start);
                    continue;
                }
                folded ??= new StringBuilder(value.Length).Append(value, 0, start);
                foreach (int result in mapping)
                {
                    if (result == 0)
                    {
                        break;
                    }
                    if (result <= 0xFFFF)
                    {
                        folded.Append((char)result);
                    }
                    else
                    {
                        int pair = result - 0x10000;
                        folded.Append((char)(0xD800 + (pair >> 10)));
                        folded.Append((char)(0xDC00 + (pair & 0x3FF)));
                    }
                }
            }
            return folded?.ToString() ?? value;
        }

        private static ReadOnlySpan<int> FindMapping(int scalar)
        {
            ReadOnlySpan<int> table = s_unicodeMappings;
            const int width = 4;
            int first = 0;
            int last = (table.Length / width) - 1;
            while (first <= last)
            {
                int middle = first + ((last - first) / 2);
                int offset = middle * width;
                if (scalar == table[offset])
                {
                    return table.Slice(offset + 1, width - 1);
                }
                if (scalar < table[offset])
                {
                    last = middle - 1;
                }
                else
                {
                    first = middle + 1;
                }
            }
            return [];
        }

        private sealed class AsciiComparer : IEqualityComparer<string>
        {
            public bool Equals(string? x, string? y)
            {
                return ReferenceEquals(x, y) ||
                    (x is not null && y is not null && AsciiTokenEquals(x.AsSpan(), y.AsSpan()));
            }

            public int GetHashCode(string obj)
            {
                return StringComparer.Ordinal.GetHashCode(
                    FoldAscii(obj ?? throw new ArgumentNullException(nameof(obj))));
            }
        }

        private sealed class UnicodeComparer : IEqualityComparer<string>
        {
            public bool Equals(string? x, string? y)
            {
                return ReferenceEquals(x, y) ||
                    (x is not null &&
                        y is not null &&
                        string.Equals(FoldUnicode(x), FoldUnicode(y), StringComparison.Ordinal));
            }

            public int GetHashCode(string obj)
            {
                return StringComparer.Ordinal.GetHashCode(
                    FoldUnicode(obj ?? throw new ArgumentNullException(nameof(obj))));
            }
        }
    }
}
