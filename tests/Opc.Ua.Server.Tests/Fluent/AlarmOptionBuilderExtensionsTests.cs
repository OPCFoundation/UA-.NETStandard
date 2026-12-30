// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Opc.Ua.Server.Alarms;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Tests.Alarms;

namespace Opc.Ua.Server.Tests.Fluent
{
    [TestFixture]
    [Category("Fluent")]
    [Parallelizable]
    public sealed class AlarmOptionBuilderExtensionsTests
    {
        [Test]
        public void OptionalChildrenHaveUniqueIdsAndAreRegistered()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            AlarmConditionState alarm = CreateAlarm(manager)
                .WithSeverities(EventSeverity.High, EventSeverity.Medium, EventSeverity.Medium, EventSeverity.High)
                .WithConfirm()
                .WithShelving(TimeSpan.FromHours(1))
                .WithSuppression()
                .WithOutOfService()
                .WithSilence()
                .WithLatching()
                .Alarm;

            var nodes = new List<NodeState>();
            Collect(manager.SystemContext, alarm, nodes);

            Assert.That(nodes.ConvertAll(n => n.NodeId), Is.Unique);
            foreach (NodeState node in nodes)
            {
                Assert.That(node.NodeId.NamespaceIndex, Is.EqualTo(1), node.BrowseName.ToString());
                Assert.That(manager.Find(node.NodeId), Is.SameAs(node), node.BrowseName.ToString());
            }
        }

        [Test]
        public void OptionsCanBeRepeated()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateAlarm(manager)
                .WithShelving(TimeSpan.FromHours(1))
                .WithConfirm();
            ShelvedStateMachineState shelving = builder.Alarm.ShelvingState!;

            builder.WithShelving(TimeSpan.FromHours(2)).WithConfirm();

