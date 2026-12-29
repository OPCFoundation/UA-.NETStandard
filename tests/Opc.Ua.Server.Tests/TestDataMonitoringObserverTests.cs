// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;
using TestData;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The observer of the TestData sample: only monitored variables get new values.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    public class TestDataMonitoringObserverTests
    {
        /// <summary>
        /// An item that moves to the manager starts the simulation like a new one, and an item
        /// that leaves stops it.
        /// </summary>
        [Test]
        public async Task ItemTakenOverIsSimulatedUntilItLeavesAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var time = new FakeTimeProvider();
            var callback = new Mock<ITestDataSystemCallback>();
            var system = new TestDataSystem(
                callback.Object, new NamespaceTable(), new StringTable(), telemetry, time);
            var parent = new TestDataObjectState(null);
            parent.SimulationActive = new PropertyState<bool>.Implementation<VariantBuilder>(parent)
            {
                Value = true
            };
            var variable = new BaseDataVariableState(parent)
            {
                NodeId = new NodeId(1u, 1),
                NumericId = global::TestData.Variables.ScalarValueObjectType_BooleanValue
            };
            var handle = new NodeHandle(variable.NodeId, variable);
            var sampled = new Mock<ISampledDataChangeMonitoredItem>();
            sampled.SetupGet(item => item.Id).Returns(5);
            sampled.SetupGet(item => item.AttributeId).Returns(Attributes.Value);
            sampled.SetupGet(item => item.MonitoringMode).Returns(MonitoringMode.Reporting);
            sampled.SetupGet(item => item.SamplingInterval).Returns(100);
            var moved = new Mock<IMonitoredItem>();
            moved.SetupGet(item => item.DataChangeItem).Returns(sampled.Object);
            var observer = new TestDataMonitoringObserver(system);

            await observer.OnMonitoredItemAttachedAsync(
                null!, handle, moved.Object, CancellationToken.None).ConfigureAwait(false);
            time.Advance(TimeSpan.FromMilliseconds(100));
            Assert.That(callback.Invocations, Has.Count.EqualTo(1));

            await observer.OnMonitoredItemDetachedAsync(
                null!, handle, moved.Object, CancellationToken.None).ConfigureAwait(false);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(callback.Invocations, Has.Count.EqualTo(1));
        }

        /// <summary>
        /// Stopping waits for the sample that is being reported, and an item that arrives
        /// afterwards does not start the sampling again.
        /// </summary>
        [Test]
        public async Task StopWaitsForTheRunningSampleAndIsFinalAsync()
        {
            var time = new FakeTimeProvider();
            var callback = new Mock<ITestDataSystemCallback>();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            callback
                .Setup(c => c.OnDataChange(
                    It.IsAny<BaseVariableState>(),
                    It.IsAny<Variant>(),
                    It.IsAny<StatusCode>(),
                    It.IsAny<DateTime>()))
                .Callback(() =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                });
            var system = new TestDataSystem(
                callback.Object, new NamespaceTable(), new StringTable(), NUnitTelemetryContext.Create(), time);
            var variable = new BaseDataVariableState(null)
            {
                NodeId = new NodeId(1u, 1),
                NumericId = global::TestData.Variables.ScalarValueObjectType_BooleanValue
            };
            system.StartMonitoringValue(5, 100, variable);

            var sampling = Task.Run(() => time.Advance(TimeSpan.FromMilliseconds(100)));
            Assert.That(entered.Wait(TimeSpan.FromSeconds(30)), Is.True, "no sample was reported");
            Task stopped = system.StopAsync();
            Assert.That(stopped.IsCompleted, Is.False, "the stop did not wait");
            release.Set();
            await stopped.ConfigureAwait(false);
            await sampling.ConfigureAwait(false);

            // a shorter interval than before is what would create a new timer.
            system.StartMonitoringValue(6, 50, variable);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(callback.Invocations, Has.Count.EqualTo(1));
        }
    }
}
