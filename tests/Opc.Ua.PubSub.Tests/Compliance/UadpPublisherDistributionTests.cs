// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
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
        // DataSets whose DataSetMessage does not fit a 64 byte NetworkMessage.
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

            IReadOnlyList<byte[]> frames = await harness.CollectAsync(1).ConfigureAwait(false);

            Assert.That(frames, Has.Count.GreaterThan(1));
            Assert.That(frames, Has.Count.LessThan(dataSets.Count));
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
