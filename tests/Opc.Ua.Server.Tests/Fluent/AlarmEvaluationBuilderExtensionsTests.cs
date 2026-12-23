// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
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
        }

        [Test]
        public void InvalidOptionsAreRejected()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            IAlarmBuilder<ExclusiveLimitAlarmState> builder = CreateLimitAlarm(manager);

            Assert.Multiple(() =>
            {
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
                Assert.That(
                    () => builder.EvaluateRateOfChange(TimeSpan.Zero),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
            });
        }

        private static readonly bool[] s_activeThenNormal = [true, false];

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
