// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Alarms;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Tests.Alarms;

namespace Opc.Ua.Server.Tests.Fluent
{
    [TestFixture]
    [Category("Fluent")]
    [Parallelizable]
    [CancelAfter(30000)]
    public sealed class AlarmEvaluationBuilderExtensionsTests
    {
        [Test]
        public async Task LimitAlarmFollowsItsInputAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .WithSeverities(highHigh: EventSeverity.Max)
                .EvaluateLimits().Alarm;
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            Assert.That(manager.Events, Is.Empty, "a normal input reports nothing at the start");
            Assert.That(alarm.Retain!.Value, Is.False);

            manager.Write(manager.Input, new Variant(75.0));
            manager.Write(manager.Input, new Variant(76.0));
            manager.Write(manager.Input, new Variant(95));
            manager.Write(manager.Input, new Variant(50.0));

            Assert.That(
                manager.Events.Select(e => (e.Active, e.Severity)),
                Is.EqualTo(new[]
                {
                    (true, (ushort)EventSeverity.High),
                    (true, (ushort)EventSeverity.Max),
                    (false, (ushort)EventSeverity.Low)
                }));
            Assert.That(manager.Events[0].Message, Is.EqualTo("Alarm is High at 75."));
            Assert.That(alarm.InputNode!.Value, Is.EqualTo(manager.Input.NodeId));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task InputInAlarmIsReportedAtTheStartAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            manager.Write(manager.Input, new Variant(95.0));
            Assert.That(manager.Events, Is.Empty);

