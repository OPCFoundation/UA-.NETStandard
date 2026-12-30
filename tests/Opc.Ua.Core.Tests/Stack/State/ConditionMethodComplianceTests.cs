// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: test code; many disposables are ownership-transferred to test fixtures or short-lived,
// making CA2000 noisy without a real leak risk. Disabled file-level for the suite.
#pragma warning disable CA2000
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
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
        /// The EventIds of the state that a branch keeps identify the branch (Part 9 §5.7.3), and those of
        /// an earlier state do not.
        /// </summary>
        [Test]
        public void EventIdsOfTheEndedStateAcknowledgeTheBranch()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, true);
            ByteString earlier = Report(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString first = Report(alarm);
            Assert.That(
                ServiceResult.IsGood(alarm.CallAddComment(m_context, first, LocalizedText.From("state"))), Is.True);
            ByteString commented = alarm.EventId!.Value;

            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            alarm.SetAcknowledgedState(m_context, false);
            Report(alarm);

            Assert.That(alarm.GetReportedCondition(earlier), Is.SameAs(alarm));
            Assert.That(alarm.GetReportedCondition(first), Is.SameAs(branch));
            Assert.That(alarm.GetReportedCondition(commented), Is.SameAs(branch));
            Assert.That(alarm.GetReportedCondition(branch.EventId!.Value), Is.SameAs(branch));
            Assert.That(alarm.GetReportedCondition(alarm.EventId.Value), Is.SameAs(alarm));
            Assert.That(alarm.GetReportedCondition(Uuid.NewUuid().ToByteString()), Is.Null);

            ServiceResult ack = alarm.CallAcknowledge(m_context, first);
            Assert.That(ServiceResult.IsGood(ack), Is.True, ack.ToString());
            Assert.That(((AcknowledgeableConditionState)branch).AckedState!.Id!.Value, Is.True);
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
            Assert.That(alarm.GetBranchCount(), Is.Zero);
            Assert.That(alarm.GetReportedCondition(first), Is.Null, "The branch is removed.");
            Assert.That(
                alarm.CallAcknowledge(m_context, commented).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
        }

        /// <summary>
        /// An EventId that is still the current one of the condition acknowledges the condition, also after
        /// a branch was created.
        /// </summary>
        [Test]
        public void CurrentEventIdAcknowledgesTheConditionAfterCreateBranch()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString current = Report(alarm);
            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;

            ServiceResult ack = alarm.CallAcknowledge(m_context, current);
            Assert.That(ServiceResult.IsGood(ack), Is.True, ack.ToString());
            Assert.That(alarm.AckedState!.Id!.Value, Is.True);
            Assert.That(
                alarm.CallAcknowledge(m_context, current).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(((AcknowledgeableConditionState)branch).AckedState!.Id!.Value, Is.False);
        }

        /// <summary>
        /// Looking up the current EventId after a branch was created does not take it from the branch.
        /// </summary>
        [Test]
        public void LookupOfTheCurrentEventIdKeepsItWithTheBranch()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString ended = Report(alarm);
            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;

            Assert.That(alarm.GetReportedCondition(ended), Is.SameAs(alarm));
            alarm.OnAcknowledge = (_, _, _, _) => StatusCodes.BadUserAccessDenied;
            Assert.That(
                alarm.CallAcknowledge(m_context, ended).StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            alarm.OnAcknowledge = null!;
            Report(alarm);

            AssertAcknowledgesBranch(alarm, branch, ended);
        }

        /// <summary>
        /// An OnAcknowledge handler that reports a new event does not redirect the method to the branch.
        /// </summary>
        [Test]
        public void EventReportedByOnAcknowledgeDoesNotRedirectTheMethodToTheBranch()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString current = Report(alarm);
            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            alarm.OnAcknowledge = (_, _, _, _) =>
            {
                Report(alarm);
                return ServiceResult.Good;
            };

            Assert.That(ServiceResult.IsGood(alarm.CallAcknowledge(m_context, current)), Is.True);
            Assert.That(alarm.AckedState!.Id!.Value, Is.True);
            Assert.That(((AcknowledgeableConditionState)branch).AckedState!.Id!.Value, Is.False);
        }

        /// <summary>
        /// An event that was captured before its state became a branch and is published later identifies the
        /// branch.
        /// </summary>
        [Test]
        public async Task EventPublishedAfterCreateBranchIdentifiesTheBranchAsync([Values] bool reportAsync)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString late = alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            var snapshot = new InstanceStateSnapshot();
            snapshot.Initialize(m_context, alarm);
            Report(alarm);

            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            alarm.SetAcknowledgedState(m_context, false);
            Report(alarm);
            if (reportAsync)
            {
                await alarm.ReportEventAsync(m_context, snapshot).ConfigureAwait(false);
            }
            else
            {
                alarm.ReportEvent(m_context, snapshot);
            }

            AssertAcknowledgesBranch(alarm, branch, late);
        }

        /// <summary>
        /// An event that is published after many later branches identifies the branch that keeps its state,
        /// also when other branches were removed in between.
        /// </summary>
        [Test]
        public void EventPublishedAfterManyBranchesIdentifiesItsBranch([Values] bool removeLaterBranches)
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            InstanceStateSnapshot late = Capture(alarm, out ByteString lateEventId);
            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(1000))!;

            CreateBranches(alarm, 100, removeLaterBranches);
            alarm.ReportEvent(m_context, late);

            AssertAcknowledgesBranch(alarm, branch, lateEventId);
        }

        /// <summary>
        /// An event whose branch was removed long ago does not identify the current state of the condition.
        /// </summary>
        [Test]
        public void EventPublishedLongAfterItsBranchWasRemovedIsUnknown()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            InstanceStateSnapshot late = Capture(alarm, out ByteString lateEventId);
            alarm.RemoveBranch(alarm.CreateBranch(m_context, new NodeId(1000))!);

            CreateBranches(alarm, 100, remove: true);
            ByteString current = Report(alarm);
            alarm.ReportEvent(m_context, late);

            Assert.That(alarm.GetReportedCondition(lateEventId), Is.Null);
            Assert.That(
                alarm.CallAcknowledge(m_context, lateEventId).StatusCode,
                Is.EqualTo(StatusCodes.BadEventIdUnknown));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
            Assert.That(alarm.GetReportedCondition(current), Is.SameAs(alarm));
        }

        /// <summary>
        /// An event of a state that ended without a branch belongs to the condition, however late it is
        /// published.
        /// </summary>
        [Test]
        public void EventOfAStateWithoutABranchStaysWithTheConditionAfterManyBranches()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, true);
            InstanceStateSnapshot late = Capture(alarm, out ByteString lateEventId);
            alarm.SetAcknowledgedState(m_context, false);

            CreateBranches(alarm, 100, remove: true);
            Report(alarm);
            alarm.ReportEvent(m_context, late);

            Assert.That(alarm.GetReportedCondition(lateEventId), Is.SameAs(alarm));
            Assert.That(
                ServiceResult.IsGood(alarm.CallAddComment(m_context, lateEventId, LocalizedText.From("late"))),
                Is.True);
            Assert.That(
                alarm.CallAcknowledge(m_context, lateEventId).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
        }

        /// <summary>
        /// The event of an acknowledged state does not acknowledge the branch of a later state that was not
        /// reported before the branch was created.
        /// </summary>
        [Test]
        public void EventOfAnEarlierStateDoesNotAcknowledgeTheBranchOfAnUnreportedState(
            [Values] bool autoReport)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = autoReport;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, true);
            ByteString acknowledged = Report(alarm);
            alarm.SetAcknowledgedState(m_context, false);

            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;
            Report(alarm);

            Assert.That(branch.EventId!.Value, Is.Not.EqualTo(acknowledged));
            Assert.That(
                alarm.CallAcknowledge(m_context, acknowledged).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(branch.AckedState!.Id!.Value, Is.False);
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
            AssertAcknowledgesBranch(alarm, branch, branch.EventId.Value);
        }

        /// <summary>
        /// An EventId that was reported as confirmed stays confirmed when it acknowledges the condition after
        /// a branch was created.
        /// </summary>
        [Test]
        public void AcknowledgeAfterCreateBranchKeepsTheEventIdConfirmed()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            alarm.SetConfirmedState(m_context, true);
            alarm.SetAcknowledgedState(m_context, false);
            MonitorEvents(alarm);
            ByteString reported = Report(alarm);
            alarm.CreateBranch(m_context, new NodeId(42));

            Assert.That(ServiceResult.IsGood(alarm.CallAcknowledge(m_context, reported)), Is.True);
            ByteString acknowledged = alarm.EventId!.Value;
            Assert.That(acknowledged, Is.Not.EqualTo(reported));

            Assert.That(
                alarm.CallConfirm(m_context, reported).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyConfirmed));
            Assert.That(alarm.ConfirmedState.Id!.Value, Is.False);
            Assert.That(ServiceResult.IsGood(alarm.CallConfirm(m_context, acknowledged)), Is.True);
        }

        /// <summary>
        /// A branch of a condition that cannot be acknowledged keeps all EventIds of its state as well, also
        /// one that is published after the branch was created.
        /// </summary>
        [Test]
        public void CommentOnAnEndedStateOfAPlainConditionGoesToTheBranch([Values] bool publishLate)
        {
            var condition = new TestCondition(null!);
            condition.Create(m_context, new NodeId(1), QualifiedName.From("Condition"), default, true);
            condition.SetEnableState(m_context, true);
            MonitorEvents(condition);
            InstanceStateSnapshot first = Capture(condition, out ByteString firstEventId);
            if (!publishLate)
            {
                condition.ReportEvent(m_context, first);
            }
            Report(condition);

            ConditionState branch = condition.CreateBranch(m_context, new NodeId(42))!;
            ByteString current = Report(condition);
            if (publishLate)
            {
                condition.ReportEvent(m_context, first);
            }

            ServiceResult result = condition.CallAddComment(m_context, firstEventId, LocalizedText.From("branch"));

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(branch.Comment!.Value.Text, Is.EqualTo("branch"));
            Assert.That(condition.Comment!.Value.Text, Is.Not.EqualTo("branch"));
            Assert.That(condition.GetReportedCondition(current), Is.SameAs(condition));
        }

        /// <summary>
        /// A timer that expired before the alarm was shelved again does not end the new shelving period.
        /// </summary>
        [Test]
        public void ShelvingPeriodIsNotExpiredAfterTheAlarmWasShelvedAgain()
        {
            var time = new FakeTimeProvider();
            TestAlarm alarm = CreateShelvableAlarm(time, out _);
            var expired = new List<bool>();
            alarm.OnTimedUnshelve = (context, a) =>
            {
                expired.Add(a.IsShelvingPeriodExpired);
                a.SetShelvingState(context, false, false, 0);
                expired.Add(a.IsShelvingPeriodExpired);
                a.SetShelvingState(context, true, false, 5000);
                expired.Add(a.IsShelvingPeriodExpired);
                return ServiceResult.Good;
            };

            Assert.That(alarm.IsShelvingPeriodExpired, Is.False, "Not shelved");
            alarm.SetShelvingState(m_context, true, false, 1000);
            Assert.That(alarm.IsShelvingPeriodExpired, Is.False, "Shelved");
            time.Advance(TimeSpan.FromSeconds(1));

            Assert.That(expired, Has.Count.EqualTo(3));
            Assert.That(expired[0], Is.True, "The timer expired.");
            Assert.That(expired[1], Is.False, "Unshelved");
            Assert.That(expired[2], Is.False, "Shelved again");
        }

        /// <summary>
        /// Setting an unacknowledged condition unacknowledged again does not start a new occurrence.
        /// </summary>
        [Test]
        public async Task RedundantUnacknowledgeKeepsTheOccurrenceAsync([Values] bool setAsync)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString first = Report(alarm);
            if (setAsync)
            {
                await alarm.SetAcknowledgedStateAsync(m_context, false).ConfigureAwait(false);
            }
            else
            {
                alarm.SetAcknowledgedState(m_context, false);
            }
            Report(alarm);

            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            Report(alarm);

            AssertAcknowledgesBranch(alarm, branch, first);
        }

        /// <summary>
        /// An EventId that was reported as confirmed stays confirmed when a branch takes over its state, and
        /// the EventIds of the state that waits for Confirm confirm the branch.
        /// </summary>
        [Test]
        public void BranchKeepsTheConfirmationHistoryOfItsEventIds([Values] bool publishLate)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            alarm.SetConfirmedState(m_context, true);
            alarm.SetAcknowledgedState(m_context, false);
            MonitorEvents(alarm);
            ByteString confirmed = alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            var snapshot = new InstanceStateSnapshot();
            snapshot.Initialize(m_context, alarm);
            if (!publishLate)
            {
                alarm.ReportEvent(m_context, snapshot);
            }
            ByteString next = Report(alarm);

            Assert.That(ServiceResult.IsGood(alarm.CallAcknowledge(m_context, next)), Is.True);
            ByteString unconfirmed = alarm.EventId.Value;
            Report(alarm);
            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            Report(alarm);
            if (publishLate)
            {
                alarm.ReportEvent(m_context, snapshot);
            }

            Assert.That(alarm.GetReportedCondition(confirmed), Is.SameAs(branch));
            Assert.That(
                alarm.CallConfirm(m_context, confirmed).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyConfirmed));
            Assert.That(
                alarm.CallAcknowledge(m_context, confirmed).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(alarm.GetReportedCondition(unconfirmed), Is.SameAs(branch));
            Assert.That(ServiceResult.IsGood(alarm.CallConfirm(m_context, unconfirmed)), Is.True);
            Assert.That(alarm.GetBranchCount(), Is.Zero);
            Assert.That(alarm.ConfirmedState.Id!.Value, Is.False);
        }

        /// <summary>
        /// The event of a new branch carries the time that the caller gives, else the current time.
        /// </summary>
        [Test]
        public void CreateBranchReportsTheBranchWithTheGivenTime()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            DateTimeUtc change = DateTime.UtcNow.AddMinutes(-1);

            ConditionState withTime = alarm.CreateBranch(m_context, new NodeId(42), change)!;
            ConditionState withoutTime = alarm.CreateBranch(m_context, new NodeId(43))!;

            Assert.That(withTime.Time!.Value, Is.EqualTo(change));
            Assert.That(withTime.ReceiveTime!.Value > change, Is.True);
            Assert.That(withoutTime.Time!.Value > change, Is.True);
        }

        /// <summary>
        /// Whoever handles the first event of a new branch finds the branch by the EventId of this event, and
        /// by the EventId of the state that it keeps once the condition reported again.
        /// </summary>
        [Test]
        public void HandlerOfTheFirstBranchEventFindsTheBranch()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            Report(alarm);
            var found = new List<ConditionState?>();
            alarm.OnReportEvent = (_, _, e) => found.Add(
                alarm.GetReportedCondition(((InstanceStateSnapshot)e).ConditionEventId));

            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;

            Assert.That(found, Is.EqualTo(new[] { branch }));
            Assert.That(alarm.GetBranchCount(), Is.EqualTo(1));
        }

        /// <summary>
        /// The EventIds of an ended state identify its branch as long as the branch exists, however many events
        /// the condition and its other branches report.
        /// </summary>
        [Test]
        public void EventsOfOthersDoNotDisplaceTheEventIdsOfABranch([Values] bool removeOthers)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString first = Report(alarm);
            ByteString last = Report(alarm);
            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(1000))!;

            CreateBranches(alarm, 100, removeOthers);
            for (int ii = 0; ii < 100; ii++)
            {
                Report(alarm);
            }

            Assert.That(alarm.GetReportedCondition(last), Is.SameAs(branch));
            AssertAcknowledgesBranch(alarm, branch, first);
        }

        /// <summary>
        /// The current EventId of the condition keeps its history while a branch reports many events, so it does
        /// not acknowledge the branch of a later state that was not reported.
        /// </summary>
        [Test]
        public void CurrentEventIdKeepsItsHistoryWhileABranchReportsManyEvents([Values] bool sharedWithBranch)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString current = Report(alarm);
            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;
            if (!sharedWithBranch)
            {
                alarm.SetAcknowledgedState(m_context, true);
                current = Report(alarm);
                alarm.SetAcknowledgedState(m_context, false);
            }
            for (int ii = 0; ii < 100; ii++)
            {
                Report(branch);
            }

            var later = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(43))!;
            Report(alarm);

            Assert.That(alarm.GetReportedCondition(current), Is.Not.SameAs(later));
            Assert.That(
                alarm.CallAcknowledge(m_context, current).StatusCode,
                Is.EqualTo(sharedWithBranch
                    ? (StatusCode)StatusCodes.Good
                    : StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(branch.AckedState!.Id!.Value, Is.EqualTo(sharedWithBranch));
            Assert.That(later.AckedState!.Id!.Value, Is.False);
            AssertAcknowledgesBranch(alarm, later, later.EventId!.Value);
        }

        /// <summary>
        /// Many older events of the condition that are published late do not displace its current EventId, so
        /// this EventId does not identify the branch of a later state that was not reported.
        /// </summary>
        [Test]
        public void EventsPublishedLateDoNotDisplaceTheCurrentEventId()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, true);
            var late = new List<InstanceStateSnapshot>();
            for (int ii = 0; ii < 100; ii++)
            {
                late.Add(Capture(alarm, out _));
            }
            ByteString current = Report(alarm);
            late.ForEach(snapshot => alarm.ReportEvent(m_context, snapshot));
            alarm.SetAcknowledgedState(m_context, false);

            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;
            ByteString branchEventId = branch.EventId!.Value;
            Report(alarm);

            Assert.That(branchEventId, Is.Not.EqualTo(current));

            // once it is superseded, it is older than the last 64 published events.
            Assert.That(
                alarm.CallAcknowledge(m_context, current).StatusCode,
                Is.EqualTo(StatusCodes.BadEventIdUnknown));
            Assert.That(branch.AckedState!.Id!.Value, Is.False);
            AssertAcknowledgesBranch(alarm, branch, branchEventId);
        }

        /// <summary>
        /// The current EventId is not forgotten, but it keeps its place: once it is superseded, it is forgotten
        /// before the EventIds that were published after it.
        /// </summary>
        [Test]
        public void SupersededEventIdIsForgottenBeforeTheEventIdsPublishedAfterIt()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            var late = new List<InstanceStateSnapshot>();
            for (int ii = 0; ii < 64; ii++)
            {
                late.Add(Capture(alarm, out _));
            }
            ByteString superseded = Report(alarm);
            late.ForEach(snapshot => alarm.ReportEvent(m_context, snapshot));
            Assert.That(alarm.GetReportedCondition(superseded), Is.SameAs(alarm));

            ByteString current = Report(alarm);

            Assert.That(alarm.GetReportedCondition(superseded), Is.Null);
            Assert.That(alarm.GetReportedCondition(late[0].ConditionEventId), Is.Null);
            Assert.That(
                late.Skip(1).Count(snapshot => alarm.GetReportedCondition(snapshot.ConditionEventId) == alarm),
                Is.EqualTo(63));
            Assert.That(alarm.GetReportedCondition(current), Is.SameAs(alarm));
        }

        /// <summary>
        /// The event of an acknowledged state that is published after a branch of the next state was created
        /// does not acknowledge the branch.
        /// </summary>
        [Test]
        public void EventCapturedBeforeTheStateOfTheBranchDoesNotAcknowledgeTheBranch()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, true);
            InstanceStateSnapshot late = Capture(alarm, out ByteString acknowledged);
            alarm.SetAcknowledgedState(m_context, false);

            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;
            Report(branch);
            Report(alarm);
            alarm.ReportEvent(m_context, late);

            Assert.That(
                alarm.CallAcknowledge(m_context, acknowledged).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(branch.AckedState!.Id!.Value, Is.False);
            AssertAcknowledgesBranch(alarm, branch, branch.EventId!.Value);
        }

        /// <summary>
        /// An EventId that acknowledged the condition after a branch was created does not acknowledge the
        /// branch as well, when an event with this EventId is published much later.
        /// </summary>
        [Test]
        public void EventPublishedLongAfterItsEventIdWasUsedDoesNotAcknowledgeTheBranch()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            InstanceStateSnapshot late = Capture(alarm, out ByteString used);
            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;
            Assert.That(ServiceResult.IsGood(alarm.CallAcknowledge(m_context, used)), Is.True);
            Assert.That(alarm.AckedState!.Id!.Value, Is.True);

            for (int ii = 0; ii < 100; ii++)
            {
                Report(alarm);
            }
            alarm.ReportEvent(m_context, late);

            Assert.That(alarm.GetReportedCondition(used), Is.SameAs(alarm));
            Assert.That(
                alarm.CallAcknowledge(m_context, used).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(branch.AckedState!.Id!.Value, Is.False);
        }

        /// <summary>
        /// Events that are published after their branches were removed count for the common limit of the
        /// removed branches.
        /// </summary>
        [Test]
        public void EventsPublishedAfterTheirBranchesWereRemovedAreLimited()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            var late = new List<InstanceStateSnapshot>();
            for (uint ii = 1; ii <= 100; ii++)
            {
                late.Add(Capture(alarm, out _));
                ConditionState branch = alarm.CreateBranch(m_context, new NodeId(ii))!;
                Report(alarm);
                AssertAcknowledgesBranch(alarm, branch, branch.EventId!.Value);
            }
            Assert.That(alarm.GetBranchCount(), Is.Zero);

            late.ForEach(snapshot => alarm.ReportEvent(m_context, snapshot));

            Assert.That(
                late.Count(snapshot => alarm.CallAcknowledge(m_context, snapshot.ConditionEventId).StatusCode ==
                    StatusCodes.BadConditionBranchAlreadyAcked),
                Is.EqualTo(64));
            Assert.That(
                alarm.CallAcknowledge(m_context, late[0].ConditionEventId).StatusCode,
                Is.EqualTo(StatusCodes.BadEventIdUnknown));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
        }

        /// <summary>
        /// Branches of a state that was reported only once do not share its EventId.
        /// </summary>
        [Test]
        public void BranchesOfAnUnchangedStateHaveTheirOwnEventIds()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString reported = Report(alarm);

            ConditionState first = alarm.CreateBranch(m_context, new NodeId(42))!;
            ConditionState second = alarm.CreateBranch(m_context, new NodeId(43))!;
            Report(alarm);

            Assert.That(second.EventId!.Value, Is.Not.EqualTo(reported));
            AssertAcknowledgesBranch(alarm, first, reported);
        }

        /// <summary>
        /// Without automatic reports a new branch does not share the EventId of the condition either, so the
        /// methods and the lookup agree on what an EventId identifies.
        /// </summary>
        [Test]
        public void BranchDoesNotShareTheCurrentEventIdWithoutAutomaticReports()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString current = Report(alarm);

            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;

            Assert.That(branch.EventId!.Value, Is.Not.EqualTo(current));
            Assert.That(alarm.GetReportedCondition(current), Is.SameAs(alarm));
            Assert.That(
                ServiceResult.IsGood(alarm.CallAddComment(m_context, current, LocalizedText.From("current"))), Is.True);
            Assert.That(alarm.Comment!.Value.Text, Is.EqualTo("current"));
            Assert.That(branch.Comment!.Value.Text, Is.Not.EqualTo("current"));
            AssertAcknowledgesBranch(alarm, branch, branch.EventId.Value);
            Assert.That(ServiceResult.IsGood(alarm.CallAcknowledge(m_context, current)), Is.True);
            Assert.That(alarm.AckedState!.Id!.Value, Is.True);
        }

        /// <summary>
        /// Branches that are created at the same time are all registered.
        /// </summary>
        [Test]
        public async Task BranchesCreatedAtTheSameTimeAreAllRegisteredAsync()
        {
            const int threads = 4;
            for (int round = 0; round < 200; round++)
            {
                TestAlarm alarm = CreateAlarm();
                MonitorEvents(alarm);
                alarm.SetAcknowledgedState(m_context, false);
                Report(alarm);

                using var barrier = new Barrier(threads);
                var tasks = new Task[threads];
                for (int ii = 0; ii < threads; ii++)
                {
                    var branchId = new NodeId((uint)(100 + ii));
                    tasks[ii] = Task.Factory.StartNew(
                        () =>
                        {
                            barrier.SignalAndWait();
                            alarm.CreateBranch(m_context, branchId);
                        },
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default);
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);

                Assert.That(alarm.GetBranchCount(), Is.EqualTo(threads));
            }
        }

        /// <summary>
        /// A second snapshot of the condition with its unchanged EventId, taken after the branch was created,
        /// identifies the branch as well when it is published much later.
        /// </summary>
        [Test]
        public void EventCapturedAgainAfterCreateBranchIdentifiesTheBranch()
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString ended = Report(alarm);
            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            var late = new InstanceStateSnapshot();
            late.Initialize(m_context, alarm);
            Assert.That(late.ConditionEventId, Is.EqualTo(ended));

            Report(alarm);
            for (int ii = 0; ii < 100; ii++)
            {
                Report(branch);
            }
            Assert.That(alarm.GetReportedCondition(ended), Is.Null, "The EventId is forgotten.");
            alarm.ReportEvent(m_context, late);

            AssertAcknowledgesBranch(alarm, branch, ended);
        }

        /// <summary>
        /// The events of an inactive state do not identify the branch of the next active state, although the
        /// alarm was not acknowledged in between. Setting the active state again changes nothing.
        /// </summary>
        [Test]
        public async Task EventsOfTheInactiveStateDoNotIdentifyTheBranchOfTheNextActiveStateAsync(
            [Values] bool setAsync)
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            ByteString firstActive = await ActivateAsync(true).ConfigureAwait(false);
            ConditionState first = alarm.CreateBranch(m_context, new NodeId(42))!;
            ByteString inactive = await ActivateAsync(false).ConfigureAwait(false);
            ByteString secondActive = await ActivateAsync(true).ConfigureAwait(false);
            ByteString stillActive = await ActivateAsync(true).ConfigureAwait(false);
            ConditionState second = alarm.CreateBranch(m_context, new NodeId(43))!;
            await ActivateAsync(false).ConfigureAwait(false);

            Assert.That(alarm.GetReportedCondition(firstActive), Is.SameAs(first));
            Assert.That(alarm.GetReportedCondition(inactive), Is.SameAs(alarm));
            Assert.That(alarm.GetReportedCondition(secondActive), Is.SameAs(second));
            Assert.That(alarm.GetReportedCondition(stillActive), Is.SameAs(second));

            async Task<ByteString> ActivateAsync(bool active)
            {
                if (setAsync)
                {
                    await alarm.SetActiveStateAsync(m_context, active).ConfigureAwait(false);
                }
                else
                {
                    alarm.SetActiveState(m_context, active);
                }
                if (active)
                {
                    alarm.SetAcknowledgedState(m_context, false);
                }
                return Report(alarm);
            }
        }

        /// <summary>
        /// An event that an observer of the latched state reports, before ActiveState changes, belongs to the
        /// inactive state and does not identify the branch of the active state.
        /// </summary>
        [Test]
        public async Task EventReportedWhileTheAlarmLatchesDoesNotIdentifyTheBranchAsync([Values] bool setAsync)
        {
            TestAlarm alarm = CreateAlarm();
            MonitorEvents(alarm);
            alarm.LatchedState = new TwoStateVariableState(alarm);
            alarm.LatchedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.LatchedState), default, true);
            alarm.SetActiveState(m_context, false);
            alarm.SetAcknowledgedState(m_context, false);
            ByteString latching = default;
            alarm.LatchedState.OnStateChanged = (_, _, _) =>
            {
                if (latching.IsEmpty)
                {
                    Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
                    latching = Report(alarm);
                }
            };

            if (setAsync)
            {
                await alarm.SetActiveStateAsync(m_context, true).ConfigureAwait(false);
            }
            else
            {
                alarm.SetActiveState(m_context, true);
            }
            ByteString active = Report(alarm);
            ConditionState branch = alarm.CreateBranch(m_context, new NodeId(42))!;
            Report(alarm);

            Assert.That(latching.IsEmpty, Is.False);
            Assert.That(alarm.GetReportedCondition(latching), Is.SameAs(alarm));
            Assert.That(alarm.GetReportedCondition(active), Is.SameAs(branch));
        }

        /// <summary>
        /// An old branch does not keep the branches alive that were created and removed after it, also when each
        /// time a method used the EventId of the ended state for the condition.
        /// </summary>
        [Test]
        public void OldBranchDoesNotKeepRemovedBranchesAlive()
        {
            const int count = 200;
            TestAlarm alarm = CreateAlarm();
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            alarm.SetAcknowledgedState(m_context, true);
            ByteString old = Report(alarm);
            var removed = new List<WeakReference>();
            ConditionState first = CreateAndRemoveBranches(alarm, count, removed);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            // the condition remembers the last 64 EventIds of all removed branches together.
            Assert.That(removed.Take(count - 65).Count(branch => branch.IsAlive), Is.Zero);
            Assert.That(alarm.GetReportedCondition(old), Is.SameAs(first));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ConditionState CreateAndRemoveBranches(TestAlarm alarm, int count, List<WeakReference> removed)
        {
            ConditionState? first = null;
            for (int ii = 0; ii <= count; ii++)
            {
                ByteString ended = Report(alarm);
                ConditionState branch = alarm.CreateBranch(m_context, new NodeId((uint)ii + 1))!;
                ServiceResult confirm = alarm.CallConfirm(m_context, ended);
                Assert.That(ServiceResult.IsGood(confirm), Is.True, confirm.ToString());
                Assert.That(alarm.ConfirmedState!.Id!.Value, Is.True);
                alarm.SetConfirmedState(m_context, false);
                if (first == null)
                {
                    first = branch;
                }
                else
                {
                    alarm.RemoveBranch(branch);
                    removed.Add(new WeakReference(branch));
                }
            }
            return first!;
        }

        /// <summary>
        /// An event that is published late identifies the state that a method used its EventId for last, also
        /// when the EventIds of this state were forgotten and earlier states of the EventId were removed.
        /// </summary>
        /// <param name="uses">How often a method used the EventId, each time after another branch.</param>
        /// <param name="endWithBranch">If a branch keeps the state that the method used the EventId for last.</param>
        [Test]
        public void EventPublishedLateIdentifiesTheLastStateOfItsEventId(
            [Values(1, 2)] int uses,
            [Values] bool endWithBranch)
        {
            TestAlarm alarm = CreateAlarm();
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            alarm.SetAcknowledgedState(m_context, true);
            InstanceStateSnapshot late = Capture(alarm, out ByteString used);
            var removed = new List<WeakReference>();

            ConditionState? last = UseEventIdAfterBranches(alarm, used, uses, endWithBranch, removed);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(removed.Count(branch => branch.IsAlive), Is.Zero);
            Assert.That(alarm.GetReportedCondition(used), Is.Null);
            alarm.ReportEvent(m_context, late);

            Assert.That(alarm.GetReportedCondition(used), Is.SameAs(last ?? alarm));
            Assert.That(
                alarm.CallConfirm(m_context, used).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyConfirmed));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ConditionState? UseEventIdAfterBranches(
            TestAlarm alarm,
            ByteString used,
            int uses,
            bool endWithBranch,
            List<WeakReference> removed)
        {
            // the first branch stays, it keeps the state that the event was captured for.
            alarm.CreateBranch(m_context, new NodeId(1));
            ConditionState? last = null;
            for (int ii = 1; ii <= uses; ii++)
            {
                ServiceResult confirm = alarm.CallConfirm(m_context, used);
                Assert.That(ServiceResult.IsGood(confirm), Is.True, confirm.ToString());
                alarm.SetConfirmedState(m_context, false);
                if (ii < uses)
                {
                    ConditionState branch = alarm.CreateBranch(m_context, new NodeId((uint)ii + 1))!;
                    removed.Add(new WeakReference(branch));
                    alarm.RemoveBranch(branch);
                }
            }
            if (endWithBranch)
            {
                last = alarm.CreateBranch(m_context, new NodeId(100))!;
            }
            else
            {
                alarm.BeginOccurrence();
            }

            // the EventIds of all these states are forgotten.
            CreateBranches(alarm, 100, remove: true);
            for (int ii = 0; ii < 100; ii++)
            {
                Report(last ?? alarm);
            }
            Report(alarm);
            return last;
        }

        /// <summary>
        /// An EventId that was reported as confirmed does not confirm the branch when the confirmation was reset
        /// without another event before the branch was created.
        /// </summary>
        [Test]
        public void ConfirmationResetWithoutAnEventKeepsTheEventIdConfirmed()
        {
            TestAlarm alarm = CreateAlarm();
            alarm.AutoReportStateChanges = true;
            alarm.ConfirmedState = new TwoStateVariableState(alarm);
            alarm.ConfirmedState.Create(
                m_context, default, QualifiedName.From(BrowseNames.ConfirmedState), default, false);
            MonitorEvents(alarm);
            alarm.SetAcknowledgedState(m_context, true);
            alarm.SetConfirmedState(m_context, true);
            ByteString confirmed = Report(alarm);
            alarm.SetConfirmedState(m_context, false);

            var branch = (AcknowledgeableConditionState)alarm.CreateBranch(m_context, new NodeId(42))!;
            Report(alarm);

            Assert.That(
                alarm.CallConfirm(m_context, confirmed).StatusCode,
                Is.EqualTo(StatusCodes.BadConditionBranchAlreadyConfirmed));
            Assert.That(branch.ConfirmedState!.Id!.Value, Is.False);
            Assert.That(ServiceResult.IsGood(alarm.CallConfirm(m_context, branch.EventId!.Value)), Is.True);
        }

        private void AssertAcknowledgesBranch(TestAlarm alarm, ConditionState branch, ByteString eventId)
        {
            Assert.That(alarm.GetReportedCondition(eventId), Is.SameAs(branch));
            ServiceResult ack = alarm.CallAcknowledge(m_context, eventId);
            Assert.That(ServiceResult.IsGood(ack), Is.True, ack.ToString());
            Assert.That(((AcknowledgeableConditionState)branch).AckedState!.Id!.Value, Is.True);
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
        }

        private ByteString Report(ConditionState condition)
        {
            condition.ReportEvent(m_context, Capture(condition, out ByteString eventId));
            return eventId;
        }

        private InstanceStateSnapshot Capture(ConditionState condition, out ByteString eventId)
        {
            eventId = condition.EventId!.Value = Uuid.NewUuid().ToByteString();
            var snapshot = new InstanceStateSnapshot();
            snapshot.Initialize(m_context, condition);
            return snapshot;
        }

        private void CreateBranches(ConditionState condition, uint count, bool remove)
        {
            for (uint ii = 1; ii <= count; ii++)
            {
                Report(condition);
                ConditionState branch = condition.CreateBranch(m_context, new NodeId(ii))!;
                if (remove)
                {
                    condition.RemoveBranch(branch);
                }
            }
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

            public ServiceResult CallTimedShelve(ISystemContext context, double shelvingTime)
            {
                return OnTimedShelve(context, ShelvingState!.TimedShelve ?? new MethodState(this), NodeId, shelvingTime);
            }
        }

        /// <summary>
        /// A condition that cannot be acknowledged.
        /// </summary>
        private sealed class TestCondition : ConditionState
        {
            public TestCondition(NodeState parent)
                : base(parent)
            {
            }

            public ServiceResult CallAddComment(ISystemContext context, ByteString eventId, LocalizedText comment)
            {
                return OnAddCommentCalled(context, AddComment!, NodeId, eventId, comment);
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
