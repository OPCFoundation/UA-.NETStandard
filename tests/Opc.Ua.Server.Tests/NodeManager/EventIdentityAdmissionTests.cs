// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Contains tests for event identity admission.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public sealed class EventIdentityAdmissionTests
    {
        /// <summary>
        /// Verifies that native publication before reservation preserves original owner.
        /// </summary>
        [Test]
        public void NativePublicationBeforeReservationPreservesOriginalOwner()
        {
            using var fixture = new IdentityFixture();
            BaseEventState native = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, native);

            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
            fixture.Manager.AdmitEvent(fixture.Context, Event(s_id));
            Assert.That(native.EventId!.Value, Is.EqualTo(s_id));
        }

        /// <summary>
        /// Verifies that reservation before native publication rejects copied fields.
        /// </summary>
        [Test]
        public void ReservationBeforeNativePublicationRejectsCopiedFields()
        {
            using var fixture = new IdentityFixture();
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(s_id, new Origin());
            BaseEventState projected = Event(s_id);
            reservation.Attach(fixture.Context, projected);
            fixture.Manager.AdmitEvent(fixture.Context, projected);

            AssertStatus(() => fixture.Manager.AdmitEvent(fixture.Context, Event(s_id)),
                StatusCodes.BadSecurityChecksFailed);
            Assert.That(projected.EventId!.Value, Is.EqualTo(s_id));
        }

        /// <summary>
        /// Verifies that independent projection roles cannot collide in either order.
        /// </summary>
        /// <param name="reverse">The reverse flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void IndependentProjectionRolesCannotCollideInEitherOrder(bool reverse)
        {
            using var fixture = new IdentityFixture();
            var local = new Origin();
            var forwarded = new Origin();
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(s_id, reverse ? forwarded : local);

            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, reverse ? local : forwarded).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
        }

        /// <summary>
        /// Verifies that occurrence equivalence requires bilateral agreement.
        /// </summary>
        [Test]
        public void OccurrenceEquivalenceRequiresBilateralAgreement()
        {
            using var fixture = new IdentityFixture();
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(s_id, new TrustsAnyOrigin());

            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
        }

        /// <summary>
        /// Verifies that releasing one shared reservation does not release its other owner.
        /// </summary>
        [Test]
        public void ReleasingOneSharedReservationDoesNotReleaseItsOtherOwner()
        {
            using var fixture = new IdentityFixture();
            var source = new Origin();
            using EventManager.EventIdentityReservation first =
                fixture.Manager.ReserveEventIdentity(s_id, source);
            using (EventManager.EventIdentityReservation second =
                fixture.Manager.ReserveEventIdentity(s_id, source))
            {
                second.Dispose();
            }

            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
        }

        /// <summary>
        /// Verifies that unattached reservation rollback immediately reclaims its budget.
        /// </summary>
        [Test]
        public void UnattachedReservationRollbackImmediatelyReclaimsItsBudget()
        {
            using var fixture = new IdentityFixture(1);
            using (EventManager.EventIdentityReservation rejected =
                fixture.Manager.ReserveEventIdentity(s_id, new Origin()))
            {
                rejected.Dispose();
            }
            using EventManager.EventIdentityReservation replacement =
                fixture.Manager.ReserveEventIdentity(s_id, new Origin());
            BaseEventState state = Event(s_id);
            replacement.Attach(fixture.Context, state);
            fixture.Manager.AdmitEvent(fixture.Context, state);
            Assert.That(state.EventId!.Value, Is.EqualTo(s_id));
        }

        /// <summary>
        /// Verifies that native retransmission preserves event ID without consuming capacity.
        /// </summary>
        [Test]
        public void NativeRetransmissionPreservesEventIdWithoutConsumingCapacity()
        {
            using var fixture = new IdentityFixture(1);
            EnableAdmission(fixture);
            BaseEventState first = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, first);
            BaseEventState replay = Event(s_id);
            replay.ReceiveTime!.Value = s_laterReceipt;
            fixture.Manager.AdmitEvent(fixture.Context, replay);

            Assert.That(replay.EventId!.Value, Is.EqualTo(first.EventId!.Value));
            AssertStatus(() => fixture.Manager.AdmitEvent(fixture.Context, Event(s_otherId)),
                StatusCodes.BadTooManyOperations);
            fixture.Manager.AdmitEvent(fixture.Context, first);
        }

        /// <summary>
        /// Verifies that drained native occurrences do not consume lifetime identity capacity.
        /// </summary>
        [Test]
        public void DrainedNativeOccurrencesReclaimIdentityCapacity()
        {
            using var fixture = new IdentityFixture(1);
            EnableAdmission(fixture);
            for (int index = 0; index < 4; index++)
            {
                WeakReference<BaseEventState> target = AdmitUnownedNativeOccurrence(
                    fixture, index % 2 == 0 ? s_id : s_otherId);
                CollectUnownedTargets();
                Assert.That(target.TryGetTarget(out _), Is.False);
            }
            Assert.That(fixture.Manager.EventIdentityAdmissionStatus, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// Verifies that a native occurrence stays owned until its final notification lease is released.
        /// </summary>
        [Test]
        public void NativeNotificationLeasePinsIdentityUntilReleased()
        {
            using var fixture = new IdentityFixture(1);
            EnableAdmission(fixture);
            using MonitoredItem item = fixture.CreateItem();
            SentMessageQueue sent = NewQueue(4);
            NotificationMessage message = PublishNativeOccurrenceMessage(fixture, item, sent, out RentedNotificationArrays rented);
            _ = sent.Enqueue([message], [], out _, out _, out NotificationMessageLease lease, [rented]);

            Assert.That(sent.TryAcknowledge(message.SequenceNumber), Is.True);
            AssertIdentityHeld(fixture);

            Assert.That(message.NotificationData[0].TryGetValue(out EventNotificationList? events), Is.True);
            Assert.That(events!.Events.Count, Is.EqualTo(1));
            Assert.That(events.Events[0].EventFields[0].TryGetValue(out ByteString id), Is.True);
            Assert.That(id, Is.EqualTo(s_id));

            lease.Release();
            CollectUnownedTargets();
            Assert.DoesNotThrow(() => fixture.Manager.AdmitEvent(fixture.Context, Event(s_otherId)));
            Assert.That(fixture.Manager.EventIdentityAdmissionStatus, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// Verifies that native retained condition refresh preserves identity and permitted properties.
        /// </summary>
        [Test]
        public void NativeRetainedConditionRefreshPreservesIdentityAndPermittedProperties()
        {
            using var fixture = new IdentityFixture();
            EnableAdmission(fixture);
            LimitAlarmState condition = Condition(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, condition);
            var first = new InstanceStateSnapshot();
            first.Initialize(fixture.Context, condition);
            fixture.Manager.AdmitEvent(fixture.Context, first);

            condition.ReceiveTime!.Value = s_laterReceipt;
            condition.HighLimit!.Value = 110;
            var refresh = new InstanceStateSnapshot();
            refresh.Initialize(fixture.Context, condition);
            fixture.Manager.AdmitEvent(fixture.Context, refresh);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(condition.EventId!.Value, Is.EqualTo(s_id));
                Assert.That(condition.Time!.Value, Is.EqualTo(s_time));
                Assert.That(condition.HighLimit.Value, Is.EqualTo(110));
                Assert.That(condition.Retain!.Value, Is.True);
            }
            condition.BranchId!.Value = new NodeId("another-branch", 1);
            AssertStatus(() => fixture.Manager.AdmitEvent(fixture.Context, condition),
                StatusCodes.BadSecurityChecksFailed);
        }

        /// <summary>
        /// Verifies that changed native core state is rejected after admission is required.
        /// </summary>
        [Test]
        public void ChangedNativeCoreStateIsRejectedAfterAdmissionIsRequired()
        {
            using var fixture = new IdentityFixture();
            EnableAdmission(fixture);
            BaseEventState original = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, original);
            CollectUnownedTargets();
            BaseEventState changed = Event(s_id);
            changed.Severity!.Value = 999;

            AssertStatus(() => fixture.Manager.AdmitEvent(fixture.Context, changed),
                StatusCodes.BadSecurityChecksFailed);
            fixture.Manager.AdmitEvent(fixture.Context, Event(s_id));
            GC.KeepAlive(original);
        }

        /// <summary>
        /// Verifies that native state properties cannot reuse retained identity.
        /// </summary>
        /// <param name="audible">The audible flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void NativeStatePropertiesCannotReuseRetainedIdentity(bool audible)
        {
            using var fixture = new IdentityFixture();
            EnableAdmission(fixture);
            LimitAlarmState condition = Condition(s_id);
            PropertyState<bool> property;
            if (audible)
            {
                condition.AudibleEnabled ??= PropertyState<bool>.With<VariantBuilder>(condition);
                condition.AudibleEnabled.BrowseName = QualifiedName.From(BrowseNames.AudibleEnabled);
                property = condition.AudibleEnabled;
            }
            else
            {
                condition.SuppressedOrShelved ??= PropertyState<bool>.With<VariantBuilder>(condition);
                condition.SuppressedOrShelved.BrowseName = QualifiedName.From(BrowseNames.SuppressedOrShelved);
                property = condition.SuppressedOrShelved;
            }
            property.Value = false;
            fixture.Manager.AdmitEvent(fixture.Context, condition);
            var retained = new InstanceStateSnapshot();
            retained.Initialize(fixture.Context, condition);
            fixture.Manager.AdmitEvent(fixture.Context, retained);

            property.Value = true;
            AssertStatus(() => fixture.Manager.AdmitEvent(fixture.Context, condition),
                StatusCodes.BadSecurityChecksFailed);
        }

        /// <summary>
        /// Verifies that legacy native conflict makes later optional admission unavailable.
        /// </summary>
        [Test]
        public void LegacyNativeConflictMakesLaterOptionalAdmissionUnavailable()
        {
            using var fixture = new IdentityFixture();
            BaseEventState first = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, first);
            BaseEventState changed = Event(s_id);
            changed.Severity!.Value = 999;
            fixture.Manager.AdmitEvent(fixture.Context, changed);

            Assert.That(fixture.Manager.EventIdentityAdmissionStatus, Is.EqualTo(StatusCodes.BadNotSupported));
            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_otherId, new Origin()).Dispose(),
                StatusCodes.BadNotSupported);
            GC.KeepAlive(first);
        }

        /// <summary>
        /// Verifies that a snapshot copied from its admitted occurrence is admitted with it.
        /// </summary>
        [Test]
        public void TransferredSnapshotIsAdmittedWithItsOccurrence()
        {
            using var fixture = new IdentityFixture();
            EnableAdmission(fixture);
            BaseEventState native = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, native);
            var snapshot = (BaseEventState)native.Clone();
            fixture.Manager.TransferEventIdentity(fixture.Context, native, snapshot);

            Assert.DoesNotThrow(() => fixture.Manager.AdmitEvent(fixture.Context, snapshot));
            BaseEventState other = Event(s_id);
            other.Severity!.Value = 999;
            AssertStatus(() => fixture.Manager.AdmitEvent(fixture.Context, other),
                StatusCodes.BadSecurityChecksFailed);
            GC.KeepAlive(native);
        }

        /// <summary>
        /// Verifies that the fields every item selects from a transferred snapshot share one
        /// stamp, which admits them and still rejects fields changed after admission, and
        /// that fields with their own values are stamped on their own.
        /// </summary>
        [Test]
        public void FieldsOfTransferredSnapshotShareOneStamp()
        {
            using var fixture = new IdentityFixture();
            EnableAdmission(fixture);
            BaseEventState native = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, native);
            var snapshot = (BaseEventState)native.Clone();
            fixture.Manager.TransferEventIdentity(fixture.Context, native, snapshot);
            Variant[] values = [s_id];

            object? shared = fixture.Manager.CreateSharedEventFieldsStamp(snapshot, values);
            QueuedEvent first = Register(fixture, snapshot, values, shared);
            QueuedEvent second = Register(fixture, snapshot, values, shared);
            QueuedEvent copy = Register(fixture, snapshot, [s_id], shared);

            Assert.That(shared, Is.Not.Null);
            Assert.That(first.AdmissionStamp, Is.SameAs(shared));
            Assert.That(second.AdmissionStamp, Is.SameAs(shared));
            Assert.That(copy.AdmissionStamp, Is.Not.Null.And.Not.SameAs(shared));
            Assert.DoesNotThrow(() => fixture.Manager.AdmitEventFields(first));
            Assert.DoesNotThrow(() => fixture.Manager.AdmitEventFields(copy));
            QueuedEvent changed = WithChangedFields(second, [s_otherId]);
            AssertStatus(() => fixture.Manager.AdmitEventFields(changed), StatusCodes.BadSecurityChecksFailed);
            GC.KeepAlive(native);
        }

        /// <summary>
        /// Verifies that an occurrence that is not a sealed snapshot has no shared stamp, so
        /// each item admits it itself.
        /// </summary>
        [Test]
        public void UnsealedOccurrenceHasNoSharedStamp()
        {
            using var fixture = new IdentityFixture();
            EnableAdmission(fixture);
            BaseEventState native = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, native);
            Variant[] values = [s_id];

            object? shared = fixture.Manager.CreateSharedEventFieldsStamp(native, values);
            QueuedEvent fields = Register(fixture, native, values, shared);

            Assert.That(shared, Is.Null);
            Assert.That(fields.AdmissionStamp, Is.Not.Null);
            Assert.DoesNotThrow(() => fixture.Manager.AdmitEventFields(fields));
        }

        /// <summary>
        /// Verifies that a snapshot that no longer matches its occurrence is not admitted with
        /// it, so the items it is queued to still see the conflict.
        /// </summary>
        [Test]
        public void SnapshotChangedBeforeTransferIsNotAdmittedWithItsOccurrence()
        {
            using var fixture = new IdentityFixture();
            EnableAdmission(fixture);
            BaseEventState native = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, native);
            var snapshot = (BaseEventState)native.Clone();
            snapshot.Severity!.Value = 999;
            fixture.Manager.TransferEventIdentity(fixture.Context, native, snapshot);

            AssertStatus(() => fixture.Manager.AdmitEvent(fixture.Context, snapshot),
                StatusCodes.BadSecurityChecksFailed);
            GC.KeepAlive(native);
        }

        /// <summary>
        /// Verifies that a changed snapshot still marks optional admission unavailable.
        /// </summary>
        [Test]
        public void ChangedSnapshotMakesLaterOptionalAdmissionUnavailable()
        {
            using var fixture = new IdentityFixture();
            BaseEventState native = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, native);
            var snapshot = (BaseEventState)native.Clone();
            snapshot.Severity!.Value = 999;
            fixture.Manager.TransferEventIdentity(fixture.Context, native, snapshot);
            fixture.Manager.AdmitEvent(fixture.Context, snapshot);

            Assert.That(fixture.Manager.EventIdentityAdmissionStatus, Is.EqualTo(StatusCodes.BadNotSupported));
            GC.KeepAlive(native);
        }

        /// <summary>
        /// Verifies that legacy unidentified fields cannot be forgotten when admission is requested.
        /// </summary>
        [Test]
        public void LegacyUnidentifiedFieldsCannotBeForgottenWhenAdmissionIsRequested()
        {
            using var fixture = new IdentityFixture();
            using MonitoredItem item = fixture.CreateItem();
            item.AsEvent().QueueEvent(new EventFieldList { EventFields = [s_id] });
            var notifications = new Queue<QueuedEvent>();
            using OperationContext context = NewContext();
            item.AsEvent().Publish(context, notifications, 8);

            Assert.That(notifications, Has.Count.EqualTo(1), "Legacy native output must not be silently dropped.");
            Assert.That(fixture.Manager.EventIdentityAdmissionStatus, Is.EqualTo(StatusCodes.BadNotSupported));
            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_otherId, new Origin()).Dispose(),
                StatusCodes.BadNotSupported);
        }

        /// <summary>
        /// Verifies that preselected fields cannot forge an admitted occurrence handle.
        /// </summary>
        [Test]
        public void PreselectedFieldsCannotForgeAnAdmittedOccurrenceHandle()
        {
            using var fixture = new IdentityFixture();
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(s_id, new Origin());
            BaseEventState state = Event(s_id);
            reservation.Attach(fixture.Context, state);
            using MonitoredItem item = fixture.CreateItem();

            AssertStatus(() => item.AsEvent().QueueEvent(new QueuedEvent(new EventFieldList { EventFields = [s_otherId] }, state)),
                StatusCodes.BadNotSupported);
        }

        /// <summary>
        /// Verifies that selected fields cannot change their identity after queue admission.
        /// </summary>
        [Test]
        public void SelectedFieldsCannotChangeTheirIdentityAfterQueueAdmission()
        {
            using var fixture = new IdentityFixture();
            EnableAdmission(fixture);
            using MonitoredItem item = fixture.CreateItem();
            item.AsEvent().QueueEvent(Event(s_id));
            var notifications = new Queue<QueuedEvent>();
            using OperationContext context = NewContext();
            item.AsEvent().Publish(context, notifications, 8);
            Assert.That(notifications, Has.Count.EqualTo(1));
            QueuedEvent fields = WithChangedFields(notifications.Dequeue(), [s_otherId]);

            AssertStatus(() => item.AsEvent().QueueEvent(fields), StatusCodes.BadSecurityChecksFailed);
        }

        /// <summary>
        /// Verifies that async event manager helper cannot bypass native ownership.
        /// </summary>
        [Test]
        public async Task AsyncEventManagerHelperCannotBypassNativeOwnershipAsync()
        {
            using var fixture = new IdentityFixture();
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(s_id, new Origin());
            using MonitoredItem item = fixture.CreateItem();
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager.Setup(manager => manager.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
            BaseEventState unowned = Event(s_id);
            await EventManager.ReportEventAsync(unowned, nodeManager.Object, [item.AsEvent()]).ConfigureAwait(false);

            var notifications = new Queue<QueuedEvent>();
            using OperationContext context = NewContext();
            item.AsEvent().Publish(context, notifications, 8);
            Assert.That(notifications, Is.Empty, "A rejected receiver must not queue an unowned occurrence.");
            AssertStatus(() => item.AsEvent().QueueEvent(unowned), StatusCodes.BadSecurityChecksFailed);

            BaseEventState owned = Event(s_id);
            reservation.Attach(fixture.Context, owned);
            await EventManager.ReportEventAsync(owned, nodeManager.Object, [item.AsEvent()]).ConfigureAwait(false);
            item.AsEvent().Publish(context, notifications, 8);
            Assert.That(notifications, Has.Count.EqualTo(1));
            Assert.That(notifications.Peek().EventFields[0].TryGetValue(out ByteString id), Is.True);
            Assert.That(id, Is.EqualTo(s_id));
            nodeManager.Verify(manager => manager.ValidateEventRolePermissionsAsync(
                item.AsEvent(), It.IsAny<IFilterTarget>(), CancellationToken.None), Times.Exactly(2));
        }

        /// <summary>
        /// Verifies that queued and published fields outlive their generation reservation.
        /// </summary>
        [Test]
        public void QueuedAndPublishedFieldsOutliveTheirGenerationReservation()
        {
            using var fixture = new IdentityFixture(1);
            using MonitoredItem item = fixture.CreateItem();
            EnqueueProjectedOccurrence(fixture, item);
            CollectUnownedTargets();
            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
            PublishAndKeepIdentity(fixture, item);
            CollectUnownedTargets();

            using EventManager.EventIdentityReservation reclaimed =
                fixture.Manager.ReserveEventIdentity(s_id, new Origin());
            BaseEventState replacement = Event(s_id);
            reclaimed.Attach(fixture.Context, replacement);
            fixture.Manager.AdmitEvent(fixture.Context, replacement);
            Assert.That(replacement.EventId!.Value, Is.EqualTo(s_id));
        }

        /// <summary>
        /// Verifies that sent message drain releases ownership before payload pool reuse.
        /// </summary>
        /// <param name="acknowledge">The acknowledge flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void SentMessageDrainReleasesOwnershipBeforePayloadPoolReuse(bool acknowledge)
        {
            using var fixture = new IdentityFixture(1);
            using MonitoredItem item = fixture.CreateItem();
            DrainSentMessage(fixture, item, acknowledge);
            CollectUnownedTargets();

            item.AsEvent().QueueEvent(Event(s_otherId));
            var notifications = new Queue<QueuedEvent>();
            using OperationContext context = NewContext();
            item.AsEvent().Publish(context, notifications, 8);
            Assert.That(notifications, Has.Count.EqualTo(1));
            Assert.That(notifications.Peek().EventFields[0].TryGetValue(out ByteString id), Is.True);
            Assert.That(id, Is.EqualTo(s_otherId));
        }

        /// <summary>
        /// Verifies that the identity stays registered until the last lease reference is released.
        /// </summary>
        [Test]
        public void IdentityIsReleasedOnlyByTheLastLeaseReference()
        {
            using var fixture = new IdentityFixture(1);
            using MonitoredItem item = fixture.CreateItem();
            SentMessageQueue sent = NewQueue(4);
            NotificationMessage message = PublishOccurrenceMessage(fixture, item, sent, out RentedNotificationArrays rented);

            _ = sent.Enqueue([message], [], out _, out _, out NotificationMessageLease lease, [rented]);
            Assert.That(sent.TryAcknowledge(message.SequenceNumber), Is.True);
            AssertIdentityHeld(fixture);

            lease.Release();
            AssertIdentityReleased(fixture);
        }

        /// <summary>
        /// Verifies that unsent messages dropped on queue overflow release their identity.
        /// </summary>
        [Test]
        public void UnsentOverflowDropReleasesIdentity()
        {
            using var fixture = new IdentityFixture(1);
            using MonitoredItem item = fixture.CreateItem();
            SentMessageQueue sent = NewQueue(1);
            NotificationMessage dropped = PublishOccurrenceMessage(fixture, item, sent, out RentedNotificationArrays rented);
            NotificationMessage kept = NewMessage(sent, null);

            _ = sent.Enqueue([dropped, kept], [], out _, out uint discarded, out NotificationMessageLease lease, [rented, default]);

            Assert.That(discarded, Is.EqualTo(1u));
            AssertIdentityReleased(fixture);
            lease.Release();
        }

        /// <summary>
        /// Verifies that eviction from the retransmission queue releases the identity once the response is done.
        /// </summary>
        [Test]
        public void RetransmissionEvictionReleasesIdentity()
        {
            using var fixture = new IdentityFixture(1);
            using MonitoredItem item = fixture.CreateItem();
            SentMessageQueue sent = NewQueue(1);
            NotificationMessage message = PublishOccurrenceMessage(fixture, item, sent, out RentedNotificationArrays rented);
            _ = sent.Enqueue([message], [], out _, out _, out NotificationMessageLease first, [rented]);
            AssertIdentityHeld(fixture);

            _ = sent.Enqueue([NewMessage(sent, null)], [], out _, out _, out NotificationMessageLease second);
            AssertIdentityHeld(fixture);

            first.Release();
            AssertIdentityReleased(fixture);
            second.Release();
        }

        /// <summary>
        /// Verifies that restored cloned messages do not release identity registered by another owner.
        /// </summary>
        [Test]
        public void RestoredMessageCloneDoesNotReleaseUnownedIdentity()
        {
            using var fixture = new IdentityFixture(1);
            using MonitoredItem item = fixture.CreateItem();
            Queue<QueuedEvent> published = PublishOccurrence(fixture, item);
            var restored = SentMessageQueue.CreateRestored(
                () => 1, 4, null,
                fixture.Context.Telemetry.CreateLogger<EventIdentityAdmissionTests>(),
                [NewMessage(NewQueue(4), published)],
                nextSequenceNumber: 10,
                lastSentMessage: 1);

            Assert.That(restored.TryAcknowledge(1), Is.True);
            restored.Clear();

            AssertIdentityHeld(fixture);
            GC.KeepAlive(published);
        }

        /// <summary>
        /// Verifies that keep-alive style messages without events are safe to enqueue, acknowledge and clear.
        /// </summary>
        [Test]
        public void MessagesWithoutEventsAreSafeAndKeepOtherIdentities()
        {
            using var fixture = new IdentityFixture(1);
            using MonitoredItem item = fixture.CreateItem();
            Queue<QueuedEvent> published = PublishOccurrence(fixture, item);
            SentMessageQueue sent = NewQueue(1);

            Assert.DoesNotThrow(() =>
            {
                _ = sent.Enqueue([NewMessage(sent, null)], [], out _, out _, out NotificationMessageLease a);
                _ = sent.Enqueue([NewMessage(sent, null)], [], out _, out _, out NotificationMessageLease b);
                a.Release();
                b.Release();
                _ = sent.TryAcknowledge(2);
                sent.Clear();
            });

            AssertIdentityHeld(fixture);
            GC.KeepAlive(published);
        }

        /// <summary>
        /// Verifies that independent servers do not share identity ownership.
        /// </summary>
        [Test]
        public void IndependentServersDoNotShareIdentityOwnership()
        {
            using var first = new IdentityFixture();
            using var second = new IdentityFixture();
            first.Manager.AdmitEvent(first.Context, Event(s_id));
            using EventManager.EventIdentityReservation reservation =
                second.Manager.ReserveEventIdentity(s_id, new Origin());
            BaseEventState projected = Event(s_id);
            reservation.Attach(second.Context, projected);
            second.Manager.AdmitEvent(second.Context, projected);
            Assert.That(projected.EventId!.Value, Is.EqualTo(s_id));
        }

        /// <summary>
        /// Verifies that retained target keeps identity after reservation disposal.
        /// </summary>
        [Test]
        public void RetainedTargetKeepsIdentityAfterReservationDisposal()
        {
            using var fixture = new IdentityFixture(1);
            LimitAlarmState retained = Condition(s_id);
            using (EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(s_id, new Origin()))
            {
                reservation.Attach(fixture.Context, retained);
            }
            CollectUnownedTargets();
            var refresh = new InstanceStateSnapshot();
            refresh.Initialize(fixture.Context, retained);
            fixture.Manager.AdmitEvent(fixture.Context, refresh);

            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
            GC.KeepAlive(retained);
            GC.KeepAlive(refresh);
        }

        /// <summary>
        /// When optional admission runs out of capacity, the events that follow are not tracked
        /// any more: they cause no exception, and later admission stays unavailable.
        /// </summary>
        [Test]
        public void ExhaustedOptionalAdmissionStopsTrackingEvents()
        {
            const int capacity = 16;
            using var fixture = new IdentityFixture(capacity);
            BaseEventState[] live = NewLiveEvents(fixture, capacity);
            BaseEventState next = Event(s_id);
            int exceptions = 0;
            int thread = Environment.CurrentManagedThreadId;
            void OnException(object? sender, FirstChanceExceptionEventArgs e)
            {
                if (Environment.CurrentManagedThreadId == thread)
                {
                    exceptions++;
                }
            }

            AppDomain.CurrentDomain.FirstChanceException += OnException;
            try
            {
                for (int ii = 0; ii < 100; ii++)
                {
                    fixture.Manager.AdmitEvent(fixture.Context, next);
                }
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= OnException;
            }

            Assert.That(exceptions, Is.LessThanOrEqualTo(1));
            Assert.That(fixture.Manager.EventIdentityAdmissionStatus, Is.EqualTo(StatusCodes.BadNotSupported));
            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_otherId, new Origin()).Dispose(),
                StatusCodes.BadNotSupported);
            GC.KeepAlive(live);
        }

        /// <summary>
        /// Required admission rejects every new event while the capacity is used up by live
        /// events, still admits the live ones, and recovers when they are gone.
        /// </summary>
        [Test]
        public void ExhaustedRequiredAdmissionRejectsUntilCapacityIsReclaimed()
        {
            using var fixture = new IdentityFixture(4);
            EnableAdmission(fixture);
            RejectWhileExhausted(fixture, 4);
            CollectUnownedTargets();

            Assert.DoesNotThrow(() => fixture.Manager.AdmitEvent(fixture.Context, Event(s_otherId)));
            Assert.That(fixture.Manager.EventIdentityAdmissionStatus, Is.EqualTo(StatusCodes.Good));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RejectWhileExhausted(IdentityFixture fixture, int capacity)
        {
            BaseEventState[] live = NewLiveEvents(fixture, capacity);
            for (int ii = 0; ii < 3; ii++)
            {
                AssertStatus(() => fixture.Manager.AdmitEvent(fixture.Context, Event(s_otherId)),
                    StatusCodes.BadTooManyOperations);
                foreach (BaseEventState e in live)
                {
                    fixture.Manager.AdmitEvent(fixture.Context, e);
                }
            }
        }

        private static BaseEventState[] NewLiveEvents(IdentityFixture fixture, int count)
        {
            BaseEventState[] live = [.. Enumerable.Range(0, count)
                .Select(_ => Event(Uuid.NewUuid().ToByteString()))];
            foreach (BaseEventState e in live)
            {
                fixture.Manager.AdmitEvent(fixture.Context, e);
            }
            return live;
        }

        private static void EnableAdmission(IdentityFixture fixture)
        {
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(s_otherId, new Origin());
        }

        private static void AssertStatus(Action action, StatusCode expected)
        {
            ServiceResultException? error = Assert.Throws<ServiceResultException>(() => action());
            Assert.That(error!.StatusCode, Is.EqualTo(expected));
        }

        private static BaseEventState Event(ByteString id)
        {
            var state = new BaseEventState(null) { TypeDefinitionId = ObjectTypeIds.BaseEventType };
            PopulateEvent(state, id);
            return state;
        }

        private static LimitAlarmState Condition(ByteString id)
        {
            var state = new LimitAlarmState(null)
            {
                NodeId = new NodeId("condition", 1),
                TypeDefinitionId = ObjectTypeIds.LimitAlarmType
            };
            PopulateEvent(state, id);
            state.BranchId = PropertyState<NodeId>.With<VariantBuilder>(state, NodeId.Null);
            state.Retain = PropertyState<bool>.With<VariantBuilder>(state, true);
            state.HighLimit = PropertyState<double>.With<VariantBuilder>(state, 100);
            state.BranchId.BrowseName = QualifiedName.From(BrowseNames.BranchId);
            state.Retain.BrowseName = QualifiedName.From(BrowseNames.Retain);
            state.HighLimit.BrowseName = QualifiedName.From(BrowseNames.HighLimit);
            return state;
        }

        private static void PopulateEvent(BaseEventState state, ByteString id)
        {
            state.EventId = PropertyState<ByteString>.With<VariantBuilder>(state, id);
            state.EventType = PropertyState<NodeId>.With<VariantBuilder>(state, state.TypeDefinitionId);
            state.SourceNode = PropertyState<NodeId>.With<VariantBuilder>(state, new NodeId("source", 1));
            state.SourceName = PropertyState<string>.With<VariantBuilder>(state, "source");
            state.Time = PropertyState<DateTimeUtc>.With<VariantBuilder>(state, s_time);
            state.ReceiveTime = PropertyState<DateTimeUtc>.With<VariantBuilder>(state, s_time);
            state.Message = PropertyState<LocalizedText>.With<VariantBuilder>(state, new LocalizedText("occurrence"));
            state.Severity = PropertyState<ushort>.With<VariantBuilder>(state, 412);
            state.EventId.BrowseName = QualifiedName.From(BrowseNames.EventId);
            state.EventType.BrowseName = QualifiedName.From(BrowseNames.EventType);
            state.SourceNode.BrowseName = QualifiedName.From(BrowseNames.SourceNode);
            state.SourceName.BrowseName = QualifiedName.From(BrowseNames.SourceName);
            state.Time.BrowseName = QualifiedName.From(BrowseNames.Time);
            state.ReceiveTime.BrowseName = QualifiedName.From(BrowseNames.ReceiveTime);
            state.Message.BrowseName = QualifiedName.From(BrowseNames.Message);
            state.Severity.BrowseName = QualifiedName.From(BrowseNames.Severity);
        }

        private static OperationContext NewContext()
        {
            return new OperationContext(
                new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
        }

        /// <summary>
        /// Admits a native occurrence without retaining its event target.
        /// </summary>
        /// <param name="fixture">The admission fixture.</param>
        /// <param name="eventId">The native EventId.</param>
        /// <returns>A weak reference used to verify that the target was collected.</returns>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference<BaseEventState> AdmitUnownedNativeOccurrence(
            IdentityFixture fixture, ByteString eventId)
        {
            BaseEventState state = Event(eventId);
            fixture.Manager.AdmitEvent(fixture.Context, state);
            return new WeakReference<BaseEventState>(state);
        }

        /// <summary>
        /// Queues a native occurrence without retaining its event target.
        /// </summary>
        /// <param name="fixture">The admission fixture.</param>
        /// <param name="item">The monitored item receiving the event.</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void QueueNativeOccurrence(IdentityFixture fixture, MonitoredItem item)
        {
            BaseEventState state = Event(s_id);
            fixture.Manager.AdmitEvent(fixture.Context, state);
            item.AsEvent().QueueEvent(state);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EnqueueProjectedOccurrence(IdentityFixture fixture, MonitoredItem item)
        {
            using EventManager.EventIdentityReservation reservation =
                fixture.Manager.ReserveEventIdentity(s_id, new Origin());
            BaseEventState state = Event(s_id);
            reservation.Attach(fixture.Context, state);
            item.AsEvent().QueueEvent(state);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PublishAndKeepIdentity(IdentityFixture fixture, MonitoredItem item)
        {
            var published = new Queue<QueuedEvent>();
            using OperationContext context = NewContext();
            item.AsEvent().Publish(context, published, 8);
            Assert.That(published, Has.Count.EqualTo(1));
            Assert.That(published.Peek().EventFields[0].TryGetValue(out ByteString id), Is.True);
            Assert.That(id, Is.EqualTo(s_id));
            CollectUnownedTargets();
            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
            GC.KeepAlive(published);
        }

        private static void CollectUnownedTargets()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Queue<QueuedEvent> PublishOccurrence(IdentityFixture fixture, MonitoredItem item)
        {
            EnqueueProjectedOccurrence(fixture, item);
            var published = new Queue<QueuedEvent>();
            using OperationContext context = NewContext();
            item.AsEvent().Publish(context, published, 8);
            Assert.That(published, Has.Count.EqualTo(1));
            return published;
        }

        private static SentMessageQueue NewQueue(uint capacity)
        {
            return new SentMessageQueue(
                () => 1, capacity, null,
                NUnitTelemetryContext.Create().CreateLogger<EventIdentityAdmissionTests>());
        }

        private static QueuedEvent Register(
            IdentityFixture fixture,
            IFilterTarget occurrence,
            ArrayOf<Variant> values,
            object? sharedStamp)
        {
            object? stamp = fixture.Manager.RegisterEventFields(values, occurrence, sharedStamp);
            return new QueuedEvent(new EventFieldList { EventFields = values }, occurrence, stamp);
        }

        /// <summary>
        /// Returns the queued event with other field values but the stamp of the original ones.
        /// </summary>
        private static QueuedEvent WithChangedFields(QueuedEvent queued, ArrayOf<Variant> values)
        {
            return new QueuedEvent(
                new EventFieldList { ClientHandle = queued.ClientHandle, EventFields = values },
                queued.Handle,
                queued.AdmissionStamp);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static NotificationMessage PublishNativeOccurrenceMessage(
            IdentityFixture fixture,
            MonitoredItem item,
            SentMessageQueue queue,
            out RentedNotificationArrays rented)
        {
            QueueNativeOccurrence(fixture, item);
            var published = new Queue<QueuedEvent>();
            using OperationContext context = NewContext();
            item.AsEvent().Publish(context, published, 8);
            Assert.That(published, Has.Count.EqualTo(1));
            return NewLeasedMessage(queue, published, out rented);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static NotificationMessage PublishOccurrenceMessage(
            IdentityFixture fixture,
            MonitoredItem item,
            SentMessageQueue queue,
            out RentedNotificationArrays rented)
        {
            return NewLeasedMessage(queue, PublishOccurrence(fixture, item), out rented);
        }

        /// <summary>
        /// Moves the published events into rented arrays as Subscription.ConstructMessage does,
        /// so only the message keeps their admission stamps.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static NotificationMessage NewLeasedMessage(
            SentMessageQueue queue,
            Queue<QueuedEvent> published,
            out RentedNotificationArrays rented)
        {
            int count = published.Count;
            var buffer = EventNotificationBuffer.Rent(count);
            EventFieldList[] events = buffer.Events;
            for (int ii = 0; ii < count; ii++)
            {
                QueuedEvent queued = published.Dequeue();
                events[ii] = queued.Fields;
                buffer.Stamps[ii] = queued.AdmissionStamp;
            }
            var message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
            message.SequenceNumber = queue.AssignSequenceNumber();
            message.NotificationData =
            [
                new ExtensionObject(new EventNotificationList
                {
                    Events = new ArrayOf<EventFieldList>(events.AsMemory(0, count))
                })
            ];
            rented = new RentedNotificationArrays(null, buffer);
            return message;
        }

        private static NotificationMessage NewMessage(SentMessageQueue queue, Queue<QueuedEvent>? published)
        {
            var message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
            message.SequenceNumber = queue.AssignSequenceNumber();
            if (published == null)
            {
                message.NotificationData = [];
                return message;
            }
            var events = new EventNotificationList { Events = published.Select(e => e.Fields).ToArrayOf() };
            message.NotificationData = [new ExtensionObject(events)];
            return message;
        }

        private static void AssertIdentityHeld(IdentityFixture fixture)
        {
            CollectUnownedTargets();
            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
        }

        private static void AssertIdentityReleased(IdentityFixture fixture)
        {
            CollectUnownedTargets();
            Assert.DoesNotThrow(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose());
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DrainSentMessage(IdentityFixture fixture, MonitoredItem item, bool acknowledge)
        {
            EnqueueProjectedOccurrence(fixture, item);
            var published = new Queue<QueuedEvent>();
            using OperationContext context = NewContext();
            item.AsEvent().Publish(context, published, 8);
            Assert.That(published, Has.Count.EqualTo(1));
            var sent = new SentMessageQueue(
                () => 1, 1, null,
                fixture.Context.Telemetry.CreateLogger<EventIdentityAdmissionTests>());
            NotificationMessage message = NewLeasedMessage(sent, published, out RentedNotificationArrays rented);
            _ = sent.Enqueue([message], [], out _, out _, out NotificationMessageLease lease, [rented]);
            lease.Release();
            CollectUnownedTargets();
            AssertStatus(() => fixture.Manager.ReserveEventIdentity(s_id, new Origin()).Dispose(),
                StatusCodes.BadSecurityChecksFailed);
            if (acknowledge)
            {
                Assert.That(sent.TryAcknowledge(message.SequenceNumber), Is.True);
            }
            else
            {
                sent.Clear();
            }
        }

        private sealed class Origin : IEventIdentitySource
        {
            /// <inheritdoc/>
            /// <param name="other">The event identity source.</param>
            public bool IsSameOccurrence(IEventIdentitySource other)
            {
                return ReferenceEquals(this, other);
            }
        }

        private sealed class TrustsAnyOrigin : IEventIdentitySource
        {
            /// <summary>
            /// Returns <c>true</c> from <c>IsSameOccurrence</c> for test support.
            /// </summary>
            public bool IsSameOccurrence(IEventIdentitySource other)
            {
                return true;
            }
        }

        private sealed class IdentityFixture : IDisposable
        {
            /// <summary>
            /// Initializes a new <c>IdentityFixture</c> instance.
            /// </summary>
            /// <param name="capacity">The capacity used to initialize the instance.</param>
            public IdentityFixture(int capacity = 16)
            {
                m_server = DeterministicServerMock.Create(out _);
                m_server.Setup(server => server.Telemetry).Returns(NUnitTelemetryContext.Create());
                var types = new TypeTable(m_server.Object.NamespaceUris);
                types.AddSubtype(ObjectTypeIds.BaseEventType, NodeId.Null);
                types.AddSubtype(ObjectTypeIds.ConditionType, ObjectTypeIds.BaseEventType);
                types.AddSubtype(ObjectTypeIds.LimitAlarmType, ObjectTypeIds.ConditionType);
                m_server.Setup(server => server.TypeTree).Returns(types);
                Context = new ServerSystemContext(m_server.Object);
                m_server.Setup(server => server.DefaultSystemContext).Returns(Context);
                Manager = new EventManager(m_server.Object, 8, 8,
                    new EventIdentityAdmissionOptions { MaxEventIdentities = capacity });
                m_server.Setup(server => server.EventManager).Returns(Manager);
            }

            /// <summary>
            /// Gets the manager for <c>IdentityFixture</c>.
            /// </summary>
            public EventManager Manager { get; }

            /// <summary>
            /// Gets the server system context for <c>IdentityFixture</c>.
            /// </summary>
            public ServerSystemContext Context { get; }

            public MonitoredItem CreateItem()
            {
                var request = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId
                    {
                        NodeId = ObjectIds.Server,
                        AttributeId = Attributes.EventNotifier
                    },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        QueueSize = 8,
                        ClientHandle = 1,
                        DiscardOldest = false
                    }
                };
                var filter = new EventFilter
                {
                    SelectClauses =
                    [
                        new SimpleAttributeOperand
                        {
                            TypeDefinitionId = ObjectTypeIds.BaseEventType,
                            BrowsePath = [QualifiedName.From(BrowseNames.EventId)],
                            AttributeId = Attributes.Value
                        }
                    ]
                };
                using OperationContext context = NewContext();
                return (MonitoredItem)Manager.CreateMonitoredItem(
                    context, new Mock<IAsyncNodeManager>().Object, null!, 1, new MonitoredItemIdFactory(),
                    TimestampsToReturn.Neither, 0, request, filter, false);
            }

            public void Dispose()
            {
                Manager.Dispose();
            }

            private readonly Mock<IServerInternal> m_server;
        }

        private static readonly ByteString s_id = ByteString.From(new byte[] { 0xD3, 0xC3, 0x01 });
        private static readonly ByteString s_otherId = ByteString.From(new byte[] { 0xD3, 0xC3, 0x02 });
        private static readonly DateTimeUtc s_time = new(2026, 9, 18, 12, 0, 0);
        private static readonly DateTimeUtc s_laterReceipt = new(2026, 9, 18, 12, 0, 20);
    }
}
