// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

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
    }
}
