// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.RobotIntent;
using Opc.Ua.RobotIntent.Server;
using Opc.Ua.Tests;
using RiDataTypeIds = Opc.Ua.RobotIntent.DataTypeIds;
using RiNamespaces = Opc.Ua.RobotIntent.Namespaces;

namespace Opc.Ua.Robotics.Tests
{
    /// <summary>
    /// Specification-compliance regression tests for the Robot Intent host.
    /// </summary>
    [TestFixture]
    public class IntentHostComplianceTests
    {
        [SetUp]
        public void SetUp()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(true);
            m_messageContext = ServiceMessageContext.Create(telemetry);
            m_messageContext.NamespaceUris.Append(RiNamespaces.RobotIntent);
            m_context = new SystemContext(telemetry)
            {
                NamespaceUris = m_messageContext.NamespaceUris,
                EncodeableFactory = m_messageContext.Factory
            };
        }

        [TearDown]
        public void TearDown()
        {
            foreach (HostHarness harness in m_harnesses)
            {
                harness.Dispose();
            }
            m_harnesses.Clear();
        }

        [Test]
        public void SubmitMissionRefusesAuthorityBeforeInspectingParameters()
        {
            HostHarness harness = CreateHost(DefaultOptions(requireAuthority: true));

            MissionAdmission admission = harness.Host.SubmitMission(
                m_context, new NodeId("unauthorised", 1), null);

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Failure, Is.EqualTo(IntentFailureEnum.ControlNotOwned));
                Assert.That(harness.Added.OfType<MissionObjectState>(), Is.Empty);
            });
        }

        [Test]
        public void SubmitMissionReportsSpecificRefusalFailures()
        {
            HostHarness mode = CreateHost(DefaultOptions(mode: OperationalModeEnum.ManualReducedSpeed));
            HostHarness capability = CreateHost(DefaultOptions(missionsSupported: false));

            MissionAdmission modeRefusal = mode.Host.SubmitMission(m_context, null, Mission());
            MissionAdmission capabilityRefusal = capability.Host.SubmitMission(m_context, null, Mission());

            Assert.Multiple(() =>
            {
                Assert.That(modeRefusal.Failure, Is.EqualTo(IntentFailureEnum.NotPermittedInMode));
                Assert.That(capabilityRefusal.Failure, Is.EqualTo(IntentFailureEnum.CapabilityNotSupported));
            });
        }

        [Test]
        public void SubmitMissionAppliesSafetyGatesBeforeCreatingAMission()
        {
            HostHarness stop = CreateHost(DefaultOptions());
            stop.Host.UpdateSafetyState(m_context, new SafetyStatus { EmergencyStopActive = true });
            HostHarness speed = CreateHost(DefaultOptions());
            speed.Host.UpdateSafetyState(m_context, new SafetyStatus
            {
                SafeSpeedLimitActive = true,
                SafeSpeedLimit = 0.1
            });

            MissionAdmission stopRefusal = stop.Host.SubmitMission(m_context, null, Mission());
            MissionAdmission speedRefusal = speed.Host.SubmitMission(
                m_context, null, Mission(Step("s1", 1, Move(1.0))));

            Assert.Multiple(() =>
            {
                Assert.That(stopRefusal.Accepted, Is.False);
                Assert.That(stopRefusal.Failure, Is.EqualTo(IntentFailureEnum.NotPermittedInMode));
                Assert.That(speedRefusal.Accepted, Is.False);
                Assert.That(speedRefusal.Failure, Is.EqualTo(IntentFailureEnum.SafetyLimitExceeded));
                Assert.That(stop.Added.Concat(speed.Added).OfType<MissionObjectState>(), Is.Empty);
            });
        }

        [Test]
        public async Task AbortingSubmissionSupersedesNonCancelableCurrentIntent()
        {
            IntentControllerHostOptions options = DefaultOptions();
            HostHarness harness = CreateHost(options);
            harness.Executor.Gate = new SemaphoreSlim(0);
            harness.Executor.HonourCancellation = true;

            IntentAdmission first = harness.Host.SubmitIntent(m_context, null, Grasp("grasp"));
            await WaitAsync(() => harness.Executor.StartedContains("grasp")).ConfigureAwait(false);

            IntentAdmission second = harness.Host.SubmitIntent(m_context, null, Move());
            await WaitAsync(() => harness.Executor.CancellationObservedCount == 1).ConfigureAwait(false);
            IntentOperationState firstNode = FindOperation(harness, first.IntentId)!;
            await WaitAsync(() => firstNode.ExecutionState!.Value == ExecutionStateEnum.Cancelled)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(second.Accepted, Is.True);
                Assert.That(firstNode.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Cancelled));
                Assert.That(firstNode.Result!.Value.Failure, Is.EqualTo(IntentFailureEnum.Superseded));
            });
        }

        [Test]
        public void SubmitMissionRefusesParallelDivergenceOnSerialHost()
        {
            HostHarness harness = CreateHost(DefaultOptions());
            MissionDataType mission = Mission(Step("s1", 1), Step("s2", 2), Step("s3", 3));
            mission.Transitions = new[]
            {
                Transition("s1", "s2", DivergenceKindEnum.Parallel, new ContentFilter()),
                Transition("s1", "s3", DivergenceKindEnum.Parallel, new ContentFilter())
            };

            MissionAdmission admission = harness.Host.SubmitMission(m_context, null, mission);

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Failure, Is.EqualTo(IntentFailureEnum.CapabilityNotSupported));
                Assert.That(harness.Added.OfType<MissionObjectState>(), Is.Empty);
            });
        }

        [Test]
        public void ParallelMissionSelectsEveryMatchingEdgeInDeclarationOrder()
        {
            ContentFilter skipped = NonEmptyFilter();
            MissionTransitionSelection selected = MissionRules.SelectTransitions(
                [
                    Transition("entry", "right", DivergenceKindEnum.Parallel, new ContentFilter()),
                    Transition("entry", "skipped", DivergenceKindEnum.Parallel, skipped),
                    Transition("other", "unrelated", DivergenceKindEnum.Parallel, new ContentFilter()),
                    Transition("entry", "left", DivergenceKindEnum.Parallel, new ContentFilter())
                ],
                "entry",
                condition => (!ReferenceEquals(condition, skipped), null));

            Assert.That(selected.Transitions.Count, Is.EqualTo(2));
            Assert.That(selected.Transitions[0].ToStepId, Is.EqualTo("right"));
            Assert.That(selected.Transitions[1].ToStepId, Is.EqualTo("left"));
            Assert.That(selected.EvaluationError, Is.Null);
        }

        [TestCase(ErrorPolicyEnum.Compensate, ErrorPolicyEnum.Compensate, false)]
        [TestCase(ErrorPolicyEnum.Compensate, ErrorPolicyEnum.Abort, false)]
        [TestCase(ErrorPolicyEnum.Abort, ErrorPolicyEnum.Compensate, false)]
        [TestCase(ErrorPolicyEnum.Compensate, ErrorPolicyEnum.Compensate, true)]
        public async Task ParallelFailuresDrainCompensationsWithoutReplacingTheFirstFailure(
            ErrorPolicyEnum leftPolicy, ErrorPolicyEnum rightPolicy, bool cancelRecovery)
        {
            IntentControllerHostOptions options = DefaultOptions();
            options.RetainedTerminalOperations = 1;
            HostHarness harness = CreateHost(options);
            harness.Executor.MaxConcurrentIntents = 2;
            harness.Executor.CanCancelHandler = execution => execution.IntentId == "undo-left";
            harness.Executor.OutcomeFor = execution => execution.IntentId switch
            {
                "left" => IntentOutcome.Fail(IntentFailureEnum.SafetyLimitExceeded, "left fault"),
                "right" => IntentOutcome.Fail(IntentFailureEnum.Other, "right fault"),
                "undo-left" => IntentOutcome.Fail(IntentFailureEnum.Timeout, "recovery fault"),
                _ => IntentOutcome.Success
            };
            using var left = new SemaphoreSlim(0);
            using var right = new SemaphoreSlim(0);
            using var undo = new SemaphoreSlim(0);
            harness.Host.BeforeExecuteAsync = (id, ct) => id switch
            {
                "left" => new ValueTask(left.WaitAsync(ct)),
                "right" => new ValueTask(right.WaitAsync(ct)),
                "undo-left" => new ValueTask(undo.WaitAsync(ct)),
                _ => default
            };
            MissionDataType mission = ParallelMission(Step("undo-left", 4), Step("undo-right", 5));
            mission.Steps[1].ErrorPolicy = leftPolicy;
            mission.Steps[1].FallbackStepId = "undo-left";
            mission.Steps[2].ErrorPolicy = rightPolicy;
            mission.Steps[2].FallbackStepId = "undo-right";
            MissionAdmission admission = harness.Host.SubmitMission(m_context, null, mission);
            Assert.That(admission.Accepted, Is.True, admission.Message);
            MissionObjectState node = FindMission(harness, admission.Operation)!;
            await WaitAsync(() => node.ActiveStepIds!.Value.Count == 2).ConfigureAwait(false);
            left.Release();
            await WaitAsync(() => node.CurrentStepId!.Value == "right").ConfigureAwait(false);
            Assert.That(node.Mission!.Value!.Steps[3].Operation.IsNull, Is.True);

            right.Release();
            bool undoLeft = leftPolicy == ErrorPolicyEnum.Compensate;
            bool undoRight = rightPolicy == ErrorPolicyEnum.Compensate && !cancelRecovery;
            if (undoLeft)
            {
                await WaitAsync(() => node.CurrentStepId!.Value == "undo-left").ConfigureAwait(false);
                Assert.That(node.Mission.Value.Steps[4].Operation.IsNull, Is.True);
                if (cancelRecovery)
                {
                    Assert.That(harness.Host.CancelMission(m_context, null, admission.MissionId), Is.True);
                }
                else
                {
                    undo.Release();
                }
            }
            await WaitAsync(() => node.ExecutionState!.Value == ExecutionStateEnum.Failed).ConfigureAwait(false);
            MissionResultDataType result = node.Result!.Value!;
            CompensationOutcomeEnum expectedOutcome = !undoLeft
                ? CompensationOutcomeEnum.NotRequested
                : cancelRecovery ? CompensationOutcomeEnum.Cancelled : CompensationOutcomeEnum.Failed;
            Assert.Multiple(() =>
            {
                Assert.That(result.FailedStepId, Is.EqualTo("left"));
                Assert.That(result.Failure, Is.EqualTo(IntentFailureEnum.SafetyLimitExceeded));
                Assert.That(result.FailedOperation, Is.EqualTo(node.Mission.Value.Steps[1].Operation));
                Assert.That(result.CompletedSteps, Is.EqualTo(undoLeft && undoRight ? 5u : 4u));
                Assert.That(result.CompensationStepId, Is.EqualTo(undoLeft ? "undo-left" : string.Empty));
                Assert.That(result.CompensationOutcome, Is.EqualTo(expectedOutcome));
                Assert.That(node.Mission.Value.Steps[3].Operation.IsNull, Is.EqualTo(!undoLeft));
                Assert.That(node.Mission.Value.Steps[4].Operation.IsNull, Is.EqualTo(!undoRight));
                if (undoRight)
                {
                    Assert.That(node.Mission.Value.Steps[4].Status, Is.EqualTo(ExecutionStateEnum.Succeeded));
                }
            });
        }

        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(true, false)]
        public async Task CancellationConfirmsParallelStepStartedDuringExecutorCallback(
            bool cancelAll, bool allowRight)
        {
            HostHarness harness = CreateHost(DefaultOptions());
            harness.Executor.MaxConcurrentIntents = 2;
            harness.Executor.Gate = new SemaphoreSlim(1);
            harness.Executor.HonourCancellation = true;
            using var resume = new ManualResetEventSlim();
            var checkingLeft = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var checkedSteps = new List<string>();
            harness.Executor.CanCancelHandler = execution =>
            {
                checkedSteps.Add(execution.IntentId);
                if (execution.IntentId == "left")
                {
                    checkingLeft.TrySetResult(true);
                    return resume.Wait(TimeSpan.FromSeconds(10));
                }
                return allowRight;
            };
            MissionDataType mission = ParallelMission();
            mission.Steps[2].Released = false;
            MissionAdmission admission = harness.Host.SubmitMission(m_context, null, mission);
            Assert.That(admission.Accepted, Is.True, admission.Message);
            MissionObjectState node = FindMission(harness, admission.Operation)!;
            await WaitAsync(() => harness.Executor.StartedContains("left")).ConfigureAwait(false);

            Task<uint> cancellation = Task.Run(() => cancelAll
                ? harness.Host.CancelAll(m_context, null)
                : harness.Host.CancelMission(m_context, null, admission.MissionId) ? 1u : 0u);
            try
            {
                await checkingLeft.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                mission.Steps[2].Released = true;
                MissionUpdateOutcome update = harness.Host.UpdateMission(
                    m_context, null, admission.MissionId, 1, mission.Steps, mission.Transitions);
                Assert.That(update.Result, Is.EqualTo(MissionUpdateResultEnum.Accepted), update.Message);
                await WaitAsync(() => harness.Executor.StartedContains("right")).ConfigureAwait(false);
            }
            finally
            {
                resume.Set();
            }
            uint accepted = await cancellation.ConfigureAwait(false);
            harness.Executor.Gate.Release(2);
            await WaitAsync(() => IntentOutcome.IsTerminal(node.ExecutionState!.Value)).ConfigureAwait(false);
            ExecutionStateEnum expected = allowRight ? ExecutionStateEnum.Cancelled : ExecutionStateEnum.Succeeded;
            Assert.Multiple(() =>
            {
                Assert.That(checkedSteps, Is.EqualTo<string[]>(["left", "right"]));
                Assert.That(accepted, Is.EqualTo(allowRight ? cancelAll ? 3u : 1u : 0u));
                Assert.That(node.ExecutionState!.Value, Is.EqualTo(expected));
                Assert.That(node.Mission!.Value!.Steps[1].Status, Is.EqualTo(expected));
                Assert.That(node.Mission.Value.Steps[2].Status, Is.EqualTo(expected));
            });
        }

        [Test]
        public void ParallelMissionConditionErrorDiscardsPreviouslySelectedEdges()
        {
            ContentFilter invalid = NonEmptyFilter();
            MissionTransitionSelection selected = MissionRules.SelectTransitions(
                [
                    Transition("entry", "first", DivergenceKindEnum.Parallel, new ContentFilter()),
                    Transition("entry", "invalid", DivergenceKindEnum.Parallel, invalid)
                ],
                "entry",
                condition => ReferenceEquals(condition, invalid) ? (false, "Invalid condition.") : (true, null));

            Assert.That(selected.Transitions.IsEmpty, Is.True);
            Assert.That(selected.HasOutgoingTransitions, Is.True);
            Assert.That(selected.EvaluationError, Is.EqualTo("Invalid condition."));
        }

        [Test]
        public async Task UnresolvedMissionBranchTerminatesMissionFailed()
        {
            HostHarness harness = CreateHost(DefaultOptions());
            MissionDataType mission = Mission(Step("s1", 1), Step("s2", 2));
            mission.Transitions = new[]
            {
                Transition("s1", "s2", DivergenceKindEnum.Alternative, NonEmptyFilter())
            };

            MissionAdmission admission = harness.Host.SubmitMission(m_context, null, mission);
            Assert.That(admission.Accepted, Is.True, admission.Message);
            MissionObjectState missionNode = FindMission(harness, admission.Operation)!;
            await WaitAsync(() => missionNode.ExecutionState!.Value == ExecutionStateEnum.Failed)
                .ConfigureAwait(false);

            Assert.That(missionNode.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Failed));
        }

        [Test]
        public async Task CancelMissionReportsRefusalWhenRunningStepCannotCancel()
        {
            HostHarness harness = CreateHost(DefaultOptions());
            harness.Executor.Gate = new SemaphoreSlim(0);
            MissionAdmission admission = harness.Host.SubmitMission(
                m_context, null, Mission(Step("grasp", 1, Grasp("grasp"))));
            MissionObjectState missionNode = FindMission(harness, admission.Operation)!;
            await WaitAsync(() => harness.Executor.StartedContains("grasp")).ConfigureAwait(false);

            bool accepted = harness.Host.CancelMission(m_context, null, "m1", StopModeEnum.QuickStop);

            Assert.Multiple(() =>
            {
                Assert.That(accepted, Is.False);
                Assert.That(missionNode.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Executing));
            });
            harness.Executor.Gate.Release();
        }

        [Test]
        public async Task CancelMissionForwardsRequestedStopMode()
        {
            HostHarness harness = CreateHost(DefaultOptions());
            harness.Executor.Gate = new SemaphoreSlim(0);
            harness.Executor.HonourCancellation = true;
            harness.Host.SubmitMission(m_context, null, Mission());
            await WaitAsync(() => harness.Executor.StartedContains("s1")).ConfigureAwait(false);

            bool accepted = harness.Host.CancelMission(m_context, null, "m1", StopModeEnum.QuickStop);
            await WaitAsync(() => harness.Executor.CancellationObservedCount == 1).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(accepted, Is.True);
                Assert.That(harness.Executor.LastStopMode, Is.EqualTo(StopModeEnum.QuickStop));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AcceptedMissionCancellationWaitsForExecutorCleanup(bool cancelAll)
        {
            HostHarness harness = CreateHost(DefaultOptions());
            harness.Executor.Gate = new SemaphoreSlim(0);
            harness.Executor.HonourCancellation = true;
            var cleanup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Executor.CancellationCleanup = cleanup.Task;
            MissionAdmission admission = harness.Host.SubmitMission(m_context, null, Mission());
            Assert.That(admission.Accepted, Is.True, admission.Message);
            MissionObjectState missionNode = FindMission(harness, admission.Operation)!;
            await WaitAsync(() => harness.Executor.StartedContains("s1")).ConfigureAwait(false);

            try
            {
                uint accepted = cancelAll
                    ? harness.Host.CancelAll(m_context, null, StopModeEnum.QuickStop)
                    : harness.Host.CancelMission(m_context, null, "m1", StopModeEnum.QuickStop) ? 1u : 0u;
                await WaitAsync(() => harness.Executor.CancellationObservedCount == 1).ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(accepted, Is.EqualTo(cancelAll ? 2u : 1u));
                    Assert.That(missionNode.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Cancelling));
                    Assert.That(missionNode.ActiveStepIds!.Value.Count, Is.EqualTo(1));
                    Assert.That(missionNode.Result?.Value, Is.Null);
                });
            }
            finally
            {
                cleanup.TrySetResult(true);
            }

            await WaitAsync(() => missionNode.ExecutionState!.Value == ExecutionStateEnum.Cancelled)
                .ConfigureAwait(false);
            MissionResultDataType result = missionNode.Result!.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(result.State, Is.EqualTo(ExecutionStateEnum.Cancelled));
                Assert.That(result.CompletedSteps, Is.EqualTo(1u));
                Assert.That(result.FailedStepId, Is.Empty);
                Assert.That(result.FailedOperation.IsNull, Is.True);
                Assert.That(missionNode.ActiveStepIds!.Value.IsEmpty, Is.True);
            });
        }

        [Test]
        public async Task CancelAllLeavesMissionExecutingWhenRunningStepRefusesCancel()
        {
            HostHarness harness = CreateHost(DefaultOptions());
            harness.Executor.Gate = new SemaphoreSlim(0);
            MissionAdmission admission = harness.Host.SubmitMission(
                m_context, null, Mission(Step("grasp", 1, Grasp("grasp"))));
            MissionObjectState missionNode = FindMission(harness, admission.Operation)!;
            await WaitAsync(() => harness.Executor.StartedContains("grasp")).ConfigureAwait(false);

            uint cancelled = harness.Host.CancelAll(m_context, null, StopModeEnum.QuickStop);

            Assert.Multiple(() =>
            {
                Assert.That(cancelled, Is.Zero);
                Assert.That(missionNode.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Executing));
            });
            harness.Executor.Gate.Release();
        }

        [Test]
        public async Task RetryChecksAuthorityAndCapabilityBeforeRetriableState()
        {
            HostHarness authority = CreateHost(DefaultOptions(requireAuthority: true));
            HostHarness capability = CreateHost(DefaultOptions());
            capability.Executor.Outcome = IntentOutcome.Fail(IntentFailureEnum.Other);
            IntentAdmission submitted = capability.Host.SubmitIntent(m_context, null, Grasp("grasp"));
            IntentOperationState node = FindOperation(capability, submitted.IntentId)!;
            await WaitAsync(() => node.ExecutionState!.Value == ExecutionStateEnum.Failed).ConfigureAwait(false);

            IntentAdmission noAuthority = authority.Host.Retry(m_context, new NodeId("s1", 1), "missing");
            IntentAdmission noCapability = capability.Host.Retry(m_context, null, submitted.IntentId);

            Assert.Multiple(() =>
            {
                Assert.That(noAuthority.Failure, Is.EqualTo(IntentFailureEnum.ControlNotOwned));
                Assert.That(noCapability.Failure, Is.EqualTo(IntentFailureEnum.CapabilityNotSupported));
            });
        }

        [Test]
        public void DirectCapabilitiesMustDeclareAbortingAndDefaultPauseFalse()
        {
            var invalid = new IntentControllerHostOptions { RequireControlAuthority = false };
            invalid.Capabilities.Add(new DeclaredCapability
            {
                IntentType = RiDataTypeIds.LinearMoveIntentDataType,
                SupportedBufferModes = new[] { BufferModeEnum.Buffered }
            });
            var defaulted = new IntentControllerHostOptions { RequireControlAuthority = false };
            defaulted.Accept(RiDataTypeIds.LinearMoveIntentDataType);
            HostHarness harness = CreateHost(defaulted);
            var empty = new IntentControllerHostOptions { RequireControlAuthority = false };
            empty.Capabilities.Add(new DeclaredCapability
            {
                IntentType = RiDataTypeIds.LinearMoveIntentDataType,
                SupportedBufferModes = default
            });
            HostHarness emptyHarness = CreateHost(empty);
            LinearMoveIntentDataType blendingIntent = Move();
            blendingIntent.BufferMode = BufferModeEnum.BlendingHigh;
            IntentAdmission blending = emptyHarness.Host.SubmitIntent(m_context, null, blendingIntent);

            Assert.Multiple(() =>
            {
                Assert.Throws<ServiceResultException>(() => CreateHost(invalid));
                Assert.That(defaulted.Capabilities[0].PauseSupported, Is.False);
                Assert.That(harness.Controller.Capabilities!.SupportedIntents!.Value[0].PauseSupported, Is.False);
                Assert.That(blending.Failure, Is.EqualTo(IntentFailureEnum.CapabilityNotSupported));
            });
        }

        [Test]
        public void FastenJointRefusalNamesTheUnsupportedInteropNarrowing()
        {
            IntentControllerHostOptions options = DefaultOptions();
            options.Accept(RiDataTypeIds.FastenIntentDataType);
            HostHarness harness = CreateHost(options);

            IntentAdmission admission = harness.Host.SubmitIntent(m_context, null, new FastenIntentDataType
            {
                Joint = new NodeId("joint", 1),
                TargetTorque = 1.0
            });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Failure, Is.EqualTo(IntentFailureEnum.CapabilityNotSupported));
                Assert.That(admission.Message, Does.Contain("OPC 40450/40451"));
            });
        }

        [Test]
        public async Task ActiveMissionsAndScalarProjectionTrackTheGeneratedNodes()
        {
            HostHarness harness = CreateHost(DefaultOptions(), addActiveMission: true);
            using var gate = new SemaphoreSlim(0);
            harness.Executor.Gate = gate;

            MissionStepDataType step = Step("s1", 1);
            MissionAdmission admission = harness.Host.SubmitMission(m_context, null, Mission(step));
            try
            {
                await WaitAsync(() => harness.Controller.ActiveMissions!.Value.Count == 1).ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(admission.Accepted, Is.True);
                    Assert.That(harness.Controller.ActiveMissions!.Value[0], Is.EqualTo(admission.Operation));
                    Assert.That(harness.Controller.ActiveMission!.Value, Is.EqualTo(admission.Operation));
                });
            }
            finally
            {
                gate.Release();
            }
            await WaitAsync(() => harness.Controller.ActiveMission!.Value.IsNull).ConfigureAwait(false);
            Assert.That(harness.Controller.ActiveMissions!.Value.Count, Is.Zero);
        }

        private HostHarness CreateHost(IntentControllerHostOptions options, bool addActiveMission = false)
        {
            var controller = new IntentControllerState(null);
            controller.Create(
                m_context,
                new NodeId(Guid.NewGuid().ToString(), 1),
                new QualifiedName("Controller", 1),
                new LocalizedText("Controller"),
                true);
            if (addActiveMission)
            {
                controller.CreateOrReplaceActiveMission(m_context, null);
                controller.CreateOrReplaceActiveMissions(m_context, null);
            }
            var executor = new ScriptedExecutor();
            var added = new List<NodeState>();
            var harness = new HostHarness(controller, executor, added);
            harness.Host = new IntentControllerHost(
                controller,
                executor,
                (node, _) =>
                {
                    lock (added)
                    {
                        added.Add(node);
                    }
                    return default;
                },
                options);
            harness.Host.Start(m_context);
            m_harnesses.Add(harness);
            return harness;
        }

        private static IntentControllerHostOptions DefaultOptions(
            OperationalModeEnum mode = OperationalModeEnum.AutomaticExternal,
            bool requireAuthority = false,
            bool missionsSupported = true)
        {
            var options = new IntentControllerHostOptions
            {
                OperationalMode = mode,
                RequireControlAuthority = requireAuthority,
                MissionsSupported = missionsSupported,
                AxisCount = 6,
                MaxQueueDepth = 4
            };
            options.Accept(RiDataTypeIds.LinearMoveIntentDataType);
            options.Accept(RiDataTypeIds.GraspIntentDataType, cancelSupported: false);
            return options;
        }

        private static MissionDataType Mission(params MissionStepDataType[] steps)
        {
            return new MissionDataType
            {
                MissionId = "m1",
                Steps = steps.Length == 0 ? new[] { Step("s1", 1) } : steps
            };
        }

        private static MissionDataType ParallelMission(params MissionStepDataType[] recovery)
        {
            MissionDataType mission = Mission([Step("entry", 1), Step("left", 2), Step("right", 3), .. recovery]);
            mission.Transitions =
            [
                Transition("entry", "left", DivergenceKindEnum.Parallel, new ContentFilter()),
                Transition("entry", "right", DivergenceKindEnum.Parallel, new ContentFilter())
            ];
            foreach (MissionStepDataType step in mission.Steps)
            {
                step.Intent.BufferMode = BufferModeEnum.Buffered;
                step.Intent.BlockingMode = BlockingModeEnum.None;
            }
            return mission;
        }

        private static MissionStepDataType Step(string id, uint sequence)
        {
            return Step(id, sequence, Move(0));
        }

        private static MissionStepDataType Step(string id, uint sequence, IntentDataType intent)
        {
            intent.IntentId = id;
            return new MissionStepDataType
            {
                StepId = id,
                SequenceId = sequence,
                Released = true,
                Intent = intent
            };
        }

        private static LinearMoveIntentDataType Move(double cartesianSpeed = 0)
        {
            var intent = new LinearMoveIntentDataType
            {
                BufferMode = BufferModeEnum.Aborting,
                Target = Pose()
            };
            if (cartesianSpeed > 0)
            {
                intent.Constraints = new MotionConstraintsDataType { CartesianSpeed = cartesianSpeed };
            }
            return intent;
        }

        private static GraspIntentDataType Grasp(string id)
        {
            return new GraspIntentDataType
            {
                IntentId = id,
                BufferMode = BufferModeEnum.Aborting
            };
        }

        private static Pose3DDataType Pose()
        {
            return new Pose3DDataType
            {
                Position = new[] { 1.0, 0.0, 0.0 },
                Orientation = new[] { 0.0, 0.0, 0.0, 1.0 }
            };
        }

        private static MissionTransitionDataType Transition(
            string from,
            string to,
            DivergenceKindEnum divergence,
            ContentFilter condition)
        {
            return new MissionTransitionDataType
            {
                FromStepId = from,
                ToStepId = to,
                DivergenceKind = divergence,
                Condition = condition
            };
        }

        private static ContentFilter NonEmptyFilter()
        {
            var condition = new ContentFilter();
            condition.Push(FilterOperator.IsNull, Variant.From(false));
            return condition;
        }

        private static IntentOperationState? FindOperation(HostHarness harness, string intentId)
        {
            lock (harness.Added)
            {
                return harness.Added
                    .OfType<IntentOperationState>()
                    .FirstOrDefault(n => n.IntentId?.Value == intentId);
            }
        }

        private static MissionObjectState? FindMission(HostHarness harness, NodeId nodeId)
        {
            lock (harness.Added)
            {
                return harness.Added.OfType<MissionObjectState>().FirstOrDefault(n => n.NodeId == nodeId);
            }
        }

        private static async Task WaitAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return;
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
            Assert.Fail("timed out waiting for the expected condition");
        }

        private ServiceMessageContext m_messageContext = null!;
        private SystemContext m_context = null!;
        private readonly List<HostHarness> m_harnesses = [];

        private sealed class HostHarness(
            IntentControllerState controller,
            ScriptedExecutor executor,
            List<NodeState> added) : IDisposable
        {
            public IntentControllerState Controller { get; } = controller;
            public ScriptedExecutor Executor { get; } = executor;
            public List<NodeState> Added { get; } = added;
            public IntentControllerHost Host { get; set; } = null!;

            public void Dispose()
            {
                Host.Dispose();
            }
        }

        private sealed class ScriptedExecutor : IParallelIntentExecutor
        {
            public uint MaxConcurrentIntents { get; set; } = 1;
            public Func<IntentExecution, bool>? CanCancelHandler { get; set; }
            public Func<IntentExecution, IntentOutcome>? OutcomeFor { get; set; }
            public List<string> Started { get; } = [];
            public SemaphoreSlim? Gate { get; set; }
            public bool HonourCancellation { get; set; }
            public Task? CancellationCleanup { get; set; }
            public IntentOutcome Outcome { get; set; } = IntentOutcome.Success;
            public StopModeEnum LastStopMode { get; private set; }
            public int CancellationObservedCount => Volatile.Read(ref m_cancellationObservedCount);

            public bool StartedContains(string intentId)
            {
                lock (Started)
                {
                    return Started.Contains(intentId);
                }
            }

            public async ValueTask<IntentOutcome> ExecuteAsync(
                IntentExecution execution, CancellationToken cancellationToken)
            {
                lock (Started)
                {
                    Started.Add(execution.Intent.IntentId ?? execution.IntentId);
                }

                if (Gate != null)
                {
                    try
                    {
                        await Gate.WaitAsync(
                            HonourCancellation ? cancellationToken : CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        LastStopMode = execution.StopMode;
                        Interlocked.Increment(ref m_cancellationObservedCount);
                        if (CancellationCleanup is { } cleanup)
                        {
                            await cleanup.ConfigureAwait(false);
                        }
                        return new IntentOutcome { State = ExecutionStateEnum.Cancelled };
                    }
                }

                return OutcomeFor?.Invoke(execution) ?? Outcome;
            }

            public bool CanCancel(IntentExecution execution)
            {
                return CanCancelHandler?.Invoke(execution) ?? true;
            }

            public ArrayOf<string> GetParallelResourceClaims(IntentDataType intent)
            {
                return [intent.IntentId!];
            }

            private int m_cancellationObservedCount;
        }
    }
}
