// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET10_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.Subscriptions;
using Opc.Ua.Client.Subscriptions.Streaming;
using Opc.Ua.Configuration;
using Opc.Ua.Robotics.Client.Intent;
using Opc.Ua.Robotics.Server;
using Opc.Ua.Robotics.Server.Builders;
using Opc.Ua.RobotIntent;
using Opc.Ua.RobotIntent.Server;
using Opc.Ua.Server.Hosting;
using ClientMissionUpdateOutcome = Opc.Ua.Robotics.Client.Intent.MissionUpdateOutcome;

namespace Opc.Ua.Robotics.Tests
{
    /// <summary>
    /// Exercises mission discovery over a hosted OPC UA server and a real client Session.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public sealed class IntentMissionHostedClientTests
    {
        [Test]
        public async Task HostedMissionIsListedWhileActiveAndAfterTerminalCompletion()
        {
            await using var fixture = new HostedMissionFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            await using HostedMissionClient client = await fixture.ConnectAsync().ConfigureAwait(false);
            RobotIntentClient discovery = new(client.Session, fixture.Telemetry, client.Streaming);
            ArrayOf<RobotIntentNodeLookupEntry> controllers = await discovery
                .DiscoverControllersAsync()
                .ConfigureAwait(false);
            Assert.That(controllers, Has.Count.EqualTo(1));
            RobotIntentControllerClient controller = discovery.Controller(controllers[0].NodeId);
            await using CommandAuthorityLease authority = await controller.RequireAuthorityAsync()
                .ConfigureAwait(false);

            MissionSubmissionResult admission = await controller.SubmitMissionAsync(CreateMission("hosted-mission"))
                .ConfigureAwait(false);
            Assert.That(admission.Accepted, Is.True, admission.Message.Text);
            await AwaitWithTimeoutAsync(fixture.WaitForExecutionStartAsync(), TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);

            RobotIntentControllerState state = await controller.ReadStateAsync().ConfigureAwait(false);
            ArrayOf<MissionSnapshot> activeMissions = await controller.ListMissionsAsync().ConfigureAwait(false);
            MissionSnapshot[] activeMissionArray = activeMissions.ToArray()!;

            Assert.Multiple(() =>
            {
                Assert.That(state.ActiveMission.Available, Is.True);
                Assert.That(state.ActiveMission.Value, Is.EqualTo(admission.Operation));
                Assert.That(
                    activeMissionArray,
                    Has.One.Matches<MissionSnapshot>(snapshot =>
                        snapshot is not null && snapshot.MissionId == "hosted-mission" &&
                        snapshot.MissionNode == admission.Operation &&
                        !RobotIntentRules.IsTerminal(snapshot.ExecutionState)));
            });

            fixture.ReleaseExecution();
            await WaitUntilAsync(
                async () =>
                {
                    ArrayOf<MissionSnapshot> missions = await controller.ListMissionsAsync().ConfigureAwait(false);
                    for (int ii = 0; ii < missions.Count; ii++)
                    {
                        if (missions[ii].MissionNode == admission.Operation &&
                            RobotIntentRules.IsTerminal(missions[ii].ExecutionState))
                        {
                            return true;
                        }
                    }
                    return false;
                },
                "hosted mission terminal completion").ConfigureAwait(false);
            Assert.That(activeMissionArray,
                Has.One.Matches<MissionSnapshot>(snapshot =>
                    snapshot is not null && snapshot.MissionNode == admission.Operation &&
                    snapshot.ActiveStepIds.Count == 1 && snapshot.ActiveStepIds[0] == "gated"));

            ArrayOf<MissionSnapshot> terminalMissions = await controller.ListMissionsAsync().ConfigureAwait(false);
            MissionSnapshot[] terminalMissionArray = terminalMissions.ToArray()!;
            Assert.That(
                terminalMissionArray,
                Has.One.Matches<MissionSnapshot>(snapshot =>
                    snapshot is not null && snapshot.MissionId == "hosted-mission" &&
                    snapshot.MissionNode == admission.Operation &&
                    snapshot.ExecutionState == ExecutionStateEnum.Succeeded));
        }

        [Test]
        public async Task HostedFailedMissionPublishesFailureAndMessageToClient()
        {
            await using var fixture = new HostedMissionFixture();
            fixture.SetOutcome(IntentOutcome.Fail(
                IntentFailureEnum.SafetyLimitExceeded,
                "hosted safety limit"));
            await fixture.StartAsync().ConfigureAwait(false);
            await using HostedMissionClient client = await fixture.ConnectAsync().ConfigureAwait(false);
            RobotIntentClient discovery = new(client.Session, fixture.Telemetry, client.Streaming);
            ArrayOf<RobotIntentNodeLookupEntry> controllers = await discovery
                .DiscoverControllersAsync()
                .ConfigureAwait(false);
            RobotIntentControllerClient controller = discovery.Controller(controllers[0].NodeId);
            await using CommandAuthorityLease authority = await controller.RequireAuthorityAsync()
                .ConfigureAwait(false);

            MissionSubmissionResult admission = await controller
                .SubmitMissionAsync(CreateMission("hosted-failure"))
                .ConfigureAwait(false);
            Assert.That(admission.Accepted, Is.True, admission.Message.Text);
            await AwaitWithTimeoutAsync(
                fixture.WaitForExecutionStartAsync(),
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            fixture.ReleaseExecution();
            MissionSnapshot? terminal = null;
            await WaitUntilAsync(
                async () =>
                {
                    ArrayOf<MissionSnapshot> missions = await controller
                        .ListMissionsAsync()
                        .ConfigureAwait(false);
                    terminal = missions.ToArray()!.FirstOrDefault(snapshot =>
                        snapshot.MissionNode == admission.Operation &&
                        RobotIntentRules.IsTerminal(snapshot.ExecutionState));
                    return terminal != null;
                },
                "hosted failed mission result").ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(terminal, Is.Not.Null);
                Assert.That(terminal!.ExecutionState, Is.EqualTo(ExecutionStateEnum.Failed));
                Assert.That(terminal.Failure, Is.EqualTo(IntentFailureEnum.SafetyLimitExceeded));
                Assert.That(terminal.FailureMessage.Text, Is.EqualTo("hosted safety limit"));
                Assert.That(terminal.Result, Is.Not.Null);
            });
            Assert.Multiple(() =>
            {
                Assert.That(terminal!.Result!.State, Is.EqualTo(ExecutionStateEnum.Failed));
                Assert.That(terminal.Result.FailedStepId, Is.EqualTo("gated"));
                Assert.That(terminal.Result.FailedOperation, Is.EqualTo(terminal.Mission.Steps[0].Operation));
                Assert.That(terminal.Result.CompletedSteps, Is.EqualTo(1u));
            });
        }

