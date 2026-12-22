// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Client.PubSub;
using DecodedFrame = Opc.Ua.OpenUsd.Client.PubSub.OpenUsdReceiveLedger.Frame;
using static Opc.Ua.OpenUsd.Client.PubSub.OpenUsdReceiveLedger;

namespace Opc.Ua.OpenUsd.Tests.PubSub
{
    /// <summary>
    /// Exercises the pinned cyclic receive ledger using decoded facts, not wire or Stage substitutes.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class OpenUsdCyclicReceiveLedgerTests
    {
        [Test]
        public void FailedAncestryAndOtherGenerationsOrWritersDoNotChangeAcceptedState()
        {
            var clock = new ManualClock();
            var admission = new Admission(s_publisher, k_writer, 2);
            var replacement = new Admission(s_publisher, k_writer, 2);
            OpenUsdReceiveLedger ledger = CreateLedger(clock, admission);
            Accept(ledger, admission, Key(8));

            clock.Advance(100);
            DecodedFrame next = Delta(9);
            AssertRejected(ledger, null, next, Outcome.NotAdmitted);
            AssertRejected(ledger, replacement, next, Outcome.NotAdmitted);
            AssertRejected(ledger, admission, next with { WriterId = k_writer + 1 }, Outcome.NotAdmitted);
            AssertRejected(ledger, admission, next with { PublisherId = new Variant(42U) }, Outcome.NotAdmitted);
            Assert.That(ledger.HasBaseline, Is.True);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(8U));
            Assert.That(ledger.LastAcceptedTimestamp, Is.Zero);
            Assert.That(Accept(ledger, admission, next).Gap, Is.False);

            OpenUsdReceiveLedger newLedger = CreateLedger(clock, replacement);
            AssertRejected(newLedger, admission, next, Outcome.NotAdmitted);
            Receipt receipt = Accept(newLedger, replacement, Delta(0));
            Assert.That(receipt.Admission, Is.SameAs(replacement));
            Assert.That(receipt.HasBaseline, Is.False);
            Assert.That(newLedger.LastDataSequence, Is.Zero);
        }

