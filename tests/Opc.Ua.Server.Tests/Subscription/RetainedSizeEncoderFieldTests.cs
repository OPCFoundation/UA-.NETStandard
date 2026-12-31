// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Every type of value counts with its inline size and with what it refers to, as a field
    /// of a structure and in a variant.
    /// </summary>
    [TestFixture]
    [Category("Subscription")]
    public sealed class RetainedSizeEncoderFieldTests
    {
        private static IEnumerable<TestCaseData> Fields()
        {
            yield return Field<uint>("SwitchField", 0, e => e.WriteSwitchField(1, out _));
            yield return Field<uint>("EncodingMask", 0, e => e.WriteEncodingMask(1));
            yield return Field<bool>("Boolean", 0, e => e.WriteBoolean(null, true));
            yield return Field<sbyte>("SByte", 0, e => e.WriteSByte(null, 1));
            yield return Field<byte>("Byte", 0, e => e.WriteByte(null, 1));
            yield return Field<short>("Int16", 0, e => e.WriteInt16(null, 1));
            yield return Field<ushort>("UInt16", 0, e => e.WriteUInt16(null, 1));
            yield return Field<int>("Int32", 0, e => e.WriteInt32(null, 1));
            yield return Field<uint>("UInt32", 0, e => e.WriteUInt32(null, 1));
            yield return Field<long>("Int64", 0, e => e.WriteInt64(null, 1));
            yield return Field<ulong>("UInt64", 0, e => e.WriteUInt64(null, 1));
            yield return Field<float>("Float", 0, e => e.WriteFloat(null, 1));
            yield return Field<double>("Double", 0, e => e.WriteDouble(null, 1));
            yield return Field<DateTimeUtc>("DateTime", 0, e => e.WriteDateTime(null, DateTimeUtc.Now));
            yield return Field<Uuid>("Guid", 0, e => e.WriteGuid(null, Uuid.NewUuid()));
            yield return Field<NodeClass>("Enum", 0, e => e.WriteEnumerated(null, NodeClass.Method));
            yield return Field<StatusCode>("StatusCode", kText, e => e.WriteStatusCode(null, Symbol()));
            yield return Field<EnumValue>("Enumerated", kText, e => e.WriteEnumerated(null, EnumSymbol()));
            yield return Field<string>("String", kText, e => e.WriteString(null, Text()));
            yield return Field<ByteString>("ByteString", kBytes, e => e.WriteByteString(null, Bytes()));
            yield return Field<XmlElement>("XmlElement", kText, e => e.WriteXmlElement(null, Xml()));
            yield return Field<NodeId>("NodeId", kText, e => e.WriteNodeId(null, new NodeId(Text(), 1)));
            yield return Field<NodeId>(
                "OpaqueNodeId", (2 * kObject) + kBytes, e => e.WriteNodeId(null, new NodeId(Bytes(), 1)));
            yield return Field<NodeId>(
                "GuidNodeId", 2 * kObject, e => e.WriteNodeId(null, new NodeId(Guid.NewGuid(), 1)));
            yield return Field<ExpandedNodeId>(
                "ExpandedNodeId", 2 * kText, e => e.WriteExpandedNodeId(null, Expanded()));
            yield return Field<QualifiedName>(
                "QualifiedName", kText, e => e.WriteQualifiedName(null, new QualifiedName(Text(), 1)));
            yield return Field<LocalizedText>(
                "LocalizedText", LocalizedSize(), e => e.WriteLocalizedText(null, Localized()));
            yield return Field<DiagnosticInfo>(
                "DiagnosticInfo", kDiagnosticInfo + (2 * kText), e => e.WriteDiagnosticInfo(null, Diagnostics()));
            yield return Field<Variant>("Variant", kText, e => e.WriteVariant(null, new Variant(Text())));
            yield return Field<Variant>("VariantBytes", BytesInVariant(), e => e.WriteVariant(null, new Variant(Bytes())));
            yield return Field<Variant>("VariantValue", kText, e => e.WriteVariantValue(null, new Variant(Text())));
            yield return Field<DataValue>(
                "DataValue", kText, e => e.WriteDataValue(null, new DataValue(new Variant(Text()))));
            yield return Field<ExtensionObject>(
                "ExtensionObject", kObject + kInt, e => e.WriteExtensionObject(null, new ExtensionObject(new Sample())));
            yield return Field<ExtensionObject>(
                "BinaryBody", (2 * kObject) + kBytes,
                e => e.WriteExtensionObject(null, new ExtensionObject(new ExpandedNodeId(9999u), Bytes())));
            yield return Field<ExtensionObject>(
                "XmlBody", (2 * kObject) + kText,
                e => e.WriteExtensionObject(null, new ExtensionObject(new ExpandedNodeId(9999u), Xml())));
            yield return Field<ExtensionObject>(
                "JsonBody", kText,
                e => e.WriteExtensionObject(null, new ExtensionObject(new ExpandedNodeId(9999u), Json())));

            yield return Array<bool>("BooleanArray", 0, () => true, (e, v) => e.WriteBooleanArray(null, v));
            yield return Array<sbyte>("SByteArray", 0, () => 1, (e, v) => e.WriteSByteArray(null, v));
            yield return Array<byte>("ByteArray", 0, () => 1, (e, v) => e.WriteByteArray(null, v));
            yield return Array<short>("Int16Array", 0, () => 1, (e, v) => e.WriteInt16Array(null, v));
            yield return Array<ushort>("UInt16Array", 0, () => 1, (e, v) => e.WriteUInt16Array(null, v));
            yield return Array<int>("Int32Array", 0, () => 1, (e, v) => e.WriteInt32Array(null, v));
            yield return Array<uint>("UInt32Array", 0, () => 1, (e, v) => e.WriteUInt32Array(null, v));
            yield return Array<long>("Int64Array", 0, () => 1, (e, v) => e.WriteInt64Array(null, v));
            yield return Array<ulong>("UInt64Array", 0, () => 1, (e, v) => e.WriteUInt64Array(null, v));
            yield return Array<float>("FloatArray", 0, () => 1, (e, v) => e.WriteFloatArray(null, v));
            yield return Array<double>("DoubleArray", 0, () => 1, (e, v) => e.WriteDoubleArray(null, v));
            yield return Array(
                "DateTimeArray", 0, () => DateTimeUtc.Now, (e, v) => e.WriteDateTimeArray(null, v));
            yield return Array("GuidArray", 0, Uuid.NewUuid, (e, v) => e.WriteGuidArray(null, v));
            yield return Array(
                "EnumArray", 0, () => NodeClass.Method, (e, v) => e.WriteEnumeratedArray(null, v));
            yield return Array("StatusCodeArray", kText, Symbol, (e, v) => e.WriteStatusCodeArray(null, v));
            yield return Array("EnumeratedArray", kText, EnumSymbol, (e, v) => e.WriteEnumeratedArray(null, v));
            yield return Array("StringArray", kText, Text, (e, v) => e.WriteStringArray(null, v));
            yield return Array("ByteStringArray", kBytes, Bytes, (e, v) => e.WriteByteStringArray(null, v));
            yield return Array("XmlElementArray", kText, Xml, (e, v) => e.WriteXmlElementArray(null, v));
            yield return Array("NodeIdArray", kText, () => new NodeId(Text(), 1), (e, v) => e.WriteNodeIdArray(null, v));
            yield return Array(
                "ExpandedNodeIdArray", 2 * kText, Expanded, (e, v) => e.WriteExpandedNodeIdArray(null, v));
            yield return Array(
                "QualifiedNameArray", kText, () => new QualifiedName(Text(), 1),
                (e, v) => e.WriteQualifiedNameArray(null, v));
            yield return Array(
                "LocalizedTextArray", LocalizedSize(), Localized, (e, v) => e.WriteLocalizedTextArray(null, v));
            yield return Array(
                "ExtensionObjectArray", kObject + kInt, () => new ExtensionObject(new Sample()),
                (e, v) => e.WriteExtensionObjectArray(null, v));
            yield return Array(
                "DiagnosticInfoArray", kDiagnosticInfo + (2 * kText), Diagnostics,
                (e, v) => e.WriteDiagnosticInfoArray(null, v));
            yield return Array(
                "VariantArray", kText, () => new Variant(Text()), (e, v) => e.WriteVariantArray(null, v));
            yield return Array(
                "DataValueArray", kText, () => new DataValue(new Variant(Text())),
                (e, v) => e.WriteDataValueArray(null, v));
            yield return Array(
                "EncodeableArray", kObject + kInt, () => new Sample(), (e, v) => e.WriteEncodeableArray(null, v));
            yield return Array(
                "EncodeableArrayWithType", kObject + kInt, () => new Sample(),
                (e, v) => e.WriteEncodeableArray(null, v, ExpandedNodeId.Null));
            yield return Array(
                "EncodeablesAsExtensionObjects", kObject + kInt, () => new Sample(),
                (e, v) => e.WriteEncodeableArrayAsExtensionObjects(null, v));
            yield return Array(
                "EncodeableMatrix", kObject + kInt, () => new Sample(),
                (e, v) => e.WriteEncodeableMatrix(null, v.ToMatrix(2, kCount / 2)));
            yield return Array(
                "EncodeableMatrixWithType", kObject + kInt, () => new Sample(),
                (e, v) => e.WriteEncodeableMatrix(null, v.ToMatrix(2, kCount / 2), ExpandedNodeId.Null));

            yield return Case("Encodeable", kObject + kInt, e => e.WriteEncodeable(null, new Sample()));
            yield return Case(
                "EncodeableWithType", kObject + kInt,
                e => e.WriteEncodeable(null, new Sample(), ExpandedNodeId.Null));
            yield return Case(
                "EncodeableAsExtensionObject", kObject + kInt,
                e => e.WriteEncodeableAsExtensionObject(null, new Sample()));
            yield return Case("NullEncodeable", 0, e => e.WriteEncodeable<Sample>(null, null!));
            yield return Case("Message", kObject + kInt, e => e.EncodeMessage(new Sample()));
            yield return Case(
                "MessageWithType", kObject + kInt, e => e.EncodeMessage(new Sample(), ExpandedNodeId.Null));
#if NET5_0_OR_GREATER
            yield return Field<ByteString>(
                "ByteSpan", kBytes, e => e.WriteByteString(null, new ReadOnlySpan<byte>(new byte[kLength])));
#endif

            static TestCaseData Field<T>(string name, int referenced, Action<IEncoder> write)
            {
                return Case(name, Unsafe.SizeOf<T>() + referenced, write);
            }

            static TestCaseData Array<T>(
                string name, int referenced, Func<T> create, Action<IEncoder, ArrayOf<T>> write)
            {
                return Case(name, ArraySize<T>(referenced), encoder => write(encoder, Elements(create)));
            }

            static TestCaseData Case(string name, int expected, Action<IEncoder> write)
            {
                return new TestCaseData(expected, write).SetArgDisplayNames(name);
            }
        }

        /// <summary>
        /// A field adds its inline size and what it refers to.
        /// </summary>
        [TestCaseSource(nameof(Fields))]
        public void FieldOfAStructureCounts(int expected, Action<IEncoder> write)
        {
            long size = Estimate(new Sample(write)) - Estimate(new Sample(_ => { }));

            Assert.That(size, Is.EqualTo(expected));
        }

        private static IEnumerable<TestCaseData> Variants()
        {
            yield return Array("Boolean", 0, () => true, v => new Variant(v), v => new Variant(v));
            yield return Array("SByte", 0, () => (sbyte)1, v => new Variant(v), v => new Variant(v));
            yield return Array("Byte", 0, () => (byte)1, v => new Variant(v), v => new Variant(v));
            yield return Array("Int16", 0, () => (short)1, v => new Variant(v), v => new Variant(v));
            yield return Array("UInt16", 0, () => (ushort)1, v => new Variant(v), v => new Variant(v));
            yield return Array("Int32", 0, () => 1, v => new Variant(v), v => new Variant(v));
            yield return Array("UInt32", 0, () => 1u, v => new Variant(v), v => new Variant(v));
            yield return Array("Int64", 0, () => 1L, v => new Variant(v), v => new Variant(v));
            yield return Array("UInt64", 0, () => 1ul, v => new Variant(v), v => new Variant(v));
            yield return Array("Float", 0, () => 1f, v => new Variant(v), v => new Variant(v));
            yield return Array("Double", 0, () => 1d, v => new Variant(v), v => new Variant(v));
            yield return Array("DateTime", 0, () => DateTimeUtc.Now, v => new Variant(v), v => new Variant(v));
            yield return Array("Guid", 0, Uuid.NewUuid, v => new Variant(v), v => new Variant(v));
            yield return Array("StatusCode", kText, Symbol, v => new Variant(v), v => new Variant(v));
            yield return Array("Enumeration", kText, EnumSymbol, v => new Variant(v), v => new Variant(v));
            yield return Array("String", kText, Text, v => new Variant(v), v => new Variant(v));
            yield return Array("ByteString", kBytes, Bytes, v => new Variant(v), v => new Variant(v));
            yield return Array("XmlElement", kText, Xml, v => new Variant(v), v => new Variant(v));
            yield return Array("NodeId", kText, () => new NodeId(Text(), 1), v => new Variant(v), v => new Variant(v));
            yield return Array("ExpandedNodeId", 2 * kText, Expanded, v => new Variant(v), v => new Variant(v));
            yield return Array(
                "QualifiedName", kText, () => new QualifiedName(Text(), 1), v => new Variant(v), v => new Variant(v));
            yield return Array("LocalizedText", LocalizedSize(), Localized, v => new Variant(v), v => new Variant(v));
            yield return Array(
                "ExtensionObject", kObject + kInt, () => new ExtensionObject(new Sample()),
                v => new Variant(v), v => new Variant(v));
            yield return Array(
                "DataValue", kText, () => new DataValue(new Variant(Text())), v => new Variant(v), v => new Variant(v));
            yield return Array("Variant", kText, () => new Variant(Text()), v => new Variant(v), v => new Variant(v));

            static TestCaseData Array<T>(
                string name,
                int referenced,
                Func<T> create,
                Func<ArrayOf<T>, Variant> array,
                Func<MatrixOf<T>, Variant> matrix)
            {
                ArrayOf<T> values = Elements(create);
                return new TestCaseData(
                    kObject + Unsafe.SizeOf<ArrayOf<T>>() + ArraySize<T>(referenced),
                    array(values),
                    matrix(values.ToMatrix(2, kCount / 2))).SetArgDisplayNames(name);
            }
        }

        /// <summary>
        /// An array and a matrix count with their elements and what these refer to, and are
        /// found again by the array they are a view of.
        /// </summary>
        [TestCaseSource(nameof(Variants))]
        public void ArrayInAVariantCounts(int expected, Variant array, Variant matrix)
        {
            Assert.That(RetainedSizeEncoder.Estimate(array), Is.EqualTo(expected));
            Assert.That(RetainedSizeEncoder.Estimate(matrix), Is.EqualTo(expected));

            object? buffer = RetainedSizeEncoder.BufferOf(array);
            Assert.That(buffer, Is.InstanceOf<Array>());
            Assert.That((Array)buffer!, Has.Length.EqualTo(kCount));
        }

        private static IEnumerable<TestCaseData> Scalars()
        {
            yield return Case<ExpandedNodeId>("ExpandedNodeId", 2 * kText, new Variant(Expanded()));
            yield return Case<DataValue>("DataValue", kText, new Variant(new DataValue(new Variant(Text()))));
            yield return Case<ExtensionObject>(
                "ExtensionObject", kObject + kInt, new Variant(new ExtensionObject(new Sample())));

            static TestCaseData Case<T>(string name, int referenced, Variant value)
            {
                return new TestCaseData(kObject + Unsafe.SizeOf<T>() + referenced, value).SetArgDisplayNames(name);
            }
        }

        /// <summary>
        /// A scalar that does not fit in the variant counts with its box.
        /// </summary>
        [TestCaseSource(nameof(Scalars))]
        public void BoxedScalarCounts(int expected, Variant value)
        {
            Assert.That(RetainedSizeEncoder.Estimate(value), Is.EqualTo(expected));
            Assert.That(RetainedSizeEncoder.BufferOf(value), Is.Null, "It is not a view of an array.");
        }

        /// <summary>
        /// A structure that fails to encode holds more than the fields it wrote before.
        /// </summary>
        [Test]
        public void StructureThatFailsToEncodeHasTheLargestSize()
        {
            var failing = new Sample(encoder =>
            {
                encoder.WriteString(null, Text());
                throw new InvalidOperationException();
            });

            Assert.That(Estimate(failing), Is.EqualTo(RetainedSizeEncoder.kUnknownSize));
            Assert.That(Estimate(new Sample()), Is.LessThan(1000), "The next estimate starts again.");
        }

        /// <summary>
        /// What only matters for an encoded message does not add to the size.
        /// </summary>
        [Test]
        public void EncodingDetailsHoldNothing()
        {
            var visited = new Sample(encoder =>
            {
                encoder.SetMappingTables(new NamespaceTable(), new StringTable());
                encoder.PushNamespace("urn:sample");
                encoder.PopNamespace();
                Assert.That(encoder.EncodingType, Is.EqualTo(EncodingType.Binary));
                Assert.That(encoder.CanOmitFields, Is.False);
                Assert.That(encoder.Close(), Is.Zero);
                Assert.That(encoder.CloseAndReturnText(), Is.Null);
                encoder.WriteBoolean(null, true);
            });

            Assert.That(Estimate(visited) - Estimate(new Sample(_ => { })), Is.EqualTo(1));
        }

        private static long Estimate(Sample value)
        {
            return RetainedSizeEncoder.Estimate(new Variant(new ExtensionObject(value)));
        }

        private static int ArraySize<T>(int referenced)
        {
            return kObject + (kCount * (Unsafe.SizeOf<T>() + referenced));
        }

        private static ArrayOf<T> Elements<T>(Func<T> create)
        {
            return Enumerable.Range(0, kCount).Select(_ => create()).ToArray().ToArrayOf();
        }

        private static string Text()
        {
            return new string('a', kLength);
        }

        private static ByteString Bytes()
        {
            return ByteString.From(new byte[kLength]);
        }

        /// <summary>
        /// Without a direct reference to the array the variant boxes the byte string.
        /// </summary>
        private static int BytesInVariant()
        {
            return new Variant(Bytes()).StoredReference is byte[]
                ? kBytes
                : kBytes + kObject + Unsafe.SizeOf<ByteString>();
        }

        private static XmlElement Xml()
        {
            return new XmlElement("<a>" + new string('a', kLength - 7) + "</a>");
        }

        private static string Json()
        {
            return "{\"a\":\"" + new string('a', kLength - 8) + "\"}";
        }

        private static StatusCode Symbol()
        {
            return new StatusCode(1, Text());
        }

        private static EnumValue EnumSymbol()
        {
            return new EnumValue(1, Text());
        }

        private static ExpandedNodeId Expanded()
        {
            return new ExpandedNodeId(new NodeId(Text(), 0), Text());
        }

        private static LocalizedText Localized()
        {
            return new LocalizedText(Text(), Text());
        }

        private static int LocalizedSize()
        {
            return (int)Localized().EstimateRetainedSize();
        }

        private static DiagnosticInfo Diagnostics()
        {
            return new DiagnosticInfo { AdditionalInfo = Text(), InnerStatusCode = Symbol() };
        }

        private const int kCount = 10;
        private const int kLength = 1000;
        private const int kInt = sizeof(int);
        private const int kObject = RetainedSizeEncoder.kObjectSize;
        private const int kText = kObject + (kLength * sizeof(char));
        private const int kBytes = kObject + kLength;
        private const int kDiagnosticInfo = 64;

        /// <summary>
        /// A structure that writes the fields a test asks for, one number by default.
        /// </summary>
        private sealed class Sample : IEncodeable
        {
            public Sample()
                : this(encoder => encoder.WriteInt32(null, 1))
            {
            }

            public Sample(Action<IEncoder> write)
            {
                m_write = write;
            }

            public ExpandedNodeId TypeId => new(200000u);

            public ExpandedNodeId BinaryEncodingId => new(200001u);

            public ExpandedNodeId XmlEncodingId => new(200002u);

            public void Encode(IEncoder encoder)
            {
                m_write(encoder);
            }

            public void Decode(IDecoder decoder)
            {
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return ReferenceEquals(this, encodeable);
            }

            public object Clone()
            {
                return new Sample(m_write);
            }

            private readonly Action<IEncoder> m_write;
        }
    }
}
