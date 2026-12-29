// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// Compliance tests for the test cases of the A &amp; C Branch conformance unit: a condition that keeps its
    /// previous unacknowledged states as ConditionBranches (Part 9 §4.4, §5.5.2, §5.7.3, §5.7.4 and B.1.3).
    /// The fixture stops the simulation, and the tests create the branches by writing the source of the
    /// alarms.
    /// </summary>
    [TestFixture]
    [Category("AlarmsAndConditions")]
    [Category("Conformance")]
    [NonParallelizable]
    public class AlarmsAndConditionsBranchComplianceTests : AlarmsAndConditionsTestFixture
    {
        /// <summary>
        /// An alarm that has to be confirmed after it was acknowledged.
        /// </summary>
        private const string ConfirmAlarm = "NonExclusiveLevelAlarmType";

        /// <summary>
        /// A condition without a ConfirmedState.
        /// </summary>
        private const string AcknowledgeOnlyCondition = "AcknowledgeableConditionType";

        private const string AnalogSource = "Alarms.AnalogSource";
        private const int Normal = 50;
        private const int High = 80;
        private const int HighHigh = 95;

        private static readonly TimeSpan s_eventTimeout = TimeSpan.FromSeconds(60);
        private static readonly LocalizedText s_resetComment = new("en", string.Empty);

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

        /// <summary>
        /// Starts each test with normal, acknowledged conditions without branches.
        /// </summary>
        [SetUp]
        public async Task NormalizeConditionsAsync()
        {
            await WriteSourceAsync(Normal).ConfigureAwait(false);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            foreach (string type in new[] { ConfirmAlarm, AcknowledgeOnlyCondition })
            {
                NodeId condition = RequireCttAlarm(type);
                // The condition comes first: a method call on a branch changes the EventId of the condition too.
                foreach (ConditionEvent e in (await RefreshAsync(probe, condition).ConfigureAwait(false))
                    .Where(e => !e.Acked)
                    .OrderBy(e => !e.BranchId.IsNull))
                {
                    Assert.That(
                        await AcknowledgeAsync(Session, condition, e.EventId, s_resetComment).ConfigureAwait(false),
                        Is.EqualTo((StatusCode)StatusCodes.Good),
                        $"Acknowledge {type} {e}");
                }
                foreach (ConditionEvent e in (await RefreshAsync(probe, condition).ConfigureAwait(false))
                    .Where(e => e.Confirmed == false)
                    .OrderBy(e => !e.BranchId.IsNull))
                {
                    Assert.That(
                        await ConfirmAsync(Session, condition, e.EventId, s_resetComment).ConfigureAwait(false),
                        Is.EqualTo((StatusCode)StatusCodes.Good),
                        $"Confirm {type} {e}");
                }
            }
        }

        /// <summary>
        /// The current state of the condition is acknowledged while a previous state is not: the branch still
        /// exists, and it is reported without a change of its AckedState.
        /// </summary>
        [TestCase(ConfirmAlarm)]
        [TestCase(AcknowledgeOnlyCondition)]
        [Property("Compliance", "A & C Branch | 001")]
        public async Task AcknowledgeOfTheTrunkKeepsTheBranchUnacknowledgedAsync(string type)
        {
            NodeId condition = RequireCttAlarm(type);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            ConditionEvent branch = state.Branches[0];

            int mark = probe.Events(0).Count;
            Assert.That(
                await AcknowledgeAsync(Session, condition, state.Trunk.EventId, LocalizedText.Null)
                    .ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            ConditionEvent acked = await WaitForEventAsync(probe, condition, mark, e => e.BranchId.IsNull)
                .ConfigureAwait(false);
            Assert.That(acked.Acked, Is.True, "AckedState of the acknowledged condition");
            Assert.That(acked.Retain, Is.True, "The condition is retained while it has a branch.");

            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(refreshed.Single(e => e.BranchId.IsNull).Acked, Is.True);
            Assert.That(
                refreshed.Single(e => !e.BranchId.IsNull),
                Is.EqualTo(branch),
                "The branch is reported once, with the EventId and the state of its last event.");
            Assert.That(
                EventsOf(probe, condition, mark).Where(e => !e.BranchId.IsNull).Select(e => e.Acked),
                Is.All.False,
                "No event of the branch reports it as acknowledged.");
        }

        /// <summary>
        /// Acknowledge of the current state with a null comment keeps the comment of the condition; the branch
        /// still exists.
        /// </summary>
        [TestCase(ConfirmAlarm)]
        [TestCase(AcknowledgeOnlyCondition)]
        [Property("Compliance", "A & C Branch | 002")]
        public async Task AcknowledgeOfTheTrunkWithNullCommentKeepsTheCommentAsync(string type)
        {
            NodeId condition = RequireCttAlarm(type);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            NodeId branchId = state.Branches[0].BranchId;

            string comment = $"trunk {Guid.NewGuid()}";
            int mark = probe.Events(0).Count;
            await AddCommentAsync(condition, state.Trunk.EventId, comment).ConfigureAwait(false);
            ConditionEvent commented = await WaitForEventAsync(
                probe, condition, mark, e => e.BranchId.IsNull && e.Comment == comment).ConfigureAwait(false);
            Assert.That(commented.Acked, Is.False);

            mark = probe.Events(0).Count;
            Assert.That(
                await AcknowledgeAsync(Session, condition, commented.EventId, LocalizedText.Null)
                    .ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            ConditionEvent acked = await WaitForEventAsync(probe, condition, mark, e => e.BranchId.IsNull)
                .ConfigureAwait(false);
            Assert.That(acked.Acked, Is.True);
            Assert.That(acked.Comment, Is.EqualTo(comment));

            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            ConditionEvent branch = refreshed.Single(e => !e.BranchId.IsNull);
            Assert.That(branch.BranchId, Is.EqualTo(branchId));
            Assert.That(branch.Acked, Is.False);
            Assert.That(
                branch.Comment, Is.Not.EqualTo(comment), "The comment belongs to the current state (Part 9 §5.5.6).");
        }

        /// <summary>
        /// The same for the branch: it keeps its own comment, and it still exists until it is confirmed.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Branch | 002")]
        public async Task AcknowledgeOfABranchWithNullCommentKeepsTheCommentAsync()
        {
            NodeId condition = RequireCttAlarm(ConfirmAlarm);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);

            (ConditionEvent commented, string comment) =
                await CommentBranchAsync(probe, condition, state.Branches[0]).ConfigureAwait(false);

            ConditionEvent acked = await AcknowledgeBranchAsync(probe, condition, commented, LocalizedText.Null)
                .ConfigureAwait(false);
            Assert.That(acked.Comment, Is.EqualTo(comment));

            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(refreshed.Single(e => !e.BranchId.IsNull), Is.EqualTo(acked), "The branch still exists.");
        }

        /// <summary>
        /// Acknowledge of a branch that needs no confirmation reports the branch a last time, with Retain
        /// false, and removes it.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Branch | 003")]
        public async Task AcknowledgeOfABranchRemovesItAsync()
        {
            NodeId condition = RequireCttAlarm(AcknowledgeOnlyCondition);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            (ConditionEvent commented, _) =
                await CommentBranchAsync(probe, condition, state.Branches[0]).ConfigureAwait(false);

            ConditionEvent acked = await AcknowledgeBranchAsync(probe, condition, commented, s_resetComment)
                .ConfigureAwait(false);
            Assert.That(acked.Retain, Is.False, "Retain of the last event of the branch");
            Assert.That(acked.Comment, Is.Empty);

            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(refreshed.Select(e => e.BranchId.IsNull), Is.EqualTo(s_trunkOnly), "The branch is removed.");
        }

        /// <summary>
        /// Two Sessions receive the same events. The current state that one Session acknowledged is
        /// acknowledged for the other one too, and the branch is still there.
        /// </summary>
        [TestCase(ConfirmAlarm)]
        [TestCase(AcknowledgeOnlyCondition)]
        [Property("Compliance", "A & C Branch | 004")]
        public async Task SecondSessionCannotAcknowledgeTheTrunkAgainAsync(string type)
        {
            NodeId condition = RequireCttAlarm(type);
            await WithSecondSessionAsync(async (other, first, second) =>
            {
                BranchedState state = await CreateBranchesAsync(first, condition, 1).ConfigureAwait(false);
                await ExpectSameEventsAsync(second, condition, state).ConfigureAwait(false);

                int mark = second.Events(0).Count;
                Assert.That(
                    await AcknowledgeAsync(Session, condition, state.Trunk.EventId, LocalizedText.Null)
                        .ConfigureAwait(false),
                    Is.EqualTo((StatusCode)StatusCodes.Good));
                ConditionEvent acked = await WaitForEventAsync(second, condition, mark, e => e.BranchId.IsNull)
                    .ConfigureAwait(false);
                Assert.That(acked.Acked, Is.True, "The second Session receives the acknowledgement.");

                Assert.That(
                    await AcknowledgeAsync(other, condition, state.Trunk.EventId, LocalizedText.Null)
                        .ConfigureAwait(false),
                    Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked));

                ConditionEvent[] refreshed = await RefreshAsync(second, condition).ConfigureAwait(false);
                Assert.That(refreshed.Single(e => !e.BranchId.IsNull), Is.EqualTo(state.Branches[0]));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Two Sessions receive the same events. Each branch that one Session acknowledged is removed for both,
        /// and the other Session cannot acknowledge it again.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Branch | 005")]
        public async Task SecondSessionCannotAcknowledgeTheBranchesAgainAsync()
        {
            NodeId condition = RequireCttAlarm(AcknowledgeOnlyCondition);
            await WithSecondSessionAsync(async (other, first, second) =>
            {
                BranchedState state = await CreateBranchesAsync(first, condition, 3).ConfigureAwait(false);
                await ExpectSameEventsAsync(second, condition, state).ConfigureAwait(false);

                foreach (ConditionEvent branch in state.Branches)
                {
                    int mark = second.Events(0).Count;
                    Assert.That(
                        await AcknowledgeAsync(Session, condition, branch.EventId, LocalizedText.Null)
                            .ConfigureAwait(false),
                        Is.EqualTo((StatusCode)StatusCodes.Good));
                    ConditionEvent acked = await WaitForEventAsync(
                        second, condition, mark, e => e.BranchId == branch.BranchId).ConfigureAwait(false);
                    Assert.That(acked.Acked, Is.True, "The second Session receives the acknowledgement.");
                    Assert.That(acked.Retain, Is.False, "The branch is removed.");

                    Assert.That(
                        await AcknowledgeAsync(other, condition, branch.EventId, LocalizedText.Null)
                            .ConfigureAwait(false),
                        Is.EqualTo((StatusCode)StatusCodes.BadConditionBranchAlreadyAcked));
                }

                ConditionEvent[] refreshed = await RefreshAsync(second, condition).ConfigureAwait(false);
                Assert.That(refreshed.Select(e => e.BranchId.IsNull), Is.EqualTo(s_trunkOnly));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Acknowledge of a branch affects neither the current state of the condition nor the other branches.
        /// </summary>
        [TestCase(ConfirmAlarm)]
        [TestCase(AcknowledgeOnlyCondition)]
        [Property("Compliance", "A & C Branch | 006")]
        public async Task AcknowledgeOfABranchKeepsTheTrunkUnacknowledgedAsync(string type)
        {
            NodeId condition = RequireCttAlarm(type);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 3).ConfigureAwait(false);

            int mark = probe.Events(0).Count;
            for (int i = 0; i < state.Branches.Length; i++)
            {
                await AcknowledgeBranchAsync(probe, condition, state.Branches[i], LocalizedText.Null)
                    .ConfigureAwait(false);

                Assert.That(
                    await ReadStateBoolAsync(condition, BrowseNames.AckedState).ConfigureAwait(false), Is.False);
                ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
                Assert.That(refreshed.Single(e => e.BranchId.IsNull).Acked, Is.False);
                Assert.That(
                    refreshed.Where(e => !e.BranchId.IsNull && !e.Acked),
                    Is.EquivalentTo(state.Branches.Skip(i + 1)),
                    "The other branches are unchanged.");
            }
            Assert.That(
                EventsOf(probe, condition, mark).Where(e => e.BranchId.IsNull).Select(e => e.Acked),
                Is.All.False,
                "No event reports the current state as acknowledged.");
        }

        /// <summary>
        /// A branch that needs a confirmation is retained after Acknowledge, and removed by Confirm.
        /// </summary>
        [Test]
        [Property("Compliance", "A & C Branch | 007")]
        public async Task ConfirmOfABranchRemovesItAsync()
        {
            NodeId condition = RequireCttAlarm(ConfirmAlarm);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            (ConditionEvent commented, _) =
                await CommentBranchAsync(probe, condition, state.Branches[0]).ConfigureAwait(false);

            ConditionEvent acked = await AcknowledgeBranchAsync(probe, condition, commented, s_resetComment)
                .ConfigureAwait(false);
            Assert.That(acked.Retain, Is.True, "The branch still has to be confirmed.");
            Assert.That(acked.Confirmed, Is.False);

            int mark = probe.Events(0).Count;
            Assert.That(
                await ConfirmAsync(Session, condition, acked.EventId, LocalizedText.Null).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            ConditionEvent confirmed = await WaitForEventAsync(
                probe, condition, mark, e => e.BranchId == acked.BranchId).ConfigureAwait(false);
            Assert.That(confirmed.Confirmed, Is.True);
            Assert.That(confirmed.Acked, Is.True);
            Assert.That(confirmed.Retain, Is.False, "Retain of the last event of the branch");
            Assert.That(confirmed.Comment, Is.Empty);

            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(refreshed.Select(e => e.BranchId.IsNull), Is.EqualTo(s_trunkOnly), "The branch is removed.");
        }

        /// <summary>
        /// Only an unacknowledged state is kept as a branch (Part 9 §4.4), and a condition that is no longer of
        /// interest itself stays retained as long as it has a branch (§5.5.2).
        /// </summary>
        [Test]
        public async Task ConditionIsRetainedUntilItsLastBranchIsAcknowledgedAsync()
        {
            NodeId condition = RequireCttAlarm(AcknowledgeOnlyCondition);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            Assert.That(
                await AcknowledgeAsync(Session, condition, state.Trunk.EventId, LocalizedText.Null)
                    .ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));

            int mark = probe.Events(0).Count;
            await WriteSourceAsync(Normal).ConfigureAwait(false);
            ConditionEvent normal = await WaitForEventAsync(
                probe, condition, mark, e => e.BranchId.IsNull && e.Severity != state.Trunk.Severity)
                .ConfigureAwait(false);
            Assert.That(normal.Retain, Is.True, "The condition has a branch.");
            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(
                refreshed.Where(e => !e.BranchId.IsNull),
                Is.EqualTo(state.Branches),
                "The acknowledged state did not become a branch.");

            mark = probe.Events(0).Count;
            await AcknowledgeBranchAsync(probe, condition, state.Branches[0], LocalizedText.Null)
                .ConfigureAwait(false);
            ConditionEvent last = await WaitForEventAsync(probe, condition, mark, e => e.BranchId.IsNull)
                .ConfigureAwait(false);
            Assert.That(last.Retain, Is.False, "The last branch is acknowledged.");
            Assert.That(await RefreshAsync(probe, condition).ConfigureAwait(false), Is.Empty);
        }

        /// <summary>
        /// The EventId of the state that ended identifies the branch that keeps this state (Part 9 §5.7.3).
        /// </summary>
        [TestCase(ConfirmAlarm)]
        [TestCase(AcknowledgeOnlyCondition)]
        public async Task EventIdOfTheEndedStateAcknowledgesTheBranchAsync(string type)
        {
            NodeId condition = RequireCttAlarm(type);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            ConditionEvent ended = EventsOf(probe, condition, 0)
                .First(e => e.BranchId.IsNull && e.Severity == state.Trunk.Severity);
            Assert.That(ended.EventId, Is.Not.EqualTo(state.Trunk.EventId));

            await AcknowledgeBranchAsync(
                probe, condition, state.Branches[0] with { EventId = ended.EventId }, LocalizedText.Null)
                .ConfigureAwait(false);
            Assert.That(await ReadStateBoolAsync(condition, BrowseNames.AckedState).ConfigureAwait(false), Is.False);
        }

        /// <summary>
        /// The EventId of the normal state between two active states does not acknowledge the branch of the
        /// second active state.
        /// </summary>
        [TestCase(ConfirmAlarm)]
        [TestCase(AcknowledgeOnlyCondition)]
        public async Task EventIdOfTheNormalStateDoesNotAcknowledgeTheNextBranchAsync(string type)
        {
            NodeId condition = RequireCttAlarm(type);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 2).ConfigureAwait(false);
            ConditionEvent normal = EventsOf(probe, condition, 0)
                .First(e => e.BranchId.IsNull && e.Severity != state.Trunk.Severity);

            Assert.That(
                await AcknowledgeAsync(Session, condition, normal.EventId, LocalizedText.Null).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.BadEventIdUnknown));

            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(
                refreshed.Where(e => !e.BranchId.IsNull).Select(e => e.BranchId),
                Is.EquivalentTo(state.Branches.Select(e => e.BranchId)));
            Assert.That(refreshed.Select(e => e.Acked), Is.All.False);
        }

        /// <summary>
        /// A state that ended while the condition was disabled has no branch, and its EventId does not
        /// acknowledge the branch of the next state.
        /// </summary>
        [TestCase(ConfirmAlarm)]
        [TestCase(AcknowledgeOnlyCondition)]
        public async Task EventIdOfAStateThatEndedWhileDisabledDoesNotAcknowledgeTheNextBranchAsync(string type)
        {
            NodeId condition = RequireCttAlarm(type);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            int mark = probe.Events(0).Count;
            await WriteSourceAsync(High).ConfigureAwait(false);
            ConditionEvent high = await WaitForEventAsync(probe, condition, mark, e => !e.Acked).ConfigureAwait(false);

            CallMethodResult disabled = await CallMethodOnAlarmAsync(condition, MethodIds.ConditionType_Disable)
                .ConfigureAwait(false);
            Assert.That(disabled.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            try
            {
                await WriteSourceAsync(HighHigh).ConfigureAwait(false);
            }
            finally
            {
                await CallMethodOnAlarmAsync(condition, MethodIds.ConditionType_Enable).ConfigureAwait(false);
            }
            mark = probe.Events(0).Count;
            await WriteSourceAsync(Normal).ConfigureAwait(false);
            ConditionEvent branch = await WaitForEventAsync(probe, condition, mark, e => !e.BranchId.IsNull)
                .ConfigureAwait(false);
            Assert.That(branch.Severity, Is.GreaterThan(high.Severity));

            Assert.That(
                await AcknowledgeAsync(Session, condition, high.EventId, LocalizedText.Null).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.BadEventIdUnknown));
            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(refreshed.Single(e => !e.BranchId.IsNull).Acked, Is.False);
        }

        /// <summary>
        /// An EventId of a branch still identifies the branch after a comment caused a new event.
        /// </summary>
        [TestCase(ConfirmAlarm)]
        [TestCase(AcknowledgeOnlyCondition)]
        public async Task SupersededEventIdAcknowledgesTheBranchAsync(string type)
        {
            NodeId condition = RequireCttAlarm(type);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            await CommentBranchAsync(probe, condition, state.Branches[0]).ConfigureAwait(false);

            await AcknowledgeBranchAsync(probe, condition, state.Branches[0], LocalizedText.Null)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// A state that is acknowledged but not confirmed becomes a branch, which can still be confirmed.
        /// </summary>
        [Test]
        public async Task StateThatNeedsAConfirmationBecomesABranchAsync()
        {
            NodeId condition = RequireCttAlarm(ConfirmAlarm);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            int mark = probe.Events(0).Count;
            await WriteSourceAsync(HighHigh).ConfigureAwait(false);
            ConditionEvent active = await WaitForEventAsync(probe, condition, mark, e => e.HighHigh == true)
                .ConfigureAwait(false);
            mark = probe.Events(0).Count;
            Assert.That(
                await AcknowledgeAsync(Session, condition, active.EventId, LocalizedText.Null).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            ConditionEvent acked = await WaitForEventAsync(probe, condition, mark, e => e.Acked)
                .ConfigureAwait(false);
            Assert.That(acked.Confirmed, Is.False);

            mark = probe.Events(0).Count;
            await WriteSourceAsync(High).ConfigureAwait(false);
            ConditionEvent branch = await WaitForEventAsync(probe, condition, mark, e => !e.BranchId.IsNull)
                .ConfigureAwait(false);
            Assert.That(branch with { EventId = acked.EventId, BranchId = acked.BranchId }, Is.EqualTo(acked));

            mark = probe.Events(0).Count;
            Assert.That(
                await ConfirmAsync(Session, condition, acked.EventId, LocalizedText.Null).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            ConditionEvent confirmed = await WaitForEventAsync(
                probe, condition, mark, e => e.BranchId == branch.BranchId).ConfigureAwait(false);
            Assert.That(confirmed.Confirmed, Is.True);
            Assert.That(confirmed.Retain, Is.False, "The branch is removed.");
            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(refreshed.Select(e => e.BranchId.IsNull), Is.EqualTo(s_trunkOnly));
            Assert.That(refreshed[0].Acked, Is.False, "The current state is a new one.");
        }

        /// <summary>
        /// ConditionRefresh does not report the branches of a disabled condition, which are not retained
        /// (Part 9 §5.5.2).
        /// </summary>
        [Test]
        public async Task RefreshOmitsTheBranchesOfADisabledConditionAsync()
        {
            NodeId condition = RequireCttAlarm(AcknowledgeOnlyCondition);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            CallMethodResult disabled = await CallMethodOnAlarmAsync(condition, MethodIds.ConditionType_Disable)
                .ConfigureAwait(false);
            try
            {
                Assert.That(disabled.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(await RefreshAsync(probe, condition).ConfigureAwait(false), Is.Empty);
            }
            finally
            {
                await CallMethodOnAlarmAsync(condition, MethodIds.ConditionType_Enable).ConfigureAwait(false);
            }
            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            Assert.That(
                refreshed.Single(e => !e.BranchId.IsNull).BranchId, Is.EqualTo(state.Branches[0].BranchId));
        }

        /// <summary>
        /// The End method of the sample removes the branches: each is reported a last time with Retain false,
        /// and so is the condition that only a branch retained (Part 9 §5.5.2).
        /// </summary>
        [Test]
        public async Task EndReportsTheRemovalOfTheBranchesAsync()
        {
            NodeId condition = RequireCttAlarm(AcknowledgeOnlyCondition);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            await AcknowledgeAsync(Session, condition, state.Trunk.EventId, LocalizedText.Null).ConfigureAwait(false);
            int mark = probe.Events(0).Count;
            await WriteSourceAsync(Normal).ConfigureAwait(false);
            ConditionEvent normal = await WaitForEventAsync(
                probe, condition, mark, e => e.BranchId.IsNull && e.Severity != state.Trunk.Severity)
                .ConfigureAwait(false);
            Assert.That(normal.Retain, Is.True, "The condition has a branch.");

            await CallAlarmsFolderMethodAsync("Alarms.End").ConfigureAwait(false);
            await WaitForEventAsync(
                probe, condition, mark, e => e.BranchId == state.Branches[0].BranchId && !e.Retain)
                .ConfigureAwait(false);
            await WaitForEventAsync(probe, condition, mark, e => e.BranchId.IsNull && !e.Retain)
                .ConfigureAwait(false);
            Assert.That(await RefreshAsync(probe, condition).ConfigureAwait(false), Is.Empty);
        }

        /// <summary>
        /// The reset of the source that follows End does not turn an active, unacknowledged state into a branch.
        /// </summary>
        [Test]
        public async Task EndOfAnActiveConditionLeavesNoBranchAsync()
        {
            NodeId condition = RequireCttAlarm(AcknowledgeOnlyCondition);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            int mark = probe.Events(0).Count;

            // The simulation leaves out the reset if it has set the source within its last interval.
            bool isReset = false;
            for (int attempt = 0; attempt < 10 && !isReset; attempt++)
            {
                await CallAlarmsFolderMethodAsync("Alarms.End").ConfigureAwait(false);
                isReset = await probe.WaitForAsync(
                    p => EventsOf(p, condition, mark)
                        .Any(e => e.BranchId.IsNull && e.Severity != state.Trunk.Severity),
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            Assert.That(isReset, Is.True, "The source was not reset.");
            Assert.That(
                (await RefreshAsync(probe, condition).ConfigureAwait(false)).Where(e => !e.BranchId.IsNull),
                Is.Empty);
        }

        /// <summary>
        /// The sample keeps the 10 newest branches of a condition. An older one is reported a last time with
        /// Retain false.
        /// </summary>
        [Test]
        public async Task OldestBranchIsRemovedWhenThereAreTooManyAsync()
        {
            const int maxBranches = 10;
            NodeId condition = RequireCttAlarm(AcknowledgeOnlyCondition);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, maxBranches).ConfigureAwait(false);

            int mark = probe.Events(0).Count;
            await WriteSourceAsync(Normal).ConfigureAwait(false);
            ConditionEvent removed = await WaitForEventAsync(
                probe, condition, mark, e => !e.BranchId.IsNull && !e.Retain).ConfigureAwait(false);
            Assert.That(removed.BranchId, Is.EqualTo(state.Branches[0].BranchId));

            ConditionEvent[] refreshed = await RefreshAsync(probe, condition).ConfigureAwait(false);
            NodeId[] branches = [.. refreshed.Where(e => !e.BranchId.IsNull).Select(e => e.BranchId)];
            Assert.That(branches, Has.Length.EqualTo(maxBranches));
            Assert.That(state.Branches.Skip(1).Select(e => e.BranchId), Is.SubsetOf(branches));
        }

        /// <summary>
        /// An alarm that is inactive, acknowledged, confirmed and no longer latched stays retained until its
        /// last branch is confirmed (Part 9 §5.5.2), also when the end of a timed shelving evaluates it again.
        /// </summary>
        [Test]
        public async Task ResetAlarmIsRetainedUntilItsLastBranchIsConfirmedAsync()
        {
            NodeId condition = RequireCttAlarm(ConfirmAlarm);
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            BranchedState state = await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);
            int mark = probe.Events(0).Count;
            Assert.That(
                await AcknowledgeAsync(Session, condition, state.Trunk.EventId, LocalizedText.Null)
                    .ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            ConditionEvent acked = await WaitForEventAsync(probe, condition, mark, e => e.BranchId.IsNull)
                .ConfigureAwait(false);
            Assert.That(
                await ConfirmAsync(Session, condition, acked.EventId, LocalizedText.Null).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            await WriteSourceAsync(Normal).ConfigureAwait(false);

            mark = probe.Events(0).Count;
            NodeId reset = await FindInstanceMethodAsync(condition, BrowseNames.Reset).ConfigureAwait(false);
            CallMethodResult result = await CallMethodOnAlarmAsync(condition, reset).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "Reset");
            Assert.That(
                await ReadStateBoolAsync(condition, BrowseNames.LatchedState).ConfigureAwait(false), Is.False);

            result = await CallMethodOnAlarmAsync(
                condition, MethodIds.ShelvedStateMachineType_TimedShelve, new Variant(100.0)).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "TimedShelve");

            // The events of Reset, of the start of the shelving and of its end.
            await probe.WaitForAsync(p => IsUnshelved(EventsOf(p, condition, mark)), s_eventTimeout)
                .ConfigureAwait(false);
            ConditionEvent[] events = EventsOf(probe, condition, mark);
            Assert.That(IsUnshelved(events), Is.True, string.Join(Environment.NewLine, events.AsEnumerable()));
            Assert.That(events.Select(e => e.Retain), Is.All.True, "The alarm has a branch.");

            static bool IsUnshelved(ConditionEvent[] events)
            {
                return events.SkipWhile(e => e.Shelved != true).Any(e => e.Shelved == false);
            }

            ConditionEvent branch = await AcknowledgeBranchAsync(
                probe, condition, state.Branches[0], LocalizedText.Null).ConfigureAwait(false);
            Assert.That(
                await ConfirmAsync(Session, condition, branch.EventId, LocalizedText.Null).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(await RefreshAsync(probe, condition).ConfigureAwait(false), Is.Empty);
        }

        /// <summary>
        /// The end of a timed shelving waits for a condition method that runs, so it cannot change the state
        /// between a write to the source and the branch that keeps the previous state.
        /// </summary>
        [Test]
        public async Task TimedUnshelveWaitsForARunningConditionMethodAsync()
        {
            NodeId condition = RequireCttAlarm(ConfirmAlarm);
            var alarm = (AlarmConditionState)(await ReferenceServer.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(condition).ConfigureAwait(false))!;

            // The test calls the handler itself, once the timer has ended the shelving period.
            AlarmConditionTimedUnshelveEventHandler onTimedUnshelve = alarm.OnTimedUnshelve;
            var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            alarm.OnTimedUnshelve = (_, _) =>
            {
                expired.TrySetResult(true);
                return ServiceResult.Good;
            };
            try
            {
                CallMethodResult result = await CallMethodOnAlarmAsync(
                    condition, MethodIds.ShelvedStateMachineType_TimedShelve, new Variant(50.0)).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "TimedShelve");
                Assert.That(
                    await Task.WhenAny(expired.Task, Task.Delay(s_eventTimeout)).ConfigureAwait(false),
                    Is.SameAs(expired.Task),
                    "The shelving period ends.");
            }
            finally
            {
                alarm.OnTimedUnshelve = onTimedUnshelve;
            }

            ConditionAddCommentEventHandler onAddComment = alarm.OnAddComment!;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            alarm.OnAddComment = (context, target, eventId, comment) =>
            {
                entered.Set();
                release.Wait(s_eventTimeout);
                return onAddComment(context, target, eventId, comment);
            };
            try
            {
                Task<CallMethodResult> call = CallMethodOnAlarmAsync(
                    condition,
                    MethodIds.ConditionType_AddComment,
                    new Variant(alarm.EventId!.Value),
                    new Variant(s_resetComment));
                Assert.That(entered.Wait(s_eventTimeout), Is.True, "AddComment runs.");

                Task unshelve = Task.Run(() => onTimedUnshelve(
                    ReferenceServer.CurrentInstance.DefaultSystemContext, alarm));
                await Task.WhenAny(unshelve, Task.Delay(500)).ConfigureAwait(false);
                bool waited = !unshelve.IsCompleted;
                release.Set();
                await unshelve.ConfigureAwait(false);

                Assert.That(waited, Is.True, "The unshelve waits for AddComment.");
                Assert.That((await call.ConfigureAwait(false)).StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(
                    alarm.ShelvingState!.CurrentState!.Id!.Value,
                    Is.EqualTo(ObjectIds.ShelvedStateMachineType_Unshelved));
            }
            finally
            {
                release.Set();
                alarm.OnAddComment = onAddComment;
            }
        }

        /// <summary>
        /// A refresh waits for a change of the conditions that is in progress, so it cannot report a new
        /// branch and the condition with the same EventId.
        /// </summary>
        [Test]
        public async Task RefreshWaitsForARunningConditionMethodAsync()
        {
            NodeId condition = RequireCttAlarm(AcknowledgeOnlyCondition);
            var alarm = (ConditionState)(await ReferenceServer.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(condition).ConfigureAwait(false))!;
            await using AlarmsAndConditionsEventProbe probe = await CreateProbeAsync(Session).ConfigureAwait(false);
            await CreateBranchesAsync(probe, condition, 1).ConfigureAwait(false);

            ConditionAddCommentEventHandler onAddComment = alarm.OnAddComment!;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            alarm.OnAddComment = (_, _, _, _) =>
            {
                entered.Set();
                release.Wait(s_eventTimeout);
                return StatusCodes.BadInvalidState; // reports no event, so all events are those of the refresh.
            };
            try
            {
                Task<CallMethodResult> call = CallMethodOnAlarmAsync(
                    condition,
                    MethodIds.ConditionType_AddComment,
                    new Variant(alarm.EventId!.Value),
                    new Variant(s_resetComment));
                Assert.That(entered.Wait(s_eventTimeout), Is.True, "AddComment runs.");

                Task<ConditionEvent[]> refresh = RefreshAsync(probe, condition);
                await Task.WhenAny(refresh, Task.Delay(2000)).ConfigureAwait(false);
                bool waited = !refresh.IsCompleted;
                release.Set();
                ConditionEvent[] refreshed = await refresh.ConfigureAwait(false);

                Assert.That(waited, Is.True, "The refresh waits for AddComment.");
                Assert.That(refreshed, Has.Length.EqualTo(2), "The condition and its branch");
                Assert.That(
                    (await call.ConfigureAwait(false)).StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            }
            finally
            {
                release.Set();
                alarm.OnAddComment = onAddComment;
            }
        }

        /// <summary>
        /// A timer that expired for an earlier shelving period does not unshelve an alarm that a client
        /// shelved again in the meantime.
        /// </summary>
        [Test]
        public async Task TimerOfAnEarlierPeriodDoesNotUnshelveTheAlarmAsync()
        {
            NodeId condition = RequireCttAlarm(ConfirmAlarm);
            var alarm = (AlarmConditionState)(await ReferenceServer.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(condition).ConfigureAwait(false))!;
            CallMethodResult result = await CallMethodOnAlarmAsync(
                condition, MethodIds.ShelvedStateMachineType_TimedShelve, new Variant(300000.0)).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "TimedShelve");
            try
            {
                alarm.OnTimedUnshelve(ReferenceServer.CurrentInstance.DefaultSystemContext, alarm);

                Assert.That(
                    alarm.ShelvingState!.CurrentState!.Id!.Value,
                    Is.EqualTo(ObjectIds.ShelvedStateMachineType_TimedShelved));
            }
            finally
            {
                result = await CallMethodOnAlarmAsync(
                    condition, MethodIds.ShelvedStateMachineType_Unshelve).ConfigureAwait(false);
            }
            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "Unshelve");
        }

        // ---------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------

        /// <summary>
        /// Activates the condition once more than the number of branches, without an acknowledgement. Each
        /// earlier active state becomes a branch; the last one is the current state.
        /// </summary>
        private async Task<BranchedState> CreateBranchesAsync(
            AlarmsAndConditionsEventProbe probe, NodeId condition, int count)
        {
            int mark = probe.Events(0).Count;
            for (int i = 0; i < count; i++)
            {
                await WriteSourceAsync(HighHigh).ConfigureAwait(false);
                await WriteSourceAsync(Normal).ConfigureAwait(false);
            }
            await WriteSourceAsync(HighHigh).ConfigureAwait(false);

            // The current state changes 2 * count + 1 times, and each branch has an initial event.
            int expected = (3 * count) + 1;
            await probe.WaitForAsync(p => EventsOf(p, condition, mark).Length >= expected, s_eventTimeout)
                .ConfigureAwait(false);
            ConditionEvent[] events = EventsOf(probe, condition, mark);
            string received = string.Join(Environment.NewLine, events.AsEnumerable());
            Assert.That(events, Has.Length.EqualTo(expected), received);

            ConditionEvent trunk = events.Last(e => e.BranchId.IsNull);
            Assert.That(trunk.Acked, Is.False, "AckedState of the current state");
            Assert.That(trunk.Retain, Is.True, "Retain of the current state");

            ConditionEvent[] branches = [.. events.Where(e => !e.BranchId.IsNull)];
            Assert.That(branches.Select(e => e.BranchId).Distinct().Count(), Is.EqualTo(count), received);
            Assert.That(events.Select(e => e.EventId).Distinct().Count(), Is.EqualTo(expected), received);
            foreach (ConditionEvent branch in branches)
            {
                Assert.That(branch.Acked, Is.False, "AckedState of the branch");
                Assert.That(branch.Retain, Is.True, "Retain of the branch");

                // The branch is the active state that ended, not the state that followed it.
                Assert.That(branch.Severity, Is.EqualTo(trunk.Severity), received);
                Assert.That(branch.Active, Is.EqualTo(trunk.Active), received);
                Assert.That(branch.HighHigh, Is.EqualTo(trunk.HighHigh), received);
            }
            return new BranchedState(trunk, branches);
        }

        /// <summary>
        /// Adds a comment to the branch, and returns the resulting event of the branch.
        /// </summary>
        private async Task<(ConditionEvent Event, string Comment)> CommentBranchAsync(
            AlarmsAndConditionsEventProbe probe, NodeId condition, ConditionEvent branch)
        {
            string comment = $"branch {Guid.NewGuid()}";
            int mark = probe.Events(0).Count;
            await AddCommentAsync(condition, branch.EventId, comment).ConfigureAwait(false);
            ConditionEvent commented = await WaitForEventAsync(
                probe, condition, mark, e => e.BranchId == branch.BranchId).ConfigureAwait(false);
            Assert.That(commented.Comment, Is.EqualTo(comment));
            Assert.That(commented.Acked, Is.False);
            return (commented, comment);
        }

        /// <summary>
        /// Acknowledges the branch, and returns the resulting event of the branch.
        /// </summary>
        private async Task<ConditionEvent> AcknowledgeBranchAsync(
            AlarmsAndConditionsEventProbe probe, NodeId condition, ConditionEvent branch, LocalizedText comment)
        {
            int mark = probe.Events(0).Count;
            Assert.That(
                await AcknowledgeAsync(Session, condition, branch.EventId, comment).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good));
            ConditionEvent acked = await WaitForEventAsync(
                probe, condition, mark, e => e.BranchId == branch.BranchId).ConfigureAwait(false);
            Assert.That(acked.Acked, Is.True, "AckedState of the acknowledged branch");
            return acked;
        }

        /// <summary>
        /// Runs the test with an event probe in the shared Session and one in a second Session.
        /// </summary>
        private async Task WithSecondSessionAsync(
            Func<ISession, AlarmsAndConditionsEventProbe, AlarmsAndConditionsEventProbe, Task> test)
        {
            ISession other = await OpenAuxSessionAsync().ConfigureAwait(false);
            try
            {
                await using AlarmsAndConditionsEventProbe first = await CreateProbeAsync(Session)
                    .ConfigureAwait(false);
                await using AlarmsAndConditionsEventProbe second = await CreateProbeAsync(other)
                    .ConfigureAwait(false);
                await test(other, first, second).ConfigureAwait(false);
            }
            finally
            {
                await other.CloseAsync(2000, true, CancellationToken.None).ConfigureAwait(false);
                other.Dispose();
            }
        }

        /// <summary>
        /// The probe of another Session receives the same events, with the same EventIds.
        /// </summary>
        private static async Task ExpectSameEventsAsync(
            AlarmsAndConditionsEventProbe probe, NodeId condition, BranchedState state)
        {
            ConditionEvent[] expected = [.. state.Branches, state.Trunk];
            Assert.That(
                await probe.WaitForAsync(
                    p => !expected.Except(EventsOf(p, condition, 0)).Any(), s_eventTimeout).ConfigureAwait(false),
                Is.True,
                "Both Sessions receive the same events.");
        }

        private static Task<AlarmsAndConditionsEventProbe> CreateProbeAsync(ISession session)
        {
            return AlarmsAndConditionsEventProbe.CreateAsync(
                session,
                new EventFilter
                {
                    SelectClauses =
                    [
                        AlarmsAndConditionsEventProbe.SelectConditionId(),
                        AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventId),
                        AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.EventType),
                        AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.BaseEventType, BrowseNames.Severity),
                        AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.ConditionType, BrowseNames.BranchId),
                        AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.ConditionType, BrowseNames.Retain),
                        AlarmsAndConditionsEventProbe.Select(ObjectTypeIds.ConditionType, BrowseNames.Comment),
                        AlarmsAndConditionsEventProbe.Select(
                            ObjectTypeIds.AcknowledgeableConditionType, BrowseNames.AckedState, BrowseNames.Id),
                        AlarmsAndConditionsEventProbe.Select(
                            ObjectTypeIds.AcknowledgeableConditionType, BrowseNames.ConfirmedState, BrowseNames.Id),
                        AlarmsAndConditionsEventProbe.Select(
                            ObjectTypeIds.AlarmConditionType, BrowseNames.ActiveState, BrowseNames.Id),
                        AlarmsAndConditionsEventProbe.Select(
                            ObjectTypeIds.NonExclusiveLimitAlarmType, BrowseNames.HighHighState, BrowseNames.Id),
                        AlarmsAndConditionsEventProbe.Select(
                            ObjectTypeIds.AlarmConditionType,
                            BrowseNames.ShelvingState,
                            BrowseNames.CurrentState,
                            BrowseNames.Id)
                    ],
                    WhereClause = new ContentFilter()
                });
        }

        /// <summary>
        /// The events of the condition and its branches after <paramref name="mark"/>.
        /// </summary>
        private static ConditionEvent[] EventsOf(AlarmsAndConditionsEventProbe probe, NodeId condition, int mark)
        {
            return
            [
                .. probe.Events(0)
                    .Skip(mark)
                    .Where(e => e[0].TryGetValue(out NodeId id) && id == condition)
                    .Select(ToConditionEvent)
            ];
        }

        private static ConditionEvent ToConditionEvent(ArrayOf<Variant> e)
        {
            Assert.That(e[1].TryGetValue(out ByteString eventId), Is.True, "EventId");
            Assert.That(e[3].TryGetValue(out ushort severity), Is.True, "Severity");
            Assert.That(e[5].TryGetValue(out bool retain), Is.True, "Retain");
            Assert.That(e[7].TryGetValue(out bool acked), Is.True, "AckedState/Id");
            return new ConditionEvent(
                eventId,
                e[4].TryGetValue(out NodeId branchId) ? branchId : NodeId.Null,
                severity,
                retain,
                e[6].TryGetValue(out LocalizedText comment) ? comment.Text ?? string.Empty : string.Empty,
                acked,
                e[8].TryGetValue(out bool confirmed) ? confirmed : null,
                e[9].TryGetValue(out bool active) ? active : null,
                e[10].TryGetValue(out bool highHigh) ? highHigh : null,
                e[11].TryGetValue(out NodeId shelving) && !shelving.IsNull
                    ? shelving != ObjectIds.ShelvedStateMachineType_Unshelved
                    : null);
        }

        private static async Task<ConditionEvent> WaitForEventAsync(
            AlarmsAndConditionsEventProbe probe, NodeId condition, int mark, Func<ConditionEvent, bool> predicate)
        {
            await probe.WaitForAsync(p => EventsOf(p, condition, mark).Any(predicate), s_eventTimeout)
                .ConfigureAwait(false);
            ConditionEvent[] events = EventsOf(probe, condition, mark);
            Assert.That(
                events.Any(predicate), Is.True, "Received: " + string.Join(Environment.NewLine, events.AsEnumerable()));
            return events.First(predicate);
        }

        /// <summary>
        /// Calls ConditionRefresh and returns the events of the condition up to RefreshEnd. No other events
        /// occur meanwhile, because the source does not change.
        /// </summary>
        private static async Task<ConditionEvent[]> RefreshAsync(
            AlarmsAndConditionsEventProbe probe, NodeId condition)
        {
            static bool IsOfType(ArrayOf<Variant> e, NodeId type)
            {
                return e[2].TryGetValue(out NodeId id) && id == type;
            }

            int mark = probe.Events(0).Count;
            Assert.That(StatusCode.IsGood(await probe.ConditionRefreshAsync().ConfigureAwait(false)), Is.True);
            Assert.That(
                await probe.WaitForAsync(
                    p => p.Events(0).Skip(mark).Any(e => IsOfType(e, ObjectTypeIds.RefreshEndEventType)),
                    s_eventTimeout).ConfigureAwait(false),
                Is.True,
                "RefreshEndEvent");

            // Other events can arrive before and after those of the refresh (Part 9 §4.5).
            ConditionEvent[] refreshed =
            [
                .. probe.Events(0)
                    .Skip(mark)
                    .SkipWhile(e => !IsOfType(e, ObjectTypeIds.RefreshStartEventType))
                    .TakeWhile(e => !IsOfType(e, ObjectTypeIds.RefreshEndEventType))
                    .Where(e => e[0].TryGetValue(out NodeId id) && id == condition)
                    .Select(ToConditionEvent)
            ];
            Assert.That(refreshed.Select(e => e.EventId), Is.Unique, "The refresh reports each event once.");
            return refreshed;
        }

        private Task<StatusCode> AcknowledgeAsync(
            ISession session, NodeId condition, ByteString eventId, LocalizedText comment)
        {
            return CallWithEventIdAsync(
                session, condition, MethodIds.AcknowledgeableConditionType_Acknowledge, eventId, comment);
        }

        private Task<StatusCode> ConfirmAsync(
            ISession session, NodeId condition, ByteString eventId, LocalizedText comment)
        {
            return CallWithEventIdAsync(
                session, condition, MethodIds.AcknowledgeableConditionType_Confirm, eventId, comment);
        }

        private async Task AddCommentAsync(NodeId condition, ByteString eventId, string comment)
        {
            Assert.That(
                await CallWithEventIdAsync(
                    Session,
                    condition,
                    MethodIds.ConditionType_AddComment,
                    eventId,
                    new LocalizedText("en", comment)).ConfigureAwait(false),
                Is.EqualTo((StatusCode)StatusCodes.Good),
                "AddComment");
        }

        private static async Task<StatusCode> CallWithEventIdAsync(
            ISession session, NodeId condition, NodeId method, ByteString eventId, LocalizedText comment)
        {
            CallMethodResult result = await CallMethodOnSessionAsync(
                session, condition, method, new Variant(eventId), new Variant(comment)).ConfigureAwait(false);
            return result.StatusCode;
        }

        private async Task WriteSourceAsync(int value)
        {
            WriteResponse response = await Session.WriteAsync(
                null,
                new[]
                {
                    new WriteValue
                    {
                        NodeId = new NodeId(AnalogSource, AlarmsFolderId.NamespaceIndex),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(value))
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0]), Is.True, $"Write {value}: {response.Results[0]}");
        }

        private static readonly bool[] s_trunkOnly = [true];

        /// <summary>
        /// The fields of an event of a condition. Fields that the condition does not have are null.
        /// </summary>
        private sealed record ConditionEvent(
            ByteString EventId,
            NodeId BranchId,
            ushort Severity,
            bool Retain,
            string Comment,
            bool Acked,
            bool? Confirmed,
            bool? Active,
            bool? HighHigh,
            bool? Shelved);

        /// <summary>
        /// The last event of the current state, and the initial events of the branches.
        /// </summary>
        private sealed record BranchedState(ConditionEvent Trunk, ConditionEvent[] Branches);
    }
}
