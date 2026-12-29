// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Di.Server.Hosting;
using Opc.Ua.Machinery.ProcessValues;
using Opc.Ua.Machinery.Server;
using Opc.Ua.Machinery.Server.Builders;
using Opc.Ua.Server;
using PadimBrowseNames = Opc.Ua.PADIM.BrowseNames;

namespace Opc.Ua.Machinery.Tests
{
    /// <summary>
    /// Keeps the fluent chain in the test readable when one step is optional.
    /// </summary>
    internal static class ProcessValueBuilderTestExtensions
    {
        public static IProcessValueBuilder WithDeviationAlarmWhen(
            this IProcessValueBuilder builder,
            bool enabled)
        {
            return enabled ? builder.WithDeviationAlarm() : builder;
        }
    }

    /// <summary>
    /// Exercises the OPC 40001-2 runtime behaviour: the alarms have to follow
    /// the value, and the zero-point adjustment has to report an event a
    /// client can filter for.
    /// </summary>
    [TestFixture]
    [Category("Machinery")]
    public sealed class MachineryProcessValueTests
    {
        [SetUp]
        public async Task SetUpAsync()
        {
            m_fixture = new MachineryServerFixture(
                MachineryParts.BuildingBlocks | MachineryParts.ProcessValues);
            await m_fixture.StartAsync();
            m_context = m_fixture.CreateBuildContext();
            m_adjusted = false;
            m_adjust = null;
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            if (m_fixture != null)
            {
                await m_fixture.DisposeAsync();
            }
        }

        [Test]
        public async Task ExistingProcessValueAndItsQualifiedSignalArePreservedAsync()
        {
            IMachineryBuildContext context = m_context!;
            IMachineBuilder<BaseObjectState> machine = context.AddMachine(new QualifiedName("ExistingMeasurement"));
            ProcessValueState measurement = context.Context.CreateInstanceOfProcessValueType(
                machine.State,
                new QualifiedName("Measurement", context.InstanceNamespaceIndex));
            ushort padimIndex = (ushort)context.Context.NamespaceUris.GetIndex(Opc.Ua.PADIM.Namespaces.PADIM);
            ProcessValueVariableState signal = context.Context.CreateInstanceOfProcessValueVariableType(
                measurement,
                new QualifiedName(PadimBrowseNames.AnalogSignal, padimIndex));
            measurement.CreateOrReplaceAnalogSignal(context.Context, signal);
            machine.State.AddChild(measurement);
            NodeId originalId = measurement.NodeId;
            NodeId signalId = signal.NodeId;
            IProcessValueHandle? handle = null;

            await machine.WithProcessValue(measurement, value => value
                .WithLimits(high: 50)
                .WithStatus()
                .Bind(out handle)).BuildAsync();
            await handle!.SetValueAsync(34.5);

            Assert.That(handle.State, Is.SameAs(measurement));
            Assert.That(handle.Signal, Is.SameAs(signal));
            Assert.That(measurement.NodeId, Is.EqualTo(originalId));
            Assert.That(signal.NodeId, Is.EqualTo(signalId));
            Assert.That(signal.BrowseName, Is.EqualTo(new QualifiedName(PadimBrowseNames.AnalogSignal, padimIndex)));
            Assert.That(signal.WrappedValue.TryGetValue(out double reading), Is.True);
            Assert.That(reading, Is.EqualTo(34.5));
            Assert.That(signal.HighLimit!.WrappedValue.TryGetValue(out double high), Is.True);
            Assert.That(high, Is.EqualTo(50));
        }

        [Test]
        public async Task PublishingDataValuePreservesNumericTypeQualityAndAcquisitionTimeAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            DateTimeUtc acquired = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            var reading = new DataValue(Variant.From(57f), StatusCodes.UncertainLastUsableValue, acquired);

            await handle.SetValueAsync(reading);

