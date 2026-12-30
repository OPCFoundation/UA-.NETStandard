// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// How the generator writes the nodes of a model.
    /// </summary>
    public enum NodeStateFormat
    {
        /// <summary>
        /// A table that <c>Opc.Ua.NodeStateTable</c> reads. The default: a
        /// server compiles almost no code to create its address space, which
        /// makes the start faster and the assembly smaller.
        /// </summary>
        Table,

        /// <summary>
        /// One method for each node, which assigns every attribute in code.
        /// The nodes are the same as those of <see cref="Table"/>. Useful to
        /// read or debug what the generator creates.
        /// </summary>
        Code
    }

    /// <summary>
    /// Reads a <see cref="NodeStateFormat"/> from a build property.
    /// </summary>
    public static class NodeStateFormatExtensions
    {
        /// <summary>
        /// Gets the format that <paramref name="value"/> names, or
        /// <see cref="NodeStateFormat.Table"/> if it names none.
        /// </summary>
        public static NodeStateFormat ParseNodeStateFormat(this string? value)
        {
            return string.Equals(value?.Trim(), nameof(NodeStateFormat.Code), StringComparison.OrdinalIgnoreCase)
                ? NodeStateFormat.Code
                : NodeStateFormat.Table;
        }
    }
}