            await manager.StartAsync();

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task UnusableInputKeepsTheStateAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Write(manager.Input, new Variant(75.0));
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager).EvaluateLimits().Alarm;
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(50.0), StatusCodes.BadNoCommunication);
            manager.Write(manager.Input, new Variant(double.NaN));
            manager.Write(manager.Input, new Variant("text"));

            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(
                manager.Events.Select(e => e.Quality),
                Is.EqualTo(new StatusCode[]
                {
                    StatusCodes.Good,
                    StatusCodes.BadNoCommunication,
                    StatusCodes.BadOutOfRange,
                    StatusCodes.BadTypeMismatch
                }));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task DeviationFollowsInputAndSetpointAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Write(manager.Input, new Variant(50.0));
            manager.Write(manager.Reference, new Variant(50.0));
            ExclusiveDeviationAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new ExclusiveDeviationAlarmState(parent))
                .WithLimits(high: 20, low: -20)
                .MonitorVariable(manager.Input)
                .EvaluateDeviation(manager.Reference, o => o.Deadband = 2)
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(75.0));
            Assert.That(alarm.LimitState!.CurrentState!.Value.Text, Is.EqualTo("High"));
            manager.Write(manager.Reference, new Variant(56.0));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True, "19 is within the deadband");
            manager.Write(manager.Reference, new Variant(60.0));
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            manager.Write(manager.Reference, new Variant(100.0));
            Assert.That(alarm.LimitState.CurrentState.Value.Text, Is.EqualTo("Low"));

            Assert.That(alarm.SetpointNode!.Value, Is.EqualTo(manager.Reference.NodeId));
            Assert.That(alarm.HighDeadband!.Value, Is.EqualTo(2));
            Assert.That(alarm.LowDeadband!.Value, Is.EqualTo(2));
            Assert.That(alarm.HighHighDeadband, Is.Null);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task RateOfChangeIsMeasuredPerSecondAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            NonExclusiveRateOfChangeAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(
                    new QualifiedName("Alarm", 1), parent => new NonExclusiveRateOfChangeAlarmState(parent))
                .WithLimits(high: 5, low: -5)
                .MonitorVariable(manager.Input)
                .EvaluateRateOfChange(TimeSpan.FromSeconds(2))
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(8.0));
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False, "8 in 2 s is 4 per second");

            manager.Write(manager.Input, new Variant(20.0));
            Assert.That(alarm.ActiveState.Id.Value, Is.False, "evaluated with the next sample");
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.That(alarm.ActiveState.Id.Value, Is.True, "12 in 2 s is 6 per second");

            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.That(alarm.ActiveState.Id.Value, Is.False, "a constant value has no rate");
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task OffNormalComparesWithAConstantAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Write(manager.Input, new Variant(true));
            OffNormalAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateOffNormalAlarm(new QualifiedName("Alarm", 1))
                .MonitorVariable(manager.Input)
                .EvaluateOffNormal(new Variant(true), o => o.Message = e => new LocalizedText($"now {e.Value}"))
                .Alarm;
            await manager.StartAsync();
            Assert.That(manager.Events, Is.Empty);

            manager.Write(manager.Input, new Variant(false));

            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(manager.Events[0].Message, Is.EqualTo("now False"));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task OffNormalComparesWithTheNormalStateAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            OffNormalAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateOffNormalAlarm(new QualifiedName("Alarm", 1))
                .MonitorVariable(manager.Input)
                .EvaluateOffNormal(manager.Reference)
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Reference, new Variant(1));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            manager.Write(manager.Input, new Variant(1.0));
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            Assert.That(alarm.NormalState!.Value, Is.EqualTo(manager.Reference.NodeId));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task DiscrepancyAllowsTheExpectedTimeAfterEachTargetAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            DiscrepancyAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new DiscrepancyAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateDiscrepancy(manager.Reference, TimeSpan.FromSeconds(10), tolerance: 0.5)
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Reference, new Variant(5.0));
            clock.Advance(TimeSpan.FromSeconds(8));
            manager.Write(manager.Input, new Variant(3.0));
            clock.Advance(TimeSpan.FromSeconds(1));
            manager.Write(manager.Reference, new Variant(6.0));
            clock.Advance(TimeSpan.FromSeconds(9));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False, "the second target started the time again");
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);

            manager.Write(manager.Input, new Variant(5.6));
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            Assert.That(alarm.TargetValueNode!.Value, Is.EqualTo(manager.Reference.NodeId));
            Assert.That(alarm.ExpectedTime!.Value, Is.EqualTo(10000));
            Assert.That(alarm.Tolerance!.Value, Is.EqualTo(0.5));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task DiscrepancyCountsTheExpectedTimeFromTheLastNewTargetAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            DiscrepancyAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new DiscrepancyAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateDiscrepancy(manager.Reference, TimeSpan.FromSeconds(10), tolerance: 0.5)
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Reference, new Variant(5.0));
            clock.Advance(TimeSpan.FromSeconds(6));
            // The same target again, then an input that is there for a moment only.
            manager.Write(manager.Reference, new Variant(5.0));
            manager.Write(manager.Input, new Variant(5.0));
            manager.Write(manager.Input, new Variant(3.0));
            clock.Advance(TimeSpan.FromSeconds(3));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(alarm.ActiveState.Id.Value, Is.True, "10 s after the target");

            manager.Write(manager.Input, new Variant(5.0));
            manager.Write(manager.Input, new Variant(3.0));
            Assert.That(alarm.ActiveState.Id.Value, Is.True, "the time for this target is over");
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task DiscrepancyAppliesTheDelayAfterTheExpectedTimeAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            DiscrepancyAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new DiscrepancyAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateDiscrepancy(
                    manager.Reference,
                    TimeSpan.FromSeconds(10),
                    tolerance: 0.5,
                    o => o.OnDelay = TimeSpan.FromSeconds(5))
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Reference, new Variant(5.0));
            clock.Advance(TimeSpan.FromSeconds(14));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task DelayCanBeLongerThanATimerAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .EvaluateLimits(o => o.OnDelay = TimeSpan.FromDays(60)).Alarm;
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(75.0));
            manager.Clock.Advance(TimeSpan.FromDays(59));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
            manager.Clock.Advance(TimeSpan.FromDays(1));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task OffNormalComparesLargeIntegersExactlyAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            OffNormalAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new OffNormalAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateOffNormal(new Variant(ulong.MaxValue))
                .Alarm;
            manager.Write(manager.Input, new Variant(ulong.MaxValue));
            await manager.StartAsync();
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);

            manager.Write(manager.Input, new Variant(ulong.MaxValue - 1));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task OffNormalComparesIntegersOfDifferentTypesAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            OffNormalAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new OffNormalAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateOffNormal(new Variant(-3L))
                .Alarm;
            manager.Write(manager.Input, new Variant((short)-3));
            await manager.StartAsync();
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);

            manager.Write(manager.Input, new Variant((short)3));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task RateOfChangeStartsAgainAfterABadInputAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .EvaluateRateOfChange(TimeSpan.FromSeconds(1)).Alarm;
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(500.0), StatusCodes.BadNoCommunication);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(alarm.Quality!.Value, Is.EqualTo((StatusCode)StatusCodes.BadNoCommunication));
            manager.Write(manager.Input, new Variant(1000.0));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False, "the first good value has no rate");

            manager.Write(manager.Input, new Variant(1080.0));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            Assert.That(alarm.Quality.Value, Is.EqualTo((StatusCode)StatusCodes.Good));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task DeadbandAppliesToAllLimitsAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Write(manager.Input, new Variant(50.0));
            ExclusiveLimitAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Alarm", 1))
                .WithLimits(90, 70, 30, 10)
                .MonitorVariable(manager.Input)
                .EvaluateLimits(o => o.Deadband = 2).Alarm;
            await manager.StartAsync();

            var states = new List<string>();
            foreach (double value in new[] { 9.0, 11.0, 12.5, 31.0, 33.0, 91.0, 89.0, 87.0, 69.0, 67.0 })
            {
                manager.Write(manager.Input, new Variant(value));
                states.Add(alarm.ActiveState!.Id!.Value ? alarm.LimitState!.CurrentState!.Value.Text! : "-");
            }

            Assert.That(
                string.Join(" ", states),
                Is.EqualTo("LowLow LowLow Low Low - HighHigh HighHigh High High -"));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EvaluationEndsAfterTheRunningDeliveryAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Root.OnReportEventAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            manager.Write(manager.Input, new Variant(75.0));
            manager.Write(manager.Input, new Variant(50.0));

            Task end = manager.DeleteAddressSpaceAsync().AsTask();
            Assert.That(end.IsCompleted, Is.False);
            release.SetResult(true);
            await end;

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
        }

        [Test]
        public async Task NonExclusiveAlarmStartsWithoutActiveLimitsAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            NonExclusiveLimitAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new NonExclusiveLimitAlarmState(parent))
                .WithLimits(high: 70)
                .MonitorVariable(manager.Input)
                .ConfigureAlarm(a =>
                {
                    a.AddHighState(manager.SystemContext);
                    a.SetLimitState(manager.SystemContext, LimitAlarmStates.High);
                })
                .EvaluateLimits()
                .Alarm;
            await manager.StartAsync();

            Assert.That(alarm.HighState!.Id!.Value, Is.False);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task FunctionDecidesAboutStateAndSeverityAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var current = new List<LimitAlarmStates>();
            AlarmConditionState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new DiscreteAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateState(
                    (value, state) =>
                    {
                        current.Add(state);
                        return (LimitAlarmStates)value.WrappedValue.GetInt32();
                    },
                    o => o.SeveritySelector = e => e.State == LimitAlarmStates.LowLow
                        ? EventSeverity.Max
                        : EventSeverity.Medium)
                .Alarm;
            manager.Write(manager.Input, new Variant((int)LimitAlarmStates.Inactive));
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant((int)LimitAlarmStates.High));
            manager.Write(manager.Input, new Variant((int)LimitAlarmStates.LowLow));
            manager.Write(manager.Input, new Variant((int)LimitAlarmStates.Inactive), StatusCodes.BadNoData);
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True, "a bad input keeps the state");
            manager.Write(manager.Input, new Variant((int)LimitAlarmStates.Inactive));

            Assert.That(
                manager.Events.Select(e => (e.Active, e.Severity, e.Quality)),
                Is.EqualTo(new (bool, ushort, StatusCode)[]
                {
                    (true, (ushort)EventSeverity.Medium, StatusCodes.Good),
                    (true, (ushort)EventSeverity.Max, StatusCodes.Good),
                    (true, (ushort)EventSeverity.Max, StatusCodes.BadNoData),
                    (false, (ushort)EventSeverity.Low, StatusCodes.Good)
                }));
            Assert.That(
                current,
                Is.EqualTo(new[]
                {
                    LimitAlarmStates.Inactive,
                    LimitAlarmStates.Inactive,
                    LimitAlarmStates.High,
                    LimitAlarmStates.LowLow
                }));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task CombinedStatesUseTheSeverityOfTheMostImportantOneAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Builder.Node(manager.Root.NodeId)
                .CreateLimitAlarm(new QualifiedName("Alarm", 1))
                .WithLimits(highHigh: 90, high: 70)
                .MonitorVariable(manager.Input)
                .WithSeverities(highHigh: EventSeverity.Max, high: EventSeverity.MediumHigh)
                .EvaluateState((_, _) => LimitAlarmStates.HighHigh | LimitAlarmStates.High);
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(1.0));

            Assert.That(manager.Events[^1].Severity, Is.EqualTo((ushort)EventSeverity.Max));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task RateOfALargeDifferenceDoesNotOverflowAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            NonExclusiveRateOfChangeAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(
                    new QualifiedName("Alarm", 1), parent => new NonExclusiveRateOfChangeAlarmState(parent))
                .WithLimits(highHigh: 3e306, high: 1e306)
                .MonitorVariable(manager.Input)
                .EvaluateRateOfChange(TimeSpan.FromSeconds(100))
                .Alarm;
            manager.Write(manager.Input, new Variant(-1e308));
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(1e308));
            clock.Advance(TimeSpan.FromSeconds(100));

            Assert.That(alarm.HighState!.Id!.Value, Is.True, "2e306 per second");
            Assert.That(alarm.HighHighState!.Id!.Value, Is.False);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task TimerDoesNotEvaluateAValueBeforeItsPublicationAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateRateOfChange(TimeSpan.FromSeconds(1));
            await manager.StartAsync();

            manager.Input.WrappedValue = new Variant(80.0);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Is.Empty, "the writer did not publish the value yet");

            manager.Input.ClearChangeMasks(manager.SystemContext, false);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task NonExclusiveAlarmGetsTheStatesOfItsLimitsAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            NonExclusiveLimitAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateLimitAlarm(new QualifiedName("Alarm", 1))
                .WithLimits(high: 70)
                .MonitorVariable(manager.Input)
                .EvaluateLimits()
                .Alarm;
            await manager.StartAsync();
            Assert.That(alarm.HighState?.Id?.Value, Is.False);
            Assert.That(alarm.HighHighState, Is.Null);
            Assert.That(alarm.LowState, Is.Null);
            Assert.That(manager.FindPredefinedNode<TwoStateVariableState>(alarm.HighState!.NodeId), Is.Not.Null);

            manager.Write(manager.Input, new Variant(75.0));

            Assert.That(alarm.HighState.Id!.Value, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task FunctionNeedsNoLimitsOfALimitAlarmAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Alarm", 1))
                .MonitorVariable(manager.Input)
                .EvaluateState((value, _) => value.WrappedValue.GetDouble() > 1
                    ? LimitAlarmStates.High
                    : LimitAlarmStates.Inactive)
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(2.0));

            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task AttachedAlarmKeepsItsStateAsync(bool active)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var alarm = new OffNormalAlarmState(manager.Root);
            alarm.Create(
                manager.SystemContext,
                new NodeId("Alarm", 1),
                new QualifiedName("Alarm", 1),
                new LocalizedText("Alarm"),
                true);
            alarm.SetActiveState(manager.SystemContext, active);
            alarm.SetAcknowledgedState(manager.SystemContext, false);
            alarm.SetSeverity(manager.SystemContext, EventSeverity.High);
            alarm.EventId!.Value = ByteString.From([1, 2, 3]);
            var states = new List<LimitAlarmStates>();
            manager.Builder.Add(alarm, manager.Root.NodeId).AsAlarm()
                .MonitorVariable(manager.Input)
                .EvaluateState((value, state) =>
                {
                    states.Add(state);
                    return value.WrappedValue.GetDouble() > 0 ? LimitAlarmStates.High : LimitAlarmStates.Inactive;
                });

            Assert.That(alarm.ActiveState!.Id!.Value, Is.EqualTo(active));
            Assert.That(alarm.AckedState!.Id!.Value, Is.False);
            Assert.That(alarm.Severity!.Value, Is.EqualTo((ushort)EventSeverity.High));

            manager.Write(manager.Input, new Variant(active ? 1.0 : 0.0));
            await manager.StartAsync();

            Assert.That(states[0], Is.EqualTo(active ? LimitAlarmStates.High : LimitAlarmStates.Inactive));
            Assert.That(alarm.ActiveState.Id.Value, Is.EqualTo(active));
            Assert.That(alarm.AckedState.Id.Value, Is.False, "nobody acknowledged the alarm");
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task PublishedSeverityReplacesTheSelectedOneAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager)
                .WithSeverities(highHigh: EventSeverity.Max)
                .EvaluateLimits(o => o.SeveritySelector = _ => EventSeverity.Medium);
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(75.0));
            manager.Write(manager.Input, new Variant(95.0));

            Assert.That(
                manager.Events.Select(e => e.Severity),
                Is.EqualTo(new[] { (ushort)EventSeverity.Medium, (ushort)EventSeverity.Max }));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task MonitoredItemsGetTheValueBeforeTheEventAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            await manager.StartAsync();
            var order = new List<string>();
            manager.BeforeReport = () => order.Add("event");
            manager.Input.OnStateChangedAsync = (_, _, _, _) =>
            {
                order.Add("value");
                return default;
            };

            manager.Write(manager.Input, new Variant(95.0));

            Assert.That(string.Join(" ", order), Is.EqualTo("value event"));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EachPublicationIsEvaluatedWithItsOwnValueAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            bool nested = false;
            manager.Input.OnStateChangedAsync = (_, _, _, _) =>
            {
                if (!nested)
                {
                    // Another writer publishes before the evaluation of the first value.
                    nested = true;
                    manager.Write(manager.Input, new Variant(50.0));
                }
                return default;
            };

            manager.Write(manager.Input, new Variant(75.0));

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            Assert.That(manager.Events[0].Message, Is.EqualTo("Alarm is High at 75."));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EventIsNotReportedBeforeTheNotificationOfItsValueEndsAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Input.OnStateChangedAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            manager.Input.WrappedValue = new Variant(75.0);
            Task write = manager.Input.ClearChangeMasksAsync(manager.SystemContext, false).AsTask();

            Assert.That(manager.Events, Is.Empty);
            release.SetResult(true);
            await write;

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task FailedNotificationDoesNotStopTheEvaluationAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            manager.Input.OnStateChangedAsync = (_, _, _, _) => throw new InvalidOperationException("rejected");
            Assert.That(
                () => manager.Write(manager.Input, new Variant(75.0)), Throws.InvalidOperationException);
            manager.Input.OnStateChangedAsync = null;

            manager.Write(manager.Input, new Variant(50.0));
            Assert.That(manager.Events, Is.Empty, "the clients never got the high value");
            manager.Write(manager.Input, new Variant(75.0));
            manager.Write(manager.Input, new Variant(50.0));

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task LaterPublicationWaitsForTheNotificationOfTheEarlierOneAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            (TaskCompletionSource<bool> release, Task write) = BeginWrite(manager, 75.0);

            manager.Write(manager.Input, new Variant(50.0));
            Assert.That(manager.Events, Is.Empty, "the first value is not notified yet");
            release.SetResult(true);
            await write;

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task FailedPublicationDoesNotBlockTheLaterOneAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            (TaskCompletionSource<bool> release, Task write) = BeginWrite(manager, 75.0);
            manager.Write(manager.Input, new Variant(95.0));

            release.SetException(new InvalidOperationException("rejected"));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await write);

            Assert.That(manager.Events, Has.Count.EqualTo(1), "only the value the clients got is evaluated");
            Assert.That(manager.Events[0].Severity, Is.EqualTo(manager.Events.Max(e => e.Severity)));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task FailedReferenceDoesNotHideALaterInputAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Write(manager.Input, new Variant(50.0));
            manager.Write(manager.Reference, new Variant(50.0));
            CreateLimitAlarm(manager).EvaluateDeviation(manager.Reference);
            await manager.StartAsync();
            manager.Reference.OnStateChangedAsync =
                (_, _, _, _) => throw new InvalidOperationException("rejected");
            Assert.That(
                () => manager.Write(manager.Reference, new Variant(-50.0)), Throws.InvalidOperationException);
            manager.Reference.OnStateChangedAsync = null;

            manager.Write(manager.Input, new Variant(125.0));
            Assert.That(manager.Events, Is.Empty, "the clients do not have the reference");
            manager.Write(manager.Reference, new Variant(50.0));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].Active, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task NothingIsReportedAfterTheEvaluationEndedAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            Task? end = null;
            bool ends = false;
            manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new DiscreteAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateState((value, _) =>
                {
                    if (ends)
                    {
                        end = manager.DeleteAddressSpaceAsync().AsTask();
                    }
                    return value.WrappedValue.GetDouble() > 70 ? LimitAlarmStates.High : LimitAlarmStates.Inactive;
                });
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            manager.BeforeReport = () => throw new InvalidOperationException("rejected");
            manager.Write(manager.Input, new Variant(75.0));
            manager.BeforeReport = null;

            // The event of the high value waits while the evaluation of the next one ends the monitor.
            ends = true;
            manager.Write(manager.Input, new Variant(50.0));
            await end!;

            Assert.That(manager.Events, Is.Empty);
        }

        [Test]
        public async Task DelayDoesNotOvertakeAPublishedValueAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateLimits(o => o.OnDelay = TimeSpan.FromSeconds(5));
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            manager.Write(manager.Input, new Variant(75.0));
            clock.Advance(TimeSpan.FromSeconds(4));
            (TaskCompletionSource<bool> release, Task write) = BeginWrite(manager, 50.0);

            clock.Advance(TimeSpan.FromSeconds(1));
            release.SetResult(true);
            await write;

            Assert.That(manager.Events, Is.Empty, "the value was normal before the delay ended");
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task SampledRateWaitsForTheNotificationOfItsValueAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateRateOfChange(TimeSpan.FromSeconds(1));
            await manager.StartAsync();
            (TaskCompletionSource<bool> release, Task write) = BeginWrite(manager, 80.0);

            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Is.Empty, "the clients do not have the value yet");
            release.SetResult(true);
            await write;

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ValueReplacedByAHandlerIsNotEvaluatedAsync(bool single)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var delivered = new List<Variant>();
            manager.Input.OnStateChangedAsync = (_, _, _, _) =>
            {
                delivered.Add(manager.Input.WrappedValue);
                return default;
            };
            if (single)
            {
                manager.Input.OnStateChanged = Replace;
            }
            else
            {
                manager.Input.StateChanged += Replace;
            }
            CreateLimitAlarm(manager).EvaluateLimits();
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(75.0));

            Assert.That(manager.Input.WrappedValue, Is.EqualTo(new Variant(0.0)));
            Assert.That(delivered, Has.All.EqualTo(new Variant(0.0)), "no client gets the high value");
            Assert.That(manager.Events, Is.Empty);

            manager.Write(manager.Input, new Variant(80.0));
            Assert.That(delivered[^1], Is.EqualTo(new Variant(80.0)));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();

            void Replace(ISystemContext context, NodeState node, NodeStateChangeMasks changes)
            {
                if (manager.Input.WrappedValue == new Variant(75.0))
                {
                    manager.Write(manager.Input, new Variant(0.0));
                }
            }
        }

        [Test]
        public async Task DelayStartsWithTheValueThatReplacedAnotherOneAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateLimits(o => o.OnDelay = TimeSpan.FromSeconds(5));
            await manager.StartAsync();
            manager.Input.StateChanged += (_, _, _) =>
            {
                if (manager.Input.WrappedValue == new Variant(50.0))
                {
                    clock.Advance(TimeSpan.FromSeconds(6));
                    manager.Input.WrappedValue = new Variant(75.0);
                }
            };

            manager.Write(manager.Input, new Variant(50.0));
            clock.Advance(TimeSpan.FromSeconds(4));
            Assert.That(manager.Events, Is.Empty, "the value is high for 4 seconds only");
            clock.Advance(TimeSpan.FromSeconds(1));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [TestCase(AccessLevels.CurrentRead)]
        [TestCase(AccessLevels.None)]
        public async Task ValueOfTheSourceIsEvaluatedAsync(byte accessLevel)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Input.AccessLevel = accessLevel;
            manager.Input.UserAccessLevel = accessLevel;
            double current = 100;
            int reads = 0;
            manager.Input.ValueSource = VariableValueSource.Callback(
                (ValueReadHandler)((NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    reads++;
                    value = new Variant(current);
                    return ServiceResult.Good;
                }),
                null);
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager).EvaluateLimits().Alarm;

            await manager.StartAsync();
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True, "the stored value is 0");
            Assert.That(reads, Is.EqualTo(1));

            current = 10;
            manager.Write(manager.Input, new Variant(100.0));
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            Assert.That(reads, Is.EqualTo(2));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EvaluationStartsWhenAnAsynchronousSourceReturnedAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Input.ValueSource = VariableValueSource.Callback(
                async (_, _, _) =>
                {
                    await release.Task.ConfigureAwait(false);
                    return new ValueReadResult(new Variant(100.0));
                });
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager).EvaluateLimits().Alarm;

            await manager.StartAsync();
            Assert.That(manager.Events, Is.Empty);
            release.SetResult(true);

            Assert.That(() => alarm.ActiveState!.Id!.Value, Is.True.After(10_000, 10));
            await manager.DeleteAddressSpaceAsync();
        }

        /// <summary>
        /// A value that is published while the reference is read at the start is evaluated once its notification
        /// ended, and not at all if that failed.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ValuePublishedDuringTheStartWaitsForItsNotificationAsync(bool fails)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var read = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Reference.ValueSource = VariableValueSource.Callback(
                async (_, _, _) =>
                {
                    await read.Task.ConfigureAwait(false);
                    return new ValueReadResult(new Variant(0.0));
                });
            OffNormalAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateOffNormalAlarm(new QualifiedName("Alarm", 1))
                .MonitorVariable(manager.Input)
                .EvaluateOffNormal(manager.Reference)
                .Alarm;
            await manager.StartAsync();
            var notified = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Input.OnStateChangedAsync =
                async (_, _, _, _) => await notified.Task.ConfigureAwait(false);
            manager.Input.WrappedValue = new Variant(1.0);
            Task write = manager.Input.ClearChangeMasksAsync(manager.SystemContext, false).AsTask();

            read.SetResult(true);
            await Task.Delay(100);
            Assert.That(manager.Events, Is.Empty, "the monitored items do not have the value yet");

            if (fails)
            {
                notified.SetException(new InvalidOperationException("rejected"));
                Assert.That(async () => await write, Throws.InvalidOperationException);
                await Task.Delay(100);
                Assert.That(alarm.ActiveState!.Id!.Value, Is.False);

                manager.Input.OnStateChangedAsync = null;
                manager.Write(manager.Input, new Variant(2.0));
            }
            else
            {
                notified.SetResult(true);
                await write;
            }
            Assert.That(() => manager.Events.Count, Is.EqualTo(1).After(10_000, 10));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task InputThatIsItsOwnReferenceIsReadOnceAtTheStartAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            double reads = 0;
            manager.Input.ValueSource = VariableValueSource.Callback(
                (ValueReadHandler)((NodeCallbackContext _, BaseVariableState _, ref Variant value) =>
                {
                    value = new Variant(++reads);
                    return ServiceResult.Good;
                }),
                null);
            OffNormalAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateOffNormalAlarm(new QualifiedName("Alarm", 1))
                .MonitorVariable(manager.Input)
                .EvaluateOffNormal(manager.Input)
                .Alarm;

            await manager.StartAsync();

            Assert.That(reads, Is.EqualTo(1));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task MiddlewareOfTheInputIsAppliedAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Input.UseMiddleware(new ScalingMiddleware());
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager).EvaluateLimits().Alarm;
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(7.5));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True, "clients read 75");
            var monitored = new MonitoredValue(manager.Input, null, Mock.Of<IMonitoringSink>());
            await monitored.ReportAsync(new DataValue(new Variant(1.0)));

            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task ReportedValueIsEvaluatedAfterItsNotificationAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            await manager.StartAsync();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sink = new Mock<IMonitoringSink>();
            sink.Setup(s => s.OnValueChangedAsync(
                    It.IsAny<MonitoredValue>(), It.IsAny<DataValue>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(release.Task));
            var monitored = new MonitoredValue(manager.Input, null, sink.Object);
            await monitored.ReportAsync(new DataValue(new Variant(60.0)));
            monitored.SetMonitored(true);

            Task high = monitored.ReportAsync(new DataValue(new Variant(75.0))).AsTask();
            Task normal = monitored.ReportAsync(new DataValue(new Variant(50.0))).AsTask();
            Assert.That(manager.Events, Is.Empty, "the monitored items do not have the value yet");
            release.SetResult(true);
            await Task.WhenAll(high, normal);

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task ReportedValuesCountForTheRateOfChangeAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateRateOfChange(TimeSpan.FromSeconds(1));
            await manager.StartAsync();
            var monitored = new MonitoredValue(manager.Input, null, Mock.Of<IMonitoringSink>());

            await monitored.ReportAsync(new DataValue(new Variant(80.0)));
            clock.Advance(TimeSpan.FromSeconds(1));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EvaluationContinuesFromTheStateTheApplicationSetAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .EvaluateLimits(o =>
                {
                    o.Deadband = 2;
                    o.OffDelay = TimeSpan.FromSeconds(5);
                })
                .Alarm;
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();

            alarm.SetLimitState(manager.SystemContext, LimitAlarmStates.High);
            manager.Write(manager.Input, new Variant(69.0));
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True, "69 is within the deadband of the high limit");

            manager.Write(manager.Input, new Variant(50.0));
            clock.Advance(TimeSpan.FromSeconds(4));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task ReferenceWrittenByAHandlerIsComparedWithTheDeliveredInputAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Write(manager.Input, new Variant(50.0));
            manager.Write(manager.Reference, new Variant(50.0));
            CreateLimitAlarm(manager).EvaluateDeviation(manager.Reference);
            await manager.StartAsync();
            manager.Input.StateChanged += (_, _, _) =>
            {
                if (manager.Input.WrappedValue == new Variant(150.0))
                {
                    manager.Write(manager.Reference, new Variant(49.0));
                    manager.Input.WrappedValue = new Variant(50.0);
                }
            };

            manager.Write(manager.Input, new Variant(150.0));

            Assert.That(manager.Events, Is.Empty, "no client gets the high input");
            await manager.DeleteAddressSpaceAsync();
        }

        [TestCase(9007199254740993L, 0L, 9007199254740992.0, true)]
        [TestCase(9007199254740993L, 0.0, 9007199254740992.0, true)]
        [TestCase(0.0, 9007199254740993L, 9007199254740992.0, true)]
        [TestCase(9007199254740993L, 1L, 9007199254740992.0, false)]
        [TestCase(9007199254740993L, 0.5, 9007199254740992.0, true)]
        [TestCase(-3L, 1.5, 4.5, false)]
        [TestCase(-3L, 1.5, 4.25, true)]
        [TestCase(5L, double.PositiveInfinity, 1.0, true)]
        [TestCase(5L, 0.0, 0.0, true)]
        public async Task DiscrepancyComparesExactIntegersAsync(
            object input, object target, double tolerance, bool active)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            DiscrepancyAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new DiscrepancyAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateDiscrepancy(manager.Reference, TimeSpan.Zero, tolerance)
                .Alarm;
            await manager.StartAsync();

            manager.Write(manager.Reference, ToVariant(target));
            manager.Write(manager.Input, ToVariant(input));

            Assert.That(alarm.ActiveState!.Id!.Value, Is.EqualTo(active));
            await manager.DeleteAddressSpaceAsync();

            static Variant ToVariant(object value)
            {
                return value is long integer ? new Variant(integer) : new Variant((double)value);
            }
        }

        [Test]
        public void SeverityOfAnImportedAlarmIsChecked()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateLimitAlarm(manager);
            builder.Alarm.AddSeverityHigh(manager.SystemContext).AddSeverityLow(manager.SystemContext);
            builder.Alarm.SeverityHigh!.Value = 1001;

            AssertFails(() => builder.EvaluateLimits(), StatusCodes.BadConfigurationError);

            builder.Alarm.SeverityHigh.Value = 1000;
            Assert.That(() => builder.EvaluateLimits(), Throws.Nothing);
        }

        [Test]
        public async Task FullQueueDoesNotReleaseTheSamplesOfAFailedValueAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            manager.Write(manager.Input, new Variant(50.0));
            manager.Write(manager.Reference, new Variant(50.0));
            CreateLimitAlarm(manager).EvaluateDeviation(manager.Reference);
            await manager.StartAsync();
            manager.Input.OnStateChangedAsync = (_, _, _, _) => throw new InvalidOperationException("rejected");
            Assert.That(
                () => manager.Write(manager.Input, new Variant(150.0)), Throws.InvalidOperationException);
            manager.Input.OnStateChangedAsync = null;
            for (int i = 0; i < 150; i++)
            {
                manager.Write(manager.Reference, new Variant(50.0 - (i % 2)));
            }

            manager.Write(manager.Input, new Variant(50.0));

            Assert.That(manager.Events, Is.Empty, "the clients never got the high input");
            manager.Write(manager.Input, new Variant(150.0));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EventHasTheTimeOfTheVariableThatCausedItAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateDeviation(manager.Reference);
            await manager.StartAsync();
            clock.Advance(TimeSpan.FromMinutes(1));
            var ahead = (DateTimeUtc)clock.GetUtcNow().UtcDateTime.AddMinutes(5);
            manager.Reference.WrappedValue = new Variant(1.0);
            manager.Reference.Timestamp = ahead;
            manager.Reference.ClearChangeMasks(manager.SystemContext, false);

            clock.Advance(TimeSpan.FromMinutes(1));
            manager.Write(manager.Input, new Variant(76.0));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].Time, Is.EqualTo(manager.Input.Timestamp));
            Assert.That(manager.Events[0].Time, Is.LessThan(ahead));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task ManySamplesDoNotOvertakeAPublishedValueAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateRateOfChange(TimeSpan.FromSeconds(1));
            await manager.StartAsync();
            (TaskCompletionSource<bool> release, Task write) = BeginWrite(manager, 80.0);

            for (int i = 0; i < 250; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
            }
            Assert.That(manager.Events, Is.Empty, "the clients do not have the value yet");
            release.SetResult(true);
            await write;

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task ManyPublicationsKeepAnEarlierActivationAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            await manager.StartAsync();
            (TaskCompletionSource<bool> release, Task write) = BeginWrite(manager, 60.0);

            manager.Write(manager.Input, new Variant(75.0));
            for (int i = 0; i < 250; i++)
            {
                manager.Write(manager.Input, new Variant(i % 50.0));
            }
            Assert.That(manager.Events, Is.Empty, "the first value is not notified yet");
            release.SetResult(true);
            await write;

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task DelayStartsWithTheValueNotWithTheEndOfItsNotificationAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateLimits(o => o.OnDelay = TimeSpan.FromSeconds(5));
            await manager.StartAsync();
            (TaskCompletionSource<bool> release, Task write) = BeginWrite(manager, 75.0);
            clock.Advance(TimeSpan.FromSeconds(4));
            release.SetResult(true);
            await write;
            Assert.That(manager.Events, Is.Empty, "the delay is not over");

            clock.Advance(TimeSpan.FromSeconds(1));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task DelayThatEndsDuringTheNotificationIsNotRepeatedAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateLimits(o => o.OnDelay = TimeSpan.FromSeconds(5));
            await manager.StartAsync();
            (TaskCompletionSource<bool> release, Task write) = BeginWrite(manager, 75.0);
            clock.Advance(TimeSpan.FromSeconds(6));
            release.SetResult(true);
            await write;
            clock.Advance(TimeSpan.FromMilliseconds(1));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EvaluationEndsWithTheRemovalOfTheAlarmAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .WithShelving(TimeSpan.FromHours(1))
                .EvaluateLimits().Alarm;
            manager.Write(manager.Input, new Variant(50.0));
            await manager.Builder.RegisterAuthoredNodesAsync(
                async (node, ct) => await manager.AddressSpace.AddNodeAsync(node, ct));
            await manager.StartAsync();
            Assert.That(manager.TryReserveEvaluation(alarm, manager.Input), Is.False);
            alarm.SetShelvingState(manager.SystemContext, true, false, 60_000);

            // The removal takes the children off the alarm.
            PropertyState<bool> active = alarm.ActiveState!.Id!;
            PropertyState<NodeId> shelving = alarm.ShelvingState!.CurrentState!.Id!;

            Assert.That(await manager.AddressSpace.RemoveNodeAsync(alarm.NodeId), Is.True);
            manager.Write(manager.Input, new Variant(75.0));
            manager.Clock.Advance(TimeSpan.FromHours(1));

            Assert.That(manager.Events, Is.Empty);
            Assert.That(active.Value, Is.False);
            Assert.That(
                shelving.Value,
                Is.EqualTo(ObjectIds.ShelvedStateMachineType_TimedShelved),
                "the shelving timer is stopped");
            Assert.That(manager.TryReserveEvaluation(alarm, manager.Input), Is.True, "the alarm can be evaluated again");
            await manager.DeleteAddressSpaceAsync();
        }

        [TestCase(9007199254740992.0)]
        [TestCase(9007199254740994.0)]
        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        [TestCase(-3.5)]
        public async Task OffNormalComparesIntegersWithFloatingPointValuesExactlyAsync(double normal)
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            OffNormalAlarmState alarm = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new OffNormalAlarmState(parent))
                .MonitorVariable(manager.Input)
                .EvaluateOffNormal(manager.Reference)
                .Alarm;
            manager.Write(manager.Input, new Variant(9007199254740993L));
            manager.Write(manager.Reference, new Variant(normal));
            await manager.StartAsync();
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);

            manager.Write(manager.Input, new Variant(-4L));
            manager.Write(manager.Reference, new Variant(-4.0));
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            manager.Write(manager.Input, new Variant(-4.5));
            manager.Write(manager.Reference, new Variant(-4L));
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public void DiscrepancyPublishesTheToleranceItUses()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<DiscrepancyAlarmState> builder = manager.Builder.Node(manager.Root.NodeId)
                .CreateAlarm(new QualifiedName("Alarm", 1), parent => new DiscrepancyAlarmState(parent))
                .MonitorVariable(manager.Input);
            builder.Alarm.AddTolerance(manager.SystemContext);
            builder.Alarm.Tolerance!.Value = 0.5;

            builder.EvaluateDiscrepancy(manager.Reference, TimeSpan.Zero);

            Assert.That(builder.Alarm.Tolerance.Value, Is.Zero);
        }

        [Test]
        public void RejectedDeadbandLeavesTheAlarmAsItIs()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateLimitAlarm(manager);

            AssertFails(
                () => builder.EvaluateLimits(o =>
                {
                    o.Deadband = 30;
                    o.OnDelay = TimeSpan.FromSeconds(1);
                }),
                StatusCodes.BadConfigurationError);

            Assert.That(builder.Alarm.HighDeadband, Is.Null);
            Assert.That(builder.Alarm.HighHighDeadband, Is.Null);
            Assert.That(builder.Alarm.OnDelay, Is.Null);
            Assert.That(() => builder.EvaluateLimits(), Throws.Nothing);
        }

        [Test]
        public async Task SlowEventSinkGetsALimitedNumberOfTransitionsAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager).EvaluateLimits().Alarm;
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Root.OnReportEventAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);

            // Ends with a value in alarm.
            for (int i = 0; i <= 2000; i++)
            {
                manager.Write(manager.Input, new Variant(i % 2 == 0 ? 75.0 : 50.0));
            }
            for (int i = 0; i < 2000; i++)
            {
                manager.Write(manager.Input, new Variant(95.0 + i));
            }
            Assert.That(manager.Events, Has.Count.EqualTo(1), "the sink still handles the first event");
            Assert.That(
                alarm.LimitState!.CurrentState!.Value.Text,
                Is.EqualTo("HighHigh"),
                "the state does not wait for the sink");
            release.SetResult(true);

            await manager.DeleteAddressSpaceAsync();
            Assert.That(manager.Events, Has.Count.InRange(90, 102));
            Assert.That(manager.Events[^1].EventId, Is.EqualTo(alarm.EventId!.Value), "the last state is reported");
        }

        [Test]
        public async Task FailedPublicationWaitsForTheSameVariableAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            manager.Write(manager.Input, new Variant(50.0));
            manager.Write(manager.Reference, new Variant(50.0));
            CreateLimitAlarm(manager).EvaluateDeviation(manager.Reference, o => o.OnDelay = TimeSpan.FromSeconds(1));
            await manager.StartAsync();
            manager.Write(manager.Input, new Variant(125.0));
            manager.Input.OnStateChangedAsync = (_, _, _, _) => throw new InvalidOperationException("rejected");
            Assert.That(
                () => manager.Write(manager.Input, new Variant(150.0)), Throws.InvalidOperationException);
            manager.Input.OnStateChangedAsync = null;

            // More than wait at a time, and the end of the delay.
            for (int i = 0; i < 150; i++)
            {
                manager.Write(manager.Reference, new Variant(50.0 - (i % 2)));
            }
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Is.Empty, "the clients do not have the input");

            manager.Write(manager.Input, new Variant(150.0));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].Active, Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task ConditionIsUpdatedInTheOrderOfTheNotificationsAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var updates = new List<double>();
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .UpdateOnChange((condition, sample) =>
                {
                    double value = sample.WrappedValue.GetDouble();
                    updates.Add(value);
                    condition.Message!.Value = new LocalizedText(value.ToString(CultureInfo.InvariantCulture));
                    return true;
                })
                .Alarm;
            await manager.StartAsync();
            updates.Clear();
            manager.Events.Clear();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            alarm.Message!.OnStateChangedAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);

            for (int i = 1; i <= 2000; i++)
            {
                manager.Write(manager.Input, new Variant((double)i));
            }
            Assert.That(updates, Has.Count.EqualTo(1), "the sink still handles the first change");
            release.SetResult(true);

            Assert.That(
                () => alarm.HasQueuedEvents || updates[^1] != 2000, Is.False.After(10_000, 10));
            Assert.That(updates, Is.Ordered);
            Assert.That(updates, Has.Count.InRange(90, 102));
            await manager.DeleteAddressSpaceAsync();
            Assert.That(manager.Events[^1].Message, Is.EqualTo("2000"));
        }

        [Test]
        public async Task AlarmOfTheAddressSpaceKeepsItsDelaysAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateLimitAlarm(manager);
            ExclusiveLimitAlarmState alarm = builder.Alarm;
            alarm.AddOnDelay(manager.SystemContext).AddOffDelay(manager.SystemContext);
            alarm.OnDelay!.Value = double.NaN;
            AssertFails(() => builder.EvaluateLimits(), StatusCodes.BadConfigurationError);
            alarm.OnDelay.Value = 5000;
            alarm.OffDelay!.Value = 5000;
            builder.EvaluateLimits(o => o.OffDelay = TimeSpan.FromSeconds(1));
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            Assert.That(alarm.OnDelay.Value, Is.EqualTo(5000));
            Assert.That(alarm.OffDelay.Value, Is.EqualTo(1000), "the option replaces the delay");

            manager.Write(manager.Input, new Variant(75.0));
            clock.Advance(TimeSpan.FromSeconds(4));
            Assert.That(manager.Events, Is.Empty);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Has.Count.EqualTo(1));

            manager.Write(manager.Input, new Variant(50.0));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task ChangeOfTheSetpointIsReportedWithItsOwnTimeAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            manager.Write(manager.Input, new Variant(50.0));
            manager.Write(manager.Reference, new Variant(50.0));
            CreateLimitAlarm(manager).EvaluateDeviation(manager.Reference);
            await manager.StartAsync();

            clock.Advance(TimeSpan.FromMinutes(1));
            manager.Write(manager.Reference, new Variant(-50.0));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].Time, Is.EqualTo((DateTimeUtc)clock.GetUtcNow().UtcDateTime));
            await manager.DeleteAddressSpaceAsync();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task AlarmOfTheAddressSpaceIsEvaluatedInItsPlaceAsync(bool hasCondition)
        {
            NodeId referenceTypeId = hasCondition ? ReferenceTypeIds.HasCondition : ReferenceTypeIds.HasComponent;
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var source = new BaseDataVariableState(manager.Root)
            {
                NodeId = new NodeId("Source", 1),
                BrowseName = new QualifiedName("Source", 1),
                DataType = DataTypeIds.Double,
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                WrappedValue = new Variant(0.0)
            };
            manager.Builder.Add(source, manager.Root.NodeId);
            var alarm = new OffNormalAlarmState(source);
            var alarmId = new NodeId("Source.Alarm", 1);
            alarm.Create(
                manager.SystemContext, alarmId, new QualifiedName("Alarm", 1), new LocalizedText("Alarm"), true);
            alarm.ReferenceTypeId = referenceTypeId;

            IAlarmBuilder<OffNormalAlarmState> builder = manager.Builder.Add(alarm, source.NodeId).AsAlarm()
                .MonitorVariable(source)
                .EvaluateOffNormal(new Variant(0.0));
            await manager.Builder.RegisterAuthoredNodesAsync(
                async (node, ct) => await manager.AddressSpace.AddNodeAsync(node, ct));
            await manager.StartAsync();
            manager.Write(source, new Variant(1.0));

            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(manager.Events[0].Active, Is.True);
            Assert.That(builder.Alarm, Is.SameAs(alarm));
            Assert.That(builder.Done().Node, Is.SameAs(alarm));
            Assert.That(alarm.NodeId, Is.EqualTo(alarmId));
            Assert.That(alarm.ReferenceTypeId, Is.EqualTo(referenceTypeId));
            Assert.That(alarm.SourceNode!.Value, Is.EqualTo(source.NodeId));
            Assert.That(alarm.SourceName!.Value, Is.EqualTo("Source"));
            Assert.That(alarm.EventType!.Value, Is.EqualTo(ObjectTypeIds.OffNormalAlarmType));
            Assert.That(
                source.ReferenceExists(ReferenceTypeIds.HasCondition, false, alarmId),
                Is.EqualTo(!hasCondition),
                "the place of the alarm already is the reference");
            Assert.That(
                source.ReferenceExists(ReferenceTypeIds.HasEventSource, false, source.NodeId),
                Is.False,
                "a variable is not its own event source");
            Assert.That(manager.Root.EventNotifier & EventNotifiers.SubscribeToEvents, Is.Not.Zero);

            await manager.DeleteAddressSpaceAsync();
            Assert.That(alarm.EnabledState!.Id!.Value, Is.False);
            Assert.That(manager.Root.EventNotifier & EventNotifiers.SubscribeToEvents, Is.Zero);
        }

        [Test]
        public void AsAlarmNeedsAParent()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            var alarm = new OffNormalAlarmState(null);
            alarm.Create(
                manager.SystemContext,
                new NodeId("Alarm", 1),
                new QualifiedName("Alarm", 1),
                new LocalizedText("Alarm"),
                true);

            AssertFails(() => manager.Builder.AddRoot(alarm).AsAlarm(), StatusCodes.BadInvalidState);
            Assert.That(() => ((INodeBuilder<OffNormalAlarmState>)null!).AsAlarm(), Throws.ArgumentNullException);
        }

        [Test]
        public async Task OnDelayNeedsAContinuousAlarmStateAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .EvaluateLimits(o => o.OnDelay = TimeSpan.FromSeconds(5)).Alarm;
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(75.0));
            clock.Advance(TimeSpan.FromSeconds(4));
            manager.Write(manager.Input, new Variant(50.0));
            manager.Write(manager.Input, new Variant(75.0));
            clock.Advance(TimeSpan.FromSeconds(4));
            manager.Write(manager.Input, new Variant(95.0));
            Assert.That(manager.Events, Is.Empty);

            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(manager.Events, Has.Count.EqualTo(1));
            Assert.That(alarm.LimitState!.CurrentState!.Value.Text, Is.EqualTo("HighHigh"));
            Assert.That(manager.Events[0].Time, Is.EqualTo((DateTimeUtc)clock.GetUtcNow().UtcDateTime));
            Assert.That(alarm.OnDelay!.Value, Is.EqualTo(5000));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task OffDelayKeepsTheAlarmActiveAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .EvaluateLimits(o => o.OffDelay = TimeSpan.FromSeconds(5)).Alarm;
            manager.Write(manager.Input, new Variant(75.0));
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(50.0));
            clock.Advance(TimeSpan.FromSeconds(4));
            manager.Write(manager.Input, new Variant(75.0));
            clock.Advance(TimeSpan.FromSeconds(4));
            Assert.That(manager.Events, Has.Count.EqualTo(1), "the alarm does not report again");

            manager.Write(manager.Input, new Variant(50.0));
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
            Assert.That(alarm.OffDelay!.Value, Is.EqualTo(5000));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task BranchPolicyKeepsUnacknowledgedStatesAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager)
                .EvaluateLimits(o => o.BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates).Alarm;
            manager.Write(manager.Input, new Variant(75.0));
            await manager.StartAsync();

            manager.Write(manager.Input, new Variant(95.0));

            Assert.That(alarm.GetBranchCount(), Is.EqualTo(1));
            Assert.That(manager.Events[^1].BranchId.IsNull, Is.False);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EventSinkMayWriteTheInputAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            ExclusiveLimitAlarmState alarm = CreateLimitAlarm(manager).EvaluateLimits().Alarm;
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            manager.BeforeReport = () =>
            {
                manager.BeforeReport = null;
                manager.Write(manager.Input, new Variant(50.0));
            };

            manager.Write(manager.Input, new Variant(75.0));

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task FailedEventDoesNotReachTheWriterAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            CreateLimitAlarm(manager).EvaluateLimits();
            manager.Write(manager.Input, new Variant(50.0));
            await manager.StartAsync();
            manager.BeforeReport = () => throw new InvalidOperationException("rejected");

            Assert.That(() => manager.Write(manager.Input, new Variant(75.0)), Throws.Nothing);
            manager.BeforeReport = null;
            manager.Write(manager.Input, new Variant(50.0));

            Assert.That(manager.Events.Select(e => e.Active), Is.EqualTo(s_activeThenNormal));
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public async Task EvaluationEndsWithTheNodeManagerAsync()
        {
            var clock = new FakeTimeProvider();
            using var manager = new AlarmTestManager(clock);
            CreateLimitAlarm(manager).EvaluateLimits(o => o.OnDelay = TimeSpan.FromSeconds(1));
            manager.Write(manager.Input, new Variant(75.0));
            await manager.StartAsync();

            await manager.DeleteAddressSpaceAsync();
            manager.Events.Clear();
            manager.Write(manager.Input, new Variant(95.0));
            clock.Advance(TimeSpan.FromSeconds(10));

            Assert.That(manager.Events, Is.Empty);
        }

        [Test]
        public void EvaluationNeedsAMonitoredVariable()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Alarm", 1))
                .WithLimits(high: 70);

            AssertFails(() => builder.EvaluateLimits(), StatusCodes.BadInvalidState);
        }

        [Test]
        public void AlarmIsEvaluatedOnce()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateLimitAlarm(manager).EvaluateLimits();

            AssertFails(() => builder.EvaluateLimits(), StatusCodes.BadInvalidState);
            AssertFails(
                () => manager.Builder.Node<ExclusiveLimitAlarmState>(builder.Alarm.NodeId).AsAlarm()
                    .MonitorVariable(manager.Input)
                    .EvaluateLimits(),
                StatusCodes.BadInvalidState);
        }

        [Test]
        public async Task AlarmIsEvaluatedOnceByAllBuildersOfTheNodeManagerAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            NodeId alarmId = CreateLimitAlarm(manager).EvaluateLimits().Alarm.NodeId;
            await manager.Builder.RegisterAuthoredNodesAsync(
                async (node, ct) => await manager.AddressSpace.AddNodeAsync(node, ct));
            await manager.StartAsync();

            IAlarmBuilder<ExclusiveLimitAlarmState> other = manager.CreateFluentBuilder(1)
                .Node<ExclusiveLimitAlarmState>(alarmId).AsAlarm()
                .MonitorVariable(manager.Input);

            AssertFails(() => other.EvaluateLimits(), StatusCodes.BadInvalidState);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        public void EvaluatedAlarmKeepsItsVariable()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateLimitAlarm(manager)
                .MonitorVariable(manager.Reference)
                .MonitorVariable(manager.Input)
                .EvaluateLimits();

            AssertFails(() => builder.MonitorVariable(manager.Reference), StatusCodes.BadInvalidState);
            var copy = new BaseDataVariableState(null)
            {
                NodeId = manager.Input.NodeId,
                BrowseName = manager.Input.BrowseName
            };
            AssertFails(() => builder.MonitorVariable(copy), StatusCodes.BadInvalidState);
            Assert.That(() => builder.MonitorVariable(manager.Input), Throws.Nothing);
            Assert.That(builder.Alarm.SourceNode!.Value, Is.EqualTo(manager.Input.NodeId));
            Assert.That(builder.Alarm.InputNode!.Value, Is.EqualTo(manager.Input.NodeId));
        }

        [Test]
        public void InvalidOptionsAreRejected()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateLimitAlarm(manager);

            Assert.Multiple(() =>
            {
                AssertFails(() => builder.EvaluateLimits(o => o.Severity = 0), StatusCodes.BadConfigurationError);
                AssertFails(
                    () => builder.EvaluateLimits(o => o.NormalSeverity = (EventSeverity)1001),
                    StatusCodes.BadConfigurationError);
                AssertFails(
                    () => builder.WithSeverities(high: EventSeverity.High, low: 0),
                    StatusCodes.BadConfigurationError);
                Assert.That(builder.Alarm.SeverityHigh, Is.Null, "nothing is added");
                AssertFails(
                    () => builder.EvaluateLimits(o => o.OnDelay = TimeSpan.FromSeconds(-1)),
                    StatusCodes.BadConfigurationError);
                AssertFails(
                    () => builder.EvaluateLimits(o => o.Deadband = double.NaN),
                    StatusCodes.BadConfigurationError);
                AssertFails(
                    () => builder.EvaluateLimits(o =>
                    {
                        o.RequireAcknowledgement = false;
                        o.BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates;
                    }),
                    StatusCodes.BadConfigurationError);
                Assert.That(() => builder.EvaluateState(null!), Throws.ArgumentNullException);
                Assert.That(() => builder.EvaluateDeviation(null!), Throws.ArgumentNullException);
                Assert.That(() => builder.EvaluateOffNormal((BaseVariableState)null!), Throws.ArgumentNullException);
                AssertFails(
                    () => manager.Builder.Node(manager.Root.NodeId)
                        .CreateOffNormalAlarm(new QualifiedName("OffNormal", 1))
                        .MonitorVariable(manager.Input)
                        .EvaluateOffNormal(new Variant(true), o => o.Deadband = 1),
                    StatusCodes.BadConfigurationError);
                IAlarmBuilder<DiscrepancyAlarmState> discrepancy = manager.Builder.Node(manager.Root.NodeId)
                    .CreateAlarm(new QualifiedName("Discrepancy", 1), parent => new DiscrepancyAlarmState(parent))
                    .MonitorVariable(manager.Input);
                Assert.That(
                    () => discrepancy.EvaluateDiscrepancy(null!, TimeSpan.Zero), Throws.ArgumentNullException);
                Assert.That(
                    () => discrepancy.EvaluateDiscrepancy(manager.Reference, TimeSpan.FromSeconds(-1)),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(
                    () => discrepancy.EvaluateDiscrepancy(manager.Reference, TimeSpan.Zero, double.NaN),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
                foreach (TimeSpan interval in new[]
                {
                    TimeSpan.Zero, TimeSpan.FromTicks(1), TimeSpan.FromDays(50), TimeSpan.MaxValue
                })
                {
                    Assert.That(
                        () => builder.EvaluateRateOfChange(interval),
                        Throws.TypeOf<ArgumentOutOfRangeException>());
                }
            });
        }

        /// <summary>
        /// Clients read ten times the stored value.
        /// </summary>
        private sealed class ScalingMiddleware : AttributeMiddleware
        {
            public override void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
            {
                if (value.WrappedValue.TryGetValue(out double stored))
                {
                    value = new DataValue(new Variant(stored * 10), value.StatusCode, value.SourceTimestamp);
                }
            }
        }

        private static readonly bool[] s_activeThenNormal = [true, false];

        /// <summary>
        /// Publishes a value whose notification lasts until the returned source is completed. Later values are
        /// notified at once.
        /// </summary>
        private static (TaskCompletionSource<bool> Release, Task Write) BeginWrite(
            AlarmTestManager manager, double value)
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Input.OnStateChangedAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);
            manager.Input.WrappedValue = new Variant(value);
            Task write = manager.Input.ClearChangeMasksAsync(manager.SystemContext, false).AsTask();
            manager.Input.OnStateChangedAsync = null;
            return (release, write);
        }

        private static void AssertFails(Action action, StatusCode expected)
        {
            Assert.That(
                action,
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(expected));
        }

        private static IAlarmBuilder<ExclusiveLimitAlarmState> CreateLimitAlarm(AlarmTestManager manager)
        {
            return manager.Builder.Node(manager.Root.NodeId)
                .CreateExclusiveLimitAlarm(new QualifiedName("Alarm", 1))
                .WithLimits(highHigh: 90, high: 70)
                .MonitorVariable(manager.Input);
        }
    }
}
