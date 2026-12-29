// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.PubSub.Diagnostics;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.Encoding.Uadp;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Tests.Compliance
{
    /// <summary>
    /// How a UADP publisher distributes the DataSetMessages of one
    /// PublishingInterval over NetworkMessages and chunk NetworkMessages
    /// (Part 14 §6.3.1.1.3 DataSetOrdering, §6.3.1.3.4 NetworkMessageNumber,
    /// §7.2.4.4.4 chunking): size-based packing, unique NetworkMessageNumbers
    /// across chunks, per-NetworkMessage DataSetClassIds and broker topics on
    /// chunk sends.
    /// </summary>
    [TestFixture]
    [Category("PubSub")]
    [Parallelizable(ParallelScope.All)]
    public sealed class UadpPublisherDistributionTests
    {
        /// <summary>
        /// DataSets whose DataSetMessage does not fit a 64 byte NetworkMessage.
        /// </summary>
        private static readonly string[] s_chunkedDataSets = ["Strings", "MixedDataTypes"];

        [Test]
        public async Task UnassignedWritersArePackedIntoNetworkMessagesBySizeAsync()
        {
            List<CttTestDataSet> dataSets = CttTestDataSet.CreateAll();
            int largest = dataSets.Max(d => d.RawSize) + 5;
            // Room for the header, the PayloadHeader and about two DataSetMessages.
            int maxNetworkMessageSize = 64 + (2 * largest);
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                new CttUadpPublisherOptions
                {
                    DataSetOrdering = DataSetOrderingType.AscendingWriterId,
                    UnassignedNetworkMessageNumbers = true,
                    MaxNetworkMessageSize = (uint)maxNetworkMessageSize
                }).ConfigureAwait(false);

            long networkMessages = harness.ReadCounter(PubSubDiagnosticsCounterKind.SentNetworkMessages);
            long dataSetMessages = harness.ReadCounter(PubSubDiagnosticsCounterKind.SentDataSetMessages);
            IReadOnlyList<byte[]> frames = await harness.CollectAsync(1).ConfigureAwait(false);

            Assert.That(frames, Has.Count.GreaterThan(1));
            Assert.That(frames, Has.Count.LessThan(dataSets.Count));
            Assert.That(
                harness.ReadCounter(PubSubDiagnosticsCounterKind.SentNetworkMessages) - networkMessages,
                Is.EqualTo(frames.Count));
            Assert.That(
                harness.ReadCounter(PubSubDiagnosticsCounterKind.SentDataSetMessages) - dataSetMessages,
                Is.EqualTo(dataSets.Count));
            var writerIds = new List<ushort>();
            for (int i = 0; i < frames.Count; i++)
            {
                UadpPrefixInfo prefix = ReadPrefix(frames[i]);
                Assert.That(prefix.ChunkMessage, Is.False, "A DataSetMessage that fits on its own is not chunked.");
                Assert.That(frames[i], Has.Length.LessThanOrEqualTo(maxNetworkMessageSize));
                Assert.That(NetworkMessageNumber(frames[i], prefix), Is.EqualTo((ushort)(i + 1)));
                for (int j = 0; j < prefix.PayloadCount; j++)
                {
                    writerIds.Add(BinaryPrimitives.ReadUInt16LittleEndian(
                        frames[i].AsSpan(prefix.PayloadHeaderOffset + 1 + (2 * j))));
                }
            }
            Assert.That(writerIds, Is.EqualTo(Enumerable.Range(1, dataSets.Count).Select(i => (ushort)i)));
        }

        [Test]
        public async Task OversizedBatchWithoutPayloadHeaderIsSentAsIdentifiedChunksAsync()
        {
            // The fixed layout identifies a DataSetMessage by its position, so
            // no piece of the batch may be sent without a DataSetWriterId, also
            // when a DataSetMessage would fit on its own.
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                new CttUadpPublisherOptions { MaxNetworkMessageSize = 64 }).ConfigureAwait(false);
            long networkMessages = harness.ReadCounter(PubSubDiagnosticsCounterKind.SentNetworkMessages);
            long dataSetMessages = harness.ReadCounter(PubSubDiagnosticsCounterKind.SentDataSetMessages);

            IReadOnlyList<byte[]> frames = await harness.CollectAsync(1).ConfigureAwait(false);

            var prefixes = frames.Select(ReadPrefix).ToList();
            Assert.That(prefixes.All(p => p.ChunkMessage), Is.True);
            Assert.That(
                prefixes.Select(p => p.ChunkDataSetWriterId!.Value).Distinct(),
                Is.EqualTo(Enumerable.Range(1, harness.DataSets.Count).Select(i => (ushort)i)));
            Assert.That(
                harness.ReadCounter(PubSubDiagnosticsCounterKind.SentNetworkMessages) - networkMessages,
                Is.EqualTo(frames.Count));
            Assert.That(
                harness.ReadCounter(PubSubDiagnosticsCounterKind.SentDataSetMessages) - dataSetMessages,
                Is.EqualTo(harness.DataSets.Count));
        }

        [TestCase(4096u, true, TestName = "RegisteredEncoderIsUsedForAWholeNetworkMessageAsync")]
        [TestCase(200u, true, TestName = "RegisteredEncoderIsUsedForPackedNetworkMessagesAsync")]
        [TestCase(64u, true, TestName = "RegisteredEncoderIsUsedForPackedAndChunkedNetworkMessagesAsync")]
        [TestCase(64u, false, TestName = "RegisteredEncoderIsUsedForHeaderlessChunksAsync")]
        public async Task RegisteredEncoderIsUsedForEveryFrameAsync(uint maxNetworkMessageSize, bool unassigned)
        {
            var options = new CttUadpPublisherOptions
            {
                UnassignedNetworkMessageNumbers = unassigned,
                MaxNetworkMessageSize = maxNetworkMessageSize
            };
            await using CttUadpPublisherHarness standard = await CttUadpPublisherHarness.StartAsync(options)
                .ConfigureAwait(false);
            await using CttUadpPublisherHarness custom = await CttUadpPublisherHarness.StartAsync(
                options with { Encoder = new StampingEncoder() }).ConfigureAwait(false);
            long networkMessages = custom.ReadCounter(PubSubDiagnosticsCounterKind.SentNetworkMessages);
            long dataSetMessages = custom.ReadCounter(PubSubDiagnosticsCounterKind.SentDataSetMessages);

            IReadOnlyList<byte[]> expected = await standard.CollectAsync(1).ConfigureAwait(false);
            IReadOnlyList<byte[]> frames = await custom.CollectAsync(1).ConfigureAwait(false);

            // An application encoder supplies for example the namespaces and
            // structured DataTypes of the fields, so no frame may bypass it.
            // The GroupVersion follows the flag bytes (one more in a chunk), the
            // UInt64 PublisherId, the GroupFlags and the WriterGroupId.
            Assert.That(frames, Is.Not.Empty);
            Assert.That(
                frames.Select(f => BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(ReadPrefix(f).FlagsLength + 8 + 1 + 2))),
                Is.All.EqualTo(StampingEncoder.GroupVersion));
            Assert.That(frames.Select(f => f.Length), Is.EqualTo(expected.Select(f => f.Length)));
            Assert.That(
                custom.ReadCounter(PubSubDiagnosticsCounterKind.SentNetworkMessages) - networkMessages,
                Is.EqualTo(frames.Count));
            Assert.That(
                custom.ReadCounter(PubSubDiagnosticsCounterKind.SentDataSetMessages) - dataSetMessages,
                Is.EqualTo(custom.DataSets.Count));
        }

        /// <summary>Application encoder that marks every frame it encodes with its own GroupVersion.</summary>
        private sealed class StampingEncoder : INetworkMessageEncoder
        {
            public const uint GroupVersion = 4711;

            public string TransportProfileUri => m_inner.TransportProfileUri;

            public int EstimatedHeaderOverhead => m_inner.EstimatedHeaderOverhead;

            public ValueTask<ReadOnlyMemory<byte>> EncodeAsync(
                PubSubNetworkMessage networkMessage,
                PubSubNetworkMessageContext context,
                CancellationToken cancellationToken = default)
            {
                return m_inner.EncodeAsync(
                    networkMessage is UadpNetworkMessage uadp
                        ? uadp with { GroupVersion = GroupVersion }
                        : networkMessage,
                    context,
                    cancellationToken);
            }

            private readonly UadpEncoder m_inner = new();
        }

        [Test]
        public async Task ChunkedDataSetMessagesWithoutSequenceNumberGetDistinctNumbersAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                new CttUadpPublisherOptions
                {
                    OmitDataSetMessageSequenceNumber = true,
                    MaxNetworkMessageSize = 64
                }).ConfigureAwait(false);

            IReadOnlyList<byte[]> frames = await harness.CollectAsync(2).ConfigureAwait(false);

            // The chunk payload starts with the MessageSequenceNumber (Table 159).
            // Every DataSetMessage has one number in all its chunks, and no
            // number is used again in the batch or in the next cycle.
            var numbers = frames
                .Select(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(ReadPrefix(f).PrefixLength)))
                .Distinct()
                .ToList();
            Assert.That(numbers, Has.Count.EqualTo(2 * harness.DataSets.Count));
        }

        [TestCase(MessageSecurityMode.None)]
        [TestCase(MessageSecurityMode.SignAndEncrypt)]
        public async Task BatchWithADataSetMessageBeyondTheSizesFieldRangeIsSentAsync(MessageSecurityMode mode)
        {
            // Two Strings of 40000 bytes exceed the UInt16 Sizes field, so the
            // batch cannot be encoded as one NetworkMessage.
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                new CttUadpPublisherOptions
                {
                    SecurityMode = mode,
                    UnassignedNetworkMessageNumbers = true,
                    MaxStringLength = 40000,
                    DataSetCount = 5,
                    MaxNetworkMessageSize = 1400
                }).ConfigureAwait(false);

            IReadOnlyList<byte[]> frames = await harness.CollectAsync(1).ConfigureAwait(false);

            Assert.That(frames.Max(f => f.Length), Is.LessThanOrEqualTo(1400));
            var prefixes = frames.Select(ReadPrefix).ToList();
            // Writers 1 to 3 fit one NetworkMessage, writer 4 is chunked, writer 5 follows.
            Assert.That(prefixes[0].ChunkMessage, Is.False);
            Assert.That(prefixes[0].PayloadCount, Is.EqualTo(3));
            Assert.That(prefixes.Skip(1).Take(prefixes.Count - 2).All(p => p.ChunkMessage && p.ChunkDataSetWriterId == 4), Is.True);
            Assert.That(prefixes, Has.Count.GreaterThan(50));
            Assert.That(prefixes[^1].ChunkMessage, Is.False);
            Assert.That(prefixes[^1].PayloadCount, Is.EqualTo(1));
        }

        [Test]
        public async Task NetworkMessagesNeverExceedTheLimitAsync(
            [Values(MessageSecurityMode.None, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            // A Byte PublisherId needs no ExtendedFlags1, but a secured message
            // does; every limit in the range includes the exact-fit cases.
            bool exactFit = false;
            for (uint limit = 110; limit < 160; limit++)
            {
                await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                    new CttUadpPublisherOptions
                    {
                        SecurityMode = mode,
                        PublisherIdType = BuiltInType.Byte,
                        UnassignedNetworkMessageNumbers = true,
                        MaxNetworkMessageSize = limit
                    }).ConfigureAwait(false);

                IReadOnlyList<byte[]> frames = await harness.CollectAsync(1).ConfigureAwait(false);

                Assert.That(frames.Max(f => f.Length), Is.LessThanOrEqualTo((int)limit));
                exactFit |= frames.Any(f => f.Length == limit && !ReadPrefix(f).ChunkMessage);
            }
            Assert.That(exactFit, Is.True, "A NetworkMessage may use the limit completely.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ChunkNetworkMessagesKeepUniqueNetworkMessageNumbersAsync(bool unassigned)
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                new CttUadpPublisherOptions
                {
                    DataSetOrdering = DataSetOrderingType.AscendingWriterIdSingle,
                    UnassignedNetworkMessageNumbers = unassigned,
                    DataSetNames = s_chunkedDataSets,
                    MaxNetworkMessageSize = 64
                }).ConfigureAwait(false);

            for (int cycle = 0; cycle < 2; cycle++)
            {
                IReadOnlyList<byte[]> frames = await harness.CollectAsync(1).ConfigureAwait(false);

                Assert.That(frames, Has.Count.GreaterThan(s_chunkedDataSets.Length));
                for (int i = 0; i < frames.Count; i++)
                {
                    UadpPrefixInfo prefix = ReadPrefix(frames[i]);
                    Assert.That(prefix.ChunkMessage, Is.True);
                    Assert.That(
                        NetworkMessageNumber(frames[i], prefix),
                        Is.EqualTo((ushort)(i + 1)),
                        "NetworkMessageNumbers start at 1 and stay unique in every PublishingInterval.");
                }
            }
        }

        [TestCase(4096u, TestName = "NetworkMessageNumbersOfNetworkMessagesNeverWrapAsync")]
        [TestCase(64u, TestName = "NetworkMessageNumbersOfChunksNeverWrapAsync")]
        public async Task NetworkMessageNumbersNeverWrapAsync(uint maxNetworkMessageSize)
        {
            var options = new CttUadpPublisherOptions
            {
                DataSetOrdering = DataSetOrderingType.AscendingWriterIdSingle,
                DataSetNames = s_chunkedDataSets,
                MaxNetworkMessageSize = maxNetworkMessageSize
            };
            int total = (await CollectCycleAsync(options).ConfigureAwait(false)).Count;

            // The last NetworkMessage of the interval gets the last number.
            IReadOnlyList<byte[]> frames = await CollectCycleAsync(
                options with { NetworkMessageNumberOffset = ushort.MaxValue - total }).ConfigureAwait(false);
            Assert.That(frames, Has.Count.EqualTo(total));
            Assert.That(
                NetworkMessageNumber(frames[^1], ReadPrefix(frames[^1])),
                Is.EqualTo(ushort.MaxValue));

            // One number is missing: the second DataSetMessage is not sent, not
            // even in part, instead of reusing 0 and 1.
            int offset = ushort.MaxValue - total + 1;
            await using (CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                options with { NetworkMessageNumberOffset = offset }).ConfigureAwait(false))
            {
                for (int cycle = 0; cycle < 2; cycle++)
                {
                    frames = await harness.CollectAsync(1).ConfigureAwait(false);
                    Assert.That(frames, Is.Not.Empty.And.Count.LessThan(total));
                    Assert.That(
                        frames.Select(f => (int)NetworkMessageNumber(f, ReadPrefix(f))),
                        Is.EqualTo(Enumerable.Range(offset + 1, frames.Count)));
                    if (maxNetworkMessageSize == 64)
                    {
                        Assert.That(
                            frames.Select(f => ReadPrefix(f).ChunkDataSetWriterId),
                            Is.All.EqualTo((ushort?)1));
                    }
                }
            }

            // Without the field there is nothing that could wrap.
            frames = await CollectCycleAsync(options with
            {
                NetworkMessageNumberOffset = offset,
                OmitNetworkMessageNumber = true
            }).ConfigureAwait(false);
            IReadOnlyList<byte[]> unlimited = await CollectCycleAsync(
                options with { OmitNetworkMessageNumber = true }).ConfigureAwait(false);
            Assert.That(frames, Is.Not.Empty);
            Assert.That(frames, Has.Count.EqualTo(unlimited.Count));
        }

        private static async Task<IReadOnlyList<byte[]>> CollectCycleAsync(CttUadpPublisherOptions options)
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(options)
                .ConfigureAwait(false);
            return await harness.CollectAsync(1).ConfigureAwait(false);
        }

        [Test]
        public async Task SeparateNetworkMessagesMayCarryDifferentDataSetClassIdsAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                new CttUadpPublisherOptions
                {
                    DataSetOrdering = DataSetOrderingType.AscendingWriterIdSingle,
                    DistinctDataSetClassIds = true,
                    DataSetCount = 3
                }).ConfigureAwait(false);

            IReadOnlyList<byte[]> frames = await harness.CollectAsync(1).ConfigureAwait(false);

            Assert.That(frames, Has.Count.EqualTo(3));
        }

        [Test]
        public async Task ChunkNetworkMessagesAreSentOnTheDataTopicAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(
                new CttUadpPublisherOptions
                {
                    DataSetOrdering = DataSetOrderingType.AscendingWriterIdSingle,
                    TopicTransport = true,
                    DataSetNames = s_chunkedDataSets,
                    MaxNetworkMessageSize = 64
                }).ConfigureAwait(false);

            IReadOnlyList<byte[]> frames = await harness.CollectAsync(1).ConfigureAwait(false);

            Assert.That(frames, Has.Count.GreaterThan(2));
            Assert.That(frames.All(f => ReadPrefix(f).ChunkMessage), Is.True);
            Assert.That(harness.Topics, Has.Count.EqualTo(frames.Count));
            Assert.That(harness.Topics, Is.All.Not.Null.And.EndsWith("/1/data"));
        }

        private static UadpPrefixInfo ReadPrefix(byte[] frame)
        {
            Assert.That(UadpDecoder.TryReadPrefix(frame, out UadpPrefixInfo prefix), Is.True);
            Assert.That(prefix.NetworkMessageNumberOffset, Is.GreaterThanOrEqualTo(0));
            return prefix;
        }

        private static ushort NetworkMessageNumber(byte[] frame, UadpPrefixInfo prefix)
        {
            return BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(prefix.NetworkMessageNumberOffset));
        }
    }
}
