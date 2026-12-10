// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using BenchmarkDotNet.Attributes;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Encoders.Tests
{
    /// <summary>
    /// The payload of a chunked message benchmark: the values of a Read response.
    /// </summary>
    public enum ChunkedPayloadKind
    {
        /// <summary>100 scalar Int32 values.</summary>
        Scalar100,
        /// <summary>One Int32 array of 1 000 elements.</summary>
        Int32Array1k,
        /// <summary>One Int32 array of 100 000 elements.</summary>
        Int32Array100k,
        /// <summary>One Double array of 100 000 elements.</summary>
        DoubleArray100k,
        /// <summary>100 Double arrays of 1 000 elements.</summary>
        DoubleArray100x1k,
        /// <summary>100 ByteStrings of 1 KB.</summary>
        ByteString1k,
        /// <summary>16 ByteStrings of 64 KB.</summary>
        ByteString64k,
        /// <summary>100 Strings of 100 characters.</summary>
        String100,
        /// <summary>10 Strings of 10 000 characters.</summary>
        String10k,
        /// <summary>100 ExtensionObjects.</summary>
        ExtensionObject100
    }

    /// <summary>
    /// Encodes a Read response into the send buffers of a channel and decodes it
    /// from the chunks it was received in, as the symmetric message path does
    /// (issue #4873): through a BinaryWriter over the stream of the buffers or
    /// through the stream as buffer writer, and through a stream over the chunks
    /// or from one buffer the chunks are gathered into.
    /// </summary>
    [TestFixture]
    [Category("BinaryEncoder")]
    [NonParallelizable]
    [MemoryDiagnoser]
    public class BinaryCodecChunkedMessageBenchmarks : BinaryCodecBenchmarkBase
    {
        [ParamsAllValues]
        public ChunkedPayloadKind Payload { get; set; }

        /// <summary>
        /// The size of a send buffer, the default of the TCP transport.
        /// </summary>
        public const int kBufferSize = 65535;

        [GlobalSetup]
        public void GlobalSetup()
        {
            // Live large objects, like the heap of a running server. On an otherwise
            // empty heap the GC sizes its large object budget so small that every few
            // decodes of a 100k array cost a gen2 collection, unless a pooled buffer
            // happens to survive: that, not the decode, made the paths differ.
            s_ballast ??= CreateBallast(64);
            m_context = CreateContext();
            m_bufferManager = new BufferManager(
                nameof(BinaryCodecChunkedMessageBenchmarks),
                kBufferSize,
                NUnitTelemetryContext.Create());
            m_response = CreateResponse(Payload);
            m_sendStream = new ArraySegmentStream(m_bufferManager, kBufferSize, 0, kBufferSize);
            m_sendWriter = new BinaryWriter(m_sendStream, Encoding.UTF8, true);

            m_chunks = EncodeBufferWriter();
            m_encodedLength = 0;
            foreach (ArraySegment<byte> chunk in m_chunks)
            {
                m_encodedLength += chunk.Count;
            }
        }

        [GlobalCleanup]
        [TearDown]
        public void GlobalCleanup()
        {
            m_chunks?.Release(m_bufferManager, nameof(GlobalCleanup));
            m_chunks = null!;
            m_sendWriter?.Dispose();
            m_sendStream?.Dispose();
        }

        /// <summary>
        /// The encoding before #4873: a BinaryWriter over the stream of the buffers.
        /// </summary>
        [Benchmark(Baseline = true)]
        public int EncodeBinaryWriter()
        {
            using (var encoder = new BinaryEncoder(m_sendWriter, m_context))
            {
                encoder.EncodeMessage(m_response, m_response.TypeId);
            }
            return Release(m_sendStream.GetBuffers(nameof(EncodeBinaryWriter)));
        }

        /// <summary>
        /// The encoding into the buffers through the stream as buffer writer.
        /// </summary>
        [Benchmark]
        public int EncodeIntoBuffers()
        {
            return Release(EncodeBufferWriter());
        }

        /// <summary>
        /// The decoding before #4873 of a message in several chunks: through a
        /// stream over the chunks.
        /// </summary>
        [Benchmark]
        public int DecodeStream()
        {
            using var stream = new ArraySegmentStream(m_chunks);
            ReadResponse response = BinaryDecoder.DecodeMessage<ReadResponse>(stream, m_context);
            return m_sink = response.Results.Count;
        }

        /// <summary>
        /// Gathering the chunks into one pooled buffer and decoding from it.
        /// </summary>
        [Benchmark]
        public int DecodeGathered()
        {
            int length = 0;
            foreach (ArraySegment<byte> chunk in m_chunks)
            {
                length += chunk.Count;
            }
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
            try
            {
                int offset = 0;
                foreach (ArraySegment<byte> chunk in m_chunks)
                {
                    Buffer.BlockCopy(chunk.Array!, chunk.Offset, buffer, offset, chunk.Count);
                    offset += chunk.Count;
                }
                using var decoder = new BinaryDecoder(buffer, 0, length, m_context);
                ReadResponse response = decoder.DecodeMessage<ReadResponse>();
                return m_sink = response.Results.Count;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// The decoding from the chunks as the channels do it: with the decoder
        /// of the thread, across the chunk boundaries, without gathering them.
        /// </summary>
        [Benchmark]
        public int DecodeChunks()
        {
            ReadResponse response = BinaryDecoder.DecodeMessageWithThreadDecoder<ReadResponse>(m_chunks, m_context);
            return m_sink = response.Results.Count;
        }

        /// <summary>
        /// The decoding from the chunks with ByteStrings and numeric arrays
        /// that lie in one chunk read as views into it instead of copies.
        /// </summary>
        [Benchmark]
        public int DecodeChunksBorrowed()
        {
            using var decoder = new BinaryDecoder(m_chunks, m_context) { BorrowInputBuffers = true };
            ReadResponse response = decoder.DecodeMessage<ReadResponse>();
            return m_sink = response.Results.Count;
        }

        /// <summary>
        /// The borrowed decoding from the chunks, with the values that span
        /// chunks decoded into buffers rented from a lease, which returns them
        /// once the response is no longer used.
        /// </summary>
        [Benchmark]
        public int DecodeChunksRented()
        {
            try
            {
                using var decoder = new BinaryDecoder(m_chunks, m_context)
                {
                    BorrowInputBuffers = true,
                    BufferLease = m_lease
                };
                ReadResponse response = decoder.DecodeMessage<ReadResponse>();
                return m_sink = response.Results.Count;
            }
            finally
            {
                m_lease.ReturnAll();
            }
        }

        /// <summary>
        /// Both encodings write the same bytes, and both decodings read them.
        /// </summary>
        [Test]
        public void ChunkedMessagesRoundTrip([Values] ChunkedPayloadKind payload)
        {
            Payload = payload;
            GlobalSetup();
            try
            {
                using (var encoder = new BinaryEncoder(m_sendWriter, m_context))
                {
                    encoder.EncodeMessage(m_response, m_response.TypeId);
                }
                BufferCollection expected = m_sendStream.GetBuffers(nameof(ChunkedMessagesRoundTrip));
                try
                {
                    Assert.That(Gather(m_chunks), Is.EqualTo(Gather(expected)));
                }
                finally
                {
                    expected.Release(m_bufferManager, nameof(ChunkedMessagesRoundTrip));
                }

                Assert.That(DecodeStream(), Is.EqualTo(m_response.Results.Count));
                Assert.That(DecodeChunks(), Is.EqualTo(m_response.Results.Count));
                Assert.That(DecodeChunksBorrowed(), Is.EqualTo(m_response.Results.Count));
                Assert.That(DecodeChunksRented(), Is.EqualTo(m_response.Results.Count));
                Assert.That(m_lease.Count, Is.Zero);
                Assert.That(EncodeIntoBuffers(), Is.EqualTo(m_encodedLength));
                Assert.That(EncodeBinaryWriter(), Is.EqualTo(m_encodedLength));
            }
            finally
            {
                GlobalCleanup();
            }
        }

        private BufferCollection EncodeBufferWriter()
        {
            using (var encoder = new BinaryEncoder(m_sendStream.BufferWriter, m_context))
            {
                encoder.EncodeMessage(m_response, m_response.TypeId);
            }
            return m_sendStream.GetBuffers(nameof(EncodeBufferWriter));
        }

        private int Release(BufferCollection chunks)
        {
            int length = 0;
            foreach (ArraySegment<byte> chunk in chunks)
            {
                length += chunk.Count;
            }
            chunks.Release(m_bufferManager, nameof(Release));
            return m_sink = length;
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

        private static ReadResponse CreateResponse(ChunkedPayloadKind payload)
        {
            DataValue[] results = payload switch
            {
                ChunkedPayloadKind.Scalar100 => Create(100, ii => new Variant(ii)),
                ChunkedPayloadKind.Int32Array1k => Create(1, _ => Variant.From(new ArrayOf<int>(CreateInt32s(1000)))),
                ChunkedPayloadKind.Int32Array100k => Create(1, _ => Variant.From(new ArrayOf<int>(CreateInt32s(100_000)))),
                ChunkedPayloadKind.DoubleArray100k => Create(1, _ => Variant.From(new ArrayOf<double>(CreateDoubles(100_000)))),
                ChunkedPayloadKind.DoubleArray100x1k => Create(100, _ => Variant.From(new ArrayOf<double>(CreateDoubles(1000)))),
                ChunkedPayloadKind.ByteString1k => Create(100, ii => Variant.From(ByteString.From(CreateBytes(ii, 1024)))),
                ChunkedPayloadKind.ByteString64k => Create(16, ii => Variant.From(ByteString.From(CreateBytes(ii, 64 * 1024)))),
                ChunkedPayloadKind.String100 => Create(100, ii => new Variant(CreateString(ii, 100))),
                ChunkedPayloadKind.String10k => Create(10, ii => new Variant(CreateString(ii, 10_000))),
                ChunkedPayloadKind.ExtensionObject100 => Create(
                    100,
                    ii => new Variant(new ExtensionObject(CreateReadValueId(ii)))),
                _ => throw new ArgumentOutOfRangeException(nameof(payload))
            };
            return new ReadResponse
            {
                ResponseHeader = new ResponseHeader { RequestHandle = 4873, Timestamp = s_timestamp },
                Results = results
            };
        }

        private static DataValue[] Create(int count, Func<int, Variant> value)
        {
            var results = new DataValue[count];
            for (int ii = 0; ii < count; ii++)
            {
                results[ii] = new DataValue(value(ii), StatusCodes.Good, s_timestamp, s_timestamp);
            }
            return results;
        }

        private static int[] CreateInt32s(int count)
        {
            int[] values = new int[count];
            for (int ii = 0; ii < count; ii++)
            {
                values[ii] = ii * 7;
            }
            return values;
        }

        private static double[] CreateDoubles(int count)
        {
            double[] values = new double[count];
            for (int ii = 0; ii < count; ii++)
            {
                values[ii] = ii * 0.5;
            }
            return values;
        }

        private static byte[] CreateBytes(int seed, int count)
        {
            byte[] bytes = new byte[count];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }

        private static string CreateString(int seed, int length)
        {
            var builder = new StringBuilder(length);
            for (int ii = 0; ii < length; ii++)
            {
                builder.Append((char)('a' + ((seed + ii) % 26)));
            }
            return builder.ToString();
        }

        private BufferManager m_bufferManager = null!;
        private ReadResponse m_response = null!;
        private ArraySegmentStream m_sendStream = null!;
        private BinaryWriter m_sendWriter = null!;
        private BufferCollection m_chunks = null!;
        private int m_encodedLength;
        private readonly DecoderBufferLease m_lease = new();
        private static byte[][]? s_ballast;

        private static byte[][] CreateBallast(int megabytes)
        {
            byte[][] ballast = new byte[megabytes][];
            for (int i = 0; i < ballast.Length; i++)
            {
                ballast[i] = new byte[1024 * 1024];
            }
            return ballast;
        }
    }
}
