// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Opc.Ua.Types;

namespace Opc.Ua
{
    /// <summary>
    /// Writes types as json
    /// </summary>
    public sealed class JsonEncoder : IEncoder
    {
        /// <summary>
        /// Create a new encoder
        /// </summary>
        public JsonEncoder(
            Stream stream,
            IServiceMessageContext context,
            JsonEncoderOptions? options = null)
            : this(context, stream, options)
        {
        }

        /// <summary>
        /// Create a new encoder over a <see cref="IBufferWriter{T}"/>
        /// </summary>
        public JsonEncoder(
            IBufferWriter<byte> writer,
            IServiceMessageContext context,
            JsonEncoderOptions? options = null)
        {
            if (writer == null)
            {
                throw new ArgumentNullException(nameof(writer));
            }

            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_options = options ?? JsonEncoderOptions.Verbose;
            m_stream = null;
            m_pooledBufferWriter = null;
            m_leaveOpen = false;
            m_writer = RentJsonWriter(writer, m_options.Indented);
            m_writerIsPooled = true;

            StartObject();
        }

        /// <summary>
        /// Create a new encoder over internally managed memory
        /// </summary>
        public JsonEncoder(
            IServiceMessageContext context,
            JsonEncoderOptions? options = null)
            : this(context, null, options)
        {
        }

        /// <summary>
        /// Create a new encoder over a <see cref="Utf8JsonWriter"/>
        /// </summary>
        public JsonEncoder(
            Utf8JsonWriter writer,
            IServiceMessageContext context,
            JsonEncoderOptions? options = null)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_options = options ?? JsonEncoderOptions.Verbose;
            m_stream = null;
            m_pooledBufferWriter = null;
            m_writer = writer;

            StartObject();
        }

        /// <summary>
        /// Create an encoder over a stream or optionally create internal buffer
        /// </summary>
        private JsonEncoder(
            IServiceMessageContext context,
            Stream? stream = null,
            JsonEncoderOptions? options = null)
        {
            Context = context ?? throw new ArgumentNullException(nameof(context));
            m_options = options ?? JsonEncoderOptions.Verbose;

            if (stream == null)
            {
                m_stream = null;
                m_pooledBufferWriter = new PooledBufferWriter();
                m_leaveOpen = false;
                m_writer = new Utf8JsonWriter(m_pooledBufferWriter, new JsonWriterOptions
                {
                    SkipValidation = true,
                    Indented = m_options.Indented
                });
            }
            else
            {
                m_stream = stream;
                m_pooledBufferWriter = null;
                m_leaveOpen = true;
                m_writer = RentJsonWriter(m_stream, m_options.Indented);
                m_writerIsPooled = true;
            }

            StartObject();
        }

        /// <summary>
        /// Create an encoder that continues the object <paramref name="outer"/> is writing,
        /// with another context. It owns nothing and is not closed.
        /// </summary>
        private JsonEncoder(JsonEncoder outer, IServiceMessageContext context)
        {
            Context = context;
            m_options = outer.m_options;
            m_writer = outer.m_writer;
            m_messageStart = outer.m_messageStart;
        }

        /// <inheritdoc/>
        public EncodingType EncodingType => EncodingType.Json;

        /// <inheritdoc/>
        /// <remarks>
        /// Only the CompactEncoding omits fields with a default value; the
        /// VerboseEncoding includes all fields (OPC 10000-6 5.4.1, 5.4.2.1).
        /// </remarks>
        public bool CanOmitFields => m_options.IgnoreDefaultValues;

        /// <inheritdoc/>
        public IServiceMessageContext Context { get; }

        /// <summary>
        /// Destination profile for opaque body compatibility checks.
        /// </summary>
        internal JsonEncoderOptions Options => m_options;

        /// <inheritdoc/>
        public void Dispose()
        {
            if (!m_disposed)
            {
                Close();
            }
        }

