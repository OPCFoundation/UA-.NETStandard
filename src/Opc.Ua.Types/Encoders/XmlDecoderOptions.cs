// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Immutable options of an <see cref="XmlDecoder"/>.
    /// </summary>
    /// <remarks>
    /// The options are passed when the decoder is constructed and cannot change
    /// while it decodes. Use a <c>with</c> expression to derive a modified copy.
    /// </remarks>
    public sealed record class XmlDecoderOptions
    {
        /// <summary>
        /// The default options.
        /// </summary>
        public static XmlDecoderOptions Default { get; } = new();

        /// <summary>
        /// Reads a String element that holds only whitespace as an empty string.
        /// </summary>
        /// <remarks>
        /// xs:string preserves whitespace (Part 6 5.3.1.5), so by default such an
        /// element decodes to its whitespace. Hand-edited, pretty-printed documents
        /// such as NodeSets write empty values as an element with only layout
        /// whitespace (e.g. an empty Locale); importers of such documents enable
        /// this option to read them as empty strings.
        /// </remarks>
        public bool TreatWhitespaceOnlyStringsAsEmpty { get; init; }

        /// <summary>
        /// Requires semantic decoding without opaque bodies, undeclared indexes
        /// or discarded fields when a caller will re-encode the value.
        /// </summary>
        internal bool RequireCompleteValue { get; init; }

        /// <summary>
        /// Allows opaque bodies during validation when their source tables are unchanged.
        /// </summary>
        internal bool AllowOpaqueValues { get; init; }
    }
}
