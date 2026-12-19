// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Encoders.Tests
{
    /// <summary>
    /// Tests for the encoder and decoder the channels lend to one message at a time
    /// instead of creating one per message.
    /// </summary>
    [TestFixture]
    [Category("Encoders")]
    [Parallelizable(ParallelScope.All)]
    public class BinaryCodecMessageLeaseTests
    {
        [Test]
        public void MessageEncoderIsClosedUntilLent()
        {
            ServiceMessageContext context = CreateContext();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            BinaryEncoder encoder = BinaryEncoder.CreateMessageEncoder(writer, context);

            Assert.Throws<ObjectDisposedException>(() => encoder.WriteUInt32(null, 1));
            Assert.That(stream.Length, Is.Zero);
        }

        [Test]
        public void MessageEncoderIsClosedAfterTheMessage()
        {
            ServiceMessageContext context = CreateContext();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            BinaryEncoder encoder = BinaryEncoder.CreateMessageEncoder(writer, context);

            encoder.BeginMessage(context);
            encoder.WriteUInt32(null, 7);
            encoder.EndMessage();

            Assert.That(stream.Length, Is.EqualTo(sizeof(uint)));
            Assert.Throws<ObjectDisposedException>(() => encoder.WriteUInt32(null, 8));
            Assert.Throws<ObjectDisposedException>(() => encoder.WriteByteString(null, new byte[] { 1, 2 }));
            Assert.That(stream.Length, Is.EqualTo(sizeof(uint)));
        }

        [Test]
        public void MessageEncoderCannotBeLentTwice()
        {
            ServiceMessageContext context = CreateContext();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            BinaryEncoder encoder = BinaryEncoder.CreateMessageEncoder(writer, context);

            encoder.BeginMessage(context);

            Assert.Throws<InvalidOperationException>(() => encoder.BeginMessage(context));
        }

        [Test]
        public void EncoderCreatedForOneMessageCannotBeLent()
        {
            ServiceMessageContext context = CreateContext();
            using var stream = new MemoryStream();
            using var encoder = new BinaryEncoder(stream, context, true);

            Assert.Throws<InvalidOperationException>(() => encoder.BeginMessage(context));
        }

        [Test]
        public void MessageEncoderTakesTheContextOfEachMessage()
        {
            ServiceMessageContext first = CreateContext();
            ServiceMessageContext second = CreateContext();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            BinaryEncoder encoder = BinaryEncoder.CreateMessageEncoder(writer, first);

            encoder.BeginMessage(first);
            Assert.That(encoder.Context, Is.SameAs(first));
            encoder.EndMessage();

            encoder.BeginMessage(second);
            Assert.That(encoder.Context, Is.SameAs(second));
            encoder.EndMessage();
        }

        [Test]
        public void MessageEncoderDropsTheMappingTablesOfThePreviousMessage()
        {
            ServiceMessageContext context = CreateContext();
            context.NamespaceUris.Append("urn:a");
            context.NamespaceUris.Append("urn:b");
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            BinaryEncoder encoder = BinaryEncoder.CreateMessageEncoder(writer, context);
            var nodeId = new NodeId(5u, 1);

            // the first message writes with a table that lists the two namespaces the
            // other way round, so the mapping changes the indexes it writes.
            var mapped = new NamespaceTable();
            mapped.Append("urn:b");
            mapped.Append("urn:a");
            encoder.BeginMessage(context);
            encoder.SetMappingTables(mapped, null);
            encoder.WriteNodeId(null, nodeId);
            encoder.EndMessage();
            Assert.That(stream.ToArray(), Is.Not.EqualTo(Encode(context, e => e.WriteNodeId(null, nodeId))));

            // the next message writes the id unmapped.
            stream.SetLength(0);
            encoder.BeginMessage(context);
            encoder.WriteNodeId(null, nodeId);
            encoder.EndMessage();

            Assert.That(stream.ToArray(), Is.EqualTo(Encode(context, e => e.WriteNodeId(null, nodeId))));
        }

        [Test]
        public void MessageEncoderWritesTheSameBytesAsANewEncoder()
        {
            ServiceMessageContext context = CreateContext();
            ReadRequest request = CreateReadRequest(3);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            BinaryEncoder encoder = BinaryEncoder.CreateMessageEncoder(writer, context);
            byte[] expected = Encode(context, e => e.EncodeMessage(request, request.TypeId));

            for (int ii = 0; ii < 3; ii++)
            {
                stream.SetLength(0);
                encoder.BeginMessage(context);
                encoder.EncodeMessage(request, request.TypeId);
                encoder.EndMessage();

                Assert.That(stream.ToArray(), Is.EqualTo(expected));
            }
        }

        [Test]
        public void MessageEncoderIsClosedWhenTheMessageFails()
        {
            ServiceMessageContext context = CreateContext();
            context.MaxStringLength = 4;
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            BinaryEncoder encoder = BinaryEncoder.CreateMessageEncoder(writer, context);

            encoder.BeginMessage(context);
            Assert.Throws<ServiceResultException>(() => encoder.WriteString(null, "too long"));
            encoder.EndMessage();

            Assert.Throws<ObjectDisposedException>(() => encoder.WriteUInt32(null, 1));
            encoder.BeginMessage(context);
            encoder.WriteUInt32(null, 1);
            encoder.EndMessage();
        }

        [Test]
        public void ThreadDecoderDecodesConsecutiveMessages()
        {
            ServiceMessageContext context = CreateContext();

            for (uint count = 1; count <= 4; count++)
            {
                ReadRequest request = CreateReadRequest(count);
                byte[] bytes = Encode(context, e => e.EncodeMessage(request, request.TypeId));

                IServiceRequest decoded = BinaryDecoder.DecodeMessageWithThreadDecoder<IServiceRequest>(
                    new ArraySegment<byte>(bytes), context);

                Assert.That(decoded, Is.TypeOf<ReadRequest>());
                Assert.That(((ReadRequest)decoded).NodesToRead.Count, Is.EqualTo((int)count));
                Assert.That(decoded.RequestHeader.RequestHandle, Is.EqualTo(count));
            }
        }

        [Test]
        public void ThreadDecoderReadsOnlyTheSegmentOfEachMessage()
        {
            ServiceMessageContext context = CreateContext();
            ReadRequest first = CreateReadRequest(2);
            ReadRequest second = CreateReadRequest(1);
            byte[] firstBytes = Encode(context, e => e.EncodeMessage(first, first.TypeId));
            byte[] secondBytes = Encode(context, e => e.EncodeMessage(second, second.TypeId));
            byte[] buffer = new byte[firstBytes.Length + secondBytes.Length + 8];
            Buffer.BlockCopy(firstBytes, 0, buffer, 3, firstBytes.Length);
            Buffer.BlockCopy(secondBytes, 0, buffer, 3 + firstBytes.Length, secondBytes.Length);

            ReadRequest decodedFirst = BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(
                new ArraySegment<byte>(buffer, 3, firstBytes.Length), context);
            ReadRequest decodedSecond = BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(
                new ArraySegment<byte>(buffer, 3 + firstBytes.Length, secondBytes.Length), context);

            Assert.That(decodedFirst.NodesToRead.Count, Is.EqualTo(2));
            Assert.That(decodedSecond.NodesToRead.Count, Is.EqualTo(1));
        }

        [Test]
        public void ThreadDecoderRecoversAfterAFailedMessage()
        {
            ServiceMessageContext context = CreateContext();
            ReadRequest request = CreateReadRequest(2);
            byte[] bytes = Encode(context, e => e.EncodeMessage(request, request.TypeId));

            // prime the decoder of the thread, then fail a truncated message.
            BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(new ArraySegment<byte>(bytes), context);
            Assert.Throws<ServiceResultException>(() =>
                BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(
                    new ArraySegment<byte>(bytes, 0, bytes.Length / 2), context));

            ReadRequest decoded = BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(
                new ArraySegment<byte>(bytes), context);
            Assert.That(decoded.NodesToRead.Count, Is.EqualTo(2));
        }

        [Test]
        public void ThreadDecoderRejectsASegmentWithoutArray()
        {
            ServiceMessageContext context = CreateContext();
            ReadRequest request = CreateReadRequest(1);
            byte[] bytes = Encode(context, e => e.EncodeMessage(request, request.TypeId));

            // prime the decoder of the thread, so the next message reuses it.
            BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(new ArraySegment<byte>(bytes), context);
            Assert.Throws<ArgumentNullException>(() =>
                BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(default(ArraySegment<byte>), context));

            ReadRequest decoded = BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(
                new ArraySegment<byte>(bytes), context);
            Assert.That(decoded.NodesToRead.Count, Is.EqualTo(1));
        }

        [Test]
        public void ThreadDecoderAlternatesBetweenChunkedAndSingleMessages([Values(1, 7, 64)] int chunkSize)
        {
            ServiceMessageContext context = CreateContext();
            ReadRequest large = CreateReadRequest(20);
            ReadRequest small = CreateReadRequest(1);
            byte[] largeBytes = Encode(context, e => e.EncodeMessage(large, large.TypeId));
            byte[] smallBytes = Encode(context, e => e.EncodeMessage(small, small.TypeId));
            var chunks = new List<ArraySegment<byte>>();
            for (int offset = 0; offset < largeBytes.Length; offset += chunkSize)
            {
                chunks.Add(new ArraySegment<byte>(
                    largeBytes,
                    offset,
                    Math.Min(chunkSize, largeBytes.Length - offset)));
            }

            // the state of each message, the chunks included, ends with it.
            for (int ii = 0; ii < 3; ii++)
            {
                ReadRequest chunked = BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(chunks, context);
                Assert.That(chunked.NodesToRead.Count, Is.EqualTo(20));
                Assert.That(Encode(context, e => e.EncodeMessage(chunked, chunked.TypeId)), Is.EqualTo(largeBytes));

                ReadRequest single = BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(
                    new ArraySegment<byte>(smallBytes), context);
                Assert.That(single.NodesToRead.Count, Is.EqualTo(1));
            }

            // a message cut short fails, and the next one decodes again.
            Assert.Throws<ServiceResultException>(() =>
                BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(chunks.GetRange(0, chunks.Count - 1), context));
            Assert.That(
                BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(chunks, context).NodesToRead.Count,
                Is.EqualTo(20));
        }

        [Test]
        public void ThreadDecoderAppliesTheLimitsOfEachContext()
        {
            ServiceMessageContext lenient = CreateContext();
            ServiceMessageContext strict = CreateContext();
            strict.MaxArrayLength = 1;
            ReadRequest request = CreateReadRequest(2);
            byte[] bytes = Encode(lenient, e => e.EncodeMessage(request, request.TypeId));

            Assert.That(
                BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(new ArraySegment<byte>(bytes), lenient)
                    .NodesToRead.Count,
                Is.EqualTo(2));
            Assert.Throws<ServiceResultException>(() =>
                BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(new ArraySegment<byte>(bytes), strict));
            Assert.That(
                BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(new ArraySegment<byte>(bytes), lenient)
                    .NodesToRead.Count,
                Is.EqualTo(2));
        }

        [Test]
        public async Task ThreadDecodersOfConcurrentThreadsAreIndependentAsync()
        {
            ServiceMessageContext context = CreateContext();
            var tasks = new Task[8];
            for (int tt = 0; tt < tasks.Length; tt++)
            {
                uint count = (uint)tt + 1;
                ReadRequest request = CreateReadRequest(count);
                byte[] bytes = Encode(context, e => e.EncodeMessage(request, request.TypeId));
                tasks[tt] = Task.Run(() =>
                {
                    for (int ii = 0; ii < 500; ii++)
                    {
                        ReadRequest decoded = BinaryDecoder.DecodeMessageWithThreadDecoder<ReadRequest>(
                            new ArraySegment<byte>(bytes), context);
                        Assert.That(decoded.NodesToRead.Count, Is.EqualTo((int)count));
                    }
                });
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        [Test]
        public void RecycledBufferCollectionIsEmpty()
        {
            var buffers = new BufferCollection(1) { new ArraySegment<byte>(new byte[4]) };

            BufferCollection.Recycle(buffers);
            BufferCollection rented = BufferCollection.RentForMessage();

            Assert.That(rented, Is.Empty);
        }

        [Test]
        public void LargeOrDerivedBufferCollectionsAreNotRecycled()
        {
            var large = new BufferCollection(64) { new ArraySegment<byte>(new byte[4]) };
            var derived = new DerivedBufferCollection { new ArraySegment<byte>(new byte[4]) };

            BufferCollection.Recycle(large);
            BufferCollection.Recycle(derived);

            Assert.That(large, Has.Count.EqualTo(1));
            Assert.That(derived, Has.Count.EqualTo(1));
        }

        private sealed class DerivedBufferCollection : BufferCollection;

        private static ServiceMessageContext CreateContext()
        {
            return ServiceMessageContext.Create(NUnitTelemetryContext.Create());
        }

        private static ReadRequest CreateReadRequest(uint count)
        {
            var nodes = new ReadValueId[count];
            for (uint ii = 0; ii < count; ii++)
            {
                nodes[ii] = new ReadValueId
                {
                    NodeId = new NodeId(ii + 1),
                    AttributeId = Attributes.Value
                };
            }
            return new ReadRequest
            {
                RequestHeader = new RequestHeader { RequestHandle = count },
                NodesToRead = nodes
            };
        }

        private static byte[] Encode(IServiceMessageContext context, Action<BinaryEncoder> encode)
        {
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, context, true))
            {
                encode(encoder);
            }
            return stream.ToArray();
        }
    }
}
