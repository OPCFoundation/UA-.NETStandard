// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// The body of an ExtensionObject that was not decoded, because its type is not known, and
    /// whose namespace and server indexes are not those of the context it was received with.
    /// Keeps what is needed to translate them when the body is decoded later.
    /// </summary>
    internal sealed class MappedExtensionObjectBody
    {
        /// <summary>
        /// Creates the body.
        /// </summary>
        /// <param name="body">The binary, XML or JSON body as it was received.</param>
        /// <param name="namespaceMappings">The index in the context for each namespace index in
        /// the body.</param>
        /// <param name="serverMappings">The index in the context for each server index in the
        /// body.</param>
        public MappedExtensionObjectBody(object body, ushort[]? namespaceMappings, ushort[]? serverMappings)
        {
            Body = body;
            NamespaceMappings = namespaceMappings ?? [];
            ServerMappings = serverMappings ?? [];
        }

        /// <summary>
        /// The binary, XML or JSON body as it was received.
        /// </summary>
        public object Body { get; }

        /// <summary>
        /// The index in the context for each namespace index in the body.
        /// </summary>
        public ushort[] NamespaceMappings { get; }

        /// <summary>
        /// The index in the context for each server index in the body.
        /// </summary>
        public ushort[] ServerMappings { get; }

        /// <summary>
        /// Whether the indexes in two bodies mean the same.
        /// </summary>
        /// <param name="left">The indexes of the first body; <c>null</c> for those of the
        /// context.</param>
        /// <param name="right">The indexes of the second body, like <paramref name="left"/>.</param>
        public static bool HaveSameIndexes(MappedExtensionObjectBody? left, MappedExtensionObjectBody? right)
        {
            return ReferenceEquals(left, right) ||
                (left != null &&
                    right != null &&
                    left.NamespaceMappings.AsSpan().SequenceEqual(right.NamespaceMappings) &&
                    left.ServerMappings.AsSpan().SequenceEqual(right.ServerMappings));
        }
    }
}
