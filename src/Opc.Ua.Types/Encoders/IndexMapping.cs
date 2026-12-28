// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text;
using System.Text.Json;

namespace Opc.Ua
{
    /// <summary>
    /// Maps the namespace and server indexes of a message to those of the decoding context.
    /// </summary>
    internal static class IndexMapping
    {
        /// <summary>
        /// The index of a namespace or server the context does not know. No table has it.
        /// </summary>
        public const ushort Unknown = ushort.MaxValue;

        /// <summary>
        /// Maps a namespace index.
        /// </summary>
        /// <param name="mapping">The index in the context for each index in the message, or
        /// <c>null</c> to keep the index.</param>
        /// <param name="index">The index in the message.</param>
        /// <param name="undefinedIsUnknown">Whether an index beyond the end of the mapping becomes
        /// <see cref="Unknown"/>. It is kept otherwise.</param>
        public static ushort Map(ushort[]? mapping, ushort index, bool undefinedIsUnknown)
        {
            return (ushort)Map(mapping, (uint)index, undefinedIsUnknown);
        }

        /// <summary>
        /// Maps a server index.
        /// </summary>
        /// <inheritdoc cref="Map(ushort[], ushort, bool)"/>
        public static uint Map(ushort[]? mapping, uint index, bool undefinedIsUnknown)
        {
            if (mapping == null)
            {
                return index;
            }
            if (index < (uint)mapping.Length)
            {
                return mapping[index];
            }
            return undefinedIsUnknown ? Unknown : index;
        }

        /// <summary>
        /// Whether a mapping changes the meaning of an index for a table. A mapping that keeps all
        /// its indexes does so as well if the table is longer: an index beyond the end of the
        /// mapping is <see cref="Unknown"/>, but the table has an entry for it.
        /// </summary>
        /// <param name="mapping">The index in the table for each index, or <c>null</c> to keep
        /// them.</param>
        /// <param name="count">The number of entries in the table.</param>
        public static bool ChangesIndexes(ushort[]? mapping, int count)
        {
            if (mapping == null)
            {
                return false;
            }
            for (int ii = 0; ii < mapping.Length; ii++)
            {
                if (mapping[ii] != ii)
                {
                    return true;
                }
            }
            return mapping.Length < count;
        }

        /// <summary>
        /// Whether a JSON text can have namespace or server indexes. That is so for a string that
        /// looks like a NodeId, an ExpandedNodeId or a QualifiedName with an index and not with a
        /// URI (OPC 10000-6 §5.4.2.10, §5.4.2.11, §5.4.2.14), and for an ExtensionObject with a
        /// binary or an XML body (§5.4.2.16).
        /// </summary>
        /// <param name="json">The text. No indexes are found in a text that is not JSON.</param>
        public static bool MayHaveIndexes(string json)
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = int.MaxValue
            });
            try
            {
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.String && StartsWithIndex(reader.GetString()!) ||
                        reader.TokenType == JsonTokenType.PropertyName &&
                            reader.ValueTextEquals(JsonProperties.UaEncoding))
                    {
                        return true;
                    }
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // malformed: whoever reads the text reports it
            }
            return false;
        }

        private static bool StartsWithIndex(string text)
        {
            if (text.StartsWith("ns=", StringComparison.Ordinal) ||
                text.StartsWith("svr=", StringComparison.Ordinal) ||
                (text.StartsWith("svu=", StringComparison.Ordinal) &&
                    text.IndexOf(";ns=", StringComparison.Ordinal) >= 0))
            {
                return true;
            }
            int digits = 0;
            while (digits < text.Length && text[digits] is >= '0' and <= '9')
            {
                digits++;
            }
            return digits > 0 && digits < text.Length && text[digits] == ':';
        }
    }
}