            Assert.That(builder.Alarm.ShelvingState, Is.SameAs(shelving));
            Assert.That(builder.Alarm.MaxTimeShelved!.Value, Is.EqualTo(7200000));
        }

        [Test]
        public async Task ShelvingKeepsTheHandlersOfTheApplicationAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateAlarm(manager);
            AlarmConditionState alarm = builder.Alarm;
            alarm.OnShelve = static (_, _, _, _, _) => StatusCodes.BadUserAccessDenied;
            AlarmConditionTimedUnshelveEventHandler timed = static (_, _) => ServiceResult.Good;
            alarm.OnTimedUnshelve = timed;

            builder.WithShelving(TimeSpan.FromHours(1));

            Assert.That(alarm.OnTimedUnshelve, Is.SameAs(timed));
            Assert.That(
                await CallAsync(manager, alarm, alarm.ShelvingState!.OneShotShelve),
                Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            Assert.That(alarm.SuppressedOrShelved?.Value ?? false, Is.False);
        }

        [Test]
        public void OptionsKeepTheHandlersOfTheShelvingMethods()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder =
                CreateAlarm(manager).WithShelving(TimeSpan.FromHours(1));
            MethodState shelve = builder.Alarm.ShelvingState!.OneShotShelve!;
            NodeAttributeEventHandler<bool> handler =
                static (ISystemContext _, NodeState _, ref bool _) => ServiceResult.Good;
            shelve.OnReadExecutable = handler;

            builder.WithSuppression();

            Assert.That(shelve.OnReadExecutable, Is.SameAs(handler));
        }

        [Test]
        public async Task ShelvingMethodsWorkAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            AlarmConditionState alarm = CreateAlarm(manager).WithShelving(TimeSpan.FromHours(1)).Alarm;

            Assert.That(await CallAsync(manager, alarm, alarm.ShelvingState!.OneShotShelve), Is.EqualTo(Good));
            Assert.That(alarm.SuppressedOrShelved!.Value, Is.True);
            Assert.That(await CallAsync(manager, alarm, alarm.ShelvingState.Unshelve), Is.EqualTo(Good));
            Assert.That(alarm.SuppressedOrShelved.Value, Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task EndOfTheShelvingTimeIsReportedOnceAsync(bool oneShot)
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            manager.Clock.Advance(TimeSpan.FromMinutes(1));
            TimeSpan duration = oneShot ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(10);
            await ShelveAsync(manager, alarm, oneShot ? null : duration);
            manager.Events.Clear();
            ByteString shelvedEventId = alarm.EventId!.Value;

            manager.Clock.Advance(duration - TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Is.Empty);
            Assert.That(alarm.SuppressedOrShelved!.Value, Is.True);

            manager.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].EventId, Is.Not.EqualTo(shelvedEventId));
            Assert.That(manager.Events[0].EventId, Is.EqualTo(alarm.EventId.Value));
            Assert.That(manager.Events[0].Time, Is.EqualTo(alarm.Time!.Value));
            Assert.That(manager.Events[0].Message, Is.EqualTo("The shelving time expired."));
            Assert.That(manager.Events[0].States, Is.EqualTo("trunk FT-F"), "shelving leaves the other states alone");
            AssertUnshelved(alarm);
            Assert.That(alarm.SuppressedOrShelved.Value, Is.False);

            manager.Clock.Advance(TimeSpan.FromHours(2));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task ActiveAlarmKeepsItsStateWhenTheShelvingTimeEndsAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            alarm.SetActiveState(manager.SystemContext, true);
            alarm.SetAcknowledgedState(manager.SystemContext, false);
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));

            manager.Clock.Advance(TimeSpan.FromMinutes(10));

            Assert.That(manager.ReportedStates, Is.EqualTo("trunk TF-T, trunk TF-T"));
        }

        [Test]
        public async Task ManualUnshelveIsNotReportedAgainAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            Assert.That(await CallAsync(manager, alarm, alarm.ShelvingState!.Unshelve), Is.EqualTo(Good));
            Assert.That(manager.Events, Has.Count.EqualTo(2));

            manager.Clock.Advance(TimeSpan.FromHours(2));
            Assert.That(manager.Events, Has.Count.EqualTo(2));

            // The timer and the client are at the same point: the second one finds the work done.
            ServiceResult late = alarm.OnTimedUnshelve(manager.SystemContext, alarm);
            Assert.That(late.StatusCode, Is.EqualTo(Good));
            ServiceResult second = alarm.OnShelve(manager.SystemContext, alarm, false, false, 0);
            Assert.That(second.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConditionNotShelved));
            Assert.That(manager.Events, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task ShelvingAgainStartsTheTimeAgainAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            manager.Clock.Advance(TimeSpan.FromMinutes(6));
            Assert.That(await CallAsync(manager, alarm, alarm.ShelvingState!.Unshelve), Is.EqualTo(Good));
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            manager.Events.Clear();

            manager.Clock.Advance(TimeSpan.FromMinutes(9));
            Assert.That(manager.Events, Is.Empty);
            Assert.That(alarm.SuppressedOrShelved!.Value, Is.True);

            manager.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            AssertUnshelved(alarm);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ShelvingAgainWhileTheTimeExpiresStartsANewShelvingAsync(bool oneShot)
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            TimeSpan duration = oneShot ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(10);
            await ShelveAsync(manager, alarm, oneShot ? null : duration);
            manager.Events.Clear();

            // The timer has found the time to be over; a client is faster to unshelve and shelve again.
            AlarmConditionTimedUnshelveEventHandler expired = alarm.OnTimedUnshelve!;
            int calls = 0;
            alarm.OnTimedUnshelve = (context, condition) =>
            {
                if (calls++ == 0)
                {
                    condition.OnShelve!(context, condition, false, false, 0);
                    condition.OnShelve(context, condition, true, oneShot, duration.TotalMilliseconds);
                }
                return expired(context, condition);
            };
            manager.Clock.Advance(duration);

            Assert.That(calls, Is.EqualTo(1));
            Assert.That(manager.Events, Is.Empty);
            Assert.That(alarm.SuppressedOrShelved!.Value, Is.True, "the new shelving goes on");
            Assert.That(alarm.ShelvingState!.UnshelveTime!.Value, Is.EqualTo(duration.TotalMilliseconds));

            manager.Clock.Advance(duration);
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            AssertUnshelved(alarm);
        }

        [Test]
        public async Task OutdatedTimerDoesNotReportAnExpiredNewShelvingAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            manager.Events.Clear();

            // While the callback runs a client shelves the alarm again, and that time is over, too.
            AlarmConditionTimedUnshelveEventHandler expired = alarm.OnTimedUnshelve!;
            int calls = 0;
            alarm.OnTimedUnshelve = (context, condition) =>
            {
                if (calls++ == 0)
                {
                    condition.OnShelve!(context, condition, false, false, 0);
                    condition.OnShelve(context, condition, true, false, 1000);
                    manager.Clock.AutoAdvanceAmount = TimeSpan.FromSeconds(2);
                    try
                    {
                        return expired(context, condition);
                    }
                    finally
                    {
                        manager.Clock.AutoAdvanceAmount = TimeSpan.Zero;
                    }
                }
                return expired(context, condition);
            };
            manager.Clock.Advance(TimeSpan.FromMinutes(10));
            Assert.That(manager.Events, Is.Empty, "the timer of the new shelving reports its end");

            manager.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            AssertUnshelved(alarm);
        }

        [Test]
        public async Task EndOfAShelvingIsReportedWhenTheAlarmIsShelvedAgainAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            manager.Events.Clear();

            // A client shelves the alarm again before the event of the timer is sent.
            var shelved = new List<Variant>();
            manager.Root.OnReportEvent = (_, _, e) => shelved.Add(((InstanceStateSnapshot)e).GetAttributeValue(
                new FilterContext(
                    manager.SystemContext.NamespaceUris,
                    manager.SystemContext.TypeTable,
                    manager.SystemContext.Telemetry),
                NodeId.Null,
                [QualifiedName.From(BrowseNames.SuppressedOrShelved)],
                Attributes.Value,
                default));
            bool again = true;
            alarm.EventId!.StateChanged += (context, _, _) =>
            {
                if (again)
                {
                    again = false;
                    alarm.OnShelve!(context, alarm, true, false, 60_000);
                }
            };
            manager.Clock.Advance(TimeSpan.FromMinutes(10));

            Assert.That(shelved, Is.EqualTo(new[] { new Variant(false) }), "the event shows the end of the shelving");
            Assert.That(alarm.SuppressedOrShelved!.Value, Is.True);
        }

        [Test]
        public void OptionsKeepTheStatesOfAnExistingAlarm()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateAlarm(manager);
            AlarmConditionState alarm = builder
                .WithShelving(TimeSpan.FromHours(1)).WithSuppression().WithOutOfService().WithSilence().WithLatching()
                .Alarm;
            alarm.SetSuppressedState(manager.SystemContext, true);
            alarm.SetOutOfServiceState(manager.SystemContext, true);
            alarm.SetSilenceState(manager.SystemContext, true);
            alarm.SetLatchedState(manager.SystemContext, true);
            alarm.SetShelvingState(manager.SystemContext, true, true, 0);

            builder.WithShelving(TimeSpan.FromHours(1)).WithSuppression().WithOutOfService().WithSilence()
                .WithLatching();

            Assert.Multiple(() =>
            {
                Assert.That(alarm.SuppressedState!.Id!.Value, Is.True);
                Assert.That(alarm.OutOfServiceState!.Id!.Value, Is.True);
                Assert.That(alarm.SilenceState!.Id!.Value, Is.True);
                Assert.That(alarm.LatchedState!.Id!.Value, Is.True);
                Assert.That(
                    alarm.ShelvingState!.CurrentState!.Id!.Value,
                    Is.EqualTo(ObjectIds.ShelvedStateMachineType_OneShotShelved));
            });
            alarm.SetShelvingState(manager.SystemContext, false, false, 0);
        }

        [Test]
        public async Task DisabledAlarmIsUnshelvedWithoutAnEventAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            alarm.SetEnableState(manager.SystemContext, false);
            manager.Events.Clear();

            manager.Clock.Advance(TimeSpan.FromMinutes(10));

            Assert.That(manager.Events, Is.Empty);
            AssertUnshelved(alarm);
        }

        [Test]
        public async Task SuppressedAlarmStaysSuppressedWhenTheShelvingTimeEndsAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            alarm.AddSuppressedState(manager.SystemContext);
            alarm.SetSuppressedState(manager.SystemContext, true);
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            manager.Events.Clear();

            manager.Clock.Advance(TimeSpan.FromMinutes(10));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            AssertUnshelved(alarm);
            Assert.That(alarm.SuppressedOrShelved!.Value, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task NothingIsReportedAfterTheEndOfTheNodeManagerAsync(bool deleteAddressSpace)
        {
            AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            await manager.StartAsync();
            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            if (deleteAddressSpace)
            {
                await manager.DeleteAddressSpaceAsync();
            }
            manager.Dispose();
            manager.Events.Clear();
            int changes = 0;
            alarm.StateChanged += (_, _, _) => changes++;

            manager.Clock.Advance(TimeSpan.FromHours(2));

            Assert.That(manager.Events, Is.Empty);
            Assert.That(changes, Is.Zero, "the timers are stopped");
        }

        [Test]
        public async Task SuppressionMethodsWorkAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            AlarmConditionState alarm = CreateAlarm(manager).WithSuppression().Alarm;

            Assert.That(await CallAsync(manager, alarm, alarm.Suppress), Is.EqualTo(Good));
            Assert.That(alarm.SuppressedState!.Id!.Value, Is.True);
            Assert.That(await CallAsync(manager, alarm, alarm.Unsuppress), Is.EqualTo(Good));
            Assert.That(alarm.SuppressedState.Id.Value, Is.False);
        }

        [Test]
        public async Task OutOfServiceMethodsWorkAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            AlarmConditionState alarm = CreateAlarm(manager).WithOutOfService().Alarm;

            Assert.That(await CallAsync(manager, alarm, alarm.RemoveFromService), Is.EqualTo(Good));
            Assert.That(alarm.OutOfServiceState!.Id!.Value, Is.True);
            Assert.That(await CallAsync(manager, alarm, alarm.PlaceInService), Is.EqualTo(Good));
            Assert.That(alarm.OutOfServiceState.Id.Value, Is.False);
        }

        [Test]
        public void StatesCanBeAddedWithoutTheirMethods()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());

            AlarmConditionState alarm = CreateAlarm(manager)
                .WithSuppression(clientMethods: false)
                .WithOutOfService(clientMethods: false)
                .WithSilence(clientMethods: false)
                .Alarm;

            Assert.That(alarm.SuppressedState!.Id!.Value, Is.False);
            Assert.That(alarm.OutOfServiceState!.Id!.Value, Is.False);
            Assert.That(alarm.SilenceState!.Id!.Value, Is.False);
            Assert.That(
                new[] { alarm.Suppress, alarm.Unsuppress, alarm.RemoveFromService, alarm.PlaceInService, alarm.Silence },
                Is.All.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LatchFollowsTheStateOfAnExistingAlarm(bool active)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateAlarm(manager);
            ExclusiveLimitAlarmState alarm = builder.Alarm;
            alarm.SetAcknowledgedState(manager.SystemContext, true);
            alarm.SetActiveState(manager.SystemContext, active);

            builder.WithLatching();
            alarm.SetActiveState(manager.SystemContext, false);

            Assert.That(alarm.LatchedState!.Id!.Value, Is.EqualTo(active));
            Assert.That(alarm.Retain!.Value, Is.EqualTo(active));
        }

        [Test]
        public async Task LatchedAlarmIsRetainedUntilResetAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateAlarm(manager)
                .WithLimits(high: 70)
                .WithLatching()
                .WithSilence()
                .MonitorVariable(manager.Input)
                .EvaluateLimits(o => o.RequireAcknowledgement = false)
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(75.0));
            Assert.That(await CallAsync(manager, alarm, alarm.Silence), Is.EqualTo(Good));
            Assert.That(alarm.SilenceState!.Id!.Value, Is.True);
            manager.Write(manager.Input, new Variant(50.0));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
            Assert.That(alarm.Retain!.Value, Is.True);

            Assert.That(await CallAsync(manager, alarm, alarm.Reset), Is.EqualTo(Good));
            Assert.That(alarm.Retain.Value, Is.False);

            manager.Write(manager.Input, new Variant(75.0));
            Assert.That(alarm.SilenceState.Id.Value, Is.False, "a new activation ends the silence");
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public void AlarmGroupReferencesItsMember()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var group = new AlarmGroupState(null) { NodeId = new NodeId("Group", 1) };

            AlarmConditionState alarm = CreateAlarm(manager).InAlarmGroup(group).Alarm;

            Assert.That(
                new AlarmGroup(group).GetMemberIds(manager.SystemContext),
                Is.EqualTo(new[] { alarm.NodeId }));
        }

        [TestCase("Reset")]
        [TestCase("Silence")]
        [TestCase("Suppress")]
        [TestCase("RemoveFromService")]
        [TestCase("OneShotShelve")]
        public async Task EventOfAMethodShowsItsChangeAsync(string name)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateAlarm(manager)
                .WithLatching().WithSilence().WithSuppression().WithOutOfService()
                .WithShelving(TimeSpan.FromHours(1))
                .Alarm;
            alarm.AutoReportStateChanges = true;
            alarm.SetAreEventsMonitored(manager.SystemContext, true, true);
            alarm.SetAcknowledgedState(manager.SystemContext, true);
            alarm.SetLimitState(manager.SystemContext, LimitAlarmStates.High);
            if (name != "Silence")
            {
                alarm.SetLimitState(manager.SystemContext, LimitAlarmStates.Inactive);
            }
            (MethodState? method, BaseVariableState state) = name switch
            {
                "Reset" => (alarm.Reset, alarm.LatchedState!.Id!),
                "Silence" => (alarm.Silence, alarm.SilenceState!.Id!),
                "Suppress" => (alarm.Suppress, alarm.SuppressedState!.Id!),
                "RemoveFromService" => (alarm.RemoveFromService, alarm.OutOfServiceState!.Id!),
                _ => ((MethodState?)alarm.ShelvingState!.OneShotShelve, alarm.SuppressedOrShelved!)
            };
            manager.Events.Clear();

            // A sink of the change puts the alarm into another state before the method ends.
            bool changed = false;
            state.StateChanged += (context, _, _) =>
            {
                if (!changed)
                {
                    changed = true;
                    alarm.SetSeverity(context, EventSeverity.Max);
                }
            };
            Assert.That(await CallAsync(manager, alarm, method), Is.EqualTo(Good));

            Assert.That(changed, Is.True);
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].Severity, Is.Not.EqualTo((ushort)EventSeverity.Max));
        }

        [Test]
        public async Task ResetFailsIfTheAlarmBecomesActiveMeanwhileAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateAlarm(manager).WithLatching().Alarm;
            alarm.SetAcknowledgedState(manager.SystemContext, true);
            alarm.SetLimitState(manager.SystemContext, LimitAlarmStates.High);
            alarm.SetLimitState(manager.SystemContext, LimitAlarmStates.Inactive);
            Assert.That(alarm.LatchedState!.Id!.Value, Is.True);
            alarm.OnResetRequested = (context, _) =>
            {
                alarm.SetLimitState(context, LimitAlarmStates.High);
                return ServiceResult.Good;
            };

            Assert.That(
                await CallAsync(manager, alarm, alarm.Reset), Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));

            Assert.That(alarm.LatchedState.Id.Value, Is.True);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task SinksGetTheChangesOfAFailedShelvingAsync(bool throws)
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            int notified = 0;
            alarm.SuppressedOrShelved!.StateChanged += (_, _, _) => notified++;
            alarm.OnShelve = (context, condition, _, _, _) =>
            {
                condition.SetShelvingState(context, true, true, 0);
                Assert.That(notified, Is.Zero, "the method did not report the change yet");
                return throws ? throw new InvalidOperationException("rejected") : StatusCodes.BadInvalidState;
            };

            StatusCode result = await CallAsync(manager, alarm, alarm.ShelvingState!.OneShotShelve);

            Assert.That(StatusCode.IsBad(result), Is.True);
            Assert.That(notified, Is.EqualTo(1));
            Assert.That(manager.Events, Is.Empty);
        }

        [TestCase(true)]
        [TestCase(false)]
        [CancelAfter(30000)]
        public async Task ChangeOfAMethodHandlerIsReportedWithItsEventAsync(bool changes)
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            await using var reporter = new AlarmConditionReporter(
                manager.SystemContext, alarm, new AlarmReporterOptions { WaitForDelivery = true });
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            AlarmConditionShelveEventHandler shelve = alarm.OnShelve!;
            alarm.OnShelve = (context, condition, shelving, oneShot, time) =>
            {
                ServiceResult? result = changes ? shelve(context, condition, shelving, oneShot, time) : null;
                entered.Set();
                release.Wait(10_000);
                return result ?? shelve(context, condition, shelving, oneShot, time);
            };
            int notified = 0;
            alarm.SuppressedOrShelved!.StateChanged += (_, _, _) => notified++;

            Task call = Task.Run(() => ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10)));
            Assert.That(entered.Wait(10_000), Is.True);
            Task evaluation = reporter.ApplyAsync(new AlarmTransition
            {
                State = LimitAlarmStates.High,
                Severity = EventSeverity.High
            }).AsTask();

            Assert.That(notified, Is.Zero, "the change of the method is not complete");
            Assert.That(evaluation.IsCompleted, Is.EqualTo(!changes), "its event waits for a change of the method");
            Assert.That(manager.Events, Has.Count.EqualTo(changes ? 0 : 1));
            release.Set();
            await call;
            await evaluation;

            Assert.That(notified, Is.EqualTo(1));
            Assert.That(manager.Events, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task SecondOfTwoShelveCallsIsRejectedAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            AlarmConditionShelveEventHandler shelve = alarm.OnShelve!;
            bool first = true;
            alarm.OnShelve = (context, condition, shelving, oneShot, time) =>
            {
                if (first)
                {
                    // Both calls found the alarm unshelved.
                    first = false;
                    ShelveAsync(manager, alarm, TimeSpan.FromMinutes(1)).GetAwaiter().GetResult();
                }
                return shelve(context, condition, shelving, oneShot, time);
            };

            ServiceResult result = await alarm.ShelvingState!.TimedShelve!.CallAsync(
                manager.SystemContext,
                alarm.NodeId,
                [new Variant(600_000.0)],
                new List<ServiceResult>(),
                new List<Variant>());

            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConditionAlreadyShelved));
            Assert.That(alarm.ShelvingState.UnshelveTime!.Value, Is.EqualTo(60_000));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task ShelvingEndsAfterItWasReportedAsync()
        {
            using AlarmTestManager manager = CreateShelvable(out AlarmConditionState alarm);
            AlarmConditionShelveEventHandler shelve = alarm.OnShelve!;
            alarm.OnShelve = (context, condition, shelving, oneShot, time) =>
            {
                ServiceResult result = shelve(context, condition, shelving, oneShot, time);
                manager.Clock.Advance(TimeSpan.FromMinutes(20));
                Assert.That(alarm.SuppressedOrShelved!.Value, Is.True);
                return result;
            };

            await ShelveAsync(manager, alarm, TimeSpan.FromMinutes(10));
            Assert.That(manager.Events, Has.Count.EqualTo(1));

            manager.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Has.Count.EqualTo(2));
            AssertUnshelved(alarm);
        }

        [Test]
        public void InvalidArgumentsAreRejected()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateAlarm(manager);

            Assert.Multiple(() =>
            {
                Assert.That(
                    () => builder.WithShelving(TimeSpan.Zero), Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => builder.InAlarmGroup(null!), Throws.ArgumentNullException);
                Assert.That(
                    () => ((IAlarmBuilder<ExclusiveLimitAlarmState>)null!).WithConfirm(),
                    Throws.ArgumentNullException);
            });
        }

        private static StatusCode Good => StatusCodes.Good;

        private static IAlarmBuilder<ExclusiveLimitAlarmState> CreateAlarm(AlarmTestManager manager)
        {
            return manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Alarm", 1));
        }

        /// <summary>
        /// Creates a manager with an alarm whose shelving time runs on the clock of the manager.
        /// </summary>
        private static AlarmTestManager CreateShelvable(out AlarmConditionState alarm)
        {
            var manager = new AlarmTestManager(new FakeTimeProvider());
            var types = (TypeTable)manager.Server.TypeTree;
            types.AddSubtype(DataTypeIds.Double, NodeId.Null);
            types.AddSubtype(DataTypeIds.Duration, DataTypeIds.Double);
            alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(
                    new QualifiedName("Alarm", 1),
                    parent => new AlarmConditionState(manager.Context.Telemetry, parent, manager.Clock))
                .WithShelving(TimeSpan.FromHours(1))
                .Alarm;
            alarm.AutoReportStateChanges = true;
            alarm.SetAreEventsMonitored(manager.SystemContext, true, false);
            alarm.SetActiveState(manager.SystemContext, false);
            alarm.SetAcknowledgedState(manager.SystemContext, true);
            return manager;
        }

        private static async Task ShelveAsync(AlarmTestManager manager, AlarmConditionState alarm, TimeSpan? time)
        {
            ShelvedStateMachineState shelving = alarm.ShelvingState!;
            MethodState method = time == null ? shelving.OneShotShelve! : shelving.TimedShelve!;
            ArrayOf<Variant> arguments = time == null ? [] : [new Variant(time.Value.TotalMilliseconds)];
            var errors = new List<ServiceResult>();
            ServiceResult result = await method.CallAsync(
                manager.SystemContext, alarm.NodeId, arguments, errors, new List<Variant>());
            Assert.That(result.StatusCode, Is.EqualTo(Good));
            Assert.That(errors.TrueForAll(ServiceResult.IsGood), Is.True);
            Assert.That(alarm.SuppressedOrShelved!.Value, Is.True);
        }

        private static void AssertUnshelved(AlarmConditionState alarm)
        {
            Assert.That(
                alarm.ShelvingState!.CurrentState!.Id!.Value,
                Is.EqualTo(ObjectIds.ShelvedStateMachineType_Unshelved));
            Assert.That(alarm.ShelvingState.UnshelveTime!.Value, Is.Zero);
        }

        private static async Task<StatusCode> CallAsync(
            AlarmTestManager manager, AlarmConditionState alarm, MethodState? method)
        {
            ServiceResult result = await method!.CallAsync(
                manager.SystemContext, alarm.NodeId, [], new List<ServiceResult>(), new List<Variant>());
            return result.StatusCode;
        }

        private static void Collect(ISystemContext context, NodeState parent, List<NodeState> result)
        {
            var children = new List<BaseInstanceState>();
            parent.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                result.Add(child);
                Collect(context, child, result);
            }
        }
    }
}
