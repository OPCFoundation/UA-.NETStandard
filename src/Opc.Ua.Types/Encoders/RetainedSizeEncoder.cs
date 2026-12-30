// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Opc.Ua.Encoders;
using Opc.Ua.Types;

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
    /// A view of a part of an array counts with the whole array, which it keeps alive. Values
    /// that cannot be visited completely count as <see cref="kUnknownSize"/>: they are nested too
    /// deeply, refer to themselves or fail to encode.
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
        /// The number of bytes that a text refers to.
        /// </summary>
        /// <param name="value">The text.</param>
        /// <param name="includeText">Whether to count the string of the text.</param>
        /// <param name="includeTranslation">Whether to count the translations and arguments.</param>
        public static long Estimate(LocalizedText value, bool includeText, bool includeTranslation)
        {
            RetainedSizeEncoder encoder = t_encoder ?? new RetainedSizeEncoder();
            encoder.Begin();
            bool complete = false;
            try
            {
                encoder.AddLocalizedText(value, includeText, includeTranslation);
                complete = true;
            }
            catch
            {
                // counts as unknown.
            }
            long size = encoder.End(complete);
            t_encoder = encoder;
            return size;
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
        /// Adds the values of the variables below <paramref name="node"/>, and its own value,
        /// to the values that are held already.
        /// </summary>
        public static void HoldValues(ISystemContext context, NodeState node, RetainedValues held)
        {
            VisitValues(context, node, held);
        }

        /// <summary>
        /// The array that an array, matrix or byte string is a view of, or <c>null</c> for any
        /// other value.
        /// </summary>
        public static object? BufferOf(in Variant value)
        {
            object? reference = value.StoredReference;
            if (reference is null or string ||
                (value.TypeInfo.IsScalar && value.TypeInfo.BuiltInType != BuiltInType.ByteString))
            {
                return null;
            }
            if (reference is byte[])
            {
                return reference;
            }
            RetainedSizeEncoder encoder = t_encoder ?? new RetainedSizeEncoder();
            encoder.Begin();
            encoder.m_bufferOnly = true;
            encoder.AddReferences(value);
            object? buffer = encoder.m_buffer;
            encoder.End(true);
            t_encoder = encoder;
            return buffer;
        }

        /// <summary>
        /// Adds up the sizes of the values, or adds the values to <paramref name="held"/>.
        /// </summary>
        private static long VisitValues(ISystemContext context, NodeState node, RetainedValues? held)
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
                    if (held != null)
                    {
                        held.Hold(variable.Value);
                    }
                    else
                    {
                        size += reference is string text ? SizeOf(text) : Estimate(variable.Value);
                    }
                }
                current.GetChildren(context, nodes);
                if (next == nodes.Count)
                {
                    break;
                }
                if (nodes.Count > kMaxNodes)
                {
                    // a node is most likely its own descendant.
                    size = kUnknownSize;
                    break;
                }
                current = nodes[next];
            }
            if (nodes.Capacity <= kMaxRetainedNodes)
            {
                nodes.Clear();
                t_nodes = nodes;
            }
            return Math.Min(size, kUnknownSize);
        }

        /// <summary>
        /// Starts an estimate. An estimate made while a structure encodes itself uses another encoder.
        /// </summary>
        private void Begin()
        {
            t_encoder = null;
            m_size = 0;
            m_depth = 0;
            m_visits = 0;
            m_bufferOnly = false;
        }

        /// <summary>
        /// Ends an estimate and returns the size.
        /// </summary>
        private long End(bool complete)
        {
            m_buffer = null;
            m_symbol = null;
            return complete ? Math.Min(m_size, kUnknownSize) : kUnknownSize;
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
            encoder.Begin();
            bool complete = false;
            try
            {
                encoder.AddReferences(value);
                complete = true;
            }
            catch
            {
                // counts as unknown: what was not visited is held as well.
            }
            long size = encoder.End(complete);
            t_encoder = encoder;
            return size;
        }

        internal static long SizeOf(string? value)
        {
            return string.IsNullOrEmpty(value) ? 0 : kObjectSize + ((long)value!.Length * sizeof(char));
        }

        private static long SizeOf(ByteString value)
        {
            int length = MemoryMarshal.TryGetArray(value.Memory, out ArraySegment<byte> segment) && segment.Array != null
                ? segment.Array.Length
                : value.Length;
            return length == 0 ? 0 : kObjectSize + length;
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
                    // the enumeration type that a scalar refers to is shared.
                    if (!value.TypeInfo.IsScalar)
                    {
                        foreach (EnumValue element in Visit(AddArray<EnumValue>(value)))
                        {
                            AddSymbol(element.Source as string);
                        }
                    }
                    break;
                case BuiltInType.StatusCode:
                    foreach (StatusCode element in Visit(AddArray<StatusCode>(value)))
                    {
                        AddSymbol(element.OwnSymbolicId);
                    }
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
                        foreach (string element in Visit(AddArray<string>(value)))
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
                        foreach (ByteString element in Visit(AddArray<ByteString>(value)))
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
                        foreach (XmlElement element in Visit(AddArray<XmlElement>(value)))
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
                        foreach (NodeId element in Visit(AddArray<NodeId>(value)))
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
                        foreach (ExpandedNodeId element in Visit(AddArray<ExpandedNodeId>(value)))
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
                        foreach (QualifiedName element in Visit(AddArray<QualifiedName>(value)))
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
                        foreach (LocalizedText element in Visit(AddArray<LocalizedText>(value)))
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
                        foreach (ExtensionObject element in Visit(AddArray<ExtensionObject>(value)))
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
                        foreach (DataValue element in Visit(AddArray<DataValue>(value)))
                        {
                            AddDataValue(element);
                        }
                    }
                    break;
                case BuiltInType.Variant:
                    foreach (Variant element in Visit(AddArray<Variant>(value)))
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
        /// Adds the storage of the array or matrix in a variant and returns the elements to visit.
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
            return AddElements(elements);
        }

        /// <summary>
        /// Adds the storage of the elements and returns the elements to visit. These are all
        /// elements of the array when <paramref name="values"/> is a view of a part of it, and
        /// none when the array was just added for another view.
        /// </summary>
        /// <typeparam name="T">The type of the elements.</typeparam>
        /// <param name="values">The elements.</param>
        private ArrayOf<T> AddElements<T>(ArrayOf<T> values)
        {
            int count = values.Count;
            if (MemoryMarshal.TryGetArray(values.Memory, out ArraySegment<T> segment) && segment.Array != null)
            {
                count = segment.Array.Length;
                if (count > 0 && !AddBuffer(segment.Array))
                {
                    return default;
                }
                if (count > segment.Count)
                {
                    values = new ArrayOf<T>(segment.Array);
                }
            }
            if (count > 0)
            {
                m_size += kObjectSize + ((long)count * Unsafe.SizeOf<T>());
            }
            return values;
        }

        /// <summary>
        /// Whether the size of an array has to be added: not when it was the last one added,
        /// which is the case for views cut from the same array one after the other.
        /// </summary>
        private bool AddBuffer(object buffer)
        {
            if (ReferenceEquals(m_buffer, buffer))
            {
                return false;
            }
            m_buffer = buffer;
            return !m_bufferOnly;
        }

        /// <summary>
        /// Adds a symbol, which consecutive elements often share.
        /// </summary>
        private void AddSymbol(string? value)
        {
            if (value != null && !ReferenceEquals(m_symbol, value))
            {
                m_symbol = value;
                m_size += SizeOf(value);
            }
        }

        /// <summary>
        /// Counts elements that are visited one by one.
        /// </summary>
        /// <typeparam name="T">The type of the elements.</typeparam>
        /// <param name="values">The elements.</param>
        private ArrayOf<T> Visit<T>(ArrayOf<T> values)
        {
            CountVisits(values.Count);
            return values;
        }

        /// <summary>
        /// Stops the estimate when it takes too long, which happens when nested values are
        /// shared and are therefore visited over and over again.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void CountVisits(int count)
        {
            m_visits += count;
            if (m_visits > kMaxVisits)
            {
                throw LimitReached();
            }
        }

        /// <summary>
        /// Enters a nested value. Stops the estimate when the values are nested too deeply for
        /// the stack or any encoder, as values that refer to themselves are.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void Enter()
        {
            CountVisits(1);
            if (++m_depth > kMaxDepth || !HasSufficientStack())
            {
                throw LimitReached();
            }
        }

        private static ServiceResultException LimitReached()
        {
            return new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded);
        }

        private static bool HasSufficientStack()
        {
#if NET5_0_OR_GREATER
            return RuntimeHelpers.TryEnsureSufficientExecutionStack();
#else
            try
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return true;
            }
            catch (InsufficientExecutionStackException)
            {
                return false;
            }
