// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET10_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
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
using Opc.Ua.Server.UserDatabase;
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
                        snapshot is not null &&
                        snapshot.MissionId == "hosted-mission" &&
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
                    snapshot is not null &&
                    snapshot.MissionNode == admission.Operation &&
                    snapshot.ActiveStepIds.Count == 1 &&
                    snapshot.ActiveStepIds[0] == "gated"));

            ArrayOf<MissionSnapshot> terminalMissions = await controller.ListMissionsAsync().ConfigureAwait(false);
            MissionSnapshot[] terminalMissionArray = terminalMissions.ToArray()!;
            Assert.That(
                terminalMissionArray,
                Has.One.Matches<MissionSnapshot>(snapshot =>
                    snapshot is not null &&
                    snapshot.MissionId == "hosted-mission" &&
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
                    observed.ActiveStepIds.Count == 1 &&
                    observed.CurrentStepId == "right";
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

            public ConcurrentQueue<string> Dispatches { get; } = new();

            private sealed class SerialMissionExecutor(GatedExecutor inner, ConcurrentQueue<string> trace)
                : IIntentExecutor, IRobotIntentCapabilityProvider
            {
                public async ValueTask<RobotIntentProviderCapabilities> GetCapabilitiesAsync(
                    string controllerName, CancellationToken cancellationToken)
                {
                    RobotIntentProviderCapabilities report = await inner.GetCapabilitiesAsync(
                        controllerName, cancellationToken).ConfigureAwait(false);
                    return report with
                    {
                        Facets = [.. report.Facets.ToList().Union(["RI-Mission", "RI-Mission-Horizon"])]
                    };
                }

                public async ValueTask<IntentOutcome> ExecuteAsync(
                    IntentExecution execution, CancellationToken cancellationToken)
                {
                    trace.Enqueue("start:" + execution.IntentId);
                    IntentOutcome outcome = await inner.ExecuteAsync(execution, cancellationToken)
                        .ConfigureAwait(false);
                    trace.Enqueue("end:" + execution.IntentId);
                    return outcome;
                }

                public bool CanCancel(IntentExecution execution)
                {
                    return inner.CanCancel(execution);
                }
            }

            public async Task<HostedMissionClient> OpenSignedAsync(MissionLoopback link)
            {
                Assert.That(Executor.MaxConcurrentIntents, Is.EqualTo(1u));
                const string user = "mission-operator";
                byte[] password = System.Text.Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"));
                var users = new LinqUserDatabase();
                Assert.That(users.CreateUser(user, password, [Opc.Ua.Server.Role.Operator], default, string.Empty),
                    Is.True);
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                HostApplicationBuilder builder = Host.CreateApplicationBuilder();
                builder.Logging.ClearProviders();
                builder.Services.AddSingleton<IUserDatabase>(users);
                builder.Services.AddSingleton<IIntentExecutor>(new SerialMissionExecutor(Executor, Dispatches));
                builder.Services.AddSingleton<ITransportBindingRegistry>(link.Bindings);
                builder.Services.AddOpcUa()
                    .AddSecureServer(options =>
                    {
                        options.ApplicationName = "SignedMissionServer";
                        options.ApplicationUri = "urn:localhost:OPCFoundation:SignedMissionServer";
                        options.ProductUri = "uri:opcfoundation.org:SignedMissionServer";
                        options.AutoAcceptUntrustedCertificates = true;
                        options.EndpointUrls.Add("opc.tcp://localhost/MissionHosted");
                    })
                    .ConfigureRoles(options => options.Roles.Add(new Opc.Ua.Server.RoleDefinitionOptions
                    {
                        Name = "Operator",
                        Identities =
                        {
                            new Opc.Ua.Server.RoleIdentityMappingOptions
                            {
                                CriteriaType = IdentityCriteriaType.UserName,
                                Criteria = user
                            }
                        }
                    }))
                    .AddRobotIntent(options =>
                        options.InstanceNamespaceUri = "urn:tests:robot-intent:mission-hosted")
                    .ConfigureRobotIntent(ConfigureRobotIntentAsync)
                    .AddStartupTask((_, _, _) =>
                    {
                        ready.TrySetResult();
                        return default;
                    });
                m_host = builder.Build();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await m_host.StartAsync(timeout.Token).ConfigureAwait(false);
                m_clientConfiguration = await CreateClientConfigurationAsync().ConfigureAwait(false);
                m_clientConfigurationReady = true;
                await ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                return await link.ConnectAsync(m_clientConfiguration, Telemetry,
                    new UserIdentity(user, password.AsSpan()), timeout.Token).ConfigureAwait(false);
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

        // Replace the socket listener with paired byte queues. Both UA SecureChannel
        // implementations, the Session, user-token checks and service dispatcher are real.
        private sealed class MissionLoopback : TcpTransportListenerFactory, ITransportChannelFactory,
            IUaSCByteTransportFactory, IAsyncDisposable
        {
            public MissionLoopback()
            {
                Bindings.RegisterListenerFactory(this);
                Bindings.RegisterChannelFactory(this);
            }

            public DefaultTransportBindingRegistry Bindings { get; } = new();

            public override ITransportListener Create(ITelemetryContext telemetry)
            {
                var listener = new Mock<ITransportListener>();
                listener.SetupGet(l => l.ListenerId).Returns("mission");
                listener.SetupGet(l => l.UriScheme).Returns(UriScheme);
                listener.Setup(l => l.OpenAsync(It.IsAny<Uri>(), It.IsAny<TransportListenerSettings>(),
                    It.IsAny<ITransportListenerCallback>(), It.IsAny<CancellationToken>()))
                    .Callback<Uri, TransportListenerSettings, ITransportListenerCallback, CancellationToken>(
                        (url, settings, callback, _) =>
                        {
                            m_url = url;
                            m_settings = settings;
                            m_callback = callback;
                            m_endpoint.TrySetResult(settings.Descriptions!.First(e =>
                                e.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                                e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256));
                        });
                return listener.Object;
            }

            public async Task<HostedMissionClient> ConnectAsync(ApplicationConfiguration configuration,
                ITelemetryContext telemetry, UserIdentity identity, CancellationToken ct)
            {
                EndpointDescription description = await m_endpoint.Task.WaitAsync(ct).ConfigureAwait(false);
                var endpoint = new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(configuration));
                m_manager = new ClientChannelManager(configuration, telemetry, Bindings);
                var factory = new ChannelManagerSessionFactory(m_manager, telemetry,
                    engineFactory: DefaultSubscriptionEngineFactory.Instance);
                ISession session = await factory.CreateAsync(configuration, endpoint, false, false,
                    "signed-mission", 60000, identity, default, ct).ConfigureAwait(false);
                if (!session.TryGetSubscriptionManager(out ISubscriptionManager? manager))
                {
                    session.Dispose();
                    throw new InvalidOperationException("Missing mission subscription manager.");
                }
                return new HostedMissionClient(session, new StreamingSubscription(manager));
            }

            ITransportChannel ITransportBindingFactory<ITransportChannel>.Create(ITelemetryContext telemetry)
            {
                return new UaSCUaBinaryTransportChannel(this, telemetry);
            }

            public string Implementation => "UA-INPROC";

            public IUaSCByteTransport Create(BufferManager buffers, int size, ITelemetryContext telemetry)
            {
                var context = new ServiceMessageContext(telemetry, m_settings.Factory!)
                {
                    NamespaceUris = m_settings.NamespaceUris!
                };
                var quotas = new ChannelQuotas(context)
                {
                    MaxBufferSize = size,
                    CertificateValidator = m_settings.CertificateValidator,
                    SecurityPolicyRegistry = m_settings.SecurityPolicyRegistry,
                    SessionBindingProvider = m_settings.SessionBindingProvider
                };
                var listener = new Mock<ITcpChannelListener>();
                listener.SetupGet(l => l.EndpointUrl).Returns(m_url);
                var channel = new TcpServerChannel("mission", listener.Object, buffers, quotas,
                    m_settings.ServerCertificates!, m_settings.Descriptions!, telemetry);
                m_channels.Enqueue(channel);
                SecureChannelContext? negotiated = null;
                channel.SetReportOpenSecureChannelAuditCallback((sender, _, certificate, error) =>
                {
                    if (error == null && certificate != null)
                    {
                        negotiated = new SecureChannelContext(sender.GlobalChannelId, sender.EndpointDescription,
                            RequestEncoding.Binary, certificate.RawData,
                            sender.EndpointDescription!.ServerCertificate.ToArray());
                    }
                });
                channel.SetRequestReceivedCallback((sender, id, request) =>
                    _ = DispatchAsync(channel, negotiated, id, request));
                (InProcessTransport client, InProcessTransport server) =
                    InProcessTransport.CreatePair(buffers, size, telemetry);
                channel.Attach((uint)m_channels.Count, server);
                return new ConnectedPeer(client);
            }

            private async Task DispatchAsync(TcpServerChannel channel, SecureChannelContext? context,
                uint requestId, IServiceRequest request)
            {
                try
                {
                    if (context?.EndpointDescription?.SecurityMode != MessageSecurityMode.SignAndEncrypt)
                    {
                        throw new InvalidOperationException("Missing signed channel context.");
                    }
                    IServiceResponse response = await m_callback.ProcessRequestAsync(context, request)
                        .ConfigureAwait(false);
                    if (response is CallResponse call)
                    {
                        foreach (CallMethodResult result in call.Results)
                        {
                            m_calls.Enqueue((call.ResponseHeader.ServiceResult, result.StatusCode));
                        }
                    }
                    await channel.SendResponseAsync(requestId, response).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_failures.Enqueue(ex);
                }
            }

            public void AssertGoodCalls(int count)
            {
                // A refusal must be an application result, not a service or method error.
                Assert.That(m_calls, Has.Count.EqualTo(count));
                foreach ((StatusCode service, StatusCode method) in m_calls)
                {
                    TestContext.Out.WriteLine($"Call: service={service}, method={method}");
                    Assert.That(service, Is.EqualTo(StatusCodes.Good));
                    Assert.That(method, Is.EqualTo(StatusCodes.Good));
                }
            }

            public async ValueTask DisposeAsync()
            {
                if (m_manager != null)
                {
                    await m_manager.DisposeAsync().ConfigureAwait(false);
                }
                foreach (TcpServerChannel channel in m_channels)
                {
                    channel.Dispose();
                }
                Assert.That(m_failures, Is.Empty);
            }

            private readonly TaskCompletionSource<EndpointDescription> m_endpoint = new(
                TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly ConcurrentQueue<TcpServerChannel> m_channels = new();
            private readonly ConcurrentQueue<Exception> m_failures = new();
            private readonly ConcurrentQueue<(StatusCode Service, StatusCode Method)> m_calls = new();
            private ClientChannelManager? m_manager;
            private TransportListenerSettings m_settings = null!;
            private ITransportListenerCallback m_callback = null!;
            private Uri m_url = null!;

            private sealed class ConnectedPeer(InProcessTransport peer) : IUaSCByteTransport
            {
                public EndPoint? LocalEndpoint => peer.LocalEndpoint;
                public EndPoint? RemoteEndpoint => peer.RemoteEndpoint;
                public TransportChannelFeatures Features => peer.Features;
                public string Implementation => peer.Implementation;

                public ValueTask ConnectAsync(Uri url, CancellationToken ct)
                {
                    return ValueTask.CompletedTask;
                }

                public ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
                {
                    return peer.SendChunkAsync(chunk, ct);
                }

                public ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct)
                {
                    return peer.SendChunkAsync(buffers, ct);
                }

                public ValueTask<ArraySegment<byte>> ReceiveChunkAsync(CancellationToken ct)
                {
                    return peer.ReceiveChunkAsync(ct);
                }

                public void Close()
                {
                    peer.Close();
                }
            }
        }

        [Test]
        public async Task SignedControllerAdvertisesMissionHorizonAndRejectsUnknownMission()
        {
            await using var fixture = new HostedMissionFixture(execute: (_, _) =>
                ValueTask.FromResult(IntentOutcome.Success));
            await using var link = new MissionLoopback();
            await using HostedMissionClient client = await fixture.OpenSignedAsync(link).ConfigureAwait(false);
            RobotIntentControllerClient controller = await DiscoverSignedAsync(client, fixture.Telemetry)
                .ConfigureAwait(false);
            await using CommandAuthorityLease authority = await controller.RequestAuthorityAsync()
                .ConfigureAwait(false);
            await AssertHolderAsync(client.Session, controller, authority).ConfigureAwait(false);
            RobotIntentControllerState before = await controller.ReadStateAsync().ConfigureAwait(false);
            Assert.That(before.Missions, Is.Empty);
            await AssertActiveMissionAsync(client.Session, controller, before, NodeId.Null).ConfigureAwait(false);
            ClientMissionUpdateOutcome unknown = await controller.Transport.UpdateMissionAsync(
                "absent-mission", 7, [Step("new", 1)]).ConfigureAwait(false);
            Assert.That(unknown.Result, Is.EqualTo(MissionUpdateResultEnum.UnknownMission));
            Assert.That(unknown.Message.Text, Is.Not.Null.And.Not.Empty);
            RobotIntentControllerState after = await controller.ReadStateAsync().ConfigureAwait(false);
            Assert.That(after.Missions, Is.Empty);
            Assert.That(after.Operations, Is.Empty);
            Assert.That(fixture.Dispatches, Is.Empty);
            await AssertActiveMissionAsync(client.Session, controller, after, NodeId.Null).ConfigureAwait(false);
            link.AssertGoodCalls(2); // RequestControl and UpdateMission
        }

        private static async Task<RobotIntentControllerClient> DiscoverSignedAsync(
            HostedMissionClient client, ITelemetryContext telemetry, bool branching = false)
        {
            ISession session = client.Session;
            Assert.That(session.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
            Assert.That(session.Identity.TokenType, Is.EqualTo(UserTokenType.UserName));
            var discovery = new RobotIntentClient(session, telemetry, client.Streaming);
            ArrayOf<RobotIntentNodeLookupEntry> controllers =
                await discovery.DiscoverControllersAsync().ConfigureAwait(false);
            Assert.That(controllers, Has.Count.EqualTo(1));
            RobotIntentControllerClient controller = discovery.Controller(controllers[0].NodeId);
            DataValue value = await session.ReadValueAsync(global::Opc.Ua.VariableIds
                .Server_ServerCapabilities_ServerProfileArray).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<string> profiles), Is.True);
            RobotIntentControllerInfo info = await controller.Transport.ReadControllerAsync().ConfigureAwait(false);
            TestContext.Out.WriteLine($"Profiles: {string.Join(", ", profiles.ToArray()!)}");
            TestContext.Out.WriteLine(
                $"Controller {info.NodeId}: {string.Join(", ", info.SupportedFacets.ToArray()!)}");
            Assert.That(info.MissionsSupported, Is.True);
            Assert.That(info.MissionHorizonSupported, Is.True);
            Assert.That(profiles.ToArray(), Does.Contain(RobotIntentConformanceUris.Facets.Mission));
            Assert.That(profiles.ToArray(), Does.Contain(RobotIntentConformanceUris.Facets.MissionHorizon));
            Assert.That(info.SupportedFacets.ToArray(), Does.Contain("RI-Mission"));
            Assert.That(info.SupportedFacets.ToArray(), Does.Contain("RI-Mission-Horizon"));
            if (branching)
            {
                Assert.That(profiles.ToArray(), Does.Contain(RobotIntentConformanceUris.Facets.MissionBranching));
                Assert.That(info.MissionBranchingSupported, Is.True);
                Assert.That(info.SupportedFacets.ToArray(), Does.Contain("RI-Mission-Branching"));
            }
            foreach (string name in new[] { "SubmitMission", "UpdateMission", "CancelMission" })
            {
                NodeId method = await controller.Transport.ResolveChildAsync(info.NodeId, name).ConfigureAwait(false);
                Assert.That(method.IsNull, Is.False, name);
                Node node = await session.ReadNodeAsync(method, NodeClass.Method).ConfigureAwait(false);
                Assert.That(node.NodeClass, Is.EqualTo(NodeClass.Method), name);
                Assert.That(((MethodNode)node).Executable, Is.True, name);
                Assert.That(((MethodNode)node).UserExecutable, Is.True, name);
            }
            NodeId missions = await controller.Transport.ResolveChildAsync(info.NodeId, "Missions")
                .ConfigureAwait(false);
            Assert.That(missions.IsNull, Is.False);
            return controller;
        }

        private static async Task AssertHolderAsync(ISession session, RobotIntentControllerClient controller,
            CommandAuthorityLease authority)
        {
            RobotIntentControllerState state = await controller.ReadStateAsync().ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(session.SessionId.IsNull, Is.False);
                Assert.That(authority.Granted, Is.True);
                Assert.That(authority.CurrentOwner, Is.EqualTo(session.SessionId));
                Assert.That(state.ControlOwner.Available, Is.True);
                Assert.That(state.ControlOwner.Value, Is.EqualTo(session.SessionId));
                Assert.That(state.OperationalMode.Available, Is.True);
                Assert.That(state.OperationalMode.Value, Is.EqualTo(OperationalModeEnum.AutomaticExternal));
                Assert.That(state.Ready.Available, Is.True);
                Assert.That(state.Ready.Value, Is.True);
            });
        }

        [Test]
        public async Task SignedWaitingMissionRemainsActiveUntilCorrectedRelease()
        {
            var first = new StepGate(IntentOutcome.Success);
            var next = new StepGate(IntentOutcome.Success);
            await using var fixture = new HostedMissionFixture(execute: (execution, ct) => execution.IntentId switch
            {
                "wait-first" => first.ExecuteAsync(ct),
                "wait-next" => next.ExecuteAsync(ct),
                _ => throw new InvalidOperationException(execution.IntentId)
            });
            await using var link = new MissionLoopback();
            await using HostedMissionClient client = await fixture.OpenSignedAsync(link).ConfigureAwait(false);
            RobotIntentControllerClient controller = await DiscoverSignedAsync(client, fixture.Telemetry)
                .ConfigureAwait(false);
            await using CommandAuthorityLease authority = await controller.RequestAuthorityAsync()
                .ConfigureAwait(false);
            await AssertHolderAsync(client.Session, controller, authority).ConfigureAwait(false);
            var mission = new MissionDataType
            {
                MissionId = "waiting-release",
                MissionUpdateId = 11,
                Steps = [ScheduledWait("first", 1), ScheduledWait("next", 2, released: false)],
                Transitions = []
            };
            try
            {
                NodeId node = await SubmitAsync(controller, mission).ConfigureAwait(false);
                await first.Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                MissionSnapshot running = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Executing).ConfigureAwait(false);
                Assert.That(running.CurrentStepId, Is.EqualTo("first"));
                NodeId predecessor = running.Mission.Steps[0].Operation;
                Assert.That(predecessor.IsNull, Is.False);
                Assert.That(running.Mission.Steps[1].Operation.IsNull, Is.True);
                first.Release();

                MissionSnapshot waiting = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.WaitingForRelease).ConfigureAwait(false);
                AssertDefinition(waiting, mission, 1);
                Assert.That(waiting.Mission.Steps[0].Status, Is.EqualTo(ExecutionStateEnum.Succeeded));
                Assert.That(waiting.Mission.Steps[0].Operation, Is.EqualTo(predecessor));
                Assert.That(waiting.CurrentStepId, Is.Empty);
                Assert.That(waiting.ActiveStepIds, Is.Empty);
                Assert.That(waiting.Mission.Steps[1].Status, Is.EqualTo(ExecutionStateEnum.Accepted));
                Assert.That(waiting.Mission.Steps[1].Operation.IsNull, Is.True);
                Assert.That(next.Started.IsCompleted, Is.False);
                string[] predecessorOnly = ["start:wait-first", "end:wait-first"];
                Assert.That(fixture.Dispatches, Is.EqualTo(predecessorOnly));

                var invalid = ScheduledWait("next", 2);
                invalid.Intent = new LinearMoveIntentDataType { IntentId = "unsupported" };
                ClientMissionUpdateOutcome rejected = await controller.Transport.UpdateMissionAsync(
                    mission.MissionId!, 12, [mission.Steps[0], invalid]).ConfigureAwait(false);
                Assert.That(rejected.Result, Is.EqualTo(MissionUpdateResultEnum.Rejected));
                Assert.That(rejected.Message.Text, Is.Not.Null.And.Not.Empty);
                MissionSnapshot unchanged = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.WaitingForRelease, stable: true).ConfigureAwait(false);
                AssertUnchanged(waiting, unchanged);
                Assert.That(next.Started.IsCompleted, Is.False);
                Assert.That(fixture.Dispatches, Is.EqualTo(predecessorOnly));

                mission.MissionUpdateId = 12;
                mission.Steps[1].Released = true;
                ClientMissionUpdateOutcome accepted = await controller.Transport.UpdateMissionAsync(
                    mission.MissionId!, 12, mission.Steps).ConfigureAwait(false);
                Assert.That(accepted.Result, Is.EqualTo(MissionUpdateResultEnum.Accepted), accepted.Message.Text);
                await next.Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                MissionSnapshot resumed = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Executing).ConfigureAwait(false);
                AssertDefinition(resumed, mission, 2);
                Assert.That(resumed.CurrentStepId, Is.EqualTo("next"));
                Assert.That(resumed.Mission.Steps[0].Operation, Is.EqualTo(predecessor));
                Assert.That(resumed.Mission.Steps[1].Status, Is.EqualTo(ExecutionStateEnum.Executing));
                Assert.That(resumed.Mission.Steps[1].Operation.IsNull, Is.False);
                Assert.That(resumed.Mission.Steps[1].Operation, Is.Not.EqualTo(predecessor));
                next.Release();
                MissionSnapshot completed = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Succeeded).ConfigureAwait(false);
                AssertDefinition(completed, mission, 2);
                Assert.That(completed.Result!.CompletedSteps, Is.EqualTo(2u));
                Assert.That(completed.Mission.Steps[1].Status, Is.EqualTo(ExecutionStateEnum.Succeeded));
                Assert.That(completed.Mission.Steps[1].Operation, Is.EqualTo(resumed.Mission.Steps[1].Operation));
                string[] both = [.. predecessorOnly, "start:wait-next", "end:wait-next"];
                Assert.That(fixture.Dispatches, Is.EqualTo(both));
                link.AssertGoodCalls(4); // Grant, submit, refuse, retry
            }
            finally
            {
                first.Release();
                next.Release();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SignedJoinStartsOnlyAfterTheSelectedPredecessorFinishes(bool entryFails)
        {
            var entry = new StepGate(entryFails
                ? IntentOutcome.Fail(IntentFailureEnum.Other, "entry failed")
                : IntentOutcome.Success);
            var fallback = new StepGate(IntentOutcome.Success);
            var join = new StepGate(IntentOutcome.Success);
            await using var fixture = new HostedMissionFixture(enableBranching: true, execute: (execution, ct) =>
                execution.IntentId switch
                {
                    "wait-entry" => entry.ExecuteAsync(ct),
                    "wait-recovery" => fallback.ExecuteAsync(ct),
                    "wait-join" => join.ExecuteAsync(ct),
                    _ => throw new InvalidOperationException(execution.IntentId)
                });
            await using var link = new MissionLoopback();
            await using HostedMissionClient client = await fixture.OpenSignedAsync(link).ConfigureAwait(false);
            RobotIntentControllerClient controller = await DiscoverSignedAsync(
                client, fixture.Telemetry, branching: true).ConfigureAwait(false);
            await using CommandAuthorityLease authority = await controller.RequestAuthorityAsync()
                .ConfigureAwait(false);
            await AssertHolderAsync(client.Session, controller, authority).ConfigureAwait(false);
            var mission = new MissionDataType
            {
                MissionId = "alternative-join",
                Steps = [ScheduledWait("entry", 1), ScheduledWait("recovery", 2), ScheduledWait("join", 3)],
                Transitions = [Transition("entry", "join"), Transition("recovery", "join")]
            };
            mission.Steps[0].ErrorPolicy = ErrorPolicyEnum.Fallback;
            mission.Steps[0].FallbackStepId = "recovery";
            try
            {
                NodeId node = await SubmitAsync(controller, mission).ConfigureAwait(false);
                await entry.Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                MissionSnapshot initial = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Executing).ConfigureAwait(false);
                Assert.That(initial.ActiveStepIds.ToArray(), Is.EqualTo((string[])["entry"]));
                Assert.That(initial.Mission.Transitions, Has.Count.EqualTo(2));
                Assert.That(initial.Mission.Transitions[0].IsEqual(mission.Transitions[0]), Is.True);
                Assert.That(initial.Mission.Transitions[1].IsEqual(mission.Transitions[1]), Is.True);
                Assert.That(initial.Mission.Steps[0].ErrorPolicy, Is.EqualTo(ErrorPolicyEnum.Fallback));
                Assert.That(initial.Mission.Steps[0].FallbackStepId, Is.EqualTo("recovery"));
                Assert.That(initial.Mission.Steps[0].Status, Is.EqualTo(ExecutionStateEnum.Executing));
                Assert.That(initial.Mission.Steps[0].Operation.IsNull, Is.False);
                Assert.That(initial.Mission.Steps[1].Operation.IsNull, Is.True);
                Assert.That(initial.Mission.Steps[2].Operation.IsNull, Is.True);
                Assert.That(fallback.Started.IsCompleted, Is.False);
                Assert.That(join.Started.IsCompleted, Is.False);
                entry.Release();

                NodeId recoveryNode = NodeId.Null;
                if (entryFails)
                {
                    await fallback.Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    MissionSnapshot recovering = await ReadAtStateAsync(client.Session, controller, node,
                        ExecutionStateEnum.Executing).ConfigureAwait(false);
                    Assert.That(recovering.Mission.Steps[0].Status, Is.EqualTo(ExecutionStateEnum.Failed));
                    Assert.That(recovering.ActiveStepIds.ToArray(), Is.EqualTo((string[])["recovery"]));
                    Assert.That(recovering.Mission.Steps[1].Status, Is.EqualTo(ExecutionStateEnum.Executing));
                    recoveryNode = recovering.Mission.Steps[1].Operation;
                    Assert.That(recoveryNode.IsNull, Is.False);
                    Assert.That(recovering.Mission.Steps[2].Operation.IsNull, Is.True);
                    Assert.That(join.Started.IsCompleted, Is.False);
                    fallback.Release();
                }
                await join.Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                MissionSnapshot joining = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Executing).ConfigureAwait(false);
                Assert.That(joining.ActiveStepIds.ToArray(), Is.EqualTo((string[])["join"]));
                Assert.That(joining.Mission.Steps[0].Operation, Is.EqualTo(initial.Mission.Steps[0].Operation));
                Assert.That(joining.Mission.Steps[0].Status,
                    Is.EqualTo(entryFails ? ExecutionStateEnum.Failed : ExecutionStateEnum.Succeeded));
                Assert.That(joining.Mission.Steps[1].Operation, Is.EqualTo(recoveryNode));
                Assert.That(joining.Mission.Steps[1].Status,
                    Is.EqualTo(entryFails ? ExecutionStateEnum.Succeeded : ExecutionStateEnum.Accepted));
                Assert.That(joining.Mission.Steps[2].Operation.IsNull, Is.False);
                Assert.That(joining.Mission.Steps[2].Status, Is.EqualTo(ExecutionStateEnum.Executing));
                join.Release();
                MissionSnapshot completed = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Succeeded).ConfigureAwait(false);
                Assert.That(completed.Mission.Steps[1].Operation, Is.EqualTo(recoveryNode));
                Assert.That(completed.Mission.Steps[2].Operation, Is.EqualTo(joining.Mission.Steps[2].Operation));
                Assert.That(completed.Mission.Steps[2].Status, Is.EqualTo(ExecutionStateEnum.Succeeded));
                Assert.That(fallback.Started.IsCompleted, Is.EqualTo(entryFails));
                string[] expected = entryFails
                    ? ["start:wait-entry", "end:wait-entry", "start:wait-recovery", "end:wait-recovery",
                        "start:wait-join", "end:wait-join"]
                    : ["start:wait-entry", "end:wait-entry", "start:wait-join", "end:wait-join"];
                Assert.That(fixture.Dispatches, Is.EqualTo(expected));
                link.AssertGoodCalls(2); // Grant and submit
            }
            finally
            {
                entry.Release();
                fallback.Release();
                join.Release();
            }
        }

        private static MissionStepDataType ScheduledWait(string id, uint sequence, bool released = true)
        {
            MissionStepDataType step = Step(id, sequence);
            step.Released = released;
            step.Intent = new WaitIntentDataType { IntentId = "wait-" + id, Duration = sequence * 1.5 };
            return step;
        }

        private static async Task<NodeId> SubmitAsync(RobotIntentControllerClient controller, MissionDataType mission)
        {
            MissionSubmissionResult result = await controller.SubmitMissionAsync(mission).ConfigureAwait(false);
            Assert.That(result.Accepted, Is.True, result.Message.Text);
            Assert.That(result.MissionId, Is.EqualTo(mission.MissionId));
            Assert.That(result.Operation.IsNull, Is.False);
            return result.Operation;
        }

        private static async Task AssertActiveMissionAsync(ISession session, RobotIntentControllerClient controller,
            RobotIntentControllerState state, NodeId expected)
        {
            Assert.That(state.ActiveMission.Available, Is.True);
            Assert.That(state.ActiveMission.Value, Is.EqualTo(expected));
            NodeId array = await controller.Transport.ResolveChildAsync(state.ControllerId, "ActiveMissions")
                .ConfigureAwait(false);
            Assert.That(array.IsNull, Is.False);
            DataValue value = await session.ReadValueAsync(array).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<NodeId> nodes), Is.True);
            Assert.That(nodes.ToArray(), Is.EqualTo(expected.IsNull ? Array.Empty<NodeId>() : [expected]));
        }

        private static async Task<MissionSnapshot> ReadAtStateAsync(ISession session,
            RobotIntentControllerClient controller, NodeId node, ExecutionStateEnum expected,
            bool stable = false, NodeId? unrelated = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            MissionSnapshot snapshot;
            do
            {
                timeout.Token.ThrowIfCancellationRequested();
                snapshot = await controller.Transport.ReadMissionSnapshotAsync(node, timeout.Token)
                    .ConfigureAwait(false);
            }
            while (!stable &&
                snapshot.ExecutionState != expected &&
                !RobotIntentRules.IsTerminal(snapshot.ExecutionState));
            Assert.That(snapshot.ExecutionState, Is.EqualTo(expected), snapshot.FailureMessage.Text);
            bool completed = expected is ExecutionStateEnum.Succeeded or ExecutionStateEnum.Failed;
            NodeId id = node;
            foreach (string name in new[] { "CurrentState", "Id" })
            {
                (ArrayOf<ArrayOf<ReferenceDescription>> results, _) = await session.ManagedBrowseAsync(
                    null, null, [id], 0, BrowseDirection.Forward,
                    global::Opc.Ua.ReferenceTypeIds.HierarchicalReferences,
                    includeSubtypes: true, (uint)NodeClass.Variable, timeout.Token).ConfigureAwait(false);
                ReferenceDescription child = results[0].ToList()
                    .Single(r => r.BrowseName == new QualifiedName(name, 0));
                id = ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
            }
            DataValue value = await session.ReadValueAsync(id, timeout.Token).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out NodeId stateId), Is.True);
            Assert.That(stateId, Is.EqualTo(new NodeId(completed
                ? global::Opc.Ua.Objects.ProgramStateMachineType_Halted
                : global::Opc.Ua.Objects.ProgramStateMachineType_Running, 0)));

            RobotIntentControllerState state = await controller.ReadStateAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(state.ControlOwner.Available, Is.True);
            Assert.That(state.ControlOwner.Value, Is.EqualTo(session.SessionId));
            Assert.That(state.Missions.ToList().Select(m => m.NodeId), Is.EqualTo(new[] { node }));
            await AssertActiveMissionAsync(session, controller, state, completed ? NodeId.Null : node)
                .ConfigureAwait(false);
            var operations = snapshot.Mission.Steps.ToList().Select(s => s.Operation).Where(op => !op.IsNull).ToList();
            if (unrelated is NodeId direct)
            {
                operations.Add(direct);
            }
            Assert.That(state.Operations.ToList().Select(o => o.NodeId), Is.EquivalentTo(operations));
            return snapshot;
        }

        private static void AssertDefinition(MissionSnapshot observed, MissionDataType expected, uint released)
        {
            Assert.That(observed.MissionId, Is.EqualTo(expected.MissionId));
            Assert.That(observed.Mission.MissionId, Is.EqualTo(expected.MissionId));
            Assert.That(observed.MissionUpdateId, Is.EqualTo(expected.MissionUpdateId));
            Assert.That(observed.Mission.MissionUpdateId, Is.EqualTo(expected.MissionUpdateId));
            Assert.That(observed.ReleasedStepCount, Is.EqualTo(released));
            Assert.That(observed.Mission.Transitions, Is.Empty);
            Assert.That(observed.Mission.Steps, Has.Count.EqualTo(expected.Steps.Count));
            for (int i = 0; i < expected.Steps.Count; i++)
            {
                MissionStepDataType actual = observed.Mission.Steps[i];
                var definition = (MissionStepDataType)actual.Clone();
                // Status and Operation are observations. Compare them independently at a stable gate.
                definition.Status = expected.Steps[i].Status;
                definition.Operation = expected.Steps[i].Operation;
                Assert.That(definition.IsEqual(expected.Steps[i]), Is.True, $"Step definition at {i}");
            }
        }

        private static void AssertUnchanged(MissionSnapshot before, MissionSnapshot after)
        {
            AssertDefinition(after, before.Mission, before.ReleasedStepCount);
            Assert.That(after.MissionUpdateId, Is.EqualTo(before.MissionUpdateId));
            Assert.That(after.Mission.IsEqual(before.Mission), Is.True, "Runtime status and operation references");
            Assert.That(after.CurrentStepId, Is.EqualTo(before.CurrentStepId));
            Assert.That(after.ActiveStepIds.ToArray(), Is.EqualTo(before.ActiveStepIds.ToArray()));
        }

        /// <summary>
        /// Hold each child across independent mission and operation reads. The second
        /// child can fail only after admission, so its cause must survive the abort.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SignedMissionStepsTrackTheirOperationsThroughSuccessOrAbort(bool failSecond)
        {
            const string cause = "simulated workspace limit";
            StepGate[] gates =
            [
                new(IntentOutcome.Success),
                new(failSecond
                    ? IntentOutcome.Fail(IntentFailureEnum.SafetyLimitExceeded, cause)
                    : IntentOutcome.Success),
                new(IntentOutcome.Success)
            ];
            var mission = new MissionDataType
            {
                MissionId = "sequential",
                Steps = [ScheduledWait("first", 1), ScheduledWait("second", 2), ScheduledWait("third", 3)],
                Transitions = []
            };
            await using var fixture = new HostedMissionFixture(execute: (execution, ct) =>
                execution.IntentId switch
                {
                    "wait-first" => gates[0].ExecuteAsync(ct),
                    "wait-second" => gates[1].ExecuteAsync(ct),
                    "wait-third" => gates[2].ExecuteAsync(ct),
                    _ => throw new InvalidOperationException(execution.IntentId)
                });
            await using var link = new MissionLoopback();
            await using HostedMissionClient client = await fixture.OpenSignedAsync(link).ConfigureAwait(false);
            RobotIntentControllerClient controller = await DiscoverSignedAsync(client, fixture.Telemetry)
                .ConfigureAwait(false);
            await using CommandAuthorityLease authority = await controller.RequestAuthorityAsync()
                .ConfigureAwait(false);
            await AssertHolderAsync(client.Session, controller, authority).ConfigureAwait(false);
            int count = failSecond ? 2 : 3;
            var operations = new NodeId[count];
            try
            {
                NodeId node = await SubmitAsync(controller, mission).ConfigureAwait(false);
                for (int i = 0; i < count; i++)
                {
                    await gates[i].Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    MissionSnapshot running = await ReadAtStateAsync(client.Session, controller, node,
                        ExecutionStateEnum.Executing).ConfigureAwait(false);
                    AssertDefinition(running, mission, 3);
                    Assert.That(running.CurrentStepId, Is.EqualTo(mission.Steps[i].StepId));
                    Assert.That(running.ActiveStepIds.ToArray(), Is.EqualTo(new[] { mission.Steps[i].StepId }));
                    operations[i] = running.Mission.Steps[i].Operation;
                    for (int j = 0; j <= i; j++)
                    {
                        await CheckChildAsync(running, j, j == i
                            ? ExecutionStateEnum.Executing : ExecutionStateEnum.Succeeded).ConfigureAwait(false);
                    }
                    for (int j = i + 1; j < gates.Length; j++)
                    {
                        Assert.That(running.Mission.Steps[j].Operation.IsNull, Is.True);
                        Assert.That(gates[j].Started.IsCompleted, Is.False);
                    }
                    gates[i].Release();
                }
                ExecutionStateEnum expected = failSecond ? ExecutionStateEnum.Failed : ExecutionStateEnum.Succeeded;
                MissionSnapshot terminal = await ReadAtStateAsync(client.Session, controller, node, expected)
                    .ConfigureAwait(false);
                AssertDefinition(terminal, mission, 3);
                Assert.That(operations, Is.Unique);
                for (int i = 0; i < count; i++)
                {
                    await CheckChildAsync(terminal, i, i == 1 ? expected : ExecutionStateEnum.Succeeded)
                        .ConfigureAwait(false);
                }
                IntentFailureEnum failure = failSecond ? IntentFailureEnum.SafetyLimitExceeded : IntentFailureEnum.None;
                Assert.That(terminal.ActiveStepIds, Is.Empty);
                Assert.That(terminal.Failure, Is.EqualTo(failure));
                Assert.That(terminal.Result!.State, Is.EqualTo(expected));
                Assert.That(terminal.Result.MissionId, Is.EqualTo(mission.MissionId));
                Assert.That(terminal.Result.CompletedSteps, Is.EqualTo((uint)count));
                Assert.That(terminal.Result.Failure, Is.EqualTo(failure));
                Assert.That(terminal.Result.FailedStepId, Is.EqualTo(failSecond ? "second" : string.Empty));
                Assert.That(terminal.Result.FailedOperation, Is.EqualTo(failSecond ? operations[1] : NodeId.Null));
                if (failSecond)
                {
                    Assert.That(terminal.FailureMessage.Text, Is.EqualTo(cause));
                    Assert.That(terminal.Result.Message.Text, Is.EqualTo(cause));
                    Assert.That(terminal.Mission.Steps[2].Operation.IsNull, Is.True);
                    Assert.That(gates[2].Started.IsCompleted, Is.False);
                }
                string[] dispatches = ["start:wait-first", "end:wait-first", "start:wait-second", "end:wait-second"];
                Assert.That(fixture.Dispatches, Is.EqualTo(failSecond
                    ? dispatches : [.. dispatches, "start:wait-third", "end:wait-third"]));
                link.AssertGoodCalls(2);
            }
            finally
            {
                foreach (StepGate gate in gates)
                {
                    gate.Release();
                }
            }

            async Task CheckChildAsync(MissionSnapshot snapshot, int index, ExecutionStateEnum expected)
            {
                MissionStepDataType step = snapshot.Mission.Steps[index];
                Assert.That(step.Operation.IsNull, Is.False);
                Assert.That(step.Operation, Is.EqualTo(operations[index]));
                Assert.That(step.Status, Is.EqualTo(expected));
                IntentOperationSnapshot child = await controller.Transport.ReadOperationSnapshotAsync(step.Operation)
                    .ConfigureAwait(false);
                Assert.That(child.IntentId, Is.EqualTo(mission.Steps[index].Intent.IntentId));
                Assert.That(child.ExecutionState, Is.EqualTo(expected));
                if (expected != ExecutionStateEnum.Executing)
                {
                    Assert.That(child.Result.IntentId, Is.EqualTo(child.IntentId));
                    Assert.That(child.Result.State, Is.EqualTo(expected));
                    Assert.That(child.Result.Failure, Is.EqualTo(expected == ExecutionStateEnum.Failed
                        ? IntentFailureEnum.SafetyLimitExceeded : IntentFailureEnum.None));
                    if (expected == ExecutionStateEnum.Failed)
                    {
                        Assert.That(child.Result.Message.Text, Is.EqualTo(cause));
                    }
                }
            }
        }

        [Test]
        public async Task SignedHorizonCommitsOnlyTheValidRevisionWhileTheFirstStepIsGated()
        {
            var first = new StepGate(IntentOutcome.Success);
            await using var fixture = new HostedMissionFixture(execute: (execution, ct) =>
                execution.IntentId == "wait-first"
                    ? first.ExecuteAsync(ct)
                    : ValueTask.FromResult(IntentOutcome.Success));
            await using var link = new MissionLoopback();
            await using HostedMissionClient client = await fixture.OpenSignedAsync(link).ConfigureAwait(false);
            RobotIntentControllerClient controller = await DiscoverSignedAsync(client, fixture.Telemetry)
                .ConfigureAwait(false);
            await using CommandAuthorityLease authority = await controller.RequestAuthorityAsync()
                .ConfigureAwait(false);
            await AssertHolderAsync(client.Session, controller, authority).ConfigureAwait(false);

            const string id = "replace-two-held";
            var mission = new MissionDataType
            {
                MissionId = id,
                MissionUpdateId = 20,
                Steps =
                [
                    ScheduledWait("first", 1), ScheduledWait("second", 2),
                    ScheduledWait("discard-a", 3, released: false), ScheduledWait("discard-b", 4, released: false)
                ],
                Transitions = []
            };
            try
            {
                NodeId node = await SubmitAsync(controller, mission).ConfigureAwait(false);
                await first.Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                MissionSnapshot initial = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Executing).ConfigureAwait(false);
                AssertDefinition(initial, mission, 2);
                NodeId running = initial.Mission.Steps[0].Operation;
                Assert.That(running.IsNull, Is.False);
                AssertOnlyFirstRunning(initial);

                MissionStepDataType a = mission.Steps[0];
                MissionStepDataType b = mission.Steps[1];
                MissionStepDataType c = mission.Steps[2];
                MissionStepDataType d = mission.Steps[3];
                var edited = (MissionStepDataType)b.Clone();
                ((WaitIntentDataType)edited.Intent).Duration = 8.5;
                await RefuseAsync(initial, 21, [a, edited, c, d], MissionUpdateResultEnum.BaseConflict, "payload")
                    .ConfigureAwait(false);
                await RefuseAsync(initial, 21, [a, c, d], MissionUpdateResultEnum.BaseConflict, "removal")
                    .ConfigureAwait(false);
                await RefuseAsync(initial, 21, [b, a, c, d], MissionUpdateResultEnum.BaseConflict, "swap")
                    .ConfigureAwait(false);
                MissionStepDataType duplicate = ScheduledWait("distinct-intent", 3, released: false);
                duplicate.StepId = a.StepId;
                await RefuseAsync(initial, 21, [a, b, duplicate, d], MissionUpdateResultEnum.Rejected, "duplicate")
                    .ConfigureAwait(false);

                var replacement = new MissionDataType
                {
                    MissionId = id,
                    MissionUpdateId = 21,
                    Steps = [a, b, ScheduledWait("replacement", 5)],
                    Transitions = []
                };
                ClientMissionUpdateOutcome accepted = await controller.Transport.UpdateMissionAsync(
                    id, 21, replacement.Steps).ConfigureAwait(false);
                Assert.That(accepted.Result, Is.EqualTo(MissionUpdateResultEnum.Accepted), accepted.Message.Text);
                MissionSnapshot committed = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Executing).ConfigureAwait(false);
                AssertDefinition(committed, replacement, 3);
                AssertOnlyFirstRunning(committed);

                // The higher-level controller caches accepted revisions. Exercise the server on both replays.
                await RefuseAsync(committed, 21, replacement.Steps, MissionUpdateResultEnum.Outdated, "equal")
                    .ConfigureAwait(false);
                await RefuseAsync(committed, 21, [.. replacement.Steps, ScheduledWait("extra", 6)],
                    MissionUpdateResultEnum.Outdated, "equal with new suffix").ConfigureAwait(false);
                await RefuseAsync(committed, 20, [.. replacement.Steps, ScheduledWait("late", 6)],
                    MissionUpdateResultEnum.Outdated, "lower").ConfigureAwait(false);
                link.AssertGoodCalls(10); // Grant, submit, four refusals, commit and three stale updates

                first.Release();
                MissionSnapshot completed = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Succeeded).ConfigureAwait(false);
                AssertDefinition(completed, replacement, 3);
                Assert.That(completed.Result!.CompletedSteps, Is.EqualTo(3u));
                Assert.That(completed.Mission.Steps[0].Operation, Is.EqualTo(running));
                Assert.That(completed.Mission.Steps.ToList().Select(s => s.Operation), Is.Unique);
                foreach (MissionStepDataType step in completed.Mission.Steps)
                {
                    Assert.That(step.Status, Is.EqualTo(ExecutionStateEnum.Succeeded));
                    Assert.That(step.Operation.IsNull, Is.False);
                }
                string[] expected =
                [
                    "start:wait-first", "end:wait-first", "start:wait-second", "end:wait-second",
                    "start:wait-replacement", "end:wait-replacement"
                ];
                Assert.That(fixture.Dispatches, Is.EqualTo(expected));

                void AssertOnlyFirstRunning(MissionSnapshot snapshot)
                {
                    Assert.That(snapshot.ActiveStepIds.ToArray(), Is.EqualTo((string[])["first"]));
                    Assert.That(snapshot.CurrentStepId, Is.EqualTo("first"));
                    Assert.That(snapshot.Mission.Steps[0].Operation, Is.EqualTo(running));
                    Assert.That(snapshot.Mission.Steps[0].Status, Is.EqualTo(ExecutionStateEnum.Executing));
                    foreach (MissionStepDataType step in snapshot.Mission.Steps.ToList().Skip(1))
                    {
                        Assert.That(step.Status, Is.EqualTo(ExecutionStateEnum.Accepted));
                        Assert.That(step.Operation.IsNull, Is.True);
                    }
                    Assert.That(fixture.Dispatches, Is.EqualTo((string[])["start:wait-first"]));
                }

                async Task RefuseAsync(MissionSnapshot before, uint revision, ArrayOf<MissionStepDataType> steps,
                    MissionUpdateResultEnum expectedResult, string change)
                {
                    ClientMissionUpdateOutcome refusal = await controller.Transport.UpdateMissionAsync(
                        id, revision, steps).ConfigureAwait(false);
                    Assert.That(refusal.Result, Is.EqualTo(expectedResult), change);
                    Assert.That(refusal.Message.Text, Is.Not.Null.And.Not.Empty, change);
                    MissionSnapshot after = await ReadAtStateAsync(client.Session, controller, node,
                        ExecutionStateEnum.Executing, stable: true).ConfigureAwait(false);
                    AssertUnchanged(before, after);
                    AssertOnlyFirstRunning(after);
                }
            }
            finally
            {
                first.Release();
            }
        }

        [Test]
        public async Task SignedDirectIntentCannotSupplyMissionObservationsOnAdmissionOrUpdate()
        {
            var direct = new StepGate(IntentOutcome.Success);
            var child = new StepGate(IntentOutcome.Success);
            await using var fixture = new HostedMissionFixture(execute: (execution, ct) => execution.IntentId switch
            {
                "standalone" => direct.ExecuteAsync(ct),
                "wait-child" => child.ExecuteAsync(ct),
                _ => throw new InvalidOperationException(execution.IntentId)
            });
            await using var link = new MissionLoopback();
            await using HostedMissionClient client = await fixture.OpenSignedAsync(link).ConfigureAwait(false);
            RobotIntentControllerClient controller = await DiscoverSignedAsync(client, fixture.Telemetry)
                .ConfigureAwait(false);
            await using CommandAuthorityLease authority = await controller.RequestAuthorityAsync()
                .ConfigureAwait(false);
            await AssertHolderAsync(client.Session, controller, authority).ConfigureAwait(false);
            RobotIntentControllerState idle = await controller.ReadStateAsync().ConfigureAwait(false);
            Assert.That(idle.Operations, Is.Empty);
            Assert.That(idle.Missions, Is.Empty);
            await AssertActiveMissionAsync(client.Session, controller, idle, NodeId.Null).ConfigureAwait(false);
            try
            {
                IntentSubmissionResult submitted = await controller.TrySubmitIntentAsync(
                    new WaitIntentDataType { IntentId = "standalone", Duration = 2.5 }).ConfigureAwait(false);
                Assert.That(submitted.Accepted, Is.True, submitted.Message.Text);
                NodeId other = submitted.Operation;
                Assert.That(other.IsNull, Is.False);
                await direct.Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                RobotIntentControllerState busy = await controller.ReadStateAsync().ConfigureAwait(false);
                Assert.That(busy.ActiveIntent.Available, Is.True);
                Assert.That(busy.ActiveIntent.Value, Is.EqualTo(other));
                Assert.That(busy.Missions, Is.Empty);
                Assert.That(busy.Operations.ToList().Select(o => o.NodeId), Is.EqualTo(new[] { other }));
                await AssertActiveMissionAsync(client.Session, controller, busy, NodeId.Null).ConfigureAwait(false);
                await AssertExecutingOperationAsync(other, "standalone").ConfigureAwait(false);
                direct.Release();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                IntentOperationSnapshot prior;
                do
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    prior = await controller.Transport.ReadOperationSnapshotAsync(other, timeout.Token)
                        .ConfigureAwait(false);
                }
                while (!RobotIntentRules.IsTerminal(prior.ExecutionState));
                Assert.That(prior.ExecutionState, Is.EqualTo(ExecutionStateEnum.Succeeded));

                MissionStepDataType step = ScheduledWait("child", 1);
                step.Status = ExecutionStateEnum.Succeeded;
                step.Operation = other;
                var mission = new MissionDataType
                {
                    MissionId = "owned-observations",
                    MissionUpdateId = 31,
                    Steps = [step],
                    Transitions = []
                };
                NodeId node = await SubmitAsync(controller, mission).ConfigureAwait(false);
                await child.Started.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                MissionSnapshot before = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Executing, unrelated: other).ConfigureAwait(false);
                AssertDefinition(before, mission, 1);
                MissionStepDataType live = before.Mission.Steps[0];
                Assert.That(live.Status, Is.EqualTo(ExecutionStateEnum.Executing));
                Assert.That(live.Operation.IsNull, Is.False);
                Assert.That(live.Operation, Is.Not.EqualTo(other));
                await AssertExecutingOperationAsync(live.Operation, "wait-child").ConfigureAwait(false);

                var proposed = (MissionStepDataType)live.Clone();
                proposed.Status = ExecutionStateEnum.Succeeded;
                proposed.Operation = other;
                ClientMissionUpdateOutcome outcome = await controller.Transport.UpdateMissionAsync(
                    before.MissionId, 32, [proposed]).ConfigureAwait(false);
                Assert.That(outcome.Result, Is.EqualTo(MissionUpdateResultEnum.Accepted), outcome.Message.Text);
                MissionSnapshot after = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Executing, stable: true, unrelated: other).ConfigureAwait(false);
                mission.MissionUpdateId = 32;
                AssertDefinition(after, mission, 1);
                Assert.That(after.Mission.Steps[0].Status, Is.EqualTo(live.Status));
                Assert.That(after.Mission.Steps[0].Operation, Is.EqualTo(live.Operation));
                await AssertExecutingOperationAsync(live.Operation, "wait-child").ConfigureAwait(false);
                child.Release();
                MissionSnapshot completed = await ReadAtStateAsync(client.Session, controller, node,
                    ExecutionStateEnum.Succeeded, unrelated: other).ConfigureAwait(false);
                Assert.That(completed.Result!.CompletedSteps, Is.EqualTo(1u));
                string[] expected = ["start:standalone", "end:standalone", "start:wait-child", "end:wait-child"];
                Assert.That(fixture.Dispatches, Is.EqualTo(expected));
                link.AssertGoodCalls(4); // Grant, direct intent, mission and update

                async Task AssertExecutingOperationAsync(NodeId operation, string intentId)
                {
                    (ArrayOf<ArrayOf<ReferenceDescription>> results, _) = await client.Session.ManagedBrowseAsync(
                        null, null, [operation], 0, BrowseDirection.Forward,
                        global::Opc.Ua.ReferenceTypeIds.HasTypeDefinition, includeSubtypes: false,
                        (uint)NodeClass.ObjectType, CancellationToken.None).ConfigureAwait(false);
                    var type = ExpandedNodeId.ToNodeId(results[0].ToList().Single().NodeId,
                        client.Session.NamespaceUris);
                    Assert.That(type, Is.EqualTo(ExpandedNodeId.ToNodeId(
                        Opc.Ua.RobotIntent.ObjectTypeIds.IntentOperationType, client.Session.NamespaceUris)));
                    IntentOperationSnapshot current = await controller.Transport.ReadOperationSnapshotAsync(operation)
                        .ConfigureAwait(false);
                    Assert.That(current.IntentId, Is.EqualTo(intentId));
                    Assert.That(current.ExecutionState, Is.EqualTo(ExecutionStateEnum.Executing));
                }
            }
            finally
            {
                direct.Release();
                child.Release();
            }
        }
    }
}
#endif
