// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Opc.Ua
{
    /// <summary>
    /// Estimates the managed memory that values hold beyond their own inline storage: strings,
    /// byte strings, arrays and structures.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The estimate counts what a value refers to, whether or not something else refers to it
    /// too. Nothing is serialized. A structure is visited through <see cref="IEncodeable.Encode"/>,
    /// which hands its fields to this encoder. The encoder is kept per thread, so an estimate
    /// does not allocate.
    /// </para>
    /// <para>
    /// Not counted: the translations an application attached to a <see cref="LocalizedText"/>,
    /// which are usually shared by all texts with the same key.
    /// </para>
    /// </remarks>
    internal sealed class RetainedSizeEncoder : IEncoder
    {
        private RetainedSizeEncoder()
        {
        }

        /// <summary>
        /// The number of bytes that <paramref name="value"/> refers to. Zero for a null value
        /// and for a scalar that is stored inline.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long Estimate(in Variant value)
        {
            object? reference = value.StoredReference;
            return reference == null ? 0 : Estimate(value, reference);
        }

        /// <summary>
        /// The number of bytes that the values of the variables below <paramref name="node"/>,
        /// and its own value, refer to.
        /// </summary>
        public static long EstimateValues(ISystemContext context, NodeState node)
        {
            return VisitValues(context, node, null);
        }

        /// <summary>
        /// Whether <paramref name="node"/> or a variable below it holds the same instance as a value.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="node">The node.</param>
        /// <param name="reference">The <see cref="Variant.StoredReference"/> of the value.</param>
        public static bool HoldsValue(ISystemContext context, NodeState node, object reference)
        {
            return VisitValues(context, node, reference) < 0;
        }

        /// <summary>
        /// Adds up the sizes of the values, or returns -1 when one of them is
        /// <paramref name="find"/>.
        /// </summary>
        private static long VisitValues(ISystemContext context, NodeState node, object? find)
        {
            // the list grows while it is visited: the children of a node are appended to it.
            List<BaseInstanceState> nodes = t_nodes ?? [];
            t_nodes = null;
            long size = 0;
            NodeState current = node;
            for (int next = 0; ; next++)
            {
                if (current is BaseVariableState { StoredValueReference: { } reference } variable)
                {
                    if (find == null)
                    {
                        size += reference is string text ? SizeOf(text) : Estimate(variable.Value);
                    }
                    else if (ReferenceEquals(reference, find))
                    {
                        size = -1;
                        break;
                    }
                }
                current.GetChildren(context, nodes);
                if (next == nodes.Count)
                {
                    break;
                }
                current = nodes[next];
            }
            if (nodes.Capacity <= kMaxRetainedNodes)
            {
                nodes.Clear();
                t_nodes = nodes;
            }
            return size;
        }

        private static long Estimate(in Variant value, object reference)
        {
            switch (reference)
            {
                case string text:
                    return SizeOf(text);
                case byte[] bytes:
                    return kObjectSize + bytes.Length;
            }

            RetainedSizeEncoder encoder = t_encoder ?? new RetainedSizeEncoder();
            t_encoder = null;
            encoder.m_size = 0;
            try
            {
                encoder.AddReferences(value);
            }
            catch
            {
                // a structure that cannot be encoded counts with the fields seen so far.
            }
            t_encoder = encoder;
            return encoder.m_size;
        }

        internal static long SizeOf(string? value)
        {
            return string.IsNullOrEmpty(value) ? 0 : kObjectSize + ((long)value!.Length * sizeof(char));
        }

        private static long SizeOf(ByteString value)
        {
            return value.Length == 0 ? 0 : kObjectSize + value.Length;
        }

        private static long SizeOf(NodeId value)
        {
            value.GetRawState(out object? identifier, out _);
            return identifier switch
            {
                null => 0,
                string text => SizeOf(text),
                ByteString bytes => (2 * kObjectSize) + SizeOf(bytes),
                _ => 2 * kObjectSize
            };
        }

        private static long SizeOf(ExpandedNodeId value)
        {
            return SizeOf(value.InnerNodeId) + SizeOf(value.NamespaceUri);
        }

        /// <summary>
        /// Adds what a variant refers to.
        /// </summary>
        private void AddReferences(in Variant value)
        {
            switch (value.TypeInfo.BuiltInType)
            {
                case BuiltInType.Boolean:
                    AddArray<bool>(value);
                    break;
                case BuiltInType.SByte:
                    AddArray<sbyte>(value);
                    break;
                case BuiltInType.Byte:
                    AddArray<byte>(value);
                    break;
                case BuiltInType.Int16:
                    AddArray<short>(value);
                    break;
                case BuiltInType.UInt16:
                    AddArray<ushort>(value);
                    break;
                case BuiltInType.Int32:
                    AddArray<int>(value);
                    break;
                case BuiltInType.UInt32:
                    AddArray<uint>(value);
                    break;
                case BuiltInType.Int64:
                    AddArray<long>(value);
                    break;
                case BuiltInType.UInt64:
                    AddArray<ulong>(value);
                    break;
                case BuiltInType.Float:
                    AddArray<float>(value);
                    break;
                case BuiltInType.Double:
                    AddArray<double>(value);
                    break;
                case BuiltInType.DateTime:
                    AddArray<DateTimeUtc>(value);
                    break;
                case BuiltInType.Enumeration:
                    AddArray<EnumValue>(value);
                    break;
                case BuiltInType.StatusCode:
                    AddArray<StatusCode>(value);
                    break;
                case BuiltInType.Guid:
                    if (AddBox<Uuid>(value))
                    {
                        break;
                    }
                    AddArray<Uuid>(value);
                    break;
                case BuiltInType.String:
                    if (AddBox<string>(value) && value.TryGetValue(out string text))
                    {
                        AddString(text);
                    }
                    else
                    {
                        foreach (string element in AddArray<string>(value))
                        {
                            AddString(element);
                        }
                    }
                    break;
                case BuiltInType.ByteString:
                    if (AddBox<ByteString>(value) && value.TryGetValue(out ByteString bytes))
                    {
                        AddByteString(bytes);
                    }
                    else
                    {
                        foreach (ByteString element in AddArray<ByteString>(value))
                        {
                            AddByteString(element);
                        }
                    }
                    break;
                case BuiltInType.XmlElement:
                    if (AddBox<XmlElement>(value) && value.TryGetValue(out XmlElement xml))
                    {
                        AddXmlElement(xml);
                    }
                    else
                    {
                        foreach (XmlElement element in AddArray<XmlElement>(value))
                        {
                            AddXmlElement(element);
                        }
                    }
                    break;
                case BuiltInType.NodeId:
                    if (AddBox<NodeId>(value) && value.TryGetValue(out NodeId nodeId))
                    {
                        AddNodeId(nodeId);
                    }
                    else
                    {
                        foreach (NodeId element in AddArray<NodeId>(value))
                        {
                            AddNodeId(element);
                        }
                    }
                    break;
                case BuiltInType.ExpandedNodeId:
                    if (AddBox<ExpandedNodeId>(value) && value.TryGetValue(out ExpandedNodeId expandedNodeId))
                    {
                        AddExpandedNodeId(expandedNodeId);
                    }
                    else
                    {
                        foreach (ExpandedNodeId element in AddArray<ExpandedNodeId>(value))
                        {
                            AddExpandedNodeId(element);
                        }
                    }
                    break;
                case BuiltInType.QualifiedName:
                    if (AddBox<QualifiedName>(value) && value.TryGetValue(out QualifiedName name))
                    {
                        AddQualifiedName(name);
                    }
                    else
                    {
                        foreach (QualifiedName element in AddArray<QualifiedName>(value))
                        {
                            AddQualifiedName(element);
                        }
                    }
                    break;
                case BuiltInType.LocalizedText:
                    if (AddBox<LocalizedText>(value) && value.TryGetValue(out LocalizedText localizedText))
                    {
                        AddLocalizedText(localizedText);
                    }
                    else
                    {
                        foreach (LocalizedText element in AddArray<LocalizedText>(value))
                        {
                            AddLocalizedText(element);
                        }
                    }
                    break;
                case BuiltInType.ExtensionObject:
                    if (AddBox<ExtensionObject>(value) && value.TryGetValue(out ExtensionObject extension))
                    {
                        AddExtensionObject(extension);
                    }
                    else
                    {
                        foreach (ExtensionObject element in AddArray<ExtensionObject>(value))
                        {
                            AddExtensionObject(element);
                        }
                    }
                    break;
                case BuiltInType.DataValue:
                    if (AddBox<DataValue>(value) && value.TryGetValue(out DataValue dataValue))
                    {
                        AddDataValue(dataValue);
                    }
                    else
                    {
                        foreach (DataValue element in AddArray<DataValue>(value))
                        {
                            AddDataValue(element);
                        }
                    }
                    break;
                case BuiltInType.Variant:
                    foreach (Variant element in AddArray<Variant>(value))
                    {
                        AddVariant(element);
                    }
                    break;
            }
        }

        /// <summary>
        /// Adds the box of a scalar that a variant does not store inline.
        /// </summary>
        /// <typeparam name="T">The type of the scalar.</typeparam>
        private bool AddBox<T>(in Variant value)
        {
            if (!value.TypeInfo.IsScalar)
            {
                return false;
            }
            m_size += kObjectSize + Unsafe.SizeOf<T>();
            return true;
        }

        /// <summary>
        /// Adds the storage of the array or matrix in a variant and returns its elements.
        /// </summary>
        /// <typeparam name="T">The type of the elements.</typeparam>
        private ArrayOf<T> AddArray<T>(in Variant value)
        {
            BuiltInType type = value.TypeInfo.BuiltInType;
            ArrayOf<T> elements;
            if (value.TypeInfo.IsMatrix && value.TryGetMatrix(out MatrixOf<T> matrix, type))
            {
                elements = matrix.ToArrayOf();
            }
            else
            {
                value.TryGetArray(out elements, type);
            }
            m_size += kObjectSize + Unsafe.SizeOf<ArrayOf<T>>();
            AddElements(elements);
            return elements;
        }

        private void AddElements<T>(ArrayOf<T> values)
        {
            if (values.Count > 0)
            {
                m_size += kObjectSize + ((long)values.Count * Unsafe.SizeOf<T>());
            }
        }

        private void AddInline<T>()
        {
            m_size += Unsafe.SizeOf<T>();
        }

        private void AddString(string? value)
        {
            m_size += SizeOf(value);
        }

        private void AddByteString(ByteString value)
        {
            m_size += SizeOf(value);
        }

        private void AddXmlElement(XmlElement value)
        {
            m_size += SizeOf(value.OuterXml);
        }

        private void AddNodeId(NodeId value)
        {
            m_size += SizeOf(value);
        }

        private void AddExpandedNodeId(ExpandedNodeId value)
        {
            m_size += SizeOf(value);
        }

        private void AddQualifiedName(QualifiedName value)
        {
            m_size += SizeOf(value.Name);
        }

        private void AddLocalizedText(LocalizedText value)
        {
            m_size += value.EstimateRetainedSize();
        }

        private void AddVariant(in Variant value)
        {
            object? reference = value.StoredReference;
            if (reference is string text)
            {
                m_size += SizeOf(text);
            }
            else if (reference is byte[] bytes)
            {
                m_size += kObjectSize + bytes.Length;
            }
            else if (reference != null)
            {
                AddReferences(value);
            }
        }

        private void AddDataValue(in DataValue value)
        {
            AddVariant(value.WrappedValue);
        }

        private void AddExtensionObject(ExtensionObject value)
        {
            m_size += SizeOf(value.TypeId);
            if (value.IsDeferred)
            {
                m_size += (2 * kObjectSize) + value.DeferredBodyLength;
            }
            else if (value.TryGetValue(out IEncodeable? structure))
            {
                AddStructure(structure);
            }
            else if (value.TryGetAsBinary(out ByteString binary))
            {
                m_size += (2 * kObjectSize) + SizeOf(binary);
            }
            else if (value.TryGetAsXml(out XmlElement xml))
            {
                m_size += (2 * kObjectSize) + SizeOf(xml.OuterXml);
            }
            else if (value.TryGetAsJson(out string? json))
            {
                m_size += SizeOf(json);
            }
        }

        private void AddStructure<T>(T? value)
            where T : IEncodeable
        {
            if (value is not null)
            {
                m_size += kObjectSize;
                value.Encode(this);
            }
        }

        private void AddDiagnosticInfo(DiagnosticInfo? value)
        {
            for (DiagnosticInfo? info = value; info != null; info = info.InnerDiagnosticInfo)
            {
                m_size += kDiagnosticInfoSize + SizeOf(info.AdditionalInfo);
            }
        }

        /// <inheritdoc/>
        public EncodingType EncodingType => EncodingType.Binary;

        /// <inheritdoc/>
        public bool CanOmitFields => false;

        /// <inheritdoc/>
        public IServiceMessageContext Context => AmbientMessageContext.CurrentContext;

        /// <inheritdoc/>
        public void Dispose()
        {
        }

        /// <inheritdoc/>
        public int Close()
        {
            return 0;
        }

        /// <inheritdoc/>
        public string? CloseAndReturnText()
        {
            return null;
        }

        /// <inheritdoc/>
        public void SetMappingTables(NamespaceTable namespaceUris, StringTable serverUris)
        {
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
        public void EncodeMessage<T>(T message) where T : IEncodeable, new()
        {
            AddStructure(message);
        }

        /// <inheritdoc/>
        public void EncodeMessage<T>(T message, ExpandedNodeId encodeableTypeId)
            where T : IEncodeable
        {
            AddStructure(message);
        }

        /// <inheritdoc/>
        public void WriteSwitchField(uint switchField, out string? fieldName)
        {
            fieldName = null;
            AddInline<uint>();
        }

        /// <inheritdoc/>
        public void WriteEncodingMask(uint encodingMask)
        {
            AddInline<uint>();
        }

        /// <inheritdoc/>
        public void WriteBoolean(string? fieldName, bool value)
        {
            AddInline<bool>();
        }

        /// <inheritdoc/>
        public void WriteSByte(string? fieldName, sbyte value)
        {
            AddInline<sbyte>();
        }

        /// <inheritdoc/>
        public void WriteByte(string? fieldName, byte value)
        {
            AddInline<byte>();
        }

        /// <inheritdoc/>
        public void WriteInt16(string? fieldName, short value)
        {
            AddInline<short>();
        }

        /// <inheritdoc/>
        public void WriteUInt16(string? fieldName, ushort value)
        {
            AddInline<ushort>();
        }

        /// <inheritdoc/>
        public void WriteInt32(string? fieldName, int value)
        {
            AddInline<int>();
        }

        /// <inheritdoc/>
        public void WriteUInt32(string? fieldName, uint value)
        {
            AddInline<uint>();
        }

        /// <inheritdoc/>
        public void WriteInt64(string? fieldName, long value)
        {
            AddInline<long>();
        }

        /// <inheritdoc/>
        public void WriteUInt64(string? fieldName, ulong value)
        {
            AddInline<ulong>();
        }

        /// <inheritdoc/>
        public void WriteFloat(string? fieldName, float value)
        {
            AddInline<float>();
        }

        /// <inheritdoc/>
        public void WriteDouble(string? fieldName, double value)
        {
            AddInline<double>();
        }

        /// <inheritdoc/>
        public void WriteDateTime(string? fieldName, DateTimeUtc value)
        {
            AddInline<DateTimeUtc>();
        }

        /// <inheritdoc/>
        public void WriteGuid(string? fieldName, Uuid value)
        {
            AddInline<Uuid>();
        }

        /// <inheritdoc/>
        public void WriteStatusCode(string? fieldName, StatusCode value)
        {
            AddInline<StatusCode>();
        }

        /// <inheritdoc/>
        public void WriteEnumerated(string? fieldName, EnumValue value)
        {
            AddInline<EnumValue>();
        }

        /// <inheritdoc/>
        public void WriteString(string? fieldName, string? value)
        {
            AddInline<string?>();
            AddString(value);
        }

        /// <inheritdoc/>
        public void WriteByteString(string? fieldName, ByteString value)
        {
            AddInline<ByteString>();
            AddByteString(value);
        }

        /// <inheritdoc/>
        public void WriteXmlElement(string? fieldName, XmlElement value)
        {
            AddInline<XmlElement>();
            AddXmlElement(value);
        }

        /// <inheritdoc/>
        public void WriteNodeId(string? fieldName, NodeId value)
        {
            AddInline<NodeId>();
            AddNodeId(value);
        }

        /// <inheritdoc/>
        public void WriteExpandedNodeId(string? fieldName, ExpandedNodeId value)
        {
            AddInline<ExpandedNodeId>();
            AddExpandedNodeId(value);
        }

        /// <inheritdoc/>
        public void WriteQualifiedName(string? fieldName, QualifiedName value)
        {
            AddInline<QualifiedName>();
            AddQualifiedName(value);
        }

        /// <inheritdoc/>
        public void WriteLocalizedText(string? fieldName, LocalizedText value)
        {
            AddInline<LocalizedText>();
            AddLocalizedText(value);
        }

        /// <inheritdoc/>
        public void WriteExtensionObject(string? fieldName, ExtensionObject value)
        {
            AddInline<ExtensionObject>();
            AddExtensionObject(value);
        }

        /// <inheritdoc/>
        public void WriteDiagnosticInfo(string? fieldName, DiagnosticInfo? value)
        {
            AddInline<DiagnosticInfo?>();
            AddDiagnosticInfo(value);
        }

        /// <inheritdoc/>
        public void WriteVariant(string? fieldName, in Variant value)
        {
            AddInline<Variant>();
            AddVariant(value);
        }

        /// <inheritdoc/>
        public void WriteDataValue(string? fieldName, in DataValue value)
        {
            AddInline<DataValue>();
            AddDataValue(value);
        }

        /// <inheritdoc/>
        public void WriteVariantValue(string? fieldName, in Variant value)
        {
            WriteVariant(fieldName, value);
        }

#if NET5_0_OR_GREATER
        /// <inheritdoc/>
        public void WriteByteString(string? fieldName, ReadOnlySpan<byte> value)
        {
            m_size += Unsafe.SizeOf<ByteString>() + kObjectSize + value.Length;
        }

#endif
        /// <inheritdoc/>
        public void WriteEnumerated<T>(string? fieldName, T value) where T : struct, Enum
        {
            AddInline<T>();
        }

        /// <inheritdoc/>
        public void WriteEncodeable<T>(string? fieldName, T value) where T : IEncodeable, new()
        {
            AddStructure(value);
        }

        /// <inheritdoc/>
        public void WriteEncodeable<T>(string? fieldName, T value, ExpandedNodeId encodeableTypeId)
            where T : IEncodeable
        {
            AddStructure(value);
        }

        /// <inheritdoc/>
        public void WriteEncodeableAsExtensionObject<T>(string? fieldName, T value)
            where T : IEncodeable
        {
            AddStructure(value);
        }

        /// <inheritdoc/>
        public void WriteBooleanArray(string? fieldName, ArrayOf<bool> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteSByteArray(string? fieldName, ArrayOf<sbyte> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteByteArray(string? fieldName, ArrayOf<byte> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteInt16Array(string? fieldName, ArrayOf<short> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteUInt16Array(string? fieldName, ArrayOf<ushort> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteInt32Array(string? fieldName, ArrayOf<int> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteUInt32Array(string? fieldName, ArrayOf<uint> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteInt64Array(string? fieldName, ArrayOf<long> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteUInt64Array(string? fieldName, ArrayOf<ulong> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteFloatArray(string? fieldName, ArrayOf<float> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteDoubleArray(string? fieldName, ArrayOf<double> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteDateTimeArray(string? fieldName, ArrayOf<DateTimeUtc> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteGuidArray(string? fieldName, ArrayOf<Uuid> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteStatusCodeArray(string? fieldName, ArrayOf<StatusCode> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteEnumeratedArray(string? fieldName, ArrayOf<EnumValue> values)
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteStringArray(string? fieldName, ArrayOf<string> values)
        {
            AddElements(values);
            foreach (string value in values)
            {
                AddString(value);
            }
        }

        /// <inheritdoc/>
        public void WriteByteStringArray(string? fieldName, ArrayOf<ByteString> values)
        {
            AddElements(values);
            foreach (ByteString value in values)
            {
                AddByteString(value);
            }
        }

        /// <inheritdoc/>
        public void WriteXmlElementArray(string? fieldName, ArrayOf<XmlElement> values)
        {
            AddElements(values);
            foreach (XmlElement value in values)
            {
                AddXmlElement(value);
            }
        }

        /// <inheritdoc/>
        public void WriteNodeIdArray(string? fieldName, ArrayOf<NodeId> values)
        {
            AddElements(values);
            foreach (NodeId value in values)
            {
                AddNodeId(value);
            }
        }

        /// <inheritdoc/>
        public void WriteExpandedNodeIdArray(string? fieldName, ArrayOf<ExpandedNodeId> values)
        {
            AddElements(values);
            foreach (ExpandedNodeId value in values)
            {
                AddExpandedNodeId(value);
            }
        }

        /// <inheritdoc/>
        public void WriteQualifiedNameArray(string? fieldName, ArrayOf<QualifiedName> values)
        {
            AddElements(values);
            foreach (QualifiedName value in values)
            {
                AddQualifiedName(value);
            }
        }

        /// <inheritdoc/>
        public void WriteLocalizedTextArray(string? fieldName, ArrayOf<LocalizedText> values)
        {
            AddElements(values);
            foreach (LocalizedText value in values)
            {
                AddLocalizedText(value);
            }
        }

        /// <inheritdoc/>
        public void WriteExtensionObjectArray(string? fieldName, ArrayOf<ExtensionObject> values)
        {
            AddElements(values);
            foreach (ExtensionObject value in values)
            {
                AddExtensionObject(value);
            }
        }

        /// <inheritdoc/>
        public void WriteDiagnosticInfoArray(string? fieldName, ArrayOf<DiagnosticInfo> values)
        {
            AddElements(values);
            foreach (DiagnosticInfo value in values)
            {
                AddDiagnosticInfo(value);
            }
        }

        /// <inheritdoc/>
        public void WriteVariantArray(string? fieldName, ArrayOf<Variant> values)
        {
            AddElements(values);
            foreach (Variant value in values)
            {
                AddVariant(value);
            }
        }

        /// <inheritdoc/>
        public void WriteDataValueArray(string? fieldName, ArrayOf<DataValue> values)
        {
            AddElements(values);
            foreach (DataValue value in values)
            {
                AddDataValue(value);
            }
        }

        /// <inheritdoc/>
        public void WriteEnumeratedArray<T>(string? fieldName, ArrayOf<T> values)
            where T : struct, Enum
        {
            AddElements(values);
        }

        /// <inheritdoc/>
        public void WriteEncodeableArray<T>(string? fieldName, ArrayOf<T> values)
            where T : IEncodeable, new()
        {
            AddStructures(values);
        }

        /// <inheritdoc/>
        public void WriteEncodeableArray<T>(
            string? fieldName,
            ArrayOf<T> values,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            AddStructures(values);
        }

        /// <inheritdoc/>
        public void WriteEncodeableArrayAsExtensionObjects<T>(string? fieldName, ArrayOf<T> values)
            where T : IEncodeable
        {
            AddStructures(values);
        }

        /// <inheritdoc/>
        public void WriteEncodeableMatrix<T>(string? fieldName, MatrixOf<T> values)
            where T : IEncodeable, new()
        {
            AddStructures(values.ToArrayOf());
        }

        /// <inheritdoc/>
        public void WriteEncodeableMatrix<T>(
            string? fieldName,
            MatrixOf<T> values,
            ExpandedNodeId encodeableTypeId) where T : IEncodeable
        {
            AddStructures(values.ToArrayOf());
        }

        private void AddStructures<T>(ArrayOf<T> values)
            where T : IEncodeable
        {
            AddElements(values);
            foreach (T value in values)
            {
                AddStructure(value);
            }
        }

        /// <summary>
        /// The header of an object, with the length of an array or a string.
        /// </summary>
        internal const int kObjectSize = 24;

        private const int kDiagnosticInfoSize = 64;

        /// <summary>
        /// The largest list of nodes a thread keeps for the next estimate.
        /// </summary>
        private const int kMaxRetainedNodes = 256;

        [ThreadStatic]
        private static List<BaseInstanceState>? t_nodes;

        [ThreadStatic]
        private static RetainedSizeEncoder? t_encoder;

        private long m_size;
    }
}
