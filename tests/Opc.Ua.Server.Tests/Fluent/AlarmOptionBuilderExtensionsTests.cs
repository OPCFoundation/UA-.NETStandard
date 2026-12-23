// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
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
        public async Task ShelvingMethodsWorkAsync()
        {
            using var manager = new AlarmTestManager(new FakeTimeProvider());
            AlarmConditionState alarm = CreateAlarm(manager).WithShelving(TimeSpan.FromHours(1)).Alarm;

            Assert.That(await CallAsync(manager, alarm, alarm.ShelvingState!.OneShotShelve), Is.EqualTo(Good));
            Assert.That(alarm.SuppressedOrShelved!.Value, Is.True);
            Assert.That(await CallAsync(manager, alarm, alarm.ShelvingState.Unshelve), Is.EqualTo(Good));
            Assert.That(alarm.SuppressedOrShelved.Value, Is.False);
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
