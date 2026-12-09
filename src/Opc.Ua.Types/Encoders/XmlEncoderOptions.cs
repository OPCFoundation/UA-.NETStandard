// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Immutable options of an <see cref="XmlEncoder"/>.
    /// </summary>
    /// <remarks>
    /// The options are passed when the encoder is constructed and cannot change
    /// while it encodes. Use a <c>with</c> expression to derive a modified copy.
    /// </remarks>
    public sealed record class XmlEncoderOptions
    {
        /// <summary>
        /// The default options.
        /// </summary>
        public static XmlEncoderOptions Default { get; } = new();

        /// <summary>
        /// Preserves explicit null and whitespace String values during lossless
        /// value rewriting.
        /// </summary>
        internal bool PreserveStringValues { get; init; }
    }
}
