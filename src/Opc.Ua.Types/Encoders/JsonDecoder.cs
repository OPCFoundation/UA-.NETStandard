// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Parse json into opc ua types
    /// </summary>
    public sealed class JsonDecoder : IDecoder
    {
        /// <summary>
        /// Root element
        /// </summary>
        public JsonElement Root => m_document.RootElement;

        /// <summary>
        /// Create decoder over utf8json buffer
        /// </summary>
        public JsonDecoder(
            in ReadOnlySequence<byte> utf8Json,
            IServiceMessageContext context,
            JsonDecoderOptions? options = null)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_options = options ?? new JsonDecoderOptions();
            m_logger = context.Telemetry.CreateLogger<JsonDecoder>();
            m_inputLength = utf8Json.Length;
            try
            {
                m_document = JsonDocument.Parse(
                    utf8Json,
                    ParseOptions(Context.MaxEncodingNestingLevels));
                CheckDuplicateProperties(m_document);
                m_stack.Push(m_document.RootElement);
            }
            catch (Exception ex)
            {
                HandleParsingError(ex);
            }
        }

        /// <summary>
        /// Create decoder with a stream
        /// </summary>
        public JsonDecoder(
            Stream stream,
            IServiceMessageContext context,
            JsonDecoderOptions? options = null)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_options = options ?? new JsonDecoderOptions();
            m_logger = context.Telemetry.CreateLogger<JsonDecoder>();
            try
            {
                m_document = JsonDocument.Parse(
                    stream,
                    ParseOptions(Context.MaxEncodingNestingLevels));
                m_inputLength = stream.CanSeek ? stream.Position : 0;
                CheckDuplicateProperties(m_document);
                m_stack.Push(m_document.RootElement);
            }
            catch (Exception ex)
            {
                HandleParsingError(ex);
            }
        }

        /// <summary>
        /// Create decoder from json string
        /// </summary>
        public JsonDecoder(
            string json,
            IServiceMessageContext context,
            JsonDecoderOptions? options = null)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_options = options ?? new JsonDecoderOptions();
            m_logger = context.Telemetry.CreateLogger<JsonDecoder>();
            try
            {
                m_document = JsonDocument.Parse(
                    json,
                    ParseOptions(Context.MaxEncodingNestingLevels));
                m_inputLength = json.Length;
                CheckDuplicateProperties(m_document);
                m_stack.Push(m_document.RootElement);
            }
            catch (Exception ex)
            {
                HandleParsingError(ex);
            }
        }

        /// <summary>
        /// Create decoder over an already parsed json document.
        /// </summary>
        /// <remarks>
        /// The assumption is that the parsing already checked the
        /// desired nesting limits and that the document is well
        /// formed.
        /// </remarks>
        internal JsonDecoder(
            JsonDocument document,
            IServiceMessageContext context,
            JsonDecoderOptions? options = null)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_options = options ?? new JsonDecoderOptions();
            m_logger = context.Telemetry.CreateLogger<JsonDecoder>();
            m_document = document;
            m_stack.Push(m_document.RootElement);
        }

        /// <inheritdoc/>
        public EncodingType EncodingType => EncodingType.Json;

        /// <inheritdoc/>
        public IServiceMessageContext Context { get; }

        private uint NestingLevel => m_outerDepth + (uint)m_stack.Count;

        /// <inheritdoc/>
        public void Dispose()
        {
            if (!m_disposed)
            {
                Close();
            }
        }

        /// <inheritdoc/>
        public void Close()
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException("Decoder already disposed.");
            }
            m_document.Dispose();
            m_disposed = true;
        }

        /// <inheritdoc/>
        public void PushNamespace(string namespaceUri)
        {
        }

        /// <inheritdoc/>
        public void PopNamespace()
        {
        }

        /// <inheritdoc/>
        public void SetMappingTables(NamespaceTable? namespaceUris, StringTable? serverUris)
        {
            m_namespaceMappings = null;

            if (namespaceUris != null && Context.NamespaceUris != null)
            {
                ushort[] namespaceMappings = new ushort[namespaceUris.Count];

                for (uint ii = 0; ii < namespaceUris.Count; ii++)
                {
                    string? uri = namespaceUris.GetString(ii);

                    if (m_options.UpdateNamespaceTable)
                    {
                        namespaceMappings[ii] =
                            Context.NamespaceUris.GetIndexOrAppend(uri!);
                    }
                    else
                    {
                        int index =
                            Context.NamespaceUris.GetIndex(namespaceUris.GetString(ii)!);
                        namespaceMappings[ii] =
                            index >= 0 ? (ushort)index : ushort.MaxValue;
                    }
                }

                m_namespaceMappings = namespaceMappings;
            }

            m_serverMappings = null;
            m_undefinedIndexesAreUnknown = false;
            m_keepsMappingsWithBodies = false;

            if (serverUris != null && Context.ServerUris != null)
            {
                ushort[] serverMappings = new ushort[serverUris.Count];

                for (uint ii = 0; ii < serverUris.Count; ii++)
                {
                    string? uri = serverUris.GetString(ii);

                    if (m_options.UpdateNamespaceTable)
                    {
                        serverMappings[ii] =
                            Context.ServerUris.GetIndexOrAppend(uri!);
                    }
                    else
                    {
                        int index =
                            Context.ServerUris.GetIndex(serverUris.GetString(ii)!);
                        serverMappings[ii] =
                            index >= 0 ? (ushort)index : ushort.MaxValue;
                    }
                }

                m_serverMappings = serverMappings;
            }
        }

        /// <summary>
        /// Decodes a message from a buffer.
        /// </summary>
        /// <typeparam name="T">The type of the message to read</typeparam>
        public static T DecodeMessage<T>(
            byte[] buffer,
            IServiceMessageContext context) where T : IEncodeable
        {
            return DecodeMessage<T>(new ReadOnlySequence<byte>(buffer), context);
        }

        /// <summary>
        /// Decodes a message from a buffer.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="context"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <typeparam name="T">The type of the message to read</typeparam>
        public static T DecodeMessage<T>(
            ReadOnlySequence<byte> buffer,
            IServiceMessageContext context) where T : IEncodeable
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            // check that the max message size was not exceeded.
            if (context.MaxMessageSize > 0 &&
                context.MaxMessageSize < buffer.Length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    context.MaxMessageSize,
                    buffer.Length);
            }

            using var decoder = new JsonDecoder(buffer, context);
            return decoder.DecodeMessage<T>();
        }

        /// <summary>
        /// Decodes a message from a buffer that may be one of the messages
        /// <paramref name="createMessage"/> creates.
        /// </summary>
        /// <typeparam name="T">The type of the message to read</typeparam>
        /// <param name="buffer">The UTF-8 encoded message.</param>
        /// <param name="context">The message context.</param>
        /// <param name="createMessage">Returns the instance to decode a message with the
        /// type id into, or <c>null</c> to use the type the factory knows.</param>
        /// <exception cref="ServiceResultException"></exception>
        internal static T DecodeMessage<T>(
            byte[] buffer,
            IServiceMessageContext context,
            Func<NodeId, IEncodeable?> createMessage) where T : IEncodeable
        {
            // check that the max message size was not exceeded.
            if (context.MaxMessageSize > 0 &&
                context.MaxMessageSize < buffer.Length)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    context.MaxMessageSize,
                    buffer.Length);
            }

            using var decoder = new JsonDecoder(new ReadOnlySequence<byte>(buffer), context);
            if (decoder.TryGetMessageFromElement(decoder.Root, createMessage, out T value))
            {
                return value;
            }
            return decoder.DefaultOrThrow(value, null);
        }

        /// <summary>
        /// Sets already resolved mappings of the namespace and server indexes. An index
        /// beyond the end of its mapping becomes <see cref="IndexMapping.Unknown"/>.
        /// </summary>
        /// <param name="namespaceMappings">The namespace index for each index in the data;
        /// <c>null</c> if it has none.</param>
        /// <param name="serverMappings">The server index for each index in the data; <c>null</c> if
        /// it has none.</param>
        /// <param name="keepWithBodies">Whether an ExtensionObject whose body is not decoded keeps
        /// the mappings. Its body can be decoded later then, but it cannot be encoded before its
        /// type is known, unless its indexes are those of the context.</param>
        internal void SetIndexMappings(
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            bool keepWithBodies = false)
        {
            m_namespaceMappings = namespaceMappings;
            m_serverMappings = serverMappings;
            m_undefinedIndexesAreUnknown = true;
            m_keepsMappingsWithBodies = keepWithBodies;
        }

        /// <inheritdoc/>
        public T DecodeMessage<T>() where T : IEncodeable
        {
            if (TryGetMessageFromElement(Root, out T value))
            {
                return value;
            }
            return DefaultOrThrow(value, null);
        }

        /// <inheritdoc/>
        public bool ReadBoolean(string? fieldName)
        {
            if (TryGetBooleanFromElement(
                GetPropertyElement(fieldName),
                out bool value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<bool> ReadBooleanArray(string? fieldName)
        {
            if (TryGetBooleanArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<bool> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public byte ReadByte(string? fieldName)
        {
            if (TryGetByteFromElement(
                GetPropertyElement(fieldName),
                out byte value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<byte> ReadByteArray(string? fieldName)
        {
            if (TryGetByteArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<byte> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public ByteString ReadByteString(string? fieldName)
        {
            if (TryGetByteStringFromElement(
                GetPropertyElement(fieldName),
                out ByteString value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<ByteString> ReadByteStringArray(string? fieldName)
        {
            if (TryGetByteStringArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<ByteString> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public DataValue ReadDataValue(string? fieldName)
        {
            if (TryGetDataValueFromElement(
                GetPropertyElement(fieldName),
                out DataValue value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<DataValue> ReadDataValueArray(string? fieldName)
        {
            if (TryGetDataValueArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<DataValue> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public DateTimeUtc ReadDateTime(string? fieldName)
        {
            if (TryGetDateTimeFromElement(
                GetPropertyElement(fieldName),
                out DateTimeUtc value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<DateTimeUtc> ReadDateTimeArray(string? fieldName)
        {
            if (TryGetDateTimeArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<DateTimeUtc> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public DiagnosticInfo? ReadDiagnosticInfo(string? fieldName)
        {
            if (TryGetDiagnosticInfoFromElement(
                GetPropertyElement(fieldName),
                out DiagnosticInfo? value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<DiagnosticInfo?> ReadDiagnosticInfoArray(string? fieldName)
        {
            if (TryGetDiagnosticInfoArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<DiagnosticInfo?> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public double ReadDouble(string? fieldName)
        {
            if (TryGetDoubleFromElement(
                GetPropertyElement(fieldName),
                out double value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<double> ReadDoubleArray(string? fieldName)
        {
            if (TryGetDoubleArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<double> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public T ReadEnumerated<T>(string? fieldName) where T : struct, Enum
        {
            if (TryGetEnumerationFromElement(
                GetPropertyElement(fieldName),
                out T value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<T> ReadEnumeratedArray<T>(string? fieldName)
            where T : struct, Enum
        {
            if (TryGetEnumerationArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<T> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public EnumValue ReadEnumerated(string? fieldName)
        {
            if (TryGetEnumerationFromElement(
                GetPropertyElement(fieldName),
                out EnumValue value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<EnumValue> ReadEnumeratedArray(string? fieldName)
        {
            if (TryGetEnumerationArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<EnumValue> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public ExpandedNodeId ReadExpandedNodeId(string? fieldName)
        {
            if (TryGetExpandedNodeIdFromElement(
                GetPropertyElement(fieldName),
                out ExpandedNodeId value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<ExpandedNodeId> ReadExpandedNodeIdArray(string? fieldName)
        {
            if (TryGetExpandedNodeIdArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<ExpandedNodeId> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public ExtensionObject ReadExtensionObject(string? fieldName)
        {
            if (TryGetExtensionObjectFromElement(
                GetPropertyElement(fieldName),
                out ExtensionObject value,
                fieldName, inVariant: false))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<ExtensionObject> ReadExtensionObjectArray(string? fieldName)
        {
            if (TryGetExtensionObjectArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<ExtensionObject> values,
                fieldName, inVariant: false))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public float ReadFloat(string? fieldName)
        {
            if (TryGetFloatFromElement(
                GetPropertyElement(fieldName),
                out float value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<float> ReadFloatArray(string? fieldName)
        {
            if (TryGetFloatArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<float> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public Uuid ReadGuid(string? fieldName)
        {
            if (TryGetGuidFromElement(
                GetPropertyElement(fieldName),
                out Uuid value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<Uuid> ReadGuidArray(string? fieldName)
        {
            if (TryGetGuidArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<Uuid> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public short ReadInt16(string? fieldName)
        {
            if (TryGetInt16FromElement(
                GetPropertyElement(fieldName),
                out short value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<short> ReadInt16Array(string? fieldName)
        {
            if (TryGetInt16ArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<short> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public int ReadInt32(string? fieldName)
        {
            if (TryGetInt32FromElement(
                GetPropertyElement(fieldName),
                out int value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<int> ReadInt32Array(string? fieldName)
        {
            if (TryGetInt32ArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<int> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public long ReadInt64(string? fieldName)
        {
            if (TryGetInt64FromElement(
                GetPropertyElement(fieldName),
                out long value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<long> ReadInt64Array(string? fieldName)
        {
            if (TryGetInt64ArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<long> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public LocalizedText ReadLocalizedText(string? fieldName)
        {
            if (TryGetLocalizedTextFromElement(
                GetPropertyElement(fieldName),
                out LocalizedText value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<LocalizedText> ReadLocalizedTextArray(string? fieldName)
        {
            if (TryGetLocalizedTextArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<LocalizedText> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public NodeId ReadNodeId(string? fieldName)
        {
            if (TryGetNodeIdFromElement(
                GetPropertyElement(fieldName),
                out NodeId value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<NodeId> ReadNodeIdArray(string? fieldName)
        {
            if (TryGetNodeIdArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<NodeId> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public QualifiedName ReadQualifiedName(string? fieldName)
        {
            if (TryGetQualifiedNameFromElement(
                GetPropertyElement(fieldName),
                out QualifiedName value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<QualifiedName> ReadQualifiedNameArray(string? fieldName)
        {
            if (TryGetQualifiedNameArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<QualifiedName> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public sbyte ReadSByte(string? fieldName)
        {
            if (TryGetSByteFromElement(
                GetPropertyElement(fieldName),
                out sbyte value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<sbyte> ReadSByteArray(string? fieldName)
        {
            if (TryGetSByteArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<sbyte> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public StatusCode ReadStatusCode(string? fieldName)
        {
            if (TryGetStatusCodeFromElement(
                GetPropertyElement(fieldName),
                out StatusCode value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<StatusCode> ReadStatusCodeArray(string? fieldName)
        {
            if (TryGetStatusCodeArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<StatusCode> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public string? ReadString(string? fieldName)
        {
            if (TryGetStringFromElement(
                GetPropertyElement(fieldName),
                out string? value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<string?> ReadStringArray(string? fieldName)
        {
            if (TryGetStringArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<string?> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public T ReadEncodeable<T>(string? fieldName, ExpandedNodeId encodeableTypeId)
            where T : IEncodeable
        {
            if (TryGetEncodeableFromElement(
                GetPropertyElement(fieldName),
                encodeableTypeId,
                out T value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public T ReadEncodeable<T>(string? fieldName)
            where T : IEncodeable, new()
        {
            if (TryGetEncodeableFromElement(
                GetPropertyElement(fieldName),
                out T value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public T ReadEncodeableAsExtensionObject<T>(string? fieldName)
            where T : IEncodeable
        {
            if (TryGetEncodeableAsExtensionObjectFromElement(
                GetPropertyElement(fieldName),
                fieldName,
                out T value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<T> ReadEncodeableArrayAsExtensionObjects<T>(string? fieldName)
            where T : IEncodeable
        {
            if (TryGetEncodeableAsExtensionObjectArrayFromElement(
                GetPropertyElement(fieldName),
                fieldName,
                out ArrayOf<T> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<T> ReadEncodeableArray<T>(string? fieldName,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            if (TryGetEncodeableArrayFromElement(
                GetPropertyElement(fieldName),
                encodeableTypeId,
                out ArrayOf<T> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<T> ReadEncodeableArray<T>(string? fieldName)
            where T : IEncodeable, new()
        {
            if (TryGetEncodeableArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<T> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public MatrixOf<T> ReadEncodeableMatrix<T>(string? fieldName,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            if (TryGetEncodeableMatrixFromElement(
                GetPropertyElement(fieldName),
                encodeableTypeId,
                out MatrixOf<T> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public MatrixOf<T> ReadEncodeableMatrix<T>(string? fieldName)
            where T : IEncodeable, new()
        {
            if (TryGetEncodeableMatrixFromElement(
                GetPropertyElement(fieldName),
                out MatrixOf<T> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public ushort ReadUInt16(string? fieldName)
        {
            if (TryGetUInt16FromElement(
                GetPropertyElement(fieldName),
                out ushort value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<ushort> ReadUInt16Array(string? fieldName)
        {
            if (TryGetUInt16ArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<ushort> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public uint ReadUInt32(string? fieldName)
        {
            if (TryGetUInt32FromElement(
                GetPropertyElement(fieldName),
                out uint value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<uint> ReadUInt32Array(string? fieldName)
        {
            if (TryGetUInt32ArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<uint> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public ulong ReadUInt64(string? fieldName)
        {
            if (TryGetUInt64FromElement(
                GetPropertyElement(fieldName),
                out ulong value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<ulong> ReadUInt64Array(string? fieldName)
        {
            if (TryGetUInt64ArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<ulong> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public Variant ReadVariant(string? fieldName)
        {
            if (TryGetVariantFromElement(
                GetPropertyElement(fieldName),
                out Variant value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<Variant> ReadVariantArray(string? fieldName)
        {
            if (TryGetVariantArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<Variant> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public Variant ReadVariantValue(string? fieldName, TypeInfo typeInfo)
        {
            if (TryGetVariantValueFromElement(
                GetPropertyElement(fieldName),
                typeInfo,
                true,
                out Variant value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public XmlElement ReadXmlElement(string? fieldName)
        {
            if (TryGetXmlElementFromElement(
                GetPropertyElement(fieldName),
                out XmlElement value))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public ArrayOf<XmlElement> ReadXmlElementArray(string? fieldName)
        {
            if (TryGetXmlElementArrayFromElement(
                GetPropertyElement(fieldName),
                out ArrayOf<XmlElement> values))
            {
                return values;
            }
            return DefaultOrThrow(values, fieldName);
        }

        /// <inheritdoc/>
        public uint ReadEncodingMask(IList<string> masks)
        {
            if (TryGetEncodingMaskFromElement(
                m_stack.Peek(),
                out uint value,
                masks))
            {
                return value;
            }
            return DefaultOrThrow(value, null);
        }

        /// <inheritdoc/>
        public uint ReadSwitchField(IList<string> switches, out string? fieldName)
        {
            if (TryGetSwitchFieldFromElement(
                m_stack.Peek(),
                out fieldName,
                out uint value,
                switches))
            {
                return value;
            }
            return DefaultOrThrow(value, fieldName);
        }

        /// <inheritdoc/>
        public bool HasField(string fieldName)
        {
            if (string.IsNullOrEmpty(fieldName) || m_stack.Count == 0)
            {
                return true;
            }

            JsonElement top = m_stack.Peek();
            return top.ValueKind == JsonValueKind.Object &&
                top.TryGetProperty(fieldName, out _);
        }

        /// <summary>
        /// Get boolean from element
        /// </summary>
        private bool TryGetBooleanFromElement(JsonElement element, out bool value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.True or JsonValueKind.False:
                    value = element.ValueKind == JsonValueKind.True;
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get boolean values from element
        /// </summary>
        private bool TryGetBooleanArrayFromElement(
            JsonElement element,
            out ArrayOf<bool> values)
        {
            if (TryGetArrayElements(
                element,
                out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                bool[] result = new bool[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetBooleanFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get byte from element
        /// </summary>
        private bool TryGetByteFromElement(
            JsonElement element,
            out byte value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Number:
                    return element.TryGetByte(out value);
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get byte values from element
        /// </summary>
        private bool TryGetByteArrayFromElement(
            JsonElement element,
            out ArrayOf<byte> values)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    values = default;
                    return true;
                case JsonValueKind.String:
                    if (element.TryGetBytesFromBase64(out byte[]? base64))
                    {
                        // TryGetArrayElements is the choke point for
                        // MaxArrayLength, and this branch never goes through it.
                        CheckArrayLength(base64.Length);
                        values = base64;
                        return true;
                    }
                    break;
                case JsonValueKind.Array:
                    // Part 6 5.4.5: a nested JSON array is not a valid array
                    // element, so TryGetArrayElements rejects it.
                    if (!TryGetArrayElements(
                        element,
                        out ArrayOf<JsonElement> elements))
                    {
                        values = default;
                        return false;
                    }
                    byte[] bytes = new byte[elements.Count];
                    for (int i = 0; i < elements.Count; i++)
                    {
                        if (!TryGetByteFromElement(elements[i], out bytes[i]))
                        {
                            values = default;
                            return false;
                        }
                    }
                    values = bytes;
                    return true;
                case JsonValueKind.Number:
                    if (TryGetByteFromElement(element, out byte b))
                    {
                        values = [b];
                        return true;
                    }
                    break;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get byte string from element
        /// </summary>
        private bool TryGetByteStringFromElement(
            JsonElement element,
            out ByteString value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.String:
                    if (!element.TryGetBytesFromBase64(out byte[]? result))
                    {
                        value = default;
                        return false;
                    }
                    CheckByteStringLength(result.Length);
                    value = ByteString.From(result);
                    return true;
                case JsonValueKind.Array:
                    if (!TryGetByteArrayFromElement(
                        element,
                        out ArrayOf<byte> array))
                    {
                        value = default;
                        return false;
                    }
                    // The array spelling of a byte string still has to honour
                    // MaxByteStringLength, like the base64 spelling above.
                    CheckByteStringLength(array.Count);
                    value = ByteString.From(array.Span);
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get byte string values from element
        /// </summary>
        private bool TryGetByteStringArrayFromElement(
            JsonElement element,
            out ArrayOf<ByteString> values)
        {
            if (TryGetArrayElements(
                element,
                out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new ByteString[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetByteStringFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get data value from element
        /// </summary>
        private bool TryGetDataValueFromElement(
            JsonElement element,
            out DataValue value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Object:
                    EncodingLimits.EnsureSufficientStack();
                    // The DataValue is an encoded variant with extra fields in essence.
                    // https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.2.18
                    // Read the UaType, Value and optional dimension here and then read
                    // the rest of the fields after pushing the element to the stack.
                    if (!TryGetVariantFromElement(element, out Variant variant))
                    {
                        value = default;
                        return false;
                    }
                    m_stack.Push(element);
                    try
                    {
                        JsonElement statusCodeElement =
                            GetPropertyElement(JsonProperties.Status);
                        JsonElement sourceTimesstampElement =
                            GetPropertyElement(JsonProperties.SourceTimestamp);
                        JsonElement serverTimestampElement =
                            GetPropertyElement(JsonProperties.ServerTimestamp);

                        if (!TryGetStatusCodeFromElement(
                                statusCodeElement,
                                out StatusCode statusCode) ||
                            !TryGetDateTimeFromElement(
                                sourceTimesstampElement,
                                out DateTimeUtc sourceTimestamp) ||
                            !TryGetDateTimeFromElement(
                                serverTimestampElement,
                                out DateTimeUtc serverTimestamp))
                        {
                            value = default;
                            return false;
                        }

                        ushort sourcePicoseconds;
                        if (m_options.ParseStrict &&
                            sourceTimesstampElement.ValueKind == JsonValueKind.Undefined)
                        {
                            // Pico seconds only allowed if source timestamp is present
                            sourcePicoseconds = 0;
                        }
                        else if (!TryGetUInt16FromElement(
                            GetPropertyElement(JsonProperties.SourcePicoseconds),
                            out sourcePicoseconds))
                        {
                            value = default;
                            return false;
                        }
                        ushort serverPicoseconds;
                        if (m_options.ParseStrict &&
                            serverTimestampElement.ValueKind == JsonValueKind.Undefined)
                        {
                            // Pico seconds only allowed if server timestamp is present
                            serverPicoseconds = 0;
                        }
                        else if (!TryGetUInt16FromElement(
                            GetPropertyElement(JsonProperties.ServerPicoseconds),
                            out serverPicoseconds))
                        {
                            value = default;
                            return false;
                        }
                        value = new DataValue(
                            variant,
                            statusCode,
                            sourceTimestamp,
                            serverTimestamp,
                            sourcePicoseconds,
                            serverPicoseconds);
                        return true;
                    }
                    finally
                    {
                        m_stack.Pop();
                    }
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get data values from element
        /// </summary>
        private bool TryGetDataValueArrayFromElement(
            JsonElement element,
            out ArrayOf<DataValue> values)
        {
            if (TryGetArrayElements(
                element,
                out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new DataValue[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetDataValueFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get date time from json element
        /// </summary>
        private bool TryGetDateTimeFromElement(
            JsonElement element,
            out DateTimeUtc value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = DateTimeUtc.MinValue;
                    return true;
                case JsonValueKind.String when element.TryGetDateTime(out DateTime dt):
                    // DateTime values are UTC on the wire (Part 6 5.1.4). A value
                    // without an offset must not be interpreted in the host's
                    // local time zone, so treat it as UTC.
                    if (dt.Kind == DateTimeKind.Unspecified)
                    {
                        dt = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                    }
                    value = dt;
                    return true;
                default:
                    value = DateTimeUtc.MinValue;
                    return false;
            }
        }

        /// <summary>
        /// Get date time values from element
        /// </summary>
        private bool TryGetDateTimeArrayFromElement(
            JsonElement element,
            out ArrayOf<DateTimeUtc> values)
        {
            if (TryGetArrayElements(
                element,
                out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new DateTimeUtc[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetDateTimeFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get diagnostic info from element
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool TryGetDiagnosticInfoFromElement(
            JsonElement element,
            out DiagnosticInfo? value,
            int depth = 0)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Object:
                    EncodingLimits.EnsureSufficientStack();
                    if (depth > DiagnosticInfo.MaxInnerDepth)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadEncodingLimitsExceeded,
                            "Maximum nesting level of InnerDiagnosticInfo was exceeded");
                    }
                    m_stack.Push(element);
                    try
                    {
                        JsonElement elem = GetPropertyElement(JsonProperties.SymbolicId);
                        int symbolicId;
                        if (elem.ValueKind == JsonValueKind.Undefined)
                        {
                            symbolicId = -1;
                        }
                        else if (!TryGetDiagnosticInfoIndexFromElement(elem, out symbolicId))
                        {
                            goto default;
                        }
                        int namespaceUri;
                        elem = GetPropertyElement(JsonProperties.NamespaceUri);
                        if (elem.ValueKind == JsonValueKind.Undefined)
                        {
                            namespaceUri = -1;
                        }
                        else if (!TryGetDiagnosticInfoIndexFromElement(elem, out namespaceUri))
                        {
                            goto default;
                        }
                        int locale;
                        elem = GetPropertyElement(JsonProperties.Locale);
                        if (elem.ValueKind == JsonValueKind.Undefined)
                        {
                            locale = -1;
                        }
                        else if (!TryGetDiagnosticInfoIndexFromElement(elem, out locale))
                        {
                            goto default;
                        }
                        int localizedText;
                        elem = GetPropertyElement(JsonProperties.LocalizedText);
                        if (elem.ValueKind == JsonValueKind.Undefined)
                        {
                            localizedText = -1;
                        }
                        else if (!TryGetDiagnosticInfoIndexFromElement(elem, out localizedText))
                        {
                            goto default;
                        }
                        if (!TryGetStringFromElement(
                                GetPropertyElement(JsonProperties.AdditionalInfo),
                                out string? additionalInfo) ||
                            !TryGetStatusCodeFromElement(
                                GetPropertyElement(JsonProperties.InnerStatusCode),
                                out StatusCode innerStatusCode) ||
                            !TryGetDiagnosticInfoFromElement(
                                GetPropertyElement(JsonProperties.InnerDiagnosticInfo),
                                out DiagnosticInfo? innerDiagnosticInfo,
                                ++depth))
                        {
                            goto default;
                        }
                        value = new DiagnosticInfo
                        {
                            SymbolicId = symbolicId,
                            NamespaceUri = namespaceUri,
                            Locale = locale,
                            LocalizedText = localizedText,
                            AdditionalInfo = additionalInfo,
                            InnerStatusCode = innerStatusCode,
                            InnerDiagnosticInfo = innerDiagnosticInfo
                        };
                        return true;
                    }
                    finally
                    {
                        m_stack.Pop();
                    }
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get diagnostic info values from element
        /// </summary>
        private bool TryGetDiagnosticInfoArrayFromElement(JsonElement element,
            out ArrayOf<DiagnosticInfo?> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new DiagnosticInfo?[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetDiagnosticInfoFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get double from element
        /// </summary>
        private bool TryGetDoubleFromElement(JsonElement element, out double value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.String when TryGetStringFromElement(
                    element,
                    out string? stringEncoded):
                    return TryGetSpecialFloatingPoint(stringEncoded, out value);
                case JsonValueKind.Number when element.TryGetDouble(out value):
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Part 6 5.4.2.4: normal Float and Double values are JSON numbers, only
        /// the special values are the JSON strings "Infinity", "-Infinity" and
        /// "NaN". Numeric strings are not a valid encoding.
        /// </summary>
        private static bool TryGetSpecialFloatingPoint(string? text, out double value)
        {
            switch (text)
            {
                case "Infinity":
                    value = double.PositiveInfinity;
                    return true;
                case "-Infinity":
                    value = double.NegativeInfinity;
                    return true;
                case "NaN":
                    value = double.NaN;
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get double values from element
        /// </summary>
        private bool TryGetDoubleArrayFromElement(JsonElement element,
            out ArrayOf<double> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                double[] result = new double[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetDoubleFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get enumeration from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private bool TryGetEnumerationFromElement<T>(JsonElement element, out T value)
            where T : struct, Enum
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.String:
                    string? text = element.GetString();
                    if (text == null)
                    {
                        value = default;
                        return false;
                    }
                    // Verbose encoding
                    // https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.4.1.2
                    int split = text.LastIndexOf('_', StringComparison.Ordinal);
                    string? symbol = text;
                    if (split >= 0)
                    {
                        symbol = text[..split];
                        text = text[(split + 1)..];
                    }
                    if (int.TryParse(
                        text,
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture,
                        out int enumValue))
                    {
                        value = EnumHelper.Int32ToEnum<T>(enumValue);
                        return true;
                    }
                    // A symbol names one value, Enum.TryParse would also accept a
                    // flag combination ("A, B").
                    if (symbol.IndexOf(',', StringComparison.Ordinal) < 0 &&
                        Enum.TryParse(symbol, true, out T o))
                    {
                        value = o;
                        return true;
                    }
                    value = default;
                    return false;
                case JsonValueKind.Number when element.TryGetInt32(out int i):
                    // Compact encoding
                    // https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.4.1.1
                    value = EnumHelper.Int32ToEnum<T>(i);
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get enumeration from element
        /// </summary>
        private bool TryGetEnumerationFromElement(JsonElement element, out EnumValue value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.String:
                    string? text = element.GetString();
                    if (text == null)
                    {
                        value = default;
                        return false;
                    }
                    // The symbolic name below is kept verbatim from the wire, so
                    // it is bounded by MaxStringLength like any other string.
                    CheckStringLength(text);
                    // Verbose encoding
                    // https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.4.1.2
                    int split = text.LastIndexOf('_', StringComparison.Ordinal);
                    // Without a separator there is no symbolic name. Taking the
                    // whole text as the symbol made a bare "5" re-encode as "5_5".
                    string? symbol = null;
                    if (split >= 0)
                    {
                        symbol = text[..split];
                        text = text[(split + 1)..];
                    }
                    if (int.TryParse(
                        text,
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture,
                        out int enumValue))
                    {
                        value = new EnumValue(enumValue, symbol);
                        return true;
                    }
                    value = default;
                    return false;
                case JsonValueKind.Number when element.TryGetInt32(out int i):
                    // Compact or Variant encoding
                    // https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.4.1.1
                    value = (EnumValue)i;
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get enumeration values from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private bool TryGetEnumerationArrayFromElement<T>(
            JsonElement element,
            out ArrayOf<T> values) where T : struct, Enum
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new T[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetEnumerationFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get enumeration values from element
        /// </summary>
        private bool TryGetEnumerationArrayFromElement(
            JsonElement element,
            out ArrayOf<EnumValue> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new EnumValue[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetEnumerationFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get expanded node id from element
        /// </summary>
        private bool TryGetExpandedNodeIdFromElement(
            JsonElement element,
            out ExpandedNodeId value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = ExpandedNodeId.Null;
                    return true;
                case JsonValueKind.String:
                    string text = element.GetString()!;
                    if (ExpandedNodeId.TryParse(
                        Context,
                        text,
                        new NodeIdParsingOptions
                        {
                            UpdateTables = m_options.UpdateNamespaceTable,
                            NamespaceMappings = m_namespaceMappings,
                            ServerMappings = m_serverMappings,
                            UndefinedIndexesAreUnknown = m_undefinedIndexesAreUnknown
                        },
                        out value,
                        out NodeIdParseError error))
                    {
                        CheckNodeIdLength(value.InnerNodeId);
                        CheckStringLength(value.NamespaceUri);
                        return true;
                    }

                    if (error == NodeIdParseError.NoServerUriMapping)
                    {
                        // Part 6 5.4.2.11: a ServerUri that cannot be mapped to a
                        // ServerIndex decodes as a String NodeId (NamespaceIndex 0,
                        // ServerIndex 0) holding the JSON string. An unmapped
                        // NamespaceUri is kept in the NamespaceUri field instead.
                        CheckStringLength(text);
                        value = new ExpandedNodeId(new NodeId(text, 0));
                        return true;
                    }
                    return false;
                case JsonValueKind.Number when element.TryGetUInt32(out uint id):
                    value = new ExpandedNodeId(id);
                    return true;
                default:
                    value = ExpandedNodeId.Null;
                    return false;
            }
        }

        /// <summary>
        /// Get expanded node id values from element
        /// </summary>
        private bool TryGetExpandedNodeIdArrayFromElement(
            JsonElement element,
            out ArrayOf<ExpandedNodeId> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new ExpandedNodeId[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetExpandedNodeIdFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get extension object from element
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool TryGetExtensionObjectFromElement(
            JsonElement element,
            out ExtensionObject value,
            string? fieldName,
            bool inVariant)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = ExtensionObject.Null;
                    return true;
                case JsonValueKind.Object:
                    EncodingLimits.EnsureSufficientStack();
                    m_stack.Push(element);
                    try
                    {
                        bool artifactsSuppressed = !TryGetExpandedNodeIdFromElement(
                            GetPropertyElement(JsonProperties.UaTypeId),
                            out ExpandedNodeId typeId);
                        if (artifactsSuppressed && m_options.ParseStrict)
                        {
                            // Part 6 5.4.2.16: UaTypeId is a NodeId in the 5.4.2.10
                            // string form. An absent UaTypeId parses as the null
                            // NodeId, so getting here means it is present but
                            // malformed. Keeping the envelope as a type-less raw
                            // body would silently drop the type identity.
                            goto default;
                        }
                        if (!artifactsSuppressed &&
                            typeId.IsNull &&
                            IsBodylessExtensionObject(element))
                        {
                            // Part 6 5.4.2.16: the VerboseEncoding writes the
                            // default ExtensionObject as an empty JSON object.
                            value = ExtensionObject.Null;
                            return true;
                        }
                        ExpandedNodeId absoluteId = typeId.IsAbsolute
                            ? typeId
                            : NodeId.ToExpandedNodeId(typeId.InnerNodeId, Context.NamespaceUris);
                        if (!typeId.IsNull && absoluteId.IsNull)
                        {
                            m_logger.CannotDeserializeExtensionObject(typeId);
                        }
                        else
                        {
                            typeId = absoluteId;
                        }
                        if (TryGetByteFromElement(
                            GetPropertyElement(JsonProperties.UaEncoding),
                            out byte encoding))
                        {
                            JsonElement uaBody = GetPropertyElement(JsonProperties.UaBody);
                            if (!m_undefinedIndexesAreUnknown && ExtensionObjectCaptureBase.TrySelectPolicy(
                                this, typeId, fieldName, inVariant, typed: false,
                                out IExtensionObjectCapturePolicy? policy))
                            {
                                value = ReadOpaqueBody(policy, typeId, encoding, element, uaBody);
                                return true;
                            }
                            switch (encoding)
                            {
                                case 1: // binary
                                    if (TryGetByteStringFromElement(uaBody, out ByteString bytes))
                                    {
                                        if (!bytes.IsEmpty && MapsEncodedBody(typeId))
                                        {
                                            value = new ExtensionObject(
                                                typeId, ReadBinaryBody<IEncodeable>(bytes, typeId));
                                            return true;
                                        }
                                        value = new ExtensionObject(
                                            GetOpaqueBodyEncodingId(typeId, ExtensionObjectEncoding.Binary),
                                            bytes);
                                        KeepMappingsWithBody(ref value);
                                        return true;
                                    }
                                    break;
                                case 2: // xml
                                    if (TryGetXmlBodyFromElement(uaBody, out XmlElement xml))
                                    {
                                        if (!xml.IsEmpty && MapsEncodedBody(typeId))
                                        {
                                            value = new ExtensionObject(
                                                typeId, ReadXmlBody<IEncodeable>(xml, typeId));
                                            return true;
                                        }
                                        value = new ExtensionObject(
                                            GetOpaqueBodyEncodingId(typeId, ExtensionObjectEncoding.Xml),
                                            xml);
                                        KeepMappingsWithBody(ref value);
                                        return true;
                                    }
                                    break;
                                case 0: // default
                                case 3: // json
                                    IEncodeableType? activator = null;
                                    bool registeredType =
                                        !typeId.IsNull &&
                                        Context.Factory.TryGetEncodeableType(
                                            typeId,
                                            out activator);
                                    if (!typeId.IsNull && // if artifacts were suppressed (rawdata mode)
                                        registeredType &&
                                        activator != null)
                                    {
                                        IEncodeable encodeable = activator.CreateInstance() ??
                                            throw ServiceResultException.Create(
                                                StatusCodes.BadDecodingError,
                                                "Type does not support IEncodeable interface: '{0}'",
                                                typeId);
                                        try
                                        {
                                            if (!m_options.ParseStrict &&
                                                uaBody.ValueKind != JsonValueKind.Undefined)
                                            {
                                                PushWrapper(uaBody);
                                            }
                                            ExtensionObjectCaptureBase.DecodeFields(this, ref encodeable);
                                            value = new ExtensionObject(typeId, encodeable);
                                            return true;
                                        }
                                        catch (Exception ex) when (!MustRethrowBodyError(ex))
                                        {
                                            m_logger.CannotDeserializeExtensionObjectBody(ex);
                                        }
                                        finally
                                        {
                                            if (!m_options.ParseStrict &&
                                                uaBody.ValueKind != JsonValueKind.Undefined)
                                            {
                                                PopWrapper();
                                            }
                                        }
                                    }
                                    // A bodyless envelope is only preserved as a bodyless
                                    // ExtensionObject when the type is unknown. For a registered
                                    // type the inline body form makes a bodyless envelope
                                    // indistinguishable from a default constructed instance, so
                                    // the branch above materializes one; that is deliberate.
                                    if (!registeredType &&
                                        !artifactsSuppressed &&
                                        !typeId.IsNull &&
                                        uaBody.ValueKind == JsonValueKind.Undefined &&
                                        IsBodylessExtensionObject(element))
                                    {
                                        value = new ExtensionObject(typeId);
                                        return true;
                                    }
                                    // Wrap the raw json inside an extension object
                                    bool hasTypeId = !typeId.IsNull;
                                    if (!m_options.ParseStrict &&
                                        uaBody.ValueKind != JsonValueKind.Undefined)
                                    {
                                        element = uaBody;
                                        hasTypeId = false;
                                    }
                                    value = new ExtensionObject(typeId, GetRawBody(element, typeId, hasTypeId));
                                    KeepMappingsWithBody(ref value);
                                    return true;
                                default:
                                    throw ServiceResultException.Create(
                                        StatusCodes.BadDecodingError,
                                        $"Encountered unknown encoding type {encoding}.");
                            }
                        }
                        goto default;
                    }
                    finally
                    {
                        m_stack.Pop();
                    }
                default:
                    value = ExtensionObject.Null;
                    return false;
            }
        }

        /// <summary>
        /// Keeps the index mappings, and whether unknown URIs are appended, with a body that is
        /// not decoded, if that is wanted.
        /// </summary>
        private void KeepMappingsWithBody(ref ExtensionObject value)
        {
            if (m_keepsMappingsWithBodies)
            {
                value = value.WithIndexMappings(
                    Context, m_namespaceMappings, m_serverMappings, m_options.UpdateNamespaceTable);
            }
        }

        /// <summary>
        /// Gets the text of a JSON body that is not decoded. If the indexes in it are mapped, and
        /// the mappings are not kept with it, it must not have any. The UaTypeId is not a part of
        /// the body and already mapped, so it is left out then.
        /// </summary>
        /// <param name="element">The body, or the ExtensionObject if the body is inline.</param>
        /// <param name="typeId">The type id of the ExtensionObject.</param>
        /// <param name="hasTypeId">Whether the element has the UaTypeId of the ExtensionObject.</param>
        /// <exception cref="ServiceResultException"> with
        /// <see cref="StatusCodes.BadDataTypeIdUnknown"/> if the body can have an index that
        /// changes.</exception>
        private string GetRawBody(JsonElement element, ExpandedNodeId typeId, bool hasTypeId)
        {
            string json = element.GetRawText();
            if (!m_undefinedIndexesAreUnknown ||
                m_keepsMappingsWithBodies ||
                !IndexMapping.ChangesIndexes(Context, m_namespaceMappings, m_serverMappings) ||
                !IndexMapping.MayHaveIndexes(json))
            {
                return json;
            }
            if (!hasTypeId)
            {
                IndexMapping.CheckEncodedBody(typeId, Context, m_namespaceMappings, m_serverMappings);
            }

            using var stream = new MemoryStream();
            // the nesting was checked when the message was parsed
            using (var writer = new Utf8JsonWriter(
                stream, new JsonWriterOptions { MaxDepth = int.MaxValue, SkipValidation = true }))
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Name == JsonProperties.UaTypeId)
                    {
                        continue;
                    }
                    // the UaEncoding of this ExtensionObject says that the body is JSON
                    if (property.Name != JsonProperties.UaEncoding &&
                        IndexMapping.MayHaveIndexes(property.Value.GetRawText()))
                    {
                        IndexMapping.CheckEncodedBody(
                            typeId, Context, m_namespaceMappings, m_serverMappings);
                    }
                    property.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }

        /// <summary>
        /// Whether a binary or XML body has to be decoded, because the indexes in it are mapped
        /// and the mappings are not kept with it. Other messages keep it as it was received.
        /// </summary>
        /// <exception cref="ServiceResultException"> with
        /// <see cref="StatusCodes.BadDataTypeIdUnknown"/> if the type is not known and an index
        /// changes.</exception>
        private bool MapsEncodedBody(ExpandedNodeId typeId)
        {
            if (!m_undefinedIndexesAreUnknown || m_keepsMappingsWithBodies)
            {
                return false;
            }
            if (!typeId.IsNull && Context.Factory.TryGetEncodeableType(typeId, out _))
            {
                return true;
            }
            IndexMapping.CheckEncodedBody(typeId, Context, m_namespaceMappings, m_serverMappings);
            return false;
        }

        /// <summary>
        /// Decodes the binary body of the ExtensionObject on top of the stack.
        /// </summary>
        /// <typeparam name="T">The type to decode the body as.</typeparam>
        private T ReadBinaryBody<T>(ByteString bytes, ExpandedNodeId typeId) where T : IEncodeable
        {
            // The embedded body continues this message's nesting budget (approximated by the
            // JSON element depth).
            return BinaryDecoder.DecodeBody<T>(
                bytes,
                typeId,
                Context,
                m_namespaceMappings,
                m_serverMappings,
                NestingLevel,
                ShareEncodeableCount(bytes.Length),
                m_undefinedIndexesAreUnknown,
                m_keepsMappingsWithBodies);
        }

        /// <summary>
        /// Gets what the decoders of all binary and XML bodies of this message share. The limit
        /// of the encodeables they decode is that of the whole message: its length, or, when
        /// unknown, the length of all bodies.
        /// </summary>
        /// <param name="bodyLength">The length of the body to decode next.</param>
        private DecoderRecoveries ShareEncodeableCount(int bodyLength)
        {
            m_bodyRecoveries ??= new DecoderRecoveries();
            m_bodyLength += bodyLength;
            m_bodyRecoveries.RaiseEncodeableLimit(
                BinaryDecoder.GetEncodeableLimit(Context, Math.Max(m_inputLength, m_bodyLength)));
            return m_bodyRecoveries;
        }

        /// <summary>
        /// Decodes the XML body of the ExtensionObject on top of the stack.
        /// </summary>
        /// <typeparam name="T">The type to decode the body as.</typeparam>
        /// <exception cref="ServiceResultException"></exception>
        private T ReadXmlBody<T>(XmlElement xml, ExpandedNodeId typeId) where T : IEncodeable
        {
            try
            {
                System.Xml.XmlElement element = xml.AsXmlElement() ??
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "The XML body of ExtensionObject {0} is not an XML element.",
                        typeId);
                // read the nodes, not the OuterXml, which is quadratic in the nesting depth.
                using var reader = new System.Xml.XmlNodeReader(element);
                using var decoder = new XmlDecoder(reader, Context);
                decoder.InheritDecodingState(
                    m_namespaceMappings,
                    m_serverMappings,
                    NestingLevel,
                    ShareEncodeableCount(xml.OuterXml?.Length ?? 0),
                    m_undefinedIndexesAreUnknown);
                decoder.PushNamespace(element.NamespaceURI);
                T value = decoder.ReadEncodeable<T>(element.LocalName, typeId);
                decoder.PopNamespace();
                return value;
            }
            catch (Exception e) when (e is not ServiceResultException)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    e,
                    "The XML body of ExtensionObject {0} cannot be decoded.",
                    typeId);
            }
        }

        /// <summary>
        /// Enter an object that only wraps a value in the JSON encoding and is not a
        /// nesting level of the value: a UaBody that is not inlined, or the object
        /// with the Array and Dimensions of an inline matrix.
        /// </summary>
        private void PushWrapper(JsonElement element)
        {
            m_stack.Push(element);
            m_wrappers++;
        }

        /// <summary>
        /// Leave the object entered with <see cref="PushWrapper"/>.
        /// </summary>
        private void PopWrapper()
        {
            m_stack.Pop();
            m_wrappers--;
        }

        /// <summary>
        /// Decides whether a failure while decoding an ExtensionObject body may
        /// be swallowed in favour of keeping the raw JSON. Strict parsing must
        /// never fall back, and an encoding limit breach must never be
        /// downgraded into a successful decode.
        /// </summary>
        private bool MustRethrowBodyError(Exception ex)
        {
            return m_options.ParseStrict || Context is ServiceMessageContext { IsRetainedDecode: true } ||
                (ex is ServiceResultException sre &&
                    sre.StatusCode == StatusCodes.BadEncodingLimitsExceeded);
        }

        private static bool IsBodylessExtensionObject(JsonElement element)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.Name != JsonProperties.UaTypeId &&
                    property.Name != JsonProperties.UaEncoding)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Get extension object values from element
        /// </summary>
        private bool TryGetExtensionObjectArrayFromElement(
            JsonElement element,
            out ArrayOf<ExtensionObject> values,
            string? fieldName,
            bool inVariant)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new ExtensionObject[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetExtensionObjectFromElement(elements[i], out result[i], fieldName, inVariant))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get float from element
        /// </summary>
        /// <param name="element"></param>
        /// <param name="value"></param>
        /// <returns></returns>
        private bool TryGetFloatFromElement(JsonElement element, out float value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.String when TryGetStringFromElement(
                    element,
                    out string? stringEncoded):
                    bool special = TryGetSpecialFloatingPoint(stringEncoded, out double d);
                    value = (float)d;
                    return special;
                case JsonValueKind.Number when element.TryGetSingle(out value):
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get float values from element
        /// </summary>
        private bool TryGetFloatArrayFromElement(JsonElement element,
            out ArrayOf<float> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                float[] result = new float[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetFloatFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get guid from element
        /// </summary>
        private bool TryGetGuidFromElement(JsonElement element, out Uuid value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = Guid.Empty;
                    return true;
                case JsonValueKind.String:
#if NET9_0_OR_GREATER
                    ReadOnlySpan<byte> utf8Text =
                        JsonMarshal.GetRawUtf8Value(element).Trim((byte)'"');

                    // The raw value is still JSON escaped. Only take the
                    // allocation free path when there is nothing to unescape,
                    // otherwise fall through to the decoded string below.
                    if (utf8Text.IndexOf((byte)'\\') < 0)
                    {
                        Span<char> chars = stackalloc char[78];
                        if (System.Text.Encoding.UTF8.TryGetChars(
                            utf8Text,
                            chars,
                            out int written))
                        {
                            chars = chars[..written];
                            if (Guid.TryParse(chars, out Guid fastGuid))
                            {
                                value = new Uuid(fastGuid);
                                return true;
                            }
                            Span<byte> buffer = stackalloc byte[16];
                            if (Convert.TryFromBase64Chars(chars, buffer, out written) &&
                                written == 16)
                            {
                                value = new Uuid(new Guid(buffer));
                                return true;
                            }
                            value = default;
                            return false;
                        }
                    }
#endif
                    if (Guid.TryParse(element.GetString(), out Guid guid))
                    {
                        value = new Uuid(guid);
                        return true;
                    }
                    if (element.TryGetBytesFromBase64(out byte[]? bytes) &&
                        bytes.Length == 16)
                    {
                        value = new Uuid(new Guid(bytes));
                        return true;
                    }
                    value = default;
                    return false;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get guid values from element
        /// </summary>
        private bool TryGetGuidArrayFromElement(
            JsonElement element,
            out ArrayOf<Uuid> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new Uuid[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetGuidFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get signed short from element
        /// </summary>
        private bool TryGetInt16FromElement(JsonElement element, out short value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Number:
                    return element.TryGetInt16(out value);
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get short values from element
        /// </summary>
        /// <returns></returns>
        private bool TryGetInt16ArrayFromElement(
            JsonElement element,
            out ArrayOf<short> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                short[] result = new short[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetInt16FromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get signed integer from element
        /// </summary>
        private bool TryGetInt32FromElement(JsonElement element, out int value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Number:
                    return element.TryGetInt32(out value);
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get integer values from element
        /// </summary>
        private bool TryGetInt32ArrayFromElement(
            JsonElement element,
            out ArrayOf<int> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                int[] result = new int[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetInt32FromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get signed long from element
        /// </summary>
        private bool TryGetInt64FromElement(JsonElement element, out long value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.String
                when TryGetStringFromElement(element, out string? stringEncoded):
                    // As per 5.4.2.3, formatted as a decimal number encoded as a JSON string
                    // (an optional sign and digits only: no whitespace, parentheses,
                    // group or currency symbols).
                    return long.TryParse(stringEncoded, NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out value);
                case JsonValueKind.Number
                when !m_options.ParseStrict && element.TryGetInt64(out value):
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get long values from element
        /// </summary>
        private bool TryGetInt64ArrayFromElement(
            JsonElement element,
            out ArrayOf<long> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                long[] result = new long[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetInt64FromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        private bool TryGetDiagnosticInfoIndexFromElement(JsonElement element, out int value)
        {
            if (TryGetInt32FromElement(element, out value) && value >= -1)
            {
                return true;
            }

            value = -1;
            return false;
        }

        /// <summary>
        /// Get localized text from element
        /// </summary>
        private bool TryGetLocalizedTextFromElement(
            JsonElement element,
            out LocalizedText value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = LocalizedText.Null;
                    return true;
                case JsonValueKind.Object:
                    m_stack.Push(element);
                    try
                    {
                        if (TryGetStringFromElement(
                                GetPropertyElement(JsonProperties.Locale),
                                out string? locale) &&
                            TryGetStringFromElement(
                                GetPropertyElement(JsonProperties.Text),
                                out string? text))
                        {
                            value = new LocalizedText(locale, text);
                            return true;
                        }
                        value = LocalizedText.Null;
                        return false;
                    }
                    finally
                    {
                        m_stack.Pop();
                    }
                case JsonValueKind.String:
                    // The shorthand spelling has to honour MaxStringLength too,
                    // the object form above does so via TryGetStringFromElement.
                    string? shorthand = element.GetString();
                    CheckStringLength(shorthand);
                    value = LocalizedText.From(shorthand!);
                    return true;
                default:
                    value = LocalizedText.Null;
                    return false;
            }
        }

        /// <summary>
        /// Get localized text values from element
        /// </summary>
        private bool TryGetLocalizedTextArrayFromElement(
            JsonElement element,
            out ArrayOf<LocalizedText> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new LocalizedText[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetLocalizedTextFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get node id from element
        /// </summary>
        private bool TryGetNodeIdFromElement(
            JsonElement element,
            out NodeId value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = NodeId.Null;
                    return true;
                case JsonValueKind.String:
                    string text = element.GetString()!;
                    if (ExpandedNodeId.TryParse(
                        Context,
                        text,
                        new NodeIdParsingOptions
                        {
                            UpdateTables = m_options.UpdateNamespaceTable,
                            NamespaceMappings = m_namespaceMappings,
                            ServerMappings = m_serverMappings,
                            UndefinedIndexesAreUnknown = m_undefinedIndexesAreUnknown
                        },
                        out ExpandedNodeId expandedNodeId) &&
                        // a NodeId cannot reference another server ("svr=").
                        expandedNodeId.ServerIndex == 0)
                    {
                        if (!string.IsNullOrEmpty(expandedNodeId.NamespaceUri))
                        {
                            // Part 6 5.4.2.10: a NamespaceUri that cannot be
                            // mapped to a NamespaceIndex decodes as a String
                            // NodeId in namespace 0 holding the JSON string.
                            value = new NodeId(text, 0);
                            CheckNodeIdLength(value);
                            return true;
                        }

                        value = ExpandedNodeId.ToNodeId(
                            expandedNodeId,
                            Context.NamespaceUris,
                            m_options.UpdateNamespaceTable);
                        CheckNodeIdLength(value);
                        return true;
                    }
                    value = default;
                    return false;
                case JsonValueKind.Number when element.TryGetUInt32(out uint id):
                    value = new NodeId(id);
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get node id values from element
        /// </summary>
        private bool TryGetNodeIdArrayFromElement(
            JsonElement element,
            out ArrayOf<NodeId> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new NodeId[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetNodeIdFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get qualified name from element
        /// </summary>
        private bool TryGetQualifiedNameFromElement(
            JsonElement element,
            out QualifiedName value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = QualifiedName.Null;
                    return true;
                case JsonValueKind.String:
                    return TryParseQualifiedName(element.GetString()!, out value);
                default:
                    value = QualifiedName.Null;
                    return false;
            }
        }

        /// <summary>
        /// Parses the JSON string form of a QualifiedName (Part 6 5.4.2.14
        /// with the forms of 5.1.12 Table 7). A leading digit run followed by
        /// ':' is a NamespaceIndex, mapped like the index of a NodeId; any
        /// other text is a name in namespace 0, also when it contains ':'.
        /// A NamespaceUri that cannot be mapped keeps the raw JSON string as
        /// the name in namespace 0.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool TryParseQualifiedName(string text, out QualifiedName value)
        {
            value = QualifiedName.Null;
            if (text.Length == 0)
            {
                return true;
            }

            int nameStart = 0;
            ushort namespaceIndex = 0;
            if (text.StartsWith("nsu=", StringComparison.Ordinal))
            {
                // Without the ';' that separates a NamespaceUri from the name
                // only the <name> form of Table 7 matches: a name in
                // namespace 0.
                int index = text.IndexOf(';', 4, StringComparison.Ordinal);
                if (index >= 0 &&
                    CoreUtils.TryUnescapeUri(text.AsSpan()[4..index], out string? namespaceUri) &&
                    !string.IsNullOrWhiteSpace(namespaceUri))
                {
                    CheckStringLength(namespaceUri);
                    int ns = m_options.UpdateNamespaceTable
                        ? Context.NamespaceUris.GetIndexOrAppend(namespaceUri)
                        : Context.NamespaceUris.GetIndex(namespaceUri);
                    if (ns >= 0)
                    {
                        namespaceIndex = (ushort)ns;
                        nameStart = index + 1;
                    }
                }
            }
            else
            {
                int digits = 0;
                while (digits < text.Length && text[digits] is >= '0' and <= '9')
                {
                    digits++;
                }
                if (digits > 0 && digits < text.Length && text[digits] == ':')
                {
                    if (!ushort.TryParse(
                        text[..digits],
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out ushort ns))
                    {
                        // A digit run followed by ':' is never a name in
                        // namespace 0, so an out of range index is invalid.
                        return false;
                    }
                    namespaceIndex = IndexMapping.Map(
                        m_namespaceMappings, ns, m_undefinedIndexesAreUnknown);
                    nameStart = digits + 1;
                }
            }

            // The name is kept verbatim (for an unmapped NamespaceUri the whole
            // text), so it is bounded by MaxStringLength like in UA Binary.
            string name = nameStart == 0 ? text : text[nameStart..];
            CheckStringLength(name);
            value = new QualifiedName(name, namespaceIndex);
            return true;
        }

        /// <summary>
        /// Get qualified name values from element
        /// </summary>
        private bool TryGetQualifiedNameArrayFromElement(
            JsonElement element,
            out ArrayOf<QualifiedName> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new QualifiedName[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetQualifiedNameFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get signed byte from element
        /// </summary>
        private bool TryGetSByteFromElement(JsonElement element, out sbyte value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Number:
                    return element.TryGetSByte(out value);
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get sbyte values from element
        /// </summary>
        private bool TryGetSByteArrayFromElement(
            JsonElement element,
            out ArrayOf<sbyte> values)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    values = default;
                    return true;
                case JsonValueKind.String:
                    if (!element.TryGetBytesFromBase64(out byte[]? bytes))
                    {
                        values = default;
                        return false;
                    }
                    // TryGetArrayElements is the choke point for MaxArrayLength,
                    // and this branch never goes through it.
                    CheckArrayLength(bytes.Length);
                    values = MemoryMarshal.Cast<byte, sbyte>(bytes).ToArray();
                    return true;
                case JsonValueKind.Array:
                    // Part 6 5.4.5: a nested JSON array is not a valid array
                    // element, so TryGetArrayElements rejects it.
                    if (!TryGetArrayElements(
                        element,
                        out ArrayOf<JsonElement> elements))
                    {
                        values = default;
                        return false;
                    }
                    sbyte[] result = new sbyte[elements.Count];
                    for (int i = 0; i < elements.Count; i++)
                    {
                        if (!TryGetSByteFromElement(elements[i], out result[i]))
                        {
                            values = default;
                            return false;
                        }
                    }
                    values = result;
                    return true;
                case JsonValueKind.Number when element.TryGetSByte(out sbyte b):
                    values = [b];
                    return true;
                default:
                    values = default;
                    return false;
            }
        }

        /// <summary>
        /// Get status code from element
        /// </summary>
        private bool TryGetStatusCodeFromElement(
            JsonElement element,
            out StatusCode value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = StatusCodes.Good;
                    return true;
                case JsonValueKind.Object:
                    m_stack.Push(element);
                    try
                    {
                        // Read non reversable encoding
                        if (TryGetUInt32FromElement(GetPropertyElement(JsonProperties.Code), out uint code))
                        {
                            value = new StatusCode(code);
                            return true;
                        }
                        value = default;
                        return false;
                    }
                    finally
                    {
                        m_stack.Pop();
                    }
                case JsonValueKind.Number when element.TryGetUInt32(out uint v):
                    value = new StatusCode(v);
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get status code values from element
        /// </summary>
        private bool TryGetStatusCodeArrayFromElement(JsonElement element,
            out ArrayOf<StatusCode> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new StatusCode[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetStatusCodeFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get string from element
        /// </summary>
        private bool TryGetStringFromElement(JsonElement element, out string? value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.String:
                    value = element.GetString();
                    CheckStringLength(value);
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get utf-8 string values from element
        /// </summary>
        /// <param name="element"></param>
        /// <param name="values"></param>
        /// <returns></returns>
        private bool TryGetStringArrayFromElement(JsonElement element,
            out ArrayOf<string?> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                string?[] result = new string?[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetStringFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Returns the DataTypeEncoding id an opaque Binary or XML body is kept
        /// with. The UaTypeId is the DataType id (Part 6 5.4.2.16 Table 40), but
        /// an ExtensionObject with a Binary or XML body carries the encoding id,
        /// which a BinaryEncoder or XmlEncoder writes as its TypeId. The mapping
        /// is only known for a type registered in the factory; otherwise the
        /// UaTypeId is kept unchanged.
        /// </summary>
        private ExpandedNodeId GetOpaqueBodyEncodingId(
            ExpandedNodeId typeId,
            ExtensionObjectEncoding encoding)
        {
            if (typeId.IsNull ||
                !Context.Factory.TryGetEncodeableType(typeId, out IEncodeableType? type) ||
                type.CreateInstance() is not IEncodeable instance)
            {
                return typeId;
            }
            ExpandedNodeId encodingId;
            try
            {
                encodingId = encoding == ExtensionObjectEncoding.Binary
                    ? instance.BinaryEncodingId
                    : instance.XmlEncodingId;
            }
            catch (NotSupportedException)
            {
                encodingId = ExpandedNodeId.Null;
            }
            return encodingId.IsNull ? typeId : encodingId;
        }

        /// <summary>
        /// Get structure as extension object from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <exception cref="ServiceResultException"></exception>
        private bool TryGetEncodeableAsExtensionObjectFromElement<T>(
            JsonElement element,
            string? fieldName,
            out T value)
            where T : IEncodeable
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default!;
                    return true;
                case JsonValueKind.Object:
                    EncodingLimits.EnsureSufficientStack();
                    m_stack.Push(element);
                    try
                    {
                        bool artifactsSuppressed = !TryGetExpandedNodeIdFromElement(
                            GetPropertyElement(JsonProperties.UaTypeId),
                            out ExpandedNodeId typeId);
                        if (!artifactsSuppressed &&
                            typeId.IsNull &&
                            IsBodylessExtensionObject(element))
                        {
                            // Part 6 5.4.2.16: the VerboseEncoding writes the
                            // default ExtensionObject as an empty JSON object.
                            value = default!;
                            return true;
                        }
                        ExpandedNodeId absoluteId = typeId.IsAbsolute
                            ? typeId
                            : NodeId.ToExpandedNodeId(typeId.InnerNodeId, Context.NamespaceUris);
                        if (!typeId.IsNull && absoluteId.IsNull)
                        {
                            m_logger.CannotDeserializeExtensionObject(typeId);
                            goto default;
                        }
                        typeId = absoluteId;
                        if (!m_undefinedIndexesAreUnknown)
                        {
                            ExtensionObjectCaptureBase.TrySelectPolicy(
                                this, typeId, fieldName, inVariant: false, typed: true, out _);
                        }
                        if (TryGetByteFromElement(
                            GetPropertyElement(JsonProperties.UaEncoding),
                            out byte encoding))
                        {
                            JsonElement uaBody = GetPropertyElement(JsonProperties.UaBody);
                            switch (encoding)
                            {
                                case 1: // binary
                                    if (TryGetByteStringFromElement(uaBody, out ByteString bytes))
                                    {
                                        value = ReadBinaryBody<T>(bytes, typeId);
                                        return true;
                                    }
                                    break;
                                case 2: // xml
                                    if (TryGetXmlBodyFromElement(uaBody, out XmlElement xml))
                                    {
                                        System.Xml.XmlElement? xmlElement = xml.AsXmlElement();
                                        if (xmlElement == null)
                                        {
                                            break;
                                        }
                                        // read the nodes, not the OuterXml, which is
                                        // quadratic in the nesting depth.
                                        using var reader = new System.Xml.XmlNodeReader(xmlElement);
                                        using var decoder = new XmlDecoder(reader, Context);
                                        decoder.InheritDecodingState(
                                            m_namespaceMappings,
                                            m_serverMappings,
                                            NestingLevel,
                                            ShareEncodeableCount(xml.OuterXml?.Length ?? 0),
                                            m_undefinedIndexesAreUnknown,
                                            m_keepsMappingsWithBodies);
                                        decoder.PushNamespace(xmlElement.NamespaceURI);
                                        value = decoder.ReadEncodeable<T>(xmlElement.LocalName, typeId);
                                        decoder.PopNamespace();
                                        return true;
                                    }
                                    break;
                                case 0: // default
                                case 3: // json
                                    if (Context.Factory.TryGetEncodeableType(
                                        typeId,
                                        out IEncodeableType? activator))
                                    {
                                        if (activator.CreateInstance() is not T instance)
                                        {
                                            // The type id comes from the wire and
                                            // need not name a T at all.
                                            throw ServiceResultException.Create(
                                                StatusCodes.BadDecodingError,
                                                "Type '{0}' is not a {1}.",
                                                typeId,
                                                typeof(T).Name);
                                        }
                                        value = instance;

                                        if (!m_options.ParseStrict)
                                        {
                                            // Use ua body with json content and decode it
                                            switch (uaBody.ValueKind)
                                            {
                                                case JsonValueKind.Null:
                                                    // Return default
                                                    return true;
                                                case JsonValueKind.Object:
                                                    PushWrapper(uaBody);
                                                    try
                                                    {
                                                        ExtensionObjectCaptureBase.DecodeFields(this, ref value);
                                                    }
                                                    finally
                                                    {
                                                        // keep the element stack balanced
                                                        // when the body throws.
                                                        PopWrapper();
                                                    }
                                                    return true;
                                            }
                                        }

                                        ExtensionObjectCaptureBase.DecodeFields(this, ref value);
                                        return true;
                                    }
                                    break;
                                default:
                                    throw ServiceResultException.Create(
                                        StatusCodes.BadDecodingError,
                                        $"Encountered unknown encoding type {encoding}.");
                            }
                        }
                        goto default;
                    }
                    finally
                    {
                        m_stack.Pop();
                    }
                default:
                    if (Context is ServiceMessageContext { ExtensionObjectCapturePolicy: not null } or
                        ServiceMessageContext { IsRetainedDecode: true })
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadDecodingError, "Cannot decode a typed ExtensionObject field.");
                    }
                    value = default!;
                    return false;
            }
        }

        /// <summary>
        /// Get structure values from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private bool TryGetEncodeableAsExtensionObjectArrayFromElement<T>(
            JsonElement element,
            string? fieldName,
            out ArrayOf<T> values)
            where T : IEncodeable
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new T[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetEncodeableAsExtensionObjectFromElement(elements[i], fieldName, out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get structure from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <exception cref="ServiceResultException"></exception>
        internal bool TryGetEncodeableFromElement<T>(
            JsonElement element,
            ExpandedNodeId encodeableTypeId,
            out T value)
            where T : IEncodeable
        {
            if (!encodeableTypeId.IsAbsolute)
            {
                var absoluteId = NodeId.ToExpandedNodeId(
                    encodeableTypeId.InnerNodeId,
                    Context.NamespaceUris);
                if (!absoluteId.IsNull)
                {
                    encodeableTypeId = absoluteId;
                }
            }

            if (!Context.Factory.TryGetEncodeableType(
                encodeableTypeId,
                out IEncodeableType? activator))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Cannot decode type '{0}'.",
                    encodeableTypeId);
            }

            if (activator.CreateInstance() is not T instance)
            {
                // The type id comes from the wire and need not name a T at all.
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "Type '{0}' is not a {1}.",
                    encodeableTypeId,
                    typeof(T).Name);
            }
            value = instance;
            return TryGetEncodeableFromElement(ref value, element);
        }

        /// <summary>
        /// Get structure from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <exception cref="ServiceResultException"></exception>
        internal bool TryGetEncodeableFromElement<T>(JsonElement element, out T value)
            where T : IEncodeable, new()
        {
            value = new T();
            return TryGetEncodeableFromElement(ref value, element);
        }

        /// <summary>
        /// Get structure from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <exception cref="ServiceResultException"></exception>
        /// <remarks>
        /// The encodeable is passed by reference so that a value type is decoded in place
        /// instead of into a copy.
        /// </remarks>
        internal bool TryGetEncodeableFromElement<T>(ref T encodeable, JsonElement element)
            where T : IEncodeable
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    return true;
                case JsonValueKind.Object:
                    EncodingLimits.EnsureSufficientStack();
                    m_stack.Push(element);
                    try
                    {
                        ExtensionObjectCaptureBase.DecodeFields(this, ref encodeable);
                        return true;
                    }
                    finally
                    {
                        m_stack.Pop();
                    }
                default:
                    return false;
            }
        }

        /// <summary>
        /// Get structure values from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private bool TryGetEncodeableArrayFromElement<T>(
            JsonElement element,
            out ArrayOf<T> values) where T : IEncodeable, new()
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new T[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetEncodeableFromElement(
                        elements[i],
                        out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get structure values from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private bool TryGetEncodeableArrayFromElement<T>(
            JsonElement element,
            ExpandedNodeId encodeableTypeId,
            out ArrayOf<T> values) where T : IEncodeable
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new T[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetEncodeableFromElement(
                        elements[i],
                        encodeableTypeId,
                        out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get structure matrix from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private bool TryGetEncodeableMatrixFromElement<T>(
            JsonElement element,
            ExpandedNodeId encodeableTypeId,
            out MatrixOf<T> values) where T : IEncodeable
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    values = default;
                    return true;
                case JsonValueKind.Object:
                    PushWrapper(element);
                    try
                    {
                        if (TryGetInt32ArrayFromElement(
                                GetPropertyElement(JsonProperties.Dimensions),
                                out ArrayOf<int> dimensions) &&
                            TryGetEncodeableArrayFromElement(
                                GetPropertyElement(JsonProperties.Array),
                                encodeableTypeId,
                                out ArrayOf<T> structures))
                        {
                            // The inline matrix has at least two dimensions
                            // and may be empty (5.4.5, 5.2.5 Table 28); a
                            // dimension <= 0 means no values, like in binary.
                            // Earlier versions wrote an empty matrix with the
                            // single dimension 0.
                            int[] dims = MatrixOf.NormalizeLegacyEmptyInlineMatrixDimensions(
                                dimensions.ToArray() ?? [],
                                structures.Count);
                            if (MatrixOf.IsValidInlineMatrix(dims, structures.Count, Context.MaxArrayLength))
                            {
                                values = structures.ToMatrix(
                                    MatrixOf.NormalizeInlineMatrixDimensions(dims));
                                return true;
                            }
                        }
                        values = default;
                        return false;
                    }
                    finally
                    {
                        PopWrapper();
                    }
                default:
                    values = default;
                    return false;
            }
        }

        /// <summary>
        /// Get structure matrix from element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private bool TryGetEncodeableMatrixFromElement<T>(
            JsonElement element,
            out MatrixOf<T> values) where T : IEncodeable, new()
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    values = default;
                    return true;
                case JsonValueKind.Object:
                    PushWrapper(element);
                    try
                    {
                        if (TryGetInt32ArrayFromElement(
                                GetPropertyElement(JsonProperties.Dimensions),
                                out ArrayOf<int> dimensions) &&
                            TryGetEncodeableArrayFromElement(
                                GetPropertyElement(JsonProperties.Array),
                                out ArrayOf<T> structures))
                        {
                            // The inline matrix has at least two dimensions
                            // and may be empty (5.4.5, 5.2.5 Table 28); a
                            // dimension <= 0 means no values, like in binary.
                            // Earlier versions wrote an empty matrix with the
                            // single dimension 0.
                            int[] dims = MatrixOf.NormalizeLegacyEmptyInlineMatrixDimensions(
                                dimensions.ToArray() ?? [],
                                structures.Count);
                            if (MatrixOf.IsValidInlineMatrix(dims, structures.Count, Context.MaxArrayLength))
                            {
                                values = structures.ToMatrix(
                                    MatrixOf.NormalizeInlineMatrixDimensions(dims));
                                return true;
                            }
                        }
                        values = default;
                        return false;
                    }
                    finally
                    {
                        PopWrapper();
                    }
                default:
                    values = default;
                    return false;
            }
        }

        /// <summary>
        /// Get unsigned short from element
        /// </summary>
        private bool TryGetUInt16FromElement(JsonElement element, out ushort value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Number:
                    return element.TryGetUInt16(out value);
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get unsigned short values from element
        /// </summary>
        private bool TryGetUInt16ArrayFromElement(JsonElement element, out ArrayOf<ushort> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                ushort[] result = new ushort[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetUInt16FromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get unsigned integer from element
        /// </summary>
        private bool TryGetUInt32FromElement(JsonElement element, out uint value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Number:
                    return element.TryGetUInt32(out value);
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get unsigned int values from element
        /// </summary>
        private bool TryGetUInt32ArrayFromElement(JsonElement element, out ArrayOf<uint> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                uint[] result = new uint[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetUInt32FromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get unsigned long from element
        /// </summary>
        private bool TryGetUInt64FromElement(JsonElement element, out ulong value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.String
                when TryGetStringFromElement(element, out string? stringEncoded):
                    // As per 5.4.2.3, formatted as a decimal number encoded as a JSON string
                    // with the lexical form of xs:unsignedLong (5.3.1.3): digits with an
                    // optional leading '+' (no whitespace, group or currency symbols).
                    return ulong.TryParse(stringEncoded, NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out value);
                case JsonValueKind.Number
                when !m_options.ParseStrict && element.TryGetUInt64(out value):
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get unsigned long values from element
        /// </summary>
        /// <param name="element"></param>
        /// <param name="values"></param>
        /// <returns></returns>
        private bool TryGetUInt64ArrayFromElement(JsonElement element, out ArrayOf<ulong> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                ulong[] result = new ulong[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetUInt64FromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get variant from element
        /// </summary>
        private bool TryGetVariantFromElement(JsonElement element, out Variant value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Object:
                    EncodingLimits.EnsureSufficientStack();
                    m_stack.Push(element);
                    try
                    {
                        JsonElement uaTypeElement = GetPropertyElement(JsonProperties.UaType);
                        JsonElement valueElement = GetPropertyElement(JsonProperties.Value);
                        if (uaTypeElement.ValueKind == JsonValueKind.Undefined)
                        {
                            // To reverse we must have the ua type field. It might have
                            // been suppressed during encoding but could also be that the
                            // value is null, return default here for now without checking
                            // the value element being present (we could do that too)
                            value = default;
                            return true;
                        }

                        if (uaTypeElement.ValueKind != JsonValueKind.Number ||
                            !uaTypeElement.TryGetByte(out byte uaType))
                        {
                            // Throw later the correct exception for bad type
                            uaType = byte.MaxValue;
                        }

                        // Determine the type info to guide how we read the variant
                        JsonElement dimensions =
                            GetPropertyElement(JsonProperties.Dimensions);

                        // Scalar, Array or Matrix (because dimensions might be specified)
                        var typeInfo = TypeInfo.Create(
                            (BuiltInType)uaType,
                            valueElement.ValueKind != JsonValueKind.Array ?
                                ValueRanks.Scalar :
                            dimensions.ValueKind == JsonValueKind.Undefined ?
                                ValueRanks.OneDimension : ValueRanks.TwoDimensions);

                        // Decode the variant
                        if (TryGetVariantValueFromElement(
                            valueElement,
                            typeInfo,
                            false,
                            out value,
                            dimensions))
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        m_stack.Pop();
                    }
                    goto default;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Try get variant value from element
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool TryGetVariantValueFromElement(
            JsonElement element,
            TypeInfo typeInfo,
            bool readRawValue,
            out Variant value,
            JsonElement dimensionElement = default)
        {
            // Each form is read by its own method. A Variant nested in a Variant
            // array, a DataValue or an ExtensionObject recurses through here, and a
            // single method holding the temporaries of all three switches made every
            // nesting level cost several KB of stack.
            if (typeInfo.IsScalar)
            {
                return TryGetScalarVariantValueFromElement(element, typeInfo, out value);
            }
            if (typeInfo.IsArray)
            {
                return TryGetArrayVariantValueFromElement(element, typeInfo, out value);
            }
            return TryGetMatrixVariantValueFromElement(
                element,
                typeInfo,
                readRawValue,
                out value,
                dimensionElement);
        }

        /// <summary>
        /// Try get a scalar variant value from element
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool TryGetScalarVariantValueFromElement(
            JsonElement element,
            TypeInfo typeInfo,
            out Variant value)
        {
            switch (typeInfo.BuiltInType)
            {
                case BuiltInType.Null:
                    value = Variant.Null;
                    return true;
                case BuiltInType.Boolean when TryGetBooleanFromElement(
                    element,
                    out bool v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.SByte when TryGetSByteFromElement(
                    element,
                    out sbyte v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Byte when TryGetByteFromElement(
                    element,
                    out byte v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Int16 when TryGetInt16FromElement(
                    element,
                    out short v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.UInt16 when TryGetUInt16FromElement(
                    element,
                    out ushort v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Enumeration when TryGetEnumerationFromElement(
                    element,
                    out EnumValue v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Int32 when TryGetInt32FromElement(
                    element,
                    out int v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.UInt32 when TryGetUInt32FromElement(
                    element,
                    out uint v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Int64 when TryGetInt64FromElement(
                    element,
                    out long v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.UInt64 when TryGetUInt64FromElement(
                    element,
                    out ulong v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Float when TryGetFloatFromElement(
                    element,
                    out float v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Double when TryGetDoubleFromElement(
                    element,
                    out double v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.String when TryGetStringFromElement(
                    element,
                    out string? v):
                    value = Variant.From(v!);
                    return true;
                case BuiltInType.DateTime when TryGetDateTimeFromElement(
                    element,
                    out DateTimeUtc v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Guid when TryGetGuidFromElement(
                    element,
                    out Uuid v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.ByteString when TryGetByteStringFromElement(
                    element,
                    out ByteString v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.XmlElement when TryGetXmlElementFromElement(
                    element,
                    out XmlElement v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.NodeId when TryGetNodeIdFromElement(
                    element,
                    out NodeId v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.ExpandedNodeId when TryGetExpandedNodeIdFromElement(
                    element,
                    out ExpandedNodeId v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.StatusCode when TryGetStatusCodeFromElement(
                    element,
                    out StatusCode v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.QualifiedName when TryGetQualifiedNameFromElement(
                    element,
                    out QualifiedName v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.LocalizedText when TryGetLocalizedTextFromElement(
                    element,
                    out LocalizedText v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.DataValue when TryGetDataValueFromElement(
                    element,
                    out DataValue v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.ExtensionObject when TryGetExtensionObjectFromElement(
                    element,
                    out ExtensionObject v,
                    null, inVariant: true):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Variant:
                case BuiltInType.DiagnosticInfo:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unsupported built in type for Variant content ({0}).",
                        typeInfo);
                default:
                    if (typeInfo.BuiltInType <= BuiltInType.Enumeration)
                    {
                        value = default;
                        return false;
                    }
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unexpected scalar built in type ({0}).",
                        typeInfo);
            }
        }

        /// <summary>
        /// Try get a one-dimensional variant array value from element
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool TryGetArrayVariantValueFromElement(
            JsonElement element,
            TypeInfo typeInfo,
            out Variant value)
        {
            switch (typeInfo.BuiltInType)
            {
                case BuiltInType.Null:
                    value = Variant.Null;
                    return true;
                case BuiltInType.Boolean when TryGetBooleanArrayFromElement(
                    element,
                    out ArrayOf<bool> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.SByte when TryGetSByteArrayFromElement(
                    element,
                    out ArrayOf<sbyte> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Byte when TryGetByteArrayFromElement(
                    element,
                    out ArrayOf<byte> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Int16 when TryGetInt16ArrayFromElement(
                    element,
                    out ArrayOf<short> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.UInt16 when TryGetUInt16ArrayFromElement(
                    element,
                    out ArrayOf<ushort> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Enumeration when TryGetEnumerationArrayFromElement(
                    element,
                    out ArrayOf<EnumValue> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Int32 when TryGetInt32ArrayFromElement(
                    element,
                    out ArrayOf<int> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.UInt32 when TryGetUInt32ArrayFromElement(
                    element,
                    out ArrayOf<uint> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Int64 when TryGetInt64ArrayFromElement(
                    element,
                    out ArrayOf<long> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.UInt64 when TryGetUInt64ArrayFromElement(
                    element,
                    out ArrayOf<ulong> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Float when TryGetFloatArrayFromElement(
                    element,
                    out ArrayOf<float> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Double when TryGetDoubleArrayFromElement(
                    element,
                    out ArrayOf<double> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.String when TryGetStringArrayFromElement(
                    element,
                    out ArrayOf<string?> v):
                    // Argument cannot be used due to nullability differences.
                    // ArrayOf<string?> and ArrayOf<string> share runtime layout;
                    // null elements are tolerated by Variant.
#pragma warning disable CS8620
                    value = Variant.From(v);
#pragma warning restore CS8620
                    return true;
                case BuiltInType.DateTime when TryGetDateTimeArrayFromElement(
                    element,
                    out ArrayOf<DateTimeUtc> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Guid when TryGetGuidArrayFromElement(
                    element,
                    out ArrayOf<Uuid> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.ByteString when TryGetByteStringArrayFromElement(
                    element, out ArrayOf<ByteString> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.XmlElement when TryGetXmlElementArrayFromElement(
                    element,
                    out ArrayOf<XmlElement> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.NodeId when TryGetNodeIdArrayFromElement(
                    element,
                    out ArrayOf<NodeId> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.ExpandedNodeId when TryGetExpandedNodeIdArrayFromElement(
                    element,
                    out ArrayOf<ExpandedNodeId> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.StatusCode when TryGetStatusCodeArrayFromElement(
                    element,
                    out ArrayOf<StatusCode> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.QualifiedName when TryGetQualifiedNameArrayFromElement(
                    element,
                    out ArrayOf<QualifiedName> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.LocalizedText when TryGetLocalizedTextArrayFromElement(
                    element,
                    out ArrayOf<LocalizedText> v):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.DataValue when TryGetDataValueArrayFromElement(
                    element,
                    out ArrayOf<DataValue> v):
                    // Argument cannot be used due to nullability differences.
                    // ArrayOf<DataValue?> and ArrayOf<DataValue> share runtime layout;
                    // null elements are tolerated by Variant.
                    value = Variant.From(v);
                    return true;
                case BuiltInType.ExtensionObject when TryGetExtensionObjectArrayFromElement(
                    element,
                    out ArrayOf<ExtensionObject> v,
                    null, inVariant: true):
                    value = Variant.From(v);
                    return true;
                case BuiltInType.Variant:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                    if (TryGetVariantArrayFromElement(element, out ArrayOf<Variant> varray))
                    {
                        value = Variant.From(varray);
                        return true;
                    }
                    goto default;
                case BuiltInType.DiagnosticInfo:
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unsupported built in type for Variant content ({0}).",
                        typeInfo);
                default:
                    if (typeInfo.BuiltInType <= BuiltInType.Enumeration)
                    {
                        value = default;
                        return false;
                    }
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "Unexpected scalar built in type ({0}).",
                        typeInfo);
            }
        }

        /// <summary>
        /// Try get a variant matrix value from element
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private bool TryGetMatrixVariantValueFromElement(
            JsonElement element,
            TypeInfo typeInfo,
            bool readRawValue,
            out Variant value,
            JsonElement dimensionElement)
        {
            if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
                dimensionElement.ValueKind == JsonValueKind.Undefined)
            {
                // An omitted or null matrix field is a null variant. The
                // dimension check below would otherwise reject it outright.
                value = default;
                return true;
            }

            if (readRawValue)
            {
                // If reading raw value, then the eleemnt we are reading is encoded
                // using array encoding with both Array and Dimensions properties
                // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.5
                // Anything but an object is rejected before the push, the
                // pop in the finally below is not reached from here.
                if (element.ValueKind != JsonValueKind.Object)
                {
                    value = default;
                    return false;
                }
                PushWrapper(element);
                element = GetPropertyElement(JsonProperties.Array);
                dimensionElement = GetPropertyElement(JsonProperties.Dimensions);
            }
            else if (dimensionElement.ValueKind == JsonValueKind.Undefined)
            {
                // If we read a variant, then the dimenions is part of the parent
                // object (e.g. DataValue or Variant. To read pop back to parent
                // get dimension and push back parent to the stack. But only if
                // the dimension element was not passed already (short cut)
                JsonElement parent = m_stack.Pop();
                dimensionElement = GetPropertyElement(JsonProperties.Dimensions);
                m_stack.Push(parent);
            }

            try
            {
                // Read dimension array. A multi-dimensional Variant must carry
                // Dimensions with at least two entries, each greater than zero
                // (Part 6 5.2.2.16); the product-versus-length consistency is
                // enforced by MatrixOf<T> in the switch below. Reject an absent,
                // too-short, zero or negative dimension here so an empty matrix
                // (which would otherwise satisfy the product check) is rejected.
                // This sits inside the try so the pushed stack entry is popped
                // again by the finally below.
                // The inline matrix of a structure field (raw value) may be
                // empty, a dimension of 0 means no values (5.2.5, 5.4.5).
                if (!TryGetInt32ArrayFromElement(
                    dimensionElement,
                    out ArrayOf<int> dims))
                {
                    value = default;
                    return false;
                }
                // A rank above 32 is valid but cannot be represented.
                MatrixOf.ThrowIfRankNotSupported(dims.Count);
                if (readRawValue
                    ? !MatrixOf.IsValidInlineMatrix(dims.Span, -1, Context.MaxArrayLength)
                    : !MatrixOf.IsValidMatrix(dims.Span))
                {
                    value = default;
                    return false;
                }
                if (readRawValue)
                {
                    // a dimension < 0 means no values, like in binary
                    dims = MatrixOf.NormalizeInlineMatrixDimensions(dims.ToArray()!)
                        .ToArrayOf();

                    // A populated matrix read for a structure field must
                    // have the rank the field declares.
                    MatrixOf.TryGetInlineMatrixElementCount(dims.Span, out int count, out _);
                    if (!MatrixOf.HasInlineMatrixRank(dims.Span, count, typeInfo))
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "Inline matrix dimensions [{0}] do not have the rank of the field ({1}).",
                            string.Join(",", dims.ToArray()!),
                            typeInfo);
                    }
                }

                switch (typeInfo.BuiltInType)
                {
                    case BuiltInType.Null:
                        value = Variant.Null;
                        return true;
                    case BuiltInType.Boolean when TryGetBooleanArrayFromElement(
                        element,
                        out ArrayOf<bool> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.SByte when TryGetSByteArrayFromElement(
                        element,
                        out ArrayOf<sbyte> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Byte when TryGetByteArrayFromElement(
                        element,
                        out ArrayOf<byte> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Int16 when TryGetInt16ArrayFromElement(
                        element,
                        out ArrayOf<short> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.UInt16 when TryGetUInt16ArrayFromElement(
                        element,
                        out ArrayOf<ushort> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Enumeration when TryGetEnumerationArrayFromElement(
                        element,
                        out ArrayOf<EnumValue> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Int32 when TryGetInt32ArrayFromElement(
                        element,
                        out ArrayOf<int> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.UInt32 when TryGetUInt32ArrayFromElement(
                        element,
                        out ArrayOf<uint> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Int64 when TryGetInt64ArrayFromElement(
                        element,
                        out ArrayOf<long> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.UInt64 when TryGetUInt64ArrayFromElement(
                        element,
                        out ArrayOf<ulong> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Float when TryGetFloatArrayFromElement(
                        element,
                        out ArrayOf<float> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Double when TryGetDoubleArrayFromElement(
                        element,
                        out ArrayOf<double> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.String when TryGetStringArrayFromElement(
                        element,
                        out ArrayOf<string?> v):
                        // Argument cannot be used due to nullability differences.
                        // MatrixOf<string?> and MatrixOf<string> share runtime layout;
                        // null elements are tolerated by Variant.
#pragma warning disable CS8620
                        value = Variant.From(v.ToMatrix(dims));
#pragma warning restore CS8620
                        return true;
                    case BuiltInType.DateTime when TryGetDateTimeArrayFromElement(
                        element,
                        out ArrayOf<DateTimeUtc> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Guid when TryGetGuidArrayFromElement(
                        element,
                        out ArrayOf<Uuid> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.ByteString when TryGetByteStringArrayFromElement(
                        element, out ArrayOf<ByteString> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.XmlElement when TryGetXmlElementArrayFromElement(
                        element,
                        out ArrayOf<XmlElement> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.NodeId when TryGetNodeIdArrayFromElement(
                        element,
                        out ArrayOf<NodeId> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.ExpandedNodeId when TryGetExpandedNodeIdArrayFromElement(
                        element,
                        out ArrayOf<ExpandedNodeId> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.StatusCode when TryGetStatusCodeArrayFromElement(
                        element,
                        out ArrayOf<StatusCode> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.QualifiedName when TryGetQualifiedNameArrayFromElement(
                        element,
                        out ArrayOf<QualifiedName> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.LocalizedText when TryGetLocalizedTextArrayFromElement(
                        element,
                        out ArrayOf<LocalizedText> v):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.DataValue when TryGetDataValueArrayFromElement(
                        element,
                        out ArrayOf<DataValue> v):
                        // Argument cannot be used due to nullability differences.
                        // MatrixOf<DataValue?> and MatrixOf<DataValue> share runtime layout;
                        // null elements are tolerated by Variant.
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.ExtensionObject when TryGetExtensionObjectArrayFromElement(
                        element,
                        out ArrayOf<ExtensionObject> v,
                        null, inVariant: true):
                        value = Variant.From(v.ToMatrix(dims));
                        return true;
                    case BuiltInType.Variant:
                    case BuiltInType.Number:
                    case BuiltInType.Integer:
                    case BuiltInType.UInteger:
                        if (TryGetVariantArrayFromElement(element, out ArrayOf<Variant> varray))
                        {
                            value = Variant.From(varray.ToMatrix(dims));
                            return true;
                        }
                        goto default;
                    case BuiltInType.DiagnosticInfo:
                        throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "Unsupported built in type for Variant content ({0}).",
                            typeInfo);
                    default:
                        if (typeInfo.BuiltInType <= BuiltInType.Enumeration)
                        {
                            value = default;
                            return false;
                        }
                        throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "Unexpected scalar built in type ({0}).",
                            typeInfo);
                }
            }
            catch (ArgumentException ex)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    ex,
                    "Invalid variant matrix dimensions ({0}): {1}",
                    typeInfo,
                    ex.Message);
            }
            finally
            {
                if (readRawValue)
                {
                    // Pop the array object
                    PopWrapper();
                }
            }
        }

        /// <summary>
        /// Get variant values from element
        /// </summary>
        /// <param name="element"></param>
        /// <param name="values"></param>
        /// <returns></returns>
        private bool TryGetVariantArrayFromElement(
            JsonElement element,
            out ArrayOf<Variant> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new Variant[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetVariantFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Get xml element from json element
        /// </summary>
        private bool TryGetXmlElementFromElement(
            JsonElement element,
            out XmlElement value)
        {
            // the root of the document is not a nesting level.
            return TryGetXmlElementFromElement(element, 1, out value);
        }

        /// <summary>
        /// Get xml body of the extension object on top of the stack from json element
        /// </summary>
        private bool TryGetXmlBodyFromElement(
            JsonElement element,
            out XmlElement value)
        {
            // neither the root of the document nor the object that holds the
            // body is a nesting level, as in the other codecs.
            return TryGetXmlElementFromElement(element, 2, out value);
        }

        /// <summary>
        /// Get xml element from json element. The nesting level it is read at is
        /// the stack including any captured outer frames, less <paramref name="uncountedFrames"/>
        /// and the objects entered with <see cref="PushWrapper"/>.
        /// </summary>
        private bool TryGetXmlElementFromElement(
            JsonElement element,
            int uncountedFrames,
            out XmlElement value)
        {
            if (TryGetStringFromElement(element, out string? xmlString))
            {
                uint nestingLevel = (uint)Math.Max(0, NestingLevel - uncountedFrames - m_wrappers);
                EncodingLimits.CheckXmlElementDepth(
                    xmlString,
                    EncodingLimits.GetMaxXmlElementDepth(Context, nestingLevel));
                value = new XmlElement(xmlString);
                return true;
            }
            value = XmlElement.Empty;
            return false;
        }

        /// <summary>
        /// Get xml element values from element
        /// </summary>
        private bool TryGetXmlElementArrayFromElement(
            JsonElement element,
            out ArrayOf<XmlElement> values)
        {
            if (TryGetArrayElements(element, out ArrayOf<JsonElement> elements))
            {
                if (elements.IsNull)
                {
                    values = default;
                    return true;
                }
                var result = new XmlElement[elements.Count];
                for (int i = 0; i < elements.Count; i++)
                {
                    if (!TryGetXmlElementFromElement(elements[i], out result[i]))
                    {
                        values = default;
                        return false;
                    }
                }
                values = result;
                return true;
            }
            values = default;
            return false;
        }

        /// <summary>
        /// Try get switch field from current element
        /// </summary>
        private bool TryGetSwitchFieldFromElement(
            JsonElement element,
            out string? fieldName,
            out uint value,
            IList<string>? switches = null)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    fieldName = default;
                    value = default;
                    return true;
                case JsonValueKind.Object:
                    fieldName = default;

                    // An absent SwitchField must stay "not present" (-1): reading
                    // it as selector 0 both indexed switches[-1] and made the
                    // name based Verbose fallback below unreachable.
                    long index = -1;
                    JsonElement switchFieldElement =
                        GetPropertyElement(JsonProperties.SwitchField);
                    if (switchFieldElement.ValueKind == JsonValueKind.Number &&
                        switchFieldElement.TryGetUInt32(out uint switchFieldIndex))
                    {
                        index = switchFieldIndex;
                    }

                    if (switches == null)
                    {
                        // No field names to resolve against, but the selector
                        // itself must still be reported when it was written.
                        value = index < 0 ? 0 : (uint)index;
                        return true;
                    }
                    if (index == 0)
                    {
                        // Selector zero selects no field at all.
                        value = 0;
                        return true;
                    }
                    if (index > switches.Count)
                    {
                        // Unknown selector - report it and let the caller reject it.
                        value = (uint)index;
                        return true;
                    }

                    if (index > 0)
                    {
                        // Switch field index found, resolve it
                        JsonElement valueElement = GetPropertyElement("Value");
                        if (valueElement.ValueKind == JsonValueKind.Undefined)
                        {
                            fieldName = switches[(int)(index - 1)];
                        }
                        else
                        {
                            fieldName = "Value";
                        }
                        value = (uint)index;
                        return true;
                    }

                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        if (property.NameEquals(JsonProperties.UaTypeId))
                        {
                            continue;
                        }
                        index = switches.IndexOf(property.Name);
                        if (index >= 0)
                        {
                            fieldName = property.Name;
                            value = (uint)(index + 1);
                            return true;
                        }
                    }
                    value = 0;
                    return true;
                default:
                    value = default;
                    fieldName = default;
                    return false;
            }
        }

        /// <summary>
        /// Try get encoding mask from the current object
        /// </summary>
        private bool TryGetEncodingMaskFromElement(
            JsonElement element,
            out uint value,
            IList<string>? masks = null)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    value = default;
                    return true;
                case JsonValueKind.Object:
                    JsonElement encodingMask =
                        GetPropertyElement(JsonProperties.EncodingMask);
                    if (encodingMask.ValueKind != JsonValueKind.Undefined &&
                        TryGetUInt32FromElement(encodingMask, out value))
                    {
                        return true;
                    }
                    value = default;
                    if (masks != null)
                    {
                        foreach (string fieldName in masks)
                        {
                            JsonElement found = GetPropertyElement(fieldName);
                            if (found.ValueKind != JsonValueKind.Undefined)
                            {
                                int index = masks.IndexOf(fieldName);
                                // The mask has 32 bits, 1 << 32 wraps to bit 0.
                                if (index is >= 0 and < 32)
                                {
                                    value |= 1u << index;
                                }
                            }
                        }
                    }
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        /// <summary>
        /// Get message from element
        /// </summary>
        /// <typeparam name="T">The type of the message to read</typeparam>
        public bool TryGetMessageFromElement<T>(JsonElement element, out T value)
            where T : IEncodeable
        {
            return TryGetMessageFromElement(element, null, out value);
        }

        /// <summary>
        /// Get a message, which may be one that <paramref name="createMessage"/>
        /// creates, from element.
        /// </summary>
        /// <typeparam name="T">The type of the message to read</typeparam>
        private bool TryGetMessageFromElement<T>(
            JsonElement element,
            Func<NodeId, IEncodeable?>? createMessage,
            out T value)
            where T : IEncodeable
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    if (m_options.UpdateNamespaceTable)
                    {
                        TryGetStringArrayFromElement(
                            GetPropertyElement("NamespaceUris"),
                            out ArrayOf<string?> namespaceUris);
                        TryGetStringArrayFromElement(
                            GetPropertyElement("ServerUris"),
                            out ArrayOf<string?> serverUris);
                        if (namespaceUris.Count > 0 || serverUris.Count > 0)
                        {
                            CheckMessageUriTables(namespaceUris, serverUris);
                            NamespaceTable namespaces =
                                namespaceUris.Count == 0
                                    ? Context.NamespaceUris
                                    : new NamespaceTable(namespaceUris.ToList().OfType<string>());
                            StringTable servers =
                                serverUris.Count == 0
                                    ? Context.ServerUris
                                    : new StringTable(serverUris.ToList().OfType<string>());

                            SetMappingTables(namespaces, servers);
                        }
                    }
                    // Messages are ExtensionObjects with a JSON encoded body (Part 6
                    // 5.4.9, 7.4.5), so the body fields follow the UaTypeId inline and
                    // there is no UaEncoding or UaBody field (Part 6 5.4.2.16).
                    if (GetPropertyElement(JsonProperties.UaEncoding).ValueKind ==
                            JsonValueKind.Undefined &&
                        GetPropertyElement(JsonProperties.UaBody).ValueKind ==
                            JsonValueKind.Undefined &&
                        TryGetNodeIdFromElement(
                            GetPropertyElement(JsonProperties.UaTypeId),
                            out NodeId typeId) &&
                        !typeId.IsNull)
                    {
                        if (createMessage?.Invoke(typeId) is T created)
                        {
                            value = created;
                            if (TryGetEncodeableFromElement(ref value, element))
                            {
                                return true;
                            }
                        }
                        else if (TryGetEncodeableFromElement(element, typeId, out value))
                        {
                            return true;
                        }
                    }
                    goto default;
                default:
                    value = default!;
                    return false;
            }
        }

        private ExtensionObject ReadOpaqueBody(
            IExtensionObjectCapturePolicy policy,
            ExpandedNodeId typeId,
            byte encoding,
            JsonElement element,
            JsonElement uaBody)
        {
            // UaTypeId is the DataType id, including for binary and XML. Mapping
            // it to an encoding id here would require activating the type.
            switch (encoding)
            {
                case 1 when TryGetByteStringFromElement(uaBody, out ByteString bytes) && !bytes.IsNull:
                    return ExtensionObject.FromCapture(new BinaryDecoder.ExtensionObjectCapture(
                        typeId, bytes, policy, new(this, NestingLevel, m_namespaceMappings, m_serverMappings),
                        ShareEncodeableCount(bytes.Length)));
                case 2 when TryGetXmlBodyFromElement(uaBody, out XmlElement xml) && !xml.IsEmpty:
                    return ExtensionObject.FromCapture(new XmlDecoder.ExtensionObjectCapture(
                        typeId, xml, policy, new(this, NestingLevel, m_namespaceMappings, m_serverMappings),
                        ShareEncodeableCount(xml.OuterXml?.Length ?? 0)));
                case 0 or 3:
                    // A compact default instance can contain only UaTypeId. A cold cache
                    // cannot distinguish it from a bodyless envelope before discovery.
                    return ExtensionObject.FromCapture(
                        new ExtensionObjectCapture(typeId, element.GetRawText(), policy, this));
                default:
                    throw new ServiceResultException(StatusCodes.BadDecodingError, "Invalid opaque JSON UaBody.");
            }
        }

        /// <summary>
        /// Validates the NamespaceUris and ServerUris a peer sent with a
        /// message before they become mapping tables. An empty or null entry,
        /// or a namespace table that does not start with the OPC UA namespace,
        /// made the table constructors throw exceptions other than
        /// ServiceResultException out of the decoder.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static void CheckMessageUriTables(
            ArrayOf<string?> namespaceUris,
            ArrayOf<string?> serverUris)
        {
            if (namespaceUris.Count > 0 &&
                namespaceUris[0] != Types.Namespaces.OpcUa)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadDecodingError,
                    "The first NamespaceUri of the message must be the OPC UA namespace.");
            }
            for (int ii = 0; ii < namespaceUris.Count; ii++)
            {
                if (string.IsNullOrEmpty(namespaceUris[ii]))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "NamespaceUris contains an empty URI.");
                }
            }
            for (int ii = 0; ii < serverUris.Count; ii++)
            {
                if (string.IsNullOrEmpty(serverUris[ii]))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "ServerUris contains an empty URI.");
                }
            }
        }

        /// <summary>
        /// Returns a default value or throws
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <exception cref="ServiceResultException"></exception>
#pragma warning disable IDE0060 // Remove unused parameter
        private T DefaultOrThrow<T>(T returnedValue, string? fieldName)
#pragma warning restore IDE0060 // Remove unused parameter
        {
            if (m_options.ParseStrict)
            {
                // Only name the field and the JSON kind found. Echoing the raw
                // JSON copied the whole (peer supplied) object into the message,
                // the ServiceFault and the logs.
                JsonElement current = m_stack.Count > 0 ? m_stack.Peek() : default;
                JsonValueKind kind = current.ValueKind;
                if (fieldName != null && kind == JsonValueKind.Object)
                {
                    kind = current.TryGetProperty(fieldName, out JsonElement field)
                        ? field.ValueKind
                        : JsonValueKind.Undefined;
                }
                throw ServiceResultException.Create(StatusCodes.BadDecodingError,
                    "Parsing encountered invalid information. {0}{1} cannot be decoded from JSON {2}.",
                    fieldName != null ? $"Field '{fieldName}' of type " : string.Empty,
                    typeof(T).Name,
                    kind);
            }
            return default!;
        }

        /// <summary>
        /// Try get top element or named element from object
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal JsonElement GetPropertyElement(string? fieldName)
        {
            if (m_stack.Count == 0)
            {
                throw ServiceResultException.Create(StatusCodes.BadDecodingError,
                    "Expected element at top of stack");
            }

            JsonElement o = m_stack.Peek();
            if (o.ValueKind != JsonValueKind.Object)
            {
                throw ServiceResultException.Create(StatusCodes.BadDecodingError,
                    "Expected object at top of stack");
            }
            else if (o.TryGetProperty(fieldName!, out JsonElement element))
            {
                return element;
            }
            else if (m_options.CaseInsensitivePropertyMatching && fieldName != null)
            {
                // Not compliant with Part 6, only done when opted in.
                foreach (JsonProperty property in o.EnumerateObject())
                {
                    if (property.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                    {
                        return property.Value;
                    }
                }
            }
            return default;
        }

        /// <summary>
        /// Get array elements
        /// </summary>
        /// <param name="element"></param>
        /// <param name="values"></param>
        /// <returns></returns>
        private bool TryGetArrayElements(
            JsonElement element,
            out ArrayOf<JsonElement> values)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    values = default;
                    return true; // Default is empty array
                case JsonValueKind.Array:
                    int length = element.GetArrayLength();
                    if (length == 0)
                    {
                        values = [];
                        return true;
                    }
                    CheckArrayLength(length);
                    var result = new JsonElement[length];
                    int index = 0;
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        // Part 6 5.4.5: a one-dimensional array is a JSON array of
                        // its elements, a matrix is a flat JSON array with the
                        // Dimensions beside it. Nested JSON arrays are neither
                        // and used to be flattened silently.
                        if (item.ValueKind == JsonValueKind.Array)
                        {
                            values = default;
                            return false;
                        }
                        result[index++] = item;
                    }
                    values = result;
                    return true;
                default:
                    values = default;
                    return false;
            }
        }

        /// <summary>
        /// The JSON decoder used to enforce no payload limits at all. Zero means
        /// unlimited, matching every other codec.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckArrayLength(int length)
        {
            if (Context.MaxArrayLength > 0 && length > Context.MaxArrayLength)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxArrayLength {0} < {1}",
                    Context.MaxArrayLength,
                    length);
            }
        }

        /// <summary>
        /// Checks a decoded byte string against MaxByteStringLength.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckByteStringLength(int length)
        {
            if (Context.MaxByteStringLength > 0 && length > Context.MaxByteStringLength)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxByteStringLength {0} < {1}",
                    Context.MaxByteStringLength,
                    length);
            }
        }

        /// <summary>
        /// Checks a decoded string against MaxStringLength.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckStringLength(string? value)
        {
            EncodingLimits.CheckStringLength(Context.MaxStringLength, value);
        }

        /// <summary>
        /// Checks the identifier of a NodeId decoded from its string form
        /// against the limits UA Binary applies to it: MaxStringLength for a
        /// String identifier and MaxByteStringLength for an Opaque one.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckNodeIdLength(NodeId nodeId)
        {
            if (nodeId.TryGetValue(out string identifier))
            {
                CheckStringLength(identifier);
            }
            else if (nodeId.TryGetValue(out ByteString opaque))
            {
                CheckByteStringLength(opaque.Length);
            }
        }

        /// <summary>
        /// Create parsing options
        /// </summary>
        private static JsonDocumentOptions ParseOptions(int maxDepth)
        {
            return new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
#if !NET || NET10_0_OR_GREATER
                // Part 6 5.4.2.16: decoders shall report a decoding error if a
                // JSON object has multiple fields with the same name.
                AllowDuplicateProperties = false,
#endif
                MaxDepth = maxDepth
            };
        }

        /// <summary>
        /// Rejects a JSON object with multiple fields of the same name (Part 6
        /// 5.4.2.16). The System.Text.Json of net8.0 and net9.0 has no parser
        /// option for it, so the parsed document is walked once instead;
        /// elsewhere the parser rejects duplicates itself.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static void CheckDuplicateProperties(JsonDocument document)
        {
#if NET && !NET10_0_OR_GREATER
            var pending = new Stack<JsonElement>();
            pending.Push(document.RootElement);
            HashSet<string>? names = null;
            while (pending.Count > 0)
            {
                JsonElement element = pending.Pop();
                if (element.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        pending.Push(item);
                    }
                }
                else if (element.ValueKind == JsonValueKind.Object)
                {
                    names ??= new HashSet<string>(StringComparer.Ordinal);
                    names.Clear();
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        if (!names.Add(property.Name))
                        {
                            document.Dispose();
                            throw ServiceResultException.Create(
                                StatusCodes.BadDecodingError,
                                "Duplicate property in JSON object.");
                        }
                        pending.Push(property.Value);
                    }
                }
            }
#else
            _ = document;
#endif
        }

        /// <summary>
        /// Handle parser exceptions
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        [DoesNotReturn]
        private static void HandleParsingError(Exception ex)
        {
            switch (ex)
            {
                case ServiceResultException sre:
                    // A validation failure raised after parsing.
                    throw sre;
                case JsonException jre when jre.Message.Contains(
                    "maximum configured depth",
                    StringComparison.Ordinal):
                    throw new ServiceResultException(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "Invalid json document.", jre);
                default:
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError,
                        "Invalid json document.", ex);
            }
        }

        private readonly ILogger m_logger;
        private uint m_outerDepth;
        private ushort[]? m_namespaceMappings;
        private ushort[]? m_serverMappings;
        private bool m_undefinedIndexesAreUnknown;
        private bool m_keepsMappingsWithBodies;

        // Shared by the decoders of the binary and XML bodies embedded in this message.
        private DecoderRecoveries? m_bodyRecoveries;
        private long m_bodyLength;
        private readonly long m_inputLength;
        private readonly Stack<JsonElement> m_stack = new();
        private int m_wrappers;
        private readonly JsonDocument m_document;
        private readonly JsonDecoderOptions m_options;
        private bool m_disposed;

        /// <summary>
        /// Retains an inline JSON body and the options in effect when it was read.
        /// </summary>
        internal sealed class ExtensionObjectCapture : ExtensionObjectCaptureBase
        {
            /// <summary>
            /// Snapshots mutable JSON options and shares the budget for embedded binary values.
            /// </summary>
            internal ExtensionObjectCapture(
                ExpandedNodeId typeId, string json, IExtensionObjectCapturePolicy policy, JsonDecoder? decoder = null)
                : base(new ExtensionObject(typeId, json), Encoding.UTF8.GetByteCount(json), policy,
                    new(decoder, decoder?.NestingLevel ?? 0, decoder?.m_namespaceMappings, decoder?.m_serverMappings))
            {
                m_options = decoder == null ? null : decoder.m_options with { };
                m_recoveries = decoder?.ShareEncodeableCount(0);
                m_outerWrappers = decoder?.m_wrappers ?? 0;
            }

            /// <inheritdoc/>
            protected override IEncodeable? DecodeBody(IServiceMessageContext context, IEncodeableType activator)
            {
                if (!Raw.TryGetAsJson(out string? json))
                {
                    return null;
                }
                using var decoder = new JsonDecoder(json, context, m_options)
                {
                    m_namespaceMappings = NamespaceMappings,
                    m_serverMappings = ServerMappings,
                    m_bodyRecoveries = m_recoveries?.ForDecode(IsReplay),
                    m_outerDepth = NestingLevel > 0 ? NestingLevel - 1 : 0,
                    m_wrappers = m_outerWrappers
                };
                JsonElement body = decoder.Root;
                if (!decoder.m_options.ParseStrict && decoder.GetPropertyElement(JsonProperties.UaBody) is
                    { ValueKind: not JsonValueKind.Undefined } uaBody)
                {
                    body = uaBody;
                    decoder.m_outerDepth++;
                    decoder.m_wrappers++;
                }
                decoder.m_stack.Pop();
                return body.ValueKind == JsonValueKind.Object &&
                    decoder.TryGetEncodeableFromElement(body, Raw.TypeId, out IEncodeable value) ? value : null;
            }

            /// <summary>
            /// Reads the standalone JSON body supplied to an unbound ExtensionObject. A body with
            /// the indexes of other tables supplies its <paramref name="mapped"/> state.
            /// </summary>
            internal static IEncodeable? DecodeJson(
                ExpandedNodeId typeId, string json, IServiceMessageContext context,
                MappedExtensionObjectBody? mapped = null)
            {
                using var decoder = new JsonDecoder(
                    "{\"" + JsonProperties.UaBody + "\":" + json + "}",
                    context,
                    new JsonDecoderOptions { UpdateNamespaceTable = mapped?.AppendUris == true });
                if (mapped != null)
                {
                    decoder.SetIndexMappings(mapped.NamespaceMappings, mapped.ServerMappings, keepWithBodies: true);
                }
                return decoder.ReadEncodeable<IEncodeable>(JsonProperties.UaBody, typeId);
            }

            private readonly JsonDecoderOptions? m_options;
            private readonly DecoderRecoveries? m_recoveries;
            private readonly int m_outerWrappers;
        }
    }
}
