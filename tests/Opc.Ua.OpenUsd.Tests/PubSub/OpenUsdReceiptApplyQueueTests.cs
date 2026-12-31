// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Client.PubSub;
using static Opc.Ua.OpenUsd.Client.PubSub.OpenUsdReceiptApplyQueue;
using static Opc.Ua.OpenUsd.Client.PubSub.OpenUsdReceiveLedger;
using DecodedFrame = Opc.Ua.OpenUsd.Client.PubSub.OpenUsdReceiveLedger.Frame;

namespace Opc.Ua.OpenUsd.Tests.PubSub
{
    /// <summary>
    /// Runs the real receive and edit boundaries against one deterministic, authorized local sink.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public sealed class OpenUsdReceiptApplyQueueTests
    {
        [Test]
        public void CompleteReceiptPrecedesDestinationLookupAndFullQueueDoesNotReplay()
        {
            var fixture = new LocalFixture(capacity: 1);
            Admission admission = Install(fixture, "r1", Target(0), Target(1));
            long arrival = fixture.Queue.CaptureReceiptTimestamp();
            fixture.Clock.Timestamp = 10;

            ReceiveResult rejected = fixture.Queue.Receive(null, Key(40, 4.0, 5.0), arrival);
            Assert.That(rejected.Outcome, Is.EqualTo(Outcome.NotAdmitted));
            Assert.That(rejected.Receipt, Is.Null);
            rejected = fixture.Queue.Receive(admission, Key(40, 4.0), arrival);
            Assert.That(rejected.Outcome, Is.EqualTo(Outcome.IncompatibleFrame));
            Assert.That(rejected.Receipt, Is.Null);
            ReceiveResult accepted = fixture.Queue.Receive(admission, Key(40, 4.0, 5.0), arrival);
            Assert.That(accepted.Queue, Is.EqualTo(QueueOutcome.Queued));
            Assert.That(accepted.Receipt!.EligibleFields.Count, Is.EqualTo(2));
            Assert.That(accepted.Receipt.ReceivedTimestamp, Is.Zero);
            Assert.That(accepted.Receipt.Sequence, Is.EqualTo(40U));

            ReceiveResult full = fixture.Queue.Receive(admission, Key(41, 9.0, 8.0), 10);
            Assert.That(full.Outcome, Is.EqualTo(Outcome.Accepted));
            Assert.That(full.Receipt!.Sequence, Is.EqualTo(41U));
            Assert.That(full.Queue, Is.EqualTo(QueueOutcome.Full));
            Assert.That(fixture.Authorizations, Is.Empty);
            Assert.That(fixture.Sink.TotalWrites, Is.Zero);

            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Applied),
                new FieldResult(1, FieldOutcome.Applied));
            Assert.That(fixture.Authorizations, Has.Count.EqualTo(2));
            Assert.That(fixture.Authorizations[0].Admission, Is.SameAs(admission));
            Assert.That(fixture.Authorizations[0].CompositionRevision, Is.EqualTo("r1"));
            Assert.That(fixture.Authorizations[0].Stage, Is.EqualTo(LocalFixture.Stage));
            AssertWritten(fixture, 0, new Variant(4.0));
            AssertWritten(fixture, 1, new Variant(5.0));

