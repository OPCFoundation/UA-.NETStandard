// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.RobotIntent;
using Opc.Ua.RobotIntent.Server;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using RiNamespaces = Opc.Ua.RobotIntent.Namespaces;

namespace Opc.Ua.Robotics.Tests
{
    /// <summary>
    /// Exercises mission browseability, retention, step IntentId correlation,
    /// duplicate refusal, and authoritative failure/message.
    /// </summary>
    [TestFixture]
    public class IntentMissionHostTests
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

            m_controller = CreateController("Controller");
            m_executor = new ScriptedExecutor();
            m_clock = new RetentionClock();
            m_added.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            m_host?.Dispose();
        }

        [Test]
        public async Task MissionIsVisibleWhileExecuting()
        {
            m_executor.Gate = new SemaphoreSlim(0);
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(m_context, null, SimpleMission("m-visible"));

            Assert.That(admission.Accepted, Is.True, "submission should be accepted");
            Assert.That(admission.MissionId, Is.EqualTo("m-visible"));
            Assert.That(admission.Operation.IsNull, Is.False, "must return a node");

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null, "mission node should be browsable");

            m_executor.Gate.Release();
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? terminal = FindMissionNode(admission.Operation);
            Assert.That(terminal, Is.Not.Null, "terminal mission should be retained");
        }

        [Test]
        public async Task CancellationBeforeFirstStepStartsItsOwnGuaranteedWindow()
        {
            IntentControllerHostOptions options = Options();
            options.MinimumResultRetentionDuration = 1000;
            options.MaxHeldMissions = 1;
            m_host = NewHost(options);
            MissionDataType pending = SimpleMission("pending");
            pending.Steps[0].Released = false;
            MissionAdmission first = m_host.SubmitMission(m_context, null, pending);
            Assert.That(first.Accepted, Is.True, first.Message);
            MissionObjectState node = FindMissionNode(first.Operation)!;
            m_clock.Advance(2000);
            Assert.That((await m_host.DeleteInvocationAsync(node).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(m_host.CancelMission(m_context, null, first.MissionId), Is.True);
            var result = (MissionResultDataType)node.Result!.Value!.Clone();
            Assert.That(result.State, Is.EqualTo(ExecutionStateEnum.Cancelled));
            Assert.That(Held<IntentOperationState>(), Is.Empty);
            Assert.That(node.AutoDelete!.Value, Is.False);
            Assert.That(node.Deletable!.Value, Is.True);
            m_clock.Advance(999);
            Assert.That((await m_host.DeleteInvocationAsync(node).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.BadInvalidState));
            m_clock.Advance(1);
            ServiceResultException? full = Assert.Throws<ServiceResultException>(
                () => m_host.SubmitMission(m_context, null, SimpleMission("other")));
            Assert.That(full!.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(FindMissionNode(first.Operation), Is.SameAs(node));
            Assert.That(node.Result.Value!.IsEqual(result), Is.True);
            var part10 = (BaseDataVariableState)node.FinalResultData!.FindChild(m_context, node.Result.BrowseName)!;
            Assert.That(part10.WrappedValue.TryGetStructure<MissionResultDataType>(
                out MissionResultDataType? retained), Is.True);
            Assert.That(retained!.IsEqual(result), Is.True);
            Assert.That((await m_host.DeleteInvocationAsync(node).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.Good));
            Assert.That(FindMissionNode(first.Operation), Is.Null);
            Assert.That(m_host.SubmitMission(m_context, null, SimpleMission("other")).Accepted, Is.True);
        }

        /// <summary>
        /// A generated mission ID must avoid both retained client IDs and earlier assignments.
        /// </summary>
        [Test]
        public async Task GeneratedMissionIdsSkipHeldExplicitIds()
        {
            m_host = NewHost(Options(requireAuthority: true));
            string[] supplied = ["mission-1", "mission-2", "mission-3", "mission-4"];
            foreach (string id in supplied)
            {
                SubmitMissionMethodStateResult seed = await SubmitAsync(m_host, SimpleMission(id))
                    .ConfigureAwait(false);
                Assert.That(seed.Accepted, Is.True);
                await WaitForCompletion(seed.Operation).ConfigureAwait(false);
            }

            string[] held = [.. Held<MissionObjectState>().Select(node => node.MissionId!.Value)];
            Assert.That(held, Is.EquivalentTo(supplied));
            var seen = new HashSet<string>(held, StringComparer.Ordinal);
            for (int i = 0; i < 2; i++)
            {
                SubmitMissionMethodStateResult result = await SubmitAsync(m_host, SimpleMission(string.Empty))
                    .ConfigureAwait(false);
                Assert.That(result.Accepted, Is.True);
                Assert.That(result.MissionId, Is.Not.Null.And.Not.Empty);
                Assert.That(seen.Add(result.MissionId), Is.True, $"Reused held MissionId '{result.MissionId}'.");
                MissionObjectState node = FindMissionNode(result.Operation)!;
                Assert.That(node.MissionId!.Value, Is.EqualTo(result.MissionId));
                Assert.That(node.Mission!.Value!.MissionId, Is.EqualTo(result.MissionId));
                await WaitForCompletion(result.Operation).ConfigureAwait(false);
                Assert.That(node.Result!.Value!.MissionId, Is.EqualTo(result.MissionId));
                Assert.That(Held<MissionObjectState>().Select(n => n.MissionId!.Value), Is.EquivalentTo(seen));
            }
        }

        /// <summary>
        /// Only a conflicting ID prevents admission; the refusal must preserve executing and queued work.
        /// </summary>
        [Test]
        public async Task DuplicateActiveMissionIdIsRefused()
        {
            Task<string> started = GateExecution(m_executor);
            m_host = NewHost(Options(requireAuthority: true));
            SubmitMissionMethodStateResult first = await SubmitAsync(m_host, SimpleMission("dup", "running"))
                .ConfigureAwait(false);
            Assert.That(first.Accepted, Is.True);
            Assert.That(first.MissionId, Is.EqualTo("dup"));
            Assert.That(await started.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.EqualTo("running"));
            MissionObjectState node = FindMissionNode(first.Operation)!;
            Assert.That(node.MissionId!.Value, Is.EqualTo(first.MissionId));
            var definition = (MissionDataType)node.Mission!.Value!.Clone();
            LinearMoveIntentDataType buffered = MoveWithId("queued");
            buffered.BufferMode = BufferModeEnum.Buffered;
            IntentAdmission queued = m_host.SubmitIntent(m_context, m_session.Id, buffered);
            Assert.That(queued.Accepted, Is.True);
            MissionDataType candidate = SimpleMission("dup", "candidate");
            candidate.Steps[0].Intent!.BufferMode = BufferModeEnum.Buffered;

            AssertOriginalWork();
            AssertCollision(await SubmitAsync(m_host, candidate).ConfigureAwait(false), "dup");
            AssertOriginalWork();

            candidate.MissionId = "fresh";
            SubmitMissionMethodStateResult control = await SubmitAsync(m_host, candidate).ConfigureAwait(false);
            Assert.That(control.Accepted, Is.True);
            Assert.That(control.MissionId, Is.EqualTo("fresh"));
            m_executor.Gate!.Release(3);
            await WaitForCompletion(control.Operation).ConfigureAwait(false);

            void AssertOriginalWork()
            {
                Assert.That(Held<MissionObjectState>(), Is.EqualTo([node]));
                Assert.That(node.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Executing));
                Assert.That(node.Mission!.Value!.IsEqual(definition), Is.True);
                Assert.That(m_controller.ActiveIntent!.Value, Is.EqualTo(definition.Steps[0].Operation));
                IntentOperationState[] operations = Held<IntentOperationState>();
                Assert.That(operations, Has.Length.EqualTo(2));
                Assert.That(operations[0].NodeId, Is.EqualTo(definition.Steps[0].Operation));
                Assert.That(operations[0].ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Executing));
                Assert.That(operations[1].NodeId, Is.EqualTo(queued.Operation));
                Assert.That(operations[1].ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Queued));
                Assert.That(operations[1].QueuePosition!.Value, Is.EqualTo(1u));
            }
        }

        /// <summary>
        /// Hold two method calls at the safety read so both are outstanding before either can commit.
        /// </summary>
        [Test]
        public async Task ConcurrentMissionIdCollisionAdmitsOnlyTheWinner()
        {
            string[] candidates = ["left", "right"];
            foreach (string candidate in candidates)
            {
                await using var control = new IntentControllerHost(
                    CreateController(candidate),
                    new ScriptedExecutor(),
                    (_, _) => default,
                    Options(requireAuthority: true));
                control.Start(m_context);
                Assert.That(control.RequestControl(m_context, m_session.Id, out _), Is.True);
                SubmitMissionMethodStateResult valid = await SubmitAsync(control, SimpleMission("race", candidate))
                    .ConfigureAwait(false);
                Assert.That(valid.Accepted, Is.True);
            }

            Task<string> started = GateExecution(m_executor);
            var release = new TaskCompletionSource<SafetyStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            IntentControllerHostOptions options = Options(requireAuthority: true);
            options.SafetyStatusReader = _ => new ValueTask<SafetyStatus>(release.Task);
            m_host = NewHost(options);
            Assert.That(Held<MissionObjectState>(), Is.Empty);
            Assert.That(Held<IntentOperationState>(), Is.Empty);
            Task<SubmitMissionMethodStateResult> left = SubmitAsync(m_host, SimpleMission("race", candidates[0]));
            Task<SubmitMissionMethodStateResult> right = SubmitAsync(m_host, SimpleMission("race", candidates[1]));
            Assert.That(left.IsCompleted, Is.False);
            Assert.That(right.IsCompleted, Is.False);
            release.SetResult(new SafetyStatus());
            SubmitMissionMethodStateResult[] replies = await Task.WhenAll(left, right).ConfigureAwait(false);

            Assert.That(replies.Count(reply => reply.Accepted), Is.EqualTo(1));
            int winner = replies[0].Accepted ? 0 : 1;
            AssertCollision(replies[1 - winner], "race");
            Assert.That(replies[winner].MissionId, Is.EqualTo("race"));
            Assert.That(await started.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                Is.EqualTo(candidates[winner]));
            MissionObjectState mission = Held<MissionObjectState>().Single();
            IntentOperationState step = Held<IntentOperationState>().Single();
            Assert.That(mission.NodeId, Is.EqualTo(replies[winner].Operation));
            Assert.That(mission.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Executing));
            Assert.That(mission.Mission!.Value!.Steps[0].Operation, Is.EqualTo(step.NodeId));
            Assert.That(step.IntentId!.Value, Is.EqualTo(candidates[winner]));
            m_executor.Gate!.Release();
            await WaitForCompletion(mission.NodeId).ConfigureAwait(false);
        }

        [Test]
        public async Task MissionStepIntentIdCorrelatesMissionAndStep()
        {
            m_host = NewHost(Options());
            var admitted = new List<string>();
            m_executor.OnExecute = exec => admitted.Add(exec.IntentId);

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "corr-mission",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "step-1",
                        SequenceId = 1,
                        Released = true,
                        Intent = Move()
                    },
                    new MissionStepDataType
                    {
                        StepId = "step-2",
                        SequenceId = 2,
                        Released = true,
                        Intent = Move()
                    }
                ]
            });

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(admitted, Has.Count.EqualTo(2));
                Assert.That(admitted[0], Is.EqualTo("corr-mission/step-1"));
                Assert.That(admitted[1], Is.EqualTo("corr-mission/step-2"));
            });
        }

        [Test]
        public async Task MissionFailurePublishesAuthoritativeFailureAndMessage()
        {
            m_executor.Outcome = IntentOutcome.Fail(
                IntentFailureEnum.Other, "arm collision detected");
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(
                m_context, null, SimpleMission("fail-mission"));

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null);

            IntentFailureEnum failure = ReadFailureEnum(node!);
            string message = ReadFailureMessage(node!);

            Assert.Multiple(() =>
            {
                Assert.That(failure, Is.EqualTo(IntentFailureEnum.Other));
                Assert.That(message, Is.EqualTo("arm collision detected"));
            });
        }

        [Test]
        public async Task ExecutorExceptionPublishesExactFailureAndMessage()
        {
            m_executor.Exception = new InvalidOperationException("executor fault");
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(
                m_context,
                null,
                SimpleMission("executor-exception"));

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);

            Assert.Multiple(() =>
            {
                Assert.That(node, Is.Not.Null);
                Assert.That(ReadFailureEnum(node!), Is.EqualTo(IntentFailureEnum.Other));
                Assert.That(ReadFailureMessage(node!), Is.EqualTo("executor fault"));
            });
        }

        [Test]
        public async Task StepAdmissionRefusalPublishesExactFailureAndMessage()
        {
            m_executor.Gate = new SemaphoreSlim(0);
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "step-refusal",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "first",
                        SequenceId = 1,
                        Released = true,
                        Intent = MoveWithId("first-step")
                    },
                    new MissionStepDataType
                    {
                        StepId = "second",
                        SequenceId = 2,
                        Released = true,
                        Intent = MoveWithId("late-collision")
                    }
                ]
            });
            Assert.That(admission.Accepted, Is.True);

            LinearMoveIntentDataType unrelated = MoveWithId("late-collision");
            unrelated.BufferMode = BufferModeEnum.Buffered;
            IntentAdmission collision = m_host.SubmitIntent(m_context, null, unrelated);
            Assert.That(collision.Accepted, Is.True);

            m_executor.Gate.Release();
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);

            Assert.Multiple(() =>
            {
                Assert.That(node, Is.Not.Null);
                Assert.That(ReadFailureEnum(node!), Is.EqualTo(IntentFailureEnum.ParameterInvalid));
                Assert.That(
                    ReadFailureMessage(node!),
                    Is.EqualTo("IntentId 'late-collision' is already retained by another operation."));
            });
        }

        [Test]
        public async Task MissionReservesStorageForItsStepsAndAutomaticRetriesBeforeAdmission()
        {
            IntentControllerHostOptions options = Options(retrySupported: true);
            options.MaxHeldOperations = 3;
            options.MaxStepRetries = 2;
            m_host = NewHost(options);
            MissionDataType mission = SimpleMission("reserved");
            mission.Steps[0].ErrorPolicy = ErrorPolicyEnum.Retry;
            mission.Steps[0].Released = false;
            MissionAdmission admission = m_host.SubmitMission(m_context, null, mission);
            Assert.That(admission.Accepted, Is.True, admission.Message);
            ServiceResultException? full = Assert.Throws<ServiceResultException>(
                () => m_host.SubmitIntent(m_context, null, MoveWithId("other")));
            Assert.That(full!.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            var extra = new MissionStepDataType { StepId = "extra", SequenceId = 2, Intent = Move() };
            ServiceResultException? update = Assert.Throws<ServiceResultException>(
                () => m_host.UpdateMission(m_context, null, admission.MissionId, 1, [mission.Steps[0], extra]));
            Assert.That(update!.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(mission.Steps, Has.Count.EqualTo(1));
            Assert.That(mission.MissionUpdateId, Is.Zero);
            Assert.That(Held<IntentOperationState>(), Is.Empty);
            Assert.That(m_host.CancelMission(m_context, null, admission.MissionId), Is.True);
            IntentAdmission other = m_host.SubmitIntent(m_context, null, MoveWithId("other"));
            Assert.That(other.Accepted, Is.True);
            await WaitForIntentCompletion(other.Operation).ConfigureAwait(false);
            MissionDataType next = SimpleMission("another");
            next.Steps[0].ErrorPolicy = ErrorPolicyEnum.Retry;
            ServiceResultException? insufficient = Assert.Throws<ServiceResultException>(
                () => m_host.SubmitMission(m_context, null, next));
            Assert.That(insufficient!.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(Held<MissionObjectState>().Single().NodeId, Is.EqualTo(admission.Operation));
        }

        [Test]
        public async Task ExplicitIntentIdIsPreservedThroughExecution()
        {
            m_host = NewHost(Options());
            var admitted = new List<string>();
            m_executor.OnExecute = exec => admitted.Add(exec.IntentId);

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "preserve-id",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "step-a",
                        SequenceId = 1,
                        Released = true,
                        Intent = MoveWithId("my-explicit-id")
                    }
                ]
            });

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            Assert.That(admitted, Has.Count.EqualTo(1));
            Assert.That(admitted[0], Is.EqualTo("my-explicit-id"));
        }

        [Test]
        public async Task GeneratedIntentIdFollowsMissionSlashStepPattern()
        {
            m_host = NewHost(Options());
            var admitted = new List<string>();
            m_executor.OnExecute = exec => admitted.Add(exec.IntentId);

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "gen-mission",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "step-x",
                        SequenceId = 1,
                        Released = true,
                        Intent = Move()
                    }
                ]
            });

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            Assert.That(admitted, Has.Count.EqualTo(1));
            Assert.That(admitted[0], Is.EqualTo("gen-mission/step-x"));
        }

        [Test]
        public void DuplicateExplicitIntentIdWithinMissionIsRefused()
        {
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "dup-id-mission",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "s1",
                        SequenceId = 1,
                        Released = true,
                        Intent = MoveWithId("same-id")
                    },
                    new MissionStepDataType
                    {
                        StepId = "s2",
                        SequenceId = 2,
                        Released = true,
                        Intent = MoveWithId("same-id")
                    }
                ]
            });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Message, Does.Contain("same-id"));
            });
        }

        [Test]
        public void ExplicitAndGeneratedIntentIdsArePreflightedBeforeAnyStepExecutes()
        {
            m_host = NewHost(Options());
            int executions = 0;
            m_executor.OnExecute = _ => Interlocked.Increment(ref executions);

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "two-pass",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "first",
                        SequenceId = 1,
                        Released = true,
                        Intent = MoveWithId("two-pass/second")
                    },
                    new MissionStepDataType
                    {
                        StepId = "second",
                        SequenceId = 2,
                        Released = true,
                        Intent = Move()
                    }
                ]
            });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Message, Does.Contain("two-pass/second"));
                Assert.That(executions, Is.Zero);
            });
        }

        [Test]
        public async Task ExplicitIntentIdCollisionWithTerminalRetainedOperationIsRefused()
        {
            m_host = NewHost(Options());

            IntentAdmission standalone = m_host.SubmitIntent(
                m_context,
                null,
                MoveWithId("retained-terminal"));
            Assert.That(standalone.Accepted, Is.True);
            await WaitForIntentCompletion(standalone.Operation).ConfigureAwait(false);

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "collide-terminal",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "s1",
                        SequenceId = 1,
                        Released = true,
                        Intent = MoveWithId("retained-terminal")
                    }
                ]
            });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Failure, Is.EqualTo(IntentFailureEnum.ParameterInvalid));
                Assert.That(admission.Message, Does.Contain("retained-terminal"));
            });
        }

        [Test]
        public async Task RetryUsesStableStepIdentityAndMapsItsLatestOperation()
        {
            m_host = NewHost(Options(retrySupported: true));
            var executed = new List<string>();
            int call = 0;
            m_executor.OnExecute = execution => executed.Add(execution.IntentId);
            m_executor.OutcomeFunc = _ => Interlocked.Increment(ref call) == 1
                ? IntentOutcome.Retriable(IntentFailureEnum.Other, "retry once")
                : IntentOutcome.Success;

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "retry-stable",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "step",
                        SequenceId = 1,
                        Released = true,
                        ErrorPolicy = ErrorPolicyEnum.Retry,
                        Intent = MoveWithId("stable-intent")
                    }
                ]
            });

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            MissionDataType mission = node!.Mission?.Value is MissionDataType value
                ? value
                : new MissionDataType();
            MissionStepDataType step = mission.Steps[0];
            IntentOperationState retry = Held<IntentOperationState>().Single(op => op.NodeId == step.Operation);

            Assert.Multiple(() =>
            {
                Assert.That(executed, Is.EqualTo(["stable-intent", "stable-intent#attempt-2"]));
                Assert.That(retry.PreviousIntentId!.Value, Is.EqualTo("stable-intent"));
                Assert.That(retry.SubmittingSessionId!.Value.IsNull, Is.True);
                Assert.That(step.Intent!.IntentId, Is.EqualTo("stable-intent#attempt-2"));
                Assert.That(step.Operation.IsNull, Is.False);
                Assert.That(step.Status, Is.EqualTo(ExecutionStateEnum.Succeeded));
            });
        }

        [TestCase(ErrorPolicyEnum.Fallback)]
        [TestCase(ErrorPolicyEnum.Compensate)]
        public void RecoveryTargetsCannotDeclareTheirOwnRecovery(ErrorPolicyEnum policy)
        {
            m_host = NewHost(Options());
            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "nested-recovery",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "root",
                        SequenceId = 1,
                        Released = true,
                        ErrorPolicy = policy,
                        FallbackStepId = "recovery",
                        Intent = MoveWithId("root")
                    },
                    new MissionStepDataType
                    {
                        StepId = "recovery",
                        SequenceId = 2,
                        Released = true,
                        ErrorPolicy = policy,
                        FallbackStepId = "nested",
                        Intent = MoveWithId("recovery")
                    },
                    new MissionStepDataType
                    {
                        StepId = "nested",
                        SequenceId = 3,
                        Released = true,
                        Intent = MoveWithId("nested")
                    }
                ]
            });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Failure, Is.EqualTo(IntentFailureEnum.ParameterInvalid));
                Assert.That(admission.Operation.IsNull, Is.True);
            });
        }

        [Test]
        public async Task FailedMissionPublishesExactStepFailureEnum()
        {
            m_executor.Outcome = IntentOutcome.Fail(
                IntentFailureEnum.SafetyLimitExceeded,
                "joint limit breached");
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(m_context, null, SimpleMission("exact-fail"));
            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null);

            IntentFailureEnum failure = ReadFailureEnum(node!);
            string message = ReadFailureMessage(node);

            Assert.Multiple(() =>
            {
                Assert.That(failure, Is.EqualTo(IntentFailureEnum.SafetyLimitExceeded));
                Assert.That(message, Does.Contain("joint limit breached"));
            });
        }

        [TestCase(ExecutionStateEnum.Succeeded, CompensationOutcomeEnum.Succeeded, IntentFailureEnum.None)]
        [TestCase(ExecutionStateEnum.Failed, CompensationOutcomeEnum.Failed, IntentFailureEnum.Timeout)]
        [TestCase(ExecutionStateEnum.Cancelled, CompensationOutcomeEnum.Cancelled, IntentFailureEnum.None)]
        public async Task MissionResultKeepsTheOriginalFailureAndReportsCompensationSeparately(
            ExecutionStateEnum compensationState,
            CompensationOutcomeEnum expectedOutcome,
            IntentFailureEnum secondaryFailure)
        {
            m_host = NewHost(Options());
            m_executor.OutcomeFunc = execution => execution.IntentId == "primary"
                ? IntentOutcome.Fail(IntentFailureEnum.SafetyLimitExceeded, "primary fault")
                : new IntentOutcome { State = compensationState, Failure = secondaryFailure };
            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "compensation-result",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "primary",
                        SequenceId = 1,
                        Released = true,
                        ErrorPolicy = ErrorPolicyEnum.Compensate,
                        FallbackStepId = "compensation",
                        Intent = MoveWithId("primary")
                    },
                    new MissionStepDataType
                    {
                        StepId = "compensation",
                        SequenceId = 2,
                        Released = true,
                        Intent = MoveWithId("compensation")
                    }
                ]
            });

            Assert.That(admission.Accepted, Is.True, admission.Message);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);
            MissionObjectState node = FindMissionNode(admission.Operation)!;
            Assert.Multiple(() =>
            {
                Assert.That(node.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Failed));
                Assert.That(ReadFailureEnum(node), Is.EqualTo(IntentFailureEnum.SafetyLimitExceeded));
                Assert.That(ReadFailureMessage(node), Is.EqualTo("primary fault"));
                Assert.That(node.Result?.Value, Is.Not.Null);
            });

            MissionResultDataType result = node.Result!.Value!;
            MissionDataType mission = node.Mission!.Value!;
            var part10 = node.FinalResultData?.FindChild(m_context, node.Result.BrowseName)
                as BaseDataVariableState;
            Assert.That(part10, Is.Not.Null);
            Assert.That(part10!.WrappedValue.TryGetStructure<MissionResultDataType>(
                out MissionResultDataType? part10Result), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(part10Result!.IsEqual(result), Is.True);
                Assert.That(node.FinalResultData!.FindChild(
                    m_context, new QualifiedName("Failure", node.BrowseName.NamespaceIndex)), Is.Null);
                Assert.That(node.FinalResultData.FindChild(
                    m_context, new QualifiedName("Message", node.BrowseName.NamespaceIndex)), Is.Null);
                Assert.That(result.MissionId, Is.EqualTo(admission.MissionId));
                Assert.That(result.State, Is.EqualTo(ExecutionStateEnum.Failed));
                Assert.That(result.Failure, Is.EqualTo(IntentFailureEnum.SafetyLimitExceeded));
                Assert.That(result.FailedStepId, Is.EqualTo("primary"));
                Assert.That(result.FailedOperation, Is.EqualTo(mission.Steps[0].Operation));
                Assert.That(result.CompletedSteps, Is.EqualTo(2u));
                Assert.That(result.StartTime, Is.GreaterThan(DateTimeUtc.MinValue));
                Assert.That(result.EndTime, Is.GreaterThanOrEqualTo(result.StartTime));
                Assert.That(result.CompensationStepId, Is.EqualTo("compensation"));
                Assert.That(result.CompensationOperation, Is.EqualTo(mission.Steps[1].Operation));
                Assert.That(result.CompensationOutcome, Is.EqualTo(expectedOutcome));
                Assert.That(result.CompensationFailure, Is.EqualTo(secondaryFailure));
            });
        }

        [Test]
        public async Task FailedMissionNeverHasFailureNone()
        {
            m_executor.Outcome = IntentOutcome.Fail(IntentFailureEnum.None, string.Empty);
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(m_context, null, SimpleMission("no-none"));
            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null);
            ExecutionStateEnum state = node!.ExecutionState?.Value is ExecutionStateEnum s
                ? s : ExecutionStateEnum.Accepted;

            Assert.Multiple(() =>
            {
                Assert.That(state, Is.EqualTo(ExecutionStateEnum.Failed));
                IntentFailureEnum failure = ReadFailureEnum(node);
                Assert.That(failure, Is.Not.EqualTo(IntentFailureEnum.None),
                    "A failed mission must never leave Failure=None");
            });
        }

        [Test]
        public async Task SucceededMissionHasFailureNone()
        {
            m_executor.Outcome = IntentOutcome.Success;
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(m_context, null, SimpleMission("success-m"));
            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null);
            ExecutionStateEnum state = node!.ExecutionState?.Value is ExecutionStateEnum s
                ? s : ExecutionStateEnum.Accepted;

            Assert.Multiple(() => Assert.That(state, Is.EqualTo(ExecutionStateEnum.Succeeded)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task CancelledMissionReportsCorrectState(bool waitForExecution)
        {
            m_executor.Gate = new SemaphoreSlim(0);
            var executionStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            m_executor.OnExecute = _ => executionStarted.TrySetResult(true);
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(m_context, null, SimpleMission("cancel-m"));
            Assert.That(admission.Accepted, Is.True);
            if (waitForExecution)
            {
                await executionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }

            bool cancelled = m_host.CancelMission(m_context, null, "cancel-m", StopModeEnum.QuickStop);
            Assert.That(cancelled, Is.True);

            m_executor.Gate.Release();
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null);
            ExecutionStateEnum state = node!.ExecutionState?.Value is ExecutionStateEnum s
                ? s : ExecutionStateEnum.Accepted;
            MissionDataType mission = node.Mission?.Value is MissionDataType value
                ? value
                : new MissionDataType();

            Assert.Multiple(() =>
            {
                Assert.That(state, Is.EqualTo(ExecutionStateEnum.Cancelled));
                Assert.That(mission.Steps[0].Status, Is.EqualTo(ExecutionStateEnum.Cancelled));
                Assert.That(node.CurrentStepId!.Value, Is.Empty);
            });
        }

        [Test]
        public async Task ErrorPolicyAbortFailsMission()
        {
            IntentControllerHostOptions options = Options();
            options.MaxStepRetries = 3;
            m_host = NewHost(options);
            m_executor.Outcome = IntentOutcome.Fail(IntentFailureEnum.Other, "step fault");

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "abort-policy",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "s1",
                        SequenceId = 1,
                        Released = true,
                        ErrorPolicy = ErrorPolicyEnum.Abort,
                        Intent = Move()
                    },
                    new MissionStepDataType
                    {
                        StepId = "s2",
                        SequenceId = 2,
                        Released = true,
                        Intent = Move()
                    }
                ]
            });

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null);
            ExecutionStateEnum state = node!.ExecutionState?.Value is ExecutionStateEnum s
                ? s : ExecutionStateEnum.Accepted;
            Assert.That(state, Is.EqualTo(ExecutionStateEnum.Failed),
                "Abort policy should stop the mission after first step fails");
        }

        [Test]
        public async Task ErrorPolicySkipContinuesToNextStep()
        {
            m_host = NewHost(Options());
            int callCount = 0;
            m_executor.OnExecute = _ => callCount++;
            int failOnFirst = 0;
            m_executor.OutcomeFunc = exec =>
            {
                int idx = Interlocked.Increment(ref failOnFirst);
                return idx == 1
                    ? IntentOutcome.Fail(IntentFailureEnum.Other, "skippable")
                    : IntentOutcome.Success;
            };

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "skip-policy",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "s1",
                        SequenceId = 1,
                        Released = true,
                        ErrorPolicy = ErrorPolicyEnum.Skip,
                        Intent = Move()
                    },
                    new MissionStepDataType
                    {
                        StepId = "s2",
                        SequenceId = 2,
                        Released = true,
                        Intent = Move()
                    }
                ]
            });

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            Assert.That(callCount, Is.EqualTo(2), "Skip should have continued to s2");
            MissionObjectState? node = FindMissionNode(admission.Operation);
            ExecutionStateEnum state = node!.ExecutionState?.Value is ExecutionStateEnum s
                ? s : ExecutionStateEnum.Accepted;
            Assert.That(state, Is.EqualTo(ExecutionStateEnum.Succeeded));
        }

        [Test]
        public async Task StepIntentIdWrittenAtAdmissionBeforeExecution()
        {
            m_executor.Gate = new SemaphoreSlim(0);
            m_host = NewHost(Options());

            var mission = new MissionDataType
            {
                MissionId = "imm-corr",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "step-one",
                        SequenceId = 1,
                        Released = true,
                        Intent = Move()
                    }
                ]
            };

            MissionAdmission admission = m_host.SubmitMission(m_context, null, mission);
            Assert.That(admission.Accepted, Is.True);

            Assert.That(mission.Steps[0].Intent!.IntentId, Is.EqualTo("imm-corr/step-one"),
                "IntentId should be written into the step at admission, before execution");

            m_executor.Gate.Release();
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);
        }

        [Test]
        public async Task MultiStepMissionTracksOperationNodesPerStep()
        {
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(m_context, null, new MissionDataType
            {
                MissionId = "multi-ops",
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "s1",
                        SequenceId = 1,
                        Released = true,
                        Intent = Move()
                    },
                    new MissionStepDataType
                    {
                        StepId = "s2",
                        SequenceId = 2,
                        Released = true,
                        Intent = Move()
                    }
                ]
            });

            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null);

            ArrayOf<MissionStepDataType> steps = node!.Mission?.Value is MissionDataType md
                ? md.Steps
                : [];
            Assert.That(steps.Count, Is.GreaterThanOrEqualTo(2));
            Assert.That(steps[0].Operation.IsNull, Is.False,
                "First step should have an operation NodeId");
            Assert.That(steps[1].Operation.IsNull, Is.False,
                "Second step should have an operation NodeId");
        }

        [Test]
        public async Task GatedStepHasOperationAndStateBeforeRelease()
        {
            m_executor.Gate = new SemaphoreSlim(0);
            var executionStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            m_executor.OnExecute = _ => executionStarted.TrySetResult(true);
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(
                m_context, null, SimpleMission("gated-map"));
            Assert.That(admission.Accepted, Is.True);

            MissionObjectState? node = FindMissionNode(admission.Operation);
            Assert.That(node, Is.Not.Null);
            await executionStarted.Task.ConfigureAwait(false);

            MissionDataType md = node!.Mission?.Value is MissionDataType m
                ? m : new MissionDataType();
            Assert.That(md.Steps.Count, Is.GreaterThanOrEqualTo(1));

            MissionStepDataType firstStep = md.Steps[0];
            Assert.Multiple(() =>
            {
                Assert.That(firstStep.Operation.IsNull, Is.False,
                    "Operation should be set before execution completes");
                Assert.That(firstStep.Intent!.IntentId, Is.EqualTo("gated-map/s1"));
                Assert.That(firstStep.Status, Is.EqualTo(ExecutionStateEnum.Executing));
            });

            m_executor.Gate.Release();
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);
        }

        [Test]
        public async Task DynamicMissionsFolderUsesRobotIntentNamespace()
        {
            m_host = NewHost(Options());

            MissionAdmission admission = m_host.SubmitMission(
                m_context, null, SimpleMission("ns-check"));
            Assert.That(admission.Accepted, Is.True);
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            FolderState? missionsFolder = null;
            lock (m_addedLock)
            {
                missionsFolder = m_added.OfType<FolderState>()
                    .FirstOrDefault(f => f.BrowseName.Name == "Missions");
            }

            if (missionsFolder != null)
            {
                ushort riNs = (ushort)m_messageContext.NamespaceUris.GetIndex(
                    RiNamespaces.RobotIntent);
                MissionObjectState? mission = FindMissionNode(admission.Operation);
                Assert.That(
                    missionsFolder.BrowseName.NamespaceIndex,
                    Is.EqualTo(riNs),
                    "Dynamically created Missions folder must use RobotIntent namespace");
                Assert.That(mission, Is.Not.Null);
                Assert.That(
                    mission!.BrowseName.NamespaceIndex,
                    Is.EqualTo(m_controller.BrowseName.NamespaceIndex),
                    "Dynamic mission instances must use the controller instance namespace.");
            }
        }

        /// <summary>
        /// Terminal state does not release a mission ID or permit replacing the original result.
        /// </summary>
        [Test]
        public async Task RetainedTerminalMissionIdIsRefusedWithoutChangingResult()
        {
            m_host = NewHost(Options(requireAuthority: true));
            SubmitMissionMethodStateResult first = await SubmitAsync(m_host, SimpleMission("held", "first"))
                .ConfigureAwait(false);
            Assert.That(first.Accepted, Is.True);
            await WaitForCompletion(first.Operation).ConfigureAwait(false);
            MissionObjectState original = FindMissionNode(first.Operation)!;
            var result = (MissionResultDataType)original.Result!.Value!.Clone();
            Assert.That(result.State, Is.EqualTo(ExecutionStateEnum.Succeeded));
            Assert.That(result.MissionId, Is.EqualTo("held"));
            NodeId step = original.Mission!.Value!.Steps[0].Operation;

            SubmitMissionMethodStateResult duplicate = await SubmitAsync(m_host, SimpleMission("held", "fresh"))
                .ConfigureAwait(false);

            AssertCollision(duplicate, "held");
            Assert.That(Held<MissionObjectState>().Single(), Is.SameAs(original));
            Assert.That(original.NodeId, Is.EqualTo(first.Operation));
            Assert.That(original.Result!.Value!.IsEqual(result), Is.True);
            Assert.That(Held<IntentOperationState>().Single().NodeId, Is.EqualTo(step));
        }

        /// <summary>
        /// Removing the old mission releases its ID without releasing the independently retained step.
        /// </summary>
        [Test]
        public async Task RetiredMissionIdCanBeReusedWithoutReusingRetainedStepId()
        {
            IntentControllerHostOptions options = Options(requireAuthority: true);
            options.MinimumResultRetentionDuration = 2000;
            options.MaxHeldMissions = 1;
            m_host = NewHost(options);
            Assert.That(m_controller.MinimumResultRetentionDuration!.Value, Is.EqualTo(2000));
            SubmitMissionMethodStateResult first = await SubmitAsync(m_host, SimpleMission("reuse-generated"))
                .ConfigureAwait(false);
            Assert.That(first.Accepted, Is.True);
            await WaitForCompletion(first.Operation).ConfigureAwait(false);
            MissionDataType candidate = SimpleMission("reuse-generated");
            AssertCollision(await SubmitAsync(m_host, candidate).ConfigureAwait(false), "reuse-generated");
            Assert.That(candidate.Steps[0].Intent!.IntentId, Is.Empty);
            Assert.That(candidate.Steps[0].Operation.IsNull, Is.True);

            MissionObjectState original = FindMissionNode(first.Operation)!;
            var result = (MissionResultDataType)original.Result!.Value!.Clone();
            m_clock.Advance(2000);
            AssertCollision(await SubmitAsync(m_host, candidate).ConfigureAwait(false), "reuse-generated");
            Assert.That(FindMissionNode(first.Operation), Is.SameAs(original));
            Assert.That(original.Result.Value!.IsEqual(result), Is.True);
            Assert.That((await m_host.DeleteInvocationAsync(original).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.Good));
            Assert.That(FindMissionNode(first.Operation), Is.Null);
            Assert.That(Held<IntentOperationState>().Select(step => step.IntentId!.Value),
                Does.Contain("reuse-generated/s1"));

            SubmitMissionMethodStateResult second = await SubmitAsync(m_host, candidate).ConfigureAwait(false);
            Assert.That(second.Accepted, Is.True);
            Assert.That(second.MissionId, Is.EqualTo(first.MissionId));
            Assert.That(second.Operation, Is.Not.EqualTo(first.Operation));
            Assert.That(FindMissionNode(second.Operation)!.MissionId!.Value, Is.EqualTo(second.MissionId));
            await WaitForCompletion(second.Operation).ConfigureAwait(false);
            Assert.That(candidate.Steps[0].Intent!.IntentId, Is.EqualTo("reuse-generated/s1#run-2"));
        }

        /// <summary>
        /// A retired mission does not turn its retained step into a standalone retry opportunity.
        /// </summary>
        [Test]
        public async Task RetriableStepRemainsMissionOwnedAfterMissionDeletion()
        {
            m_host = NewHost(Options(retrySupported: true, requireAuthority: true));
            m_executor.OutcomeFunc = _ => IntentOutcome.Retriable(IntentFailureEnum.Other, "retry");
            SubmitMissionMethodStateResult first = await SubmitAsync(m_host, SimpleMission("owner", "step"))
                .ConfigureAwait(false);
            Assert.That(first.Accepted, Is.True);
            await WaitForCompletion(first.Operation).ConfigureAwait(false);
            MissionObjectState mission = FindMissionNode(first.Operation)!;
            IntentOperationState step = Held<IntentOperationState>().Single();
            Assert.That(step.NodeId, Is.EqualTo(mission.Mission!.Value!.Steps[0].Operation));
            Assert.That(step.SubmittingSessionId!.Value.IsNull, Is.True);
            var result = (IntentResultDataType)step.Result!.Value!.Clone();
            Assert.That(result.State, Is.EqualTo(ExecutionStateEnum.Retriable));
            Assert.That(m_host.Retry(m_context, m_session.Id, "step").Failure,
                Is.EqualTo(IntentFailureEnum.ParameterInvalid));
            m_clock.Advance(60000);
            Assert.That((await m_host.DeleteInvocationAsync(mission).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.Good));
            Assert.That(m_host.Retry(m_context, m_session.Id, "step").Failure,
                Is.EqualTo(IntentFailureEnum.ParameterInvalid));
            Assert.That(Held<MissionObjectState>(), Is.Empty);
            Assert.That(Held<IntentOperationState>().Single(), Is.SameAs(step));
            Assert.That(step.Result.Value!.IsEqual(result), Is.True);
        }

        /// <summary>
        /// A delayed or failed removal is not evidence that the old mission is gone.
        /// </summary>
        [Test]
        public async Task MissionIdRemainsReservedDuringPendingAndFailedRemoval()
        {
            var pending = new TaskCompletionSource<NodeId>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = new TaskCompletionSource<NodeId>(TaskCreationOptions.RunContinuationsAsynchronously);
            IntentControllerHostOptions options = Options(requireAuthority: true);
            options.MaxHeldMissions = 1;
            m_host = NewHost(options, beforeRemoval: async node =>
            {
                pending.TrySetResult(node.NodeId);
                await release.Task.ConfigureAwait(false);
                throw new InvalidOperationException("Removal failed.");
            });
            m_host.NodeRemoveFailed += (_, failure) => failed.TrySetResult(failure.Node.NodeId);
            SubmitMissionMethodStateResult first = await SubmitAsync(m_host, SimpleMission("pending"))
                .ConfigureAwait(false);
            Assert.That(first.Accepted, Is.True);
            await WaitForCompletion(first.Operation).ConfigureAwait(false);
            MissionObjectState node = FindMissionNode(first.Operation)!;
            Assert.That((await m_host.DeleteInvocationAsync(node).ConfigureAwait(false)).StatusCode,
                Is.EqualTo(StatusCodes.BadInvalidState));
            m_clock.Advance(60000);
            Task<ServiceResult> deletion = m_host.DeleteInvocationAsync(node).AsTask();
            Assert.That(await pending.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                Is.EqualTo(first.Operation));
            try
            {
                Assert.That((await m_host.DeleteInvocationAsync(node).ConfigureAwait(false)).StatusCode,
                    Is.EqualTo(StatusCodes.BadInvalidState));
                AssertCollision(await SubmitAsync(m_host, SimpleMission("pending")).ConfigureAwait(false), "pending");
            }
            finally
            {
                release.TrySetResult(true);
            }
            Assert.That((await deletion.ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(await failed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                Is.EqualTo(first.Operation));
            Assert.That(FindMissionNode(first.Operation), Is.Not.Null);
            AssertCollision(await SubmitAsync(m_host, SimpleMission("pending")).ConfigureAwait(false), "pending");
        }

        /// <summary>
        /// Updating a mission on the second controller never resolves the first controller's ID.
        /// </summary>
        [Test]
        public Task MissionUpdateIsLocalToTheAddressedController()
        {
            return CheckControllerLocalMissionAsync(cancel: false);
        }

        /// <summary>
        /// Cancelling a mission on the second controller leaves the first controller executing.
        /// </summary>
        [Test]
        public Task MissionCancellationIsLocalToTheAddressedController()
        {
            return CheckControllerLocalMissionAsync(cancel: true);
        }

        [Test]
        public async Task ExplicitIntentIdCollisionWithRetainedIsRefused()
        {
            m_host = NewHost(Options());

            IntentAdmission standalone = m_host.SubmitIntent(
                m_context, null, MoveWithId("retained-op"));
            Assert.That(standalone.Accepted, Is.True);

            MissionAdmission admission = m_host.SubmitMission(
                m_context, null, new MissionDataType
                {
                    MissionId = "collide-retained",
                    Steps =
                    [
                        new MissionStepDataType
                        {
                            StepId = "s1",
                            SequenceId = 1,
                            Released = true,
                            Intent = MoveWithId("retained-op")
                        }
                    ]
                });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False);
                Assert.That(admission.Message, Does.Contain("retained-op"));
            });
        }

        [Test]
        public void RefusedStepAdmissionPropagatesFailure()
        {
            IntentControllerHostOptions options = Options();
            m_host = NewHost(options);

            MissionAdmission admission = m_host.SubmitMission(
                m_context, null, new MissionDataType
                {
                    MissionId = "refused-step",
                    Steps =
                    [
                        new MissionStepDataType
                        {
                            StepId = "s1",
                            SequenceId = 1,
                            Released = true,
                            Intent = MoveWithId("collide-explicit")
                        },
                        new MissionStepDataType
                        {
                            StepId = "s2",
                            SequenceId = 2,
                            Released = true,
                            Intent = MoveWithId("collide-explicit")
                        }
                    ]
                });

            Assert.Multiple(() =>
            {
                Assert.That(admission.Accepted, Is.False,
                    "Mission with duplicate explicit IDs should be refused");
                Assert.That(
                    admission.Failure,
                    Is.EqualTo(IntentFailureEnum.ParameterInvalid));
                Assert.That(
                    admission.Message,
                    Does.Contain("collide-explicit"));
            });
        }

        [Test]
        public async Task HorizonUpdateWithOmittedIntentIdsPreservesBaseAndCompletes()
        {
            m_executor.Gate = new SemaphoreSlim(0);
            IntentControllerHostOptions options = Options();
            options.MissionHorizonSupported = true;
            m_host = NewHost(options);

            MissionAdmission admission = m_host.SubmitMission(
                m_context,
                null,
                new MissionDataType
                {
                    MissionId = "updated-horizon",
                    MissionUpdateId = 1,
                    Steps =
                    [
                        new MissionStepDataType
                        {
                            StepId = "base",
                            SequenceId = 1,
                            Released = true,
                            Intent = Move()
                        },
                        new MissionStepDataType
                        {
                            StepId = "horizon",
                            SequenceId = 2,
                            Released = false,
                            Intent = Move()
                        }
                    ]
                });
            Assert.That(admission.Accepted, Is.True);

            MissionObjectState node = FindMissionNode(admission.Operation)!;
            m_executor.Gate.Release();
            for (int attempt = 0;
                attempt < 200 && node.ExecutionState!.Value == ExecutionStateEnum.Executing;
                attempt++)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }
            Assert.That(node.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.WaitingForRelease));
            Assert.That(node.CurrentStepId!.Value, Is.Empty);
            MissionDataType waiting = node.Mission?.Value ??
                throw new AssertionException("The waiting mission must publish its steps.");
            Assert.That(waiting.Steps[1].Operation.IsNull, Is.True,
                "The horizon must not create an operation before the step is released.");

            MissionUpdateOutcome refused = m_host.UpdateMission(
                m_context,
                null,
                "updated-horizon",
                2,
                [
                    new MissionStepDataType
                    {
                        StepId = "base",
                        SequenceId = 1,
                        Released = true,
                        Intent = Move()
                    },
                    new MissionStepDataType
                    {
                        StepId = "horizon",
                        SequenceId = 2,
                        Released = true,
                        Intent = new LinearMoveIntentDataType()
                    }
                ]);
            Assert.Multiple(() =>
            {
                Assert.That(refused.Result, Is.EqualTo(MissionUpdateResultEnum.Rejected));
                Assert.That(node.MissionUpdateId!.Value, Is.EqualTo(1));
                Assert.That(node.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.WaitingForRelease));
            });

            MissionUpdateOutcome update = m_host.UpdateMission(
                m_context,
                null,
                "updated-horizon",
                2,
                [
                    new MissionStepDataType
                    {
                        StepId = "base",
                        SequenceId = 1,
                        Released = true,
                        Intent = Move()
                    },
                    new MissionStepDataType
                    {
                        StepId = "horizon",
                        SequenceId = 2,
                        Released = true,
                        Intent = Move()
                    }
                ]);
            Assert.That(
                update.Result,
                Is.EqualTo(MissionUpdateResultEnum.Accepted),
                update.Message);

            m_executor.Gate.Release();
            await WaitForCompletion(admission.Operation).ConfigureAwait(false);

            MissionDataType published = node.Mission?.Value is MissionDataType value
                ? value
                : new MissionDataType();
            Assert.Multiple(() =>
            {
                Assert.That(node, Is.Not.Null);
                Assert.That(node!.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Succeeded));
                Assert.That(published.Steps, Has.Count.EqualTo(2));
                Assert.That(published.Steps[0].Intent!.IntentId, Is.EqualTo("updated-horizon/base"));
                Assert.That(published.Steps[1].Intent!.IntentId, Is.EqualTo("updated-horizon/horizon"));
                Assert.That(published.Steps[0].Operation.IsNull, Is.False);
                Assert.That(published.Steps[1].Operation.IsNull, Is.False);
                Assert.That(published.Steps[1].Status, Is.EqualTo(ExecutionStateEnum.Succeeded));
            });
        }

        private async Task CheckControllerLocalMissionAsync(bool cancel)
        {
            Task<string> startedA = GateExecution(m_executor);
            var executorB = new ScriptedExecutor();
            Task<string> startedB = GateExecution(executorB);
            m_host = NewHost(Options(requireAuthority: true));
            using IntentControllerHost peer = NewHost(
                Options(requireAuthority: true), CreateController("B"), executorB);
            Assert.That(peer.Controller.Capabilities!.MissionHorizonSupported!.Value, Is.True);
            SubmitMissionMethodStateResult first = await SubmitAsync(m_host, SimpleMission("shared", "step-a"))
                .ConfigureAwait(false);
            Assert.That(first.Accepted, Is.True);
            Assert.That(await startedA.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.EqualTo("step-a"));
            MissionObjectState nodeA = FindMissionNode(first.Operation)!;
            var original = (MissionDataType)nodeA.Mission!.Value!.Clone();
            Assert.That(Held<MissionObjectState>().Single(), Is.SameAs(nodeA));
            AssertFirstUnchanged();

            if (cancel)
            {
                Assert.That(peer.CancelMission(m_context, m_session.Id, "shared"), Is.False);
            }
            else
            {
                Assert.That(UpdatePeer().Result, Is.EqualTo(MissionUpdateResultEnum.UnknownMission));
            }
            AssertFirstUnchanged();

            SubmitMissionMethodStateResult second = await SubmitAsync(peer, SimpleMission("shared", "step-b"))
                .ConfigureAwait(false);
            Assert.That(second.Accepted, Is.True);
            Assert.That(second.Operation, Is.Not.EqualTo(first.Operation));
            Assert.That(await startedB.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.EqualTo("step-b"));
            MissionObjectState nodeB = FindMissionNode(second.Operation)!;
            Assert.That(nodeB.MissionId!.Value, Is.EqualTo("shared"));
            Assert.That(nodeB.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Executing));
            Assert.That(nodeB.Mission!.Value!.Steps, Has.Count.EqualTo(1));
            AssertFirstUnchanged();
            if (cancel)
            {
                Assert.That(peer.CancelMission(m_context, m_session.Id, "shared"), Is.True);
                await WaitForCompletion(second.Operation).ConfigureAwait(false);
                Assert.That(nodeB.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Cancelled));
            }
            else
            {
                Assert.That(UpdatePeer().Result, Is.EqualTo(MissionUpdateResultEnum.Accepted));
                Assert.That(nodeB.MissionUpdateId!.Value, Is.EqualTo(1u));
                Assert.That(nodeB.Mission!.Value!.Steps[1].StepId, Is.EqualTo("horizon"));
                Assert.That(nodeB.Mission.Value.Steps[1].Released, Is.False);
                Assert.That(nodeB.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Executing));
            }
            AssertFirstUnchanged();
            m_executor.Gate!.Release();
            await WaitForCompletion(first.Operation).ConfigureAwait(false);
            Assert.That(nodeA.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Succeeded));

            MissionUpdateOutcome UpdatePeer()
            {
                return peer.UpdateMission(m_context, m_session.Id, "shared", 1,
                [
                    SimpleMission("shared", "step-b").Steps[0],
                    new MissionStepDataType { StepId = "horizon", SequenceId = 2, Released = false, Intent = Move() }
                ]);
            }

            void AssertFirstUnchanged()
            {
                Assert.That(nodeA.MissionId!.Value, Is.EqualTo("shared"));
                Assert.That(nodeA.ExecutionState!.Value, Is.EqualTo(ExecutionStateEnum.Executing));
                Assert.That(nodeA.Mission!.Value!.IsEqual(original), Is.True);
                Assert.That(m_controller.ActiveIntent!.Value, Is.EqualTo(original.Steps[0].Operation));
            }
        }

        private static Task<string> GateExecution(ScriptedExecutor executor)
        {
            var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            executor.Gate = new SemaphoreSlim(0);
            executor.OnExecute = execution => started.TrySetResult(execution.IntentId);
            return started.Task;
        }

        private static ISession CreateSession()
        {
            var session = new Mock<ISession>();
            session.SetupGet(s => s.Id).Returns(new NodeId("command", 1));
            return session.Object;
        }

        private async Task<SubmitMissionMethodStateResult> SubmitAsync(
            IntentControllerHost host,
            MissionDataType mission)
        {
            using var operation = new OperationContext(m_session, DiagnosticsMasks.None);
            var context = new SessionSystemContext(operation, m_context.Telemetry);
            IntentControllerState controller = host.Controller;
            SubmitMissionMethodStateResult result = await controller.SubmitMission!.OnCall!(
                new NodeCallbackContext(context), controller.SubmitMission, controller.NodeId, mission)
                .ConfigureAwait(false);
            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            return result;
        }

        private static void AssertCollision(SubmitMissionMethodStateResult result, string id)
        {
            Assert.Multiple(() =>
            {
                Assert.That(result.Accepted, Is.False);
                Assert.That(result.Failure, Is.EqualTo(IntentFailureEnum.ParameterInvalid));
                Assert.That(result.Message.Text, Does.Contain(id));
                Assert.That(result.MissionId, Is.Empty);
                Assert.That(result.Operation.IsNull, Is.True);
            });
        }

        private T[] Held<T>() where T : NodeState
        {
            lock (m_addedLock)
            {
                return [.. m_added.OfType<T>()];
            }
        }

        private IntentControllerState CreateController(string name)
        {
            var controller = new IntentControllerState(null);
            controller.Create(
                m_context,
                new NodeId(name, 1),
                new QualifiedName(name, 1),
                new LocalizedText(name),
                true);
            controller.AddSubmitMission(m_context).AddUpdateMission(m_context).AddCancelMission(m_context);
            return controller;
        }

        private IntentControllerHostOptions Options(bool retrySupported = false, bool requireAuthority = false)
        {
            var options = new IntentControllerHostOptions
            {
                RequireControlAuthority = requireAuthority,
                MissionsSupported = true,
                MaxHeldMissions = 32
            };
            options.Accept(global::Opc.Ua.RobotIntent.DataTypeIds.LinearMoveIntentDataType,
                retrySupported: retrySupported);
            return options;
        }

        private IntentControllerHost NewHost(
            IntentControllerHostOptions options,
            IntentControllerState? controller = null,
            ScriptedExecutor? executor = null,
            Func<NodeState, ValueTask>? beforeRemoval = null)
        {
            var host = new IntentControllerHost(
                controller ?? m_controller,
                executor ?? m_executor,
                (node, ct) =>
                {
                    lock (m_addedLock)
                    {
                        m_added.Add(node);
                    }
                    return default;
                },
                options,
                async (node, ct) =>
                {
                    if (beforeRemoval != null)
                    {
                        await beforeRemoval(node).ConfigureAwait(false);
                    }
                    lock (m_addedLock)
                    {
                        m_added.Remove(node);
                    }
                },
                m_clock);
            host.Start(m_context);
            if (options.RequireControlAuthority)
            {
                Assert.That(host.RequestControl(m_context, m_session.Id, out _), Is.True);
                Assert.That(host.Controller.Capabilities!.MissionsSupported!.Value, Is.True);
            }
            return host;
        }

        private static MissionDataType SimpleMission(string missionId, string? intentId = null)
        {
            LinearMoveIntentDataType intent = Move();
            intent.IntentId = intentId ?? string.Empty;
            return new MissionDataType
            {
                MissionId = missionId,
                Steps =
                [
                    new MissionStepDataType
                    {
                        StepId = "s1",
                        SequenceId = 1,
                        Released = true,
                        Intent = intent
                    }
                ]
            };
        }

        private static LinearMoveIntentDataType Move()
        {
            return new LinearMoveIntentDataType
            {
                BufferMode = BufferModeEnum.Aborting,
                Target = new Pose3DDataType
                {
                    FrameId = "base",
                    Position = [1.0, 0.0, 0.0],
                    Orientation = [0.0, 0.0, 0.0, 1.0]
                }
            };
        }

        private static LinearMoveIntentDataType MoveWithId(string intentId)
        {
            LinearMoveIntentDataType intent = Move();
            intent.IntentId = intentId;
            return intent;
        }

        private MissionObjectState? FindMissionNode(NodeId nodeId)
        {
            lock (m_addedLock)
            {
                return m_added.OfType<MissionObjectState>()
                    .FirstOrDefault(n => n.NodeId == nodeId);
            }
        }

        private async Task WaitForIntentCompletion(NodeId operationNodeId)
        {
            for (int i = 0; i < 200; i++)
            {
                IntentOperationState? node;
                lock (m_addedLock)
                {
                    node = m_added.OfType<IntentOperationState>()
                        .FirstOrDefault(candidate => candidate.NodeId == operationNodeId);
                }
                if (node?.ExecutionState?.Value is ExecutionStateEnum state && IntentOutcome.IsTerminal(state))
                {
                    return;
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
            Assert.Fail("Intent did not reach terminal state within 2 seconds");
        }

        private static IntentFailureEnum ReadFailureEnum(MissionObjectState node)
        {
            return node.Result!.Value!.Failure;
        }

        private static string ReadFailureMessage(MissionObjectState node)
        {
            return node.Result!.Value!.Message.Text ?? string.Empty;
        }

        private async Task WaitForCompletion(NodeId operationNodeId)
        {
            for (int i = 0; i < 200; i++)
            {
                MissionObjectState? node = FindMissionNode(operationNodeId);
                if (node != null)
                {
                    ExecutionStateEnum state = node.ExecutionState?.Value is ExecutionStateEnum s
                        ? s
                        : ExecutionStateEnum.Accepted;
                    if (IntentOutcome.IsTerminal(state))
                    {
                        return;
                    }
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
            Assert.Fail("Mission did not reach terminal state within 2 seconds");
        }

        private ServiceMessageContext m_messageContext = null!;
        private SystemContext m_context = null!;
        private IntentControllerState m_controller = null!;
        private RetentionClock m_clock = null!;
        private ScriptedExecutor m_executor = null!;
        private IntentControllerHost? m_host;
        private readonly ISession m_session = CreateSession();
        private readonly Lock m_addedLock = new();
        private readonly List<NodeState> m_added = [];

        private sealed class ScriptedExecutor : IIntentExecutor
        {
            public SemaphoreSlim? Gate { get; set; }
            public IntentOutcome Outcome { get; set; } = IntentOutcome.Success;
            public Func<IntentExecution, IntentOutcome>? OutcomeFunc { get; set; }
            public Action<IntentExecution>? OnExecute { get; set; }
            public Exception? Exception { get; set; }

            public async ValueTask<IntentOutcome> ExecuteAsync(
                IntentExecution execution, CancellationToken cancellationToken)
            {
                OnExecute?.Invoke(execution);
                if (Exception != null)
                {
                    throw Exception;
                }
                if (Gate != null)
                {
                    await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                return OutcomeFunc?.Invoke(execution) ?? Outcome;
            }

            public bool CanCancel(IntentExecution execution)
            {
                return true;
            }
        }
    }
}