            Assert.That(handle.Signal.WrappedValue.TryGetValue(out float value), Is.True);
            Assert.That(value, Is.EqualTo(57f));
            Assert.That(handle.Value, Is.EqualTo(57.0));
            Assert.That(handle.Signal.StatusCode, Is.EqualTo((StatusCode)StatusCodes.UncertainLastUsableValue));
            Assert.That(handle.Signal.Timestamp, Is.EqualTo(acquired));
            Assert.That(
                handle.Signal.PercentageValue!.StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.UncertainLastUsableValue));
            Assert.That(handle.Signal.PercentageValue.Timestamp, Is.EqualTo(acquired));
            Assert.That(handle.Signal.PercentageValue.WrappedValue.TryGetValue(out double percentage), Is.True);
            Assert.That(percentage, Is.EqualTo(55.0).Within(0.001));
        }

        [Test]
        public async Task CanceledDataValuePublicationDoesNotChangeThePreviousReadingAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            Variant before = handle.Signal.WrappedValue;
            DateTimeUtc timestamp = handle.Signal.Timestamp;
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await handle.SetValueAsync(
                    new DataValue(Variant.From(87.0), StatusCodes.Good, DateTimeUtc.Now),
                    cancellation.Token));

            Assert.That(handle.Signal.WrappedValue, Is.EqualTo(before));
            Assert.That(handle.Signal.Timestamp, Is.EqualTo(timestamp));
        }

        [Test]
        public async Task CancellationAfterThePublicationDoesNotSkipTheAlarmAsync()
        {
            IProcessValueHandle handle = await BuildAsync(withDeviationAlarm: false);
            List<IFilterTarget> events = CaptureEvents(handle.State);
            using var cancellation = new CancellationTokenSource();
            handle.Signal.StateChanged += (_, _, _) => cancellation.Cancel();

            try
            {
                await handle.SetValueAsync(85.0, cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                // Only the wait for the delivery is canceled.
            }

            Assert.That(
                ((ExclusiveLimitAlarmState)handle.State.LimitAlarm!).ActiveState!.Id!.Value,
                Is.True);
            Assert.That(events, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task FirstEvaluationIsReportedToTheClientsOfTheServerAsync()
        {
            IProcessValueHandle? handle = null;
            bool? hasNotifier = null;
            await m_context!
                .AddMachine(new QualifiedName("Press-Notifier"))
                .WithProcessValue(
                    new QualifiedName("OilTemperature"),
                    processValue =>
                    {
                        processValue
                            .WithSimulation(simulationValue: 100, simulationState: true)
                            .WithLimits(lowLow: 5, low: 15, high: 65, highHigh: 80)
                            .WithLimitAlarm()
                            .WithValue(45)
                            .Bind(out handle);
                        handle.State.LimitAlarm!.OnReportEventAsync = (_, _, _, _) =>
                        {
                            hasNotifier = handle.State.OnReportEventAsync != null;
                            return default;
                        };
                    })
                .BuildAsync();

            Assert.That(hasNotifier, Is.True, "the process value is a root notifier before the alarm is evaluated");
        }

        [Test]
        public async Task AlarmUsesTheClockOfTheProcessValueAsync()
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2040, 1, 2, 3, 4, 5, TimeSpan.Zero));
            var services = new Mock<IDiPostSetupContext>();
            services.Setup(s => s.GetService<TimeProvider>()).Returns(clock);
            var context = new MachineryBuildContext(
                m_fixture!.Manager, m_fixture.Options, CancellationToken.None, services.Object);
            IProcessValueHandle? handle = null;
            await context
                .AddMachine(new QualifiedName("Press-Clock"))
                .WithProcessValue(
                    new QualifiedName("OilTemperature"),
                    processValue => processValue.WithLimits(high: 65).WithLimitAlarm().WithValue(45).Bind(out handle))
                .BuildAsync();

            await handle!.SetValueAsync(70.0);

            ExclusiveLimitAlarmState alarm = handle.State.LimitAlarm!;
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(alarm.Time!.Value, Is.EqualTo((DateTimeUtc)clock.GetUtcNow().UtcDateTime));
            Assert.That(alarm.ReceiveTime!.Value, Is.EqualTo(alarm.Time.Value));

            // The event has the time of the reading, not the time the server got it.
            DateTime acquired = clock.GetUtcNow().UtcDateTime.AddSeconds(1);
            clock.Advance(TimeSpan.FromMinutes(1));
            await handle.SetValueAsync(new DataValue(new Variant(50.0), StatusCodes.Good, acquired));
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            Assert.That(alarm.Time.Value, Is.EqualTo((DateTimeUtc)acquired));
            Assert.That(alarm.ReceiveTime.Value, Is.EqualTo((DateTimeUtc)clock.GetUtcNow().UtcDateTime));
        }

        [TestCase("text")]
        [TestCase("boolean")]
        [TestCase("array")]
        [TestCase("good-null")]
        [TestCase("uninitialized")]
        public async Task InvalidSamplesPreserveTheLastPublishedValueAsync(string inputKind)
        {
            IProcessValueHandle handle = await BuildAsync();
            Variant before = handle.Signal.WrappedValue;
            DateTimeUtc timestamp = handle.Signal.Timestamp;
            ArrayOf<double> arrayReading = [12.0];
            DataValue reading = inputKind switch
            {
                "text" => new DataValue(Variant.From("12.0")),
                "boolean" => new DataValue(Variant.From(true)),
                "array" => new DataValue(Variant.From(arrayReading)),
                "good-null" => new DataValue(Variant.Null),
                "uninitialized" => DataValue.Null,
                _ => throw new ArgumentOutOfRangeException(nameof(inputKind))
            };

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await handle.SetValueAsync(reading)))!;

            StatusCode expectedStatus = inputKind == "uninitialized"
                ? StatusCodes.BadInvalidArgument
                : StatusCodes.BadTypeMismatch;
            Assert.That(exception.StatusCode, Is.EqualTo(expectedStatus));
            Assert.That(handle.Signal.WrappedValue, Is.EqualTo(before));
            Assert.That(handle.Signal.Timestamp, Is.EqualTo(timestamp));
        }

        [Test]
        public async Task UnavailableReadingDoesNotBecomeZeroOrClearTheLastAlarmAsync()
        {
            IProcessValueHandle handle = await BuildAsync(withDeviationAlarm: false);
            await handle.SetValueAsync(85.0);
            DateTimeUtc acquired = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);

            await handle.SetValueAsync(new DataValue(Variant.Null, StatusCodes.BadNoCommunication, acquired));

            Assert.That(handle.Signal.WrappedValue.IsNull, Is.True);
            Assert.That(handle.Signal.StatusCode, Is.EqualTo(StatusCodes.BadNoCommunication));
            Assert.That(handle.Signal.Timestamp, Is.EqualTo(acquired));
            Assert.That(handle.Signal.PercentageValue!.WrappedValue.IsNull, Is.True);
            Assert.That(
                handle.Signal.PercentageValue.StatusCode,
                Is.EqualTo(StatusCodes.BadNoCommunication));
            Assert.That(
                ((ExclusiveLimitAlarmState)handle.State.LimitAlarm!).ActiveState!.Id!.Value,
                Is.True);
        }

        [Test]
        public void AdoptionDoesNotReplaceAnIncompatibleDeclaredSignal()
        {
            IMachineryBuildContext context = m_context!;
            IMachineBuilder<BaseObjectState> machine = context.AddMachine(new QualifiedName("UnpromotedSignal"));
            ProcessValueState measurement = context.Context.CreateInstanceOfProcessValueType(
                machine.State,
                new QualifiedName("Measurement", context.InstanceNamespaceIndex));
            machine.State.AddChild(measurement);
            Opc.Ua.PADIM.AnalogSignalVariableState original = measurement.AnalogSignal!;

            ServiceResultException exception = Assert.Throws<ServiceResultException>(() =>
                machine.WithProcessValue(
                    measurement,
                    _ => Assert.Fail("An incompatible signal must be rejected before configuration.")))!;

            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(measurement.AnalogSignal, Is.SameAs(original));
        }

        [Test]
        public async Task TheLimitAlarmMirrorsTheSignalLimitsAndFollowsTheValueAsync()
        {
            // No deviation alarm here: both alarms report on the same
            // notifier, so counting events is only unambiguous with one.
            IProcessValueHandle handle = await BuildAsync(withDeviationAlarm: false);
            var alarm = (ExclusiveLimitAlarmState)handle.State.LimitAlarm!;

            Assert.That(alarm.HighHighLimit!.Value, Is.EqualTo(80.0));
            Assert.That(alarm.HighLimit!.Value, Is.EqualTo(65.0));
            Assert.That(alarm.LowLimit!.Value, Is.EqualTo(15.0));
            Assert.That(alarm.LowLowLimit!.Value, Is.EqualTo(5.0));
            Assert.That(
                alarm.EnabledState!.Id!.Value,
                Is.True,
                "A condition that is never enabled can never report.");
            Assert.That(alarm.InputNode!.Value, Is.EqualTo(handle.Signal.NodeId));
            Assert.That(alarm.SourceNode!.Value, Is.EqualTo(handle.State.NodeId));
            Assert.That(alarm.ActiveState!.Id!.Value, Is.False);

            List<IFilterTarget> events = CaptureEvents(handle.State);

            await handle.SetValueAsync(70.0);
            Assert.That(alarm.ActiveState.Id.Value, Is.True);
            Assert.That(
                alarm.LimitState!.CurrentState!.Value.Text,
                Is.EqualTo("High"));
            Assert.That(alarm.Retain!.Value, Is.True);
            Assert.That(events, Has.Count.EqualTo(1));

            await handle.SetValueAsync(85.0);
            Assert.That(
                alarm.LimitState.CurrentState.Value.Text,
                Is.EqualTo("HighHigh"));
            Assert.That(events, Has.Count.EqualTo(2));

            // The same reading twice is not a transition, so no second event.
            await handle.SetValueAsync(86.0);
            Assert.That(events, Has.Count.EqualTo(2));

            await handle.SetValueAsync(45.0);
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
            Assert.That(alarm.Retain.Value, Is.False);
            Assert.That(events, Has.Count.EqualTo(3));
        }

        [Test]
        public async Task TheDeviationAlarmMeasuresAgainstTheSetpointAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            var alarm = (ExclusiveDeviationAlarmState)handle.State.DeviationAlarm!;

            Assert.That(
                alarm.SetpointNode!.Value,
                Is.EqualTo(handle.State.ProcessValueSetpoint!.NodeId),
                "OPC 40001-2 points the deviation alarm at the setpoint.");
            Assert.That(alarm.HighLimit!.Value, Is.EqualTo(10.0));

            // The deviation limits are written on the setpoint itself, which
            // is what the "Deviation Base" conformance unit asks for.
            Assert.That(
                handle.State.ProcessValueSetpoint.HighDeviation,
                Is.Not.Null);

            // 45 + 12 exceeds the high deviation of 10 but stays below the
            // absolute high limit of 65, so only the deviation alarm fires.
            await handle.SetValueAsync(57.0);
            Assert.That(alarm.ActiveState!.Id!.Value, Is.True);
            Assert.That(
                ((ExclusiveLimitAlarmState)handle.State.LimitAlarm!).ActiveState!.Id!.Value,
                Is.False);

            // Moving the setpoint up removes the deviation without the value
            // changing at all.
            await handle.SetSetpointAsync(55.0);
            Assert.That(alarm.ActiveState.Id.Value, Is.False);
        }

        [Test]
        public async Task OverlappingWritesEvaluateTheirOwnValuesAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            var limit = (ExclusiveLimitAlarmState)handle.State.LimitAlarm!;
            var deviation = (ExclusiveDeviationAlarmState)handle.State.DeviationAlarm!;
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int delivered = 0;
            handle.State.OnReportEventAsync = async (_, _, _, _) =>
            {
                await release.Task.ConfigureAwait(false);
                Interlocked.Increment(ref delivered);
            };

            // 70 exceeds both limits, 45 none: each write causes one event of each alarm.
            Task high = handle.SetValueAsync(70.0).AsTask();
            Assert.That(limit.ActiveState!.Id!.Value, Is.True);
            Assert.That(deviation.ActiveState!.Id!.Value, Is.True, "evaluated with the value of this write");
            Task normal = handle.SetValueAsync(45.0).AsTask();
            Assert.That(normal.IsCompleted, Is.False, "the events of this write are not delivered");

            release.SetResult(true);
            await normal;
            Assert.That(delivered, Is.EqualTo(4));
            await high;
            Assert.That(limit.ActiveState.Id.Value, Is.False);
            Assert.That(deviation.ActiveState.Id.Value, Is.False);
        }

        [Test]
        [CancelAfter(30000)]
        public async Task EventSinkMayWriteTheProcessValueAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            var limit = (ExclusiveLimitAlarmState)handle.State.LimitAlarm!;
            int delivered = 0;
            handle.State.OnReportEventAsync = async (_, _, _, ct) =>
            {
                if (delivered++ == 0)
                {
                    await Task.Yield();
                    await handle.SetValueAsync(45.0, ct).ConfigureAwait(false);
                }
            };

            Task write = Task.Run(async () => await handle.SetValueAsync(70.0));

            Assert.That(await Task.WhenAny(write, Task.Delay(10_000)), Is.SameAs(write), "deadlock");
            await write;
            Assert.That(limit.ActiveState!.Id!.Value, Is.False);
            // The write waits for its own events, not for those of the write in the sink.
            Assert.That(
                () => Volatile.Read(ref delivered),
                Is.EqualTo(4).After(10_000, 10),
                "each write causes one event of each alarm");
        }

        [Test]
        [CancelAfter(30000)]
        public async Task EventFollowsTheValueOfTheMonitoredItemAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            List<IFilterTarget> events = CaptureEvents(handle.State);
            var permission = new TaskCompletionSource<ServiceResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager
                .Setup(m => m.ValidateRolePermissionsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<NodeId>(),
                    It.IsAny<PermissionType>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(permission.Task));
            var item = new Mock<ISampledDataChangeMonitoredItem>();
            item.Setup(m => m.Id).Returns(1);
            item.Setup(m => m.AttributeId).Returns(Attributes.Value);
            await using var monitoredNode = new MonitoredNode2(
                nodeManager.Object, new Mock<IServerInternal>().Object, handle.Signal);
            monitoredNode.Add(item.Object);

            Task write = handle.SetValueAsync(70.0).AsTask();
            await Task.Delay(100);
            Assert.That(events, Is.Empty, "the monitored item does not have the reading yet");
            Assert.That(write.IsCompleted, Is.False);

            permission.SetResult(ServiceResult.Good);
            await write;
            Assert.That(events, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task ValueWhosePublicationFailedIsNotEvaluatedAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            var limit = (ExclusiveLimitAlarmState)handle.State.LimitAlarm!;
            List<IFilterTarget> events = CaptureEvents(handle.State);
            bool fails = true;
            handle.Signal.StateChanged += (_, _, _) =>
            {
                if (fails)
                {
                    throw new InvalidOperationException("sink");
                }
            };

            Assert.That(async () => await handle.SetValueAsync(70.0), Throws.InvalidOperationException);
            await handle.SetSetpointAsync(0.0);
            Assert.That(events, Is.Empty, "the clients do not have the reading");

            fails = false;
            await handle.SetValueAsync(45.0);

            Assert.That(events, Has.Count.EqualTo(1), "the deviation from the new setpoint");
            Assert.That(limit.ActiveState!.Id!.Value, Is.False, "nobody got the high reading");
        }

        [Test]
        public async Task SetpointWhosePublicationFailedIsNotEvaluatedAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            List<IFilterTarget> events = CaptureEvents(handle.State);
            bool fails = true;
            handle.State.ProcessValueSetpoint!.StateChanged += (_, _, _) =>
            {
                if (fails)
                {
                    throw new InvalidOperationException("sink");
                }
            };

            Assert.That(async () => await handle.SetSetpointAsync(0.0), Throws.InvalidOperationException);
            await handle.SetValueAsync(70.0);
            Assert.That(events, Has.Count.EqualTo(1), "only the limit does not depend on the setpoint");

            fails = false;
            await handle.SetSetpointAsync(0.0);
            Assert.That(events, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task SetpointGetsTheTimeOfItsWriteAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            BaseVariableState setpoint = handle.State.ProcessValueSetpoint!;
            var deviation = (ExclusiveDeviationAlarmState)handle.State.DeviationAlarm!;
            DateTimeUtc before = setpoint.Timestamp;
            Assert.That(before, Is.GreaterThan(DateTimeUtc.MinValue));
            await Task.Delay(20);

            await handle.SetSetpointAsync(0.0);

            Assert.That(setpoint.Timestamp, Is.GreaterThan(before));
            Assert.That(deviation.ActiveState!.Id!.Value, Is.True);
            Assert.That(deviation.Time!.Value, Is.EqualTo(setpoint.Timestamp));
        }

        [Test]
        [CancelAfter(30000)]
        public async Task HandlerOfAReadingMayWriteTheSetpointAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            List<IFilterTarget> events = CaptureEvents(handle.State);
            double? seen = null;
            handle.Signal.OnStateChangedAsync = async (_, _, changes, ct) =>
            {
                if ((changes & NodeStateChangeMasks.Value) != 0)
                {
                    await Task.Yield();
                    await handle.SetSetpointAsync(70.0, ct).ConfigureAwait(false);
                    seen = handle.Setpoint;
                }
            };

            Task write = Task.Run(async () => await handle.SetValueAsync(70.0));

            Assert.That(await Task.WhenAny(write, Task.Delay(10_000)), Is.SameAs(write), "deadlock");
            await write;
            Assert.That(seen, Is.EqualTo(70.0));
            Assert.That(((ExclusiveLimitAlarmState)handle.State.LimitAlarm!).ActiveState!.Id!.Value, Is.True);
            Assert.That(
                ((ExclusiveDeviationAlarmState)handle.State.DeviationAlarm!).ActiveState!.Id!.Value,
                Is.False,
                "evaluated with the reading before the new setpoint and with both after it");
            Assert.That(events, Has.Count.EqualTo(3), "the deviation alarm became active and normal again");
        }

        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(30000)]
        public async Task HandlerMayWriteTheSignalItGetsAsync(bool fails)
        {
            IProcessValueHandle handle = await BuildAsync();
            var limit = (ExclusiveLimitAlarmState)handle.State.LimitAlarm!;
            List<IFilterTarget> events = CaptureEvents(handle.State);
            var readings = new List<Variant>();
            handle.Signal.StateChanged += (_, _, changes) =>
            {
                if ((changes & NodeStateChangeMasks.Value) != 0 && handle.Value == 70.0)
                {
                    Assert.That(handle.SetValueAsync(45.0).AsTask().IsCompleted, Is.True);
                    if (fails)
                    {
                        throw new InvalidOperationException("handler");
                    }
                }
            };
            handle.Signal.OnStateChangedAsync = async (_, _, changes, _) =>
            {
                if ((changes & NodeStateChangeMasks.Value) != 0)
                {
                    await Task.Yield();
                    readings.Add(handle.Signal.WrappedValue);
                }
            };

            if (fails)
            {
                Assert.That(async () => await handle.SetValueAsync(70.0), Throws.InvalidOperationException);
                Assert.That(events, Is.Empty, "the clients got only the normal reading of the handler");
            }
            else
            {
                await handle.SetValueAsync(70.0);
                Assert.That(readings, Is.EqualTo(new[] { new Variant(70.0), new Variant(45.0) }));
                Assert.That(events, Has.Count.EqualTo(4), "each reading causes one event of each alarm");
                Assert.That(limit.ActiveState!.Id!.Value, Is.False);
            }

            Assert.That(handle.Value, Is.EqualTo(45.0));
            Assert.That(handle.Signal.WrappedValue, Is.EqualTo(new Variant(45.0)));
        }

        [Test]
        public async Task ReadingThatIsNotANumberKeepsTheAlarmsAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            await handle.SetValueAsync(70.0);
            List<IFilterTarget> events = CaptureEvents(handle.State);

            await handle.SetValueAsync(double.NaN);

            Assert.That(((ExclusiveLimitAlarmState)handle.State.LimitAlarm!).ActiveState!.Id!.Value, Is.True);
            Assert.That(((ExclusiveDeviationAlarmState)handle.State.DeviationAlarm!).ActiveState!.Id!.Value, Is.True);
            Assert.That(events, Is.Empty);
        }

        [Test]
        public async Task EventsFollowTheReadingWhenAHandlerWritesTheSetpointAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            var order = new List<string>();
            handle.State.OnReportEvent = (_, _, _) => order.Add("event");
            handle.Signal.StateChanged += (_, _, changes) =>
            {
                if ((changes & NodeStateChangeMasks.Value) != 0)
                {
                    Assert.That(handle.SetSetpointAsync(40.0).AsTask().IsCompleted, Is.True);
                }
            };
            handle.Signal.OnStateChangedAsync = (_, _, changes, _) =>
            {
                if ((changes & NodeStateChangeMasks.Value) != 0)
                {
                    order.Add("value");
                }
                return default;
            };

            await handle.SetValueAsync(70.0);

            Assert.That(order, Is.Not.Empty);
            Assert.That(order[0], Is.EqualTo("value"));
            Assert.That(order.Count(entry => entry == "value"), Is.EqualTo(1));
            Assert.That(order, Has.Count.GreaterThanOrEqualTo(3), "the limit and the deviation alarm");
            Assert.That(handle.Setpoint, Is.EqualTo(40.0));
        }

        [Test]
        [CancelAfter(30000)]
        public async Task OverlappingWritesPublishEachReadingAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var published = new List<Variant>();
            handle.Signal.OnStateChangedAsync = async (_, _, changes, _) =>
            {
                if ((changes & NodeStateChangeMasks.Value) != 0)
                {
                    published.Add(handle.Signal.WrappedValue);
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                }
            };

            // The slow handler does not block the caller.
            Task first = handle.SetValueAsync(50.0).AsTask();
            Assert.That(entered.Task.IsCompleted, Is.True);
            Task second = handle.SetValueAsync(51.0).AsTask();
            Assert.That(second.IsCompleted, Is.False);
            release.SetResult(true);
            await first;
            await second;

            Assert.That(published, Is.EqualTo(new[] { new Variant(50.0), new Variant(51.0) }));
        }

        [Test]
        public async Task ThePercentageValueTracksTheInstrumentRangeAsync()
        {
            IProcessValueHandle handle = await BuildAsync();

            // Range is -20 … 120, so 50 sits at exactly half.
            await handle.SetValueAsync(50.0);
            Assert.That(handle.Signal.PercentageValue, Is.Not.Null);
            Assert.That(
                handle.Signal.PercentageValue!.WrappedValue.TryGetValue(out double percentage),
                Is.True);
            Assert.That(percentage, Is.EqualTo(50.0).Within(0.001));
        }

        [Test]
        public async Task ZeroPointAdjustmentReportsAConcreteEventTypeAsync()
        {
            IProcessValueHandle handle = await BuildAsync();
            MethodState method = handle.State.ZeroPointAdjustment!;
            List<IFilterTarget> events = CaptureEvents(handle.State);

            var outputs = new List<Variant>();
            var argumentErrors = new List<ServiceResult>();
            ServiceResult status = await method.CallAsync(
                m_fixture!.Manager.SystemContext,
                handle.State.NodeId,
                [],
                argumentErrors,
                outputs);

            Assert.That(ServiceResult.IsGood(status), Is.True);
            Assert.That(m_adjusted, Is.True, "The handler has to run.");
            Assert.That(
                events,
                Has.Count.EqualTo(1),
                "OPC 40001-2 requires the event on every call.");

            var reported = (ZeroPointAdjustmentEventState)events[0];
            NodeId eventTypeId = reported.EventType!.Value;
            Assert.That(
                eventTypeId,
                Is.EqualTo(reported.TypeDefinitionId),
                "The EventType field is what a client filters on.");

            // OPC UA forbids an instance of an abstract type, so the reported
            // type must be a concrete subtype minted by the server.
            NodeState? eventType = m_fixture.Manager.FindPredefinedNode(eventTypeId);
            Assert.That(eventType, Is.InstanceOf<BaseObjectTypeState>());
            var concrete = (BaseObjectTypeState)eventType!;
            Assert.That(concrete.IsAbstract, Is.False);
            Assert.That(
                concrete.SuperTypeId,
                Is.EqualTo(NodeId.Create(
                    Opc.Ua.Machinery.ProcessValues.ObjectTypes.ZeroPointAdjustmentEventType,
                    Opc.Ua.Machinery.ProcessValues.Namespaces.MachineryProcessValues,
                    m_fixture.Manager.Context.NamespaceUris)));
            Assert.That(
                concrete.NodeId.NamespaceIndex,
                Is.EqualTo(m_fixture.Manager.MachineryInstanceNamespaceIndex),
                "The subtype belongs to the server, not to the companion model.");
            Assert.That(
                reported.ZeroPointAdjustmentResult!.Value.Code,
                Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ZeroPointAdjustmentReportsTheEventWhenTheHandlerFailsAsync()
        {
            m_adjust = () => throw new InvalidOperationException("The sensor is offline.");
            IProcessValueHandle handle = await BuildAsync().ConfigureAwait(false);
            MethodState method = handle.State.ZeroPointAdjustment!;
            List<IFilterTarget> events = CaptureEvents(handle.State);

            ServiceResult status = await method.CallAsync(
                m_fixture!.Manager.SystemContext,
                handle.State.NodeId,
                [],
                new List<ServiceResult>(),
                new List<Variant>()).ConfigureAwait(false);

            Assert.That(ServiceResult.IsBad(status), Is.True);
            Assert.That(
                events,
                Has.Count.EqualTo(1),
                "OPC 40001-2 requires the event on every call, a failed one too.");
            var reported = (ZeroPointAdjustmentEventState)events[0];
            Assert.That(
                reported.ZeroPointAdjustmentResult!.Value.Code,
                Is.EqualTo(StatusCodes.BadUnexpectedError));
        }

        [Test]
        public async Task SimulationReplacesTheReportedReadingAsync()
        {
            IProcessValueHandle? handle = null;
            await m_context!
                .AddMachine(new QualifiedName("Press-Simulated"))
                .WithProcessValue(
                    new QualifiedName("OilTemperature"),
                    processValue => processValue
                        .WithEngineeringUnits(
                            DegreeCelsius(),
                            new Opc.Ua.Range { Low = -20, High = 120 })
                        .WithPercentageValue()
                        .WithSimulation(simulationValue: 100)
                        .WithValue(45)
                        .Bind(out handle))
                .BuildAsync();

            Assert.That(handle, Is.Not.Null);
            ProcessValueVariableState signal = handle!.Signal;

            // OPC 30081 declares all three on AnalogSignalVariableType.
            Assert.That(signal.ActualValue, Is.Not.Null);
            Assert.That(signal.SimulationValue, Is.Not.Null);
            Assert.That(signal.SimulationState, Is.Not.Null);
            Assert.That(
                signal.SimulationState!.Value,
                Is.False,
                "A server does not come up simulating unless asked to.");
            Assert.That(signal.WrappedValue.TryGetValue(out double reported), Is.True);
            Assert.That(reported, Is.EqualTo(45.0));

            // While simulation is active the signal reports the simulated
            // reading and ActualValue keeps carrying the measured one; that
            // difference is the whole point of the unit.
            await handle.SetSimulationAsync(true);
            Assert.That(signal.WrappedValue.TryGetValue(out reported), Is.True);
            Assert.That(reported, Is.EqualTo(100.0));
            Assert.That(
                signal.ActualValue!.WrappedValue.TryGetValue(out double actual),
                Is.True);
            Assert.That(actual, Is.EqualTo(45.0));

            // Everything derived follows the reported value, because that is
            // what the plant is acting on. Range -20 … 120 spans 140, so 100
            // sits at 85.71 %.
            Assert.That(
                signal.PercentageValue!.WrappedValue.TryGetValue(out double percentage),
                Is.True);
            Assert.That(percentage, Is.EqualTo(85.714285).Within(0.001));

            // A new measurement while simulating moves ActualValue only.
            await handle.SetValueAsync(60.0);
            Assert.That(signal.WrappedValue.TryGetValue(out reported), Is.True);
            Assert.That(reported, Is.EqualTo(100.0));
            Assert.That(signal.ActualValue.WrappedValue.TryGetValue(out actual), Is.True);
            Assert.That(actual, Is.EqualTo(60.0));

            // Switching simulation off hands the signal back to the plant.
            await handle.SetSimulationAsync(false);
            Assert.That(signal.WrappedValue.TryGetValue(out reported), Is.True);
            Assert.That(reported, Is.EqualTo(60.0));
        }

        [Test]
        public async Task SimulationIsRefusedWhenTheMembersAreAbsentAsync()
        {
            IProcessValueHandle handle = await BuildAsync();

            Assert.That(
                async () => await handle.SetSimulationAsync(true),
                Throws.TypeOf<ServiceResultException>()
                    .With.Message.Contains("no simulation members"));
        }

        [Test]
        public async Task TheSignalTagOverrideReplacesTheDefaultAsync()
        {
            IProcessValueHandle? handle = null;
            await m_context!
                .AddMachine(new QualifiedName("Press-Tagged"))
                .WithProcessValue(
                    new QualifiedName("OilTemperature"),
                    processValue => processValue
                        .WithEngineeringUnits(
                            DegreeCelsius(),
                            new Opc.Ua.Range { Low = -20, High = 120 })
                        .WithSignalTag("PRESS-1/TT-4711")
                        .WithValue(45)
                        .Bind(out handle))
                .BuildAsync();

            // The builder defaults SignalTag to the process value's browse
            // name; OPC 30081 wants it unique across the plant, so an explicit
            // tag has to win over that default.
            Assert.That(handle, Is.Not.Null);
            Assert.That(handle!.State.SignalTag, Is.Not.Null);
            Assert.That(
                handle.State.SignalTag!.Value,
                Is.EqualTo("PRESS-1/TT-4711"));
        }

        [Test]
        public void AnEmptySignalTagIsRefused()
        {
            Assert.That(
                async () => await m_context!
                    .AddMachine(new QualifiedName("Press-Untagged"))
                    .WithProcessValue(
                        new QualifiedName("OilTemperature"),
                        processValue => processValue.WithSignalTag(string.Empty))
                    .BuildAsync(),
                Throws.ArgumentException,
                "OPC 30081 requires a non-empty SignalTag.");
        }

        [Test]
        public async Task TheSignalKeepsThePadimBrowseNameAndTheNarrowerTypeAsync()
        {
            IProcessValueHandle handle = await BuildAsync();

            // OPC 30081 re-declares EngineeringUnits on AnalogSignalVariableType
            // but leaves the browse name in namespace 0, where OPC 10000-8 put
            // it and where every Data Access client browses for it.
            Assert.That(handle.Signal.EngineeringUnits, Is.Not.Null);
            Assert.That(
                handle.Signal.EngineeringUnits!.BrowseName,
                Is.EqualTo(new QualifiedName(Opc.Ua.BrowseNames.EngineeringUnits)));
            Assert.That(handle.Signal.EURange, Is.Not.Null);
            Assert.That(
                handle.Signal.EURange!.BrowseName,
                Is.EqualTo(new QualifiedName(Opc.Ua.BrowseNames.EURange)));

            // A child whose ReferenceTypeId stayed null is in the node tree
            // but produces no reference in a filtered Browse, so no client
            // ever sees it. Both members the generator drops are pinned here.
            Assert.That(
                handle.Signal.EngineeringUnits.ReferenceTypeId,
                Is.EqualTo(Opc.Ua.ReferenceTypeIds.HasProperty));
            Assert.That(handle.State.SignalTag, Is.Not.Null);
            Assert.That(
                handle.State.SignalTag!.ReferenceTypeId,
                Is.EqualTo(Opc.Ua.ReferenceTypeIds.HasProperty));
            Assert.That(
                handle.State.SignalTag.Value,
                Is.EqualTo("OilTemperature"),
                "SignalTag is mandatory on PADIM's AnalogSignalType.");

            ushort padimNamespaceIndex = (ushort)m_fixture!.Manager.Context.NamespaceUris
                .GetIndex(Opc.Ua.PADIM.Namespaces.PADIM);
            Assert.That(
                handle.Signal.BrowseName,
                Is.EqualTo(new QualifiedName(
                    PadimBrowseNames.AnalogSignal,
                    padimNamespaceIndex)));
            Assert.That(
                handle.Signal.TypeDefinitionId,
                Is.EqualTo(NodeId.Create(
                    Opc.Ua.Machinery.ProcessValues.VariableTypes.ProcessValueVariableType,
                    Opc.Ua.Machinery.ProcessValues.Namespaces.MachineryProcessValues,
                    m_fixture.Manager.Context.NamespaceUris)));
        }

        [Test]
        public async Task TheAdvertisedProcessValueFacetsMatchWhatWasBuiltAsync()
        {
            await BuildAsync();

            string[] profiles = [.. m_fixture!.Manager.ServerProfiles];
            Assert.That(
                profiles,
                Contains.Item(
                    "http://opcfoundation.org/UA/Machinery/ProcessValues/Server/Base/"));
            Assert.That(
                profiles,
                Contains.Item(
                    "http://opcfoundation.org/UA/Machinery/ProcessValues/Server/LimitsAlarm/"));
            Assert.That(
                profiles,
                Contains.Item(
                    "http://opcfoundation.org/UA/Machinery/ProcessValues/Server/" +
                    "DeviationAlarm/"));
            Assert.That(
                profiles,
                Contains.Item(
                    "http://opcfoundation.org/UA/Machinery/ProcessValues/Server/" +
                    "ZeroPointAdjustmentEvents/"));

            QualifiedName[] units = [.. m_fixture.Manager.ConformanceUnits];
            Assert.That(
                units,
                Contains.Item(
                    new QualifiedName("Machinery Process Values Analog Object Instances")));
            Assert.That(
                units,
                Contains.Item(
                    new QualifiedName(
                        "Machinery Process Values ZeroPointAdjustment Events")));
            Assert.That(
                units,
                Contains.Item(
                    new QualifiedName("Machinery Process Values Percentage Value")));
        }

        private async ValueTask<IProcessValueHandle> BuildAsync(
            bool withDeviationAlarm = true)
        {
            IProcessValueHandle? handle = null;
            await m_context!
                .AddMachine(new QualifiedName("Press-1"))
                .WithProcessValue(
                    new QualifiedName("OilTemperature"),
                    processValue => processValue
                        .WithEngineeringUnits(
                            DegreeCelsius(),
                            new Opc.Ua.Range { Low = -20, High = 120 })
                        .WithLimits(lowLow: 5, low: 15, high: 65, highHigh: 80)
                        .WithSetpoint(45)
                        .WithDeviationLimits(
                            lowLow: -20,
                            low: -10,
                            high: 10,
                            highHigh: 20,
                            autoAdjustment: false,
                            sensitivity: 5)
                        .WithPercentageValue()
                        .WithStatus()
                        .WithLimitAlarm()
                        .WithDeviationAlarmWhen(withDeviationAlarm)
                        .WithZeroPointAdjustment((_, _) =>
                        {
                            m_adjusted = true;
                            return m_adjust?.Invoke() ?? new ValueTask<StatusCode>(StatusCodes.Good);
                        })
                        .WithValue(45)
                        .Bind(out handle))
                .BuildAsync();
            Assert.That(handle, Is.Not.Null);
            return handle!;
        }

        /// <summary>
        /// Intercepts the root-notifier sink the build installed so the test
        /// sees exactly the events a subscribed client would.
        /// </summary>
        private static List<IFilterTarget> CaptureEvents(NodeState notifier)
        {
            var events = new List<IFilterTarget>();
            NodeStateReportEventAsyncHandler? inner = notifier.OnReportEventAsync;
            notifier.OnReportEventAsync = (context, node, e, ct) =>
            {
                events.Add(e);
                return inner?.Invoke(context, node, e, ct) ?? default;
            };
            return events;
        }

        private static EUInformation DegreeCelsius()
        {
            return new EUInformation
            {
                NamespaceUri = "http://www.opcfoundation.org/UA/units/un/cefact",
                UnitId = 4408652,
                DisplayName = new LocalizedText("°C"),
                Description = new LocalizedText("degree Celsius")
            };
        }

        private MachineryServerFixture? m_fixture;
        private IMachineryBuildContext? m_context;
        private bool m_adjusted;
        private Func<ValueTask<StatusCode>>? m_adjust;
    }
}