        /// <inheritdoc/>
        public int Close()
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException("Encoder has been disposed already.");
            }

            EndObject();
            m_writer.Flush();
            int length = (int)m_writer.BytesCommitted;

            DisposeWriterAndBuffer();
            m_disposed = true;
            return length;
        }

        /// <inheritdoc/>
        public string CloseAndReturnText()
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException("Encoder has been disposed already.");
            }
            try
            {
                if (m_pooledBufferWriter == null && m_stream is not MemoryStream)
                {
                    throw new NotSupportedException(
                        "Cannot get text from encoder created with external stream.");
                }
                EndObject();
                m_writer.Flush();
                if (m_pooledBufferWriter != null)
                {
                    return m_pooledBufferWriter.GetText();
                }
                return Encoding.UTF8.GetString(((MemoryStream)m_stream!).ToArray());
            }
            finally
            {
                DisposeWriterAndBuffer();
                m_disposed = true;
            }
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
                m_namespaceMappings = namespaceUris.CreateMapping(Context.NamespaceUris, false);
            }

            m_serverMappings = null;

            if (serverUris != null && Context.ServerUris != null)
            {
                m_serverMappings = serverUris.CreateMapping(Context.ServerUris, false);
            }
            // the message can have more indexes than the mappings
            m_writtenNamespaceUris = namespaceUris;
            m_writtenServerUris = serverUris;
            m_undefinedIndexesAreUnknown = false;
        }

        /// <summary>
        /// Writes the fields of a value whose namespace and server indexes are those of another
        /// context than the one of this encoder.
        /// </summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="value">The value.</param>
        /// <param name="context">The context the value belongs to. If there is a mapping, its
        /// tables get the URIs they do not have of the JSON bodies that are decoded to translate
        /// the indexes in them.</param>
        /// <param name="namespaceMappings">The namespace index to write for each index in
        /// <paramref name="context"/>, <see cref="IndexMapping.Unknown"/> for the indexes beyond its end;
        /// <c>null</c> to write the indexes as they are. It only applies to an index that is not
        /// written as a URI.</param>
        /// <param name="serverMappings">The server index to write for each index in
        /// <paramref name="context"/>, like <paramref name="namespaceMappings"/>.</param>
        /// <param name="definedNamespaces">The number of namespace indexes the value can use if
        /// <paramref name="context"/> got others since the value was created. An index from there on
        /// is written as <see cref="IndexMapping.Unknown"/>. <c>null</c> for those of the mapping, or
        /// of <paramref name="context"/> if there is none.</param>
        /// <param name="definedServers">The number of server indexes the value can use, like
        /// <paramref name="definedNamespaces"/>.</param>
        /// <exception cref="ServiceResultException"> with <see cref="StatusCodes.BadEncodingError"/>
        /// if there is a mapping and the value has an ExtensionObject whose body cannot be decoded to
        /// translate the indexes in it.</exception>
        internal void WriteFields<T>(
            T value,
            IServiceMessageContext context,
            ushort[]? namespaceMappings,
            ushort[]? serverMappings,
            int? definedNamespaces = null,
            int? definedServers = null) where T : IEncodeable
        {
#pragma warning disable CA2000 // Dispose would end the object this encoder is still writing
            var encoder = new JsonEncoder(this, context)
            {
                m_namespaceMappings = namespaceMappings,
                m_serverMappings = serverMappings,
                m_undefinedIndexesAreUnknown = true,
                // a URI that is appended while the value is written defines no index in it
                m_definedNamespaces = definedNamespaces ??
                    namespaceMappings?.Length ?? context.NamespaceUris.Count,
                m_definedServers = definedServers ?? serverMappings?.Length ?? context.ServerUris.Count,
                // also a mapping that keeps its indexes changes those beyond its end
                m_translatesBodies = namespaceMappings != null || serverMappings != null
            };
#pragma warning restore CA2000
            value.Encode(encoder);
        }

        /// <inheritdoc/>
        public void EncodeMessage<T>(T message) where T : IEncodeable, new()
        {
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            WriteMessage(message, message.TypeId);
        }

        /// <inheritdoc/>
        public void EncodeMessage<T>(T message, ExpandedNodeId encodeableTypeId)
            where T : IEncodeable
        {
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            WriteMessage(message, encodeableTypeId);
        }

        /// <summary>
        /// Encodes a message with the envelope of the OpenAPI mapping (Part 6 G.3): the
        /// ServiceId, the LocaleIds of a request and the message in the Body. Like
        /// <see cref="EncodeMessage{T}(T, ExpandedNodeId)"/> it must fit into MaxMessageSize.
        /// </summary>
        /// <typeparam name="T">The type of the message.</typeparam>
        /// <param name="message">The message.</param>
        /// <param name="localeIds">The locales, not written if null.</param>
        /// <exception cref="ServiceResultException">The message exceeds a limit.</exception>
        internal void EncodeMessageWithServiceId<T>(T message, ArrayOf<string?> localeIds)
            where T : IEncodeable
        {
            m_messageStart = m_writer.BytesCommitted + m_writer.BytesPending;
            try
            {
                WriteNodeId("ServiceId", ExpandedNodeId.ToNodeId(message.TypeId, Context.NamespaceUris));
                if (!localeIds.IsNull)
                {
                    WriteStringArray("LocaleIds", localeIds!);
                }
                WriteEncodeable("Body", message, message.TypeId);
                CheckMessageSize();
            }
            finally
            {
                m_messageStart = -1;
            }
        }

        /// <summary>
        /// Messages are encoded as ExtensionObjects (Part 6 5.4.9): the UaTypeId
        /// followed by the fields of the JSON encoded body inline, without the
        /// UaEncoding and UaBody fields that only exist for Binary and XML
        /// bodies (Part 6 5.4.2.16). Like the BinaryEncoder the message must
        /// fit into MaxMessageSize.
        /// </summary>
        /// <typeparam name="T">The type of the message.</typeparam>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteMessage<T>(T message, ExpandedNodeId typeId)
            where T : IEncodeable
        {
            m_messageStart = m_writer.BytesCommitted + m_writer.BytesPending;
            try
            {
                if (CanWriteUaTypeId(typeId))
                {
                    WriteUaTypeId(typeId);
                }
                message.Encode(this);
                CheckMessageSize();
            }
            finally
            {
                m_messageStart = -1;
            }
        }

        /// <inheritdoc/>
        public void WriteBoolean(string? fieldName, bool value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                m_writer.WriteBooleanValue(value);
            }
        }

        /// <inheritdoc/>
        public void WriteBooleanArray(string? fieldName, ArrayOf<bool> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteBooleanArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteByte(string? fieldName, byte value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                m_writer.WriteNumberValue(value);
            }
        }

        /// <inheritdoc/>
        public void WriteByteString(string? fieldName, ByteString value)
        {
            if (value.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            CheckByteStringLength(value.Length);
            m_writer.WritePropertyName(fieldName!);
            m_writer.WriteStringValue(value.ToBase64());
        }

#if NET5_0_OR_GREATER
        /// <inheritdoc/>
        public void WriteByteString(string? fieldName, ReadOnlySpan<byte> value)
        {
            WriteByteString(fieldName, ByteString.From(value));
        }
#endif

        /// <inheritdoc/>
        public void WriteByteStringArray(string? fieldName, ArrayOf<ByteString> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteByteStringArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteByteArray(string? fieldName, ArrayOf<byte> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteByteArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteDataValue(string? fieldName, in DataValue value)
        {
            if (value.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteDataValue(value);
        }

        /// <inheritdoc/>
        public void WriteDataValueArray(string? fieldName, ArrayOf<DataValue> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteDataValueArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteDateTime(string? fieldName, DateTimeUtc value)
        {
            if (value == default)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteDateTime(value);
        }

        /// <inheritdoc/>
        public void WriteDateTimeArray(string? fieldName, ArrayOf<DateTimeUtc> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteDateTimeArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteDiagnosticInfo(string? fieldName, DiagnosticInfo? value)
        {
            if (value == null)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteDiagnosticInfo(value, 0);
        }

        /// <inheritdoc/>
        public void WriteDiagnosticInfoArray(string? fieldName, ArrayOf<DiagnosticInfo> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteDiagnosticInfoArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteDouble(string? fieldName, double value)
        {
            if (m_options.IgnoreDefaultValues && Math.Abs(value) < double.Epsilon)
            {
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteDouble(value);
        }

        /// <inheritdoc/>
        public void WriteDoubleArray(string? fieldName, ArrayOf<double> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteDoubleArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteEnumerated<T>(string? fieldName, T value)
             where T : struct, Enum
        {
            m_writer.WritePropertyName(fieldName!);
            WriteEnumerated(value);
        }

        /// <inheritdoc/>
        public void WriteEnumerated(string? fieldName, EnumValue value)
        {
            m_writer.WritePropertyName(fieldName!);
            WriteEnumerated(value);
        }

        /// <inheritdoc/>
        public void WriteEnumeratedArray<T>(string? fieldName, ArrayOf<T> values)
             where T : struct, Enum
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteEnumeratedArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteEnumeratedArray(string? fieldName, ArrayOf<EnumValue> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteEnumeratedArray(values);
            }
        }
        /// <inheritdoc/>
        public void WriteExpandedNodeId(string? fieldName, ExpandedNodeId value)
        {
            if (value.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteExpandedNodeId(value);
        }

        /// <inheritdoc/>
        public void WriteExpandedNodeIdArray(string? fieldName,
            ArrayOf<ExpandedNodeId> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteExpandedNodeIdArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteExtensionObject(string? fieldName, ExtensionObject value)
        {
            value.ValidateForwarding(this, m_namespaceMappings, m_serverMappings);
            // check for null.
            if (value.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteExtensionObjectCore(value);
        }

        /// <inheritdoc/>
        public void WriteExtensionObjectArray(string? fieldName,
            ArrayOf<ExtensionObject> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteExtensionObjectArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteFloat(string? fieldName, float value)
        {
            if (m_options.IgnoreDefaultValues && Math.Abs(value) < float.Epsilon)
            {
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteFloat(value);
        }

        /// <inheritdoc/>
        public void WriteFloatArray(string? fieldName, ArrayOf<float> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteFloatArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteGuid(string? fieldName, Uuid value)
        {
            if (value == Uuid.Empty)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            m_writer.WriteStringValue(value.ToString());
        }

        /// <inheritdoc/>
        public void WriteGuidArray(string? fieldName, ArrayOf<Uuid> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteGuidArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteInt16(string? fieldName, short value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                m_writer.WriteNumberValue(value);
            }
        }

        /// <inheritdoc/>
        public void WriteInt16Array(string? fieldName, ArrayOf<short> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteInt16Array(values);
            }
        }

        /// <inheritdoc/>
        public void WriteInt32(string? fieldName, int value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                m_writer.WriteNumberValue(value);
            }
        }

        /// <inheritdoc/>
        public void WriteInt32Array(string? fieldName, ArrayOf<int> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteInt32Array(values);
            }
        }

        /// <inheritdoc/>
        public void WriteInt64(string? fieldName, long value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                WriteInt64(value);
            }
        }

        /// <inheritdoc/>
        public void WriteInt64Array(string? fieldName, ArrayOf<long> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteInt64Array(values);
            }
        }

        /// <inheritdoc/>
        public void WriteLocalizedText(string? fieldName, LocalizedText value)
        {
            if (IsJsonNull(value))
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteLocalizedText(value);
        }

        /// <inheritdoc/>
        public void WriteLocalizedTextArray(string? fieldName,
            ArrayOf<LocalizedText> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteLocalizedTextArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteNodeId(string? fieldName, NodeId value)
        {
            if (value.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteNodeId(value);
        }

        /// <inheritdoc/>
        public void WriteNodeIdArray(string? fieldName, ArrayOf<NodeId> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteNodeIdArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteQualifiedName(string? fieldName, QualifiedName value)
        {
            if (value.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteQualifiedName(value);
        }

        /// <inheritdoc/>
        public void WriteQualifiedNameArray(string? fieldName, ArrayOf<QualifiedName> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteQualifiedNameArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteSByte(string? fieldName, sbyte value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                m_writer.WriteNumberValue(value);
            }
        }

        /// <inheritdoc/>
        public void WriteSByteArray(string? fieldName,
            ArrayOf<sbyte> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteSByteArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteStatusCode(string? fieldName, StatusCode value)
        {
            if (value.Equals(StatusCodes.Good, StatusCodeComparison.AllBits) &&
                m_options.IgnoreDefaultValues)
            {
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteStatusCode(value);
        }

        /// <inheritdoc/>
        public void WriteStatusCodeArray(string? fieldName, ArrayOf<StatusCode> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteStatusCodeArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteEncodeable<T>(string? fieldName, T value)
            where T : IEncodeable, new()
        {
            WriteEncodeable(fieldName, value, default);
        }

        /// <inheritdoc/>
        public void WriteEncodeable<T>(string? fieldName, T value, ExpandedNodeId encodeableTypeId)
            where T : IEncodeable
        {
            // a value type is never null, also when it equals its default.
            if (value is null)
            {
                WriteNull(fieldName);
                return;
            }
            if (!string.IsNullOrEmpty(fieldName))
            {
                m_writer.WritePropertyName(fieldName!);
            }
            StartObject();
            value.Encode(this);
            EndObject();
        }

        /// <inheritdoc/>
        public void WriteEncodeableAsExtensionObject<T>(string? fieldName, T value)
            where T : IEncodeable
        {
            // a value type is never null, also when it equals its default.
            if (value is null)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteEncodeableAsExtensionObject(value);
        }

        /// <inheritdoc/>
        public void WriteEncodeableArrayAsExtensionObjects<T>(string? fieldName, ArrayOf<T> values)
            where T : IEncodeable
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteEncodeableArrayAsExtensionObjects(values);
            }
        }

        /// <inheritdoc/>
        public void WriteEncodeableArray<T>(string? fieldName, ArrayOf<T> values)
            where T : IEncodeable, new()
        {
            WriteEncodeableArray(fieldName, values, default);
        }

        /// <inheritdoc/>
        public void WriteEncodeableArray<T>(string? fieldName,
            ArrayOf<T> values,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteEncodeableArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteEncodeableMatrix<T>(string? fieldName, MatrixOf<T> values)
            where T : IEncodeable, new()
        {
            WriteEncodeableMatrix(fieldName, values, default);
        }

        /// <inheritdoc/>
        public void WriteEncodeableMatrix<T>(string? fieldName,
            MatrixOf<T> values,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            if (values.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            // The inline matrix has at least two dimensions (5.4.5, 5.2.5)
            // and a shape the decoder accepts (limits also for empty ones).
            int[] dimensions = MatrixOf.GetValidatedInlineMatrixDimensions(
                values.Dimensions,
                values.Count,
                Context.MaxArrayLength);
            m_writer.WritePropertyName(fieldName!);
            StartObject();
            WriteInt32Array(JsonProperties.Dimensions, dimensions);
            m_writer.WritePropertyName(JsonProperties.Array);
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteEncodeable(values.Span[i]);
            }
            EndArray();
            EndObject();
        }

        /// <inheritdoc/>
        public void WriteUInt16(string? fieldName, ushort value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                m_writer.WriteNumberValue(value);
            }
        }

        /// <inheritdoc/>
        public void WriteUInt16Array(string? fieldName, ArrayOf<ushort> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteUInt16Array(values);
            }
        }

        /// <inheritdoc/>
        public void WriteUInt32(string? fieldName, uint value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                m_writer.WriteNumberValue(value);
            }
        }

        /// <inheritdoc/>
        public void WriteUInt32Array(string? fieldName, ArrayOf<uint> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteUInt32Array(values);
            }
        }

        /// <inheritdoc/>
        public void WriteUInt64(string? fieldName, ulong value)
        {
            if (WriteValueProperty(fieldName, value))
            {
                WriteUInt64(value);
            }
        }

        /// <inheritdoc/>
        public void WriteUInt64Array(string? fieldName, ArrayOf<ulong> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteUInt64Array(values);
            }
        }

        /// <inheritdoc/>
        public void WriteString(string? fieldName, string? value)
        {
            if (value == null)
            {
                WriteNull(fieldName);
                return;
            }
            CheckStringLength(value);
            m_writer.WritePropertyName(fieldName!);
            m_writer.WriteStringValue(value);
        }

        /// <inheritdoc/>
        public void WriteStringArray(string? fieldName,
            ArrayOf<string> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteStringArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteVariant(string? fieldName, in Variant value)
        {
            if (value.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            // A Variant is BaseDataType, so its UaType is kept also in RawData (5.4.1)
            WriteVariant(value);
        }

        /// <inheritdoc/>
        public void WriteVariantArray(string? fieldName, ArrayOf<Variant> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                // A Variant is BaseDataType, so its UaType is kept also in RawData (5.4.1)
                WriteVariantArray(values);
            }
        }

        /// <inheritdoc/>
        public void WriteVariantValue(string? fieldName, in Variant value)
        {
            // No UaType is written here, so the decoder takes the value rank from the
            // metadata and a null array can be omitted like any other null array field.
            bool isNullArray = !value.TypeInfo.IsScalar && value.ValueIsDefaultOrNull;
            // This is a structure field, not the Value of a Variant, so the omission
            // follows the options like every other field (Part 6 5.4.2.1).
            if ((m_options.IgnoreDefaultValues && value.ValueIsDefaultOrNull) ||
                (m_options.IgnoreNullValues && (isNullArray || IsNullVariantValue(value))))
            {
                return;
            }
            if (value.IsNull ||
                (!value.TypeInfo.IsScalar &&
                    value.IsInlineMatrix(out bool isNullMatrix) &&
                    isNullMatrix))
            {
                // A null matrix field is encoded like a null array, the way
                // WriteEncodeableMatrix encodes it (OPC 10000-6 5.4.5).
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteVariantContents(in value, true);
        }

        /// <inheritdoc/>
        public void WriteXmlElement(string? fieldName, XmlElement value)
        {
            if (value.IsNull)
            {
                WriteNull(fieldName);
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            WriteXmlElement(value);
        }

        /// <inheritdoc/>
        public void WriteXmlElementArray(string? fieldName, ArrayOf<XmlElement> values)
        {
            if (WriteArrayProperty(fieldName, values))
            {
                WriteXmlElementArray(values);
            }
        }

        /// <summary>
        /// Encodes a message in a stream.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="message"/> is <c>null</c>.</exception>
        public static ArraySegment<byte> EncodeMessage<T>(
            T message,
            byte[] buffer,
            IServiceMessageContext context) where T : IEncodeable
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            using var stream = new MemoryStream(buffer, true);
            using var encoder = new JsonEncoder(stream, context);
            // encode message
            encoder.EncodeMessage(message, message.TypeId);
            int length = encoder.Close();

            return new ArraySegment<byte>(buffer, 0, length);
        }

        /// <summary>
        /// Write boolean values
        /// </summary>
        /// <param name="values"></param>
        private void WriteBooleanArray(ArrayOf<bool> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                m_writer.WriteBooleanValue(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write byte string
        /// </summary>
        /// <param name="value"></param>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteByteString(ByteString value)
        {
            if (value.IsNull)
            {
                m_writer.WriteNullValue();
                return;
            }
            CheckByteStringLength(value.Length);
            m_writer.WriteStringValue(value.ToBase64());
        }

        /// <summary>
        /// Write byte string values
        /// </summary>
        /// <param name="values"></param>
        private void WriteByteStringArray(ArrayOf<ByteString> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteByteString(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write byte values
        /// </summary>
        /// <param name="values"></param>
        private void WriteByteArray(ArrayOf<byte> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                m_writer.WriteNumberValue(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write data value
        /// </summary>
        /// <param name="value"></param>
        private void WriteDataValue(in DataValue value)
        {
            if (value.IsNull)
            {
                // No payload (default(DataValue)) — write JSON null. An
                // explicitly constructed empty DataValue (IsNull == false,
                // all fields default) still writes "{}" below.
                m_writer.WriteNullValue();
                return;
            }

            StartObject();
            // The DataValue is an encoded variant with extra fields in essence.
            // https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.2.18
            // Write the UaType field, Value and then Dimension (last one is
            // written inside the WriteVariantContents.
            if (!value.WrappedValue.TypeInfo.IsUnknown &&
                value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Null)
            {
                // RawData omits only this outermost UaType; nested Variants and
                // ExtensionObjects keep their type artifacts (5.4.1).
                if (!m_options.SuppressArtifacts)
                {
                    WriteVariantUaTypeByte(value.WrappedValue);
                }
                if (!IsNullVariantValue(value.WrappedValue))
                {
                    m_writer.WritePropertyName(JsonProperties.Value);
                    WriteVariantContents(value.WrappedValue, false);
                }
            }
            // Now write the remainder of the data value fields
            if (!value.StatusCode.Equals(StatusCodes.Good, StatusCodeComparison.AllBits))
            {
                WriteStatusCode(JsonProperties.Status, value.StatusCode);
            }
            // Picoseconds refine their timestamp (Part 6 5.4.2.18) and are ignored
            // when the timestamp is missing (5.2.2.17), so they are dropped like
            // the BinaryEncoder does instead of failing the whole message.
            if (value.SourceTimestamp != DateTimeUtc.MinValue)
            {
                WriteDateTime(JsonProperties.SourceTimestamp, value.SourceTimestamp);
                if (value.SourcePicoseconds != 0)
                {
                    WriteUInt16(JsonProperties.SourcePicoseconds, value.SourcePicoseconds);
                }
            }
            if (value.ServerTimestamp != DateTimeUtc.MinValue)
            {
                WriteDateTime(JsonProperties.ServerTimestamp, value.ServerTimestamp);
                if (value.ServerPicoseconds != 0)
                {
                    WriteUInt16(JsonProperties.ServerPicoseconds, value.ServerPicoseconds);
                }
            }

            EndObject();
        }

        /// <summary>
        /// Write data value values
        /// </summary>
        /// <param name="values"></param>
        private void WriteDataValueArray(ArrayOf<DataValue> values)
        {
            StartArray(values.Count);
            ReadOnlySpan<DataValue> span = values.Span;
            for (int i = 0; i < span.Length; i++)
            {
                WriteDataValue(in span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write date time value
        /// </summary>
        /// <param name="value"></param>
        private void WriteDateTime(DateTimeUtc value)
        {
            // TODO: Optimize using datetimeutc
            //  m_writer.WriteStringValue(value.ToString(
            //      "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
            //      CultureInfo.InvariantCulture));

            if (value <= DateTimeUtc.MinValue)
            {
                m_writer.WriteStringValue("0001-01-01T00:00:00Z");
            }
            else if (value >= DateTimeUtc.MaxValue)
            {
                m_writer.WriteStringValue("9999-12-31T23:59:59Z");
            }
            else
            {
#if NET6_0_OR_GREATER
                Span<char> valueString = stackalloc char[DateTimeHelper.DateTimeRoundTripKindLength];
                DateTimeHelper.ConvertUniversalTimeToString((DateTime)value, valueString, out int charsWritten);
                m_writer.WriteStringValue(valueString[..charsWritten]);
#else
                m_writer.WriteStringValue(DateTimeHelper.ConvertUniversalTimeToString((DateTime)value));
#endif
            }
        }

        /// <summary>
        /// Write date time values
        /// </summary>
        private void WriteDateTimeArray(ArrayOf<DateTimeUtc> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteDateTime(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write diagnostic info
        /// </summary>
        private void WriteDiagnosticInfo(DiagnosticInfo value, int depth = 0)
        {
            if (value == null)
            {
                m_writer.WriteNullValue();
                return;
            }

            StartObject();
            // Diagnostic indices default to -1; zero is the first string-table entry.
            if (value.SymbolicId >= 0)
            {
                m_writer.WriteNumber(JsonProperties.SymbolicId, value.SymbolicId);
            }
            if (value.NamespaceUri >= 0)
            {
                m_writer.WriteNumber(JsonProperties.NamespaceUri, value.NamespaceUri);
            }
            if (value.Locale >= 0)
            {
                m_writer.WriteNumber(JsonProperties.Locale, value.Locale);
            }
            if (value.LocalizedText >= 0)
            {
                m_writer.WriteNumber(JsonProperties.LocalizedText, value.LocalizedText);
            }
            if (value.AdditionalInfo != null)
            {
                WriteString(JsonProperties.AdditionalInfo, value.AdditionalInfo);
            }
            if (!value.InnerStatusCode.Equals(
                StatusCodes.Good, StatusCodeComparison.AllBits))
            {
                WriteStatusCode(JsonProperties.InnerStatusCode, value.InnerStatusCode);
            }
            if (value.InnerDiagnosticInfo != null)
            {
                if (depth < DiagnosticInfo.MaxInnerDepth)
                {
                    m_writer.WritePropertyName(JsonProperties.InnerDiagnosticInfo);
                    WriteDiagnosticInfo(value.InnerDiagnosticInfo, ++depth);
                }
                else
                {
                    Logger.InnerDiagnosticInfoDropped(DiagnosticInfo.MaxInnerDepth);
                }
            }
            EndObject();
        }

        /// <summary>
        /// Write diagnostic info values
        /// </summary>
        private void WriteDiagnosticInfoArray(ArrayOf<DiagnosticInfo> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteDiagnosticInfo(values.Span[i], 0);
            }
            EndArray();
        }

        /// <summary>
        /// Write double
        /// </summary>
        private void WriteDouble(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                m_writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
                return;
            }
#if NET8_0_OR_GREATER
            m_writer.WriteNumberValue(value);
#else
            m_writer.WriteRawValue(value.ToString("R", CultureInfo.InvariantCulture));
#endif
        }

        /// <summary>
        /// Write double values
        /// </summary>
        private void WriteDoubleArray(ArrayOf<double> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteDouble(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write enumeration
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private void WriteEnumerated<T>(T value) where T : struct, Enum
        {
            int numeric = EnumHelper.EnumToInt32(value);
            if (m_options.EnumerationAsNumber)
            {
                m_writer.WriteNumberValue(numeric);
                return;
            }
            // Without a literal for the value (undefined or combined flags) only the
            // numeric value is encoded as a JSON string (5.4.4.2). The name is null
            // exactly when the value is not defined.
#if NET5_0_OR_GREATER
            string? name = Enum.GetName(value);
#else
            string? name = Enum.GetName(typeof(T), value);
#endif
            if (name == null)
            {
                m_writer.WriteStringValue(numeric.ToString(CultureInfo.InvariantCulture));
                return;
            }
            m_writer.WriteStringValue(
                string.Concat(name, "_", numeric.ToString(CultureInfo.InvariantCulture)));
        }

        /// <summary>
        /// Write enumeration as integer
        /// </summary>
        private void WriteEnumerated(EnumValue value)
        {
            int numeric = value.Value;
            if (m_options.EnumerationAsNumber)
            {
                m_writer.WriteNumberValue(numeric);
                return;
            }
            string? symbol = value.Symbol;
            if (string.IsNullOrEmpty(symbol))
            {
                m_writer.WriteStringValue(numeric.ToString(CultureInfo.InvariantCulture));
                return;
            }
            m_writer.WriteStringValue(
                string.Concat(symbol, "_", numeric.ToString(CultureInfo.InvariantCulture)));
        }

        /// <summary>
        /// Write enumeration values
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private void WriteEnumeratedArray<T>(ArrayOf<T> values) where T : struct, Enum
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteEnumerated(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write enumeration values as integers
        /// </summary>
        private void WriteEnumeratedArray(ArrayOf<EnumValue> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteEnumerated(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write node id
        /// </summary>
        private void WriteExpandedNodeId(in ExpandedNodeId value)
        {
            if (value.IsNull)
            {
                m_writer.WriteNullValue();
                return;
            }

            if (m_namespaceMappings != null ||
                m_serverMappings != null ||
                value.InnerNodeId.NamespaceIndex >= m_definedNamespaces ||
                value.ServerIndex >= m_definedServers)
            {
                m_writer.WriteStringValue(FormatMappedExpandedNodeId(value));
                return;
            }

            m_writer.WriteStringValue(value.Format(Context, m_options.ForceNamespaceUri));
        }

        /// <summary>
        /// Formats an expanded node id like <see cref="ExpandedNodeId.Format(IServiceMessageContext, bool)"/>,
        /// but writes the indexes of the index form in the tables set with
        /// <see cref="SetMappingTables(NamespaceTable?, StringTable?)"/> (5.4.2.11).
        /// </summary>
        private string FormatMappedExpandedNodeId(in ExpandedNodeId value)
        {
            var buffer = new StringBuilder();
            if (value.ServerIndex > 0)
            {
                string? serverUri = null;
                if (!TryMapServerIndex(value.ServerIndex, out uint serverIndex) &&
                    m_options.ForceNamespaceUri)
                {
                    serverUri = Context.ServerUris.GetString(value.ServerIndex);
                }
                if (!string.IsNullOrEmpty(serverUri))
                {
                    buffer.Append("svu=").Append(CoreUtils.EscapeUri(serverUri!)).Append(';');
                }
                else
                {
                    buffer.Append("svr=").Append(serverIndex).Append(';');
                }
            }

            NodeId nodeId = value.InnerNodeId;
            if (!string.IsNullOrEmpty(value.NamespaceUri))
            {
                buffer.Append("nsu=").Append(CoreUtils.EscapeUri(value.NamespaceUri!)).Append(';');
            }
            else if (TryMapNamespaceIndex(nodeId.NamespaceIndex, out ushort namespaceIndex))
            {
                return buffer.Append(nodeId.WithNamespaceIndex(namespaceIndex).Format(Context))
                    .ToString();
            }
            return buffer.Append(nodeId.IsNull ? "i=0" : nodeId.Format(Context, m_options.ForceNamespaceUri))
                .ToString();
        }

        /// <summary>
        /// Maps a namespace index written in the index form (ns=, not the namespace uri)
        /// to the namespace table set with <see cref="SetMappingTables(NamespaceTable?, StringTable?)"/>,
        /// as the BinaryEncoder does (5.4.2.10).
        /// </summary>
        private bool TryMapNamespaceIndex(ushort namespaceIndex, out ushort mappedIndex)
        {
            mappedIndex = namespaceIndex;
            if (namespaceIndex != 0 && namespaceIndex >= m_definedNamespaces)
            {
                mappedIndex = IndexMapping.Unknown;
                return true;
            }
            if (m_namespaceMappings == null ||
                namespaceIndex == 0 ||
                (namespaceIndex >= m_namespaceMappings.Length && !m_undefinedIndexesAreUnknown) ||
                (m_options.ForceNamespaceUri &&
                    !string.IsNullOrEmpty(Context.NamespaceUris.GetString(namespaceIndex))))
            {
                return false;
            }
            mappedIndex = IndexMapping.Map(m_namespaceMappings, namespaceIndex, m_undefinedIndexesAreUnknown);
            return true;
        }

        /// <summary>
        /// Maps a server index written in the index form (svr=, not the server uri) to
        /// the server table set with <see cref="SetMappingTables(NamespaceTable?, StringTable?)"/>,
        /// as the BinaryEncoder does (5.4.2.11).
        /// </summary>
        private bool TryMapServerIndex(uint serverIndex, out uint mappedIndex)
        {
            mappedIndex = serverIndex;
            if (serverIndex != 0 && serverIndex >= m_definedServers)
            {
                mappedIndex = IndexMapping.Unknown;
                return true;
            }
            if (m_serverMappings == null ||
                serverIndex == 0 ||
                (serverIndex >= m_serverMappings.Length && !m_undefinedIndexesAreUnknown) ||
                (m_options.ForceNamespaceUri &&
                    !string.IsNullOrEmpty(Context.ServerUris.GetString(serverIndex))))
            {
                return false;
            }
            mappedIndex = IndexMapping.Map(m_serverMappings, serverIndex, m_undefinedIndexesAreUnknown);
            return true;
        }

        /// <summary>
        /// Write expanded node id values
        /// </summary>
        private void WriteExpandedNodeIdArray(ArrayOf<ExpandedNodeId> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteExpandedNodeId(in values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write extension object
        /// </summary>
        private void WriteExtensionObject(ExtensionObject value)
        {
            value.ValidateForwarding(this, m_namespaceMappings, m_serverMappings);
            WriteExtensionObjectCore(value);
        }

        /// <summary>
        /// Returns the DataType id of an ExtensionObject that is not decoded, which
        /// carries the DataTypeEncoding id of its Binary or XML body (or the DataType
        /// id of a JSON body). The DataType id is only known for a type registered in
        /// the factory; otherwise the TypeId is returned unchanged.
        /// </summary>
        private ExpandedNodeId GetOpaqueBodyDataTypeId(ExtensionObject value)
        {
            if (value.Encoding is ExtensionObjectEncoding.Binary or ExtensionObjectEncoding.Xml &&
                Context.Factory.TryGetEncodeableType(value.TypeId, out IEncodeableType? type))
            {
                ExpandedNodeId dataTypeId = type.CreateInstance()?.TypeId ?? ExpandedNodeId.Null;
                if (!dataTypeId.IsNull)
                {
                    return dataTypeId;
                }
            }
            return value.TypeId;
        }

        /// <summary>
        /// Whether a TypeId can be written as the UaTypeId, a NodeId string (Part 6
        /// 5.4.2.16, 5.4.2.10). A server index has no place in a NodeId.
        /// </summary>
        private bool CanWriteUaTypeId(in ExpandedNodeId typeId)
        {
            if (typeId.IsNull)
            {
                return false;
            }
            if (!ExpandedNodeId.ToNodeId(typeId, Context.NamespaceUris).IsNull)
            {
                return true;
            }
            return typeId.ServerIndex == 0 &&
                !string.IsNullOrEmpty(typeId.NamespaceUri) &&
                !typeId.InnerNodeId.IsNull;
        }

        /// <summary>
        /// Writes the UaTypeId of an ExtensionObject or message (Part 6 5.4.2.16). A
        /// TypeId whose NamespaceUri is not in the context's namespace table keeps its
        /// type identity in the nsu= form of a NodeId (Part 6 5.4.2.10), which needs no
        /// namespace table entry.
        /// </summary>
        private void WriteUaTypeId(in ExpandedNodeId typeId)
        {
            var localTypeId = ExpandedNodeId.ToNodeId(typeId, Context.NamespaceUris);
            if (!localTypeId.IsNull &&
                (localTypeId.NamespaceIndex < m_definedNamespaces || string.IsNullOrEmpty(typeId.NamespaceUri)))
            {
                WriteNodeId(JsonProperties.UaTypeId, localTypeId);
                return;
            }
            m_writer.WriteString(JsonProperties.UaTypeId, typeId.Format(Context, true));
        }

        private void WriteJsonExtensionObjectBody(string rawJson, bool skipUaTypeId, bool retained)
        {
            // The body's root object is the ExtensionObject already opened, so its
            // nested containers must fit into the levels left below the nesting limit.
            int maxBodyDepth = GetMaxNestingDepth() - m_writer.CurrentDepth + 1;
            try
            {
                using JsonDocument document = JsonDocument.Parse(
                    rawJson,
                    new JsonDocumentOptions { MaxDepth = maxBodyDepth });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "ExtensionObject JSON body must be a JSON object.");
                }

                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    if (skipUaTypeId && property.Name == JsonProperties.UaTypeId)
                    {
                        continue;
                    }

                    if (retained && Context.MaxArrayLength > 0)
                    {
                        CheckRawArrayLengths(property.Value);
                    }
                    property.WriteTo(m_writer);
                }
            }
            catch (JsonException ex)
            {
                if (IsValidJson(rawJson))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        ex,
                        "ExtensionObject JSON body exceeds the maximum nesting level.");
                }
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingError,
                    ex,
                    "ExtensionObject JSON body is not valid JSON.");
            }
        }

        private void CheckRawArrayLengths(JsonElement element)
        {
            // WriteTo bypasses StartArray. Array lengths are explicit even without a schema,
            // unlike JSON strings, which can also represent ByteStrings, identifiers or numbers.
            switch (element.ValueKind)
            {
                case JsonValueKind.Array:
                    CheckArrayLength(element.GetArrayLength());
                    EncodingLimits.EnsureSufficientStack();
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        CheckRawArrayLengths(item);
                    }
                    break;
                case JsonValueKind.Object:
                    EncodingLimits.EnsureSufficientStack();
                    foreach (JsonProperty field in element.EnumerateObject())
                    {
                        CheckRawArrayLengths(field.Value);
                    }
                    break;
            }
        }

        /// <summary>
        /// Whether a raw JSON body that failed to parse within the nesting limit is
        /// valid JSON at any depth, so it failed because it is too deep.
        /// </summary>
        private static bool IsValidJson(string rawJson)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(
                    rawJson,
                    new JsonDocumentOptions { MaxDepth = int.MaxValue });
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// Write extension object values
        /// </summary>
        private void WriteExtensionObjectArray(ArrayOf<ExtensionObject> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteExtensionObject(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write float
        /// </summary>
        private void WriteFloat(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                m_writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
                return;
            }
#if NET8_0_OR_GREATER
            m_writer.WriteNumberValue(value);
#else
            m_writer.WriteRawValue(value.ToString("R", CultureInfo.InvariantCulture));
#endif
        }

        /// <summary>
        /// Write float values
        /// </summary>
        private void WriteFloatArray(ArrayOf<float> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteFloat(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write guid
        /// </summary>
        private void WriteGuid(Uuid value)
        {
            if (value == Uuid.Empty)
            {
                m_writer.WriteNullValue();
                return;
            }
            m_writer.WriteStringValue(value.ToString());
        }

        /// <summary>
        /// Write guid values
        /// </summary>
        private void WriteGuidArray(ArrayOf<Uuid> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteGuid(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write short values
        /// </summary>
        private void WriteInt16Array(ArrayOf<short> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                m_writer.WriteNumberValue(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write integer values
        /// </summary>
        private void WriteInt32Array(ArrayOf<int> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                m_writer.WriteNumberValue(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write long
        /// </summary>
        private void WriteInt64(long value)
        {
            m_writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Write long values
        /// </summary>
        private void WriteInt64Array(ArrayOf<long> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteInt64(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write localized text
        /// </summary>
        private void WriteLocalizedText(LocalizedText value)
        {
            if (IsJsonNull(value))
            {
                m_writer.WriteNullValue();
                return;
            }
            StartObject();
            if (!string.IsNullOrEmpty(value.Text))
            {
                WriteString(JsonProperties.Text, value.Text);
            }
            if (!string.IsNullOrEmpty(value.Locale))
            {
                WriteString(JsonProperties.Locale, value.Locale);
            }
            EndObject();
        }

        /// <summary>
        /// Text and Locale are not encoded if they are null or empty (Part 6 5.4.2.15), so a
        /// value without either is the null LocalizedText (all fields default, Part 6 5.1.2).
        /// </summary>
        private static bool IsJsonNull(LocalizedText value)
        {
            return value.IsNull ||
                (string.IsNullOrEmpty(value.Text) && string.IsNullOrEmpty(value.Locale));
        }

        /// <summary>
        /// Write localized text values
        /// </summary>
        private void WriteLocalizedTextArray(ArrayOf<LocalizedText> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteLocalizedText(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write node id
        /// </summary>
        private void WriteNodeId(NodeId value)
        {
            if (value.IsNull)
            {
                m_writer.WriteNullValue();
                return;
            }

            if (TryMapNamespaceIndex(value.NamespaceIndex, out ushort namespaceIndex))
            {
                m_writer.WriteStringValue(value.WithNamespaceIndex(namespaceIndex).Format(Context));
                return;
            }

#if NET6_0_OR_GREATER
            // Avoid the per node id string allocation for the common cases that
            // fit into a stack buffer (numeric/guid/string in the default
            // namespace or any non namespace-uri form).
            Span<char> buffer = stackalloc char[256];
            if (value.TryFormat(buffer, out int charsWritten, m_options.ForceNamespaceUri))
            {
                m_writer.WriteStringValue(buffer[..charsWritten]);
                return;
            }
#endif
            m_writer.WriteStringValue(value.Format(Context, m_options.ForceNamespaceUri));
        }

        /// <summary>
        /// Write node id values
        /// </summary>
        private void WriteNodeIdArray(ArrayOf<NodeId> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteNodeId(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write qualified name
        /// </summary>
        private void WriteQualifiedName(QualifiedName value)
        {
            if (value.NamespaceIndex != 0 && value.Name == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingError,
                    "Cannot encode a QualifiedName with a NamespaceIndex and a null Name as JSON.");
            }
            if (value.IsNull)
            {
                m_writer.WriteNullValue();
                return;
            }

            WriteString(FormatQualifiedName(value));
        }

        private string FormatQualifiedName(QualifiedName value)
        {
            bool useNamespaceUri = m_options.ForceNamespaceUri;
            if (TryMapNamespaceIndex(value.NamespaceIndex, out ushort namespaceIndex))
            {
                value = new QualifiedName(value.Name, namespaceIndex);
                useNamespaceUri = false;
            }

            if (value.NamespaceIndex == 0)
            {
                // A name in namespace 0 uses the <name> form (5.1.12 Table 7);
                // the index prefix is only written when the name would
                // otherwise parse back as another form (5.4.2.14).
                string name = value.Name ?? string.Empty;
                return IsAmbiguousNamespaceZeroName(name) ? "0:" + name : name;
            }

            if (!string.IsNullOrEmpty(value.Name))
            {
                return value.Format(Context, useNamespaceUri);
            }

            if (useNamespaceUri)
            {
                string? namespaceUri = Context.NamespaceUris.GetString(value.NamespaceIndex);
                if (!string.IsNullOrEmpty(namespaceUri))
                {
                    return "nsu=" + CoreUtils.EscapeUri(namespaceUri) + ";";
                }
            }

            return value.NamespaceIndex.ToString(CultureInfo.InvariantCulture) + ":";
        }

        /// <summary>
        /// Whether a name in namespace 0 has the shape of another QualifiedName
        /// form: a digit run followed by ':' (a NamespaceIndex) or "nsu=" with
        /// a ';' (a NamespaceUri).
        /// </summary>
        private static bool IsAmbiguousNamespaceZeroName(string name)
        {
            if (name.StartsWith("nsu=", StringComparison.Ordinal))
            {
                return name.IndexOf(';', 4, StringComparison.Ordinal) >= 0;
            }
            int digits = 0;
            while (digits < name.Length && name[digits] is >= '0' and <= '9')
            {
                digits++;
            }
            return digits > 0 && digits < name.Length && name[digits] == ':';
        }

        /// <summary>
        /// Write qualified name values
        /// </summary>
        private void WriteQualifiedNameArray(ArrayOf<QualifiedName> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteQualifiedName(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write sbyte values
        /// </summary>
        private void WriteSByteArray(ArrayOf<sbyte> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                m_writer.WriteNumberValue(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write status code
        /// </summary>
        private void WriteStatusCode(StatusCode value)
        {
            // This is intentional, StatusCode type is not nullable and
            // the default (Good) is represented by an empty object
            // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.1.2
            StartObject();
            if (!value.Equals(StatusCodes.Good, StatusCodeComparison.AllBits))
            {
                WriteUInt32(JsonProperties.Code, value.Code);
                // Only the CompactEncoding omits the Symbol (5.4.2.12); RawData is a
                // VerboseEncoding that omits type artifacts only (5.4.1).
                if (!m_options.OmitStatusCodeSymbol)
                {
                    string? symbolicId = value.SymbolicId;
                    if (!string.IsNullOrEmpty(symbolicId))
                    {
                        WriteString(JsonProperties.Symbol, symbolicId);
                    }
                }
            }
            EndObject();
        }

        /// <summary>
        /// Write status code values
        /// </summary>
        private void WriteStatusCodeArray(ArrayOf<StatusCode> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteStatusCode(values.Span[i]);
            }
            EndArray();
        }

        /// <inheritdoc/>
        public void WriteSwitchField(uint switchField, out string? fieldName)
        {
            fieldName = null;
            if (!m_options.IgnoreUnionSwitchField && !m_options.SuppressArtifacts)
            {
                WriteUInt32(JsonProperties.SwitchField, switchField);
            }
        }

        /// <inheritdoc/>
        public void WriteEncodingMask(uint encodingMask)
        {
            if (!m_options.IgnoreOptionalFieldEncodingMask && !m_options.SuppressArtifacts)
            {
                WriteUInt32(JsonProperties.EncodingMask, encodingMask);
            }
        }

        /// <summary>
        /// Write structure
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteEncodeable<T>(T value)
            where T : IEncodeable
        {
            // Part 6 5.4.5: a NULL array element is the JSON literal null.
            if (value is null)
            {
                m_writer.WriteNullValue();
                return;
            }
            StartObject();
            value.Encode(this);
            EndObject();
        }

        /// <summary>
        /// Write structure as extension object
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private void WriteEncodeableAsExtensionObject<T>(T value) where T : IEncodeable
        {
            // Part 6 5.4.5: a NULL array element is the JSON literal null.
            if (value is null)
            {
                m_writer.WriteNullValue();
                return;
            }
            StartObject();
            // Disregard RawDataMode as per 5.4.1 (encoding of Structure or Variant)
            if (CanWriteUaTypeId(value.TypeId))
            {
                WriteUaTypeId(value.TypeId);
            }
            value.Encode(this);
            EndObject();
        }

        /// <summary>
        /// Write structure as extension object values
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private void WriteEncodeableArrayAsExtensionObjects<T>(ArrayOf<T> values)
            where T : IEncodeable
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteEncodeableAsExtensionObject(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write structure values
        /// </summary>
        /// <typeparam name="T"></typeparam>
        private void WriteEncodeableArray<T>(ArrayOf<T> values) where T : IEncodeable
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteEncodeable(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write unsigned short values
        /// </summary>
        private void WriteUInt16Array(ArrayOf<ushort> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                m_writer.WriteNumberValue(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write unsigned integer values
        /// </summary>
        private void WriteUInt32Array(ArrayOf<uint> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                m_writer.WriteNumberValue(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write unsigned long
        /// </summary>
        private void WriteUInt64(ulong value)
        {
            m_writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Write unsigned long values
        /// </summary>
        private void WriteUInt64Array(ArrayOf<ulong> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteUInt64(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write string
        /// </summary>
        private void WriteString(string value)
        {
            if (value == null)
            {
                m_writer.WriteNullValue();
                return;
            }
            CheckStringLength(value);
            m_writer.WriteStringValue(value);
        }

        /// <summary>
        /// Write string values
        /// </summary>
        private void WriteStringArray(ArrayOf<string> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteString(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write variant
        /// </summary>
        private void WriteVariant(in Variant value)
        {
            if (value.IsNull)
            {
                m_writer.WriteNullValue();
                return;
            }
            StartObject();
            WriteVariantUaTypeByte(value);
            if (!IsNullVariantValue(value))
            {
                m_writer.WritePropertyName(JsonProperties.Value);
                WriteVariantContents(in value, false);
            }
            EndObject();
        }

        /// <summary>
        /// Whether the Value field of a Variant or DataValue is left out. It is not
        /// encoded exactly when the value is a NULL of a nullable built-in type (Part 6
        /// 5.4.2.17 Table 41, Table 1), in every encoding: the default omission of the
        /// CompactEncoding covers the fields of a Structure (Part 6 5.4.2.1), not the
        /// Value, and a missing Value of a non-nullable type would read as NULL. A decoder
        /// reconstructs a missing Value as a scalar of the UaType, so an array Value is
        /// never omitted; a null array is written as the semantically equal empty array
        /// instead (Part 6 5.1.11).
        /// </summary>
        private static bool IsNullVariantValue(in Variant value)
        {
            if (!value.TypeInfo.IsScalar)
            {
                return false;
            }
            switch (value.TypeInfo.BuiltInType)
            {
                case BuiltInType.LocalizedText:
                    return IsJsonNull(value.GetLocalizedText());
                case BuiltInType.String:
                case BuiltInType.DateTime:
                case BuiltInType.Guid:
                case BuiltInType.ByteString:
                case BuiltInType.XmlElement:
                case BuiltInType.NodeId:
                case BuiltInType.ExpandedNodeId:
                case BuiltInType.QualifiedName:
                case BuiltInType.ExtensionObject:
                case BuiltInType.DataValue:
                    return value.ValueIsDefaultOrNull;
                default:
                    // Non-nullable types are always encoded. Also Variant and
                    // DiagnosticInfo, which are not valid Variant contents and must
                    // still reach the writer to be rejected.
                    return false;
            }
        }

        /// <summary>
        /// Write variant values. Every element is a BaseDataType value, so it keeps its
        /// UaType also in RawData (5.4.1).
        /// </summary>
        private void WriteVariantArray(ArrayOf<Variant> values)
        {
            StartArray(values.Count);
            ReadOnlySpan<Variant> span = values.Span;
            for (int i = 0; i < span.Length; i++)
            {
                WriteVariant(in span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write xml element
        /// </summary>
        private void WriteXmlElement(XmlElement value)
        {
            if (value.IsEmpty)
            {
                m_writer.WriteNullValue();
                return;
            }
            WriteString(value.OuterXml!);
        }

        /// <summary>
        /// Write xml element values
        /// </summary>
        private void WriteXmlElementArray(ArrayOf<XmlElement> values)
        {
            StartArray(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                WriteXmlElement(values.Span[i]);
            }
            EndArray();
        }

        /// <summary>
        /// Write null
        /// </summary>
        private void WriteNull(string? fieldName)
        {
            if (m_options.IgnoreNullValues || m_options.IgnoreDefaultValues)
            {
                return;
            }
            m_writer.WritePropertyName(fieldName!);
            m_writer.WriteNullValue();
        }

        /// <summary>
        /// Writes the contents of a Variant to the stream.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteVariantContents(
            in Variant value,
            bool writeRawValue)
        {
            // An empty matrix Variant has no valid Dimensions (all must be
            // > 0) and is written as an empty array (OPC 10000-6 5.2.2.16,
            // 5.4.2.17).
            if (!writeRawValue && value.IsEmptyMatrix)
            {
                WriteVariantContents(value.ToEmptyArray(), false);
                return;
            }

            // Each form is written by its own method. A Variant nested in a Variant
            // array, a DataValue or an ExtensionObject recurses through here, and a
            // single method holding the temporaries of all three switches made every
            // nesting level cost several KB of stack.
            if (value.TypeInfo.IsScalar)
            {
                WriteScalarVariantContents(in value, writeRawValue);
            }
            // write array (a raw matrix field value is always an inline
            // matrix, also when the Variant lost the matrix type info)
            else if (value.TypeInfo.IsArray &&
                !(writeRawValue && value.IsInlineMatrix(out _)))
            {
                WriteArrayVariantContents(in value, writeRawValue);
            }
            else
            {
                WriteMatrixVariantContents(in value, writeRawValue);
            }
        }

        /// <summary>
        /// Write the contents of a scalar variant.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteScalarVariantContents(in Variant value, bool writeRawValue)
        {
            switch (value.TypeInfo.BuiltInType)
            {
                case BuiltInType.Null:
                    m_writer.WriteNullValue();
                    return;
                case BuiltInType.Boolean:
                    m_writer.WriteBooleanValue(value.GetBoolean());
                    return;
                case BuiltInType.SByte:
                    m_writer.WriteNumberValue(value.GetSByte());
                    return;
                case BuiltInType.Byte:
                    m_writer.WriteNumberValue(value.GetByte());
                    return;
                case BuiltInType.Int16:
                    m_writer.WriteNumberValue(value.GetInt16());
                    return;
                case BuiltInType.UInt16:
                    m_writer.WriteNumberValue(value.GetUInt16());
                    return;
                case BuiltInType.Enumeration when writeRawValue:
                    WriteEnumerated(value.GetEnumeration());
                    break;
                // see https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.4
                case BuiltInType.Enumeration:
                case BuiltInType.Int32:
                    m_writer.WriteNumberValue(value.GetInt32());
                    return;
                case BuiltInType.UInt32:
                    m_writer.WriteNumberValue(value.GetUInt32());
                    return;
                case BuiltInType.Int64:
                    WriteInt64(value.GetInt64());
                    return;
                case BuiltInType.UInt64:
                    WriteUInt64(value.GetUInt64());
                    return;
                case BuiltInType.Float:
                    WriteFloat(value.GetFloat());
                    return;
                case BuiltInType.Double:
                    WriteDouble(value.GetDouble());
                    return;
                case BuiltInType.String:
                    WriteString(value.GetString());
                    return;
                case BuiltInType.DateTime:
                    WriteDateTime(value.GetDateTime());
                    return;
                case BuiltInType.Guid:
                    WriteGuid(value.GetGuid());
                    return;
                case BuiltInType.ByteString:
                    WriteByteString(value.GetByteString());
                    return;
                case BuiltInType.XmlElement:
                    WriteXmlElement(value.GetXmlElement());
                    return;
                case BuiltInType.NodeId:
                    WriteNodeId(value.GetNodeId());
                    return;
                case BuiltInType.ExpandedNodeId:
                    WriteExpandedNodeId(value.GetExpandedNodeId());
                    return;
                case BuiltInType.StatusCode:
                    WriteStatusCode(value.GetStatusCode());
                    return;
                case BuiltInType.QualifiedName:
                    WriteQualifiedName(value.GetQualifiedName());
                    return;
                case BuiltInType.LocalizedText:
                    WriteLocalizedText(value.GetLocalizedText());
                    return;
                case BuiltInType.ExtensionObject:
                    WriteExtensionObject(value.GetExtensionObject());
                    return;
                case BuiltInType.DataValue:
                    WriteDataValue(value.GetDataValue());
                    return;
                case BuiltInType.Variant:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                case BuiltInType.DiagnosticInfo:
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Unexpected type encountered while encoding a Variant: {0}",
                        value.TypeInfo.BuiltInType);
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected BuiltInType {value.TypeInfo.BuiltInType}");
            }
        }

        /// <summary>
        /// Write the contents of a one-dimensional variant array.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteArrayVariantContents(in Variant value, bool writeRawValue)
        {
            switch (value.TypeInfo.BuiltInType)
            {
                case BuiltInType.Boolean:
                    WriteBooleanArray(value.GetBooleanArray());
                    break;
                case BuiltInType.SByte:
                    WriteSByteArray(value.GetSByteArray());
                    break;
                case BuiltInType.Byte:
                    WriteByteArray(value.GetByteArray());
                    break;
                case BuiltInType.Int16:
                    WriteInt16Array(value.GetInt16Array());
                    break;
                case BuiltInType.UInt16:
                    WriteUInt16Array(value.GetUInt16Array());
                    break;
                case BuiltInType.Enumeration when writeRawValue:
                    WriteEnumeratedArray(value.GetEnumerationArray());
                    break;
                case BuiltInType.Enumeration:
                case BuiltInType.Int32:
                    WriteInt32Array(value.GetInt32Array());
                    break;
                case BuiltInType.UInt32:
                    WriteUInt32Array(value.GetUInt32Array());
                    break;
                case BuiltInType.Int64:
                    WriteInt64Array(value.GetInt64Array());
                    break;
                case BuiltInType.UInt64:
                    WriteUInt64Array(value.GetUInt64Array());
                    break;
                case BuiltInType.Float:
                    WriteFloatArray(value.GetFloatArray());
                    break;
                case BuiltInType.Double:
                    WriteDoubleArray(value.GetDoubleArray());
                    break;
                case BuiltInType.String:
                    WriteStringArray(value.GetStringArray());
                    break;
                case BuiltInType.DateTime:
                    WriteDateTimeArray(value.GetDateTimeArray());
                    break;
                case BuiltInType.Guid:
                    WriteGuidArray(value.GetGuidArray());
                    break;
                case BuiltInType.ByteString:
                    WriteByteStringArray(value.GetByteStringArray());
                    break;
                case BuiltInType.XmlElement:
                    WriteXmlElementArray(value.GetXmlElementArray());
                    break;
                case BuiltInType.NodeId:
                    WriteNodeIdArray(value.GetNodeIdArray());
                    break;
                case BuiltInType.ExpandedNodeId:
                    WriteExpandedNodeIdArray(value.GetExpandedNodeIdArray());
                    break;
                case BuiltInType.StatusCode:
                    WriteStatusCodeArray(value.GetStatusCodeArray());
                    break;
                case BuiltInType.QualifiedName:
                    WriteQualifiedNameArray(value.GetQualifiedNameArray());
                    break;
                case BuiltInType.LocalizedText:
                    WriteLocalizedTextArray(value.GetLocalizedTextArray());
                    break;
                case BuiltInType.ExtensionObject:
                    WriteExtensionObjectArray(value.GetExtensionObjectArray());
                    break;
                case BuiltInType.DataValue:
                    WriteDataValueArray(value.GetDataValueArray());
                    break;
                case BuiltInType.Variant:
                    WriteVariantArray(value.GetVariantArray());
                    break;
                case BuiltInType.DiagnosticInfo:
                case BuiltInType.Null:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Unexpected type encountered while encoding a Variant: {0}",
                        value.TypeInfo.BuiltInType);
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected BuiltInType {value.TypeInfo.BuiltInType}");
            }
        }

        /// <summary>
        /// Write the contents of a multi-dimensional variant.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteMatrixVariantContents(in Variant value, bool writeRawValue)
        {
            if (value.ValueIsDefaultOrNull)
            {
                // A null matrix has no Dimensions a peer can accept (every entry
                // must be greater than zero), and null and empty arrays are
                // semantically the same (Part 6 5.1.11), so write an empty array.
                StartArray(0);
                EndArray();
                return;
            }

            int[] dim;
            if (writeRawValue)
            {
                // https://reference.opcfoundation.org/Core/Part6/v105/docs/5.4.5
                StartObject();
                m_writer.WritePropertyName(JsonProperties.Array);
            }
            switch (value.TypeInfo.BuiltInType)
            {
                case BuiltInType.Boolean:
                    WriteBooleanArray(value.GetBooleanMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.SByte:
                    WriteSByteArray(value.GetSByteMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Byte:
                    WriteByteArray(value.GetByteMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Int16:
                    WriteInt16Array(value.GetInt16Matrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.UInt16:
                    WriteUInt16Array(value.GetUInt16Matrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Enumeration when writeRawValue:
                    WriteEnumeratedArray(value.GetEnumerationMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Enumeration:
                case BuiltInType.Int32:
                    WriteInt32Array(value.GetInt32Matrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.UInt32:
                    WriteUInt32Array(value.GetUInt32Matrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Int64:
                    WriteInt64Array(value.GetInt64Matrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.UInt64:
                    WriteUInt64Array(value.GetUInt64Matrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Float:
                    WriteFloatArray(value.GetFloatMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Double:
                    WriteDoubleArray(value.GetDoubleMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.String:
                    WriteStringArray(value.GetStringMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.DateTime:
                    WriteDateTimeArray(value.GetDateTimeMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Guid:
                    WriteGuidArray(value.GetGuidMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.ByteString:
                    WriteByteStringArray(value.GetByteStringMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.XmlElement:
                    WriteXmlElementArray(value.GetXmlElementMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.NodeId:
                    WriteNodeIdArray(value.GetNodeIdMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.ExpandedNodeId:
                    WriteExpandedNodeIdArray(value.GetExpandedNodeIdMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.StatusCode:
                    WriteStatusCodeArray(value.GetStatusCodeMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.QualifiedName:
                    WriteQualifiedNameArray(value.GetQualifiedNameMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.LocalizedText:
                    WriteLocalizedTextArray(value.GetLocalizedTextMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.ExtensionObject:
                    WriteExtensionObjectArray(value.GetExtensionObjectMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.DataValue:
                    WriteDataValueArray(value.GetDataValueMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.Variant:
                    WriteVariantArray(value.GetVariantMatrix().ToArrayOf(out dim));
                    break;
                case BuiltInType.DiagnosticInfo:
                case BuiltInType.Null:
                case BuiltInType.Number:
                case BuiltInType.Integer:
                case BuiltInType.UInteger:
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "Unexpected type encountered while encoding a Variant: {0}",
                        value.TypeInfo.BuiltInType);
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected BuiltInType {value.TypeInfo.BuiltInType}");
            }

            // A multi-dimensional Variant must carry Dimensions where every
            // entry is greater than zero and the product equals the flattened
            // element count (Part 6 5.2.2.16 / 5.4.5). Refuse to emit
            // inconsistent dimensions (e.g. a zero dimension produced by an
            // empty matrix) instead of writing wire data a conforming peer
            // must reject with BadDecodingError. The inline matrix of a
            // structure field (raw value) may be empty but has at least
            // two dimensions (5.2.5 Table 28, 5.4.5 Table 44): an empty
            // MatrixOf (single zero dimension) is written as 0 x 0.
            if (writeRawValue)
            {
                // The shape also bounds an empty matrix: a decoder
                // rejects [100000, 100000, 0] beyond MaxArrayLength.
                int elementCount = dim.Length == 1
                    ? dim[0]
                    : MatrixOf.TryGetInlineMatrixElementCount(dim, out int count, out _)
                        ? count
                        : -1;
                dim = MatrixOf.GetValidatedInlineMatrixDimensions(
                    dim,
                    elementCount,
                    Context.MaxArrayLength);
            }
            else if (!MatrixOf.IsValidMatrix(dim))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingError,
                    "Cannot encode a matrix Variant with inconsistent " +
                    "Dimensions [{0}].",
                    string.Join(",", dim));
            }

            WriteInt32Array(JsonProperties.Dimensions, dim);
            if (writeRawValue)
            {
                EndObject();
            }
        }

        /// <summary>
        /// Write the UaType byte
        /// </summary>
        /// <param name="value"></param>
        private void WriteVariantUaTypeByte(in Variant value)
        {
            if (!value.IsNull &&
                value.TypeInfo.BuiltInType != BuiltInType.Null)
            {
                byte uaType = (byte)value.TypeInfo.BuiltInType;
                if (uaType == (byte)BuiltInType.Enumeration)
                {
                    uaType = (byte)BuiltInType.Int32;
                }
                WriteByte(JsonProperties.UaType, uaType);
            }
        }

        /// <summary>
        /// Check whether to write the simple value and if so write proeprty.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>true if should write value.</returns>
        private bool WriteValueProperty<T>(string? fieldName, T value)
            where T : struct
        {
            if (m_options.IgnoreDefaultValues &&
                EqualityComparer<T>.Default.Equals(value, default))
            {
                return false;
            }
            m_writer.WritePropertyName(fieldName!);
            return true;
        }

        /// <summary>
        /// Check whether to write the array value. If it is null, write null.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>true if should write value.</returns>
        private bool WriteArrayProperty<T>(string? fieldName, ArrayOf<T> values)
        {
            if (values.IsNull)
            {
                WriteNull(fieldName);
                return false;
            }
            m_writer.WritePropertyName(fieldName!);
            return true;
        }

        /// <summary>
        /// Start new object
        /// </summary>
        internal void StartObject()
        {
            CheckNestingLevel();
            MaybeFlush();
            m_writer.WriteStartObject();
        }

        /// <summary>
        /// End structure
        /// </summary>
        internal void EndObject()
        {
            m_writer.WriteEndObject();
        }

        private void WriteExtensionObjectCore(ExtensionObject value)
        {
            if (value.IsNull)
            {
                m_writer.WriteNullValue();
                return;
            }
            if (m_undefinedIndexesAreUnknown)
            {
                value.ValidateTables(
                    isMapped: m_translatesBodies,
                    (int)Math.Min(m_definedNamespaces, Context.NamespaceUris.Count),
                    (int)Math.Min(m_definedServers, Context.ServerUris.Count));
            }
            if (!m_translatesBodies &&
                !value.HasOtherIndexesThan(
                    Context, m_namespaceMappings, m_serverMappings, m_writtenNamespaceUris, m_writtenServerUris))
            {
                WriteExtensionObjectFields(value);
                return;
            }

            // The indexes in an encoded body are not those to write.
            bool isEncoded = value.Encoding != ExtensionObjectEncoding.EncodeableObject;
            if (m_translatesBodies && isEncoded)
            {
                // The context gets the URIs in a JSON body, so that they are written again. The
                // indexes in the body are those of the tables before.
                m_definedMappings ??= new DefinedIndexMappings((int)m_definedNamespaces, (int)m_definedServers);
                value = value.WithDefinedIndexes(Context, m_definedMappings, appendUris: true);
            }
            value = value.WithDecodedBody(Context);

            long definedNamespaces = m_definedNamespaces;
            long definedServers = m_definedServers;
            if (isEncoded && value.Encoding == ExtensionObjectEncoding.EncodeableObject)
            {
                // only the decoded body has the indexes of the URIs in it
                m_definedNamespaces = Context.NamespaceUris.Count;
                m_definedServers = Context.ServerUris.Count;
            }
            WriteExtensionObjectFields(value);
            m_definedNamespaces = definedNamespaces;
            m_definedServers = definedServers;
        }

        /// <summary>
        /// Writes an extension object whose body, if it is encoded, is written as it is.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteExtensionObjectFields(ExtensionObject value)
        {
            value.TryGetValue(out IEncodeable? encodeable);

            // UaTypeId is the DataType id also for an opaque Binary or XML body (5.4.2.16
            // Table 40); its DataTypeEncoding id is mapped through the factory. For a type
            // the factory does not know the encoding id it was received with is written:
            // the context has no type system to map it, and a peer decoding the body back
            // needs exactly that encoding id.
            ExpandedNodeId typeId = value.CapturePolicy == null
                ? encodeable?.TypeId ?? GetOpaqueBodyDataTypeId(value)
                : value.TypeId;
            bool hasTypeId = CanWriteUaTypeId(typeId);

            // A TypeId that cannot be written as a JSON NodeId (a server index, or no
            // identifier) is omitted. It is only unencodable when there is no body either,
            // because then the envelope would collapse to {} and the type identity would be
            // lost entirely.
            if (!hasTypeId && !typeId.IsNull &&
                (value.CapturePolicy != null ||
                    (value.Encoding == ExtensionObjectEncoding.None && encodeable == null)))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingError,
                    "Cannot encode an ExtensionObject with a TypeId that cannot be represented as a JSON NodeId.");
            }

            StartObject();

            // An ExtensionObject is the abstract Structure, so RawData keeps its
            // UaTypeId (5.4.1).
            if (hasTypeId)
            {
                WriteUaTypeId(typeId);
            }
            switch (value.Encoding)
            {
                case ExtensionObjectEncoding.Json:
                    if (!value.TryGetAsJson(out string? rawJson))
                    {
                        break;
                    }
                    // Write inline without object curly braces
                    rawJson = rawJson.Trim();
                    if (rawJson.Length > 1 && rawJson[0] == '{' && rawJson[^1] == '}')
                    {
                        WriteJsonExtensionObjectBody(rawJson, hasTypeId, value.CapturePolicy != null);
                        break;
                    }
                    if (rawJson.Length == 0)
                    {
                        // No body at all.
                        break;
                    }
                    // A non object body cannot be inlined into the envelope.
                    // Silently dropping it produced an ExtensionObject whose
                    // body was gone without any error.
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingError,
                        "ExtensionObject JSON body must be a JSON object.");
                case ExtensionObjectEncoding.Binary:
                    WriteByte(JsonProperties.UaEncoding, (byte)ExtensionObjectEncoding.Binary);
                    WriteByteString(
                        JsonProperties.UaBody,
                        value.TryGetAsBinary(out ByteString b) ? b : default);
                    break;
                case ExtensionObjectEncoding.Xml:
                    WriteByte(JsonProperties.UaEncoding, (byte)ExtensionObjectEncoding.Xml);
                    WriteXmlElement(
                        JsonProperties.UaBody,
                        value.TryGetAsXml(out XmlElement x) ? x : default);
                    break;
                default:
                    // Encode inline into the current object or do nothing here
                    encodeable?.Encode(this);
                    break;
            }

            EndObject();
        }

        /// <summary>
        /// Flushes buffered JSON to the underlying stream once enough bytes
        /// have accumulated. <see cref="Utf8JsonWriter"/> never flushes on its
        /// own, so without this its internal buffer grows (doubling, and onto
        /// the large object heap) to the size of the entire encoded message.
        /// Flushing at structural boundaries caps that buffer and lets the
        /// pooled buffer be reused, which dramatically reduces allocations for
        /// large or streamed payloads. Flushing only writes already-complete
        /// tokens to the stream and never changes the encoded output.
        /// </summary>
        private void MaybeFlush()
        {
            if (m_writer.BytesPending >= kFlushThreshold)
            {
                m_writer.Flush();

                // Abort an oversized message early instead of buffering it whole.
                CheckMessageSize();
            }
        }

        /// <summary>
        /// Check that the message being encoded does not exceed MaxMessageSize.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckMessageSize()
        {
            if (m_messageStart < 0 || Context.MaxMessageSize <= 0)
            {
                return;
            }
            long size = m_writer.BytesCommitted + m_writer.BytesPending - m_messageStart;
            if (Context.MaxMessageSize < size)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize {0} < {1}",
                    Context.MaxMessageSize,
                    size);
            }
        }

        /// <summary>
        /// Start new array
        /// </summary>
        /// <param name="count"></param>
        private void StartArray(int count)
        {
            CheckArrayLength(count);
            CheckNestingLevel();
            MaybeFlush();
            m_writer.WriteStartArray();
        }

        /// <summary>
        /// End array
        /// </summary>
        private void EndArray()
        {
            m_writer.WriteEndArray();
        }

        /// <summary>
        /// Check array length
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckArrayLength(int length)
        {
            // Zero means unlimited, as in every other codec.
            if (Context.MaxArrayLength > 0 && length > Context.MaxArrayLength)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    $"MaxArrayLength {Context.MaxArrayLength} < {length}");
            }
        }

        /// <summary>
        /// Check byte string
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckByteStringLength(int length)
        {
            // Zero means unlimited, as in every other codec.
            if (Context.MaxByteStringLength > 0 && length > Context.MaxByteStringLength)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    $"{length} bytes > max (= {Context.MaxByteStringLength})");
            }
        }

        /// <summary>
        /// Check nesting
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckNestingLevel()
        {
            // check the nesting level for avoiding a stack overflow. The
            // container about to be opened must stay within the MaxDepth the
            // JsonDecoder parses with.
            int maxDepth = GetMaxNestingDepth();
            if (m_writer.CurrentDepth >= maxDepth)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    $"Maximum nesting level of {maxDepth} exceeded.");
            }
            EncodingLimits.EnsureSufficientStack();
        }

        /// <summary>
        /// The maximum container depth: MaxEncodingNestingLevels, where zero means
        /// the System.Text.Json default depth the JsonDecoder then parses with.
        /// Utf8JsonWriter cannot write deeper than 1000 levels and throws an
        /// InvalidOperationException beyond, so the limit is capped there.
        /// </summary>
        private int GetMaxNestingDepth()
        {
            return Math.Min(EncodingLimits.GetJsonNestingLimit(Context.MaxEncodingNestingLevels), kMaxJsonWriterDepth);
        }

        /// <summary>
        /// Check string
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CheckStringLength(string value)
        {
            EncodingLimits.CheckStringLength(Context.MaxStringLength, value);
        }

        private const int kFlushThreshold = 16 * 1024;

        /// <summary>
        /// The maximum depth of a Utf8JsonWriter.
        /// </summary>
        private const int kMaxJsonWriterDepth = 1000;
        private ILogger Logger => m_logger ??= Context.Telemetry.CreateLogger<JsonEncoder>();

        private void DisposeWriterAndBuffer()
        {
            try
            {
                if (m_writerIsPooled)
                {
                    ReturnJsonWriter(m_writer, m_options.Indented);
                }
                else
                {
                    // If a stream was passed and we should not leave it open dispose it.
                    if (m_stream != null && !m_leaveOpen)
                    {
                        m_stream.Dispose();
                    }
                    // if a stream was passed and we created a writer - or -
                    // if a writer was passed and we should not leve it open, dispose writer
                    if (m_stream != null || !m_leaveOpen)
                    {
                        m_writer.Dispose();
                    }
                }
            }
            finally
            {
                m_pooledBufferWriter?.ReturnBuffer();
            }
        }

        private static Utf8JsonWriter RentJsonWriter(Stream stream, bool indented)
        {
            Utf8JsonWriter writer = RentJsonWriter(indented);
            writer.Reset(stream);
            return writer;
        }

        private static Utf8JsonWriter RentJsonWriter(IBufferWriter<byte> bufferWriter, bool indented)
        {
            Utf8JsonWriter writer = RentJsonWriter(indented);
            writer.Reset(bufferWriter);
            return writer;
        }

        private static Utf8JsonWriter RentJsonWriter(bool indented)
        {
            ConcurrentQueue<Utf8JsonWriter> pool = GetJsonWriterPool(indented);
            if (pool.TryDequeue(out Utf8JsonWriter? writer))
            {
                return writer;
            }

            return new Utf8JsonWriter(Stream.Null, new JsonWriterOptions
            {
                SkipValidation = true,
                Indented = indented
            });
        }

        private static void ReturnJsonWriter(Utf8JsonWriter writer, bool indented)
        {
            try
            {
                writer.Reset();
            }
            catch (InvalidOperationException)
            {
                DiscardJsonWriter(writer);
                return;
            }

            ConcurrentQueue<Utf8JsonWriter> pool = GetJsonWriterPool(indented);
            if (pool.Count < kMaxPooledJsonWriters)
            {
                pool.Enqueue(writer);
            }
        }

        private static void DiscardJsonWriter(Utf8JsonWriter writer)
        {
            try
            {
                writer.Dispose();
            }
            catch (InvalidOperationException)
            {
                // Incomplete JSON can make Dispose throw; the writer is already being discarded.
            }
        }

        private static ConcurrentQueue<Utf8JsonWriter> GetJsonWriterPool(bool indented)
        {
            // JsonWriterOptions are fixed at construction and Reset only changes
            // the output target, so compact and indented writers use separate pools.
            return indented ? s_indentedJsonWriterPool : s_compactJsonWriterPool;
        }

        private sealed class PooledBufferWriter : IBufferWriter<byte>
        {
            public PooledBufferWriter()
            {
                m_buffer = ArrayPool<byte>.Shared.Rent(kDefaultInitialBufferSize);
            }

            public void Advance(int count)
            {
                if (count < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(count));
                }

                byte[] buffer = m_buffer ?? throw new ObjectDisposedException(nameof(PooledBufferWriter));
                if (m_index > buffer.Length - count)
                {
                    throw new InvalidOperationException("Cannot advance past the end of the buffer.");
                }

                m_index += count;
            }

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                Ensure(sizeHint);
                return m_buffer!.AsMemory(m_index);
            }

            public Span<byte> GetSpan(int sizeHint = 0)
            {
                Ensure(sizeHint);
                return m_buffer!.AsSpan(m_index);
            }

            public string GetText()
            {
                byte[] buffer = m_buffer ?? throw new ObjectDisposedException(nameof(PooledBufferWriter));
                return Encoding.UTF8.GetString(buffer, 0, m_index);
            }

            public void ReturnBuffer()
            {
                byte[]? buffer = m_buffer;
                if (buffer == null)
                {
                    return;
                }

                m_buffer = null;
                m_index = 0;
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }

            private void Ensure(int sizeHint)
            {
                if (sizeHint < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(sizeHint));
                }

                byte[] buffer = m_buffer ?? throw new ObjectDisposedException(nameof(PooledBufferWriter));
                if (sizeHint == 0)
                {
                    sizeHint = 1;
                }

                if (sizeHint <= buffer.Length - m_index)
                {
                    return;
                }

                Grow(sizeHint);
            }

            private void Grow(int sizeHint)
            {
                byte[] buffer = m_buffer!;
                int growBy = Math.Max(sizeHint, buffer.Length);
                int newSize = checked(buffer.Length + growBy);
                byte[] newBuffer = ArrayPool<byte>.Shared.Rent(newSize);

                Buffer.BlockCopy(buffer, 0, newBuffer, 0, m_index);
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                m_buffer = newBuffer;
            }

            private const int kDefaultInitialBufferSize = 256;

            private byte[]? m_buffer;
            private int m_index;
        }

        private readonly Stream? m_stream;
        private readonly PooledBufferWriter? m_pooledBufferWriter;
        private readonly bool m_leaveOpen;
        private readonly bool m_writerIsPooled;
        private ILogger? m_logger;
        private readonly JsonEncoderOptions m_options;
        private readonly Utf8JsonWriter m_writer;
        private ushort[]? m_namespaceMappings;
        private ushort[]? m_serverMappings;
        private StringTable? m_writtenNamespaceUris;
        private StringTable? m_writtenServerUris;
        private bool m_undefinedIndexesAreUnknown;
        private bool m_translatesBodies;
        // the indexes from here on are unknown, unless a body that was decoded for this has them
        private long m_definedNamespaces = long.MaxValue;
        private long m_definedServers = long.MaxValue;
        private DefinedIndexMappings? m_definedMappings;
        private bool m_disposed;
        private long m_messageStart = -1;
        private const int kMaxPooledJsonWriters = 32;
        private static readonly ConcurrentQueue<Utf8JsonWriter> s_compactJsonWriterPool = new();
        private static readonly ConcurrentQueue<Utf8JsonWriter> s_indentedJsonWriterPool = new();
    }
}
