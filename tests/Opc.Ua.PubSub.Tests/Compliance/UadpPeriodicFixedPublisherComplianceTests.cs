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
    /// The checks of the CTT conformance unit "PubSub Publisher UADP Periodic
    /// Fixed Settings" (test suite 3335), run against a publisher configured
    /// exactly as the CTT configures a server under test: UADP-Periodic-Fixed
    /// header layout, eleven RawData DataSets, PublisherId 32020, WriterGroupId
    /// 1, DataSetOrdering AscendingWriterId. Each test dissects the frames the
    /// publisher sends byte by byte (OPC 10000-14 Annex A.2.4, §7.2.4.4).
    /// </summary>
    [TestFixture]
    [Category("Compliance")]
    [TestSpec("A.2.4", Summary = "UADP periodic fixed header layout")]
    [TestSpec("7.2.4.4", Summary = "UADP NetworkMessage")]
    public sealed class UadpPeriodicFixedPublisherComplianceTests
    {
        private const string Cu = "PubSub Publisher UADP Periodic Fixed Settings | ";

        [Test]
        [Property("Compliance", Cu + "001")]
        public async Task NetworkMessageHeaderFlagsAsync(
            [Values(BuiltInType.UInt16, BuiltInType.UInt64)] BuiltInType publisherIdType)
        {
            UadpDissectedMessage message = (await CollectAsync(new() { PublisherIdType = publisherIdType }, 1))[0];

            Assert.That(message.UadpVersion, Is.EqualTo(1), "UADPVersion must be 0001.");
            Assert.Multiple(() =>
            {
                Assert.That(message.PublisherIdFlag, Is.True, "PublisherId flag");
                Assert.That(message.GroupHeaderFlag, Is.True, "GroupHeader flag");
                Assert.That(message.PayloadHeaderFlag, Is.False, "PayloadHeader flag");
                Assert.That(message.ExtendedFlags1Flag, Is.True, "ExtendedFlags1 flag");
                Assert.That(message.PublisherIdType, Is.EqualTo(publisherIdType == BuiltInType.UInt16 ? 1 : 3),
                    "PublisherId type must be 001 (UInt16) or 011 (UInt64).");
                Assert.That(message.DataSetClassIdFlag, Is.False, "DataSetClassId flag");
                Assert.That(message.SecurityFlag, Is.False, "Security flag");
                Assert.That(message.TimestampFlag, Is.False, "Timestamp flag");
                Assert.That(message.PicoSecondsFlag, Is.False, "PicoSeconds flag");
                Assert.That(message.ExtendedFlags2Flag, Is.False, "ExtendedFlags2 flag");
            });
        }

        [Test]
        [Property("Compliance", Cu + "002")]
        public async Task GroupHeaderFlagsAsync()
        {
            UadpDissectedMessage message = (await CollectAsync(new(), 1))[0];

            Assert.That(message.GroupHeaderFlag, Is.True);
            Assert.That(message.GroupFlags, Is.EqualTo(0x0F),
                "WriterGroupId, GroupVersion, NetworkMessageNumber and SequenceNumber flags must be set.");
        }

        [Test]
        [Property("Compliance", Cu + "003")]
        public async Task DataSetMessageHeaderAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(new());
            UadpDissectedMessage message = Dissect(await harness.CollectAsync(1))[0];
            UadpDissectedDataSetMessage dsm = SplitDataSetMessages(harness, message)[0];

            Assert.Multiple(() =>
            {
                Assert.That(dsm.Valid, Is.True, "DataSetMessage valid flag");
                Assert.That(dsm.FieldEncoding, Is.EqualTo(1), "FieldEncoding must be 01 (RawData).");
                Assert.That(dsm.SequenceNumberFlag, Is.True, "DataSetMessageSequenceNumber flag");
                Assert.That(dsm.StatusFlag, Is.True, "Status flag");
                Assert.That(dsm.MajorVersionFlag, Is.False, "ConfigurationVersionMajorVersion flag");
                Assert.That(dsm.MinorVersionFlag, Is.False, "ConfigurationVersionMinorVersion flag");
                Assert.That(dsm.DataSetFlags2Flag, Is.False, "DataSetFlags2 flag");
            });
        }

        [Test]
        [Property("Compliance", Cu + "004")]
        public async Task SecurityHeaderAsync(
            [Values(MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            await using CttUadpPublisherHarness harness =
                await CttUadpPublisherHarness.StartAsync(new() { SecurityMode = mode });
            // The CTT checks the first, the last and a middle message of a collection.
            IReadOnlyList<UadpDissectedMessage> messages = Dissect(await harness.CollectAsync(10));

            foreach (UadpDissectedMessage message in new[] { messages[0], messages[5], messages[^1] })
            {
                Assert.That(message.SecurityFlag, Is.True, "ExtendedFlags1 Security flag");
                Assert.Multiple(() =>
                {
                    Assert.That(message.Signed, Is.True, "NetworkMessage Signed flag");
                    Assert.That(message.Encrypted, Is.EqualTo(mode == MessageSecurityMode.SignAndEncrypt),
                        "NetworkMessage Encrypted flag");
                    Assert.That(message.SecurityFooterFlag, Is.False, "SecurityFooter flag");
                    Assert.That(message.ForceKeyReset, Is.False, "Force key reset flag");
                    if (message.Encrypted)
                    {
                        Assert.That(message.NonceLength, Is.EqualTo(8), "Nonce length");
                    }
                });
            }
        }

        [Test]
        [Property("Compliance", Cu + "005")]
        public async Task HeaderAndFrameLengthsAsync(
            [Values(BuiltInType.UInt16, BuiltInType.UInt64)] BuiltInType publisherIdType)
        {
            await using CttUadpPublisherHarness harness =
                await CttUadpPublisherHarness.StartAsync(new() { PublisherIdType = publisherIdType });
            byte[] frame = (await harness.CollectAsync(1))[0];
            UadpDissectedMessage message = UadpFrameDissector.Dissect(frame);
            List<UadpDissectedDataSetMessage> dataSetMessages = SplitDataSetMessages(harness, message);

            Assert.Multiple(() =>
            {
                Assert.That(message.NetworkMessageHeaderSize, Is.EqualTo(publisherIdType == BuiltInType.UInt16 ? 4 : 10),
                    "NetworkMessageHeader length");
                Assert.That(message.GroupHeaderSize, Is.EqualTo(11), "GroupHeader length");
                Assert.That(dataSetMessages.Select(d => d.HeaderSize), Is.All.EqualTo(5), "DataSetMessageHeader length");
                Assert.That(frame, Has.Length.EqualTo(
                    message.NetworkMessageHeaderSize +
                    message.GroupHeaderSize +
                    harness.DataSets.Sum(d => 5 + d.RawSize)), "Frame length");
            });
        }

        [Test]
        [Property("Compliance", Cu + "006")]
        public async Task NetworkMessageNumberAsync()
        {
            UadpDissectedMessage message = (await CollectAsync(new(), 1))[0];
            Assert.That(message.NetworkMessageNumber, Is.EqualTo(1));
        }

        [Test]
        [Property("Compliance", Cu + "007")]
        public async Task SignatureAsync(
            [Values(MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            await using CttUadpPublisherHarness harness =
                await CttUadpPublisherHarness.StartAsync(new() { SecurityMode = mode });
            IReadOnlyList<byte[]> frames = await harness.CollectAsync(3);

            Assert.That(frames, Is.Not.Empty);
            foreach (byte[] frame in frames)
            {
                Assert.That(UadpFrameDissector.Dissect(frame).Signed, Is.True);
                Assert.That(CttUadpWireFormat.VerifySignature(frame, harness.SigningKey), Is.True,
                    "HMAC-SHA256 over the NetworkMessage with the SigningKey of the SecurityGroup must match.");
                byte[] tampered = (byte[])frame.Clone();
                tampered[^40] ^= 0x01;
                Assert.That(CttUadpWireFormat.VerifySignature(tampered, harness.SigningKey), Is.False);
            }
        }

        [Test]
        [Property("Compliance", Cu + "008")]
        public async Task EncryptionAsync()
        {
            await using CttUadpPublisherHarness harness =
                await CttUadpPublisherHarness.StartAsync(new() { SecurityMode = MessageSecurityMode.SignAndEncrypt });
            IReadOnlyList<UadpDissectedMessage> messages = Dissect(await harness.CollectAsync(10));
            byte[] expectedPlain = harness.DataSets
                .SelectMany(d => ExpectedDataSetMessageBody(d))
                .ToArray();

            foreach (UadpDissectedMessage message in new[] { messages[0], messages[5], messages[^1] })
            {
                Assert.That(message.Encrypted, Is.True);
                byte[] plain = CttUadpWireFormat.DecryptPayload(message, harness.EncryptingKey, harness.KeyNonce);
                Assert.That(message.Payload.ToArray(), Is.Not.EqualTo(plain), "Raw and decrypted payload must differ.");
                List<UadpDissectedDataSetMessage> dataSetMessages =
                    UadpFrameDissector.SplitFixedPayload(plain, message.PayloadOffset, RawSizes(harness));
                Assert.That(dataSetMessages, Has.Count.EqualTo(harness.DataSets.Count));
                for (int i = 0; i < dataSetMessages.Count; i++)
                {
                    Assert.That(dataSetMessages[i].Data, Is.EqualTo(ExpectedRawData(harness.DataSets[i])),
                        $"Decrypted MessageData of DataSet {harness.DataSets[i].Name}");
                }
                Assert.That(plain, Has.Length.EqualTo(expectedPlain.Length));
            }
        }

        [Test]
        [Property("Compliance", Cu + "009")]
        public async Task DataSetMessageStatusAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(new());
            UadpDissectedMessage message = Dissect(await harness.CollectAsync(1))[0];

            foreach (UadpDissectedDataSetMessage dsm in SplitDataSetMessages(harness, message))
            {
                Assert.That(dsm.Status, Is.Not.Null, "Status must be present.");
                // The Status field is the high 16 bits of a StatusCode (§7.2.4.5.4).
                var statusCode = new StatusCode((uint)dsm.Status!.Value << 16);
                Assert.That(StatusCode.LookupUtf8SymbolicId(statusCode.Code), Is.Not.Null,
                    "Status must be the high-order bits of a defined StatusCode.");
                Assert.That(StatusCode.IsGood(statusCode), Is.True, "All published values are Good.");
            }
        }

        [Test]
        [Property("Compliance", Cu + "010")]
        public async Task StaticHeaderFieldsAsync()
        {
            IReadOnlyList<UadpDissectedMessage> messages = await CollectAsync(new(), 10);
            UadpDissectedMessage first = messages[0];

            Assert.That(messages, Has.Count.GreaterThanOrEqualTo(5));
            foreach (UadpDissectedMessage message in messages)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(message.UadpVersionFlags, Is.EqualTo(first.UadpVersionFlags), "UADPVersion/Flags");
                    Assert.That(message.ExtendedFlags1, Is.EqualTo(first.ExtendedFlags1), "ExtendedFlags1");
                    Assert.That(message.PublisherId, Is.EqualTo(first.PublisherId), "PublisherId");
                    Assert.That(message.GroupFlags, Is.EqualTo(first.GroupFlags), "GroupFlags");
                    Assert.That(message.WriterGroupId, Is.EqualTo(first.WriterGroupId), "WriterGroupId");
                    Assert.That(message.GroupVersion, Is.EqualTo(first.GroupVersion), "GroupVersion");
                    Assert.That(message.NetworkMessageNumber, Is.EqualTo(first.NetworkMessageNumber),
                        "NetworkMessageNumber");
                });
            }
            Assert.That(first.GroupVersion, Is.EqualTo(CttUadpPublisherHarness.GroupVersion));
        }

        [Test]
        [Property("Compliance", Cu + "011")]
        public async Task NumberOfDataSetMessagesAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(new());
            IReadOnlyList<UadpDissectedMessage> messages = Dissect(await harness.CollectAsync(10));

            Assert.That(messages, Has.Count.EqualTo(10));
            Assert.That(messages.Select(m => SplitDataSetMessages(harness, m).Count),
                Is.All.EqualTo(harness.DataSets.Count));
        }

        [Test]
        [Property("Compliance", Cu + "012")]
        public async Task DataSetMessageSequenceAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(new());
            IReadOnlyList<UadpDissectedMessage> messages = Dissect(await harness.CollectAsync(10));
            List<UadpDissectedDataSetMessage> first = SplitDataSetMessages(harness, messages[0]);

            foreach (UadpDissectedMessage message in messages)
            {
                List<UadpDissectedDataSetMessage> current = SplitDataSetMessages(harness, message);
                Assert.That(current, Has.Count.EqualTo(first.Count));
                for (int j = 0; j < first.Count; j++)
                {
                    Assert.That(current[j].Data, Is.EqualTo(first[j].Data),
                        "Static values must give the same MessageData in every NetworkMessage.");
                }
            }
        }

        [Test]
        [Property("Compliance", Cu + "013")]
        public async Task DataSetMessageLayoutAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(new());

            IReadOnlyList<UadpDissectedMessage> before = Dissect(await harness.CollectAsync(5));
            byte[][] expectedBefore = harness.DataSets.Select(ExpectedRawData).ToArray();
            foreach (CttTestDataSet dataSet in harness.DataSets)
            {
                dataSet.Increment();
            }
            IReadOnlyList<UadpDissectedMessage> after = Dissect(await harness.CollectAsync(5));
            byte[][] expectedAfter = harness.DataSets.Select(ExpectedRawData).ToArray();

            Assert.That(expectedAfter, Is.Not.EqualTo(expectedBefore));
            for (int i = 0; i < 5; i++)
            {
                List<UadpDissectedDataSetMessage> b = SplitDataSetMessages(harness, before[i]);
                List<UadpDissectedDataSetMessage> a = SplitDataSetMessages(harness, after[i]);
                Assert.That(a, Has.Count.EqualTo(b.Count));
                Assert.That(b, Has.Count.EqualTo(harness.DataSets.Count));
                for (int j = 0; j < b.Count; j++)
                {
                    Assert.That(b[j].Data, Is.EqualTo(expectedBefore[j]), $"Message {i}, DataSet {j} before the change");
                    Assert.That(a[j].Data, Is.EqualTo(expectedAfter[j]), $"Message {i}, DataSet {j} after the change");
                }
            }
        }

        [Test]
        [Property("Compliance", Cu + "014")]
        public async Task SequenceNumberOrderAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(new());
            IReadOnlyList<UadpDissectedMessage> messages = Dissect(await harness.CollectAsync(10));

            for (int i = 1; i < messages.Count; i++)
            {
                Assert.That(messages[i].SequenceNumber, Is.EqualTo((ushort)(messages[i - 1].SequenceNumber!.Value + 1)),
                    "GroupHeader.SequenceNumber must increase by one.");
            }
            for (int w = 0; w < harness.DataSets.Count; w++)
            {
                ushort?[] dsmSequence = messages.Select(m => SplitDataSetMessages(harness, m)[w].SequenceNumber).ToArray();
                for (int i = 1; i < dsmSequence.Length; i++)
                {
                    Assert.That(dsmSequence[i], Is.EqualTo((ushort)(dsmSequence[i - 1]!.Value + 1)),
                        "DataSetMessageSequenceNumber must increase by one.");
                }
            }
        }

        [Test]
        [Property("Compliance", Cu + "015")]
        [CancelAfter(120_000)]
        public async Task SequenceNumberRollOverAsync()
        {
            // At 100 ms the roll-over takes 1.8 hours of wall clock; the
            // harness drives the 65,537 publishing cycles directly.
            await using CttUadpPublisherHarness harness =
                await CttUadpPublisherHarness.StartAsync(new() { DataSetCount = 1 });
            IReadOnlyList<UadpDissectedMessage> messages = Dissect(await harness.CollectAsync(65_537, keepLast: 4));

            ushort?[] numbers = messages.Select(m => m.SequenceNumber).ToArray();
            Assert.That(numbers, Is.EqualTo(new ushort?[] { 65_534, 65_535, 0, 1 }),
                "The SequenceNumber after 65535 must roll over to 0.");
        }

        [Test]
        [Property("Compliance", Cu + "016")]
        public async Task WriterGroupIdAsync()
        {
            UadpDissectedMessage message = (await CollectAsync(new(), 1))[0];
            Assert.That(message.WriterGroupId, Is.EqualTo(CttUadpPublisherHarness.WriterGroupId));
        }

        [Test]
        [Property("Compliance", Cu + "017")]
        public async Task PublisherIdAsync(
            [Values(BuiltInType.UInt16, BuiltInType.UInt64)] BuiltInType publisherIdType)
        {
            UadpDissectedMessage message = (await CollectAsync(new() { PublisherIdType = publisherIdType }, 1))[0];
            Assert.That(message.PublisherId, Is.EqualTo(CttUadpPublisherHarness.PublisherIdValue));
        }

        [Test]
        [Property("Compliance", Cu + "018")]
        public async Task DataSetMessageFieldsAsync()
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(new());
            UadpDissectedMessage message = Dissect(await harness.CollectAsync(1))[0];
            List<UadpDissectedDataSetMessage> dataSetMessages = SplitDataSetMessages(harness, message);

            Assert.That(dataSetMessages, Has.Count.EqualTo(harness.DataSets.Count),
                "One DataSetMessage per DataSetReader of the subscriber configuration.");
            for (int i = 0; i < dataSetMessages.Count; i++)
            {
                CttTestDataSet dataSet = harness.DataSets[i];
                List<(BuiltInType Type, Variant Value)> fields =
                    CttUadpWireFormat.DecodeRawData(dataSet.MetaData, dataSetMessages[i].Data);
                Assert.That(fields.Select(f => f.Type), Is.EqualTo(dataSet.Fields.Select(f => f.Type)),
                    $"Field types of DataSet {dataSet.Name}");
                Variant[] values = dataSet.CurrentValues();
                for (int f = 0; f < fields.Count; f++)
                {
                    Assert.That(fields[f].Value, Is.EqualTo(values[f]),
                        $"Value of field {dataSet.Fields[f].Name} of DataSet {dataSet.Name}");
                }
            }
        }

        [Test]
        [Property("Compliance", Cu + "019")]
        public async Task SecurityTokenIdAsync(
            [Values(MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            IReadOnlyList<UadpDissectedMessage> messages = await CollectAsync(new() { SecurityMode = mode }, 3);
            Assert.That(messages.Select(m => m.SecurityTokenId), Is.All.EqualTo(CttUadpPublisherHarness.SecurityTokenId));
        }

        /// <summary>
        /// The DataSetMessages start at the DataSetOffset the CTT configured for
        /// each DataSetWriter: the fixed layout a periodic-fixed subscriber relies on.
        /// </summary>
        [Test]
        [Property("Compliance", Cu + "013")]
        public async Task DataSetMessagesStartAtTheConfiguredDataSetOffsetAsync(
            [Values(MessageSecurityMode.None, MessageSecurityMode.SignAndEncrypt)] MessageSecurityMode mode)
        {
            await using CttUadpPublisherHarness harness =
                await CttUadpPublisherHarness.StartAsync(new() { SecurityMode = mode });
            UadpDissectedMessage message = Dissect(await harness.CollectAsync(1))[0];
            List<UadpDissectedDataSetMessage> dataSetMessages = SplitDataSetMessages(harness, message);

            ushort[] configured = harness.WriterGroupConfiguration.DataSetWriters.ToArray()!
                .Select(w => CttUadpPublisherHarness.UadpSettings(w).DataSetOffset)
                .ToArray();
            Assert.That(dataSetMessages.Select(d => d.Offset), Is.EqualTo(configured.Select(o => (int)o)));
        }

        internal static async Task<IReadOnlyList<UadpDissectedMessage>> CollectAsync(
            CttUadpPublisherOptions options,
            int cycles)
        {
            await using CttUadpPublisherHarness harness = await CttUadpPublisherHarness.StartAsync(options);
            return Dissect(await harness.CollectAsync(cycles));
        }

        internal static IReadOnlyList<UadpDissectedMessage> Dissect(IReadOnlyList<byte[]> frames)
        {
            return frames.Select(UadpFrameDissector.Dissect).ToList();
        }

        internal static int[] RawSizes(CttUadpPublisherHarness harness)
        {
            return harness.DataSets.Select(d => d.RawSize).ToArray();
        }

        internal static List<UadpDissectedDataSetMessage> SplitDataSetMessages(
            CttUadpPublisherHarness harness,
            UadpDissectedMessage message)
        {
            byte[] payload = message.Encrypted
                ? CttUadpWireFormat.DecryptPayload(message, harness.EncryptingKey, harness.KeyNonce)
                : message.Payload.ToArray();
            return UadpFrameDissector.SplitFixedPayload(payload, message.PayloadOffset, RawSizes(harness));
        }

        internal static byte[] ExpectedRawData(CttTestDataSet dataSet)
        {
            return CttUadpWireFormat.EncodeRawData(dataSet, dataSet.CurrentValues());
        }

        private static IEnumerable<byte> ExpectedDataSetMessageBody(CttTestDataSet dataSet)
        {
            // 5 header bytes (flags, sequence number, status) + RawData.
            return new byte[5].Concat(ExpectedRawData(dataSet));
        }
    }
}
