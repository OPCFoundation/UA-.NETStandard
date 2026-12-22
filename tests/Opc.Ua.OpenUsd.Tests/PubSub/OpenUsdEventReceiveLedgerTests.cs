// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Client.PubSub;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.Encoding.Json;
using DecodedFrame = Opc.Ua.OpenUsd.Client.PubSub.OpenUsdReceiveLedger.Frame;
using static Opc.Ua.OpenUsd.Client.PubSub.OpenUsdReceiveLedger;

namespace Opc.Ua.OpenUsd.Tests.PubSub
{
    /// <summary>
    /// Exercises event receipt and occurrence identity for the admitted JSON-Minimal event recipe.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class OpenUsdEventReceiveLedgerTests
    {
        [Test]
        public void RawDecodedOccurrencesRetainIdentityNullSourceAndWriterOrderDespiteEqualValues()
        {
            var clock = new EventClock();
            Admission admission = CreateAdmission();
            OpenUsdReceiveLedger ledger = CreateLedger(admission, clock);
            long firstArrival = ledger.CaptureReceiptTimestamp();
            DecodedFrame first = Decode(
                """{"reading":150,"raisedBy":null,"nativeId":"AP8Q","concreteKind":"nsu=urn:host;i=400","label":"A"}""",
                uint.MaxValue, "delivery-1");
            clock.Timestamp = 20;
            Receipt one = Accept(ledger, admission, first, firstArrival);
            Assert.That(one.Occurrence, Is.Not.Null);
            Assert.That(one.Occurrence!.Value.Identity.Domain, Is.EqualTo(s_hostDomain));
            Assert.That(one.Occurrence.Value.Identity.EventId.Span.ToArray(), Is.EqualTo(new byte[] { 0, 255, 16 }));
            Assert.That(one.Occurrence.Value.EventType, Is.EqualTo(s_effectiveType));
            Assert.That(one.Occurrence.Value.SourceNode.IsNull, Is.True);
            Assert.That(one.ReceivedTimestamp, Is.Zero);
            Assert.That(one.Sequence, Is.EqualTo(uint.MaxValue));
            Assert.That(one.HasBaseline, Is.False);

            DecodedFrame second = Decode(
                """{"reading":150,"raisedBy":null,"nativeId":"AP8R","concreteKind":"nsu=urn:host;i=400","label":"A"}""",
                0, "delivery-2");
            Receipt two = Accept(ledger, admission, second, ledger.CaptureReceiptTimestamp());
            Assert.That(two.Occurrence!.Value.Identity.EventId.Span.ToArray(), Is.EqualTo(new byte[] { 0, 255, 17 }));
            Assert.That(two.Occurrence.Value.SourceNode.IsNull, Is.True);
            Assert.That(two.Sequence, Is.Zero);
            Assert.That(two.Gap, Is.False);
            Assert.That(one.EligibleFields[0].Value.WrappedValue, Is.EqualTo(two.EligibleFields[0].Value.WrappedValue));
            clock.Timestamp = 40;
            AssertRejected(ledger, admission, second, Outcome.DuplicateDelivery);
            Assert.That(ledger.LastDataSequence, Is.Zero);
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(20));
        }

        [Test]
        public void DeliveryUsesExactSourceAndIdButOccurrenceUsesTheAdmittedDomainAndOwnedBytes()
        {
            var clock = new EventClock();
            Admission admission = CreateAdmission();
            OpenUsdReceiveLedger ledger = CreateLedger(admission, clock);
            byte[] suppliedId = [1, 2, 3];
            DecodedFrame first = Event(7, "same-id", new ByteString(suppliedId.AsMemory()));
            Receipt accepted = Accept(ledger, admission, first, 0);
            suppliedId[0] = 9;
            Assert.That(accepted.Occurrence!.Value.Identity.EventId.Span.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));

