// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// Compliance tests for the Alarms and Conditions test cases that need an alarm source which keeps
    /// the value the client writes: the Deviation and RateOfChange alarms (test case 002), the alarm
    /// instances in the address space (A &amp; C Instances) and the trigger sequences of A &amp; C Alarm.
    /// The fixture stops the alarm simulation.
    /// </summary>
    [TestFixture]
    [Category("AlarmsAndConditions")]
    [Category("Conformance")]
    [NonParallelizable]
    public class AlarmsAndConditionsHeldSourceTests : AlarmsAndConditionsTestFixture
    {
        private const int Normal = 50;
        private const string AnalogSource = "Alarms.AnalogSource";
        private const string BooleanSource = "Alarms.BooleanSource";
        private const string RateSource = "Alarms.RateSource";
        private const string SetpointSource = "Alarms.SetpointSource";
        private const string MaintenanceMode = "Alarms.MaintenanceMode";

        private static readonly TimeSpan s_eventTimeout = TimeSpan.FromSeconds(60);

        [OneTimeSetUp]
        public async Task StopSimulationAsync()
        {
            if (AlarmsFolderId.IsNull)
            {
                Assert.Ignore("Server does not expose the Alarms folder.");
            }
            await CallAlarmsFolderMethodAsync("Alarms.End").ConfigureAwait(false);

            // The pass of the simulation (every 100 ms) that follows End may set the sources once more.
            await Task.Delay(1000).ConfigureAwait(false);
        }

        [TearDown]
        public async Task ResetSourcesAsync()
        {
            await WriteSourceAsync(SetpointSource, new Variant(Normal)).ConfigureAwait(false);
            await WriteSourceAsync(AnalogSource, new Variant(Normal)).ConfigureAwait(false);
            await WriteSourceAsync(BooleanSource, new Variant(false)).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------
        // Deviation (002)
        // ---------------------------------------------------------------

        /// <summary>
        /// The state of a Deviation alarm follows the difference between the source and the value of the
        /// SetpointNode (Part 9 §5.8.22.1), whether the value or the setpoint moves.
        /// </summary>
        [TestCase("ExclusiveDeviationAlarmType", true)]
        [TestCase("NonExclusiveDeviationAlarmType", false)]
        [Property("Compliance", "A & C Exclusive Deviation | 002")]
        [Property("Compliance", "A & C Non-Exclusive Deviation | 002")]
        public async Task DeviationAlarmComparesTheValueWithTheSetpointAsync(string instancePrefix, bool exclusive)
        {
            NodeId alarm = RequireCttAlarm(instancePrefix);
            Limits limits = await ReadLimitsAsync(alarm).ConfigureAwait(false);
            DataValue setpointNode = await ReadChildValueAsync(alarm, BrowseNames.SetpointNode).ConfigureAwait(false);
            Assert.That(setpointNode.WrappedValue.TryGetValue(out NodeId setpointId), Is.True, "SetpointNode is set.");
            Assert.That(setpointId, Is.EqualTo(Node(SetpointSource)));

            (int Value, int Setpoint)[] steps =
            [
                (50, 50), (95, 50), (75, 50), (50, 50), (25, 50), (5, 50),
                // Only the setpoint moves. As a level, 5 would stay LowLow and 95 HighHigh.
                (5, 10), (5, 30), (5, 90), (95, 90), (95, 70), (95, 10), (95, 95)
            ];
            var visited = new HashSet<string>();
            foreach ((int value, int setpoint) in steps)
            {
                await WriteSourceAsync(SetpointSource, new Variant(setpoint)).ConfigureAwait(false);
                await WriteSourceAsync(AnalogSource, new Variant(value)).ConfigureAwait(false);

                string expected = limits.Classify(value - setpoint);
                visited.Add(expected);
                string actual = await ReadLimitStateAsync(alarm, exclusive).ConfigureAwait(false);
                Assert.That(actual, Is.EqualTo(expected), $"value {value}, setpoint {setpoint}");
                Assert.That(
                    await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false),
                    Is.EqualTo(expected != Limits.None),
                    $"ActiveState at value {value}, setpoint {setpoint}");
            }
            Assert.That(visited, Is.EquivalentTo(Limits.All));
        }

        // ---------------------------------------------------------------
        // RateOfChange (002)
        // ---------------------------------------------------------------

        /// <summary>
        /// The state of a RateOfChange alarm follows the change of the source per second (Part 9
        /// §5.8.23.1); the magnitude of the value does not matter.
        /// </summary>
        [TestCase("ExclusiveRateOfChangeAlarmType", true)]
        [TestCase("NonExclusiveRateOfChangeAlarmType", false)]
        [Property("Compliance", "A & C Exclusive RateofChange | 002")]
        [Property("Compliance", "A & C Non-Exclusive RateofChange | 002")]
        public async Task RateOfChangeAlarmComparesTheChangePerSecondAsync(string instancePrefix, bool exclusive)
        {
            NodeId alarm = RequireCttAlarm(instancePrefix);
            Limits limits = await ReadLimitsAsync(alarm).ConfigureAwait(false);
            Assert.That(await FindConditionSourceAsync(alarm).ConfigureAwait(false), Is.EqualTo(Node(RateSource)));

            double high = (limits.High + limits.HighHigh) / 2;
            double low = (limits.Low + limits.LowLow) / 2;
            (double Offset, double Rate)[] steps =
            [
                (0, 0), (0, limits.HighHigh * 3), (0, high), (0, 0), (0, low), (0, limits.LowLow * 3),
                // A large but constant value is no alarm, a small one that changes quickly is.
                (1_000_000, 0), (-1_000_000, 0), (0, limits.HighHigh * 3)
            ];
            var visited = new HashSet<string>();
            foreach ((double start, double rate) in steps)
            {
                // The step to the start value has its own rate; the second write ends it.
                await WriteSourceAsync(RateSource, new Variant(start)).ConfigureAwait(false);
                await WriteSourceAsync(RateSource, new Variant(start)).ConfigureAwait(false);
                DateTimeUtc first = await ReadSourceTimestampAsync(RateSource).ConfigureAwait(false);
                await Task.Delay(500).ConfigureAwait(false);
                double end = start + (rate * (DateTimeUtc.Now - first).TotalSeconds);
                await WriteSourceAsync(RateSource, new Variant(end)).ConfigureAwait(false);
                DateTimeUtc second = await ReadSourceTimestampAsync(RateSource).ConfigureAwait(false);

                // The rate a client computes from the two samples.
                double measured = (end - start) / (second - first).TotalSeconds;
                if (limits.IsNear(measured))
                {
                    Assert.Inconclusive($"The host stalled between two writes: {measured} units per second.");
                }
                string expected = limits.Classify(measured);
                visited.Add(expected);
                string actual = await ReadLimitStateAsync(alarm, exclusive).ConfigureAwait(false);
                Assert.That(actual, Is.EqualTo(expected), $"{measured} units per second from {start}");
                Assert.That(
                    await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false),
                    Is.EqualTo(expected != Limits.None),
                    $"ActiveState at {measured} units per second");
            }
            Assert.That(visited, Is.EquivalentTo(Limits.All));
        }

        /// <summary>
        /// The simulation activates the alarms again after a client wrote a value that is so large
        /// that the simulated steps are below its precision.
        /// </summary>
        [Test]
        public async Task RestartedSimulationRecoversFromALargeRateSourceValueAsync()
        {
            NodeId alarm = RequireCttAlarm("ExclusiveRateOfChangeAlarmType");
            await WriteSourceAsync(RateSource, new Variant(1e20)).ConfigureAwait(false);
            await WriteSourceAsync(RateSource, new Variant(1e20)).ConfigureAwait(false);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false), Is.False);

            try
            {
                await CallAlarmsFolderMethodAsync("Alarms.Start", new Variant(uint.MaxValue)).ConfigureAwait(false);
                Assert.That(
                    async () => await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false),
                    Is.True.After((int)s_eventTimeout.TotalMilliseconds, 250),
                    "The simulated rate activates the alarm.");
            }
            finally
            {
                await StopSimulationAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A value without a rate is rejected and does not affect the following samples.
        /// </summary>
        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        [TestCase(double.NegativeInfinity)]
        public async Task RateSourceRejectsNonFiniteValuesAsync(double value)
        {
            NodeId alarm = RequireCttAlarm("ExclusiveRateOfChangeAlarmType");
            WriteResponse response = await Session.WriteAsync(
                null,
                new[]
                {
                    new WriteValue
                    {
                        NodeId = Node(RateSource),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(value))
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results[0], Is.EqualTo((StatusCode)StatusCodes.BadOutOfRange));

            await ActivateAsync(alarm).ConfigureAwait(false);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false), Is.True);
        }

        // ---------------------------------------------------------------
        // Instances (002, 004, 005, 006)
        // ---------------------------------------------------------------

        /// <summary>
        /// Every Variable below an alarm instance, the limits and the states included, has the value of
        /// the corresponding field of the last event of the alarm.
        /// </summary>
        [TestCase("AlarmConditionType")]
        [TestCase("DiscreteAlarmType")]
        [TestCase("DiscrepancyAlarmType")]
        [TestCase("ExclusiveDeviationAlarmType")]
        [TestCase("ExclusiveLevelAlarmType")]
        [TestCase("ExclusiveLimitAlarmType")]
        [TestCase("ExclusiveRateOfChangeAlarmType")]
        [TestCase("NonExclusiveDeviationAlarmType")]
        [TestCase("NonExclusiveLevelAlarmType")]
        [TestCase("NonExclusiveLimitAlarmType")]
        [TestCase("NonExclusiveRateOfChangeAlarmType")]
        [TestCase("OffNormalAlarmType")]
        [TestCase("SystemOffNormalAlarmType")]
        [Property("Compliance", "A & C Instances | 002")]
        [Property("Compliance", "A & C Instances | 006")]
        public async Task ActiveInstanceHasTheValuesOfItsEventAsync(string instancePrefix)
        {
            NodeId alarm = RequireCttAlarm(instancePrefix);
            DataValue eventType = await ReadChildValueAsync(alarm, BrowseNames.EventType).ConfigureAwait(false);
            Assert.That(eventType.WrappedValue.TryGetValue(out NodeId type), Is.True, "EventType");

            var variables = new Dictionary<string, NodeId>();
            await CollectVariablesAsync(alarm, string.Empty, variables).ConfigureAwait(false);
            string[] required =
            [
                "EventId", "Message", "ActiveState/Id", "AckedState/Id", "ConfirmedState/Id", "SuppressedState/Id",
                "OutOfServiceState/Id", "SilenceState/Id", "LatchedState/Id", "MaxTimeShelved",
                "ShelvingState/CurrentState/Id", "ShelvingState/LastTransition/Id", "ShelvingState/UnshelveTime"
            ];
            Assert.That(variables.Keys, Is.SupersetOf(required), "Every optional child can be browsed.");
            if (instancePrefix.Contains("Exclusive", StringComparison.Ordinal))
            {
                Assert.That(
                    variables.Keys,
                    Is.SupersetOf(s_limitProperties),
                    "The limits can be browsed.");
                Assert.That(
                    variables.Keys,
                    Does.Contain(instancePrefix.StartsWith("Non", StringComparison.Ordinal)
                        ? "HighHighState/Id"
                        : "LimitState/CurrentState/Id"));
            }

            string[] paths = [.. variables.Keys];
            var selects = new List<SimpleAttributeOperand> { AlarmsAndConditionsEventProbe.SelectConditionId() };
            selects.AddRange(paths.Select(p => AlarmsAndConditionsEventProbe.Select(type, p.Split('/'))));
            await using AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session,
                new EventFilter { SelectClauses = selects.ToArrayOf(), WhereClause = new ContentFilter() })
                .ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(probe.Results[0].StatusCode), Is.True, $"{probe.Results[0].StatusCode}");

            await ActivateAsync(alarm).ConfigureAwait(false);
            Assert.That(
                await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false), Is.True, "Active");
            ByteString eventId = await ReadEventIdAsync(alarm).ConfigureAwait(false);
            int eventIdIndex = Array.IndexOf(paths, "EventId") + 1;
            bool IsLastEvent(ArrayOf<Variant> e)
            {
                return e[eventIdIndex].TryGetValue(out ByteString id) && id == eventId;
            }
            Assert.That(
                await probe.WaitForAsync(p => p.Events(0).Any(IsLastEvent), s_eventTimeout).ConfigureAwait(false),
                Is.True,
                "The event with the EventId of the instance is delivered.");
            ArrayOf<Variant> fields = probe.Events(0).First(IsLastEvent);
            Assert.That(fields[0], Is.EqualTo(new Variant(alarm)), "ConditionId");

            Assert.Multiple(async () =>
            {
                for (int i = 0; i < paths.Length; i++)
                {
                    DataValue value = await ReadAttributeAsync(variables[paths[i]], Attributes.Value)
                        .ConfigureAwait(false);
                    Assert.That(value.WrappedValue, Is.EqualTo(fields[i + 1]), paths[i]);
                }
            });
        }

        /// <summary>
        /// Acknowledge and Confirm called with the Methods of the alarm instance change the states and the
        /// Comment of the instance.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Instances | 004")]
        public async Task ConfirmFromTheInstanceSetsTheConfirmedStateAsync()
        {
            NodeId alarm = RequireCttAlarm("ExclusiveLevelAlarmType");
            await ActivateAsync(alarm).ConfigureAwait(false);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.AckedState).ConfigureAwait(false), Is.False);

            NodeId acknowledge = await FindInstanceMethodAsync(alarm, BrowseNames.Acknowledge).ConfigureAwait(false);
            NodeId confirm = await FindInstanceMethodAsync(alarm, BrowseNames.Confirm).ConfigureAwait(false);
            Assert.That(acknowledge.IsNull, Is.False, "The instance has an Acknowledge Method.");
            Assert.That(confirm.IsNull, Is.False, "The instance has a Confirm Method.");

            await CallWithEventIdAsync(alarm, acknowledge, "acknowledge from the instance").ConfigureAwait(false);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.AckedState).ConfigureAwait(false), Is.True);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.ConfirmedState).ConfigureAwait(false), Is.False);

            const string comment = "confirm from the instance";
            await CallWithEventIdAsync(alarm, confirm, comment).ConfigureAwait(false);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.ConfirmedState).ConfigureAwait(false), Is.True);
            DataValue value = await ReadChildValueAsync(alarm, BrowseNames.Comment).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out LocalizedText text), Is.True, "Comment");
            Assert.That(text.Text, Is.EqualTo(comment));
        }

        /// <summary>
        /// TimedShelve, OneShotShelve and Unshelve called on the ShelvingState of the alarm instance; the
        /// state machine Variables of the instance show each state.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Instances | 005")]
        public async Task ShelveFromTheInstanceSetsTheShelvingStateAsync()
        {
            NodeId alarm = RequireCttAlarm("ExclusiveLevelAlarmType");
            NodeId shelvingState = await TranslateBrowsePathAsync(alarm, BrowseNames.ShelvingState)
                .ConfigureAwait(false);
            Assert.That(shelvingState.IsNull, Is.False, "The instance has a ShelvingState.");
            await ActivateAsync(alarm).ConfigureAwait(false);
            try
            {
                await ShelveAsync(
                    BrowseNames.TimedShelve, ObjectIds.ShelvedStateMachineType_TimedShelved, new Variant(30000.0))
                    .ConfigureAwait(false);
                await ShelveAsync(BrowseNames.Unshelve, ObjectIds.ShelvedStateMachineType_Unshelved)
                    .ConfigureAwait(false);
                await ShelveAsync(BrowseNames.OneShotShelve, ObjectIds.ShelvedStateMachineType_OneShotShelved)
                    .ConfigureAwait(false);
                await ShelveAsync(BrowseNames.Unshelve, ObjectIds.ShelvedStateMachineType_Unshelved)
                    .ConfigureAwait(false);
            }
            finally
            {
                await CallMethodOnAlarmAsync(alarm, MethodIds.ShelvedStateMachineType_Unshelve).ConfigureAwait(false);
            }

            async Task ShelveAsync(string methodName, NodeId expected, params Variant[] arguments)
            {
                NodeId method = await FindInstanceMethodAsync(shelvingState, methodName).ConfigureAwait(false);
                Assert.That(method.IsNull, Is.False, $"The ShelvingState has the Method {methodName}.");
                CallMethodResult result = await CallMethodOnAlarmAsync(shelvingState, method, arguments)
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), methodName);

                NodeId stateId = await TranslateBrowsePathAsync(
                    shelvingState, BrowseNames.CurrentState, BrowseNames.Id).ConfigureAwait(false);
                DataValue state = await ReadAttributeAsync(stateId, Attributes.Value).ConfigureAwait(false);
                Assert.That(state.WrappedValue.TryGetValue(out NodeId current), Is.True, "CurrentState/Id");
                Assert.That(current, Is.EqualTo(expected), $"CurrentState after {methodName}");
            }
        }

        // ---------------------------------------------------------------
        // Alarm (005-008)
        // ---------------------------------------------------------------

        /// <summary>
        /// Trigger, suppress, acknowledge, unsuppress and return to normal: ActiveState, Retain and
        /// SuppressedOrShelved of the event of each step. The alarm supports confirmation, so it is
        /// confirmed as well before it returns to normal.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Alarm | 005")]
        [Property("Compliance", "A & C Suppression | 001")]
        public async Task SuppressedAlarmKeepsItsActiveStateAsync()
        {
            NodeId alarm = await RequireNormalAlarmAsync().ConfigureAwait(false);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);
            try
            {
                await WriteSourceAsync(AnalogSource, new Variant(95)).ConfigureAwait(false);
                await ExpectAsync(probe, alarm, 0, "active", active: true, retain: true, suppressed: false)
                    .ConfigureAwait(false);

                int mark = probe.Events(0).Count;
                await WriteSourceAsync(MaintenanceMode, new Variant(true)).ConfigureAwait(false);
                await ExpectAsync(probe, alarm, mark, "suppressed", active: true, retain: null, suppressed: true)
                    .ConfigureAwait(false);

                mark = probe.Events(0).Count;
                await AcknowledgeAndConfirmAsync(alarm).ConfigureAwait(false);
                await ExpectAsync(probe, alarm, mark, "acknowledged", active: true, retain: true, suppressed: true)
                    .ConfigureAwait(false);

                mark = probe.Events(0).Count;
                await WriteSourceAsync(MaintenanceMode, new Variant(false)).ConfigureAwait(false);
                await ExpectAsync(probe, alarm, mark, "unsuppressed", active: true, retain: true, suppressed: false)
                    .ConfigureAwait(false);

                await ExpectReleasedByResetAsync(probe, alarm).ConfigureAwait(false);
            }
            finally
            {
                await WriteSourceAsync(MaintenanceMode, new Variant(false)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Trigger, suppress, acknowledge, return to normal and only then unsuppress: the alarm that
        /// returned to normal is not retained, and SuppressedOrShelved stays TRUE until the alarm is
        /// unsuppressed. No event has to report that last change, so the instance is read.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Suppression | 002")]
        public async Task SuppressedAlarmThatReturnsToNormalStaysSuppressedAsync()
        {
            NodeId alarm = await RequireNormalAlarmAsync().ConfigureAwait(false);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);
            try
            {
                await WriteSourceAsync(AnalogSource, new Variant(95)).ConfigureAwait(false);
                await ExpectAsync(probe, alarm, 0, "active", active: true, retain: true, suppressed: false)
                    .ConfigureAwait(false);

                int mark = probe.Events(0).Count;
                await WriteSourceAsync(MaintenanceMode, new Variant(true)).ConfigureAwait(false);
                await ExpectAsync(probe, alarm, mark, "suppressed", active: true, retain: null, suppressed: true)
                    .ConfigureAwait(false);

                mark = probe.Events(0).Count;
                await AcknowledgeAndConfirmAsync(alarm).ConfigureAwait(false);
                await ExpectAsync(probe, alarm, mark, "acknowledged", active: true, retain: true, suppressed: true)
                    .ConfigureAwait(false);

                await ExpectReleasedByResetAsync(probe, alarm, suppressed: true).ConfigureAwait(false);
                Assert.That(
                    await ReadFlagsAsync(alarm).ConfigureAwait(false),
                    Is.EqualTo((false, false, true)),
                    "ActiveState, Retain, SuppressedOrShelved before the alarm is unsuppressed");

                mark = probe.Events(0).Count;
                await WriteSourceAsync(MaintenanceMode, new Variant(false)).ConfigureAwait(false);
                Assert.That(
                    await ReadFlagsAsync(alarm).ConfigureAwait(false),
                    Is.EqualTo((false, false, false)),
                    "ActiveState, Retain, SuppressedOrShelved after the alarm is unsuppressed");

                // RefreshEnd follows every event queued before it, so an event of the unsuppressed
                // alarm has been received once the refresh is complete.
                await RefreshAsync(probe, alarm).ConfigureAwait(false);
                Assert.That(
                    EventsOf(probe, alarm, mark).Select(Flags),
                    Is.All.EqualTo((false, false, false)),
                    "An event of the unsuppressed alarm is optional.");
            }
            finally
            {
                await WriteSourceAsync(MaintenanceMode, new Variant(false)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A suppressed alarm that is triggered is not raised for a client whose event filter hides
        /// suppressed alarms (Part 9 Annex B.1.4): it receives no event of the alarm. The state still
        /// changes (Part 9 §5.8.2), as the subscription without that filter shows, and the filtered
        /// subscription receives the event of the same trigger once the alarm is not suppressed.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Alarm | 009")]
        public async Task SuppressedAlarmIsNotRaisedForFilterThatHidesSuppressedAlarmsAsync()
        {
            NodeId alarm = await RequireNormalAlarmAsync().ConfigureAwait(false);
            EventFilter hideSuppressed = CreateProbeFilter();
            hideSuppressed.WhereClause.Push(
                FilterOperator.Equals,
                Variant.FromStructure(AlarmsAndConditionsEventProbe.Select(
                    ObjectTypeIds.AlarmConditionType, BrowseNames.SuppressedOrShelved)),
                new Variant(false));

            // both items are in one subscription, so no Publish response of the other one is lost.
            const int all = 0;
            const int filtered = 1;
            await using AlarmsAndConditionsEventProbe probe = await AlarmsAndConditionsEventProbe.CreateAsync(
                Session, CreateProbeFilter(), hideSuppressed).ConfigureAwait(false);
            Assert.That(probe.Results.Select(r => StatusCode.IsGood(r.StatusCode)), Is.All.True);
            try
            {
                await WriteSourceAsync(MaintenanceMode, new Variant(true)).ConfigureAwait(false);
                (bool active, _, bool suppressed) = await ReadFlagsAsync(alarm).ConfigureAwait(false);
                Assert.That(active, Is.False);
                Assert.That(suppressed, Is.True);

                await WriteSourceAsync(AnalogSource, new Variant(95)).ConfigureAwait(false);
                await ExpectAsync(probe, alarm, 0, "active while suppressed", active: true, retain: true, suppressed: true)
                    .ConfigureAwait(false);

                // the alarm returns to normal and is released, all while it is suppressed.
                await AcknowledgeAndConfirmAsync(alarm).ConfigureAwait(false);
                await ExpectReleasedByResetAsync(probe, alarm, suppressed: true).ConfigureAwait(false);

                // the same trigger after the suppression ended is the control for the filtered
                // item. Its event follows every event queued before.
                await WriteSourceAsync(MaintenanceMode, new Variant(false)).ConfigureAwait(false);
                await WriteSourceAsync(AnalogSource, new Variant(95)).ConfigureAwait(false);
                await ExpectAsync(
                    probe, alarm, 0, "active", active: true, retain: true, suppressed: false, item: filtered)
                    .ConfigureAwait(false);

                ArrayOf<Variant>[] received = EventsOf(probe, alarm, 0, filtered);
                int raised = Array.FindIndex(received, e => Flags(e).Active);
                Assert.That(
                    received.Take(raised).Select(Flags).Any(f => f.Active || f.Suppressed),
                    Is.False,
                    "Before that only the end of the suppression may be reported.");
                Assert.That(
                    received.Length - raised,
                    Is.EqualTo(1),
                    "The alarm is raised once, the trigger while it was suppressed is not reported.");
                Assert.That(
                    EventIds(received).Intersect(EventIds(
                        EventsOf(probe, alarm, 0, all).Where(e => Flags(e).Suppressed))),
                    Is.Empty,
                    "No event of the suppressed alarm is delivered through the filter.");
            }
            finally
            {
                await WriteSourceAsync(MaintenanceMode, new Variant(false)).ConfigureAwait(false);
            }

            static IEnumerable<ByteString> EventIds(IEnumerable<ArrayOf<Variant>> events)
            {
                return events.Select(e => e[1].TryGetValue(out ByteString id) ? id : default);
            }
        }

        private async Task<(bool Active, bool Retain, bool Suppressed)> ReadFlagsAsync(NodeId alarm)
        {
            DataValue suppressed = await ReadChildValueAsync(alarm, BrowseNames.SuppressedOrShelved)
                .ConfigureAwait(false);
            Assert.That(suppressed.WrappedValue.TryGetValue(out bool value), Is.True, "SuppressedOrShelved");
            return (
                await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false),
                await ReadRetainAsync(alarm).ConfigureAwait(false),
                value);
        }

        /// <summary>
        /// Several trigger and return to normal writes alternate ActiveState; after the most current
        /// event is acknowledged and confirmed, and the latched alarm is reset, it is not retained.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Alarm | 006")]
        public async Task RepeatedAlarmIsReleasedByAcknowledgingTheLastEventAsync()
        {
            NodeId alarm = await RequireNormalAlarmAsync().ConfigureAwait(false);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);

            await WriteSequenceAsync(95, Normal, 95, Normal, 95, Normal).ConfigureAwait(false);
            await ExpectAlternatingAsync(probe, alarm, 0, true, false, true, false, true, false).ConfigureAwait(false);

            int mark = probe.Events(0).Count;
            await AcknowledgeAndConfirmAsync(alarm).ConfigureAwait(false);
            await ResetAsync(alarm).ConfigureAwait(false);
            await ExpectAsync(probe, alarm, mark, "acknowledged", active: false, retain: false, suppressed: false)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Acknowledging every event of a repeated alarm succeeds for the current event only; the others
        /// return Bad_EventIdUnknown. The alarm stays retained until it returns to normal and is reset.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Alarm | 007")]
        public async Task OnlyTheCurrentEventOfARepeatedAlarmCanBeAcknowledgedAsync()
        {
            NodeId alarm = await RequireNormalAlarmAsync().ConfigureAwait(false);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);

            await WriteSequenceAsync(95, Normal, 95, Normal, 95).ConfigureAwait(false);
            ArrayOf<Variant>[] events =
                await ExpectAlternatingAsync(probe, alarm, 0, true, false, true, false, true).ConfigureAwait(false);

            int mark = probe.Events(0).Count;
            var results = new List<StatusCode>();
            foreach (ArrayOf<Variant> e in events)
            {
                CallMethodResult result = await CallMethodOnAlarmAsync(
                    alarm,
                    MethodIds.AcknowledgeableConditionType_Acknowledge,
                    e[1],
                    new Variant(new LocalizedText("en", "acknowledge all"))).ConfigureAwait(false);
                results.Add(result.StatusCode);
            }
            Assert.That(results.Take(results.Count - 1), Is.All.EqualTo((StatusCode)StatusCodes.BadEventIdUnknown));
            Assert.That(results[^1], Is.EqualTo((StatusCode)StatusCodes.Good));
            await ExpectAsync(probe, alarm, mark, "acknowledged", active: true, retain: true, suppressed: false)
                .ConfigureAwait(false);

            await CallWithEventIdAsync(alarm, MethodIds.AcknowledgeableConditionType_Confirm, "confirm")
                .ConfigureAwait(false);
            await ExpectReleasedByResetAsync(probe, alarm).ConfigureAwait(false);
        }

        /// <summary>
        /// A disabled alarm is not retained (Part 9 §5.5.2), whatever its source does. The alarm that
        /// latched meanwhile is retained as soon as it is enabled.
        /// </summary>
        [Test]
        public async Task DisabledAlarmIsNotRetainedWhenItsSourceChangesAsync()
        {
            NodeId alarm = await RequireNormalAlarmAsync().ConfigureAwait(false);

            // Enable gives the alarm a new EventId, needed to acknowledge it, only while events are monitored.
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);
            CallMethodResult result = await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Disable)
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "Disable");
            try
            {
                foreach (int value in new[] { 95, Normal })
                {
                    await WriteSourceAsync(AnalogSource, new Variant(value)).ConfigureAwait(false);
                    Assert.That(
                        await ReadRetainAsync(alarm).ConfigureAwait(false), Is.False, $"Disabled, source at {value}");
                }
            }
            finally
            {
                result = await CallMethodOnAlarmAsync(alarm, MethodIds.ConditionType_Enable).ConfigureAwait(false);
            }
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "Enable");
            Assert.That(await ReadRetainAsync(alarm).ConfigureAwait(false), Is.True, "Enabled again");

            await AcknowledgeAndConfirmAsync(alarm).ConfigureAwait(false);
            await ResetAsync(alarm).ConfigureAwait(false);
            Assert.That(await ReadRetainAsync(alarm).ConfigureAwait(false), Is.False, "Released");
        }

        private async Task<bool> ReadRetainAsync(NodeId alarm)
        {
            DataValue value = await ReadChildValueAsync(alarm, BrowseNames.Retain).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out bool retain), Is.True, "Retain");
            return retain;
        }

        /// <summary>
        /// ConditionRefresh reports the alarm while it is retained: active, and inactive but not yet
        /// acknowledged. It does not report the alarm once it is acknowledged, confirmed and reset.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Alarm | 008")]
        public async Task RefreshReportsTheAlarmWhileItIsRetainedAsync()
        {
            NodeId alarm = await RequireNormalAlarmAsync().ConfigureAwait(false);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);

            await WriteSourceAsync(AnalogSource, new Variant(95)).ConfigureAwait(false);
            await ExpectAsync(probe, alarm, 0, "active", active: true, retain: true, suppressed: false)
                .ConfigureAwait(false);
            ArrayOf<Variant>[] refreshed = await RefreshAsync(probe, alarm).ConfigureAwait(false);
            Assert.That(refreshed, Has.Length.EqualTo(1), "The active alarm is refreshed.");
            Assert.That(Flags(refreshed[0]), Is.EqualTo((true, true, false)));

            int mark = probe.Events(0).Count;
            await WriteSourceAsync(AnalogSource, new Variant(Normal)).ConfigureAwait(false);
            await ExpectAsync(probe, alarm, mark, "normal", active: false, retain: true, suppressed: false)
                .ConfigureAwait(false);
            refreshed = await RefreshAsync(probe, alarm).ConfigureAwait(false);
            Assert.That(refreshed, Has.Length.EqualTo(1), "The unacknowledged alarm is refreshed.");
            Assert.That(Flags(refreshed[0]), Is.EqualTo((false, true, false)));

            mark = probe.Events(0).Count;
            await AcknowledgeAndConfirmAsync(alarm).ConfigureAwait(false);
            await ResetAsync(alarm).ConfigureAwait(false);
            await ExpectAsync(probe, alarm, mark, "acknowledged", active: false, retain: false, suppressed: false)
                .ConfigureAwait(false);
            refreshed = await RefreshAsync(probe, alarm).ConfigureAwait(false);
            Assert.That(refreshed, Is.Empty, "An alarm that is not retained is not refreshed.");
        }

        /// <summary>
        /// A branch that still has to be acknowledged keeps the condition retained, and ConditionRefresh
        /// reports the condition and each of its branches once (Part 9 §5.5.7).
        /// </summary>
        [Test]
        public async Task RefreshReportsEachBranchOnceWhileItIsRetainedAsync()
        {
            NodeId alarm = RequireCttAlarm("NonExclusiveLevelAlarmType");
            await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync().ConfigureAwait(false);
            try
            {
                await CallAlarmsFolderMethodAsync("Alarms.StartBranch", new Variant(uint.MaxValue)).ConfigureAwait(false);
                await StopSimulationAsync().ConfigureAwait(false);
                await NormalizeAlarmAsync(alarm).ConfigureAwait(false);

                // The change from HighHigh to High creates a branch for the unacknowledged HighHigh state.
                await WriteSequenceAsync(95, 75).ConfigureAwait(false);
                ArrayOf<Variant>[] refreshed = await RefreshAsync(probe, alarm).ConfigureAwait(false);
                Assert.That(refreshed.Count(e => BranchId(e).IsNull), Is.EqualTo(1), "Refreshed condition");
                Assert.That(refreshed.Count(e => !BranchId(e).IsNull), Is.EqualTo(1), "Refreshed branches");

                // The condition itself needs no attention any more, only the branch does.
                await AcknowledgeAndConfirmAsync(alarm).ConfigureAwait(false);
                await WriteSourceAsync(AnalogSource, new Variant(Normal)).ConfigureAwait(false);
                await ResetAsync(alarm).ConfigureAwait(false);
                Assert.That(await ReadRetainAsync(alarm).ConfigureAwait(false), Is.True, "Retain after Reset");

                // An event of the inactive condition does not release the branch.
                CallMethodResult shelved = await CallMethodOnAlarmAsync(
                    alarm, MethodIds.ShelvedStateMachineType_OneShotShelve).ConfigureAwait(false);
                Assert.That(shelved.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "OneShotShelve");
                Assert.That(
                    await ReadRetainAsync(alarm).ConfigureAwait(false), Is.True, "Retain after OneShotShelve");
                refreshed = await RefreshAsync(probe, alarm).ConfigureAwait(false);
                ArrayOf<Variant>[] branches = [.. refreshed.Where(e => !BranchId(e).IsNull)];
                Assert.That(branches, Has.Length.EqualTo(1), "Refreshed branches of the inactive condition");

                // Acknowledge and Confirm find the branch by its EventId.
                await CallOnEventAsync(alarm, branches[0], MethodIds.AcknowledgeableConditionType_Acknowledge)
                    .ConfigureAwait(false);
                refreshed = await RefreshAsync(probe, alarm).ConfigureAwait(false);
                branches = [.. refreshed.Where(e => !BranchId(e).IsNull)];
                Assert.That(branches, Has.Length.EqualTo(1), "Refreshed branches after Acknowledge");
                await CallOnEventAsync(alarm, branches[0], MethodIds.AcknowledgeableConditionType_Confirm)
                    .ConfigureAwait(false);

                Assert.That(await ReadRetainAsync(alarm).ConfigureAwait(false), Is.False, "Retain without branches");
                refreshed = await RefreshAsync(probe, alarm).ConfigureAwait(false);
                Assert.That(refreshed, Is.Empty, "Neither the condition nor a branch is retained.");
            }
            finally
            {
                await CallMethodOnAlarmAsync(
                    alarm, MethodIds.ShelvedStateMachineType_Unshelve).ConfigureAwait(false);
                // Start turns branching off again.
                await CallAlarmsFolderMethodAsync("Alarms.Start", new Variant(uint.MaxValue)).ConfigureAwait(false);
                await StopSimulationAsync().ConfigureAwait(false);
            }

            static NodeId BranchId(ArrayOf<Variant> e)
            {
                Assert.That(e[6].TryGetValue(out NodeId branchId), Is.True, "BranchId");
                return branchId;
            }
        }

        private async Task CallOnEventAsync(NodeId alarm, ArrayOf<Variant> e, NodeId method)
        {
            CallMethodResult result = await CallMethodOnAlarmAsync(
                alarm, method, e[1], new Variant(new LocalizedText("en", "branch"))).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), $"{method} on the branch");
        }

        // ---------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------

        private async Task<NodeId> RequireNormalAlarmAsync()
        {
            NodeId alarm = RequireCttAlarm("ExclusiveLevelAlarmType");
            await NormalizeAlarmAsync(alarm).ConfigureAwait(false);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false), Is.False);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.AckedState).ConfigureAwait(false), Is.True);
            Assert.That(await ReadStateBoolAsync(alarm, BrowseNames.ConfirmedState).ConfigureAwait(false), Is.True);
            return alarm;
        }

        private Task<AlarmsAndConditionsEventProbe> CreateProbeAsync()
        {
            return AlarmsAndConditionsEventProbe.CreateAsync(Session, CreateProbeFilter());
        }

        private static EventFilter CreateProbeFilter()
        {
            return new EventFilter
            {
                SelectClauses =
                [
                    AlarmsAndConditionsEventProbe.SelectConditionId(),
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventId),
                    AlarmsAndConditionsEventProbe.Select(
                        ObjectTypeIds.AlarmConditionType, BrowseNames.ActiveState, BrowseNames.Id),
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.ConditionType, BrowseNames.Retain),
                    AlarmsAndConditionsEventProbe.Select(
                        ObjectTypeIds.AlarmConditionType, BrowseNames.SuppressedOrShelved),
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventType),
                    AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.ConditionType, BrowseNames.BranchId)
                ],
                WhereClause = new ContentFilter()
            };
        }

        private static ArrayOf<Variant>[] EventsOf(
            AlarmsAndConditionsEventProbe probe,
            NodeId alarm,
            int mark,
            int item = 0)
        {
            return [.. probe.Events(item).Skip(mark).Where(e => e[0].TryGetValue(out NodeId id) && id == alarm)];
        }

        private static (bool Active, bool Retain, bool Suppressed) Flags(ArrayOf<Variant> e)
        {
            Assert.That(e[2].TryGetValue(out bool active), Is.True, "ActiveState/Id");
            Assert.That(e[3].TryGetValue(out bool retain), Is.True, "Retain");
            Assert.That(e[4].TryGetValue(out bool suppressed), Is.True, "SuppressedOrShelved");
            return (active, retain, suppressed);
        }

        /// <summary>
        /// Waits for an event of the alarm with these fields among the events received after <paramref name="mark"/>.
        /// </summary>
        private static async Task ExpectAsync(
            AlarmsAndConditionsEventProbe probe,
            NodeId alarm,
            int mark,
            string step,
            bool active,
            bool? retain,
            bool suppressed,
            int item = 0)
        {
            bool received = await probe.WaitForAsync(
                p => EventsOf(p, alarm, mark, item).Select(Flags).Any(
                    f => f.Active == active && f.Retain == (retain ?? f.Retain) && f.Suppressed == suppressed),
                s_eventTimeout).ConfigureAwait(false);
            Assert.That(
                received,
                Is.True,
                $"Event of step '{step}'; received (ActiveState, Retain, SuppressedOrShelved): " +
                string.Join(", ", EventsOf(probe, alarm, mark, item).Select(Flags)));
        }

        private static async Task<ArrayOf<Variant>[]> ExpectAlternatingAsync(
            AlarmsAndConditionsEventProbe probe,
            NodeId alarm,
            int mark,
            params bool[] active)
        {
            await probe.WaitForAsync(p => EventsOf(p, alarm, mark).Length >= active.Length, s_eventTimeout)
                .ConfigureAwait(false);
            ArrayOf<Variant>[] events = EventsOf(probe, alarm, mark);
            Assert.That(events.Select(e => Flags(e).Active), Is.EqualTo(active), "ActiveState of the events");
            return events;
        }

        /// <summary>
        /// Calls ConditionRefresh and returns the events of the alarm between RefreshStart and RefreshEnd.
        /// </summary>
        private static async Task<ArrayOf<Variant>[]> RefreshAsync(AlarmsAndConditionsEventProbe probe, NodeId alarm)
        {
            static bool IsOfType(ArrayOf<Variant> e, NodeId expected)
            {
                return e[5].TryGetValue(out NodeId type) && type == expected;
            }

            int mark = probe.Events(0).Count;
            Assert.That(StatusCode.IsGood(await probe.ConditionRefreshAsync().ConfigureAwait(false)), Is.True);
            Assert.That(
                await probe.WaitForAsync(
                    p => p.Events(0).Skip(mark).Any(e => IsOfType(e, ObjectTypeIds.RefreshEndEventType)),
                    s_eventTimeout).ConfigureAwait(false),
                Is.True,
                "RefreshEndEvent");
            // events queued before the refresh can still arrive ahead of its start.
            while (!IsOfType(probe.Events(0)[mark], ObjectTypeIds.RefreshStartEventType))
            {
                mark++;
            }
            return EventsOf(probe, alarm, mark);
        }

        /// <summary>
        /// An acknowledged and confirmed alarm that returns to normal stays retained until it is reset.
        /// </summary>
        private async Task ExpectReleasedByResetAsync(
            AlarmsAndConditionsEventProbe probe,
            NodeId alarm,
            bool suppressed = false)
        {
            int mark = probe.Events(0).Count;
            await WriteSourceAsync(AnalogSource, new Variant(Normal)).ConfigureAwait(false);
            await ExpectAsync(probe, alarm, mark, "normal", active: false, retain: true, suppressed)
                .ConfigureAwait(false);

            mark = probe.Events(0).Count;
            await ResetAsync(alarm).ConfigureAwait(false);
            await ExpectAsync(probe, alarm, mark, "reset", active: false, retain: false, suppressed)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The alarms of the simulation latch when they become active (Part 9 §5.8.5).
        /// </summary>
        private async Task ResetAsync(NodeId alarm)
        {
            NodeId reset = await FindInstanceMethodAsync(alarm, BrowseNames.Reset).ConfigureAwait(false);
            Assert.That(reset.IsNull, Is.False, "An alarm with a LatchedState has a Reset Method.");
            CallMethodResult result = await CallMethodOnAlarmAsync(alarm, reset).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "Reset");
        }

        private async Task WriteSequenceAsync(params int[] values)
        {
            foreach (int value in values)
            {
                await WriteSourceAsync(AnalogSource, new Variant(value)).ConfigureAwait(false);
            }
        }

        private async Task AcknowledgeAndConfirmAsync(NodeId alarm)
        {
            await CallWithEventIdAsync(alarm, MethodIds.AcknowledgeableConditionType_Acknowledge, "acknowledge")
                .ConfigureAwait(false);
            await CallWithEventIdAsync(alarm, MethodIds.AcknowledgeableConditionType_Confirm, "confirm")
                .ConfigureAwait(false);
        }

        private NodeId Node(string identifier)
        {
            return new NodeId(identifier, AlarmsFolderId.NamespaceIndex);
        }

        private async Task<DateTimeUtc> ReadSourceTimestampAsync(string source)
        {
            ReadResponse response = await Session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Source,
                new[] { new ReadValueId { NodeId = Node(source), AttributeId = Attributes.Value } }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True, $"Read {source}");
            return response.Results[0].SourceTimestamp;
        }

        private async Task WriteSourceAsync(string source, Variant value)
        {
            WriteResponse response = await Session.WriteAsync(
                null,
                new[]
                {
                    new WriteValue
                    {
                        NodeId = Node(source),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(value)
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0]), Is.True, $"Write {source}: {response.Results[0]}");
        }

        /// <summary>
        /// Moves the source of the alarm from normal to an alarm state.
        /// </summary>
        private async Task ActivateAsync(NodeId alarm)
        {
            NodeId source = await FindConditionSourceAsync(alarm).ConfigureAwait(false);
            if (source == Node(BooleanSource))
            {
                await WriteSourceAsync(BooleanSource, new Variant(false)).ConfigureAwait(false);
                await WriteSourceAsync(BooleanSource, new Variant(true)).ConfigureAwait(false);
            }
            else if (source == Node(RateSource))
            {
                await WriteSourceAsync(RateSource, new Variant(0.0)).ConfigureAwait(false);
                await WriteSourceAsync(RateSource, new Variant(0.0)).ConfigureAwait(false);
                await WriteSourceAsync(RateSource, new Variant(1e9)).ConfigureAwait(false);
            }
            else
            {
                await WriteSourceAsync(AnalogSource, new Variant(Normal)).ConfigureAwait(false);
                await WriteSourceAsync(AnalogSource, new Variant(95)).ConfigureAwait(false);
            }
        }

        private async Task CallWithEventIdAsync(NodeId alarm, NodeId method, string comment)
        {
            ByteString eventId = await ReadEventIdAsync(alarm).ConfigureAwait(false);
            CallMethodResult result = await CallMethodOnAlarmAsync(
                alarm, method, new Variant(eventId), new Variant(new LocalizedText("en", comment)))
                .ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), comment);
        }

        private async Task CollectVariablesAsync(NodeId parent, string prefix, Dictionary<string, NodeId> variables)
        {
            BrowseResult children = await BrowseForwardAsync(parent).ConfigureAwait(false);
            foreach (ReferenceDescription r in children.References.ToArray()!)
            {
                bool component = r.ReferenceTypeId == ReferenceTypeIds.HasComponent ||
                    r.ReferenceTypeId == ReferenceTypeIds.HasProperty;
                if (!component || r.BrowseName.Name == null || r.NodeClass == NodeClass.Method)
                {
                    continue;
                }
                NodeId child = ToNodeId(r.NodeId);
                string path = prefix + r.BrowseName.Name;
                if (r.NodeClass == NodeClass.Variable)
                {
                    variables[path] = child;
                }
                await CollectVariablesAsync(child, path + "/", variables).ConfigureAwait(false);
            }
        }

        private async Task<Limits> ReadLimitsAsync(NodeId alarm)
        {
            double[] values = new double[s_limitProperties.Length];
            for (int i = 0; i < values.Length; i++)
            {
                DataValue value = await ReadChildValueAsync(alarm, s_limitProperties[i]).ConfigureAwait(false);
                Assert.That(value.WrappedValue.TryGetValue(out values[i]), Is.True, s_limitProperties[i]);
            }
            return new Limits(values[0], values[1], values[2], values[3]);
        }

        /// <summary>
        /// Returns the name of the limit state the alarm instance is in.
        /// </summary>
        private async Task<string> ReadLimitStateAsync(NodeId alarm, bool exclusive)
        {
            if (!exclusive)
            {
                string[] active = [];
                foreach (string name in Limits.All.Where(n => n != Limits.None))
                {
                    if (await ReadStateBoolAsync(alarm, name + "State").ConfigureAwait(false))
                    {
                        active = [.. active, name];
                    }
                }
                // The outer states include the inner ones or stand alone; the outermost one counts.
                return active.Contains(Limits.HighHighName) ? Limits.HighHighName
                    : active.Contains(Limits.LowLowName) ? Limits.LowLowName
                    : active.Length > 0 ? active[0] : Limits.None;
            }

            if (!await ReadStateBoolAsync(alarm, BrowseNames.ActiveState).ConfigureAwait(false))
            {
                return Limits.None;
            }
            NodeId id = await TranslateBrowsePathAsync(
                alarm, BrowseNames.LimitState, BrowseNames.CurrentState, BrowseNames.Id).ConfigureAwait(false);
            DataValue value = await ReadAttributeAsync(id, Attributes.Value).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out NodeId state), Is.True, "LimitState/CurrentState/Id");
            return state == ObjectIds.ExclusiveLimitStateMachineType_HighHigh ? Limits.HighHighName
                : state == ObjectIds.ExclusiveLimitStateMachineType_High ? Limits.HighName
                : state == ObjectIds.ExclusiveLimitStateMachineType_Low ? Limits.LowName
                : state == ObjectIds.ExclusiveLimitStateMachineType_LowLow ? Limits.LowLowName
                : state.ToString();
        }

        private static readonly string[] s_limitProperties =
        [
            BrowseNames.HighHighLimit, BrowseNames.HighLimit, BrowseNames.LowLimit, BrowseNames.LowLowLimit
        ];

        private sealed record Limits(double HighHigh, double High, double Low, double LowLow)
        {
            public const string HighHighName = "HighHigh";
            public const string HighName = "High";
            public const string LowName = "Low";
            public const string LowLowName = "LowLow";
            public const string None = "Normal";

            public static readonly string[] All = [HighHighName, HighName, None, LowName, LowLowName];

            public string Classify(double input)
            {
                return input >= HighHigh ? HighHighName
                    : input >= High ? HighName
                    : input <= LowLow ? LowLowName
                    : input <= Low ? LowName
                    : None;
            }

            /// <summary>
            /// Whether the input is so close to a limit that the server may see it on the other side.
            /// </summary>
            public bool IsNear(double input)
            {
                return new[] { HighHigh, High, Low, LowLow }.Any(l => Math.Abs(input - l) < 1);
            }
        }
    }
}
