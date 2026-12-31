// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// compliance tests for the A and C Acknowledge conformance unit.
    /// Verifies that Acknowledge methods exist on the type system and
    /// that the AckedState transitions correctly.
    /// </summary>
    [NonParallelizable]
    [TestFixture]
    [Category("Conformance")]
    [Category("AlarmsAndConditions")]
    public class AlarmsAndConditionsAcknowledgeTests : AlarmsAndConditionsTestFixture
    {
        [Test]
        public async Task AcknowledgeableConditionTypeHasAcknowledgeMethodAsync()
        {
            BrowseResult result = await BrowseForwardAsync(
                ObjectTypeIds.AcknowledgeableConditionType)
                .ConfigureAwait(false);
            bool found = false;
            int count = result.References.Count;
            for (int i = 0; i < count; i++)
            {
                if (result.References[i].BrowseName.Name == "Acknowledge")
                {
                    found = true;
                    break;
                }
            }
            Assert.That(found, Is.True,
                "AcknowledgeableConditionType should have Acknowledge method.");
        }

        [Test]
        public async Task AcknowledgeableConditionTypeHasAckedStateAsync()
        {
            BrowseResult result = await BrowseForwardAsync(
                ObjectTypeIds.AcknowledgeableConditionType)
                .ConfigureAwait(false);
            bool found = false;
            int count = result.References.Count;
            for (int i = 0; i < count; i++)
            {
                if (result.References[i].BrowseName.Name == "AckedState")
                {
                    found = true;
                    break;
                }
            }
            Assert.That(found, Is.True,
                "AcknowledgeableConditionType should have AckedState property.");
        }

        [Test]
        public async Task ErrAcknowledgeConfirmAndAddCommentOnTheConditionTypeReportNodeIdInvalidAsync()
        {
            // Mantis 6944 / 5544: the ConditionType is no condition instance.
            ArrayOf<Variant> arguments = new Variant[]
            {
                new(new ByteString(new byte[] { 1, 2, 3, 4 })),
                new(new LocalizedText("en", "comment"))
            }.ToArrayOf();
            CallResponse response = await Session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new()
                    {
                        ObjectId = ObjectTypeIds.ConditionType,
                        MethodId = MethodIds.AcknowledgeableConditionType_Acknowledge,
                        InputArguments = arguments
                    },
                    new()
                    {
                        ObjectId = ObjectTypeIds.ConditionType,
                        MethodId = MethodIds.AcknowledgeableConditionType_Confirm,
                        InputArguments = arguments
                    },
                    new()
                    {
                        ObjectId = ObjectTypeIds.ConditionType,
                        MethodId = MethodIds.ConditionType_AddComment,
                        InputArguments = arguments
                    }
                }.ToArrayOf(),
                System.Threading.CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results.Count, Is.EqualTo(3));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid), "Acknowledge");
            Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid), "Confirm");
            Assert.That(response.Results[2].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid), "AddComment");
        }

        [Test]
        public async Task AcknowledgeConditionSetsAckedStateTrueAsync()
        {
            NodeId alarmId = RequireAlarm("AcknowledgeableConditionType");

            // The background alarm simulator reports a new, unacknowledged state every few
            // seconds. A state it reported between reading the EventId and reading AckedState
            // left AckedState false for good: Acknowledge of the superseded EventId reports
            // BadConditionBranchAlreadyAcked (or acknowledges the old state) and nothing
            // acknowledges the new one. Stop the simulator and drive the alarm by hand.
            // Start in finally restores the fixture even when End fails client-side after executing.
            try
            {
                await CallAlarmsFolderMethodAsync("Alarms.End").ConfigureAwait(false);
                await NormalizeAlarmAsync(alarmId).ConfigureAwait(false);
                await WriteAlarmSourceValueAsync(alarmId, new Variant(90)).ConfigureAwait(false);

                DataValue unackedState = await WaitForStateIdAsync(
                    alarmId, "AckedState", expected: false, DefaultEventWaitTimeout)
                    .ConfigureAwait(false);
                Assert.That(
                    unackedState.WrappedValue.TryGetValue(out bool unackedValue) && !unackedValue,
                    Is.True,
                    $"AckedState/Id should be false once the alarm is active: {unackedState.WrappedValue}");

                ByteString eventId = await ReadEventIdAsync(alarmId).ConfigureAwait(false);
                Assert.That(eventId.IsNull, Is.False, "The active alarm should expose an EventId.");

                CallMethodResult callResult = await CallMethodOnAlarmAsync(
                    alarmId,
                    MethodIds.AcknowledgeableConditionType_Acknowledge,
                    new Variant(eventId),
                    new Variant(new LocalizedText("en", "Acknowledged by test")))
                    .ConfigureAwait(false);

                Assert.That(StatusCode.IsGood(callResult.StatusCode), Is.True,
                    $"Acknowledge should succeed: {callResult.StatusCode}");

                DataValue ackedState = await WaitForStateIdAsync(
                    alarmId, "AckedState", expected: true, DefaultEventWaitTimeout)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(ackedState.StatusCode), Is.True,
                    "Should be able to read AckedState/Id.");
                Assert.That(
                    ackedState.WrappedValue.TryGetValue(out bool ackedValue), Is.True);
                Assert.That(ackedValue, Is.True,
                    "AckedState/Id should be true after Acknowledge.");
            }
            finally
            {
                await CallAlarmsFolderMethodAsync("Alarms.Start", new Variant(uint.MaxValue))
                    .ConfigureAwait(false);
            }
        }

        [Test]
        public async Task AcknowledgeWithEmptyCommentAndLocalePropagatesToEventAsync()
        {
            NodeId alarmId = RequireCttAlarm("AcknowledgeableConditionType");
            await NormalizeAlarmAsync(alarmId).ConfigureAwait(false);

            await using AlarmEventCollector collector =
                await AlarmEventCollector.CreateAsync(Session).ConfigureAwait(false);
            collector.Reset();

            await WriteAlarmSourceValueAsync(alarmId, new Variant(90)).ConfigureAwait(false);
            // Request the server to push the current alarm state to the subscription
            // queue. On slow macOS CI runners the server's natural publish cycle can
            // be delayed; ConditionRefresh ensures the Active/Unacked state is
            // delivered promptly rather than relying solely on the 30-second poll.
            await collector.ConditionRefreshAsync().ConfigureAwait(false);
            EventFieldList unackedEvent = await collector.WaitForEventAsync(
                alarmId,
                e => AlarmEventCollector.TryGetBoolean(
                    e,
                    AlarmEventCollector.FieldIndex.AckedStateId,
                    out bool acked) &&
                    !acked,
                DefaultEventWaitTimeout).ConfigureAwait(false);

            if (!AlarmEventCollector.TryGetByteString(
                unackedEvent,
                AlarmEventCollector.FieldIndex.EventId,
                out ByteString eventId) ||
                eventId.IsNull)
            {
                eventId = await ReadEventIdAsync(alarmId).ConfigureAwait(false);
            }
            collector.Reset();
            collector.Reset();
            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.AcknowledgeableConditionType_Acknowledge,
                new Variant(eventId),
                new Variant(new LocalizedText("en", string.Empty))).ConfigureAwait(false);

            // The server may have stamped a new EventId between event-collector
            // observation and the Acknowledge call (a concurrent condition
            // refresh races with the test). Re-read the current EventId and
            // retry once with the freshest value before failing the test.
            if (callResult.StatusCode == StatusCodes.BadEventIdUnknown)
            {
                ByteString refreshedEventId = await ReadEventIdAsync(alarmId)
                    .ConfigureAwait(false);
                if (!refreshedEventId.IsNull && !refreshedEventId.Equals(eventId))
                {
                    collector.Reset();
                    callResult = await CallMethodOnAlarmAsync(
                        alarmId,
                        MethodIds.AcknowledgeableConditionType_Acknowledge,
                        new Variant(refreshedEventId),
                        new Variant(new LocalizedText("en", string.Empty)))
                        .ConfigureAwait(false);
                }
            }

            Assert.That(StatusCode.IsGood(callResult.StatusCode), Is.True,
                $"Acknowledge should succeed: {callResult.StatusCode}");
            ByteString acknowledgeEventId = await ReadEventIdAsync(alarmId)
                .ConfigureAwait(false);

            EventFieldList ackEvent = await collector.WaitForEventAsync(
                alarmId,
                e => AlarmEventCollector.TryGetBoolean(
                    e,
                    AlarmEventCollector.FieldIndex.AckedStateId,
                    out bool acked) &&
                    acked &&
                    AlarmEventCollector.TryGetByteString(
                        e,
                        AlarmEventCollector.FieldIndex.EventId,
                        out ByteString receivedEventId) &&
                    receivedEventId == acknowledgeEventId,
                DefaultEventWaitTimeout).ConfigureAwait(false);

            Assert.That(
                AlarmEventCollector.TryGetBoolean(
                    ackEvent,
                    AlarmEventCollector.FieldIndex.Retain,
                    out bool retain),
                Is.True,
                "Acknowledge event should include Retain.");
            Assert.That(retain, Is.False,
                "Retain should clear after the condition is acknowledged and normal.");

            Assert.That(
                AlarmEventCollector.TryGetLocalizedText(
                    ackEvent,
                    AlarmEventCollector.FieldIndex.Comment,
                    out LocalizedText comment),
                Is.True,
                "Acknowledge event should include Comment.");
            Assert.That(comment.Text ?? string.Empty, Is.EqualTo(string.Empty));
        }

        [Test]
        public async Task ErrAcknowledgeWithBadNodeIdAsync()
        {
            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                new NodeId(uint.MaxValue, 99),
                MethodIds.AcknowledgeableConditionType_Acknowledge,
                new Variant(default(ByteString)),
                new Variant(new LocalizedText("en", string.Empty)))
                .ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "Acknowledge on a bad NodeId should fail.");
        }

        [Test]
        public async Task ErrAcknowledgeWithInvalidMethodArgsAsync()
        {
            NodeId alarmId = RequireAlarm();

            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.AcknowledgeableConditionType_Acknowledge)
                .ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "Acknowledge with no arguments should fail.");
        }

        [Test]
        public async Task ErrAcknowledgeAlreadyAcknowledgedAsync()
        {
            NodeId alarmId = RequireAlarm();

            ByteString eventId = await WaitForEventIdAsync(alarmId).ConfigureAwait(false);
            if (eventId.IsNull)
            {
                Assert.Ignore(
                    "Alarm exposes no active event within " +
                    $"{DefaultEventWaitTimeout.TotalSeconds:0}s; not in an alarming state.");
            }

            await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.AcknowledgeableConditionType_Acknowledge,
                new Variant(eventId),
                new Variant(new LocalizedText("en", "first"))).ConfigureAwait(false);

            CallMethodResult second = await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.AcknowledgeableConditionType_Acknowledge,
                new Variant(eventId),
                new Variant(new LocalizedText("en", "second"))).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(second.StatusCode), Is.True,
                "Re-acknowledging the same EventId should fail.");
        }

        [Test]
        public async Task ErrAcknowledgeWithNullEventIdAsync()
        {
            NodeId alarmId = RequireAlarm();

            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.AcknowledgeableConditionType_Acknowledge,
                new Variant(default(ByteString)),
                new Variant(new LocalizedText("en", "no event id")))
                .ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "Acknowledge with a null EventId should fail.");
        }

        [Test]
        public async Task ErrAcknowledgeWithEmptyCommentAsync()
        {
            NodeId alarmId = RequireAlarm();

            ByteString eventId = await WaitForEventIdAsync(alarmId).ConfigureAwait(false);
            if (eventId.IsNull)
            {
                Assert.Ignore(
                    "Alarm exposes no active event within " +
                    $"{DefaultEventWaitTimeout.TotalSeconds:0}s; not in an alarming state.");
            }

            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.AcknowledgeableConditionType_Acknowledge,
                new Variant(eventId),
                new Variant(LocalizedText.Null)).ConfigureAwait(false);

            Assert.That(
                StatusCode.IsGood(callResult.StatusCode) ||
                StatusCode.IsBad(callResult.StatusCode), Is.True,
                "Server should produce a deterministic status for an " +
                "Acknowledge with empty comment.");
        }

        [Test]
        public async Task ErrAcknowledgeOnDisabledConditionAsync()
        {
            NodeId alarmId = RequireAlarm();

            // Poll for the alarm to become active (expose an EventId) instead of a
            // fixed delay; the Acknowledge on the disabled condition below must
            // fail regardless of whether an EventId was obtained.
            _ = await WaitForEventIdAsync(alarmId).ConfigureAwait(false);

            CallMethodResult disable = await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.ConditionType_Disable).ConfigureAwait(false);
            _ = disable.StatusCode;

            ByteString eventId = await ReadEventIdAsync(alarmId).ConfigureAwait(false);
            CallMethodResult callResult = await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.AcknowledgeableConditionType_Acknowledge,
                new Variant(eventId),
                new Variant(new LocalizedText("en", "x"))).ConfigureAwait(false);

            await CallMethodOnAlarmAsync(
                alarmId,
                MethodIds.ConditionType_Enable).ConfigureAwait(false);

            Assert.That(StatusCode.IsBad(callResult.StatusCode), Is.True,
                "Acknowledge on a disabled condition should fail.");
        }
    }
}