        /// <summary>
        /// Verifies refusal, retry of the same revision, and release with or without an explicit pause.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task HostedMissionRejectsInvalidHorizonBeforeReleasingIt(bool pauseBeforeRelease)
        {
            await using var fixture = new HostedMissionFixture();
            await fixture.StartAsync().ConfigureAwait(false);
            await using HostedMissionClient client = await fixture.ConnectAsync().ConfigureAwait(false);
            RobotIntentClient discovery = new(client.Session, fixture.Telemetry, client.Streaming);
            ArrayOf<RobotIntentNodeLookupEntry> controllers =
                await discovery.DiscoverControllersAsync().ConfigureAwait(false);
            RobotIntentControllerClient controller = discovery.Controller(controllers[0].NodeId);
            await using CommandAuthorityLease authority = await controller.RequireAuthorityAsync()
                .ConfigureAwait(false);

            MissionDataType mission = CreateMission("hosted-horizon");
            mission.Steps =
            [
                mission.Steps[0],
                new MissionStepDataType
                {
                    StepId = "pending",
                    SequenceId = 2,
                    Intent = new WaitIntentDataType { Duration = 1.0 },
                    Status = ExecutionStateEnum.Succeeded,
                    Operation = new NodeId("client-supplied-operation", 0)
                }
            ];
            MissionSubmissionResult admission = await controller.SubmitMissionAsync(mission).ConfigureAwait(false);
            Assert.That(admission.Accepted, Is.True, admission.Message.Text);
            fixture.ReleaseExecution();
            await WaitUntilAsync(
                async () => (await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                    .ConfigureAwait(false)).ExecutionState == ExecutionStateEnum.WaitingForRelease,
                "hosted mission waiting for horizon release").ConfigureAwait(false);
            MissionSnapshot waiting = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            RobotIntentControllerState waitingController = await controller.ReadStateAsync().ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(waiting.Mission.Steps[1].Operation.IsNull, Is.True);
                Assert.That(waiting.Mission.Steps[1].Status, Is.EqualTo(ExecutionStateEnum.Accepted));
                Assert.That(waiting.CurrentStepId, Is.Empty);
                Assert.That(waitingController.ActiveMission.Available, Is.True);
                Assert.That(waitingController.ActiveMission.Value, Is.EqualTo(admission.Operation));
            });

            MissionStepDataType pending = waiting.Mission.Steps[1];
            pending.Released = true;
            pending.Intent = new LinearMoveIntentDataType();
            ClientMissionUpdateOutcome refused = await controller.UpdateMissionAsync(
                admission.MissionId, 1, waiting.Mission.Steps).ConfigureAwait(false);
            Assert.That(refused.Result, Is.EqualTo(MissionUpdateResultEnum.Rejected));

            MissionSnapshot unchanged = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(unchanged.MissionUpdateId, Is.Zero);
                Assert.That(unchanged.ExecutionState, Is.EqualTo(ExecutionStateEnum.WaitingForRelease));
                Assert.That(unchanged.Mission.Steps[1].Operation.IsNull, Is.True);
            });

            if (pauseBeforeRelease)
            {
                IntentCommandOutcome pause = await controller.PauseAsync().ConfigureAwait(false);
                Assert.That(pause.Accepted, Is.True);
            }
            pending.Intent = new WaitIntentDataType { Duration = 1.0 };
            ClientMissionUpdateOutcome accepted = await controller.UpdateMissionAsync(
                admission.MissionId, 1, waiting.Mission.Steps).ConfigureAwait(false);
            Assert.That(accepted.Result, Is.EqualTo(MissionUpdateResultEnum.Accepted), accepted.Message.Text);
            if (pauseBeforeRelease)
            {
                MissionSnapshot paused = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                    .ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(paused.MissionUpdateId, Is.EqualTo(1));
                    Assert.That(paused.ExecutionState, Is.EqualTo(ExecutionStateEnum.Suspended));
                    Assert.That(paused.Mission.Steps[1].Operation.IsNull, Is.True);
                });
                IntentCommandOutcome resume = await controller.ResumeAsync().ConfigureAwait(false);
                Assert.That(resume.Accepted, Is.True);
            }
            await WaitUntilAsync(
                async () => (await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                    .ConfigureAwait(false)).ExecutionState == ExecutionStateEnum.Succeeded,
                "hosted mission completing after horizon release").ConfigureAwait(false);
            MissionSnapshot completed = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            Assert.That(completed.Mission.Steps[1].Operation.IsNull, Is.False);
        }

        /// <summary>
        /// CTT-RI-Mission-Branching-19: an alternative join waits for the selected predecessor.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task HostedMissionJoinWaitsOnlyForTheSelectedPath(bool entryFails)
        {
            var entry = new StepGate(entryFails
                ? IntentOutcome.Fail(IntentFailureEnum.Other, "scripted failure")
                : IntentOutcome.Success);
            var fallback = new StepGate(IntentOutcome.Success);
            var join = new StepGate(IntentOutcome.Success);
            await using var fixture = new HostedMissionFixture(enableBranching: true, execute: (execution, ct) =>
                execution.IntentId switch
                {
                    "entry" => entry.ExecuteAsync(ct),
                    "fallback" => fallback.ExecuteAsync(ct),
                    "join" => join.ExecuteAsync(ct),
                    _ => throw new InvalidOperationException($"Unexpected intent '{execution.IntentId}'.")
                });
            await fixture.StartAsync().ConfigureAwait(false);
            await using HostedMissionClient client = await fixture.ConnectAsync().ConfigureAwait(false);
            var discovery = new RobotIntentClient(client.Session, fixture.Telemetry, client.Streaming);
            ArrayOf<RobotIntentNodeLookupEntry> controllers =
                await discovery.DiscoverControllersAsync().ConfigureAwait(false);
            Assert.That(controllers, Has.Count.EqualTo(1));
            RobotIntentControllerClient controller = discovery.Controller(controllers[0].NodeId);
            RobotIntentControllerInfo info = await controller.Transport.ReadControllerAsync().ConfigureAwait(false);
            Assert.That(info.SupportedFacets.ToArray(), Does.Contain("RI-Mission-Branching"));
            await using CommandAuthorityLease authority = await controller.RequireAuthorityAsync()
                .ConfigureAwait(false);

            var mission = new MissionDataType
            {
                MissionId = "selected-path",
                Steps = [Step("entry", 1), Step("fallback", 2), Step("join", 3)],
                Transitions =
                [
                    Transition("entry", "join"),
                    Transition("fallback", "join")
                ]
            };
            mission.Steps[0].ErrorPolicy = ErrorPolicyEnum.Fallback;
            mission.Steps[0].FallbackStepId = "fallback";
            MissionSubmissionResult admission = await controller.SubmitMissionAsync(mission).ConfigureAwait(false);
            Assert.That(admission.Accepted, Is.True, admission.Message.Text);
            await AwaitWithTimeoutAsync(entry.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            entry.Release();

            NodeId fallbackOperation = NodeId.Null;
            if (entryFails)
            {
                await AwaitWithTimeoutAsync(fallback.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                MissionSnapshot recovering = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                    .ConfigureAwait(false);
                fallbackOperation = recovering.Mission.Steps[1].Operation;
                Assert.Multiple(() =>
                {
                    Assert.That(recovering.Mission.Steps[0].Status, Is.EqualTo(ExecutionStateEnum.Failed));
                    Assert.That(fallbackOperation.IsNull, Is.False);
                    Assert.That(recovering.Mission.Steps[2].Operation.IsNull, Is.True);
                    Assert.That(join.Started.IsCompleted, Is.False);
                });
                fallback.Release();
            }

            await AwaitWithTimeoutAsync(join.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            MissionSnapshot joining = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(joining.Mission.Steps[0].Status,
                    Is.EqualTo(entryFails ? ExecutionStateEnum.Failed : ExecutionStateEnum.Succeeded));
                Assert.That(joining.Mission.Steps[1].Operation, Is.EqualTo(fallbackOperation));
                Assert.That(joining.Mission.Steps[2].Operation.IsNull, Is.False);
                if (entryFails)
                {
                    Assert.That(joining.Mission.Steps[1].Status, Is.EqualTo(ExecutionStateEnum.Succeeded));
                }
                else
                {
                    Assert.That(fallback.Started.IsCompleted, Is.False);
                }
            });
            join.Release();
            await WaitUntilAsync(
                async () => RobotIntentRules.IsTerminal(
                    (await controller.Transport.ReadMissionSnapshotAsync(admission.Operation).ConfigureAwait(false))
                    .ExecutionState),
                "selected-path mission completion").ConfigureAwait(false);
            MissionSnapshot completed = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            Assert.That(completed.ExecutionState, Is.EqualTo(ExecutionStateEnum.Succeeded));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task HostedParallelMissionRespectsResourceClaimsAndJoinsSelectedBranches(bool sharedResource)
        {
            var left = new StepGate(IntentOutcome.Success);
            var right = new StepGate(IntentOutcome.Success);
            var join = new StepGate(IntentOutcome.Success);
            await using var fixture = new HostedMissionFixture(enableBranching: true,
                execute: (execution, ct) => execution.IntentId switch
                {
                    "left" => left.ExecuteAsync(ct),
                    "right" => right.ExecuteAsync(ct),
                    "join" => join.ExecuteAsync(ct),
                    _ => ValueTask.FromResult(IntentOutcome.Success)
                },
                claims: intent => [sharedResource ? "shared" : intent.IntentId!]);
            await fixture.StartAsync().ConfigureAwait(false);
            await using HostedMissionClient client = await fixture.ConnectAsync().ConfigureAwait(false);
            Assert.That(client.Session.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
            var discovery = new RobotIntentClient(client.Session, fixture.Telemetry, client.Streaming);
            ArrayOf<RobotIntentNodeLookupEntry> controllers =
                await discovery.DiscoverControllersAsync().ConfigureAwait(false);
            RobotIntentControllerClient controller = discovery.Controller(controllers[0].NodeId);
            await using CommandAuthorityLease authority = await controller.RequireAuthorityAsync()
                .ConfigureAwait(false);

            MissionDataType mission = ParallelMission("parallel-join");
            MissionSubmissionResult admission = await controller.SubmitMissionAsync(mission).ConfigureAwait(false);
            Assert.That(admission.Accepted, Is.True, admission.Message.Text);
            await AwaitWithTimeoutAsync(left.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (!sharedResource)
            {
                await AwaitWithTimeoutAsync(right.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            MissionSnapshot running = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            Assert.That(running.ActiveStepIds.Count, Is.EqualTo(sharedResource ? 1 : 2));
            Assert.That(running.ActiveStepIds.Contains("left"), Is.True);
            Assert.That(running.ActiveStepIds.Contains("right"), Is.EqualTo(!sharedResource));
            Assert.That(running.CurrentStepId, Is.EqualTo(sharedResource ? "left" : string.Empty));
            Assert.That(right.Started.IsCompleted, Is.EqualTo(!sharedResource));
            Assert.That(join.Started.IsCompleted, Is.False);
            left.Release();
            await AwaitWithTimeoutAsync(right.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await WaitUntilAsync(async () =>
            {
                MissionSnapshot observed = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                    .ConfigureAwait(false);
                return observed.Mission.Steps[1].Status == ExecutionStateEnum.Succeeded &&
                    observed.ActiveStepIds.Count == 1 && observed.CurrentStepId == "right";
            }, "only the right predecessor running").ConfigureAwait(false);
            Assert.That(join.Started.IsCompleted, Is.False);
            right.Release();
            await AwaitWithTimeoutAsync(join.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            join.Release();
            await WaitUntilAsync(async () =>
            {
                MissionSnapshot completed = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                    .ConfigureAwait(false);
                return completed.ExecutionState == ExecutionStateEnum.Succeeded &&
                    completed.ActiveStepIds.IsEmpty;
            }, "joined mission completing").ConfigureAwait(false);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task HostedParallelMissionStopsBothBranchesWithoutStartingTheJoin(bool cancelMission)
        {
            var left = new StepGate(IntentOutcome.Fail(IntentFailureEnum.Other, "scripted branch failure"));
            var right = new StepGate(IntentOutcome.Success);
            var join = new StepGate(IntentOutcome.Success);
            await using var fixture = new HostedMissionFixture(enableBranching: true,
                execute: (execution, ct) => execution.IntentId switch
                {
                    "left" => left.ExecuteAsync(ct),
                    "right" => right.ExecuteAsync(ct),
                    "join" => join.ExecuteAsync(ct),
                    _ => ValueTask.FromResult(IntentOutcome.Success)
                },
                claims: intent => [intent.IntentId!]);
            await fixture.StartAsync().ConfigureAwait(false);
            await using HostedMissionClient client = await fixture.ConnectAsync().ConfigureAwait(false);
            var discovery = new RobotIntentClient(client.Session, fixture.Telemetry, client.Streaming);
            ArrayOf<RobotIntentNodeLookupEntry> controllers =
                await discovery.DiscoverControllersAsync().ConfigureAwait(false);
            RobotIntentControllerClient controller = discovery.Controller(controllers[0].NodeId);
            await using CommandAuthorityLease authority = await controller.RequireAuthorityAsync()
                .ConfigureAwait(false);

            MissionDataType mission = ParallelMission("parallel-stop");
            MissionSubmissionResult admission = await controller.SubmitMissionAsync(mission).ConfigureAwait(false);
            Assert.That(admission.Accepted, Is.True, admission.Message.Text);
            await AwaitWithTimeoutAsync(Task.WhenAll(left.Started, right.Started), TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
            if (cancelMission)
            {
                IntentCommandOutcome accepted = await controller.CancelMissionAsync(
                    admission.MissionId, StopModeEnum.OnPath)
                    .ConfigureAwait(false);
                Assert.That(accepted.Accepted, Is.True);
            }
            else
            {
                left.Release();
            }
            await WaitUntilAsync(async () => RobotIntentRules.IsTerminal(
                (await controller.Transport.ReadMissionSnapshotAsync(admission.Operation).ConfigureAwait(false))
                .ExecutionState), "both branches reaching terminal states").ConfigureAwait(false);

            MissionSnapshot stopped = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            Assert.That(stopped.ExecutionState,
                Is.EqualTo(cancelMission ? ExecutionStateEnum.Cancelled : ExecutionStateEnum.Failed));
            Assert.That(stopped.Mission.Steps[1].Status,
                Is.EqualTo(cancelMission ? ExecutionStateEnum.Cancelled : ExecutionStateEnum.Failed));
            Assert.That(stopped.Mission.Steps[2].Status, Is.EqualTo(ExecutionStateEnum.Cancelled));
            Assert.That(stopped.ActiveStepIds.IsEmpty, Is.True);
            Assert.That(stopped.Mission.Steps[3].Operation.IsNull, Is.True);
            Assert.That(join.Started.IsCompleted, Is.False);
        }

        [Test]
        public async Task HostedParallelMissionRetainsRetryResultAndWaitsForHorizonRelease()
        {
            var firstAttempt = new StepGate(IntentOutcome.Retriable(IntentFailureEnum.Other, "retry the branch"));
            var retry = new StepGate(IntentOutcome.Success);
            var held = new StepGate(IntentOutcome.Success);
            await using var fixture = new HostedMissionFixture(enableBranching: true,
                execute: (execution, ct) => execution.IntentId switch
                {
                    "left" => firstAttempt.ExecuteAsync(ct),
                    "left#attempt-2" => retry.ExecuteAsync(ct),
                    "right" => held.ExecuteAsync(ct),
                    _ => ValueTask.FromResult(IntentOutcome.Success)
                },
                claims: intent => [intent.IntentId!]);
            await fixture.StartAsync().ConfigureAwait(false);
            await using HostedMissionClient client = await fixture.ConnectAsync().ConfigureAwait(false);
            var discovery = new RobotIntentClient(client.Session, fixture.Telemetry, client.Streaming);
            ArrayOf<RobotIntentNodeLookupEntry> controllers =
                await discovery.DiscoverControllersAsync().ConfigureAwait(false);
            RobotIntentControllerClient controller = discovery.Controller(controllers[0].NodeId);
            await using CommandAuthorityLease authority = await controller.RequireAuthorityAsync()
                .ConfigureAwait(false);

            MissionDataType mission = ParallelMission("parallel-horizon");
            mission.Steps[1].ErrorPolicy = ErrorPolicyEnum.Retry;
            mission.Steps[2].Released = false;
            mission.Steps[3].Released = false;
            MissionSubmissionResult admission = await controller.SubmitMissionAsync(mission).ConfigureAwait(false);
            Assert.That(admission.Accepted, Is.True, admission.Message.Text);
            await AwaitWithTimeoutAsync(firstAttempt.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            MissionSnapshot first = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            firstAttempt.Release();
            await AwaitWithTimeoutAsync(retry.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            MissionSnapshot second = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                .ConfigureAwait(false);
            Assert.That(second.Mission.Steps[1].Operation, Is.Not.EqualTo(first.Mission.Steps[1].Operation));
            Assert.That(second.Mission.Steps[2].Operation.IsNull, Is.True);
            Assert.That(second.Mission.Steps[3].Operation.IsNull, Is.True);
            Assert.That(held.Started.IsCompleted, Is.False);
            retry.Release();
            await WaitUntilAsync(async () =>
                (await controller.Transport.ReadMissionSnapshotAsync(admission.Operation).ConfigureAwait(false))
                    .ExecutionState == ExecutionStateEnum.WaitingForRelease,
                "parallel mission waiting for the unreleased step").ConfigureAwait(false);

            mission.Steps[2].Released = true;
            mission.Steps[3].Released = true;
            var proxy = new IntentControllerTypeClient(client.Session, controllers[0].NodeId, fixture.Telemetry);
            (MissionUpdateResultEnum result, LocalizedText message) = await proxy.UpdateMissionAsync(
                admission.MissionId, 1, mission.Steps, mission.Transitions).ConfigureAwait(false);
            Assert.That(result, Is.EqualTo(MissionUpdateResultEnum.Accepted), message.Text);
            await AwaitWithTimeoutAsync(held.Started, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            held.Release();
            await WaitUntilAsync(async () =>
            {
                MissionSnapshot completed = await controller.Transport.ReadMissionSnapshotAsync(admission.Operation)
                    .ConfigureAwait(false);
                return completed.ExecutionState == ExecutionStateEnum.Succeeded &&
                    !completed.Mission.Steps[3].Operation.IsNull;
            }, "parallel mission joining after horizon release").ConfigureAwait(false);
        }

        private static MissionDataType ParallelMission(string id)
        {
            var mission = new MissionDataType
            {
                MissionId = id,
                Steps = [Step("entry", 1), Step("left", 2), Step("right", 3), Step("join", 4)],
                Transitions =
                [
                    Transition("entry", "left", DivergenceKindEnum.Parallel),
                    Transition("entry", "right", DivergenceKindEnum.Parallel),
                    Transition("left", "join"),
                    Transition("right", "join")
                ]
            };
            foreach (MissionStepDataType step in mission.Steps)
            {
                step.Intent.BufferMode = BufferModeEnum.Buffered;
                step.Intent.BlockingMode = BlockingModeEnum.None;
            }
            return mission;
        }

        private static MissionStepDataType Step(string id, uint sequence)
        {
            return new MissionStepDataType
            {
                StepId = id,
                SequenceId = sequence,
                Released = true,
                ErrorPolicy = ErrorPolicyEnum.Abort,
                Intent = new WaitIntentDataType { IntentId = id, Duration = 1.0 }
            };
        }

        private static MissionTransitionDataType Transition(
            string from, string to, DivergenceKindEnum divergence = DivergenceKindEnum.Alternative)
        {
            return new MissionTransitionDataType
            {
                FromStepId = from,
                ToStepId = to,
                DivergenceKind = divergence
            };
        }

        private static MissionDataType CreateMission(string missionId)
        {
            return new MissionDataType
            {
                MissionId = missionId,
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "gated",
                        SequenceId = 1,
                        Released = true,
                        Intent = new WaitIntentDataType
                        {
                            IntentId = $"{missionId}/gated",
                            Duration = 1.0
                        }
                    }
                ]
            };
        }

        private static async Task AwaitWithTimeoutAsync(Task task, TimeSpan timeout)
        {
            if (await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false) != task)
            {
                throw new TimeoutException();
            }
            await task.ConfigureAwait(false);
        }

        private static async ValueTask WaitUntilAsync(
            Func<ValueTask<bool>> predicate,
            string description)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (await predicate().ConfigureAwait(false))
                {
                    return;
                }
                await Task.Delay(25).ConfigureAwait(false);
            }
            Assert.Fail($"Timed out waiting for {description}.");
        }

        private sealed class StepGate(IntentOutcome outcome)
        {
            public Task Started => m_started.Task;

            public async ValueTask<IntentOutcome> ExecuteAsync(CancellationToken cancellationToken)
            {
                m_started.TrySetResult(true);
                await m_release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return outcome;
            }

            public void Release()
            {
                m_release.TrySetResult(true);
            }

            private readonly TaskCompletionSource<bool> m_started = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> m_release = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class HostedMissionFixture(
            bool enableBranching = false,
            Func<IntentExecution, CancellationToken, ValueTask<IntentOutcome>>? execute = null,
            Func<IntentDataType, ArrayOf<string>>? claims = null) : IAsyncDisposable
        {
            public string ServerUrl { get; private set; } = string.Empty;

            public ITelemetryContext Telemetry { get; } = DefaultTelemetry.Create(
                builder => builder.SetMinimumLevel(LogLevel.Warning));

            private GatedExecutor Executor { get; } = new(enableBranching, execute, claims);

            public Task<bool> WaitForExecutionStartAsync()
            {
                return Executor.Started.Task;
            }

            public void ReleaseExecution()
            {
                Executor.Release();
            }

            public void SetOutcome(IntentOutcome outcome)
            {
                Executor.Outcome = outcome;
            }

            public async ValueTask StartAsync()
            {
                Exception? lastFailure = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        await StartAttemptAsync().ConfigureAwait(false);
                        return;
                    }
                    catch (Exception exception)
                    {
                        lastFailure = exception;
                        await StopHostAsync().ConfigureAwait(false);
                    }
                }
                throw new InvalidOperationException(
                    "The hosted mission test server did not become available.",
                    lastFailure);
            }

            public async ValueTask<HostedMissionClient> ConnectAsync()
            {
                EndpointDescription? endpointDescription = await CoreClientUtils.SelectEndpointAsync(
                    m_clientConfiguration,
                    ServerUrl,
                    useSecurity: claims is not null,
                    Telemetry,
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(endpointDescription, Is.Not.Null, "The hosted server endpoint must be discoverable.");
                var endpoint = new ConfiguredEndpoint(
                    null,
                    endpointDescription!,
                    EndpointConfiguration.Create(m_clientConfiguration));
                var sessionFactory = new DefaultSessionFactory(Telemetry)
                {
                    SubscriptionEngineFactory = DefaultSubscriptionEngineFactory.Instance
                };
                ISession session = await sessionFactory.CreateAsync(
                    m_clientConfiguration,
                    endpoint,
                    updateBeforeConnect: false,
                    sessionName: "mission-hosted-client",
                    sessionTimeout: 60000,
                    identity: new UserIdentity(new AnonymousIdentityToken()),
                    preferredLocales: default,
                    ct: CancellationToken.None).ConfigureAwait(false);
                if (!session.TryGetSubscriptionManager(out ISubscriptionManager? manager))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadInvalidState,
                        "The hosted mission client Session did not expose a subscription manager.");
                }
                return new HostedMissionClient(session, new StreamingSubscription(manager));
            }

            public async ValueTask DisposeAsync()
            {
                await StopHostAsync().ConfigureAwait(false);
            }

            private async ValueTask StartAttemptAsync()
            {
                int port = GetFreeTcpPort();
                ServerUrl = FormattableString.Invariant($"opc.tcp://localhost:{port}/MissionHosted");
                HostApplicationBuilder builder = Host.CreateApplicationBuilder();
                builder.Logging.ClearProviders();
                builder.Logging.SetMinimumLevel(LogLevel.Warning);
                builder.Services.AddSingleton<IIntentExecutor>(Executor);
                builder.Services
                    .AddOpcUa()
                    .AddServer(options =>
                    {
                        options.ApplicationName = "MissionHostedServer";
                        options.ApplicationUri = "urn:localhost:OPCFoundation:MissionHostedServer";
                        options.ProductUri = "uri:opcfoundation.org:MissionHostedServer";
                        options.AutoAcceptUntrustedCertificates = true;
                        if (claims is not null)
                        {
                            options.IncludeUnsecurePolicyNone = false;
                        }
                        // The tests drive the server through anonymous sessions.
                        options.AnonymousAccess = AnonymousAccess.Unrestricted;
                        options.EndpointUrls.Add(ServerUrl);
                        options.UserTokenPolicies.Add(new OpcUaUserTokenPolicy
                        {
                            TokenType = UserTokenType.Anonymous
                        });
                    })
                    .ConfigureRoles(options => options.Roles.Add(new Opc.Ua.Server.RoleDefinitionOptions
                    {
                        Name = "Operator",
                        Identities =
                        {
                            new Opc.Ua.Server.RoleIdentityMappingOptions
                            {
                                CriteriaType = IdentityCriteriaType.Anonymous
                            }
                        }
                    }))
                    .AddRobotIntent(options =>
                        options.InstanceNamespaceUri = "urn:tests:robot-intent:mission-hosted")
                    .ConfigureRobotIntent(ConfigureRobotIntentAsync);
                m_host = builder.Build();
                await m_host.StartAsync().ConfigureAwait(false);
                m_clientConfiguration = await CreateClientConfigurationAsync().ConfigureAwait(false);
                m_clientConfigurationReady = true;
                await WaitForEndpointAsync().ConfigureAwait(false);
            }

            private async ValueTask StopHostAsync()
            {
                if (m_host != null)
                {
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await m_host.StopAsync(stop.Token).ConfigureAwait(false);
                    m_host.Dispose();
                    m_host = null;
                }
                if (m_clientConfigurationReady &&
                    m_clientConfiguration.CertificateManager is IDisposable certificateManager)
                {
                    certificateManager.Dispose();
                    m_clientConfigurationReady = false;
                }
            }

            private async ValueTask ConfigureRobotIntentAsync(
                IRobotIntentBuildContext context,
                CancellationToken cancellationToken)
            {
                await context.AddIntentControllerAsync(
                    "MissionController",
                    controller =>
                    {
                        controller
                            .WithOperationalMode(OperationalModeEnum.AutomaticExternal)
                            .WithReady(true)
                            .Accepts<WaitIntentDataType>(pauseSupported: true, retrySupported: true);
                        controller.State.Capabilities!.MissionsSupported!.Value = true;
                        controller.State.Capabilities.MissionHorizonSupported!.Value = true;
                        controller.State.Capabilities.MissionBranchingSupported!.Value = enableBranching;
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            private async ValueTask<ApplicationConfiguration> CreateClientConfigurationAsync()
            {
                string pkiRoot = Path.Combine(
                    TestContext.CurrentContext.WorkDirectory,
                    "pki",
                    Guid.NewGuid().ToString("N"));
                var configuration = new ApplicationConfiguration(Telemetry)
                {
                    ApplicationName = "MissionHostedClient",
                    ApplicationUri = "urn:localhost:OPCFoundation:MissionHostedClient",
                    ApplicationType = ApplicationType.Client,
                    SecurityConfiguration = new SecurityConfiguration
                    {
                        ApplicationCertificate = new CertificateIdentifier
                        {
                            StoreType = CertificateStoreType.Directory,
                            StorePath = Path.Combine(pkiRoot, "own"),
                            SubjectName = "CN=MissionHostedClient, O=OPC Foundation"
                        },
                        TrustedIssuerCertificates = Store(Path.Combine(pkiRoot, "issuer")),
                        TrustedPeerCertificates = Store(Path.Combine(pkiRoot, "trusted")),
                        RejectedCertificateStore = Store(Path.Combine(pkiRoot, "rejected")),
                        AutoAcceptUntrustedCertificates = true
                    },
                    TransportQuotas = new TransportQuotas { MaxMessageSize = 4 * 1024 * 1024 },
                    ClientConfiguration = new ClientConfiguration(),
                    ServerConfiguration = new ServerConfiguration()
                };
                await configuration.ValidateAsync(ApplicationType.Client).ConfigureAwait(false);
                var application = new ApplicationInstance(configuration, Telemetry);
                await application.CheckApplicationInstanceCertificatesAsync(true).ConfigureAwait(false);
                configuration.CertificateManager ??= CertificateManagerFactory.Create(
                    configuration.SecurityConfiguration,
                    Telemetry);
                configuration.CertificateManager.AcceptError = static (_, _) => true;
                return configuration;
            }

            private async ValueTask WaitForEndpointAsync()
            {
                Exception? lastException = null;
                DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline)
                {
                    try
                    {
                        EndpointDescription? endpoint = await CoreClientUtils.SelectEndpointAsync(
                            m_clientConfiguration,
                            ServerUrl,
                            useSecurity: claims is not null,
                            Telemetry,
                            CancellationToken.None).ConfigureAwait(false);
                        if (endpoint != null)
                        {
                            return;
                        }
                    }
                    catch (Exception exception)
                    {
                        lastException = exception;
                    }
                    await Task.Delay(100).ConfigureAwait(false);
                }
                throw new TimeoutException(
                    $"Hosted OPC UA endpoint '{ServerUrl}' did not become available. " +
                    $"Last error: {lastException?.Message}");
            }

            private static CertificateTrustList Store(string path)
            {
                return new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = path
                };
            }

            private static int GetFreeTcpPort()
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }

            private ApplicationConfiguration m_clientConfiguration = null!;
            private bool m_clientConfigurationReady;
            private IHost? m_host;

            private sealed class GatedExecutor(
                bool enableBranching,
                Func<IntentExecution, CancellationToken, ValueTask<IntentOutcome>>? execute,
                Func<IntentDataType, ArrayOf<string>>? claims) :
                IParallelIntentExecutor, IRobotIntentCapabilityProvider
            {
                public async ValueTask<RobotIntentProviderCapabilities> GetCapabilitiesAsync(
                    string controllerName, CancellationToken cancellationToken)
                {
                    RobotIntentProviderCapabilities capabilities = await TestIntentExecutor
                        .AttestFixtureCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
                    return enableBranching
                        ? capabilities with
                        {
                            Facets = [.. capabilities.Facets, "RI-Mission", "RI-Mission-Branching"]
                        }
                        : capabilities;
                }

                public TaskCompletionSource<bool> Started { get; } = new(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                public IntentOutcome Outcome { get; set; } = IntentOutcome.Success;

                public uint MaxConcurrentIntents => claims is null ? 1u : 2u;

                public ValueTask<IntentOutcome> ExecuteAsync(
                    IntentExecution execution,
                    CancellationToken cancellationToken)
                {
                    if (execute != null)
                    {
                        return execute(execution, cancellationToken);
                    }
                    Started.TrySetResult(true);
                    return WaitForReleaseAsync();
                }

                public bool CanCancel(IntentExecution execution)
                {
                    return true;
                }

                public ArrayOf<string> GetParallelResourceClaims(IntentDataType intent)
                {
                    return claims?.Invoke(intent) ?? [];
                }

                public void Release()
                {
                    m_release.TrySetResult(true);
                }

                private async ValueTask<IntentOutcome> WaitForReleaseAsync()
                {
                    await m_release.Task.ConfigureAwait(false);
                    return Outcome;
                }

                private readonly TaskCompletionSource<bool> m_release = new(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        private sealed class HostedMissionClient(
            ISession session,
            IStreamingSubscription streaming)
            : IAsyncDisposable
        {
            public ISession Session { get; } = session;

            public IStreamingSubscription Streaming { get; } = streaming;

            public async ValueTask DisposeAsync()
            {
                if (Session.Connected)
                {
                    await Session.CloseAsync(1000, true).ConfigureAwait(false);
                }
                await Streaming.DisposeAsync().ConfigureAwait(false);
                Session.Dispose();
            }
        }
    }
}
#endif