            clock.Timestamp = 10;
            DecodedFrame sameOccurrence = Event(8, "different-delivery", [1, 2, 3]) with { Source = "/other" };
            AssertRejected(ledger, admission, sameOccurrence, Outcome.DuplicateOccurrence);
            AssertRejected(ledger, admission, Event(8, "same-id", [4]), Outcome.ConflictingEventIdentity);
            AssertRejected(ledger, admission, WithValue(sameOccurrence, 1, new Variant(new NodeId(87))),
                Outcome.ConflictingEventIdentity);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(7U));
            Assert.That(ledger.LastAcceptedTimestamp, Is.Zero);

            Receipt next = Accept(ledger, admission, Event(8, "same-id", [4]) with { Source = "/other" }, 10);
            Assert.That(next.Occurrence!.Value.Identity.Domain, Is.EqualTo(s_hostDomain));
            Assert.That(next.Occurrence.Value.Identity.EventId.Span.ToArray(), Is.EqualTo(new byte[] { 4 }));
            Assert.That(next.Gap, Is.False);
        }

        [Test]
        public void CrossFormAndRetiredGenerationFactsCannotAdvanceAnotherWriterPartition()
        {
            var clock = new EventClock();
            Admission oldEvent = CreateAdmission();
            var upstream = new OccurrenceDomain(EventIdentityMode.TransparentForwarding, "urn:verified:upstream");
            Admission newEvent = CreateAdmission(upstream);
            var cyclic = new Admission(s_publisher, k_writer, 5);
            OpenUsdReceiveLedger oldLedger = CreateLedger(oldEvent, clock);
            OpenUsdReceiveLedger newLedger = CreateLedger(newEvent, clock);
            OpenUsdReceiveLedger cyclicLedger = CreateLedger(cyclic, clock);
            DecodedFrame incoming = Event(12, "delivery", [56]);

            Receipt prior = Accept(oldLedger, oldEvent, incoming, 0);
            AssertRejected(cyclicLedger, cyclic, incoming, Outcome.IncompatibleFrame);
            AssertRejected(cyclicLedger, oldEvent, incoming, Outcome.NotAdmitted);
            AssertRejected(newLedger, oldEvent, incoming, Outcome.NotAdmitted);
            AssertRejected(newLedger, null, incoming, Outcome.NotAdmitted);
            AssertRejected(newLedger, newEvent, incoming with { WriterId = k_writer + 1 }, Outcome.NotAdmitted);
            AssertRejected(newLedger, newEvent, incoming with { Kind = FrameKind.Key }, Outcome.IncompatibleFrame);
            AssertRejected(newLedger, newEvent, incoming with { Kind = FrameKind.KeepAlive, Fields = [] },
                Outcome.IncompatibleFrame);
            Assert.That(cyclicLedger.LastDataSequence, Is.Null);
            Assert.That(newLedger.LastDataSequence, Is.Null);

            Receipt current = Accept(newLedger, newEvent, incoming with { Source = "/forwarder" }, 0);
            Assert.That(prior.Occurrence!.Value.Identity.Domain, Is.EqualTo(s_hostDomain));
            Assert.That(current.Admission, Is.SameAs(newEvent));
            Assert.That(current.Occurrence!.Value.Identity.Domain, Is.EqualTo(upstream));
            Assert.That(current.Occurrence.Value.Identity.EventId, Is.EqualTo(prior.Occurrence.Value.Identity.EventId));
            Assert.That(current.Occurrence.Value.Identity, Is.Not.EqualTo(prior.Occurrence.Value.Identity));
        }

        [Test]
        public void VerifiesExactEventTypeOrPinnedSubtypeBeforeRecordingSequence()
        {
            var clock = new EventClock();
            var hierarchy = new TypeTable(NewContext().NamespaceUris);
            hierarchy.AddSubtype(Opc.Ua.ObjectTypeIds.BaseEventType, NodeId.Null);
            hierarchy.AddSubtype(s_effectiveType, Opc.Ua.ObjectTypeIds.BaseEventType);
            var child = new NodeId(401, 1);
            hierarchy.AddSubtype(child, s_effectiveType);
            var unrelated = new NodeId(402, 1);
            hierarchy.AddSubtype(unrelated, Opc.Ua.ObjectTypeIds.BaseEventType);
            Admission verified = CreateAdmission(hierarchy: hierarchy);
            Admission noHierarchy = CreateAdmission();
            OpenUsdReceiveLedger ledger = CreateLedger(verified, clock);
            OpenUsdReceiveLedger exactOnly = CreateLedger(noHierarchy, clock);

            DecodedFrame exact = Event(21, "exact", [21]);
            Assert.That(Accept(ledger, verified, exact, 0).Occurrence!.Value.EventType, Is.EqualTo(s_effectiveType));
            DecodedFrame next = Event(22, "subtype", [22]);
            DecodedFrame subtype = WithValue(next, 3, new Variant(child));
            AssertRejected(
                ledger, verified, WithValue(next, 3, new Variant(unrelated)), Outcome.InvalidEventOccurrence);
            AssertRejected(exactOnly, noHierarchy, subtype, Outcome.InvalidEventOccurrence);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(21U));
            Assert.That(exactOnly.LastDataSequence, Is.Null);
            Receipt accepted = Accept(ledger, verified, subtype, 0);
            Assert.That(accepted.Gap, Is.False);
            Assert.That(accepted.Occurrence!.Value.EventType, Is.EqualTo(child));
        }

        [Test]
        public void RejectsIncompleteOrUnusableNativeIdentityWithoutRepairOrHistoricalCombination()
        {
            var clock = new EventClock();
            Admission admission = CreateAdmission();
            OpenUsdReceiveLedger ledger = CreateLedger(admission, clock);
            Accept(ledger, admission, Event(100, "first", [100]), 0);
            DecodedFrame next = Event(101, "next", [101]);
            clock.Timestamp = 20;
            AssertRejected(ledger, admission, next with { Fields = [next.Fields[0], next.Fields[1], next.Fields[2]] },
                Outcome.IncompatibleFrame);
            AssertRejected(ledger, admission, WithValue(next, 2, new Variant("ZQ==")), Outcome.InvalidEventOccurrence);
            AssertRejected(ledger, admission, WithValue(next, 2, new Variant(ByteString.Empty)),
                Outcome.InvalidEventOccurrence);
            AssertRejected(ledger, admission, WithValue(next, 3, Variant.Null), Outcome.InvalidEventOccurrence);
            AssertRejected(
                ledger, admission, WithValue(next, 1, new Variant("ns=1;i=89")), Outcome.InvalidEventOccurrence);
            AssertRejected(ledger, admission, Event(99, "old", [99]), Outcome.OlderOrEqual);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(100U));
            Assert.That(ledger.LastAcceptedTimestamp, Is.Zero);

            NodeId source = new(87, 1);
            Receipt accepted = Accept(ledger, admission, WithValue(next, 1, new Variant(source)), 20);
            Assert.That(accepted.Occurrence!.Value.SourceNode, Is.EqualTo(source));
            Assert.That(accepted.Occurrence.Value.Identity.EventId.Span.ToArray(), Is.EqualTo(new byte[] { 101 }));
            Assert.That(accepted.Gap, Is.False);
        }

        [Test]
        public void GapReportsPossibleLossAndMappingFailureDoesNotRollBackOrSuppressTheSibling()
        {
            var clock = new EventClock();
            Admission admission = CreateAdmission();
            OpenUsdReceiveLedger ledger = CreateLedger(admission, clock);
            Accept(ledger, admission, Event(10, "first", [10]), 0);
            clock.Timestamp = 30;
            long beforeRetrieval = ledger.CaptureReceiptTimestamp();
            DecodedFrame incoming = Decode(
                """{"reading":165,"raisedBy":null,"nativeId":"DA==","concreteKind":"nsu=urn:host;i=400","label":"B"}""",
                12, "mapped");
            clock.Timestamp = 40;
            Receipt receipt = Accept(ledger, admission, incoming, beforeRetrieval);

            Assert.That(receipt.Gap, Is.True);
            Assert.That(receipt.HasBaseline, Is.False);
            Assert.That(receipt.Occurrence!.Value.Identity.EventId.Span.ToArray(), Is.EqualTo(new byte[] { 12 }));
            Assert.That(receipt.ReceivedTimestamp, Is.EqualTo(30));
            Assert.That(VariantConversions.TryGetDouble(Eligible(receipt, 4), out _), Is.False);
            Assert.That(VariantConversions.TryGetDouble(Eligible(receipt, 0), out double reading), Is.True);
            Assert.That(reading, Is.EqualTo(165));
            Assert.That(ledger.LastDataSequence, Is.EqualTo(12U));
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(40));

            clock.Timestamp = 50;
            AssertRejected(ledger, admission, incoming, Outcome.DuplicateDelivery);
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(40));
            Assert.That(Accept(ledger, admission, Event(13, "later", [13]), 50).Gap, Is.False);
        }

        [Test]
        public void EventIdentityRetentionSurvivesSilenceAndExhaustionDoesNotEvictAcceptedOccurrences()
        {
            var clock = new EventClock();
            Admission admission = CreateAdmission();
            OpenUsdReceiveLedger ledger = CreateLedger(admission, clock, 2);
            DecodedFrame first = Event(50, "first", [50]);
            Accept(ledger, admission, first, 0);
            clock.Timestamp = 500;
            ledger.Expire();
            Assert.That(ledger.LastDataSequence, Is.Null);
            AssertRejected(ledger, admission, first, Outcome.DuplicateDelivery);
            AssertRejected(ledger, admission, Event(0, "other-delivery", [50]), Outcome.DuplicateOccurrence);
            Assert.That(ledger.LastAcceptedTimestamp, Is.Null);
            Assert.That(Accept(ledger, admission, Event(0, "second", [51]), 500).Gap, Is.False);
            clock.Timestamp = 600;
            AssertRejected(ledger, admission, Event(1, "full", [52]), Outcome.EventIdentityCapacityExceeded);
            AssertRejected(ledger, admission, first, Outcome.DuplicateDelivery);
            Assert.That(ledger.LastDataSequence, Is.Zero);
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(500));
        }

        [Test]
        public void NonGoodOccurrenceRetainsIdentityWithoutReplayingEarlierGoodFields()
        {
            var clock = new EventClock();
            Admission admission = CreateAdmission();
            OpenUsdReceiveLedger ledger = CreateLedger(admission, clock);
            Receipt good = Accept(ledger, admission, Event(1, "good", [1]), 0);
            Assert.That(VariantConversions.TryGetDouble(Eligible(good, 0), out _), Is.True);

            clock.Timestamp = 50;
            Receipt uncertain = Accept(
                ledger, admission, Event(2, "uncertain", [2]) with { MessageStatus = StatusCodes.Uncertain }, 50);
            Assert.That(uncertain.Occurrence!.Value.Identity.EventId.Span.ToArray(), Is.EqualTo(new byte[] { 2 }));
            Assert.That(uncertain.EligibleFields.Count, Is.Zero);
            Assert.That(ledger.LastDataSequence, Is.EqualTo(2U));
            Assert.That(ledger.LastAcceptedTimestamp, Is.EqualTo(50));
        }

        private static DecodedFrame Decode(string json, uint sequence, string deliveryId)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            var schemaTypes = new DataSetMetaDataType
            {
                Fields =
                [
                    Metadata("reading", BuiltInType.Double),
                    Metadata("raisedBy", BuiltInType.NodeId),
                    Metadata("nativeId", BuiltInType.ByteString),
                    Metadata("concreteKind", BuiltInType.NodeId),
                    Metadata("label", BuiltInType.String)
                ]
            };
            ArrayOf<DataSetField> decoded = JsonFieldDecoder.DecodeFields(
                document.RootElement, schemaTypes, JsonEncodingMode.RawData, NewContext());
            Assert.That(decoded.Count, Is.EqualTo(schemaTypes.Fields.Count));
            var ordered = new Field[decoded.Count];
            for (int i = 0; i < decoded.Count; i++)
            {
                DataSetField field = decoded[i];
                Assert.That(field.Name, Is.EqualTo(schemaTypes.Fields[i].Name));
                ordered[i] = new Field(i, new DataValue(field.Value, field.StatusCode, field.SourceTimestamp));
            }
            return new DecodedFrame(
                FrameKind.Event, sequence, s_publisher, k_writer, "/delivery-source", deliveryId, default, ordered);
        }

        private static FieldMetaData Metadata(string name, BuiltInType type)
        {
            return new FieldMetaData
            {
                Name = name,
                BuiltInType = (byte)type,
                DataType = new NodeId((uint)type),
                ValueRank = ValueRanks.Scalar
            };
        }

        private static ServiceMessageContext NewContext()
        {
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(null!);
            context.NamespaceUris.GetIndexOrAppend("urn:host");
            return context;
        }

        private static Admission CreateAdmission(OccurrenceDomain? domain = null, ITypeTable? hierarchy = null)
        {
            return new Admission(
                s_publisher, k_writer, 5,
                new EventSelection(domain ?? s_hostDomain, s_effectiveType, 2, 3, 1, hierarchy));
        }

        private static OpenUsdReceiveLedger CreateLedger(Admission admission, EventClock clock, int capacity = 8)
        {
            return new OpenUsdReceiveLedger(admission, clock, TimeSpan.FromMilliseconds(250), capacity);
        }

        private static DecodedFrame Event(uint sequence, string deliveryId, ByteString eventId)
        {
            return new DecodedFrame(
                FrameKind.Event, sequence, s_publisher, k_writer, "/delivery-source", deliveryId, default,
                [
                    new Field(0, new DataValue(new Variant(150.0))),
                    new Field(1, new DataValue(Variant.Null)),
                    new Field(2, new DataValue(new Variant(eventId))),
                    new Field(3, new DataValue(new Variant(s_effectiveType))),
                    new Field(4, new DataValue(new Variant("A")))
                ]);
        }

        private static DecodedFrame WithValue(DecodedFrame frame, int ordinal, Variant value)
        {
            Field[] fields = frame.Fields.Span.ToArray();
            fields[ordinal] = new Field(ordinal, new DataValue(value));
            return frame with { Fields = fields };
        }

        private static Variant Eligible(Receipt receipt, int ordinal)
        {
            foreach (Field field in receipt.EligibleFields)
            {
                if (field.Ordinal == ordinal)
                {
                    return field.Value.WrappedValue;
                }
            }
            throw new InvalidOperationException($"Expected an eligible field at ordinal {ordinal}.");
        }

        private static Receipt Accept(
            OpenUsdReceiveLedger ledger,
            Admission admission,
            DecodedFrame frame,
            long timestamp)
        {
            Assert.That(ledger.Accept(admission, frame, timestamp, out Receipt? receipt), Is.EqualTo(Outcome.Accepted));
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

        private sealed class EventClock : TimeProvider
        {
            public override long TimestampFrequency => 1000;

            internal long Timestamp { get; set; }

            public override long GetTimestamp()
            {
                return Timestamp;
            }
        }

        private const ushort k_writer = 9;
        private static readonly Variant s_publisher = new((uint)61);
        private static readonly NodeId s_effectiveType = new(400, 1);
        private static readonly OccurrenceDomain s_hostDomain =
            new(EventIdentityMode.LocalReEmission, "urn:verified:host");
    }
}