            ReceiveResult retry = fixture.Queue.Receive(admission, Key(41, 9.0, 8.0), 10);
            Assert.That(retry.Outcome, Is.EqualTo(Outcome.OlderOrEqual));
            Assert.That(retry.Queue, Is.EqualTo(QueueOutcome.NotAccepted));
            Assert.That(fixture.Queue.ApplyNextAtEditBoundary().Count, Is.Zero);
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(2));
            Assert.That(fixture.Sink.TimeSampleWrites, Is.Zero);
        }

        [Test]
        public void RetiredGenerationAndRevokedTargetNeverReachLocalSink()
        {
            var fixture = new LocalFixture();
            Admission first = Install(fixture, "r1", Target(0), Target(1));
            QueueFrame(fixture, first, Key(8, 1.0, 2.0));
            fixture.Queue.ApplyNextAtEditBoundary();
            QueueFrame(fixture, first, Key(9, 3.0, 4.0));
            Admission current = Install(fixture, "r2", Target(0), Target(1));
            Assert.That(fixture.Queue.Retire(first), Is.False);
            Assert.That(() => fixture.Queue.Install(first, "r1", [Target(0), Target(1)], k_receiveTimeout, 8),
                Throws.ArgumentException);
            Assert.That(fixture.Queue.Receive(first, Key(10, 5.0, 6.0), 0).Outcome,
                Is.EqualTo(Outcome.NotAdmitted));
            QueueFrame(fixture, current, Key(0, 7.0, 8.0));

            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Retired),
                new FieldResult(1, FieldOutcome.Retired));
            Assert.That(fixture.Authorizations, Has.Count.EqualTo(2));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(2));
            fixture.Allowed.Remove(Attribute(0));
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.NotAuthorized),
                new FieldResult(1, FieldOutcome.Applied));
            Assert.That(fixture.Authorizations[2].Admission, Is.SameAs(current));
            Assert.That(fixture.Authorizations[2].CompositionRevision, Is.EqualTo("r2"));
            AssertWritten(fixture, 0, new Variant(1.0));
            AssertWritten(fixture, 1, new Variant(8.0));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(3));

            QueueFrame(fixture, current, Key(1, 13.0, 14.0));
            Assert.That(fixture.Queue.Retire(current), Is.True);
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Retired),
                new FieldResult(1, FieldOutcome.Retired));
            Assert.That(fixture.Queue.Receive(current, Key(2, 15.0, 16.0), 0).Outcome,
                Is.EqualTo(Outcome.NotAdmitted));
            AssertWritten(fixture, 1, new Variant(8.0));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(3));
        }

        [Test]
        public void ReplacementDuringTargetLookupCannotReleaseRetiredWork()
        {
            var fixture = new LocalFixture();
            Admission original = Install(fixture, "r1", Target(0), Target(1));
            QueueFrame(fixture, original, Key(0, 1.0, 2.0));
            fixture.AfterLookup = _ => Install(fixture, "r2", Target(0), Target(1));

            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Retired),
                new FieldResult(1, FieldOutcome.Retired));
            Assert.That(fixture.Authorizations, Has.Count.EqualTo(1));
            Assert.That(fixture.Sink.TotalWrites, Is.Zero);
        }

        [Test]
        public void PerFieldDeadlineIsRecheckedAfterLookupAndOverflowKeepsFreshSibling()
        {
            var fixture = new LocalFixture();
            Admission admission = Install(fixture, "r1",
                Target(0, timeout: 40),
                Target(1) with { Scale = 2 },
                Target(2, BuiltInType.Float) with { Scale = 2, Offset = 0.5 },
                Target(3, timeout: 30));
            fixture.Clock.Timestamp = 10;
            long beforeRetrieval = fixture.Queue.CaptureReceiptTimestamp();
            fixture.Clock.Timestamp = 20;
            Receipt receipt = QueueFrame(fixture, admission, Key(5, 1.0, double.MaxValue, 3.0f, 4.0),
                beforeRetrieval);

            fixture.Clock.Timestamp = 49;
            fixture.AfterLookup = request =>
            {
                if (request.Target.Ordinal == 0)
                {
                    fixture.Clock.Timestamp = 50;
                }
            };
            Expect(fixture.Queue.ApplyNextAtEditBoundary(),
                new FieldResult(0, FieldOutcome.Expired), new FieldResult(1, FieldOutcome.ConversionRejected),
                new FieldResult(2, FieldOutcome.Applied), new FieldResult(3, FieldOutcome.Expired));
            Assert.That(receipt.Sequence, Is.EqualTo(5U));
            Assert.That(receipt.ReceivedTimestamp, Is.EqualTo(10));
            Assert.That(fixture.Authorizations, Has.Count.EqualTo(2));
            Assert.That(fixture.Authorizations[0].Target.Ordinal, Is.Zero);
            Assert.That(fixture.Authorizations[1].Target.Ordinal, Is.EqualTo(2));
            AssertWritten(fixture, 2, new Variant(6.5f));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(1));
            Assert.That(fixture.Queue.Receive(admission, Key(5, 1.0, 2.0, 3.0f, 4.0), 50).Outcome,
                Is.EqualTo(Outcome.OlderOrEqual));
        }

        [Test]
        public void DelayedOlderReceiptCannotReplaceNewerAndRejectedSamplesDoNotAdvanceWatermark()
        {
            var fixture = new LocalFixture();
            Admission admission = Install(fixture, "r1", Target(0));
            fixture.Clock.Timestamp = 30;
            QueueFrame(fixture, admission, Key(10, 9.0), 20);
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Applied));
            QueueFrame(fixture, admission, Key(11, 2.0), 10);
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Superseded));
            AssertWritten(fixture, 0, new Variant(9.0));

            fixture.Clock.Timestamp = 50;
            QueueFrame(fixture, admission, Key(12, "not numeric"), 40);
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.ConversionRejected));
            QueueFrame(fixture, admission, Key(13, 6.0), 35);
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Applied));
            AssertWritten(fixture, 0, new Variant(6.0));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(2));
        }

        [Test]
        public void EventReceiptHasNoCyclicExpiryAndWritesOnlyItsOwnMappedFields()
        {
            var fixture = new LocalFixture();
            var eventType = new NodeId(48, 1);
            var domain = new OccurrenceDomain(EventIdentityMode.TransparentForwarding, "urn:fixture:upstream");
            var admission = new Admission(s_publisher, k_writer, 4, new EventSelection(domain, eventType, 0, 1, 2));
            fixture.Install(admission, "r1", Target(3, BuiltInType.Boolean, timeout: 0));
            DecodedFrame incoming = Key(10, new Variant(new ByteString(new byte[] { 17 }.AsMemory())),
                new Variant(eventType), Variant.Null, true) with
            { Kind = FrameKind.Event };
            Receipt accepted = QueueFrame(fixture, admission, incoming);
            Assert.That(accepted.Occurrence!.Value.Identity.Domain, Is.EqualTo(domain));
            Assert.That(accepted.Occurrence.Value.SourceNode.IsNull, Is.True);
            Assert.That(fixture.Sink.TotalWrites, Is.Zero);

            fixture.Clock.Timestamp = 5000;
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(3, FieldOutcome.Applied));
            AssertWritten(fixture, 3, new Variant(true));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(1));
            Assert.That(fixture.Sink.TimeSampleWrites, Is.Zero);
            Assert.That(fixture.Queue.Receive(admission, incoming, 5000).Outcome,
                Is.EqualTo(Outcome.DuplicateDelivery));
            Assert.That(fixture.Queue.ApplyNextAtEditBoundary().Count, Is.Zero);
        }

        [Test]
        public void NonGoodReceiptDoesNotLookupTargetsOrWriteCachedValues()
        {
            var fixture = new LocalFixture();
            Admission admission = Install(fixture, "r1", Target(0));
            QueueFrame(fixture, admission, Key(1, 8.0));
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Applied));
            ReceiveResult uncertain = fixture.Queue.Receive(
                admission, Key(2, 4.0) with { MessageStatus = StatusCodes.Uncertain }, 0);
            Assert.That(uncertain.Outcome, Is.EqualTo(Outcome.Accepted));
            Assert.That(uncertain.Receipt!.Sequence, Is.EqualTo(2U));
            Assert.That(uncertain.Queue, Is.EqualTo(QueueOutcome.NoEligibleTargets));
            Assert.That(fixture.Queue.ApplyNextAtEditBoundary().Count, Is.Zero);
            Assert.That(fixture.Authorizations, Has.Count.EqualTo(1));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(1));
            AssertWritten(fixture, 0, new Variant(8.0));
        }

        [Test]
        public void CompetingOrIncompatibleTargetPlanDoesNotRetireTheInstalledGeneration()
        {
            var fixture = new LocalFixture();
            Admission current = Install(fixture, "r1", Target(0), Target(1));
            var candidate = new Admission(s_publisher, k_writer, 2);
            Assert.That(() => fixture.Queue.Install(
                candidate, "r2", [Target(0), Target(0) with { Ordinal = 1 }], k_receiveTimeout, 8),
                Throws.ArgumentException);
            Assert.That(() => fixture.Queue.Install(
                candidate, "r2", [Target(0, BuiltInType.Boolean) with { Scale = 2 }], k_receiveTimeout, 8),
                Throws.ArgumentException);
            QueueFrame(fixture, current, Key(4, 1.0, 2.0));
            Expect(fixture.Queue.ApplyNextAtEditBoundary(), new FieldResult(0, FieldOutcome.Applied),
                new FieldResult(1, FieldOutcome.Applied));
        }

        private static Admission Install(LocalFixture fixture, string revision, params FieldTarget[] targets)
        {
            var admission = new Admission(s_publisher, k_writer, targets.Length);
            fixture.Install(admission, revision, targets);
            return admission;
        }

        private static DecodedFrame Key(uint sequence, params Variant[] values)
        {
            var fields = new Field[values.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                fields[i] = new Field(i, new DataValue(values[i]));
            }
            return new DecodedFrame(FrameKind.Key, sequence, s_publisher, k_writer, "/local-fixture",
                sequence.ToString(CultureInfo.InvariantCulture), default, fields);
        }

        private static Receipt QueueFrame(
            LocalFixture fixture,
            Admission admission,
            DecodedFrame frame,
            long? time = null)
        {
            ReceiveResult result = fixture.Queue.Receive(
                admission, frame, time ?? fixture.Queue.CaptureReceiptTimestamp());
            Assert.That(result.Outcome, Is.EqualTo(Outcome.Accepted));
            Assert.That(result.Queue, Is.EqualTo(QueueOutcome.Queued));
            Assert.That(result.Receipt, Is.Not.Null);
            return result.Receipt!;
        }

        private static FieldTarget Target(int ordinal, BuiltInType type = BuiltInType.Double, int timeout = 100)
        {
            return new FieldTarget(ordinal, k_prim, Attribute(ordinal), type, TimeSpan.FromMilliseconds(timeout));
        }

        private static string Attribute(int ordinal)
        {
            return "attr" + ordinal.ToString(CultureInfo.InvariantCulture);
        }

        private static void AssertWritten(LocalFixture fixture, int ordinal, Variant expected)
        {
            Assert.That(fixture.Sink.TryGetWritten(k_prim, Attribute(ordinal), out Variant written), Is.True);
            Assert.That(written.TypeInfo, Is.EqualTo(expected.TypeInfo));
            Assert.That(written, Is.EqualTo(expected));
        }

        private static void Expect(ArrayOf<FieldResult> values, params FieldResult[] expected)
        {
            Assert.That(values.ToArray(), Is.EqualTo(expected));
        }

        private sealed class LocalFixture
        {
            internal LocalFixture(int capacity = 4)
            {
                Queue = new OpenUsdReceiptApplyQueue(Stage, Sink, IsAuthorized, Clock, capacity);
            }

            internal OpenUsdReceiptApplyQueue Queue { get; }
            internal MockUsdSink Sink { get; } = new();
            internal LocalClock Clock { get; } = new();
            internal Dictionary<string, BuiltInType> Allowed { get; } = new(StringComparer.Ordinal);
            internal List<TargetRequest> Authorizations { get; } = [];
            internal Action<TargetRequest>? AfterLookup { get; set; }

            internal void Install(Admission admission, string revision, params FieldTarget[] targets)
            {
                Queue.Install(admission, revision, targets, k_receiveTimeout, 8);
                m_admission = admission;
                m_revision = revision;
                Allowed.Clear();
                foreach (FieldTarget target in targets)
                {
                    Allowed.Add(target.Attribute, target.ScalarType);
                }
            }

            private bool IsAuthorized(TargetRequest request)
            {
                Authorizations.Add(request);
                bool allowed = request.Stage == Stage &&
                    request.CompositionRevision == m_revision &&
                    ReferenceEquals(m_admission, request.Admission) &&
                    request.Target.PrimPath == k_prim &&
                    Allowed.TryGetValue(request.Target.Attribute, out BuiltInType type) &&
                    type == request.Target.ScalarType;
                AfterLookup?.Invoke(request);
                return allowed;
            }

            internal static readonly StageIdentity Stage =
                new("urn:fixture:origin", new ExpandedNodeId(new NodeId(20), "urn:fixture:scene"));

            private Admission? m_admission;
            private string? m_revision;
        }

        private sealed class LocalClock : TimeProvider
        {
            public override long TimestampFrequency => 1000;

            internal long Timestamp { get; set; }

            public override long GetTimestamp()
            {
                return Timestamp;
            }
        }

        private const ushort k_writer = 11;
        private const string k_prim = "/Owned";
        private static readonly Variant s_publisher = new(25U);
        private static readonly TimeSpan k_receiveTimeout = TimeSpan.FromMilliseconds(250);

        [Test]
        [Category("CTT-OU-WoTPubSub-Events-03")]
        public void EventGapAppliesOnlyTheValidSiblingAndRetirementDiscardsPendingEdits()
        {
            var fixture = new LocalFixture();
            var eventType = new NodeId(72, 1);
            var domain = new OccurrenceDomain(EventIdentityMode.LocalReEmission, "urn:fixture:machine");
            var admission = new Admission(s_publisher, k_writer, 5, new EventSelection(domain, eventType, 0, 1, 2));
            fixture.Install(admission, "events", Target(3, timeout: 0), Target(4, timeout: 0) with { Scale = 2 });
            QueueFrame(fixture, admission, Event(7, 17, 12.0, 3.0));
            Expect(fixture.Queue.ApplyNextAtEditBoundary(),
                new FieldResult(3, FieldOutcome.Applied), new FieldResult(4, FieldOutcome.Applied));
            AssertWritten(fixture, 3, new Variant(12.0));
            AssertWritten(fixture, 4, new Variant(6.0));

            DecodedFrame next = Event(9, 18, "not numeric", 4.5);
            Receipt receipt = QueueFrame(fixture, admission, next);
            Assert.That(receipt.Gap, Is.True);
            Assert.That(
                receipt.Occurrence!.Value.Identity,
                Is.EqualTo(new OccurrenceIdentity(domain, ByteString.From(18))));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(2));
            Expect(fixture.Queue.ApplyNextAtEditBoundary(),
                new FieldResult(3, FieldOutcome.ConversionRejected), new FieldResult(4, FieldOutcome.Applied));
            AssertWritten(fixture, 3, new Variant(12.0));
            AssertWritten(fixture, 4, new Variant(9.0));
            fixture.Clock.Timestamp = 5000;
            Assert.That(fixture.Queue.Receive(admission, next, 5000).Outcome, Is.EqualTo(Outcome.DuplicateDelivery));
            Assert.That(fixture.Queue.ApplyNextAtEditBoundary().IsEmpty, Is.True);
            AssertWritten(fixture, 4, new Variant(9.0));

            QueueFrame(fixture, admission, Event(10, 19, 24.0, 15.0));
            Assert.That(fixture.Queue.Retire(admission), Is.True);
            Expect(fixture.Queue.ApplyNextAtEditBoundary(),
                new FieldResult(3, FieldOutcome.Retired), new FieldResult(4, FieldOutcome.Retired));
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(3));
            Assert.That(fixture.Authorizations, Has.Count.EqualTo(3));

            DecodedFrame Event(uint sequence, byte id, Variant first, double second) =>
                Key(sequence, Variant.From(ByteString.From(id)), Variant.From(eventType), Variant.Null, first, second)
                    with
                { Kind = FrameKind.Event };
        }
    }
}
