// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: test code; many disposables are ownership-transferred to test fixtures or short-lived,
// making CA2000 noisy without a real leak risk. Disabled file-level for the suite.
#pragma warning disable CA2000
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.State
{
    /// <summary>
    /// Part 9 compliance of the condition methods (shelving, Acknowledge, Confirm,
    /// AddComment, Respond) and of the event snapshot used to report conditions.
    /// </summary>
    [TestFixture]
    [Category("ConditionState")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class ConditionMethodComplianceTests
    {
        private ISystemContext m_context;
        private ITelemetryContext m_telemetry;

        [OneTimeSetUp]
        protected void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            var messageContext = ServiceMessageContext.Create(m_telemetry);
            messageContext.NamespaceUris.GetIndexOrAppend(Namespaces.OpcUa);
            m_context = new SystemContext(m_telemetry)
            {
                NamespaceUris = messageContext.NamespaceUris
            };
        }

        [OneTimeTearDown]
        protected void OneTimeTearDown()
        {
            (m_context as IDisposable)?.Dispose();
        }

        /// <summary>
        /// S1-1: a one shot shelve without MaxTimeShelved lasts until unshelved; it must
        /// neither overflow the unshelve timer nor expire after int.MaxValue milliseconds.
        /// </summary>
        [Test]
        public void OneShotShelveWithoutMaxTimeShelvedNeverExpires()
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out int[] timedUnshelveCount);

            Assert.DoesNotThrow(() => alarm.SetShelvingState(m_context, true, true, 0));

            Assert.That(alarm.UnshelveTime, Is.EqualTo(DateTime.MaxValue));
            Assert.That(alarm.ShelvingState!.UnshelveTime!.Value, Is.EqualTo(double.MaxValue));

            time.Advance(TimeSpan.FromDays(60));

            Assert.That(timedUnshelveCount[0], Is.Zero);
            Assert.That(alarm.ShelvingState.CurrentState!.Id!.Value,
                Is.EqualTo(ObjectIds.ShelvedStateMachineType_OneShotShelved));
        }

        /// <summary>
        /// Rejects deferred one-shot unshelving before changing alarm attributes or the shelving machine.
        /// </summary>
        [Test]
        public void DeferredOneShotUnshelvingDoesNotPartiallyChangeTheAlarm()
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out _);
            alarm.SetActiveState(m_context, true);
            alarm.SetShelvingState(m_context, true, true, 0);
            int notifications = 0;
            alarm.ActiveState!.Id!.StateChanged += (_, _, _) => notifications++;
            Assert.Throws<InvalidOperationException>(() => alarm.SetActiveState(
                m_context, false, clearChangeMasks: false, updateRetainState: false));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            Assert.That(alarm.ShelvingState!.CurrentState!.Id!.Value,
                Is.EqualTo(ObjectIds.ShelvedStateMachineType_OneShotShelved));
            Assert.That(notifications, Is.Zero);
        }

        /// <summary>
        /// S1-1: a timed shelve beyond the maximum timer due time expires at the requested
        /// time, not at int.MaxValue milliseconds.
        /// </summary>
        [Test]
        public void TimedShelveBeyondTimerRangeExpiresAtRequestedTime()
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out int[] timedUnshelveCount);
            double shelveTime = TimeSpan.FromDays(60).TotalMilliseconds;

            Assert.DoesNotThrow(() => alarm.SetShelvingState(m_context, true, false, shelveTime));

            time.Advance(TimeSpan.FromDays(50));
            Assert.That(timedUnshelveCount[0], Is.Zero);

            time.Advance(TimeSpan.FromDays(10) + TimeSpan.FromSeconds(1));
            Assert.That(timedUnshelveCount[0], Is.EqualTo(1));
        }

        /// <summary>
        /// A4-5: a backward step of the wall clock does not delay the timed unshelve; the
        /// shelve lasts the requested duration.
        /// </summary>
        [Test]
        public void TimedShelveIgnoresBackwardClockStep()
        {
            var time = new SteppedTimeProvider();
            TestAlarm alarm = CreateAlarm(time);
            alarm.ShelvingState = new ShelvedStateMachineState(alarm);
            alarm.ShelvingState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ShelvingState), default, false);
            alarm.ShelvingState.UnshelveTime = PropertyState<double>.With<VariantBuilder>(alarm.ShelvingState);
            int timedUnshelveCount = 0;
            alarm.OnTimedUnshelve = (_, _) =>
            {
                timedUnshelveCount++;
                return ServiceResult.Good;
            };

            alarm.SetShelvingState(m_context, true, false, TimeSpan.FromMinutes(10).TotalMilliseconds);

            time.Advance(TimeSpan.FromMinutes(5));
            time.Step = TimeSpan.FromHours(-1);
            time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

            Assert.That(timedUnshelveCount, Is.EqualTo(1));
        }

        /// <summary>
        /// A timer callback that was already waiting when the alarm was unshelved, deleted or shelved again
        /// does not end the shelving.
        /// </summary>
        [TestCase("Unshelve")]
        [TestCase("Delete")]
        [TestCase("ShelveAgain")]
        public void LateTimedUnshelveCallbackIsIgnored(string change)
        {
            var time = new CapturingTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out int[] timedUnshelveCount);
            alarm.SetShelvingState(m_context, true, false, 60_000);
            Action waiting = time.LastCallback!;
            time.Advance(TimeSpan.FromSeconds(59));

            switch (change)
            {
                case "Unshelve":
                    alarm.SetShelvingState(m_context, false, false, 0);
                    break;
                case "Delete":
                    alarm.Delete(m_context);
                    break;
                default:
                    alarm.SetShelvingState(m_context, true, false, 60_000);
                    break;
            }
            time.Advance(TimeSpan.FromSeconds(2));
            waiting();

            Assert.That(timedUnshelveCount[0], Is.Zero);
        }

        /// <summary>
        /// A handler that ends the expired shelving does not end the one a client starts at the same moment.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void TimedUnshelveHandlerOnlyEndsTheExpiredShelving(bool shelveAgain)
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out _);
            alarm.OnTimedUnshelve = (context, condition) =>
            {
                if (shelveAgain)
                {
                    // Stands for a client whose call comes between the expiry and the handler.
                    shelveAgain = false;
                    condition.SetShelvingState(context, true, false, 60_000);
                }
                condition.SetShelvingState(context, false, false, 0);
                return ServiceResult.Good;
            };
            NodeId expected = shelveAgain
                ? ObjectIds.ShelvedStateMachineType_TimedShelved
                : ObjectIds.ShelvedStateMachineType_Unshelved;
            alarm.SetShelvingState(m_context, true, false, 60_000);

            time.Advance(TimeSpan.FromSeconds(60));
            Assert.That(alarm.ShelvingState!.CurrentState!.Id!.Value, Is.EqualTo(expected));

            time.Advance(TimeSpan.FromSeconds(60));
            Assert.That(
                alarm.ShelvingState.CurrentState.Id.Value,
                Is.EqualTo(ObjectIds.ShelvedStateMachineType_Unshelved));
        }

        [Test]
        public void TimedUnshelveHandlerDoesNotChangeADeletedAlarm()
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out _);
            alarm.OnTimedUnshelve = (context, condition) =>
            {
                // Stands for a deletion that comes between the expiry and the change of the state.
                condition.Delete(context);
                condition.SetShelvingState(context, false, false, 0);
                return ServiceResult.Good;
            };
            alarm.SetShelvingState(m_context, true, false, 60_000);

            time.Advance(TimeSpan.FromSeconds(60));

            Assert.That(
                alarm.ShelvingState!.CurrentState!.Id!.Value,
                Is.EqualTo(ObjectIds.ShelvedStateMachineType_TimedShelved));
        }

        /// <summary>
        /// S1-5: the shelved state is named OneShotShelved (Part 9 Table 73), not after the method.
        /// </summary>
        [Test]
        public void OneShotShelvedStateHasTheStateName()
        {
            TestAlarm alarm = CreateShelvableAlarm(new FakeTimeProvider(), out _);

            alarm.SetShelvingState(m_context, true, true, 0);

            Assert.That(alarm.ShelvingState!.CurrentState!.Value.Text, Is.EqualTo(BrowseNames.OneShotShelved));
        }

        /// <summary>
        /// S1-3 addendum: a shelve whose handler throws is audited as failed.
        /// </summary>
        [Test]
        public void ThrowingShelveHandlerIsAuditedAsFailed()
        {
            TestAlarm alarm = CreateShelvableAlarm(new FakeTimeProvider(), out _);
            alarm.OnShelve = (_, _, _, _, _) => throw new InvalidOperationException("boom");
            List<IFilterTarget> events = MonitorEvents(alarm);

            Assert.Throws<InvalidOperationException>(
                () => alarm.CallTimedShelve(m_context, 1000));

            AuditConditionShelvingEventState audit = FindEvent<AuditConditionShelvingEventState>(events);
            Assert.That(audit.Status!.Value, Is.False);
        }

        /// <summary>
        /// S1-2: Acknowledge rejects unknown EventIds and already acknowledged states.
        /// </summary>
        [Test]
        public void AcknowledgeRejectsUnknownEventIdAndAlreadyAcked()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.SetAcknowledgedState(m_context, false);
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();

            ServiceResult unknown = alarm.CallAcknowledge(m_context, Uuid.NewUuid().ToByteString());
            Assert.That(unknown.StatusCode, Is.EqualTo(StatusCodes.BadEventIdUnknown));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);

            ServiceResult first = alarm.CallAcknowledge(m_context, alarm.EventId.Value);
            Assert.That(ServiceResult.IsGood(first), Is.True, first.ToString());
            Assert.That(alarm.AckedState.Id.Value, Is.True);

            ServiceResult second = alarm.CallAcknowledge(m_context, alarm.EventId.Value);
            Assert.That(second.StatusCode, Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
        }

        /// <summary>
        /// S1-2: Confirm rejects unknown EventIds and already confirmed states.
        /// </summary>
        [Test]
        public void ConfirmRejectsUnknownEventIdAndAlreadyConfirmed()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            alarm.SetConfirmedState(m_context, false);
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();

            ServiceResult unknown = alarm.CallConfirm(m_context, Uuid.NewUuid().ToByteString());
            Assert.That(unknown.StatusCode, Is.EqualTo(StatusCodes.BadEventIdUnknown));
            Assert.That(alarm.ConfirmedState.Id!.Value, Is.False);

            ByteString confirmedEventId = alarm.EventId.Value;
            ServiceResult first = alarm.CallConfirm(m_context, confirmedEventId);
            Assert.That(ServiceResult.IsGood(first), Is.True, first.ToString());
            Assert.That(alarm.ConfirmedState.Id.Value, Is.True);

            ServiceResult second = alarm.CallConfirm(m_context, alarm.EventId.Value);
            Assert.That(second.StatusCode, Is.EqualTo(StatusCodes.BadConditionBranchAlreadyConfirmed));

            // the EventId of the confirmed state stays "already confirmed" after a new state was reported.
            alarm.EventId.Value = Uuid.NewUuid().ToByteString();
            ServiceResult stale = alarm.CallConfirm(m_context, confirmedEventId);
            Assert.That(stale.StatusCode, Is.EqualTo(StatusCodes.BadConditionBranchAlreadyConfirmed));
        }

        /// <summary>
        /// A4-3: an EventId superseded by a later state change (here AddComment) still
        /// identifies its unacknowledged state, so Acknowledge and Confirm accept it.
        /// </summary>
        [Test]
        public void SupersededEventIdOfUnackedStateCanBeAcknowledgedAndConfirmed()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            alarm.SetConfirmedState(m_context, true);
            alarm.SetAcknowledgedState(m_context, false);
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            MonitorEvents(alarm);
            ByteString t1 = alarm.EventId.Value;

            ServiceResult comment = alarm.CallAddComment(m_context, t1, LocalizedText.From("x"));
            Assert.That(ServiceResult.IsGood(comment), Is.True, comment.ToString());
            Assert.That(alarm.EventId.Value, Is.Not.EqualTo(t1));

            ServiceResult ack = alarm.CallAcknowledge(m_context, t1);
            Assert.That(ServiceResult.IsGood(ack), Is.True, ack.ToString());
            Assert.That(alarm.AckedState!.Id!.Value, Is.True);

            ServiceResult again = alarm.CallAcknowledge(m_context, t1);
            Assert.That(again.StatusCode, Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));

            // the acknowledgement left the condition unconfirmed; comment again, confirm the old EventId.
            ByteString t2 = alarm.EventId.Value;
            comment = alarm.CallAddComment(m_context, t2, LocalizedText.From("y"));
            Assert.That(ServiceResult.IsGood(comment), Is.True, comment.ToString());

            ServiceResult confirm = alarm.CallConfirm(m_context, t2);
            Assert.That(ServiceResult.IsGood(confirm), Is.True, confirm.ToString());
            Assert.That(alarm.ConfirmedState.Id!.Value, Is.True);

            // a new unacknowledged state does not make the acknowledged EventId acknowledgeable again.
            alarm.SetAcknowledgedState(m_context, false);
            ServiceResult stale = alarm.CallAcknowledge(m_context, t1);
            Assert.That(stale.StatusCode, Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(alarm.AckedState.Id.Value, Is.False);
        }

        /// <summary>
        /// A4-3: a branch EventId superseded by a comment on the branch acknowledges the branch.
        /// </summary>
        [Test]
        public void SupersededBranchEventIdAcknowledgesTheBranch()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            MonitorEvents(alarm);

            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            Assert.That(branch, Is.Not.Null);
            ((AcknowledgeableConditionState)branch).SetAcknowledgedState(m_context, false);
            ByteString b1 = branch.EventId!.Value;

            ServiceResult comment = alarm.CallAddComment(m_context, b1, LocalizedText.From("branch"));
            Assert.That(ServiceResult.IsGood(comment), Is.True, comment.ToString());
            Assert.That(branch.EventId.Value, Is.Not.EqualTo(b1));

            ServiceResult ack = alarm.CallAcknowledge(m_context, b1);
            Assert.That(ServiceResult.IsGood(ack), Is.True, ack.ToString());
            Assert.That(((AcknowledgeableConditionState)branch).AckedState!.Id!.Value, Is.True);
            Assert.That(alarm.GetBranchCount(), Is.Zero);

            ServiceResult again = alarm.CallAcknowledge(m_context, b1);
            Assert.That(again.StatusCode, Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
        }

        /// <summary>
        /// A4-4: a comment on a branch re-keys the branch table by the new EventId, so the
        /// branch is held (and refreshed) once and Acknowledge + Confirm remove it for good.
        /// </summary>
        [Test]
        public void BranchCommentKeepsBranchTableKeyedByCurrentEventId()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            alarm.SetConfirmedState(m_context, true);
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            MonitorEvents(alarm);

            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;
            Assert.That(branch, Is.Not.Null);
            branch.SetAcknowledgedState(m_context, false);
            branch.SetConfirmedState(m_context, false);
            ByteString b1 = branch.EventId!.Value;

            ServiceResult comment = alarm.CallAddComment(m_context, b1, LocalizedText.From("branch"));
            Assert.That(ServiceResult.IsGood(comment), Is.True, comment.ToString());
            Assert.That(branch.EventId.Value, Is.Not.EqualTo(b1));
            Assert.That(alarm.GetBranches().Keys, Is.EquivalentTo(new[] { branch.EventId.Value.ToHexString() }));

            ServiceResult ack = alarm.CallAcknowledge(m_context, branch.EventId.Value);
            Assert.That(ServiceResult.IsGood(ack), Is.True, ack.ToString());
            Assert.That(alarm.GetBranchCount(), Is.EqualTo(1));

            alarm.Retain!.Value = true;
            var refreshed = new List<IFilterTarget>();
            alarm.ConditionRefresh(m_context, refreshed, true);
            Assert.That(refreshed.FindAll(e => ReferenceEquals(e, branch)), Has.Count.EqualTo(1));

            ServiceResult confirm = alarm.CallConfirm(m_context, branch.EventId.Value);
            Assert.That(ServiceResult.IsGood(confirm), Is.True, confirm.ToString());
            Assert.That(alarm.GetBranchCount(), Is.Zero);
        }

        /// <summary>
        /// The EventId of the state that ended acknowledges the branch, not the next state of the condition. The
        /// first event of the branch has the time of the change, and its handler finds the branch.
        /// </summary>
        [Test]
        public void CreateBranchMovesTheEventIdsOfTheEndedStateToTheBranch([Values] bool autoReport)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = autoReport;
            alarm.SetAcknowledgedState(m_context, false);
            ByteString ended = alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            var found = new List<ConditionState?>();
            MonitorEvents(alarm);
            alarm.OnReportEvent = (_, _, e) =>
            {
                if (e is InstanceStateSnapshot snapshot)
                {
                    found.Add(alarm.GetBranch(snapshot.ConditionEventId));
                }
            };
            DateTimeUtc time = DateTimeUtc.Now + TimeSpan.FromMinutes(1);

            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42), time)!;

            Assert.That(alarm.EventId.Value, Is.Not.EqualTo(ended));
            Assert.That(branch.EventId!.Value, Is.Not.EqualTo(ended));
            Assert.That(branch.EventId.Value, Is.Not.EqualTo(alarm.EventId.Value));
            if (autoReport)
            {
                Assert.That(found, Is.EqualTo(new[] { branch }));
                Assert.That(branch.Time!.Value, Is.EqualTo(time));
            }
            ServiceResult acknowledge = alarm.CallAcknowledge(m_context, ended);
            Assert.That(ServiceResult.IsGood(acknowledge), Is.True, acknowledge.ToString());
            Assert.That(branch.AckedState!.Id!.Value, Is.True);
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
            Assert.That(alarm.GetBranchCount(), Is.Zero);
        }

        /// <summary>
        /// Each branch is reported a last time with Retain false, and the condition that only the branches
        /// retained too (Part 9 5.5.2). The EventIds of the branches are unknown afterwards.
        /// </summary>
        [Test]
        public void EndBranchesReportsTheEndOfTheBranches([Values] bool acknowledgeCondition)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.SetAcknowledgedState(m_context, false);
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            ConditionState first = alarm.CreateBranch(m_context, new NodeId(42))!;
            ConditionState second = alarm.CreateBranch(m_context, new NodeId(43))!;
            alarm.SetAcknowledgedState(m_context, acknowledgeCondition);
            Assert.That(alarm.Retain!.Value, Is.True);
            List<IFilterTarget> events = MonitorEvents(alarm);

            alarm.EndBranches(m_context);
            alarm.EndBranches(m_context);

            Assert.That(alarm.GetBranchCount(), Is.Zero);
            Assert.That(alarm.Retain.Value, Is.EqualTo(!acknowledgeCondition));
            ConditionState[] expected = acknowledgeCondition ? [first, second, alarm] : [first, second];
            Assert.That(
                events.OfType<InstanceStateSnapshot>().Select(e => e.Handle), Is.EquivalentTo(expected));
            Assert.That(expected.Select(condition => condition.Retain!.Value), Is.All.False);
            Assert.That(
                alarm.CallAcknowledge(m_context, first.EventId!.Value).StatusCode,
                Is.EqualTo(StatusCodes.BadEventIdUnknown));
        }

        /// <summary>
        /// A branch that is confirmed while the event of its acknowledgement is delivered stays removed.
        /// </summary>
        [Test]
        public void BranchConfirmedBeforeItsAcknowledgementReturnsStaysRemoved()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            alarm.SetConfirmedState(m_context, true);
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            MonitorEvents(alarm);
            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;
            branch.SetAcknowledgedState(m_context, false);
            branch.SetConfirmedState(m_context, false);
            ServiceResult? confirm = null;
            NodeStateReportEventHandler? onReport = (_, _, _) =>
            {
                if (confirm == null && branch.AckedState!.Id!.Value)
                {
                    confirm = ServiceResult.Good;
                    confirm = alarm.CallConfirm(m_context, branch.EventId!.Value);
                }
            };
            alarm.OnReportEvent = onReport;
            branch.OnReportEvent = onReport;

            ServiceResult acknowledge = alarm.CallAcknowledge(m_context, branch.EventId!.Value);

            Assert.That(ServiceResult.IsGood(acknowledge), Is.True, acknowledge.ToString());
            Assert.That(confirm, Is.Not.Null);
            Assert.That(ServiceResult.IsGood(confirm), Is.True, confirm!.ToString());
            Assert.That(branch.ConfirmedState!.Id!.Value, Is.True);
            Assert.That(alarm.GetBranchCount(), Is.Zero);
        }

        /// <summary>
        /// The timer that counts the UnshelveTime down publishes only that variable.
        /// </summary>
        [Test]
        public void UnshelveTimeUpdateLeavesOtherChangesAlone()
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out _);
            alarm.SetShelvingState(m_context, true, false, 60_000);
            alarm.SetSeverity(m_context, EventSeverity.High, clearChangeMasks: false);
            int severities = 0;
            int unshelveTimes = 0;
            alarm.Severity!.StateChanged += (_, _, _) => severities++;
            alarm.ShelvingState!.UnshelveTime!.StateChanged += (_, _, _) => unshelveTimes++;

            time.Advance(TimeSpan.FromSeconds(30));

            Assert.That(unshelveTimes, Is.GreaterThan(0));
            Assert.That(severities, Is.Zero);
            Assert.That(alarm.Severity.ChangeMasks, Is.Not.EqualTo(NodeStateChangeMasks.None));
            alarm.SetShelvingState(m_context, false, false, 0);
            Assert.That(severities, Is.EqualTo(1));
        }

        /// <summary>
        /// An observer of the countdown that reads the time during a transition of another thread waits for the
        /// transition, and that transition still reports the variable itself.
        /// </summary>
        [Test]
        public async Task UnshelveTimeUpdateDoesNotPublishAPartOfATransitionAsync()
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out _);
            alarm.SetShelvingState(m_context, true, false, 60_000);
            PropertyState<double> unshelveTime = alarm.ShelvingState!.UnshelveTime!;
            using var changing = new ManualResetEventSlim();
            using var reading = new ManualResetEventSlim();
            Task? transition = null;
            Variant read = default;
            EventSeverity severity = default;
            int unshelveTimes = 0;
            unshelveTime.StateChanged += (context, _, _) =>
            {
                if (++unshelveTimes > 1)
                {
                    return;
                }
                transition = Task.Run(() =>
                {
                    using (alarm.EnterTransition(context))
                    {
                        alarm.SetShelvingState(context, false, false, 0);
                        changing.Set();
                        reading.Wait(TimeSpan.FromSeconds(10));
                        Thread.Sleep(100);
                        alarm.SetSeverity(context, EventSeverity.High);
                    }
                });
                changing.Wait(TimeSpan.FromSeconds(10));
                reading.Set();
                alarm.CallReadUnshelveTime(context, ref read);
                severity = (EventSeverity)alarm.Severity!.Value;
            };

            time.Advance(TimeSpan.FromSeconds(1));
            await transition!.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            Assert.That(read, Is.EqualTo(new Variant(0.0)));
            Assert.That(severity, Is.EqualTo(EventSeverity.High), "the transition ended before the read");
            Assert.That(unshelveTimes, Is.EqualTo(2));
            Assert.That(unshelveTime.ChangeMasks, Is.EqualTo(NodeStateChangeMasks.None));
        }

        /// <summary>
        /// The countdown leaves a new UnshelveTime to the notification of the transition that wrote it.
        /// </summary>
        [Test]
        public void UnshelveTimeUpdateLeavesTheVariableToARunningNotification()
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out _);
            PropertyState<double> unshelveTime = alarm.ShelvingState!.UnshelveTime!;
            int unshelveTimes = 0;
            int early = -1;
            unshelveTime.StateChanged += (_, _, _) => unshelveTimes++;
            // One of the other children is notified before the shelving state.
            var children = new List<BaseInstanceState>();
            alarm.GetChildren(m_context, children);
            foreach (BaseInstanceState child in children)
            {
                if (!ReferenceEquals(child, alarm.ShelvingState))
                {
                    child.UpdateChangeMasks(NodeStateChangeMasks.Value);
                    child.StateChanged += (_, _, _) =>
                    {
                        if (early < 0 && unshelveTime.ChangeMasks != NodeStateChangeMasks.None)
                        {
                            time.Advance(TimeSpan.FromSeconds(5));
                            early = unshelveTimes;
                        }
                    };
                }
            }

            alarm.SetShelvingState(m_context, true, false, 60_000);

            Assert.That(early, Is.Zero);
            Assert.That(unshelveTimes, Is.EqualTo(1));
            Assert.That(unshelveTime.Value, Is.EqualTo(55_000));
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(unshelveTimes, Is.GreaterThan(1), "the countdown goes on");
        }

        /// <summary>
        /// A transition of the limit state whose callback changes the alarm and a change of the alarm that sets the
        /// limit state take the locks of both in the same order.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task CallbackOfTheLimitStateCanChangeTheAlarmAsync(bool before)
        {
            var alarm = new ExclusiveLimitAlarmState(null!);
            alarm.Create(m_context, new NodeId(1), QualifiedName.From("Alarm"), default, true);
            alarm.SetEnableState(m_context, true);
            alarm.SetLimitState(m_context, LimitAlarmStates.High);
            using var inCallback = new ManualResetEventSlim();
            using var changing = new ManualResetEventSlim();
            int reported = -1;
            int severities = 0;
            alarm.Severity!.StateChanged += (_, _, _) => severities++;
            StateMachineTransitionHandler handler = (context, _, _, _, _, _) =>
            {
                inCallback.Set();
                changing.Wait(TimeSpan.FromSeconds(10));
                Thread.Sleep(100);
                alarm.SetSeverity(context, EventSeverity.High);
                reported = severities;
                return ServiceResult.Good;
            };
            if (before)
            {
                alarm.LimitState!.OnBeforeTransition = handler;
            }
            else
            {
                alarm.LimitState!.OnAfterTransition = handler;
            }

            Task<ServiceResult> transition = Task.Run(() => alarm.LimitState.DoTransition(
                m_context, Objects.ExclusiveLimitStateMachineType_HighToHighHigh, 0, default, []));
            var change = Task.Run(() =>
            {
                inCallback.Wait(TimeSpan.FromSeconds(10));
                changing.Set();
                alarm.SetLimitState(m_context, LimitAlarmStates.Low);
            });

            ServiceResult result = await transition.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            await change.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(reported, Is.Zero, "observers are not notified while the alarm is locked");
            Assert.That(severities, Is.EqualTo(1));
            Assert.That(
                alarm.LimitState.CurrentState!.Id!.Value,
                Is.EqualTo(ObjectIds.ExclusiveLimitStateMachineType_Low));
        }

        /// <summary>
        /// The sinks of the events and changes of a limit state run when the alarm is free, in the order of the
        /// transitions.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task SinkOfTheLimitStateCanChangeTheAlarmOnAnotherThreadAsync(bool eventSink)
        {
            var alarm = new ExclusiveLimitAlarmState(null!);
            alarm.Create(m_context, new NodeId(1), QualifiedName.From("Alarm"), default, true);
            alarm.SetEnableState(m_context, true);
            alarm.SetLimitState(m_context, LimitAlarmStates.High);
            alarm.ClearChangeMasks(m_context, true);
            ExclusiveLimitStateMachineState machine = alarm.LimitState!;
            machine.SetAreEventsMonitored(m_context, true, true);
            int sinks = 0;
            async ValueTask ChangeAsync()
            {
                sinks++;
                await Task.Run(() => alarm.SetSeverity(m_context, EventSeverity.High)).ConfigureAwait(false);
            }
            if (eventSink)
            {
                machine.OnReportEventAsync = (_, _, _, _) => ChangeAsync();
            }
            else
            {
                machine.CurrentState!.OnStateChangedAsync = (_, _, _, _) => ChangeAsync();
            }

            var transition = Task.Run(() =>
            {
                ServiceResult result = machine.DoCause(m_context, new MethodState(machine), 1, default, []);
                Assert.That(ServiceResult.IsBad(result), Is.True, "the machine has no causes");
                machine.SetActive(m_context, false);
            });
            await transition.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);

            Assert.That(sinks, Is.Positive);
            Assert.That(alarm.Severity!.Value, Is.EqualTo((ushort)EventSeverity.High));
        }

        /// <summary>
        /// A sink of the limit state that fails does not keep the observers of the alarm from their notification,
        /// and the caller gets the failure.
        /// </summary>
        [Test]
        public void FailureOfASinkOfTheLimitStateReachesTheCaller()
        {
            var alarm = new ExclusiveLimitAlarmState(null!);
            alarm.Create(m_context, new NodeId(1), QualifiedName.From("Alarm"), default, true);
            alarm.SetEnableState(m_context, true);
            alarm.SetLimitState(m_context, LimitAlarmStates.High);
            alarm.ClearChangeMasks(m_context, true);
            int severities = 0;
            alarm.Severity!.StateChanged += (_, _, _) => severities++;
            bool rejected = false;
            alarm.LimitState!.StateChanged += (_, _, _) =>
            {
                if (!rejected)
                {
                    rejected = true;
                    throw new InvalidOperationException("rejected");
                }
            };
            alarm.LimitState.Description = LocalizedText.From("changed");

            Assert.That(
                () =>
                {
                    using (alarm.EnterTransition(m_context))
                    {
                        alarm.SetSeverity(m_context, EventSeverity.High);
                        alarm.LimitState.PublishChanges(m_context, alarm.LimitState);
                    }
                },
                Throws.InvalidOperationException);
            Assert.That(severities, Is.EqualTo(1));
        }

        /// <summary>
        /// Methods that are added later are bound without another run of the life cycle of a derived class.
        /// </summary>
        [Test]
        public void AddedMethodIsBoundWithoutTheLifecycle()
        {
            TestAlarm alarm = CreateAlarm();
            int created = alarm.Created;
            alarm.AddSuppress(m_context);

            alarm.BindAddedMethods();

            Assert.That(alarm.Suppress!.OnCall, Is.Not.Null);
            Assert.That(alarm.Created, Is.EqualTo(created));
        }

        /// <summary>
        /// A4-4: replacing or removing a branch entry by EventId never leaves a second entry
        /// of the same branch behind.
        /// </summary>
        [Test]
        public void ReplaceAndRemoveBranchEventKeepOneEntryPerBranch()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();

            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            Assert.That(branch, Is.Not.Null);
            ByteString b1 = branch.EventId!.Value;
            ServiceResult comment = alarm.CallAddComment(m_context, b1, LocalizedText.From("branch"));
            Assert.That(ServiceResult.IsGood(comment), Is.True, comment.ToString());

            // an original EventId the table does not hold must not leave the old entry behind.
            alarm.CallReplaceBranchEvent(Uuid.NewUuid().ToByteString(), branch);
            Assert.That(alarm.GetBranchCount(), Is.EqualTo(1));

            alarm.CallRemoveBranchEvent(branch.EventId.Value);
            Assert.That(alarm.GetBranchCount(), Is.Zero);
        }

        /// <summary>
        /// S1-3: AddComment rejects unknown EventIds and a branch comment only goes to the branch.
        /// </summary>
        [Test]
        public void AddCommentTargetsTheIdentifiedEventOnly()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            alarm.SetComment(m_context, LocalizedText.From("trunk"), "user");

            ServiceResult unknown = alarm.CallAddComment(
                m_context, Uuid.NewUuid().ToByteString(), LocalizedText.From("lost"));
            Assert.That(unknown.StatusCode, Is.EqualTo(StatusCodes.BadEventIdUnknown));
            Assert.That(alarm.Comment!.Value.Text, Is.EqualTo("trunk"));

            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            Assert.That(branch, Is.Not.Null);

            ServiceResult result = alarm.CallAddComment(
                m_context, branch.EventId!.Value, LocalizedText.From("branch"));

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(branch.Comment!.Value.Text, Is.EqualTo("branch"));
            Assert.That(alarm.Comment.Value.Text, Is.EqualTo("trunk"));
        }

        /// <summary>
        /// S1-6: selecting the NodeId attribute of a Variable returns its NodeId, not its Value,
        /// and a path below a SetChildValue leaf yields null instead of throwing.
        /// </summary>
        [Test]
        public void SnapshotReturnsNodeIdAttributeOfVariables()
        {
            TestAlarm alarm = CreateAlarm();
            Assert.That(alarm.EnabledState!.NodeId.IsNull, Is.False);

            var snapshot = new InstanceStateSnapshot();
            snapshot.Initialize(m_context, alarm);

            Variant nodeId = snapshot.GetAttributeValue(
                null!,
                default,
                [QualifiedName.From(BrowseNames.EnabledState)],
                Attributes.NodeId,
                default);
            Assert.That(nodeId, Is.EqualTo(new Variant(alarm.EnabledState.NodeId)));

            Variant conditionId = snapshot.GetAttributeValue(null!, default, [], Attributes.NodeId, default);
            Assert.That(conditionId, Is.EqualTo(new Variant(alarm.NodeId)));

            snapshot.SetChildValue(QualifiedName.From("Leaf"), NodeClass.Variable, Variant.From(5));
            Variant below = default;
            Assert.DoesNotThrow(() => below = snapshot.GetAttributeValue(
                null!,
                default,
                [QualifiedName.From("Leaf"), QualifiedName.From("Below")],
                Attributes.Value,
                default));
            Assert.That(below.IsNull, Is.True);
        }

        /// <summary>
        /// S1-7: AuditConditionRespondEvent.SelectedResponse is a UInt32 (Part 9 Table 125).
        /// </summary>
        [Test]
        public void RespondAuditEventCarriesUInt32SelectedResponse()
        {
            var dialog = new TestDialog(null!);
            dialog.Create(m_context, new NodeId(2), QualifiedName.From("Dialog"), default, true);
            dialog.SetEnableState(m_context, true);
            dialog.DialogState!.Id!.Value = true;
            dialog.ResponseOptionSet!.Value = [LocalizedText.From("Yes"), LocalizedText.From("No")];
            dialog.OnRespond = (_, _, _) => ServiceResult.Good;
            List<IFilterTarget> events = MonitorEvents(dialog);

            ServiceResult result = dialog.CallRespond(m_context, 1);
            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());

            AuditConditionRespondEventState audit = FindEvent<AuditConditionRespondEventState>(events);
            var property = audit.FindChild(
                m_context, QualifiedName.From(BrowseNames.SelectedResponse)) as BaseVariableState;
            Assert.That(property, Is.Not.Null);
            Variant selected = property.WrappedValue;
            Assert.That(selected.TypeInfo.BuiltInType, Is.EqualTo(BuiltInType.UInt32));
            Assert.That(selected, Is.EqualTo(Variant.From(1u)));
        }

        /// <summary>
        /// A4-8: a rejected negative response is not audited as the valid option 0.
        /// </summary>
        [Test]
        public void RejectedNegativeRespondIsNotAuditedAsOptionZero()
        {
            var dialog = new TestDialog(null!);
            dialog.Create(m_context, new NodeId(2), QualifiedName.From("Dialog"), default, true);
            dialog.SetEnableState(m_context, true);
            dialog.DialogState!.Id!.Value = true;
            dialog.ResponseOptionSet!.Value = [LocalizedText.From("Yes"), LocalizedText.From("No")];
            dialog.OnRespond = (_, _, _) => ServiceResult.Good;
            List<IFilterTarget> events = MonitorEvents(dialog);

            ServiceResult result = dialog.CallRespond(m_context, -1);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadDialogResponseInvalid));

            AuditConditionRespondEventState audit = FindEvent<AuditConditionRespondEventState>(events);
            Assert.That(audit.Status!.Value, Is.False);
            var property = audit.FindChild(
                m_context, QualifiedName.From(BrowseNames.SelectedResponse)) as BaseVariableState;
            Assert.That(property == null || property.WrappedValue.IsNull, Is.True,
                property?.WrappedValue.ToString());
        }

        private TestAlarm CreateAlarm(TimeProvider? timeProvider = null)
        {
            var alarm = new TestAlarm(m_telemetry, null!, timeProvider!);
            alarm.Create(m_context, new NodeId(1), QualifiedName.From("Alarm"), default, true);
            alarm.SetEnableState(m_context, true);
            return alarm;
        }

        private TestAlarm CreateShelvableAlarm(FakeTimeProvider time, out int[] timedUnshelveCount)
        {
            TestAlarm alarm = CreateAlarm(time);
            alarm.ShelvingState = new ShelvedStateMachineState(alarm);
            alarm.ShelvingState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ShelvingState), default, false);
            alarm.ShelvingState.UnshelveTime = PropertyState<double>.With<VariantBuilder>(alarm.ShelvingState);

            int[] count = new int[1];
            alarm.OnTimedUnshelve = (_, _) =>
            {
                count[0]++;
                return ServiceResult.Good;
            };
            alarm.OnShelve = (context, a, shelving, oneShot, shelvingTime) =>
            {
                a.SetShelvingState(context, shelving, oneShot, shelvingTime);
                return ServiceResult.Good;
            };
            timedUnshelveCount = count;
            return alarm;
        }

        private List<IFilterTarget> MonitorEvents(ConditionState condition)
        {
            var events = new List<IFilterTarget>();
            condition.SetAreEventsMonitored(m_context, true, false);
            condition.OnReportEvent = (_, _, e) => events.Add(e);
            return events;
        }

        private static T FindEvent<T>(List<IFilterTarget> events)
            where T : class
        {
            foreach (IFilterTarget e in events)
            {
                if (e is T match)
                {
                    return match;
                }
            }

            Assert.Fail($"No {typeof(T).Name} was reported.");
            return null!;
        }

        /// <summary>
        /// Exposes the protected method handlers of the alarm.
        /// </summary>
        private sealed class TestAlarm : AlarmConditionState
        {
            public TestAlarm(NodeState parent)
                : base(parent)
            {
            }

            public TestAlarm(ITelemetryContext telemetry, NodeState parent, TimeProvider timeProvider)
                : base(telemetry, parent, timeProvider)
            {
            }

            /// <summary>
            /// How often the life cycle callback ran.
            /// </summary>
            public int Created { get; private set; }

            protected override void OnAfterCreate(
                ISystemContext context, NodeState node, CancellationToken ct = default)
            {
                base.OnAfterCreate(context, node, ct);
                Created++;
            }

            public ServiceResult CallAcknowledge(ISystemContext context, ByteString eventId)
            {
                return OnAcknowledgeCalled(context, Acknowledge!, NodeId, eventId, LocalizedText.From("ack"));
            }

            public ServiceResult CallConfirm(ISystemContext context, ByteString eventId)
            {
                return OnConfirmCalled(context, new MethodState(this), NodeId, eventId, LocalizedText.From("confirm"));
            }

            public ServiceResult CallAddComment(ISystemContext context, ByteString eventId, LocalizedText comment)
            {
                return OnAddCommentCalled(context, AddComment!, NodeId, eventId, comment);
            }

            public void CallReplaceBranchEvent(ByteString originalEventId, ConditionState branch)
            {
                ReplaceBranchEvent(originalEventId, branch);
            }

            public void CallRemoveBranchEvent(ByteString eventId)
            {
                RemoveBranchEvent(eventId);
            }

            public ServiceResult CallReadUnshelveTime(ISystemContext context, ref Variant value)
            {
                return OnReadUnshelveTime(context, ShelvingState!.UnshelveTime!, ref value);
            }

            public ServiceResult CallTimedShelve(ISystemContext context, double shelvingTime)
            {
                return OnTimedShelve(context, ShelvingState!.TimedShelve ?? new MethodState(this), NodeId, shelvingTime);
            }
        }

        /// <summary>
        /// A fake time provider that keeps the callback of the last timer.
        /// </summary>
        private sealed class CapturingTimeProvider : FakeTimeProvider
        {
            public Action? LastCallback { get; private set; }

            public override ITimer CreateTimer(
                TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                LastCallback = () => callback(state);
                return base.CreateTimer(callback, state, dueTime, period);
            }
        }

        /// <summary>
        /// A fake time provider whose wall clock can be stepped while the monotonic
        /// timestamp and the timers keep running on the fake time.
        /// </summary>
        private sealed class SteppedTimeProvider : TimeProvider
        {
            private readonly FakeTimeProvider m_time = new();

            /// <summary>
            /// The offset applied to the wall clock.
            /// </summary>
            public TimeSpan Step { get; set; }

            public void Advance(TimeSpan delta)
            {
                m_time.Advance(delta);
            }

            public override DateTimeOffset GetUtcNow()
            {
                return m_time.GetUtcNow() + Step;
            }

            public override long GetTimestamp()
            {
                return m_time.GetTimestamp();
            }

            public override long TimestampFrequency => m_time.TimestampFrequency;

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                return m_time.CreateTimer(callback, state, dueTime, period);
            }
        }

        /// <summary>
        /// Exposes the protected Respond handler of the dialog.
        /// </summary>
        private sealed class TestDialog : DialogConditionState
        {
            public TestDialog(NodeState parent)
                : base(parent)
            {
            }

            public ServiceResult CallRespond(ISystemContext context, int selectedResponse)
            {
                return OnRespondCalled(context, Respond ?? new MethodState(this), NodeId, selectedResponse);
            }
        }
    }
}