#endif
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
            if (!MemoryMarshal.TryGetArray(value.Memory, out ArraySegment<byte> segment) ||
                segment.Array == null ||
                AddBuffer(segment.Array))
            {
                m_size += SizeOf(value);
            }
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
            AddLocalizedText(value, true, true);
        }

        private void AddLocalizedText(LocalizedText value, bool includeText, bool includeTranslation)
        {
            m_size += value.EstimateRetainedSize(includeText, includeTranslation);
            if (includeTranslation && value.FormatArguments is { } arguments)
            {
                AddArguments(arguments);
            }
        }

        private void AddArguments(object?[] arguments)
        {
            Enter();
            m_size += kObjectSize + ((long)arguments.Length * IntPtr.Size);
            foreach (object? argument in arguments)
            {
                if (argument != null)
                {
                    CountVisits(1);
                    m_size += kObjectSize;
                    AddArgument(argument);
                }
            }
            m_depth--;
        }

        /// <summary>
        /// Adds what a formatting argument refers to. An object of the application counts with
        /// its header only, because nothing tells what it holds.
        /// </summary>
        private void AddArgument(object argument)
        {
            switch (argument)
            {
                case string text:
                    AddString(text);
                    break;
                case Variant variant:
                    AddInline<Variant>();
                    AddVariant(variant);
                    break;
                case LocalizedText localizedText:
                    AddInline<LocalizedText>();
                    AddLocalizedText(localizedText);
                    break;
                case QualifiedName name:
                    AddInline<QualifiedName>();
                    AddQualifiedName(name);
                    break;
                case NodeId nodeId:
                    AddInline<NodeId>();
                    AddNodeId(nodeId);
                    break;
                case ExpandedNodeId nodeId:
                    AddInline<ExpandedNodeId>();
                    AddExpandedNodeId(nodeId);
                    break;
                case ByteString bytes:
                    AddInline<ByteString>();
                    AddByteString(bytes);
                    break;
                case ExtensionObject extension:
                    AddInline<ExtensionObject>();
                    AddExtensionObject(extension);
                    break;
                case IEncodeable structure:
                    AddStructure(structure);
                    break;
                case object?[] array:
                    AddArguments(array);
                    break;
                case Array array:
                    m_size += array.GetType().GetElementType()!.IsPrimitive
                        ? Buffer.ByteLength(array)
                        : (long)array.Length * Unsafe.SizeOf<Variant>();
                    break;
            }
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
                if (AddBuffer(bytes))
                {
                    m_size += kObjectSize + bytes.Length;
                }
            }
            else if (reference != null)
            {
                Enter();
                AddReferences(value);
                m_depth--;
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
                switch (value.DecodedDeferredBody)
                {
                    case IEncodeable decoded:
                        AddStructure(decoded);
                        break;
                    case ByteString bytes:
                        AddByteString(bytes);
                        break;
                }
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
            if (value is null)
            {
                return;
            }
            Enter();
            m_size += kObjectSize;
            if (value is Decimal number)
            {
                // Encode would format the number.
                m_size += Unsafe.SizeOf<System.Numerics.BigInteger>() + kObjectSize + number.UnscaledSize;
            }
            else if (value is Structure structure && structure.HasStandardFields)
            {
                // Encode would create the fields that nobody used yet.
                AddFields(structure);
            }
            else
            {
                value.Encode(this);
            }
            m_depth--;
        }

        private void AddFields(Structure structure)
        {
            if (structure.CreatedFields is { } fields)
            {
                foreach (Field field in fields)
                {
                    AddField(field);
                }
            }
            else if (structure.CreatedField is { } single)
            {
                AddField(single);
            }
        }

        private void AddField(Field field)
        {
            m_size += kFieldSize;
            AddVariant(field.Value);
        }

        private void AddDiagnosticInfo(DiagnosticInfo? value)
        {
            int depth = 0;
            for (DiagnosticInfo? info = value; info != null; info = info.InnerDiagnosticInfo)
            {
                if (++depth > kMaxDepth)
                {
                    throw LimitReached();
                }
                CountVisits(1);
                m_size += kDiagnosticInfoSize + SizeOf(info.AdditionalInfo);
                AddSymbol(info.InnerStatusCode.OwnSymbolicId);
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
            AddSymbol(value.OwnSymbolicId);
        }

        /// <inheritdoc/>
        public void WriteEnumerated(string? fieldName, EnumValue value)
        {
            AddInline<EnumValue>();
            AddSymbol(value.Source as string);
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
            foreach (StatusCode value in Visit(AddElements(values)))
            {
                AddSymbol(value.OwnSymbolicId);
            }
        }

        /// <inheritdoc/>
        public void WriteEnumeratedArray(string? fieldName, ArrayOf<EnumValue> values)
        {
            foreach (EnumValue value in Visit(AddElements(values)))
            {
                AddSymbol(value.Source as string);
            }
        }

        /// <inheritdoc/>
        public void WriteStringArray(string? fieldName, ArrayOf<string> values)
        {
            foreach (string value in Visit(AddElements(values)))
            {
                AddString(value);
            }
        }

        /// <inheritdoc/>
        public void WriteByteStringArray(string? fieldName, ArrayOf<ByteString> values)
        {
            foreach (ByteString value in Visit(AddElements(values)))
            {
                AddByteString(value);
            }
        }

        /// <inheritdoc/>
        public void WriteXmlElementArray(string? fieldName, ArrayOf<XmlElement> values)
        {
            foreach (XmlElement value in Visit(AddElements(values)))
            {
                AddXmlElement(value);
            }
        }

        /// <inheritdoc/>
        public void WriteNodeIdArray(string? fieldName, ArrayOf<NodeId> values)
        {
            foreach (NodeId value in Visit(AddElements(values)))
            {
                AddNodeId(value);
            }
        }

        /// <inheritdoc/>
        public void WriteExpandedNodeIdArray(string? fieldName, ArrayOf<ExpandedNodeId> values)
        {
            foreach (ExpandedNodeId value in Visit(AddElements(values)))
            {
                AddExpandedNodeId(value);
            }
        }

        /// <inheritdoc/>
        public void WriteQualifiedNameArray(string? fieldName, ArrayOf<QualifiedName> values)
        {
            foreach (QualifiedName value in Visit(AddElements(values)))
            {
                AddQualifiedName(value);
            }
        }

        /// <inheritdoc/>
        public void WriteLocalizedTextArray(string? fieldName, ArrayOf<LocalizedText> values)
        {
            foreach (LocalizedText value in Visit(AddElements(values)))
            {
                AddLocalizedText(value);
            }
        }

        /// <inheritdoc/>
        public void WriteExtensionObjectArray(string? fieldName, ArrayOf<ExtensionObject> values)
        {
            foreach (ExtensionObject value in Visit(AddElements(values)))
            {
                AddExtensionObject(value);
            }
        }

        /// <inheritdoc/>
        public void WriteDiagnosticInfoArray(string? fieldName, ArrayOf<DiagnosticInfo> values)
        {
            foreach (DiagnosticInfo value in Visit(AddElements(values)))
            {
                AddDiagnosticInfo(value);
            }
        }

        /// <inheritdoc/>
        public void WriteVariantArray(string? fieldName, ArrayOf<Variant> values)
        {
            foreach (Variant value in Visit(AddElements(values)))
            {
                AddVariant(value);
            }
        }

        /// <inheritdoc/>
        public void WriteDataValueArray(string? fieldName, ArrayOf<DataValue> values)
        {
            foreach (DataValue value in Visit(AddElements(values)))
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
            foreach (T value in Visit(AddElements(values)))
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

        /// <summary>
        /// A field of a <see cref="Structure"/> and its place in the list.
        /// </summary>
        private const int kFieldSize = 96;

        /// <summary>
        /// The deepest nesting that is visited, well beyond what the encoders accept by default.
        /// </summary>
        internal const int kMaxDepth = 512;

        /// <summary>
        /// The size of a value that cannot be visited completely: more than any budget, and
        /// small enough that the sizes of many values can be added.
        /// </summary>
        internal const long kUnknownSize = 1L << 40;

        /// <summary>
        /// The largest number of elements and structures that are visited one by one, which
        /// takes well below a second.
        /// </summary>
        private const long kMaxVisits = 1L << 26;

        /// <summary>
        /// The largest number of nodes that an event has.
        /// </summary>
        private const int kMaxNodes = 1 << 16;

        [ThreadStatic]
        private static List<BaseInstanceState>? t_nodes;

        [ThreadStatic]
        private static RetainedSizeEncoder? t_encoder;

        private bool m_bufferOnly;
        private int m_depth;
        private object? m_buffer;
        private string? m_symbol;
        private long m_size;
        private long m_visits;
    }
}
