// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// The body of an ExtensionObject that was not decoded, because its type is not known, and
    /// whose namespace and server indexes are those of the message it was received in. Keeps what
    /// is needed to translate them when the body is decoded later.
    /// </summary>
    internal sealed class MappedExtensionObjectBody
    {
        /// <summary>
        /// Creates the body.
        /// </summary>
        /// <param name="body">The binary, XML or JSON body as it was received.</param>
        /// <param name="namespaceMappings">The index in the context for each namespace index in
        /// the body; <c>null</c> if the body has none.</param>
        /// <param name="serverMappings">The index in the context for each server index in the
        /// body; <c>null</c> if the body has none.</param>
        /// <param name="appendUris">Whether a namespace or server URI in a JSON body that the
        /// context does not know is appended to its tables when the body is decoded.</param>
        public MappedExtensionObjectBody(
            object body,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            bool appendUris)
        {
            Body = body;
            NamespaceMappings = namespaceMappings;
            ServerMappings = serverMappings;
            AppendUris = appendUris;
        }

        /// <summary>
        /// The binary, XML or JSON body as it was received.
        /// </summary>
        public object Body { get; }

        /// <summary>
        /// The index in the context for each namespace index in the body; <c>null</c> if the body
        /// has none.
        /// </summary>
        public ushort[]? NamespaceMappings { get; }

        /// <summary>
        /// The index in the context for each server index in the body; <c>null</c> if the body
        /// has none.
        /// </summary>
        public ushort[]? ServerMappings { get; }

        /// <summary>
        /// Whether a namespace or server URI in a JSON body that the context does not know is
        /// appended to its tables when the body is decoded.
        /// </summary>
        public bool AppendUris { get; }

        /// <summary>
        /// Whether every index means the same in the body and in a context, so that the body can
        /// be used in the context as it is.
        /// </summary>
        /// <param name="context">The context the body was received with. Its tables can have
        /// grown since then.</param>
        public bool HasIndexesOf(IServiceMessageContext context)
        {
            return !IndexMapping.ChangesIndexes(NamespaceMappings, context.NamespaceUris.Count) &&
                !IndexMapping.ChangesIndexes(ServerMappings, context.ServerUris.Count);
        }

        /// <summary>
        /// Whether the indexes in two bodies mean the same.
        /// </summary>
        /// <param name="left">The indexes of the first body; <c>null</c> for those of the
        /// context.</param>
        /// <param name="right">The indexes of the second body, like <paramref name="left"/>.</param>
        /// <remarks>
        /// An index beyond the end of the mappings counts as one of the context. No valid message
        /// has such an index, so bodies do not differ only because a table grew between them.
        /// </remarks>
        public static bool HaveSameIndexes(MappedExtensionObjectBody? left, MappedExtensionObjectBody? right)
        {
            return ReferenceEquals(left, right) ||
                (HaveSameIndexes(left?.NamespaceMappings ?? [], right?.NamespaceMappings ?? []) &&
                    HaveSameIndexes(left?.ServerMappings ?? [], right?.ServerMappings ?? []));
        }

        private static bool HaveSameIndexes(ushort[] left, ushort[] right)
        {
            for (int ii = 0; ii < Math.Max(left.Length, right.Length); ii++)
            {
                if ((ii < left.Length ? left[ii] : ii) != (ii < right.Length ? right[ii] : ii))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
