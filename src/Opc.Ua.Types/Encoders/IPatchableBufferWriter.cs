// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;

namespace Opc.Ua
{
    /// <summary>
    /// A buffer writer that can overwrite bytes it has already written.
    /// </summary>
    /// <remarks>
    /// The <see cref="BinaryEncoder"/> writes the body of an ExtensionObject
    /// behind a placeholder for its length and fills the length in once the
    /// body is written. A buffer writer that cannot go back makes the encoder
    /// encode every such body into a buffer of its own first and copy it.
    /// </remarks>
    internal interface IPatchableBufferWriter : IBufferWriter<byte>
    {
        /// <summary>
        /// Overwrites bytes that were written before.
        /// </summary>
        /// <param name="distance">How many bytes before the end of what is
        /// written so far the bytes start. At least the length of
        /// <paramref name="bytes"/>.</param>
        /// <param name="bytes">The bytes.</param>
        void Patch(int distance, ReadOnlySpan<byte> bytes);
    }
}
