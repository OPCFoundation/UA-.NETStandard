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
        /// <param name="context">The context with the tables the mappings are for.</param>
        /// <param name="namespaceMappings">The index in the context for each namespace index in
        /// the body; <c>null</c> if the body has none.</param>
        /// <param name="serverMappings">The index in the context for each server index in the
        /// body; <c>null</c> if the body has none.</param>
        /// <param name="appendUris">Whether a namespace or server URI in a JSON body that the
        /// context does not know is appended to its tables when the body is decoded.</param>
        public MappedExtensionObjectBody(
            object body,
            IServiceMessageContext context,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            bool appendUris)
        {
            Body = body;
            NamespaceMappings = namespaceMappings;
            ServerMappings = serverMappings;
            AppendUris = appendUris;
            // the URIs are shared with the table and not copied for every body
            m_namespaceUris = namespaceMappings == null ? default : context.NamespaceUris.CapturePrefix(out _);
            m_serverUris = serverMappings == null ? default : context.ServerUris.CapturePrefix(out _);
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
        /// Whether every index means the same in the body and in a message, so that the body can
        /// be written as it is.
        /// </summary>
        /// <param name="context">The context of the encoder. It need not be the one the body was
        /// received with, whose tables can have changed since then as well.</param>
        /// <param name="writtenNamespaces">The index in the message for each namespace index in
        /// the context, or <c>null</c> to keep them.</param>
        /// <param name="writtenServers">The index in the message for each server index in the
        /// context, or <c>null</c> to keep them.</param>
        /// <param name="namespaceUris">The namespaces of the message, or <c>null</c> if they are
        /// those of the context or not known.</param>
        /// <param name="serverUris">The servers of the message, like
        /// <paramref name="namespaceUris"/>.</param>
        public bool HasIndexesOf(
            IServiceMessageContext context,
            ushort[]? writtenNamespaces,
            ushort[]? writtenServers,
            StringTable? namespaceUris,
            StringTable? serverUris)
        {
            return TryMapTo(context, out ushort[]? namespaceMappings, out ushort[]? serverMappings) &&
                !IndexMapping.ChangesIndexes(
                    namespaceMappings,
                    writtenNamespaces,
                    GetWrittenCount(context.NamespaceUris, writtenNamespaces, namespaceUris)) &&
                !IndexMapping.ChangesIndexes(
                    serverMappings,
                    writtenServers,
                    GetWrittenCount(context.ServerUris, writtenServers, serverUris));
        }

        /// <summary>
        /// Returns the number of indexes that have a meaning in a message. All can have one if the
        /// table of the message is not known.
        /// </summary>
        private static int GetWrittenCount(StringTable table, ushort[]? written, StringTable? writtenTable)
        {
            return writtenTable?.Count ?? (written == null ? table.Count : int.MaxValue);
        }

        /// <summary>
        /// Returns the body with mappings to the indexes of a context: the body itself if they are
        /// the same, and <c>null</c> if the context does not have a URI that the body can refer to.
        /// </summary>
        /// <param name="context">The context, like that of <see cref="HasIndexesOf"/>.</param>
        public MappedExtensionObjectBody? MapTo(IServiceMessageContext context)
        {
            if (!TryMapTo(context, out ushort[]? namespaceMappings, out ushort[]? serverMappings))
            {
                return null;
            }
            return ReferenceEquals(namespaceMappings, NamespaceMappings) &&
                ReferenceEquals(serverMappings, ServerMappings)
                    ? this
                    : new MappedExtensionObjectBody(
                        Body, context, namespaceMappings, serverMappings, AppendUris);
        }

        /// <summary>
        /// Whether every index means the same in two bodies.
        /// </summary>
        /// <param name="left">The first body; <c>null</c> for one with the indexes of the
        /// context.</param>
        /// <param name="right">The second body, like <paramref name="left"/>.</param>
        /// <remarks>
        /// The indexes in the bodies are not known, so all that a body can have are compared. An
        /// index beyond the end of a mapping is <see cref="IndexMapping.Unknown"/>, but one of a
        /// body without a mapping is that of the context. So bodies also differ if a table grew
        /// between them.
        /// </remarks>
        public static bool HaveSameIndexes(MappedExtensionObjectBody? left, MappedExtensionObjectBody? right)
        {
            if (left == null || right == null)
            {
                return (left ?? right) is null or { NamespaceMappings: null, ServerMappings: null };
            }
            return ReferenceEquals(left, right) ||
                (HaveSameIndexes(
                    left.NamespaceMappings, left.m_namespaceUris, right.NamespaceMappings, right.m_namespaceUris) &&
                    HaveSameIndexes(
                        left.ServerMappings, left.m_serverUris, right.ServerMappings, right.m_serverUris));
        }

        private static bool HaveSameIndexes(
            ushort[]? left,
            ArrayOf<string> leftUris,
            ushort[]? right,
            ArrayOf<string> rightUris)
        {
            if (left == null || right == null)
            {
                return left == right;
            }
            bool isSameTable = AreOfSameTable(leftUris, rightUris);
            if (isSameTable && ReferenceEquals(left, right))
            {
                // the responses with one version of the Server's tables share the mappings
                return true;
            }
            for (int ii = 0; ii < Math.Max(left.Length, right.Length); ii++)
            {
                ushort leftIndex = IndexMapping.Map(left, (ushort)ii, undefinedIsUnknown: true);
                ushort rightIndex = IndexMapping.Map(right, (ushort)ii, undefinedIsUnknown: true);
                string? leftUri = isSameTable ? null : GetUri(leftUris, leftIndex);
                string? rightUri = isSameTable ? null : GetUri(rightUris, rightIndex);
                if (leftUri == null && rightUri == null
                    ? leftIndex != rightIndex
                    : !string.Equals(leftUri, rightUri, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Gets the mappings to the indexes of a context. They are those of the body if they are
        /// the same.
        /// </summary>
        /// <returns><c>false</c> if the context does not have a URI that the body can refer to.</returns>
        private bool TryMapTo(
            IServiceMessageContext context,
            out ushort[]? namespaceMappings,
            out ushort[]? serverMappings)
        {
            namespaceMappings = NamespaceMappings;
            serverMappings = ServerMappings;
            return TryMapTo(context.NamespaceUris, m_namespaceUris, ref namespaceMappings) &&
                TryMapTo(context.ServerUris, m_serverUris, ref serverMappings);
        }

        /// <summary>
        /// Replaces mappings to the indexes of other URIs with those to the indexes of a table.
        /// Keeps the mappings if each of their indexes has the same URI in the table.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <param name="uris">The URIs of the indexes in <paramref name="mappings"/>.</param>
        /// <param name="mappings">The mappings; <c>null</c> if there are none.</param>
        /// <returns><c>false</c> if the table does not have one of the URIs.</returns>
        private static bool TryMapTo(StringTable table, ArrayOf<string> uris, ref ushort[]? mappings)
        {
            if (mappings == null)
            {
                return true;
            }
            ArrayOf<string> current = table.CapturePrefix(out _);
            if (AreOfSameTable(uris, current))
            {
                return true;
            }
            ushort[]? changed = null;
            for (int ii = 0; ii < mappings.Length; ii++)
            {
                ushort index = mappings[ii];
                string? uri = GetUri(uris, index);
                if (string.Equals(uri, GetUri(current, index), StringComparison.Ordinal))
                {
                    continue;
                }
                int newIndex = string.IsNullOrEmpty(uri) ? -1 : table.GetIndex(uri!);
                if (newIndex < 0)
                {
                    return false;
                }
                changed ??= (ushort[])mappings.Clone();
                changed[ii] = (ushort)newIndex;
            }
            mappings = changed ?? mappings;
            return true;
        }

        /// <summary>
        /// Whether the URIs were taken from one table that only got others in between. It keeps
        /// them in the same memory then, unless it had to move them.
        /// </summary>
        private static bool AreOfSameTable(ArrayOf<string> left, ArrayOf<string> right)
        {
            return left.Count > 0 && right.Count > 0 && left.Span[..1] == right.Span[..1];
        }

        /// <summary>
        /// Returns the URI of an index; <c>null</c> for index 0, which is OPC UA or the server itself
        /// in every table, and for an index the table does not have.
        /// </summary>
        private static string? GetUri(ArrayOf<string> uris, ushort index)
        {
            return index != 0 && index < uris.Count ? uris[index] : null;
        }

        private readonly ArrayOf<string> m_namespaceUris;
        private readonly ArrayOf<string> m_serverUris;
    }
}
