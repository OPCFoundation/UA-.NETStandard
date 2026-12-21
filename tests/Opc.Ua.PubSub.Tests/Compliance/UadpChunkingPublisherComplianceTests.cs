// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Tests.Compliance
{
    /// <summary>
    /// The checks of the CTT conformance unit "PubSub Publisher UADP
    /// chunking" (test suite 3335). The publisher runs the CTT periodic-fixed
    /// configuration with a WriterGroup MaxNetworkMessageSize low enough for
    /// every DataSetMessage to be split (the CTT setting "Chunking
    /// MaxNetworkMessageSize"); the tests dissect the chunk NetworkMessages of
    /// OPC 10000-14 §7.2.4.4.4 (Tables 158 and 159).
    /// </summary>
    [TestFixture]
    [Category("Compliance")]
    [TestSpec("7.2.4.4.4", Summary = "UADP chunk NetworkMessage")]
    public sealed class UadpChunkingPublisherComplianceTests
    {
        private const string Cu = "PubSub Publisher UADP chunking | ";
        private const uint ChunkingMaxNetworkMessageSize = 64;

        // A secured chunk also carries the 14 byte SecurityHeader and the 32 byte signature.
        private const uint SecuredChunkingMaxNetworkMessageSize = 100;

        // The DataSets whose DataSetMessage does not fit one NetworkMessage of
        // the sizes above. Smaller DataSetMessages are sent in regular
        // NetworkMessages (Part 14 §6.3.1.1.3), see UadpPublisherDistributionTests.
        private static readonly string[] s_chunkedDataSets = ["Strings", "MixedDataTypes"];

        [Test]
        [Property("Compliance", Cu + "001")]
        public async Task ChunkMessageFlagAsync()
        {
            IReadOnlyList<UadpDissectedMessage> chunks = await CollectChunksAsync(1);

            Assert.That(chunks, Has.Count.GreaterThan(s_chunkedDataSets.Length), "Every DataSetMessage must be split.");
            foreach (UadpDissectedMessage chunk in chunks)
            {
                Assert.That(chunk.ExtendedFlags1Flag, Is.True, "ExtendedFlags1 flag");
                Assert.That(chunk.ExtendedFlags2Flag, Is.True, "ExtendedFlags2 flag");
                Assert.That(chunk.ChunkMessage, Is.True, "ExtendedFlags2 bit 0 (Chunk message)");
                Assert.That(chunk.NetworkMessageType, Is.Zero, "NetworkMessage type DataSetMessage");
                Assert.That(chunk.Raw, Has.Length.LessThanOrEqualTo((int)ChunkingMaxNetworkMessageSize),
                    "A chunk NetworkMessage must not exceed MaxNetworkMessageSize.");
            }
        }

        [Test]
        [Property("Compliance", Cu + "002")]
        public async Task ChunkOffsetIsSmallerThanTotalSizeAsync()
        {
            foreach (UadpDissectedMessage chunk in await CollectChunksAsync(1))
            {
                Assert.That(chunk.ChunkOffset, Is.LessThan(chunk.ChunkTotalSize));
            }
        }

        [Test]
        [Property("Compliance", Cu + "003")]
        public async Task ReassembledDataSetMessageAsync()
        {
            await using CttUadpPublisherHarness harness = await StartAsync();
            Dictionary<ushort, byte[]> reassembled = Reassemble(Dissect(await harness.CollectAsync(1)));

            for (int i = 0; i < harness.DataSets.Count; i++)
            {
                CttTestDataSet dataSet = harness.DataSets[i];
                byte[] dsm = reassembled[(ushort)(i + 1)];
                UadpDissectedDataSetMessage message =
                    UadpFrameDissector.SplitFixedPayload(dsm, 0, [dataSet.RawSize])[0];
                Assert.That(message.FieldEncoding, Is.EqualTo(1), "FieldEncoding RawData");
                Assert.That(message.Data,
                    Is.EqualTo(UadpPeriodicFixedPublisherComplianceTests.ExpectedRawData(dataSet)),
                    $"Field values of DataSet {dataSet.Name}");
                List<(BuiltInType Type, Variant Value)> fields =
                    CttUadpWireFormat.DecodeRawData(dataSet.MetaData, message.Data);
                Assert.That(fields.Select(f => f.Type), Is.EqualTo(dataSet.Fields.Select(f => f.Type)));
            }
        }

        [Test]
        [Property("Compliance", Cu + "004")]
        public async Task CountOfDataSetMessagesAsync()
        {
            await using CttUadpPublisherHarness harness = await StartAsync();
            for (int cycle = 0; cycle < 3; cycle++)
            {
                Dictionary<ushort, byte[]> reassembled = Reassemble(Dissect(await harness.CollectAsync(1)));
                Assert.That(reassembled.Keys, Is.EquivalentTo(
                    Enumerable.Range(1, harness.DataSets.Count).Select(i => (ushort)i)),
                    "Every DataSetWriter must deliver one DataSetMessage per publishing cycle.");
            }
        }

        [Test]
        [Property("Compliance", Cu + "005")]
        public async Task HeaderFieldsMatchInEveryChunkAsync(
            [Values(MessageSecurityMode.None, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            await using CttUadpPublisherHarness harness = await StartAsync(mode);
            List<UadpDissectedMessage> chunks = Dissect(await harness.CollectAsync(1), harness);
            UadpDissectedMessage first = chunks[0];

            foreach (UadpDissectedMessage chunk in chunks)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(chunk.UadpVersionFlags, Is.EqualTo(first.UadpVersionFlags), "UADPVersion/Flags");
                    Assert.That(chunk.ExtendedFlags1, Is.EqualTo(first.ExtendedFlags1), "ExtendedFlags1");
                    Assert.That(chunk.ExtendedFlags2, Is.EqualTo(first.ExtendedFlags2), "ExtendedFlags2");
                    Assert.That(chunk.PublisherId, Is.EqualTo(CttUadpPublisherHarness.PublisherIdValue), "PublisherId");
                    Assert.That(chunk.GroupFlags, Is.EqualTo(first.GroupFlags), "GroupFlags");
                    Assert.That(chunk.WriterGroupId, Is.EqualTo(CttUadpPublisherHarness.WriterGroupId), "WriterGroupId");
                    Assert.That(chunk.GroupVersion, Is.EqualTo(CttUadpPublisherHarness.GroupVersion), "GroupVersion");
                    Assert.That(chunk.PayloadHeaderFlag, Is.True,
                        "A chunk carries the PayloadHeader of Table 158.");
                    Assert.That(chunk.ChunkDataSetWriterId, Is.InRange(1, harness.DataSets.Count),
                        "PayloadHeader.DataSetWriterId");
                });
                if (mode != MessageSecurityMode.None)
                {
                    Assert.That(chunk.Signed && chunk.Encrypted, Is.True, "Every chunk is secured on its own.");
                    Assert.That(CttUadpWireFormat.VerifySignature(chunk.Raw, harness.SigningKey), Is.True,
                        "Chunk signature");
                }
            }
            foreach (IGrouping<ushort?, UadpDissectedMessage> writer in chunks.GroupBy(c => c.ChunkDataSetWriterId))
            {
                Assert.That(writer.Select(c => c.ChunkMessageSequenceNumber).Distinct().Count(), Is.EqualTo(1),
                    $"All chunks of the DataSetMessage of writer {writer.Key} carry one MessageSequenceNumber.");
            }
        }

        [Test]
        [Property("Compliance", Cu + "006")]
        public async Task StaticChunkFieldsAsync()
        {
            await using CttUadpPublisherHarness harness = await StartAsync();
            List<UadpDissectedMessage> chunks = Dissect(await harness.CollectAsync(1));

            foreach (IGrouping<ushort?, UadpDissectedMessage> writer in chunks.GroupBy(c => c.ChunkDataSetWriterId))
            {
                UadpDissectedMessage first = writer.First();
                Assert.That(writer.Select(c => c.ChunkMessageSequenceNumber), Is.All.EqualTo(first.ChunkMessageSequenceNumber),
                    "MessageSequenceNumber must be the same in all chunks of a DataSetMessage.");
                Assert.That(writer.Select(c => c.ChunkTotalSize), Is.All.EqualTo(first.ChunkTotalSize),
                    "TotalSize must be the same in all chunks of a DataSetMessage.");
            }
        }

        [Test]
        [Property("Compliance", Cu + "007")]
        public async Task MessageSequenceNumberAsync()
        {
            await using CttUadpPublisherHarness harness = await StartAsync();
            List<UadpDissectedMessage> batch1 = Dissect(await harness.CollectAsync(1));
            List<UadpDissectedMessage> batch2 = Dissect(await harness.CollectAsync(1));

            Dictionary<ushort, byte[]> dsm1 = Reassemble(batch1);
            Dictionary<ushort, byte[]> dsm2 = Reassemble(batch2);
            foreach (ushort writerId in dsm1.Keys)
            {
                ushort chunkSequence1 = batch1.First(c => c.ChunkDataSetWriterId == writerId).ChunkMessageSequenceNumber;
                ushort chunkSequence2 = batch2.First(c => c.ChunkDataSetWriterId == writerId).ChunkMessageSequenceNumber;
                ushort? dsmSequence1 = UadpFrameDissector.SplitFixedPayload(dsm1[writerId], 0, [RawSize(harness, writerId)])[0].SequenceNumber;
                ushort? dsmSequence2 = UadpFrameDissector.SplitFixedPayload(dsm2[writerId], 0, [RawSize(harness, writerId)])[0].SequenceNumber;
                Assert.That(chunkSequence1, Is.EqualTo(dsmSequence1),
                    "MessageSequenceNumber is the DataSetMessageSequenceNumber of the chunked DataSetMessage.");
                Assert.That(chunkSequence2, Is.EqualTo((ushort)(chunkSequence1 + 1)),
                    "MessageSequenceNumber of the next batch");
                Assert.That(dsmSequence2, Is.EqualTo((ushort)(dsmSequence1!.Value + 1)));
            }
            ushort?[] groupSequence = batch1.Concat(batch2).Select(c => c.SequenceNumber).ToArray();
            for (int i = 1; i < groupSequence.Length; i++)
            {
                Assert.That(groupSequence[i], Is.EqualTo((ushort)(groupSequence[i - 1]!.Value + 1)),
                    "Every chunk NetworkMessage has its own GroupHeader SequenceNumber.");
            }
        }

        [Test]
        [Property("Compliance", Cu + "008")]
        public async Task TotalSizeOfChunkedDataAsync(
            [Values(MessageSecurityMode.None, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            await using CttUadpPublisherHarness harness = await StartAsync(mode);
            List<UadpDissectedMessage> chunks = Dissect(await harness.CollectAsync(1), harness);

            foreach (IGrouping<ushort?, UadpDissectedMessage> writer in chunks.GroupBy(c => c.ChunkDataSetWriterId))
            {
                int dataSetMessageSize = 5 + RawSize(harness, writer.Key!.Value);
                Assert.That(writer.Sum(c => c.ChunkData.Length), Is.EqualTo(writer.First().ChunkTotalSize),
                    "The ChunkData of all chunks add up to TotalSize.");
                Assert.That(writer.First().ChunkTotalSize, Is.EqualTo(dataSetMessageSize),
                    "TotalSize is the size of the DataSetMessage.");
            }
        }

        [Test]
        [Property("Compliance", Cu + "009")]
        public async Task ChunkOffsetAsync()
        {
            await using CttUadpPublisherHarness harness = await StartAsync();
            List<UadpDissectedMessage> chunks = Dissect(await harness.CollectAsync(1));

            foreach (IGrouping<ushort?, UadpDissectedMessage> writer in chunks.GroupBy(c => c.ChunkDataSetWriterId))
            {
                UadpDissectedMessage[] ordered = writer.ToArray();
                uint expectedOffset = 0;
                for (int i = 0; i < ordered.Length; i++)
                {
                    Assert.That(ordered[i].ChunkOffset, Is.EqualTo(expectedOffset),
                        "ChunkOffset is the position of the ChunkData in the DataSetMessage.");
                    if (i < ordered.Length - 1)
                    {
                        Assert.That(ordered[i].ChunkData, Has.Length.EqualTo(ordered[0].ChunkData.Length),
                            "All chunks but the last have the same size.");
                    }
                    expectedOffset += (uint)ordered[i].ChunkData.Length;
                }
            }
        }

        [Test]
        [Property("Compliance", Cu + "010")]
        public async Task StatusCodeAsync()
        {
            await using CttUadpPublisherHarness harness = await StartAsync();
            Dictionary<ushort, byte[]> reassembled = Reassemble(Dissect(await harness.CollectAsync(1)));

            foreach (KeyValuePair<ushort, byte[]> entry in reassembled)
            {
                UadpDissectedDataSetMessage message =
                    UadpFrameDissector.SplitFixedPayload(entry.Value, 0, [RawSize(harness, entry.Key)])[0];
                Assert.That(message.Status, Is.Not.Null, "Status must be present.");
                var statusCode = new StatusCode((uint)message.Status!.Value << 16);
                Assert.That(StatusCode.LookupUtf8SymbolicId(statusCode.Code), Is.Not.Null,
                    "Status must be the high-order bits of a defined StatusCode.");
                Assert.That(StatusCode.IsGood(statusCode), Is.True);
            }
        }

        private static Task<CttUadpPublisherHarness> StartAsync(MessageSecurityMode mode = MessageSecurityMode.None)
        {
            return CttUadpPublisherHarness.StartAsync(new()
            {
                MaxNetworkMessageSize = mode == MessageSecurityMode.None
                    ? ChunkingMaxNetworkMessageSize
                    : SecuredChunkingMaxNetworkMessageSize,
                SecurityMode = mode,
                DataSetNames = s_chunkedDataSets
            });
        }

        private static async Task<IReadOnlyList<UadpDissectedMessage>> CollectChunksAsync(int cycles)
        {
            await using CttUadpPublisherHarness harness = await StartAsync();
            return Dissect(await harness.CollectAsync(cycles));
        }

        private static List<UadpDissectedMessage> Dissect(
            IReadOnlyList<byte[]> frames,
            CttUadpPublisherHarness? harness = null)
        {
            Assert.That(frames, Is.Not.Empty, "The publisher sent no NetworkMessage.");
            var messages = new List<UadpDissectedMessage>();
            foreach (byte[] frame in frames)
            {
                UadpDissectedMessage message = UadpFrameDissector.Dissect(frame);
                Assert.That(message.ChunkMessage, Is.True, "Only chunk NetworkMessages are expected.");
                if (message.Encrypted)
                {
                    byte[] plain = CttUadpWireFormat.DecryptPayload(message, harness!.EncryptingKey, harness.KeyNonce);
                    message = UadpFrameDissector.WithChunkPayload(message, plain);
                }
                messages.Add(message);
            }
            return messages;
        }

        private static Dictionary<ushort, byte[]> Reassemble(IReadOnlyList<UadpDissectedMessage> chunks)
        {
            var result = new Dictionary<ushort, byte[]>();
            foreach (IGrouping<ushort?, UadpDissectedMessage> writer in chunks.GroupBy(c => c.ChunkDataSetWriterId))
            {
                Assert.That(writer.Key, Is.Not.Null, "Chunk without DataSetWriterId.");
                byte[] buffer = new byte[writer.First().ChunkTotalSize];
                foreach (UadpDissectedMessage chunk in writer)
                {
                    Array.Copy(chunk.ChunkData, 0, buffer, chunk.ChunkOffset, chunk.ChunkData.Length);
                }
                result[writer.Key!.Value] = buffer;
            }
            return result;
        }

        private static int RawSize(CttUadpPublisherHarness harness, ushort writerId)
        {
            return harness.DataSets[writerId - 1].RawSize;
        }
    }
}