        [Test]
        public void IncompatibleDecodedFactsDoNotConsumeSequenceOrReceipt()
        {
            var clock = new ManualClock();
            var admission = new Admission(s_publisher, k_writer, 2);
            OpenUsdReceiveLedger ledger = CreateLedger(clock, admission);
            Accept(ledger, admission, Key(4));
            clock.Advance(10);

            foreach (DecodedFrame incompatible in new[]
                {
                    Key(5) with { Fields = [Value(0, 100.0)] },
                    Delta(5) with { Fields = [] },
                    Delta(5) with { Fields = [Value(2, 100.0)] },
                    Delta(5) with { Fields = [Value(0, 100.0), Value(0, 200.0)] },
                    Delta(5) with { Fields = [Value(1, 100.0), Value(0, 200.0)] },
                    Delta(5) with { Kind = (FrameKind)99 },
                    Delta(5) with { MessageStatus = StatusCodes.BadOutOfRange },
                    Delta(5) with { Id = string.Empty },
                    KeepAlive(5, "invalid-body") with { Fields = [Value(0, 100.0)] }
                })
            {
                AssertRejected(ledger, admission, incompatible, Outcome.IncompatibleFrame);
            }

            Assert.That(ledger.Accept(admission, Delta(5), 11, out Receipt? future),
                Is.EqualTo(Outcome.IncompatibleFrame));
            Assert.That(future, Is.Null);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(4U));
            Assert.That(ledger.LastAcceptedTimestamp, Is.Zero);
            Assert.That(ledger.HasBaseline, Is.True);
            Assert.That(Accept(ledger, admission, Delta(5)).Gap, Is.False);
        }

        [TestCase(0U, true, false, false)]
        [TestCase(1U, true, false, true)]
        [TestCase(0x3FFFFFFFU, true, false, true)]
        [TestCase(0x40000000U, false, false, false)]
        [TestCase(0xC0000000U, false, false, false)]
        [TestCase(0xC0000001U, false, true, false)]
        [TestCase(0xFFFFFFFEU, false, true, false)]
        [TestCase(0xFFFFFFFFU, false, true, false)]
        public void ComparesStrictUInt32WindowsAcrossRollover(
            uint distance,
            bool accepted,
            bool olderOrEqual,
            bool gap)
        {
            var clock = new ManualClock();
            var admission = new Admission(s_publisher, k_writer, 2);
            OpenUsdReceiveLedger ledger = CreateLedger(clock, admission);
            Accept(ledger, admission, Key(uint.MaxValue));
            clock.Advance(40);

            // With MaxValue last, the gap-adjusted distance is also the candidate's sequence.
            if (accepted)
            {
                Receipt result = Accept(ledger, admission, Delta(distance) with { Source = "/other-source" });
                Assert.That(result.Gap, Is.EqualTo(gap));
                Assert.That(result.HasBaseline, Is.EqualTo(!gap));
                Assert.That(ledger.LastDataSequence, Is.EqualTo(distance));
                Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(40));
            }
            else
            {
                AssertRejected(ledger, admission, Delta(distance),
                    olderOrEqual ? Outcome.OlderOrEqual : Outcome.InvalidSequence);
                Assert.That(ledger.HasBaseline, Is.True);
                Assert.That(ledger.LastDataSequence, Is.EqualTo(uint.MaxValue));
                Assert.That(ledger.LastAcceptedTimestamp, Is.Zero);
            }
        }

        [Test]
        public void AGapDiscardsBaselineAndDeltasNeverReestablishIt()
        {
            var clock = new ManualClock();
            var admission = new Admission(s_publisher, k_writer, 2);
            OpenUsdReceiveLedger ledger = CreateLedger(clock, admission);
            Receipt first = Accept(ledger, admission, Delta(2));
            Assert.That(first.HasBaseline, Is.False);
            Assert.That(first.EligibleFields.Count, Is.EqualTo(1));
            Assert.That(Accept(ledger, admission, Key(3)).HasBaseline, Is.True);

            Receipt gap = Accept(ledger, admission, Delta(6));
            Assert.That(gap.Gap, Is.True);
            Assert.That(gap.HasBaseline, Is.False);
            Assert.That(gap.EligibleFields.Count, Is.EqualTo(1));
            Assert.That(gap.EligibleFields[0].Ordinal, Is.EqualTo(1));
            Assert.That(Accept(ledger, admission, Delta(7)).HasBaseline, Is.False);
            Receipt keyAfterGap = Accept(ledger, admission, Key(10));
            Assert.That(keyAfterGap.Gap, Is.True);
            Assert.That(keyAfterGap.HasBaseline, Is.True);
            Assert.That(keyAfterGap.EligibleFields.Count, Is.EqualTo(2));
        }

        [Test]
        public void KeepAlivePreservesDataCounterAndOnlyAGapBreaksAnExistingBaseline()
        {
            var clock = new ManualClock();
            var admission = new Admission(s_publisher, k_writer, 2);
            OpenUsdReceiveLedger ledger = CreateLedger(clock, admission);
            Assert.That(Accept(ledger, admission, KeepAlive(uint.MaxValue, "before-data")).HasBaseline, Is.False);
            Assert.That(ledger.LastDataSequence, Is.Null);
            Accept(ledger, admission, Key(17));

            clock.Advance(10);
            Receipt noGap = Accept(ledger, admission, KeepAlive(18, "expected"));
            Assert.That(noGap.HasBaseline, Is.True);
            Assert.That(noGap.EligibleFields.Count, Is.Zero);
            Assert.That(noGap.Gap, Is.False);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(17U));

            clock.Advance(15);
            AssertRejected(ledger, admission, KeepAlive(17, "old"), Outcome.OlderOrEqual);
            AssertRejected(ledger, admission, KeepAlive(0x40000012U, "invalid"), Outcome.InvalidSequence);
            AssertRejected(ledger, admission, Delta(17), Outcome.OlderOrEqual);
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(10));
            Receipt gap = Accept(ledger, admission, KeepAlive(20, "ahead"));
            Assert.That(gap.Gap, Is.True);
            Assert.That(gap.HasBaseline, Is.False);
            Assert.That(gap.EligibleFields.Count, Is.Zero);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(17U));
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(25));
            Assert.That(Accept(ledger, admission, Delta(18)).Gap, Is.False);
            Assert.That(ledger.HasBaseline, Is.False);
        }

        [Test]
        public void KeepsExactKeepAliveIdentityForTwoPeriodsWithoutExtendingIt()
        {
            var clock = new ManualClock();
            var admission = new Admission(s_publisher, k_writer, 2);
            OpenUsdReceiveLedger ledger = CreateLedger(clock, admission, 2);
            long beforeRetrieval = ledger.CaptureReceiptTimestamp();
            clock.Advance(20);
            Assert.That(ledger.Accept(admission, KeepAlive(90, "same"), beforeRetrieval, out Receipt? first),
                Is.EqualTo(Outcome.Accepted));
            Assert.That(first!.ReceivedTimestamp, Is.Zero);
            clock.Advance(80);
            DecodedFrame otherSource = KeepAlive(90, "same") with { Source = "/SOURCE" };
            Accept(ledger, admission, otherSource);
            clock.Advance(419);
            AssertRejected(ledger, admission, KeepAlive(91, "same"), Outcome.DuplicateKeepAlive);
            AssertRejected(ledger, admission, KeepAlive(90, "new"), Outcome.KeepAliveCapacityExceeded);
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(100));

            clock.Advance(1);
            Receipt recaptured = Accept(ledger, admission, KeepAlive(91, "same"));
            Assert.That(recaptured.ReceivedTimestamp, Is.EqualTo(520));
            AssertRejected(ledger, admission, otherSource, Outcome.DuplicateKeepAlive);
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(520));
            Assert.That(ledger.LastDataSequence, Is.Null);
        }

        [Test]
        public void TimeoutResetsOnlyTheExpiredPartitionAndNextDataIgnoresKeepAliveSequence()
        {
            var clock = new ManualClock();
            var admission = new Admission(s_publisher, k_writer, 2);
            var another = new Admission(s_publisher, k_writer, 2);
            OpenUsdReceiveLedger ledger = CreateLedger(clock, admission);
            OpenUsdReceiveLedger active = CreateLedger(clock, another);
            Accept(ledger, admission, Key(102));
            clock.Advance(250);
            Accept(active, another, Key(491));
            clock.Advance(249);
            AssertRejected(ledger, admission, Delta(102), Outcome.OlderOrEqual);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(102U));
            Assert.That(ledger.HasBaseline, Is.True);
            clock.Advance(1);
            ledger.Expire();
            active.Expire();
            Assert.That(ledger.LastDataSequence, Is.Null);
            Assert.That(ledger.LastAcceptedTimestamp, Is.Null);
            Assert.That(ledger.HasBaseline, Is.False);
            Assert.That(active.LastDataSequence, Is.EqualTo(491U));
            Assert.That(active.HasBaseline, Is.True);
            Accept(ledger, admission, KeepAlive(200, "after-expiry"));
            Assert.That(ledger.LastDataSequence, Is.Null);
            Receipt first = Accept(ledger, admission, Delta(0));
            Assert.That(first.Gap, Is.False);
            Assert.That(first.HasBaseline, Is.False);
            Assert.That(ledger.LastDataSequence, Is.Zero);
        }

        [Test]
        public void AcceptanceSurvivesMappingFailureAndPreservesTheGoodSiblingAndReceiptInstant()
        {
            var clock = new ManualClock();
            var admission = new Admission(s_publisher, k_writer, 6);
            OpenUsdReceiveLedger ledger = CreateLedger(clock, admission);
            DecodedFrame frame = Delta(40) with
            {
                Fields =
                [
                    new Field(0, new DataValue(new Variant("not a number"))),
                    Value(1, 2.5),
                    new Field(2, new DataValue(new Variant(3.0), StatusCodes.Uncertain)),
                    new Field(3, new DataValue(new Variant(4.0), StatusCodes.BadOutOfRange)),
                    new Field(4, new DataValue(Variant.Null)),
                    new Field(5, new DataValue(new Variant(default(ByteString))))
                ]
            };
            clock.Advance(10);
            long beforeRetrieval = ledger.CaptureReceiptTimestamp();
            clock.Advance(25);
            Assert.That(ledger.Accept(admission, frame, beforeRetrieval, out Receipt? accepted),
                Is.EqualTo(Outcome.Accepted));
            Assert.That(accepted, Is.Not.Null);
            Receipt receipt = accepted!;

            Assert.That(receipt.EligibleFields.Count, Is.EqualTo(2));
            Assert.That(receipt.EligibleFields[0].Ordinal, Is.Zero);
            Assert.That(VariantConversions.TryGetDouble(receipt.EligibleFields[0].Value.WrappedValue, out _),
                Is.False);
            Assert.That(receipt.EligibleFields[1].Ordinal, Is.EqualTo(1));
            Assert.That(VariantConversions.TryGetDouble(receipt.EligibleFields[1].Value.WrappedValue, out double value),
                Is.True);
            Assert.That(value, Is.EqualTo(2.5));
            Assert.That(receipt.EligibleFields[1].Value.SourceTimestamp.IsNull, Is.True);
            Assert.That(receipt.ReceivedTimestamp, Is.EqualTo(10));
            Assert.That(receipt.Sequence, Is.EqualTo(40U));
            Assert.That(ledger.LastDataSequence, Is.EqualTo(40U));
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(35));

            clock.Advance(5);
            AssertRejected(ledger, admission, frame, Outcome.OlderOrEqual);
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(35));
            Receipt uncertain = Accept(ledger, admission, Delta(41) with { MessageStatus = StatusCodes.Uncertain });
            Assert.That(uncertain.EligibleFields.Count, Is.Zero);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(41U));
            Receipt next = Accept(ledger, admission, Delta(42));
            Assert.That(next.Gap, Is.False);
            Assert.That(next.EligibleFields.Count, Is.EqualTo(1));
            Assert.That(next.EligibleFields[0].Ordinal, Is.EqualTo(1));
        }

        private static OpenUsdReceiveLedger CreateLedger(
            ManualClock clock,
            Admission admission,
            int keepAliveCapacity = 8)
        {
            return new OpenUsdReceiveLedger(admission, clock, TimeSpan.FromMilliseconds(250), keepAliveCapacity);
        }

        private static Receipt Accept(OpenUsdReceiveLedger ledger, Admission admission, DecodedFrame frame)
        {
            Assert.That(ledger.Accept(admission, frame, ledger.CaptureReceiptTimestamp(), out Receipt? receipt),
                Is.EqualTo(Outcome.Accepted));
            Assert.That(receipt, Is.Not.Null);
            return receipt!;
        }

        private static void AssertRejected(
            OpenUsdReceiveLedger ledger,
            Admission? admission,
            DecodedFrame frame,
            Outcome expected)
        {
            Assert.That(ledger.Accept(admission, frame, ledger.CaptureReceiptTimestamp(), out Receipt? receipt),
                Is.EqualTo(expected));
            Assert.That(receipt, Is.Null);
        }

        private static DecodedFrame Key(uint sequence)
        {
            return new DecodedFrame(FrameKind.Key, sequence, s_publisher, k_writer, "/source",
                "key-" + sequence.ToString(CultureInfo.InvariantCulture), default,
                [Value(0, 1.0), Value(1, 2.0)]);
        }

        private static DecodedFrame Delta(uint sequence)
        {
            return new DecodedFrame(FrameKind.Delta, sequence, s_publisher, k_writer, "/source",
                "delta-" + sequence.ToString(CultureInfo.InvariantCulture), default,
                [Value(1, 3.0)]);
        }

        private static DecodedFrame KeepAlive(uint sequence, string id)
        {
            return new DecodedFrame(FrameKind.KeepAlive, sequence, s_publisher, k_writer, "/source", id, default, []);
        }

        private static Field Value(int ordinal, double value)
        {
            return new Field(ordinal, new DataValue(new Variant(value)));
        }

        private sealed class ManualClock : TimeProvider
        {
            public override long TimestampFrequency => 1000;

            public override long GetTimestamp()
            {
                return m_ticks;
            }

            public void Advance(long ticks)
            {
                m_ticks += ticks;
            }

            private long m_ticks;
        }

        private const ushort k_writer = 7;
        private static readonly Variant s_publisher = new((ushort)42);
    }
}
