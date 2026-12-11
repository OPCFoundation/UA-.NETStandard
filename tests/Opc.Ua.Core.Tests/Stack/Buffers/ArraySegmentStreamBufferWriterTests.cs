// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.IO;
using System.Text;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Buffers.Tests
{
    /// <summary>
    /// Tests for <see cref="ArraySegmentStream"/> as the buffer writer that the
    /// binary encoder writes the bodies of symmetric messages to, and for the
    /// decoding of messages that span several buffers.
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public class ArraySegmentStreamBufferWriterTests
    {
        /// <summary>
        /// A message encoded into the buffers of the stream through the buffer
        /// writer has the bytes of the same message encoded to a stream, for any
        /// buffer size: values and ExtensionObject lengths straddle the buffers.
        /// </summary>
        [Test]
        public void EncodedMessageMatchesStreamEncoding(
            [Values(16, 61, 1000, 8192)] int bufferSize)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            IServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            ReadResponse response = CreateResponse();

            byte[] expected = EncodeToStream(response, context);
            byte[] owned = EncodeToOwnedBuffer(response, context);
            Assert.That(owned, Is.EqualTo(expected));

            var bufferManager = new BufferManager(nameof(EncodedMessageMatchesStreamEncoding), bufferSize, telemetry);
            using var stream = new ArraySegmentStream(bufferManager, bufferSize, 0, bufferSize);
            using (var encoder = new BinaryEncoder(stream.BufferWriter, context))
            {
                encoder.EncodeMessage(response, response.TypeId);
                Assert.That(encoder.Position, Is.EqualTo(expected.Length));
            }

            BufferCollection chunks = stream.GetBuffers(nameof(EncodedMessageMatchesStreamEncoding));
            try
            {
                Assert.That(Gather(chunks), Is.EqualTo(expected));
                if (bufferSize < expected.Length)
                {
                    Assert.That(chunks, Has.Count.GreaterThan(1));
                }

                // the chunks decode to the same message, gathered or as a sequence.
                ReadResponse fromSequence = BinaryDecoder.DecodeMessage<ReadResponse>(ToSequence(chunks), context);
                Assert.That(EncodeToStream(fromSequence, context), Is.EqualTo(expected));
            }
            finally
            {
                chunks.Release(bufferManager, nameof(EncodedMessageMatchesStreamEncoding));
            }
        }

        /// <summary>
        /// A message in a sequence of one array decodes from that array.
        /// </summary>
        [Test]
        public void MessageInOneArrayDecodesFromTheSequence()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            IServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            byte[] encoded = EncodeToStream(CreateResponse(), context);
            byte[] padded = new byte[encoded.Length + 6];
            Array.Copy(encoded, 0, padded, 3, encoded.Length);

            ReadResponse decoded = BinaryDecoder.DecodeMessage<ReadResponse>(
                new ReadOnlySequence<byte>(padded, 3, encoded.Length),
                context);

            Assert.That(EncodeToStream(decoded, context), Is.EqualTo(encoded));
        }

        /// <summary>
        /// A message cut short in its last chunk fails to decode with a decoding
        /// error, gathered or as a sequence.
        /// </summary>
        [Test]
        public void TruncatedMessageInSeveralChunksFailsWithDecodingError()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            IServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            byte[] encoded = EncodeToStream(CreateResponse(), context);

            // three chunks without the last 10 bytes of the message.
            int third = encoded.Length / 3;
            var chunks = new BufferCollection
            {
                new ArraySegment<byte>(encoded, 0, third),
                new ArraySegment<byte>(encoded, third, third),
                new ArraySegment<byte>(encoded, 2 * third, encoded.Length - (2 * third) - 10)
            };

            ServiceResultException? ex = Assert.Throws<ServiceResultException>(
                () => BinaryDecoder.DecodeMessage<ReadResponse>(ToSequence(chunks), context));
            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        /// <summary>
        /// A span larger than the rest of the buffer is a scratch buffer that
        /// the advance writes across the buffers; a span of the rest of the
        /// buffer is the buffer itself.
        /// </summary>
        [Test]
        public void GetSpanLargerThanTheRestOfTheBufferWritesAcrossBuffers()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var bufferManager = new BufferManager(nameof(GetSpanLargerThanTheRestOfTheBufferWritesAcrossBuffers), 8, telemetry);
            using var stream = new ArraySegmentStream(bufferManager, 8, 0, 8);
            IBufferWriter<byte> writer = stream.BufferWriter;

            Span<byte> span = writer.GetSpan(5);
            Assert.That(span.Length, Is.EqualTo(8));
            Fill(span[..5], 1);
            writer.Advance(5);

            // 3 bytes are left: 6 go to the scratch buffer, only 4 are written.
            span = writer.GetSpan(6);
            Assert.That(span.Length, Is.GreaterThanOrEqualTo(6));
            Fill(span[..4], 6);
            writer.Advance(4);

            // the rest of the second buffer, then a new buffer.
            span = writer.GetSpan();
            Assert.That(span.Length, Is.EqualTo(7));
            Fill(span, 10);
            writer.Advance(7);
            span = writer.GetMemory().Span;
            Assert.That(span.Length, Is.EqualTo(8));
            span[0] = 17;
            writer.Advance(1);

            Assert.That(stream.Length, Is.EqualTo(17));
            byte[] written = stream.ToArray();
            for (int ii = 0; ii < written.Length; ii++)
            {
                Assert.That(written[ii], Is.EqualTo(ii + 1));
            }
            stream.ReleaseBuffers();
        }

        /// <summary>
        /// Advancing past the span is rejected.
        /// </summary>
        [Test]
        public void AdvancePastTheSpanThrows()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var bufferManager = new BufferManager(nameof(AdvancePastTheSpanThrows), 8, telemetry);
            using var stream = new ArraySegmentStream(bufferManager, 8, 0, 8);
            IBufferWriter<byte> writer = stream.BufferWriter;

            _ = writer.GetSpan(4);
            Assert.That(() => writer.Advance(9), Throws.InvalidOperationException);
            Assert.That(() => writer.Advance(-1), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => writer.GetSpan(-1), Throws.TypeOf<ArgumentOutOfRangeException>());

            writer.Advance(8);
            // the scratch span: an advance past the span, not only past the
            // array behind it, is rejected.
            int exposed = writer.GetSpan(16).Length;
            Assert.That(exposed, Is.GreaterThanOrEqualTo(16));
            Assert.That(() => writer.Advance(exposed + 1), Throws.InvalidOperationException);
            stream.ReleaseBuffers();
        }

        private static void Fill(Span<byte> span, int first)
        {
            for (int ii = 0; ii < span.Length; ii++)
            {
                span[ii] = (byte)(first + ii);
            }
        }

        private static ReadResponse CreateResponse()
        {
            var random = new Random(4873);
            var results = new DataValue[40];
            for (int ii = 0; ii < results.Length; ii++)
            {
                Variant value = (ii % 8) switch
                {
                    0 => Variant.From(CreateString(random.Next(0, 40))),
                    1 => Variant.From(CreateString(random.Next(300, 1500))),
                    2 => Variant.From(CreateString(5000)),
                    3 => Variant.From(new ByteString(CreateBytes(random, random.Next(1, 3000)))),
                    4 => new Variant(new ExtensionObject(new Argument(
                        CreateString(random.Next(1, 100)),
                        new NodeId((uint)ii),
                        ValueRanks.OneDimension,
                        CreateString(random.Next(1, 200))))),
                    5 => Variant.From(new ArrayOf<double>(CreateDoubles(random, random.Next(1, 500)))),
                    6 => Variant.From(random.Next()),
                    _ => Variant.From(Uuid.NewUuid())
                };
                results[ii] = new DataValue(value, StatusCodes.Good, DateTime.UtcNow);
            }

            return new ReadResponse
            {
                ResponseHeader = new ResponseHeader { RequestHandle = 4873 },
                Results = results
            };
        }

        private static string CreateString(int length)
        {
            // multi byte characters too, so the encoded length differs from the length.
            const string kCharacters = "abcdefghijklmnopqrstuvwxyz0123456789ü€";
            var builder = new StringBuilder(length);
            for (int ii = 0; ii < length; ii++)
            {
                builder.Append(kCharacters[ii % kCharacters.Length]);
            }
            return builder.ToString();
        }

        private static byte[] CreateBytes(Random random, int length)
        {
            byte[] bytes = new byte[length];
            random.NextBytes(bytes);
            return bytes;
        }

        private static double[] CreateDoubles(Random random, int length)
        {
            double[] values = new double[length];
            for (int ii = 0; ii < length; ii++)
            {
                values[ii] = random.NextDouble();
            }
            return values;
        }

        private static byte[] EncodeToStream(ReadResponse response, IServiceMessageContext context)
        {
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, context, true))
            {
                encoder.EncodeMessage(response, response.TypeId);
            }
            return stream.ToArray();
        }

        private static byte[] EncodeToOwnedBuffer(ReadResponse response, IServiceMessageContext context)
        {
            using var encoder = new BinaryEncoder(context);
            encoder.EncodeMessage(response, response.TypeId);
            return encoder.CloseAndReturnBuffer()!;
        }

        private static byte[] Gather(BufferCollection chunks)
        {
            using var stream = new MemoryStream();
            foreach (ArraySegment<byte> chunk in chunks)
            {
                stream.Write(chunk.Array!, chunk.Offset, chunk.Count);
            }
            return stream.ToArray();
        }

        private static ReadOnlySequence<byte> ToSequence(BufferCollection chunks)
        {
            var first = new BufferSegment(chunks[0].Array!, chunks[0].Offset, chunks[0].Count);
            BufferSegment last = first;
            for (int ii = 1; ii < chunks.Count; ii++)
            {
                last = last.Append(chunks[ii].Array!, chunks[ii].Offset, chunks[ii].Count);
            }
            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }
    }
}
