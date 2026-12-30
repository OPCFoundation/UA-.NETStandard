// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alarms;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Tests.Alarms;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests for the alarm simulation that drives the Quickstarts alarm node manager
    /// in CTT mode.
    /// </summary>
    [TestFixture]
    [Category("Alarms")]
    [Parallelizable]
    public class AlarmControllerTests
    {
        private static readonly string[] s_limitStates = ["HighHigh", "High", "Normal", "Low", "LowLow"];

        [Test]
        public void BooleanAndAnalogSourcesChangeStateOnTheSameStep()
        {
            // CTT A and C Enable Test_003 needs an active event from every alarm type
            // within a tenth of the Alarm Cycle Time. That only holds deterministically
            // when the boolean and analog sources cross their limits on the same step.
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var analog = new SteppableAlarmController(new BaseDataVariableState(null), isBoolean: false, telemetry);
            var boolean = new SteppableAlarmController(new BaseDataVariableState(null), isBoolean: true, telemetry);
            analog.Start(uint.MaxValue);
            boolean.Start(uint.MaxValue);

            var bands = new HashSet<string>();
            for (int step = 0; step < 80; step++)
            {
                (int analogValue, bool analogActive) = analog.Step();
                (int booleanValue, bool booleanActive) = boolean.Step();

                Assert.That(booleanValue, Is.EqualTo(analogValue), $"step {step}");
                bool limitActive = analogValue >= AlarmDefines.HIGH_ALARM ||
                    analogValue <= AlarmDefines.LOW_ALARM;
                Assert.That(booleanActive, Is.EqualTo(limitActive), $"step {step} value {booleanValue}");
                Assert.That(analogActive, Is.EqualTo(limitActive), $"step {step} value {analogValue}");

                bands.Add(analogValue switch
                {
                    >= AlarmDefines.HIGHHIGH_ALARM => "HighHigh",
                    >= AlarmDefines.HIGH_ALARM => "High",
                    <= AlarmDefines.LOWLOW_ALARM => "LowLow",
                    <= AlarmDefines.LOW_ALARM => "Low",
                    _ => "Normal"
                });
            }

            Assert.That(bands, Is.EquivalentTo(s_limitStates),
                "One simulation period must visit every limit state.");
        }

        [Test]
        [CancelAfter(30000)]
        public async Task SimulationDoesNotWaitForItselfWhenASinkContinuesOnAnotherThreadAsync()
        {
            var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            IServerInternal server = AlarmTestManager.CreateServer(new FakeTimeProvider());
            Mock.Get(server).SetupGet(s => s.NodeManager).Returns(Mock.Of<IMasterNodeManager>());
            using var manager = new AlarmNodeManager(
                server.AsNodeProviderContext(),
                configuration,
                new AlarmNodeManagerFactory().NamespacesUris.ToArray()!);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>());
            ushort ns = manager.NamespaceIndexes[0];
            BaseVariableState source = manager.FindPredefinedNode<BaseVariableState>(
                new NodeId("Alarms.AnalogSource", ns));
            // The monitored items are notified before the condition handler of the sample.
            source.OnStateChangedAsync = async (_, _, _, _) => await Task.Yield();
            MethodState start = manager.FindPredefinedNode<MethodState>(new NodeId("Alarms.Start", ns));

            var errors = new List<ServiceResult>();
            Task<ServiceResult> call = Task.Run(async () => await start.CallAsync(
                manager.SystemContext, start.Parent!.NodeId, [new Variant(10u)], errors, new List<Variant>()));

            Assert.That(await Task.WhenAny(call, Task.Delay(10_000)), Is.SameAs(call), "deadlock");
            Assert.That(ServiceResult.IsGood(await call), Is.True);
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        [CancelAfter(30000)]
        public async Task EventSinkOfTheConditionMayWriteTheSourceFromAnotherThreadAsync()
        {
            var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new AlarmNodeManager(
                AlarmTestManager.CreateServer(new FakeTimeProvider()).AsNodeProviderContext(),
                configuration,
                new AlarmNodeManagerFactory().NamespacesUris.ToArray()!);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>());
            BaseVariableState source = manager.FindPredefinedNode<BaseVariableState>(
                new NodeId("Alarms.AnalogSource", manager.NamespaceIndexes[0]));
            AcknowledgeableConditionState condition = GetCondition(manager, source);
            var severities = new List<ushort>();
            condition.OnReportEventAsync = async (_, _, _, _) =>
            {
                severities.Add(condition.Severity!.Value);
                if (severities.Count == 1)
                {
                    await Task.Run(
                        () => PublishAsync(manager, source, AlarmDefines.NORMAL_START_VALUE), CancellationToken.None);
                }
            };

            Task high = Task.Run(() => PublishAsync(manager, source, AlarmDefines.HIGH_ALARM));

            Assert.That(await Task.WhenAny(high, Task.Delay(10_000)), Is.SameAs(high), "deadlock");
            await high;
            Assert.That(() => severities, Has.Count.EqualTo(2).After(5000, 10));
            await manager.DeleteAddressSpaceAsync();
        }

        private static AcknowledgeableConditionState GetCondition(AlarmNodeManager manager, BaseVariableState source)
        {
            var children = new List<BaseInstanceState>();
            source.GetChildren(manager.SystemContext, children);
            return children.OfType<AcknowledgeableConditionState>()
                .Single(c => c.GetType() == typeof(AcknowledgeableConditionState));
        }

        private static async Task PublishAsync(AlarmNodeManager manager, BaseVariableState source, int value)
        {
            source.WrappedValue = new Variant(value);
            await source.ClearChangeMasksAsync(manager.SystemContext, false).ConfigureAwait(false);
        }

        [Test]
        [CancelAfter(30000)]
        public async Task ConditionReportsEachValueInTheOrderOfThePublicationsAsync()
        {
            var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new AlarmNodeManager(
                AlarmTestManager.CreateServer(new FakeTimeProvider()).AsNodeProviderContext(),
                configuration,
                new AlarmNodeManagerFactory().NamespacesUris.ToArray()!);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>());
            BaseVariableState source = manager.FindPredefinedNode<BaseVariableState>(
                new NodeId("Alarms.AnalogSource", manager.NamespaceIndexes[0]));
            AcknowledgeableConditionState condition = GetCondition(manager, source);
            var severities = new List<ushort>();
            var filter = new FilterContext(
                manager.SystemContext.NamespaceUris, manager.SystemContext.TypeTable, manager.SystemContext.Telemetry);
            condition.OnReportEvent = (_, _, e) => severities.Add(e.GetAttributeValue(
                filter,
                NodeId.Null,
                [QualifiedName.From(BrowseNames.Severity)],
                Attributes.Value,
                default).GetUInt16());
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            source.OnStateChangedAsync = async (_, _, _, _) => await release.Task.ConfigureAwait(false);

            Task high = PublishAsync(manager, source, AlarmDefines.HIGH_ALARM);
            source.OnStateChangedAsync = null;
            await PublishAsync(manager, source, AlarmDefines.NORMAL_START_VALUE);

            Assert.That(severities, Has.Count.EqualTo(2), "a slow handler does not hide the high value");
            release.SetResult(true);
            await high;
            Assert.That(severities, Has.Count.EqualTo(2));
            Assert.That(severities[0], Is.GreaterThan(severities[1]));
            Assert.That(condition.GetBranchCount(), Is.EqualTo(1), "nobody acknowledged the high level");
            Assert.That(condition.Retain!.Value, Is.True, "the condition has a branch");
            await manager.DeleteAddressSpaceAsync();
        }

        [Test]
        [CancelAfter(30000)]
        public async Task WriteOfAClientWaitsForItsPublicationAsync()
        {
            var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new AlarmNodeManager(
                AlarmTestManager.CreateServer(new FakeTimeProvider()).AsNodeProviderContext(),
                configuration,
                new AlarmNodeManagerFactory().NamespacesUris.ToArray()!);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>());
            ushort ns = manager.NamespaceIndexes[0];
            BaseVariableState analog = manager.FindPredefinedNode<BaseVariableState>(
                new NodeId("Alarms.AnalogSource", ns));
            BaseVariableState boolean = manager.FindPredefinedNode<BaseVariableState>(
                new NodeId("Alarms.BooleanSource", ns));
            MethodState start = manager.FindPredefinedNode<MethodState>(new NodeId("Alarms.Start", ns));
            MethodState end = manager.FindPredefinedNode<MethodState>(new NodeId("Alarms.End", ns));
            Task<ServiceResult> CallAsync(MethodState method, params Variant[] arguments)
            {
                return method.CallAsync(
                    manager.SystemContext,
                    method.Parent!.NodeId,
                    arguments,
                    new List<ServiceResult>(),
                    new List<Variant>()).AsTask();
            }

            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task<ServiceResult>? nested = null;
            bool nestedCompleted = false;
            analog.StateChanged += (_, _, _) =>
            {
                if (nested == null)
                {
                    // A call of the handler runs after the action that waits for the handler.
                    nested = CallAsync(end);
                    nestedCompleted = nested.IsCompleted;
                    entered.Set();
                    release.Wait(10_000);
                }
            };
            bool fails = true;
            boolean.StateChanged += (_, _, _) =>
            {
                if (fails)
                {
                    fails = false;
                    throw new InvalidOperationException("sink");
                }
            };

            Task<ServiceResult> first = Task.Run(() => CallAsync(start, new Variant(10u)));
            Assert.That(entered.Wait(10_000), Is.True);
            Task<ServiceResult> second = CallAsync(end);

            Assert.That(nestedCompleted, Is.True, "deadlock");
            Assert.That(second.IsCompleted, Is.False, "the call of another client did not run yet");
            release.Set();
            Assert.That(ServiceResult.IsBad(await ResultOf(first)), Is.True, "the failure belongs to its caller");
            Assert.That(ServiceResult.IsGood(await ResultOf(second)), Is.True);
            await manager.DeleteAddressSpaceAsync();

            static async Task<ServiceResult> ResultOf(Task<ServiceResult> call)
            {
                try
                {
                    return await call;
                }
                catch (InvalidOperationException)
                {
                    return StatusCodes.BadUnexpectedError;
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        [CancelAfter(30000)]
        public async Task MaintenanceModeStaysInStepWithTheAlarmsWhenASinkFailsAsync(bool variableFails)
        {
            var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new AlarmNodeManager(
                AlarmTestManager.CreateServer(new FakeTimeProvider()).AsNodeProviderContext(),
                configuration,
                new AlarmNodeManagerFactory().NamespacesUris.ToArray()!);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>());
            ushort ns = manager.NamespaceIndexes[0];
            BaseVariableState mode = manager.FindPredefinedNode<BaseVariableState>(
                new NodeId("Alarms.MaintenanceMode", ns));
            BaseVariableState source = manager.FindPredefinedNode<BaseVariableState>(
                new NodeId("Alarms.AnalogSource", ns));
            var children = new List<BaseInstanceState>();
            source.GetChildren(manager.SystemContext, children);
            AlarmConditionState[] alarms = [.. children.OfType<AlarmConditionState>()];
            Assert.That(alarms, Is.Not.Empty);
            bool fails = true;
            (variableFails ? mode : alarms[0].SuppressedState!).OnStateChangedAsync = (_, _, _, _) =>
                fails ? throw new InvalidOperationException("sink") : default;

            Assert.That(ServiceResult.IsBad(await WriteAsync(true)), Is.True);
            Assert.That(mode.WrappedValue, Is.EqualTo(new Variant(true)));
            Assert.That(alarms.All(alarm => alarm.SuppressedState!.Id!.Value), Is.True);

            fails = false;
            Assert.That(ServiceResult.IsGood(await WriteAsync(false)), Is.True);
            Assert.That(mode.WrappedValue, Is.EqualTo(new Variant(false)));
            Assert.That(alarms.Any(alarm => alarm.SuppressedState!.Id!.Value), Is.False);
            await manager.DeleteAddressSpaceAsync();

            Task<ServiceResult> WriteAsync(bool enabled)
            {
                return mode.WriteAttributeAsync(
                    manager.SystemContext, Attributes.Value, default, new DataValue(new Variant(enabled))).AsTask();
            }
        }

        [Test]
        public void EndOfTheCyclesDoesNotReplaceAWrittenValue()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var context = new SystemContext(telemetry);
            var variable = new BaseDataVariableState(null);
            var rateVariable = new BaseDataVariableState(null);
            // Due at once: the interval is a millisecond.
            var controller = new AlarmController(variable, 1, false, telemetry);
            var rate = new RateOfChangeAlarmController(rateVariable, 1, false, telemetry);
            foreach (AlarmController started in new[] { controller, rate })
            {
                started.Start(10);
                started.Update(context);
                started.Stop();
            }

            variable.WrappedValue = new Variant(80);
            controller.ManualWrite(80);
            rate.AddManualSample(context, 1234, StatusCodes.Good);
            Thread.Sleep(50);
            controller.Update(context);
            rate.Update(context);

            Assert.That(variable.WrappedValue, Is.EqualTo(new Variant(80)));
            Assert.That(rateVariable.WrappedValue, Is.EqualTo(new Variant(1234.0)));
        }

        [Test]
        public void SamplesKeepTheirLevel()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var variable = new BaseDataVariableState(null);
            var boolean = new SteppableAlarmController(variable, isBoolean: true, telemetry);
            boolean.Start(uint.MaxValue);
            var samples = new List<(Variant Value, DateTimeUtc Time, int Level)>();
            for (int step = 0; step < 20; step++)
            {
                (int level, _) = boolean.Step();
                boolean.PublishSample(new SystemContext(telemetry));
                samples.Add((variable.Value, variable.Timestamp, level));
                Thread.Sleep(20);
            }

            foreach ((Variant value, DateTimeUtc time, int level) in samples)
            {
                Assert.That(boolean.GetLevel(value, time), Is.EqualTo(level));
                Assert.That(value.TryGetValue(out bool active), Is.True);
                Assert.That(
                    boolean.GetLevel(new Variant(!active), time),
                    Is.EqualTo(active ? AlarmDefines.NORMAL_START_VALUE : AlarmDefines.HIGH_ALARM),
                    "a client wrote the other value with the timestamp of the sample");
            }
            Assert.That(
                boolean.GetLevel(new Variant(true), DateTimeUtc.MinValue),
                Is.EqualTo(AlarmDefines.HIGH_ALARM),
                "a value written by a client");
        }

        [Test]
        public async Task RateSourceNeverPairsASampleWithTheTimestampOfAnotherAsync()
        {
            // A client computes the rate from two values and their source timestamps.
            const int requiredChanges = 10_000;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var context = new SystemContext(telemetry);
            var variable = new BaseDataVariableState(null) { Value = -1.0 };
            var controller = new RateOfChangeAlarmController(variable, 1000, false, telemetry);

            using var done = new CancellationTokenSource();
            int changes = 0;
            Task<int> reader = Task.Run(() =>
            {
                int torn = 0;
                ValueReadRequest last = variable.CreateValueReadRequest(default, default);
                while (!done.IsCancellationRequested)
                {
                    ValueReadRequest read = variable.CreateValueReadRequest(default, default);
                    if (read.CachedValue != last.CachedValue == (read.CachedTimestamp == last.CachedTimestamp))
                    {
                        torn++;
                    }
                    if (read.CachedValue != last.CachedValue)
                    {
                        Interlocked.Increment(ref changes);
                    }
                    last = read;
                }
                return torn;
            });
            try
            {
                // Write until the reader saw enough samples change, however late it starts.
                var elapsed = Stopwatch.StartNew();
                for (int i = 0;
                    Volatile.Read(ref changes) < requiredChanges && elapsed.Elapsed < TimeSpan.FromSeconds(30);
                    i++)
                {
                    controller.AddManualSample(context, i, StatusCodes.Good);
                }
            }
            finally
            {
                done.Cancel();
            }

            int tornReads = await reader.ConfigureAwait(false);
            Assert.That(changes, Is.GreaterThanOrEqualTo(requiredChanges), "Samples the reader saw change");
            Assert.That(tornReads, Is.Zero);
        }

        [Test]
        public void ControllersScheduleTheirStepsOnSharedIntervalBoundaries()
        {
            // Two controllers that stepped a few milliseconds apart must still be due in the
            // same simulation pass; relative scheduling let them drift a timer tick apart.
            var analogStep = new DateTime(2026, 9, 14, 9, 17, 4, 980, DateTimeKind.Local);
            DateTime booleanStep = analogStep.AddMilliseconds(15);

            DateTime analogNext = SteppableAlarmController.NextBoundary(analogStep, 1000);
            DateTime booleanNext = SteppableAlarmController.NextBoundary(booleanStep, 1000);

            Assert.That(analogNext, Is.EqualTo(new DateTime(2026, 9, 14, 9, 17, 5, DateTimeKind.Local)));
            Assert.That(booleanNext, Is.EqualTo(analogNext));
            Assert.That(analogNext.Kind, Is.EqualTo(DateTimeKind.Local));
            Assert.That(
                SteppableAlarmController.NextBoundary(analogNext.AddMilliseconds(2), 1000),
                Is.EqualTo(analogNext.AddSeconds(1)),
                "A step taken just after a boundary is due at the next one.");
        }

        private sealed class SteppableAlarmController : AlarmController
        {
            public SteppableAlarmController(
                BaseDataVariableState variable,
                bool isBoolean,
                ITelemetryContext telemetry)
                : base(variable, 1000, isBoolean, telemetry)
            {
            }

            public new (int Value, bool Active) Step()
            {
                base.Step();
                return (Level, IsActive);
            }

            public void PublishSample(ISystemContext context)
            {
                Publish(context);
            }

            public static DateTime NextBoundary(DateTime now, int interval)
            {
                return GetNextIntervalBoundary(now, interval);
            }
        }
    }
}
