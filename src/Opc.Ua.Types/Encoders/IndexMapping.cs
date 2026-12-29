// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text;
using System.Text.Json;
using Opc.Ua.Types;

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
        /// Creates a mapping that keeps the indexes of a table. Those beyond its end are
        /// <see cref="Unknown"/>, also if the table grows meanwhile.
        /// </summary>
        /// <param name="count">The number of entries in the table.</param>
        public static ushort[] CreateIdentity(int count)
        {
            ushort[] mapping = new ushort[count];
            for (int ii = 0; ii < mapping.Length; ii++)
            {
                mapping[ii] = (ushort)ii;
            }
            return mapping;
        }

        /// <summary>
        /// Refuses the body of an ExtensionObject that stays encoded, if a mapping changes an
        /// index: the indexes in the body would be those of other namespaces and servers.
        /// </summary>
        /// <param name="typeId">The type id of the ExtensionObject.</param>
        /// <param name="context">The context with the tables the mappings are for.</param>
        /// <param name="namespaceMappings">The new index for each namespace index.</param>
        /// <param name="serverMappings">The new index for each server index.</param>
        /// <exception cref="ServiceResultException"> with
        /// <see cref="StatusCodes.BadDataTypeIdUnknown"/> if an index changes.</exception>
        public static void CheckEncodedBody(
            ExpandedNodeId typeId,
            IServiceMessageContext context,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings)
        {
            if (ChangesIndexes(context, namespaceMappings, serverMappings))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDataTypeIdUnknown,
                    "The namespace and server indexes in the body of the ExtensionObject '{0}' cannot be " +
                    "translated, because the body cannot be decoded.",
                    typeId);
            }
        }

        /// <summary>
        /// Whether a mapping changes the meaning of a namespace or server index for a context.
        /// </summary>
        /// <param name="context">The context with the tables the mappings are for.</param>
        /// <param name="namespaceMappings">The new index for each namespace index.</param>
        /// <param name="serverMappings">The new index for each server index.</param>
        public static bool ChangesIndexes(
            IServiceMessageContext context,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings)
        {
            return ChangesIndexes(namespaceMappings, context.NamespaceUris.Count) ||
                ChangesIndexes(serverMappings, context.ServerUris.Count);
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
        /// Whether an index in a body means something else in a message, whose indexes can be those
        /// of other tables than the ones of the context.
        /// </summary>
        /// <param name="mapping">The index in the table of the context for each index in the body,
        /// or <c>null</c> to keep them.</param>
        /// <param name="count">The number of entries in the table of the context.</param>
        /// <param name="written">The index in the message for each index in the table of the
        /// context, or <c>null</c> to keep them.</param>
        public static bool ChangesIndexes(ushort[]? mapping, int count, ushort[]? written)
        {
            if (written == null)
            {
                return ChangesIndexes(mapping, count);
            }
            if (mapping == null)
            {
                return ChangesIndexes(written, written.Length);
            }
            for (int ii = 0; ii < mapping.Length; ii++)
            {
                if (Map(written, mapping[ii], undefinedIsUnknown: false) != ii)
                {
                    return true;
                }
            }
            foreach (ushort index in written)
            {
                if (index != Unknown && index >= mapping.Length)
                {
                    // an index that the body cannot use has an entry in the message
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Whether a JSON text can have namespace or server indexes. That is so for a string that
        /// looks like a NodeId, an ExpandedNodeId or a QualifiedName with an index and not with a
        /// URI (OPC 10000-6 §5.4.2.10, §5.4.2.11, §5.4.2.14), and for an ExtensionObject with a
        /// binary or an XML body (§5.4.2.16).
        /// </summary>
        /// <param name="json">The text. No indexes are found in a text that is not JSON.</param>
        /// <param name="skipTypeId">Whether the text is an ExtensionObject whose own UaTypeId does
        /// not count.</param>
        public static bool MayHaveIndexes(string json, bool skipTypeId = false)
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
                    if (reader.TokenType == JsonTokenType.String && StartsWithIndex(reader.GetString()!))
                    {
                        return true;
                    }
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        continue;
                    }
                    if (reader.ValueTextEquals(JsonProperties.UaEncoding))
                    {
                        // 0 and 3 are a JSON body, whose fields are in the text
                        if (!reader.Read() ||
                            reader.TokenType != JsonTokenType.Number ||
                            !reader.TryGetByte(out byte encoding) ||
                            encoding is not (0 or 3))
                        {
                            return true;
                        }
                    }
                    else if (skipTypeId &&
                        reader.CurrentDepth == 1 &&
                        reader.ValueTextEquals(JsonProperties.UaTypeId))
                    {
                        // skips the text; the fields of another value are read next
                        reader.Read();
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
