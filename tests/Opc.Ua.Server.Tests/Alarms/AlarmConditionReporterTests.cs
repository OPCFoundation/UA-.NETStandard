// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Opc.Ua.Server.Alarms;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Server.Tests.Alarms
{
    [TestFixture]
    [Category("Alarms")]
    [Parallelizable]
    [CancelAfter(30000)]
    public sealed class AlarmConditionReporterTests
    {
        [Test]
        public async Task TransitionUpdatesTheAlarmAndReportsOneEventAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            var time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

            await reporter.ApplyAsync(High with { Quality = StatusCodes.Uncertain, Time = time });

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            AlarmEvent reported = manager.Events[0];
            Assert.Multiple(() =>
            {
                Assert.That(reported.States, Is.EqualTo("trunk TFFT"));
                Assert.That(reported.Severity, Is.EqualTo(500));
                Assert.That(reported.Quality, Is.EqualTo((StatusCode)StatusCodes.Uncertain));
                Assert.That(reported.Time, Is.EqualTo((DateTimeUtc)time));
                Assert.That(reported.Message, Is.EqualTo("too high"));
                Assert.That(alarm.EventId!.Value, Is.EqualTo(reported.EventId));
                Assert.That(alarm.LimitState!.CurrentState!.Value.Text, Is.EqualTo("High"));
            });
        }

        [Test]
        public async Task TimeNeverGoesBackBehindANewerEventAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { TimeProvider = manager.Clock });
            // The fake clock is behind the time the alarm was created with.
            alarm.Time!.Value = DateTimeUtc.MinValue;
            DateTimeUtc cause = manager.Clock.GetUtcNow();
            await reporter.ApplyAsync(High with { Time = cause });

            // Another event of the alarm is newer than the cause of the next transition.
            manager.Clock.Advance(TimeSpan.FromSeconds(2));
            alarm.Time.Value = manager.Clock.GetUtcNow();
            manager.Clock.Advance(TimeSpan.FromSeconds(1));
            await reporter.ApplyAsync(Normal with { Time = cause });

            Assert.That(manager.Events[0].Time, Is.EqualTo(cause));
            Assert.That(manager.Events[1].Time, Is.EqualTo((DateTimeUtc)manager.Clock.GetUtcNow()));
        }

        [Test]
        public async Task TimeNeverGoesBackWhenTheClockIsBehindAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { TimeProvider = manager.Clock });
            DateTimeUtc last = manager.Clock.GetUtcNow().AddHours(1);
            alarm.Time!.Value = last;

            await reporter.ApplyAsync(High with { Time = manager.Clock.GetUtcNow() });

            Assert.That(manager.Events[0].Time, Is.EqualTo(last));
        }

        [Test]
        public async Task TimeOfAMethodEventNeverGoesBackAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);
            DateTimeUtc last = DateTime.UtcNow.AddHours(1);
            alarm.Time!.Value = last;

            Assert.That(await AcknowledgeAsync(manager, alarm, alarm.EventId!.Value), Is.EqualTo(Good));

            Assert.That(manager.Events[1].Time, Is.EqualTo(last));
            Assert.That(alarm.ReceiveTime!.Value, Is.LessThan(last), "the event is received now");
        }

        [Test]
        public async Task QualityChangeKeepsTheLastSeverityAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(Normal);
            await reporter.ApplyAsync(High);

            await reporter.ApplyAsync(High with { Quality = StatusCodes.Uncertain });

            Assert.That(manager.Events, Has.Count.EqualTo(2));
            Assert.That(alarm.LastSeverity!.Value, Is.EqualTo((ushort)EventSeverity.Low));
        }

        [Test]
        public async Task CallCanBeCanceledWhileItWaitsForAnotherOneAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            alarm.Severity!.OnStateChangedAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            Task first = reporter.ApplyAsync(High).AsTask();
            using var cancellation = new CancellationTokenSource();
            bool evaluated = false;
            Task second = reporter.EvaluateAsync(
                _ =>
                {
                    evaluated = true;
                    return Normal;
                },
                cancellation.Token).AsTask();

            cancellation.Cancel();
            Assert.That(async () => await second, Throws.InstanceOf<OperationCanceledException>());
            release.SetResult(true);
            await first;

            Assert.That(evaluated, Is.False);
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
        }

        [Test]
        public async Task QualityChangeKeepsTheSilenceAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            alarm.AddSilenceState(manager.SystemContext);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);
            alarm.SetSilenceState(manager.SystemContext, true);

            await reporter.ApplyAsync(High with { Quality = StatusCodes.Uncertain });
            Assert.That(manager.Events, Has.Count.EqualTo(2));
            Assert.That(alarm.SilenceState!.Id!.Value, Is.True, "the alarm did not become active again");

            await reporter.ApplyAsync(High with { State = LimitAlarmStates.HighHigh });
            Assert.That(alarm.SilenceState.Id.Value, Is.False);
        }

        [Test]
        public async Task InitialNormalStateOfABadInputIsReportedAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);

            await reporter.ApplyAsync(Normal with { Quality = StatusCodes.BadNoCommunication });

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].Quality, Is.EqualTo((StatusCode)StatusCodes.BadNoCommunication));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task CallWaitsForTheDeliveryOfItsEventWhenSelectedAsync(bool wait)
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { WaitForDelivery = wait });
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new List<IFilterTarget>();
            manager.Root.OnReportEventAsync = async (_, _, e, _) =>
            {
                await release.Task.ConfigureAwait(false);
                delivered.Add(e);
            };

            Task first = reporter.ApplyAsync(High).AsTask();
            Task second = reporter.ApplyAsync(Normal).AsTask();
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False, "the second transition is applied");
            Assert.That(second.IsCompleted, Is.EqualTo(!wait), "its event is not delivered");

            release.SetResult(true);
            await (wait ? second : first);
            Assert.That(delivered, Has.Count.EqualTo(2));
            await first;
        }

        [Test]
        [CancelAfter(30000)]
        public async Task CallDoesNotWaitForTheEventsOfLaterTransitionsAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { WaitForDelivery = true });
            TaskCompletionSource<bool>[] releases =
            [
                new(TaskCreationOptions.RunContinuationsAsynchronously),
                new(TaskCreationOptions.RunContinuationsAsynchronously),
                new(TaskCreationOptions.RunContinuationsAsynchronously)
            ];
            int delivered = 0;
            manager.Root.OnReportEventAsync =
                async (_, _, _, _) => await releases[delivered++].Task.ConfigureAwait(false);

            // The first call delivers, the others wait for it.
            Task first = reporter.ApplyAsync(High).AsTask();
            Task second = reporter.ApplyAsync(Normal).AsTask();
            Task third = reporter.ApplyAsync(High).AsTask();
            releases[0].SetResult(true);
            await first;
            Assert.That(second.IsCompleted, Is.False);
            releases[1].SetResult(true);
            await second;
            Assert.That(third.IsCompleted, Is.False, "its event is not delivered");

            Task disposal = reporter.DisposeAsync().AsTask();
            Assert.That(disposal.IsCompleted, Is.False);
            releases[2].SetResult(true);
            await third;
            await disposal;
            Assert.That(delivered, Is.EqualTo(3));
        }

        /// <summary>
        /// A sink of one alarm that ended does not count as the caller of a sink of another alarm that it started
        /// and did not wait for.
        /// </summary>
        [Test]
        [CancelAfter(30000)]
        public async Task EndedSinkOfAnotherAlarmDoesNotSuppressTheWaitAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            ExclusiveLimitAlarmState other = manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Other", 1))
                .WithLimits(highHigh: 90, high: 70)
                .Alarm;
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { WaitForDelivery = true });
            await using var otherReporter = new AlarmConditionReporter(manager.SystemContext, other);
            TaskCompletionSource<bool> outerEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<Task> called = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task otherDelivery = Task.CompletedTask;
            int delivered = 0;
            alarm.OnReportEventAsync = async (_, _, _, _) =>
            {
                if (delivered++ == 0)
                {
                    otherDelivery = otherReporter.ApplyAsync(High, CancellationToken.None).AsTask();
                    return;
                }
                await release.Task.ConfigureAwait(false);
            };
            other.OnReportEventAsync = async (_, _, _, _) =>
            {
                await outerEnded.Task.ConfigureAwait(false);
                called.SetResult(reporter.ApplyAsync(High, CancellationToken.None).AsTask());
            };

            await reporter.ApplyAsync(High);
            Task blocked = reporter.ApplyAsync(Normal).AsTask();
            outerEnded.SetResult(true);
            Task call = await called.Task;
            await Task.Delay(100);
            Assert.That(call.IsCompleted, Is.False, "its event is not delivered");

            release.SetResult(true);
            await Task.WhenAll(blocked, call, otherDelivery);
            Assert.That(delivered, Is.EqualTo(3));
        }

        [Test]
        [CancelAfter(30000)]
        public async Task CallWaitsForTheEventThatReplacedItsOwnAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { WaitForDelivery = true });
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Root.OnReportEventAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            var calls = new List<Task>();
            for (int i = 0; i < 150; i++)
            {
                calls.Add(reporter.ApplyAsync(i % 2 == 0 ? High : Normal).AsTask());
            }

            Assert.That(calls, Has.None.Matches<Task>(call => call!.IsCompleted));
            release.SetResult(true);
            await Task.WhenAll(calls);

            Assert.That(manager.Events[^1].EventId, Is.EqualTo(alarm.EventId!.Value));
        }

        [Test]
        public async Task UnchangedTransitionReportsNothingAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);

            await reporter.ApplyAsync(Normal);
            Assert.That(manager.Events, Is.Empty, "the initial normal state is not reported");
            await reporter.ApplyAsync(High);
            await reporter.ApplyAsync(High with { Message = new LocalizedText("still too high") });
            Assert.That(manager.Events, Has.Count.EqualTo(1));

            await reporter.ApplyAsync(High with { Quality = StatusCodes.BadNoCommunication });
            await reporter.ApplyAsync(High with { Severity = EventSeverity.Max });
            Assert.That(manager.Events, Has.Count.EqualTo(3), "quality and severity changes are reported");
        }

        [TestCase(LimitAlarmStates.HighHigh)]
        [TestCase(LimitAlarmStates.High)]
        [TestCase(LimitAlarmStates.Low)]
        [TestCase(LimitAlarmStates.LowLow)]
        public async Task ReporterContinuesFromTheStateOfTheAlarmAsync(LimitAlarmStates state)
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            alarm.SetLimitState(manager.SystemContext, state);
            alarm.SetSeverity(manager.SystemContext, EventSeverity.Medium);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            var states = new List<LimitAlarmStates>();

            await reporter.EvaluateAsync(current =>
            {
                states.Add(current);
                return High with { State = current };
            });
            Assert.That(states, Is.EqualTo([state]));
            Assert.That(manager.Events, Is.Empty, "the state is unchanged");

            await reporter.ApplyAsync(Normal);
            Assert.That(manager.Events, Has.Count.EqualTo(1), "the return to normal is reported");
        }

        [TestCase(LimitAlarmStates.HighHigh)]
        [TestCase(LimitAlarmStates.High)]
        [TestCase(LimitAlarmStates.Low)]
        [TestCase(LimitAlarmStates.LowLow)]
        public async Task ReporterContinuesFromTheStateOfANonExclusiveAlarmAsync(LimitAlarmStates state)
        {
            using AlarmTestManager manager = CreateNonExclusive(out NonExclusiveLimitAlarmState alarm);
            alarm.SetLimitState(manager.SystemContext, state);
            alarm.SetActiveState(manager.SystemContext, true);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            LimitAlarmStates? found = null;

            await reporter.EvaluateAsync(current =>
            {
                found = current;
                return High with { State = current };
            });

            Assert.That(found, Is.EqualTo(state));
        }

        [Test]
        public async Task InitialStateIsReportedWhenSelectedAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { ReportInitialState = true });

            await reporter.ApplyAsync(Normal);

            Assert.That(manager.ReportedStates, Is.EqualTo("trunk FTTF"));
        }

        [Test]
        public async Task NonExclusiveAlarmSetsItsLimitStatesAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            NonExclusiveLimitAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent =>
                {
                    var state = new NonExclusiveLimitAlarmState(parent);
                    state.AddHighState(manager.SystemContext).AddHighHighState(manager.SystemContext);
                    return state;
                }).Alarm;
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);

            await reporter.ApplyAsync(High with { State = LimitAlarmStates.HighHigh });
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(alarm.HighState!.Id!.Value, Is.True);
            Assert.That(alarm.HighHighState!.Id!.Value, Is.True);

            await reporter.ApplyAsync(Normal);
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            Assert.That(alarm.HighState.Id.Value, Is.False);
        }

        [Test]
        public async Task DisabledAlarmIsUpdatedButNotReportedAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            alarm.SetEnableState(manager.SystemContext, false);

            await reporter.ApplyAsync(High);

            Assert.That(manager.Events, Is.Empty);
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(alarm.Retain!.Value, Is.False);
        }

        [Test]
        public async Task AlarmWithoutAcknowledgementIsRetainedWhileActiveAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { RequireAcknowledgement = false });

            await reporter.ApplyAsync(High);
            await reporter.ApplyAsync(Normal);

            Assert.That(
                manager.ReportedStates, Is.EqualTo("trunk TTTT, trunk FTTF"));
        }

        [Test]
        public async Task FailedEventIsDeliveredAgainInOrderAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            manager.BeforeReport = () => throw new InvalidOperationException("rejected");

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await reporter.ApplyAsync(High));
            ByteString failed = alarm.EventId!.Value;
            manager.BeforeReport = null;
            await reporter.ApplyAsync(Normal);

            Assert.That(
                manager.Events.Select(e => e.EventId), Is.EqualTo([failed, alarm.EventId.Value]));
        }

        [Test]
        public async Task DisposedReporterRejectsTransitionsAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.DisposeAsync();
            await reporter.DisposeAsync();

            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await reporter.ApplyAsync(High));
        }

        [Test]
        public void BranchesNeedAcknowledgement()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);

            Assert.That(
                () => new AlarmConditionReporter(manager.SystemContext, alarm, new AlarmReporterOptions
                {
                    RequireAcknowledgement = false,
                    BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates
                }),
                Throws.ArgumentException);
        }

        [Test]
        public async Task BranchIsRejectedAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);
            var branch = (AlarmConditionState)alarm.CreateBranch(manager.SystemContext, new NodeId("Branch", 1))!;

            Assert.That(() => new AlarmConditionReporter(manager.SystemContext, branch), Throws.ArgumentException);
        }

        [Test]
        public async Task StateChangedDuringTheEvaluationIsEvaluatedAgainAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);
            var evaluated = new List<LimitAlarmStates>();

            // The value is in the deadband: the alarm keeps the state it has.
            await reporter.EvaluateAsync(state =>
            {
                evaluated.Add(state);
                if (evaluated.Count == 1)
                {
                    alarm.SetActiveState(manager.SystemContext, false);
                }
                return state == LimitAlarmStates.Inactive ? Normal : High;
            });

            Assert.That(evaluated, Is.EqualTo([LimitAlarmStates.High, LimitAlarmStates.Inactive]));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
        }

        [Test]
        [CancelAfter(30000)]
        public async Task CallWaitsForTheNotificationOfAnEarlierTransitionAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { WaitForDelivery = true });
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            alarm.Severity!.OnStateChangedAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            Task change = alarm.ReportChangeAsync(
                manager.SystemContext,
                () =>
                {
                    alarm.SetSeverity(manager.SystemContext, EventSeverity.Max);
                    return true;
                }).AsTask();
            alarm.Severity.OnStateChangedAsync = null;

            Task evaluation = reporter.ApplyAsync(High).AsTask();
            Assert.That(evaluation.IsCompleted, Is.False, "its event is not delivered");
            Assert.That(manager.Events, Is.Empty);
            release.SetResult(true);
            await evaluation;

            Assert.That(manager.Events, Has.Count.EqualTo(2));
            await change;
        }

        [TestCase(true)]
        [TestCase(false)]
        [CancelAfter(30000)]
        public async Task SinkThatCausesATransitionDoesNotWaitForItselfAsync(bool eventSink)
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { WaitForDelivery = true });
            bool caused = false;
            async ValueTask CauseAsync()
            {
                if (!caused)
                {
                    caused = true;
                    await Task.Yield();
                    await reporter.ApplyAsync(High).ConfigureAwait(false);
                }
            }
            if (eventSink)
            {
                manager.Root.OnReportEventAsync = (_, _, _, _) => CauseAsync();
            }
            else
            {
                alarm.Severity!.OnStateChangedAsync = (_, _, _, _) => CauseAsync();
            }

            Task change = alarm.ReportChangeAsync(
                manager.SystemContext,
                () =>
                {
                    alarm.SetSeverity(manager.SystemContext, EventSeverity.Max);
                    return true;
                }).AsTask();

            Assert.That(await Task.WhenAny(change, Task.Delay(10_000)), Is.SameAs(change), "deadlock");
            await change;
            Assert.That(manager.Events, Has.Count.EqualTo(2));
        }

        /// <summary>
        /// The events 1 to 12 and 14 of Part 9 Table B.2. The auto-confirmation of event 13 is
        /// application specific, so the second branch is confirmed like the first.
        /// </summary>
        [Test]
        public async Task UnacknowledgedStatesBecomeBranchesAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext,
                alarm,
                new AlarmReporterOptions { BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates });

            await reporter.ApplyAsync(High);
            Assert.That(await AcknowledgeAsync(manager, alarm, alarm.EventId!.Value), Is.EqualTo(Good));
            await reporter.ApplyAsync(Normal);
            Assert.That(await ConfirmAsync(manager, alarm, alarm.EventId.Value), Is.EqualTo(Good));
            await reporter.ApplyAsync(High);
            Assert.That(
                manager.ReportedStates,
                Is.EqualTo("trunk TFFT, trunk TTFT, trunk FTFT, trunk FTTF, trunk TFFT"));
            Assert.That(alarm.GetBranchCount(), Is.Zero, "an acknowledged state needs no branch");

            manager.Events.Clear();
            await reporter.ApplyAsync(Normal);
            Assert.That(
                manager.ReportedStates, Is.EqualTo("trunk FTTT, branch TFFT"));
            Assert.That(manager.Events[0].Time, Is.EqualTo(manager.Events[1].Time));
            ByteString first = manager.Events[1].EventId;

            manager.Events.Clear();
            await reporter.ApplyAsync(High);
            await reporter.ApplyAsync(Normal);
            Assert.That(
                manager.ReportedStates,
                Is.EqualTo("trunk TFFT, trunk FTTT, branch TFFT"));
            ByteString second = manager.Events[2].EventId;
            Assert.That(alarm.GetBranchCount(), Is.EqualTo(2));

            foreach (ByteString branch in new[] { first, second })
            {
                manager.Events.Clear();
                Assert.That(await AcknowledgeAsync(manager, alarm, branch), Is.EqualTo(Good));
                AlarmEvent acked = manager.Events.First(e => !e.BranchId.IsNull);
                Assert.That(acked.States, Is.EqualTo("branch TTFT"));
                Assert.That(await ConfirmAsync(manager, alarm, acked.EventId), Is.EqualTo(Good));
                Assert.That(manager.Events.Last(e => !e.BranchId.IsNull).States, Is.EqualTo("branch TTTF"));
            }
            Assert.That(alarm.GetBranchCount(), Is.Zero);
            Assert.That(alarm.Retain!.Value, Is.False);
            Assert.That(manager.Events[^1].States, Is.EqualTo("trunk FTTF"));
        }

        [Test]
        public async Task EventIdOfTheEndedStateAcknowledgesItsBranchAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext,
                alarm,
                new AlarmReporterOptions { BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates });
            await reporter.ApplyAsync(High);
            ByteString active = alarm.EventId!.Value;
            await reporter.ApplyAsync(High with { State = LimitAlarmStates.HighHigh });

            Assert.That(await AcknowledgeAsync(manager, alarm, active), Is.EqualTo(Good));

            Assert.That(alarm.AckedState!.Id!.Value, Is.False, "the current state is still to be acknowledged");
            Assert.That(
                await AcknowledgeAsync(manager, alarm, active),
                Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked));
        }

        [Test]
        public async Task EventIdOfABranchIsKeptUntilTheBranchEndsAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using AlarmConditionReporter reporter = CreateBranchingReporter(manager, alarm);
            await reporter.ApplyAsync(High);
            ByteString active = alarm.EventId!.Value;
            await reporter.ApplyAsync(HighHigh);

            for (int i = 0; i < 100; i++)
            {
                await reporter.ApplyAsync(HighHigh with { Quality = StatusCodes.Uncertain });
                await reporter.ApplyAsync(HighHigh);
            }

            Assert.That(await AcknowledgeAsync(manager, alarm, active), Is.EqualTo(Good));
            Assert.That(await ConfirmAsync(manager, alarm, active), Is.EqualTo(Good));
            Assert.That(alarm.GetBranchCount(), Is.Zero);
            Assert.That(alarm.AckedState!.Id!.Value, Is.False, "the current state is still to be acknowledged");

            await reporter.ApplyAsync(HighHigh with { Quality = StatusCodes.Uncertain });
            Assert.That(
                await AcknowledgeAsync(manager, alarm, active),
                Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked),
                "the EventId of the ended branch is still among the last ones");
            for (int i = 0; i < 100; i++)
            {
                await reporter.ApplyAsync(HighHigh);
                await reporter.ApplyAsync(HighHigh with { Quality = StatusCodes.Uncertain });
            }
            Assert.That(
                await AcknowledgeAsync(manager, alarm, active),
                Is.EqualTo((StatusCode)StatusCodes.BadEventIdUnknown),
                "an ended branch does not keep its EventIds");
        }

        [Test]
        public async Task EventDeliveredAfterItsStateBecameABranchAcknowledgesTheBranchAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using AlarmConditionReporter reporter = CreateBranchingReporter(manager, alarm);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Root.OnReportEventAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            Task delivery = reporter.ApplyAsync(High).AsTask();
            await reporter.ApplyAsync(High with { Quality = StatusCodes.Uncertain });
            ByteString queued = alarm.EventId!.Value;
            await reporter.ApplyAsync(High);
            await reporter.ApplyAsync(HighHigh);
            Assert.That(manager.Events, Has.Count.EqualTo(1), "the other events wait for the first one");

            release.SetResult(true);
            await delivery;
            Assert.That(manager.Events.Select(e => e.EventId), Has.Member(queued));
            Assert.That(await AcknowledgeAsync(manager, alarm, queued), Is.EqualTo(Good));

            Assert.That(alarm.AckedState!.Id!.Value, Is.False, "the current state is still to be acknowledged");
            Assert.That(
                alarm.GetBranches().Values.Cast<AlarmConditionState>().Single().AckedState!.Id!.Value, Is.True);
        }

        [Test]
        public async Task AcknowledgementDuringATransitionBelongsToTheBranchAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using AlarmConditionReporter reporter = CreateBranchingReporter(manager, alarm);
            await reporter.ApplyAsync(High);
            ByteString active = alarm.EventId!.Value;
            StatusCode result = default;
            alarm.Severity!.OnStateChangedAsync = async (_, _, _, _) =>
                result = await AcknowledgeAsync(manager, alarm, active).ConfigureAwait(false);

            await reporter.ApplyAsync(HighHigh with { Severity = EventSeverity.Max });

            Assert.That(result, Is.EqualTo(Good));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False, "the current state is still to be acknowledged");
            Assert.That(
                alarm.GetBranches().Values.Cast<AlarmConditionState>().Single().AckedState!.Id!.Value, Is.True);
        }

        [Test]
        public async Task EventIdOfAnAcknowledgedStateDoesNotAcknowledgeTheNextStateAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);
            await AcknowledgeAsync(manager, alarm, alarm.EventId!.Value);
            ByteString acknowledged = alarm.EventId.Value;
            StatusCode result = StatusCodes.Good;
            bool called = false;
            alarm.AckedState!.OnStateChangedAsync = async (_, _, _, _) =>
            {
                if (!called)
                {
                    called = true;
                    result = await AcknowledgeAsync(manager, alarm, acknowledged).ConfigureAwait(false);
                }
            };

            await reporter.ApplyAsync(HighHigh);

            Assert.That(called, Is.True);
            Assert.That(result, Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(alarm.AckedState.Id!.Value, Is.False, "nobody saw the new state");
        }

        [Test]
        public async Task QueuedEventsKeepTheirEventIdsWhenTheirStateBecomesABranchAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using AlarmConditionReporter reporter = CreateBranchingReporter(manager, alarm);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Root.OnReportEventAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            Task delivery = reporter.ApplyAsync(High).AsTask();
            var queued = new List<ByteString>();
            for (int i = 0; i < 80; i++)
            {
                await reporter.ApplyAsync(High with
                {
                    Quality = i % 2 == 0 ? StatusCodes.Uncertain : StatusCodes.Good
                });
                queued.Add(alarm.EventId!.Value);
            }

            await reporter.ApplyAsync(HighHigh);
            release.SetResult(true);
            await delivery;

            Assert.That(manager.Events.Select(e => e.EventId), Is.SupersetOf(queued));
            Assert.That(await AcknowledgeAsync(manager, alarm, queued[0]), Is.EqualTo(Good));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False, "the current state is still to be acknowledged");
            Assert.That(
                alarm.GetBranches().Values.Cast<AlarmConditionState>().Single().AckedState!.Id!.Value, Is.True);
        }

        [Test]
        public async Task EventOfAMethodFollowsTheEventsOfEarlierTransitionsAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int deliveries = 0;
            manager.Root.OnReportEventAsync = async (_, _, _, _) =>
            {
                // The audit events of the methods do not wait for the events of the condition.
                if (Interlocked.Increment(ref deliveries) == 1)
                {
                    await release.Task.ConfigureAwait(false);
                }
            };
            Task delivery = reporter.ApplyAsync(High).AsTask();
            ByteString active = alarm.EventId!.Value;
            await reporter.ApplyAsync(Normal);
            ByteString normal = alarm.EventId.Value;

            Assert.That(await AcknowledgeAsync(manager, alarm, active), Is.EqualTo(Good), "does not wait");
            Assert.That(await ConfirmAsync(manager, alarm, alarm.EventId.Value), Is.EqualTo(Good));
            release.SetResult(true);
            await delivery;

            Assert.That(
                manager.ReportedStates, Is.EqualTo("trunk TFFT, trunk FFFT, trunk FTFT, trunk FTTF"));
            Assert.That(manager.Events[1].EventId, Is.EqualTo(normal));
            Assert.That(manager.Events[^1].EventId, Is.EqualTo(alarm.EventId.Value));
        }

        [Test]
        public async Task ReportedChangeFollowsTheEventsOfEarlierTransitionsAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Root.OnReportEventAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            Task delivery = reporter.ApplyAsync(High).AsTask();
            ByteString active = alarm.EventId!.Value;

            await alarm.ReportChangeAsync(manager.SystemContext, () =>
            {
                alarm.SetSeverity(manager.SystemContext, EventSeverity.Low);
                alarm.Message!.Value = new LocalizedText("changed");
                return true;
            });
            await alarm.ReportChangeAsync(manager.SystemContext, () => false);
            release.SetResult(true);
            await delivery;

            Assert.That(manager.Events, Has.Count.EqualTo(2));
            Assert.That(manager.Events[0].EventId, Is.EqualTo(active));
            Assert.That(manager.Events[0].Message, Is.EqualTo("too high"));
            Assert.That(manager.Events[1].EventId, Is.EqualTo(alarm.EventId.Value));
            Assert.That(manager.Events[1].Message, Is.EqualTo("changed"));
            Assert.That(manager.Events[1].Severity, Is.EqualTo((ushort)EventSeverity.Low));
        }

        [Test]
        public async Task LateAcknowledgementDoesNotAcknowledgeTheNextStateAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);
            ByteString active = alarm.EventId!.Value;
            alarm.OnAcknowledge = (_, _, _, _) =>
            {
                // Another client is faster, and then the alarm gets a new state.
                alarm.OnAcknowledge = null!;
                Assert.That(
                    AcknowledgeAsync(manager, alarm, active).GetAwaiter().GetResult(), Is.EqualTo(Good));
                reporter.ApplyAsync(HighHigh).AsTask().GetAwaiter().GetResult();
                return ServiceResult.Good;
            };

            StatusCode result = await AcknowledgeAsync(manager, alarm, active);

            Assert.That(result, Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False, "nobody acknowledged the new state");
        }

        [Test]
        public async Task CommentBelongsToTheStateThatBecameABranchAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using AlarmConditionReporter reporter = CreateBranchingReporter(manager, alarm);
            await reporter.ApplyAsync(High);
            alarm.OnAddComment = (_, _, _, _) =>
            {
                alarm.OnAddComment = null!;
                reporter.ApplyAsync(HighHigh).AsTask().GetAwaiter().GetResult();
                return ServiceResult.Good;
            };

            Assert.That(await AddCommentAsync(manager, alarm, alarm.EventId!.Value, "seen"), Is.EqualTo(Good));

            Assert.That(alarm.GetBranches().Values.Single().Comment!.Value.Text, Is.EqualTo("seen"));
            Assert.That(alarm.Comment!.Value.Text, Is.Not.EqualTo("seen"));
        }

        [Test]
        public async Task CommentsOfABranchDoNotFillTheQueueAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using AlarmConditionReporter reporter = CreateBranchingReporter(manager, alarm);
            await reporter.ApplyAsync(High);
            ByteString active = alarm.EventId!.Value;
            await reporter.ApplyAsync(HighHigh);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int deliveries = 0;
            manager.Root.OnReportEventAsync = async (_, _, _, _) =>
            {
                if (Interlocked.Increment(ref deliveries) == 1)
                {
                    await release.Task.ConfigureAwait(false);
                }
            };
            int before = manager.Events.Count;
            Task delivery = reporter.ApplyAsync(HighHigh with { Quality = StatusCodes.Uncertain }).AsTask();
            for (int i = 0; i < 300; i++)
            {
                Assert.That(await AddCommentAsync(manager, alarm, active, "comment " + i), Is.EqualTo(Good));
            }
            release.SetResult(true);
            await delivery;

            ConditionState branch = alarm.GetBranches().Values.Single();
            Assert.That(manager.Events.Count - before, Is.LessThanOrEqualTo(101));
            Assert.That(manager.Events[^1].EventId, Is.EqualTo(branch.EventId!.Value), "the last comment is reported");
            Assert.That(branch.Comment!.Value.Text, Is.EqualTo("comment 299"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task LimitAndActiveStateChangeInOneTransitionAsync(bool clearChangeMasks)
        {
            using AlarmTestManager manager = CreateManager(out _);
            var alarm = new LockCheckingAlarm(manager.Root);
            alarm.Create(
                manager.SystemContext,
                new NodeId("Checked", 1),
                new QualifiedName("Checked", 1),
                new LocalizedText("Checked"),
                assignNodeIds: true);
            alarm.Unlocked = 0;

            await alarm.SetLimitStateAsync(manager.SystemContext, LimitAlarmStates.High);
            await alarm.SetActiveStateAsync(manager.SystemContext, false, clearChangeMasks, updateRetainState: false);
            alarm.SetActiveState(manager.SystemContext, true, clearChangeMasks, updateRetainState: false);

            Assert.That(alarm.Unlocked, Is.Zero);
            Assert.That(
                alarm.LimitState!.CurrentState!.Value.Text, Is.EqualTo("Low"), "the default without a high limit");
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
        }

        /// <summary>
        /// Counts the changes of the limit state another thread could interrupt.
        /// </summary>
        private sealed class LockCheckingAlarm(NodeState parent) : ExclusiveLimitAlarmState(parent)
        {
            public int Unlocked { get; set; }

            public override void SetActiveEffectiveSubState(
                ISystemContext context, LocalizedText displayName, DateTime transitionTime)
            {
                Unlocked += TransitionLock.IsHeldByCurrentThread ? 0 : 1;
                base.SetActiveEffectiveSubState(context, displayName, transitionTime);
            }
        }

        [Test]
        public async Task RejectedEventOfAMethodIsDeliveredAgainAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);
            manager.BeforeReport = () => throw new InvalidOperationException("rejected");
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await AcknowledgeAsync(manager, alarm, alarm.EventId!.Value));
            manager.BeforeReport = null;

            await reporter.ApplyAsync(Normal);

            Assert.That(manager.ReportedStates, Is.EqualTo("trunk TFFT, trunk TTFT, trunk FTFT"));
        }

        [Test]
        public async Task EventIdOfAReplacedStateDoesNotAcknowledgeTheNextStateAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);
            ByteString high = alarm.EventId!.Value;
            await reporter.ApplyAsync(HighHigh);
            ByteString highHigh = alarm.EventId.Value;

            Assert.That(
                await AcknowledgeAsync(manager, alarm, high),
                Is.EqualTo((StatusCode)StatusCodes.BadEventIdUnknown));
            Assert.That(
                await ConfirmAsync(manager, alarm, high),
                Is.EqualTo((StatusCode)StatusCodes.BadEventIdUnknown));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False, "nobody acknowledged the new state");

            await reporter.ApplyAsync(Normal);
            Assert.That(await AcknowledgeAsync(manager, alarm, highHigh), Is.EqualTo(Good));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task NewAlarmWithoutAcknowledgementIsAcknowledgedAsync(bool normalFirst)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Alarm", 1))
                .WithLimits(high: 70)
                .WithConfirm()
                .Alarm;
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { RequireAcknowledgement = false });

            if (normalFirst)
            {
                alarm.Severity!.Value = (ushort)Normal.Severity;
                await reporter.ApplyAsync(Normal with { Quality = alarm.Quality!.Value });
                Assert.That(alarm.AckedState.Id.Value, Is.True);
                Assert.That(manager.Events, Is.Empty);
            }
            await reporter.ApplyAsync(High);
            await reporter.ApplyAsync(Normal);

            Assert.That(manager.ReportedStates, Is.EqualTo("trunk TTTT, trunk FTTF"));
        }

        [Test]
        public async Task DirectChangeOfTheAlarmIsNoticedAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);

            alarm.SetActiveState(manager.SystemContext, false);
            await reporter.ApplyAsync(High);
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(manager.Events, Has.Count.EqualTo(2));

            alarm.SetSeverity(manager.SystemContext, EventSeverity.Max);
            alarm.Quality!.Value = StatusCodes.Bad;
            await reporter.ApplyAsync(High);
            Assert.That(alarm.Severity!.Value, Is.EqualTo((ushort)High.Severity));
            Assert.That(alarm.Quality.Value, Is.EqualTo(Good));
            Assert.That(manager.Events, Has.Count.EqualTo(3));
        }

        [Test]
        public async Task StateAnAlarmCannotShowIsNoChangeAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            AlarmConditionState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new AlarmConditionState(parent))
                .Alarm;
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            AlarmTransition low = High with { State = LimitAlarmStates.Low };

            await reporter.ApplyAsync(low);
            await reporter.ApplyAsync(low);

            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(manager.Events, Has.Count.EqualTo(1));
        }

        [Test]
        [CancelAfter(30000)]
        public async Task FailedFirstEvaluationReleasesTheAlarmAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            alarm.SetAcknowledgedState(manager.SystemContext, false);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { RequireAcknowledgement = false });
            alarm.RetainStateProvider = _ => throw new InvalidOperationException("retain");
            Assert.That(async () => await reporter.ApplyAsync(High), Throws.InvalidOperationException);

            alarm.RetainStateProvider = null;
            var other = Task.Run(() => alarm.SetSeverity(manager.SystemContext, EventSeverity.Min));
            Assert.That(await Task.WhenAny(other, Task.Delay(10_000)), Is.SameAs(other), "the alarm is locked");
            await other;
            await reporter.ApplyAsync(High);

            Assert.That(manager.ReportedStates, Is.EqualTo("trunk TTTT"));
        }

        [TestCase(0, true)]
        [TestCase(1001, true)]
        [TestCase(0, false)]
        public async Task SeverityOutOfRangeIsRejectedAsync(int severity, bool requireAcknowledgement)
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext,
                alarm,
                new AlarmReporterOptions { RequireAcknowledgement = requireAcknowledgement });
            AlarmTransition transition = High with { Severity = (EventSeverity)severity };
            alarm.SetAcknowledgedState(manager.SystemContext, false);
            int notified = 0;
            alarm.AckedState!.StateChanged += (_, _, _) => notified++;

            Assert.That(
                async () => await reporter.ApplyAsync(transition), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(
                async () => await reporter.EvaluateAsync(_ => transition),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
            Assert.That(alarm.AckedState.Id!.Value, Is.False, "the alarm is unchanged");
            Assert.That(notified, Is.Zero);
            Assert.That(manager.Events, Is.Empty);

            await reporter.ApplyAsync(High);
            Assert.That(manager.Events, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task EventIdOfAReplacedStateDoesNotAcknowledgeALaterBranchAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext,
                alarm,
                new AlarmReporterOptions
                {
                    BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates,
                    MaxBranches = 1
                });
            await reporter.ApplyAsync(High);
            ByteString first = alarm.EventId!.Value;
            await reporter.ApplyAsync(Normal);
            await reporter.ApplyAsync(High);
            ByteString replaced = alarm.EventId.Value;
            await reporter.ApplyAsync(HighHigh);
            ByteString last = alarm.EventId.Value;

            Assert.That(await AcknowledgeAsync(manager, alarm, first), Is.EqualTo(Good));
            Assert.That(await ConfirmAsync(manager, alarm, first), Is.EqualTo(Good));
            Assert.That(alarm.GetBranchCount(), Is.Zero);
            await reporter.ApplyAsync(Normal);
            Assert.That(alarm.GetBranchCount(), Is.EqualTo(1));

            // The branch stands for the last state only, and the alarm itself has nothing to acknowledge.
            Assert.That(
                await AcknowledgeAsync(manager, alarm, replaced),
                Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked));
            Assert.That(await AcknowledgeAsync(manager, alarm, last), Is.EqualTo(Good));
        }

        [Test]
        public async Task RestoredAlarmStillNeedsItsAcknowledgementAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            alarm.SetAcknowledgedState(manager.SystemContext, false);
            alarm.EventId!.Value = ByteString.From([1, 2, 3]);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { RequireAcknowledgement = false });

            await reporter.ApplyAsync(Normal);

            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
            Assert.That(alarm.Retain!.Value, Is.True);
        }

        [TestCase(LimitAlarmStates.High | LimitAlarmStates.HighHigh, LimitAlarmStates.HighHigh)]
        [TestCase(LimitAlarmStates.Low | LimitAlarmStates.LowLow, LimitAlarmStates.LowLow)]
        public async Task LimitIncludedInAFurtherOneIsNoChangeAsync(
            LimitAlarmStates combined, LimitAlarmStates single)
        {
            using AlarmTestManager manager = CreateNonExclusive(out NonExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High with { State = combined });
            await AcknowledgeAsync(manager, alarm, alarm.EventId!.Value);
            int events = manager.Events.Count;

            await reporter.ApplyAsync(High with { State = single });
            await reporter.ApplyAsync(High with { State = combined });

            Assert.That(manager.Events, Has.Count.EqualTo(events));
            Assert.That(alarm.AckedState!.Id!.Value, Is.True);
        }

        [Test]
        public async Task ReporterContinuesFromStatesOnBothSidesAsync()
        {
            using AlarmTestManager manager = CreateNonExclusive(out NonExclusiveLimitAlarmState alarm);
            const LimitAlarmStates both = LimitAlarmStates.High | LimitAlarmStates.LowLow;
            alarm.SetLimitState(manager.SystemContext, both);
            alarm.SetActiveState(manager.SystemContext, true);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            LimitAlarmStates? found = null;

            await reporter.EvaluateAsync(current =>
            {
                found = current;
                return High with { State = current };
            });

            Assert.That(found, Is.EqualTo(both));
        }

        [Test]
        public async Task EndOfAShelvingShowsNoPartOfATransitionAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            manager.Builder.Node<ExclusiveLimitAlarmState>(alarm.NodeId).AsAlarm().WithShelving(TimeSpan.FromHours(1));
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { TimeProvider = manager.Clock });
            alarm.SetShelvingState(manager.SystemContext, true, false, 10_000);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            alarm.Severity!.OnStateChangedAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            Task transition = reporter.ApplyAsync(High).AsTask();

            manager.Clock.Advance(TimeSpan.FromSeconds(10));
            release.SetResult(true);
            await transition;

            Assert.That(manager.Events, Has.Count.EqualTo(2));
            Assert.That(manager.ReportedStates, Is.EqualTo("trunk TFFT, trunk TFFT"));
            Assert.That(manager.Events[1].Severity, Is.EqualTo(manager.Events[0].Severity));
            Assert.That(manager.Events[1].Message, Is.EqualTo("The shelving time expired."));
        }

        [Test]
        public async Task EventWaitsForTheStateChangeSinksAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            alarm.Severity!.OnStateChangedAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            Task high = reporter.ApplyAsync(High).AsTask();
            alarm.Severity.OnStateChangedAsync = null;

            // The other transition ends first, but its event follows that of the first one.
            await alarm.ReportChangeAsync(manager.SystemContext, () => true);
            Assert.That(manager.Events, Is.Empty, "the sinks do not have the state yet");

            release.SetResult(true);
            await high;
            Assert.That(manager.Events, Has.Count.EqualTo(2));
            Assert.That(alarm.HasQueuedEvents, Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task EventOfAFailedNotificationFollowsTheNextOneAsync(bool repeatEvaluation)
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            bool fails = true;
            int notified = 0;
            alarm.Severity!.OnStateChangedAsync = (_, _, _, _) =>
            {
                notified++;
                return fails ? throw new InvalidOperationException("sink") : default;
            };

            Assert.That(
                async () => await reporter.ApplyAsync(High), Throws.InvalidOperationException);
            Assert.That(
                async () => await reporter.ApplyAsync(High), Throws.InvalidOperationException);
            Assert.That(manager.Events, Is.Empty);
            Assert.That(notified, Is.EqualTo(2));

            fails = false;
            if (repeatEvaluation)
            {
                await reporter.ApplyAsync(High);
            }
            else
            {
                await alarm.ReportChangeAsync(manager.SystemContext, () => false);
            }

            Assert.That(notified, Is.EqualTo(3), "the sink gets the change it missed");
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].Active, Is.True);
        }

        [Test]
        public async Task ReporterUsesTheClockTheAlarmGetsLaterAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var alarm = new OffNormalAlarmState(null);
            alarm.Create(
                manager.SystemContext,
                new NodeId("Alarm", 1),
                new QualifiedName("Alarm", 1),
                new LocalizedText("Alarm"),
                true);
            alarm.SetEnableState(manager.SystemContext, true);
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            var clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));

            alarm.UseTimeProvider(clock);
            await reporter.ApplyAsync(High);

            Assert.That(alarm.Time!.Value, Is.EqualTo((DateTimeUtc)clock.GetUtcNow().UtcDateTime));
        }

        [Test]
        public async Task MethodsAndShelvingUseTheClockOfTheServerAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            manager.Builder.Node<ExclusiveLimitAlarmState>(alarm.NodeId).AsAlarm().WithShelving(TimeSpan.FromHours(1));
            await using var reporter = new AlarmConditionReporter(manager.SystemContext, alarm);
            await reporter.ApplyAsync(High);

            manager.Clock.Advance(TimeSpan.FromSeconds(1));
            await AcknowledgeAsync(manager, alarm, alarm.EventId!.Value);
            alarm.SetShelvingState(manager.SystemContext, true, false, 10_000);
            manager.Clock.Advance(TimeSpan.FromSeconds(10));

            DateTimeUtc now = manager.Clock.GetUtcNow();
            Assert.That(manager.Events, Has.Count.EqualTo(3));
            Assert.That(manager.Events.Select(e => (now - e.Time).TotalSeconds), Is.EqualTo(s_eventAges));
        }

        [Test]
        public async Task SlowSinkGetsALimitedNumberOfEventsAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using AlarmConditionReporter reporter = CreateBranchingReporter(manager, alarm);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Root.OnReportEventAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            Task delivery = reporter.ApplyAsync(High).AsTask();

            // Ends in alarm; the alarm keeps up to 10 branches.
            for (int i = 0; i < 500; i++)
            {
                await reporter.ApplyAsync(Normal);
                await reporter.ApplyAsync(High);
            }
            release.SetResult(true);
            await delivery;

            Assert.That(manager.Events, Has.Count.InRange(100, 111));
            Assert.That(manager.Events[^1].EventId, Is.EqualTo(alarm.EventId!.Value), "the last state is reported");
            Assert.That(
                manager.Events.Where(e => !e.BranchId.IsNull).Select(e => e.BranchId),
                Is.EquivalentTo(alarm.GetBranches().Values.Select(b => b.BranchId!.Value)));
        }

        [Test]
        public async Task FailingSinkGetsALimitedNumberOfEventsAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { WaitForDelivery = true });
            manager.BeforeReport = () => throw new InvalidOperationException("rejected");
            for (int i = 0; i < 300; i++)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await reporter.ApplyAsync(i % 2 == 0 ? High : HighHigh));
            }
            manager.BeforeReport = null;

            await reporter.ApplyAsync(Normal);

            Assert.That(manager.Events, Has.Count.EqualTo(100));
            Assert.That(manager.Events[^1].Active, Is.False);
        }

        [Test]
        public async Task NumberOfBranchesIsLimitedAsync()
        {
            using AlarmTestManager manager = CreateManager(out ExclusiveLimitAlarmState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext,
                alarm,
                new AlarmReporterOptions
                {
                    BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates,
                    MaxBranches = 1
                });

            for (int i = 0; i < 3; i++)
            {
                await reporter.ApplyAsync(High);
                await reporter.ApplyAsync(Normal);
            }

            Assert.That(alarm.GetBranchCount(), Is.EqualTo(1));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False, "a state without a branch is not acknowledged");
        }

        private static StatusCode Good => StatusCodes.Good;

        private static AlarmTransition High => new()
        {
            State = LimitAlarmStates.High,
            Severity = EventSeverity.Medium,
            Message = new LocalizedText("too high")
        };

        private static readonly double[] s_eventAges = [11.0, 10.0, 0.0];

        private static AlarmTransition HighHigh => High with { State = LimitAlarmStates.HighHigh };

        private static AlarmConditionReporter CreateBranchingReporter(
            AlarmTestManager manager, AlarmConditionState alarm)
        {
            return new AlarmConditionReporter(
                manager.SystemContext,
                alarm,
                new AlarmReporterOptions { BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates });
        }

        private static AlarmTransition Normal => new()
        {
            Severity = EventSeverity.Low,
            Message = new LocalizedText("normal")
        };

        private static AlarmTestManager CreateManager(out ExclusiveLimitAlarmState alarm)
        {
            var manager = new AlarmTestManager(new FakeTimeProvider());
            alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Alarm", 1))
                .WithLimits(highHigh: 90, high: 70)
                .WithConfirm()
                .Alarm;
            alarm.AutoReportStateChanges = true;
            alarm.SetAreEventsMonitored(manager.SystemContext, true, true);
            alarm.SetAcknowledgedState(manager.SystemContext, true);
            return manager;
        }

        private static AlarmTestManager CreateNonExclusive(out NonExclusiveLimitAlarmState alarm)
        {
            var manager = new AlarmTestManager(new FakeTimeProvider());
            alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new NonExclusiveLimitAlarmState(parent))
                .Alarm;
            alarm.AddHighHighState(manager.SystemContext)
                .AddHighState(manager.SystemContext)
                .AddLowState(manager.SystemContext)
                .AddLowLowState(manager.SystemContext);
            return manager;
        }

        private static async Task<StatusCode> AcknowledgeAsync(
            AlarmTestManager manager, AlarmConditionState alarm, ByteString eventId)
        {
            return (await alarm.Acknowledge!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                alarm.Acknowledge,
                alarm.NodeId,
                eventId,
                new LocalizedText("seen"))).ServiceResult.StatusCode;
        }

        private static async Task<StatusCode> AddCommentAsync(
            AlarmTestManager manager, AlarmConditionState alarm, ByteString eventId, string comment)
        {
            return (await alarm.AddComment!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                alarm.AddComment,
                alarm.NodeId,
                eventId,
                new LocalizedText(comment))).ServiceResult.StatusCode;
        }

        private static async Task<StatusCode> ConfirmAsync(
            AlarmTestManager manager, AlarmConditionState alarm, ByteString eventId)
        {
            return (await alarm.Confirm!.OnCall!(
                new NodeCallbackContext(manager.SystemContext),
                alarm.Confirm,
                alarm.NodeId,
                eventId,
                new LocalizedText("done"))).ServiceResult.StatusCode;
        }
    }
}
