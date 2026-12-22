// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Tests.Compliance
{
    /// <summary>
    /// The checks of the CTT conformance unit "PubSub Publisher UADP Defined
    /// Ordering" (test suite 3335): the publisher runs the CTT periodic-fixed
    /// configuration once with DataSetOrdering AscendingWriterId and three
    /// DataSetMessages per NetworkMessage (the writers carry the
    /// NetworkMessageNumber and DataSetOffset the CTT computes) and once with
    /// AscendingWriterIdSingle (OPC 10000-14 §6.3.1.1.3, §6.3.1.3.4). The
    /// writers are configured in descending DataSetWriterId order, so the
    /// order on the wire is the publisher's doing.
    /// </summary>
    [TestFixture]
    [Category("Compliance")]
    [TestSpec("6.3.1.1.3", Summary = "DataSetOrdering")]
    [TestSpec("6.3.1.3.4", Summary = "UADP DataSetWriter NetworkMessageNumber and DataSetOffset")]
    public sealed class UadpDefinedOrderingPublisherComplianceTests
    {
        private const string Cu = "PubSub Publisher UADP Defined Ordering | ";
        private const int MaxDataSetMessagesPerNetworkMessage = 3;

        [Test]
        [Property("Compliance", Cu + "001")]
        public async Task FieldEncodingAndSizesAsync()
        {
            await using CttUadpPublisherHarness harness = await StartAscendingWriterIdAsync();
            IReadOnlyList<UadpDissectedMessage> messages =
                UadpPeriodicFixedPublisherComplianceTests.Dissect(await harness.CollectAsync(5));

            var dataSetMessages = new List<UadpDissectedDataSetMessage>();
            foreach (IGrouping<ushort?, UadpDissectedMessage> number in messages.GroupBy(m => m.NetworkMessageNumber))
            {
                UadpDissectedMessage[] individual = number.ToArray();
                Assert.That(individual, Has.Length.EqualTo(5), $"NetworkMessage {number.Key} in every cycle");
                List<UadpDissectedDataSetMessage> first = Split(harness, individual[0]);
                foreach (UadpDissectedMessage message in individual)
                {
                    Assert.That(message.Raw, Has.Length.EqualTo(individual[0].Raw.Length),
                        $"Size of the individual NetworkMessage {number.Key}");
                    List<UadpDissectedDataSetMessage> current = Split(harness, message);
                    Assert.That(current.Select(d => d.FrameSize), Is.EqualTo(first.Select(d => d.FrameSize)),
                        $"DataSetMessage sizes in NetworkMessage {number.Key}");
                    dataSetMessages.AddRange(current);
                }
            }
            Assert.That(dataSetMessages.Select(d => d.FieldEncoding), Is.All.EqualTo(1),
                "Every DataSetMessage has the FieldEncoding of the first one (RawData).");
        }

        [Test]
        [Property("Compliance", Cu + "002")]
        public async Task AscendingWriterIdOrderAsync()
        {
            await using CttUadpPublisherHarness harness = await StartAscendingWriterIdAsync();
            IReadOnlyList<UadpDissectedMessage> messages =
                UadpPeriodicFixedPublisherComplianceTests.Dissect(await harness.CollectAsync(3));

            int perCycle = (harness.DataSets.Count + MaxDataSetMessagesPerNetworkMessage - 1) /
                MaxDataSetMessagesPerNetworkMessage;
            Assert.That(messages, Has.Count.EqualTo(3 * perCycle));
            var writerIds = new List<ushort>();
            for (int i = 0; i < messages.Count; i++)
            {
                UadpDissectedMessage message = messages[i];
                Assert.That(message.NetworkMessageNumber, Is.EqualTo((i % perCycle) + 1),
                    "NetworkMessages follow the NetworkMessageNumber of their writers.");
                writerIds.AddRange(IdentifyWriters(harness, message));
            }
            int count = harness.DataSets.Count;
            for (int i = 1; i < writerIds.Count; i++)
            {
                bool wrap = writerIds[i] == 1 && writerIds[i - 1] == count;
                Assert.That(writerIds[i] > writerIds[i - 1] || wrap, Is.True,
                    $"DataSetWriterIds are not ordered: [{string.Join(", ", writerIds)}]");
            }
        }

        [Test]
        [Property("Compliance", Cu + "003")]
        public async Task AscendingWriterIdSingleOrderAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(new()
            {
                DataSetOrdering = DataSetOrderingType.AscendingWriterIdSingle,
                ReverseWriterOrder = true
            });
            IReadOnlyList<UadpDissectedMessage> messages =
                UadpPeriodicFixedPublisherComplianceTests.Dissect(await harness.CollectAsync(2));

            int count = harness.DataSets.Count;
            Assert.That(messages, Has.Count.EqualTo(2 * count), "One NetworkMessage per DataSetMessage.");
            var writerIds = new List<ushort>();
            for (int i = 0; i < messages.Count; i++)
            {
                Assert.That(messages[i].NetworkMessageNumber, Is.EqualTo((i % count) + 1));
                List<ushort> ids = IdentifyWriters(harness, messages[i]);
                Assert.That(ids, Has.Count.EqualTo(1), "Every NetworkMessage contains only one DataSetMessage.");
                writerIds.AddRange(ids);
            }
            Assert.That(writerIds, Is.EqualTo(
                Enumerable.Range(1, count).Concat(Enumerable.Range(1, count)).Select(i => (ushort)i)));
        }

        private static Task<CttUadpPublisherHarness> StartAscendingWriterIdAsync()
        {
            return CttUadpPublisherHarness.StartAsync(new()
            {
                DataSetOrdering = DataSetOrderingType.AscendingWriterId,
                MaxDataSetMessagesPerNetworkMessage = MaxDataSetMessagesPerNetworkMessage,
                ReverseWriterOrder = true
            });
        }

        /// <summary>
        /// The writers the subscriber configuration expects in a NetworkMessage:
        /// those with its NetworkMessageNumber, at their DataSetOffset.
        /// </summary>
        private static List<UadpDataSetWriterMessageDataType> ExpectedWriters(
            CttUadpPublisherHarness harness,
            UadpDissectedMessage message,
            out List<ushort> writerIds)
        {
            var writers = harness.WriterGroupConfiguration.DataSetWriters.ToArray()!
                .Select(w => (w.DataSetWriterId, Settings: CttUadpPublisherHarness.UadpSettings(w)))
                .Where(w => w.Settings.NetworkMessageNumber == message.NetworkMessageNumber)
                .OrderBy(w => w.Settings.DataSetOffset)
                .ToList();
            writerIds = writers.ConvertAll(w => w.DataSetWriterId);
            return writers.ConvertAll(w => w.Settings);
        }

        private static List<UadpDissectedDataSetMessage> Split(CttUadpPublisherHarness harness, UadpDissectedMessage message)
        {
            ExpectedWriters(harness, message, out List<ushort> writerIds);
            return UadpFrameDissector.SplitFixedPayload(
                message.Payload,
                message.PayloadOffset,
                writerIds.Select(id => harness.DataSets[id - 1].RawSize).ToArray());
        }

        /// <summary>
        /// Identifies the writer of every DataSetMessage of a NetworkMessage by
        /// its DataSetOffset and by its content (the CTT guesses it from the
        /// field types).
        /// </summary>
        private static List<ushort> IdentifyWriters(CttUadpPublisherHarness harness, UadpDissectedMessage message)
        {
            List<UadpDataSetWriterMessageDataType> expected = ExpectedWriters(harness, message, out List<ushort> writerIds);
            List<UadpDissectedDataSetMessage> dataSetMessages = Split(harness, message);
            Assert.That(dataSetMessages, Has.Count.EqualTo(writerIds.Count),
                $"DataSetMessages in NetworkMessage {message.NetworkMessageNumber}");
            for (int i = 0; i < dataSetMessages.Count; i++)
            {
                CttTestDataSet dataSet = harness.DataSets[writerIds[i] - 1];
                Assert.That(dataSetMessages[i].Offset, Is.EqualTo(expected[i].DataSetOffset),
                    $"DataSetOffset of writer {writerIds[i]}");
                Assert.That(dataSetMessages[i].Data,
                    Is.EqualTo(UadpPeriodicFixedPublisherComplianceTests.ExpectedRawData(dataSet)),
                    $"Content at the DataSetOffset of writer {writerIds[i]} ({dataSet.Name})");
            }
            return writerIds;
        }
    }
}
