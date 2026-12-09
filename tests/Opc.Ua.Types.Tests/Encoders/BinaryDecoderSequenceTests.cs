// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.Encoders
{
    /// <summary>
    /// Decoding a message from a sequence of buffers, which reads values that
    /// span two buffers across the boundary.
    /// </summary>
    [TestFixture]
    [Category("BinaryDecoder")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class BinaryDecoderSequenceTests
    {
        private static readonly string[] s_strings = ["one", "two", "three"];
        private static readonly ByteString[] s_byteStrings = [ByteString.From(1, 2, 3), default, ByteString.From(4)];

        [Test]
        public void EverySplitPointDecodesLikeOneBuffer([Values] bool borrow, [Values] bool rent)
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = Encode(context);

            for (int split = 0; split <= message.Length; split++)
            {
                ReadOnlySequence<byte> buffers = CreateSequence(
                    message.AsMemory(0, split),
                    message.AsMemory(split));

                Assert.That(Reencode(buffers, context, borrow, rent), Is.EqualTo(message), $"split at {split}");
            }
        }

        [Test]
        public void SmallBuffersDecodeLikeOneBuffer(
            [Values(1, 2, 3, 7, 16, 61)] int bufferSize,
            [Values] bool borrow,
            [Values] bool rent)
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = Encode(context);

            Assert.That(Reencode(Split(message, bufferSize, withEmpty: true), context, borrow, rent), Is.EqualTo(message));
        }

        [Test]
        public void ChunksDecodeLikeOneBuffer(
            [Values(1, 5, 64)] int chunkSize,
            [Values] bool borrow,
            [Values] bool rent)
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = Encode(context);
            var chunks = new List<ArraySegment<byte>>();
            for (int offset = 0; offset < message.Length; offset += chunkSize)
            {
                // copies, so that the decoder cannot read past a chunk into the next one.
                byte[] chunk = new byte[chunkSize + 2];
                int count = Math.Min(chunkSize, message.Length - offset);
                Array.Copy(message, offset, chunk, 1, count);
                chunks.Add(new ArraySegment<byte>(chunk, 1, count));
            }

            using var lease = new DecoderBufferLease(64);
            using var decoder = new BinaryDecoder(chunks, context)
            {
                BorrowInputBuffers = borrow,
                BufferLease = rent ? lease : null
            };
            using var encoder = new BinaryEncoder(context);
            Copy(decoder, encoder);

            Assert.That(encoder.CloseAndReturnBuffer(), Is.EqualTo(message));
            Assert.That(decoder.Position, Is.EqualTo(message.Length));
        }

        [Test]
        public void PositionCountsFromTheStartOfTheMessage([Values(1, 3, 16)] int bufferSize)
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = Encode(context);

            using var expected = new BinaryDecoder(message, context);
            using var actual = new BinaryDecoder(Split(message, bufferSize, withEmpty: false), context);
            using var sink = new BinaryEncoder(context);

            // read the values two decoders at a time, comparing positions.
            sink.WriteBoolean(null, actual.ReadBoolean(null));
            expected.ReadBoolean(null);
            Assert.That(actual.Position, Is.EqualTo(expected.Position));
            sink.WriteString(null, actual.ReadString(null));
            expected.ReadString(null);
            Assert.That(actual.Position, Is.EqualTo(expected.Position));
            sink.WriteInt64(null, actual.ReadInt64(null));
            expected.ReadInt64(null);
            Assert.That(actual.Position, Is.EqualTo(expected.Position));
        }

        [Test]
        public void BaseStreamContinuesAtThePosition([Values(1, 3, 16)] int bufferSize)
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = Encode(context);

            using var decoder = new BinaryDecoder(Split(message, bufferSize, withEmpty: false), context);
            using var encoder = new BinaryEncoder(context);
            encoder.WriteBoolean(null, decoder.ReadBoolean(null));
            encoder.WriteSByte(null, decoder.ReadSByte(null));
            encoder.WriteByte(null, decoder.ReadByte(null));
            int position = decoder.Position;

            // exposing the stream gathers the buffers and continues there.
            Assert.That(decoder.BaseStream.Position, Is.EqualTo(position));
            Assert.That(decoder.BaseStream.Length, Is.EqualTo(message.Length));
            CopyAfterBytes(decoder, encoder);

            Assert.That(encoder.CloseAndReturnBuffer(), Is.EqualTo(message));
        }

        [Test]
        public void TruncatedSequenceFailsWithDecodingError(
            [Values(1, 3, 16)] int bufferSize,
            [Values(1, 5, 40)] int missing,
            [Values] bool rent)
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = Encode(context);
            byte[] truncated = message.AsSpan(0, message.Length - missing).ToArray();

            ServiceResultException? sre = Assert.Throws<ServiceResultException>(
                () => Reencode(Split(truncated, bufferSize, withEmpty: false), context, rent: rent));
            Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError).Or.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        [Test]
        public void LongByteStringLengthIsRejectedBeforeAllocation()
        {
            ServiceMessageContext context = CreateContext();
            // a ByteString that claims 1000 bytes in a message of a few bytes.
            byte[] message = [0xE8, 0x03, 0x00, 0x00, 1, 2, 3, 4, 5, 6];

            using var decoder = new BinaryDecoder(Split(message, 3, withEmpty: false), context);
            ServiceResultException? sre = Assert.Throws<ServiceResultException>(
                () => decoder.ReadByteString(null));
            Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        [Test]
        public void EmptySequenceDecodesNothing()
        {
            ServiceMessageContext context = CreateContext();
            using var decoder = new BinaryDecoder(ReadOnlySequence<byte>.Empty, context);

            Assert.That(decoder.Position, Is.Zero);
            Assert.Throws<ServiceResultException>(() => decoder.ReadInt32(null));
        }

        [Test]
        public void BorrowedValuesReferenceTheInput()
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var decoder = new BinaryDecoder(message, context) { BorrowInputBuffers = true };
            BorrowableValues values = ReadBorrowable(decoder);
            AssertBorrowable(values);

            // the views are ranges of the message.
            Assert.That(ArrayBehind(values.ByteString.Memory), Is.SameAs(message));
            Assert.That(ArrayBehind(values.Bytes.Memory), Is.SameAs(message));
            Assert.That(ArrayBehind(values.Body.Memory), Is.SameAs(message));

            // and change with it.
            Array.Clear(message, 0, message.Length);
            Assert.That(values.ByteString.Span.ToArray(), Is.All.Zero);
            Assert.That(values.Bytes.Span.ToArray(), Is.All.Zero);
            Assert.That(values.Body.Span.ToArray(), Is.All.Zero);
            Assert.That(values.Int32s.Span.ToArray(), Is.All.Zero);
            Assert.That(values.Doubles.Span.ToArray(), Is.All.Zero);
        }

        [Test]
        public void DecodedValuesAreCopiesByDefault()
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var decoder = new BinaryDecoder(message, context);
            BorrowableValues values = ReadBorrowable(decoder);
            Array.Clear(message, 0, message.Length);

            AssertBorrowable(values);
        }

        [Test]
        public void StreamDecoderCopiesWhenBorrowing()
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var stream = new System.IO.MemoryStream(message, 0, message.Length, false, true);
            using var decoder = new BinaryDecoder(stream, context) { BorrowInputBuffers = true };
            BorrowableValues values = ReadBorrowable(decoder);
            Array.Clear(message, 0, message.Length);

            AssertBorrowable(values);
        }

        [Test]
        public void BorrowedValueThatSpansBuffersIsCopied([Values(1, 3, 16)] int bufferSize)
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var decoder = new BinaryDecoder(
                Split(message, bufferSize, withEmpty: false),
                context) { BorrowInputBuffers = true };
            BorrowableValues values = ReadBorrowable(decoder);
            Array.Clear(message, 0, message.Length);

            // every value is longer than a buffer, so none could be borrowed.
            AssertBorrowable(values);
        }

        [Test]
        public void BorrowedArrayReadsLikeAnArray()
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var decoder = new BinaryDecoder(message, context) { BorrowInputBuffers = true };
            ArrayOf<double> doubles = ReadBorrowable(decoder).Doubles;

            Assert.That(doubles.Count, Is.EqualTo(s_doubles.Length));
            Assert.That(doubles[17], Is.EqualTo(s_doubles[17]));
            Assert.That(doubles.Memory.Slice(10, 5).ToArray(), Is.EqualTo(s_doubles.AsSpan(10, 5).ToArray()));
            Assert.That(doubles, Is.EqualTo((ArrayOf<double>)s_doubles));
            Assert.DoesNotThrow(() => doubles.Memory.Slice(3).Pin().Dispose());
            Assert.Throws<ArgumentOutOfRangeException>(
                () => GetManager(doubles.Memory).Pin(-1));
        }

        [Test]
        public void RentedValuesComeFromTheLease([Values] bool fromStream)
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var lease = new DecoderBufferLease(16);
            using var stream = new System.IO.MemoryStream(message, 0, message.Length, false, true);
            using BinaryDecoder decoder = fromStream
                ? new BinaryDecoder(stream, context) { BufferLease = lease }
                : new BinaryDecoder(message, context) { BufferLease = lease };
            BorrowableValues values = ReadBorrowable(decoder);

            // each value is a range of a rented buffer, not of the message.
            Assert.That(lease.Count, Is.EqualTo(5));
            Assert.That(ArrayBehind(values.ByteString.Memory), Is.Not.SameAs(message).And.Not.Null);
            Array.Clear(message, 0, message.Length);
            AssertBorrowable(values);

            lease.ReturnAll();
            Assert.That(lease.Count, Is.Zero);
        }

        [Test]
        public void ValuesBelowTheMinimumLengthAreNotRented()
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var lease = new DecoderBufferLease();
            using var decoder = new BinaryDecoder(message, context) { BufferLease = lease };
            AssertBorrowable(ReadBorrowable(decoder));

            Assert.That(lease.MinimumLength, Is.EqualTo(DecoderBufferLease.DefaultMinimumLength));
            Assert.That(lease.Count, Is.Zero);
        }

        [Test]
        public void BorrowedValuesAreNotRented()
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var lease = new DecoderBufferLease(16);
            using var decoder = new BinaryDecoder(message, context)
            {
                BorrowInputBuffers = true,
                BufferLease = lease
            };
            AssertBorrowable(ReadBorrowable(decoder));

            Assert.That(lease.Count, Is.Zero);
        }

        [Test]
        public void StreamWithoutLengthIsNotRented()
        {
            ServiceMessageContext context = CreateContext();
            byte[] message = EncodeBorrowable(context);

            using var lease = new DecoderBufferLease(16);
            using var stream = new ForwardOnlyStream(message);
            using var decoder = new BinaryDecoder(stream, context) { BufferLease = lease };
            AssertBorrowable(ReadBorrowable(decoder));

            Assert.That(lease.Count, Is.Zero);
        }

        [Test]
        public void LongRentedLengthIsRejectedBeforeRenting([Values] bool array)
        {
            ServiceMessageContext context = CreateContext();
            // a value that claims 1000 elements in a message of a few bytes.
            byte[] message = [0xE8, 0x03, 0x00, 0x00, 1, 2, 3, 4, 5, 6];

            using var lease = new DecoderBufferLease(1);
            using var decoder = new BinaryDecoder(message, context) { BufferLease = lease };
            ServiceResultException? sre = Assert.Throws<ServiceResultException>(() =>
            {
                if (array)
                {
                    decoder.ReadInt32Array(null);
                }
                else
                {
                    decoder.ReadByteString(null);
                }
            });

            Assert.That(sre!.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(lease.Count, Is.Zero);
        }

        [Test]
        public void LeaseNeedsAPositiveMinimumLength()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = new DecoderBufferLease(0));
        }

        /// <summary>
        /// A stream that cannot seek and so has no length.
        /// </summary>
        private sealed class ForwardOnlyStream : System.IO.MemoryStream
        {
            public ForwardOnlyStream(byte[] buffer)
                : base(buffer, false)
            {
            }

            public override bool CanSeek => false;
        }

        private static System.Buffers.MemoryManager<double> GetManager(ReadOnlyMemory<double> memory)
        {
            Assert.That(
                System.Runtime.InteropServices.MemoryMarshal.TryGetMemoryManager(
                    memory,
                    out System.Buffers.MemoryManager<double>? manager),
                Is.True);
            return manager!;
        }

        private static readonly byte[] s_borrowedBytes = [.. Enumerable.Range(1, 40).Select(i => (byte)i)];
        private static readonly int[] s_int32s = [.. Enumerable.Range(1, 40).Select(i => i * 1001)];
        private static readonly double[] s_doubles = [.. Enumerable.Range(1, 40).Select(i => i / 7.0)];

        private sealed class BorrowableValues
        {
            public ByteString ByteString { get; set; }
            public ArrayOf<byte> Bytes { get; set; }
            public ByteString Body { get; set; }
            public ArrayOf<int> Int32s { get; set; }
            public ArrayOf<double> Doubles { get; set; }
        }

        private static byte[] EncodeBorrowable(IServiceMessageContext context)
        {
            using var encoder = new BinaryEncoder(context);
            // a byte first, so the wider values are not aligned in the message.
            encoder.WriteByte(null, 7);
            encoder.WriteByteString(null, ByteString.From(s_borrowedBytes));
            encoder.WriteByteArray(null, s_borrowedBytes);
            encoder.WriteExtensionObject(null, new ExtensionObject(new NodeId(1234u, 1), ByteString.From(s_borrowedBytes)));
            encoder.WriteInt32Array(null, s_int32s);
            encoder.WriteDoubleArray(null, s_doubles);
            return encoder.CloseAndReturnBuffer()!;
        }

        private static BorrowableValues ReadBorrowable(BinaryDecoder decoder)
        {
            Assert.That(decoder.ReadByte(null), Is.EqualTo(7));
            var values = new BorrowableValues
            {
                ByteString = decoder.ReadByteString(null),
                Bytes = decoder.ReadByteArray(null)
            };
            Assert.That(decoder.ReadExtensionObject(null).TryGetAsBinary(out ByteString body), Is.True);
            values.Body = body;
            values.Int32s = decoder.ReadInt32Array(null);
            values.Doubles = decoder.ReadDoubleArray(null);
            return values;
        }

        private static void AssertBorrowable(BorrowableValues values)
        {
            Assert.That(values.ByteString.ToArray(), Is.EqualTo(s_borrowedBytes));
            Assert.That(values.Bytes.ToArray(), Is.EqualTo(s_borrowedBytes));
            Assert.That(values.Body.ToArray(), Is.EqualTo(s_borrowedBytes));
            Assert.That(values.Int32s.ToArray(), Is.EqualTo(s_int32s));
            Assert.That(values.Doubles.ToArray(), Is.EqualTo(s_doubles));
        }

        private static byte[]? ArrayBehind<T>(ReadOnlyMemory<T> memory)
        {
            return System.Runtime.InteropServices.MemoryMarshal.TryGetArray(memory, out ArraySegment<T> segment)
                ? segment.Array as byte[]
                : null;
        }

        private static ServiceMessageContext CreateContext()
        {
            return ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create());
        }

        private static byte[] Encode(IServiceMessageContext context)
        {
            using var encoder = new BinaryEncoder(context);
            encoder.WriteBoolean(null, true);
            encoder.WriteSByte(null, -5);
            encoder.WriteByte(null, 200);
            encoder.WriteInt16(null, -1234);
            encoder.WriteUInt16(null, 54321);
            encoder.WriteInt32(null, -123456789);
            encoder.WriteUInt32(null, 3456789012);
            encoder.WriteInt64(null, -1234567890123456789);
            encoder.WriteUInt64(null, 12345678901234567890);
            encoder.WriteFloat(null, 3.25f);
            encoder.WriteDouble(null, Math.PI);
            encoder.WriteString(null, "short");
            encoder.WriteString(null, string.Concat(Enumerable.Repeat("üb€r-", 300)));
            encoder.WriteString(null, null);
            encoder.WriteString(null, string.Empty);
            encoder.WriteDateTime(null, new DateTimeUtc(new DateTime(2026, 12, 4, 10, 11, 12, DateTimeKind.Utc)));
            encoder.WriteGuid(null, new Uuid(new Guid("0f8fad5b-d9cb-469f-a165-70867728950e")));
            encoder.WriteByteString(null, ByteString.From(Enumerable.Range(0, 200).Select(i => (byte)i).ToArray()));
            encoder.WriteByteString(null, default(ByteString));
            encoder.WriteNodeId(null, new NodeId("a string identifier", 2));
            encoder.WriteNodeId(null, new NodeId(new Guid("1f8fad5b-d9cb-469f-a165-70867728950e"), 3));
            encoder.WriteExpandedNodeId(null, new ExpandedNodeId(42u, 1, "urn:some:namespace", 5));
            encoder.WriteStatusCode(null, StatusCodes.BadDecodingError);
            encoder.WriteQualifiedName(null, new QualifiedName("name", 4));
            encoder.WriteLocalizedText(null, new LocalizedText("en-US", "some text"));
            encoder.WriteVariant(null, Variant.From(17.5));
            encoder.WriteVariant(null, Variant.From(Enumerable.Range(0, 50).Select(i => i * 1.5).ToArray()));
            encoder.WriteVariant(null, Variant.From(s_strings));
            encoder.WriteDataValue(null, new DataValue(Variant.From(99u), StatusCodes.Good,
                new DateTimeUtc(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)),
                new DateTimeUtc(new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc))));
            encoder.WriteExtensionObject(null, new ExtensionObject(new NodeId(1234u, 1), ByteString.From(9, 8, 7, 6, 5)));
            encoder.WriteInt32Array(null, Enumerable.Range(-100, 300).ToArray());
            encoder.WriteDoubleArray(null, Enumerable.Range(0, 100).Select(i => i / 3.0).ToArray());
            encoder.WriteByteStringArray(null, s_byteStrings);
            return encoder.CloseAndReturnBuffer()!;
        }

        private static byte[] Reencode(
            ReadOnlySequence<byte> buffers,
            IServiceMessageContext context,
            bool borrow = false,
            bool rent = false)
        {
            using var lease = new DecoderBufferLease(64);
            using var decoder = new BinaryDecoder(buffers, context)
            {
                BorrowInputBuffers = borrow,
                BufferLease = rent ? lease : null
            };
            using var encoder = new BinaryEncoder(context);
            Copy(decoder, encoder);
            Assert.That(decoder.Position, Is.EqualTo((int)buffers.Length));
            return encoder.CloseAndReturnBuffer()!;
        }

        private static void Copy(BinaryDecoder decoder, BinaryEncoder encoder)
        {
            encoder.WriteBoolean(null, decoder.ReadBoolean(null));
            encoder.WriteSByte(null, decoder.ReadSByte(null));
            encoder.WriteByte(null, decoder.ReadByte(null));
            CopyAfterBytes(decoder, encoder);
        }

        private static void CopyAfterBytes(BinaryDecoder decoder, BinaryEncoder encoder)
        {
            encoder.WriteInt16(null, decoder.ReadInt16(null));
            encoder.WriteUInt16(null, decoder.ReadUInt16(null));
            encoder.WriteInt32(null, decoder.ReadInt32(null));
            encoder.WriteUInt32(null, decoder.ReadUInt32(null));
            encoder.WriteInt64(null, decoder.ReadInt64(null));
            encoder.WriteUInt64(null, decoder.ReadUInt64(null));
            encoder.WriteFloat(null, decoder.ReadFloat(null));
            encoder.WriteDouble(null, decoder.ReadDouble(null));
            encoder.WriteString(null, decoder.ReadString(null));
            encoder.WriteString(null, decoder.ReadString(null));
            encoder.WriteString(null, decoder.ReadString(null));
            encoder.WriteString(null, decoder.ReadString(null));
            encoder.WriteDateTime(null, decoder.ReadDateTime(null));
            encoder.WriteGuid(null, decoder.ReadGuid(null));
            encoder.WriteByteString(null, decoder.ReadByteString(null));
            encoder.WriteByteString(null, decoder.ReadByteString(null));
            encoder.WriteNodeId(null, decoder.ReadNodeId(null));
            encoder.WriteNodeId(null, decoder.ReadNodeId(null));
            encoder.WriteExpandedNodeId(null, decoder.ReadExpandedNodeId(null));
            encoder.WriteStatusCode(null, decoder.ReadStatusCode(null));
            encoder.WriteQualifiedName(null, decoder.ReadQualifiedName(null));
            encoder.WriteLocalizedText(null, decoder.ReadLocalizedText(null));
            encoder.WriteVariant(null, decoder.ReadVariant(null));
            encoder.WriteVariant(null, decoder.ReadVariant(null));
            encoder.WriteVariant(null, decoder.ReadVariant(null));
            encoder.WriteDataValue(null, decoder.ReadDataValue(null));
            encoder.WriteExtensionObject(null, decoder.ReadExtensionObject(null));
            encoder.WriteInt32Array(null, decoder.ReadInt32Array(null));
            encoder.WriteDoubleArray(null, decoder.ReadDoubleArray(null));
            encoder.WriteByteStringArray(null, decoder.ReadByteStringArray(null));
        }

        private static ReadOnlySequence<byte> Split(byte[] message, int bufferSize, bool withEmpty)
        {
            var buffers = new List<ReadOnlyMemory<byte>>();
            for (int offset = 0; offset < message.Length; offset += bufferSize)
            {
                buffers.Add(message.AsMemory(offset, Math.Min(bufferSize, message.Length - offset)));
                if (withEmpty && buffers.Count % 5 == 0)
                {
                    buffers.Add(ReadOnlyMemory<byte>.Empty);
                }
            }
            return CreateSequence([.. buffers]);
        }

        private static ReadOnlySequence<byte> CreateSequence(params ReadOnlyMemory<byte>[] buffers)
        {
            if (buffers.Length == 0)
            {
                return ReadOnlySequence<byte>.Empty;
            }
            var first = new Segment(buffers[0], 0);
            Segment last = first;
            for (int ii = 1; ii < buffers.Length; ii++)
            {
                last = last.Append(buffers[ii]);
            }
            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        private sealed class Segment : ReadOnlySequenceSegment<byte>
        {
            public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
            {
                Memory = memory;
                RunningIndex = runningIndex;
            }

            public Segment Append(ReadOnlyMemory<byte> memory)
            {
                var next = new Segment(memory, RunningIndex + Memory.Length);
                Next = next;
                return next;
            }
        }
    }
}
