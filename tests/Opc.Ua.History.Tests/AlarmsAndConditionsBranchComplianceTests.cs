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
    /// The StartBranch method of the sample turns branching on; the fixture then stops the simulation, and
    /// the tests create the branches by writing the source of the alarms.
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
        private const int HighHigh = 95;

        private static readonly TimeSpan s_eventTimeout = TimeSpan.FromSeconds(60);
        private static readonly LocalizedText s_resetComment = new("en", string.Empty);

        [OneTimeSetUp]
        public async Task StartBranchingAsync()
        {
            if (AlarmsFolderId.IsNull)
            {
                Assert.Ignore("Server does not expose the Alarms folder.");
            }
            await CallAlarmsFolderMethodAsync("Alarms.StartBranch", new Variant(uint.MaxValue)).ConfigureAwait(false);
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
                foreach (ConditionEvent e in await RefreshAsync(probe, condition).ConfigureAwait(false))
                {
                    if (!e.Acked)
                    {
                        await AcknowledgeAsync(Session, condition, e.EventId, s_resetComment).ConfigureAwait(false);
                    }
                }
                foreach (ConditionEvent e in await RefreshAsync(probe, condition).ConfigureAwait(false))
                {
                    if (e.Confirmed == false)
                    {
                        await ConfirmAsync(Session, condition, e.EventId, s_resetComment).ConfigureAwait(false);
                    }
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
                            ObjectTypeIds.NonExclusiveLimitAlarmType, BrowseNames.HighHighState, BrowseNames.Id)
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
                e[10].TryGetValue(out bool highHigh) ? highHigh : null);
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

            // Events that were queued before the refresh are not part of it.
            int start = probe.Events(0)
                .Select((e, i) => (Event: e, Index: i))
                .Last(x => IsOfType(x.Event, ObjectTypeIds.RefreshStartEventType)).Index;
            return EventsOf(probe, condition, start);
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
            bool? HighHigh);

        /// <summary>
        /// The last event of the current state, and the initial events of the branches.
        /// </summary>
        private sealed record BranchedState(ConditionEvent Trunk, ConditionEvent[] Branches);
    }
}
