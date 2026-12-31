// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;

namespace Opc.Ua.RobotIntent.Server
{
    public sealed partial class IntentControllerHost
    {
        private static bool HasParallelDivergence(ArrayOf<MissionTransitionDataType> transitions)
        {
            foreach (MissionTransitionDataType transition in transitions)
            {
                if (transition?.DivergenceKind == DivergenceKindEnum.Parallel)
                {
                    return true;
                }
            }
            return false;
        }

        private MissionAdvanceResult StartParallelStepsLocked(
            ISystemContext context, MissionEntry mission, NodeId? sessionId)
        {
            ParallelMission parallel = mission.Parallel!;
            if (IntentOutcome.IsTerminal(mission.State) || mission.CancellationRequested || parallel.Stopping)
            {
                return MissionAdvanceResult.Refused;
            }

            bool waitingForRelease = false;
            if (parallel.End is null)
            {
                foreach (int index in parallel.ReadySteps(mission))
                {
                    if (!mission.Mission.Steps[index].Released || m_paused)
                    {
                        waitingForRelease = true;
                        continue;
                    }
                    if (StartParallelStepLocked(context, mission, sessionId, index) is { } failure)
                    {
                        StopParallelMissionLocked(context, mission, failure);
                        return MissionAdvanceResult.Refused;
                    }
                }
            }
            else if (parallel.Operations.Count == 0)
            {
                // Drain one recovery at a time. A refusal must not skip the next recovery.
                while (parallel.PendingCompensations.Count != 0)
                {
                    string stepId = parallel.PendingCompensations.Peek();
                    int index = MissionRules.IndexOfStep(mission.Mission.Steps, stepId);
                    if (!mission.Mission.Steps[index].Released || m_paused)
                    {
                        waitingForRelease = true;
                        break;
                    }
                    parallel.PendingCompensations.Dequeue();
                    if (StartParallelStepLocked(context, mission, sessionId, index) is not { } refusal)
                    {
                        break;
                    }
                    if (mission.Compensation is { } compensation && compensation.StepId == stepId)
                    {
                        compensation.Result = IntentOutcome.Fail(refusal.Failure, refusal.Message);
                    }
                }
            }

            if (parallel.Operations.Count > 0)
            {
                if (!m_paused && mission.State is ExecutionStateEnum.WaitingForRelease or ExecutionStateEnum.Suspended)
                {
                    SetMissionStateLocked(context, mission, ExecutionStateEnum.Executing);
                }
                PublishMissionLocked(context, mission);
                return MissionAdvanceResult.Started;
            }
            if (waitingForRelease)
            {
                SetMissionStateLocked(context, mission, m_paused
                    ? ExecutionStateEnum.Suspended
                    : ExecutionStateEnum.WaitingForRelease);
                PublishMissionLocked(context, mission);
                return MissionAdvanceResult.Deferred;
            }
            if (parallel.End is { } end)
            {
                mission.CurrentStepId = end.StepId;
                FinishMissionLocked(context, mission, end.State, end.Failure, end.Message,
                    causedByStep: end.StepId.Length != 0);
            }
            else
            {
                FinishMissionLocked(context, mission, ExecutionStateEnum.Succeeded);
            }
            return MissionAdvanceResult.Exhausted;
        }

        private ParallelEnd? StartParallelStepLocked(
            ISystemContext context, MissionEntry mission, NodeId? sessionId, int index)
        {
            ParallelMission parallel = mission.Parallel!;
            MissionStepDataType step = mission.Mission.Steps[index];
            string stepId = step.StepId!;
            IntentDataType intent = CloneIntent(step.Intent!);
            string baseId = mission.GetBaseIntentId(step, index);
            int attempt = mission.IncrementAttempt(stepId);
            IntentEntry? predecessor = null;
            if (attempt > 1 && !TryGetStepPredecessor(step, out predecessor))
            {
                return new ParallelEnd(ExecutionStateEnum.Failed, IntentFailureEnum.ParameterInvalid,
                    "The retry predecessor is no longer available.", stepId);
            }
            intent.IntentId = baseId;
            ArrayOf<string> resources;
#pragma warning disable CA1031 // application resource discovery must fail the step rather than start unclaimed work
            try
            {
                resources = GetParallelResources(intent);
            }
            catch (Exception ex)
            {
                m_logger?.IntentExecutorFault(ex, baseId);
                return new ParallelEnd(ExecutionStateEnum.Failed, IntentFailureEnum.Other, ex.Message, stepId);
            }
#pragma warning restore CA1031
            IntentAdmission admission = SubmitCore(context, sessionId, ClientNameOf(context),
                intent, mission.MissionId, baseId, baseId, resources, mission, predecessor);
            if (!admission.Accepted)
            {
                return new ParallelEnd(ExecutionStateEnum.Failed, admission.Failure,
                    admission.Message ?? "A mission step was refused.", stepId);
            }
            parallel.Operations.Add(admission.IntentId, stepId);
            step.Intent!.IntentId = admission.IntentId;
            IntentEntry operation = m_intents[admission.IntentId];
            MissionRules.SetStatus(mission.Mission.Steps, index, operation.State, operation.Node?.NodeId);
            return null;
        }

        private ArrayOf<string> GetParallelResources(IntentDataType intent)
        {
            if (intent.BlockingMode is not (BlockingModeEnum.None or BlockingModeEnum.Soft) ||
                m_executor is not IParallelIntentExecutor parallel)
            {
                return [];
            }
            ArrayOf<string> claims = parallel.GetParallelResourceClaims(intent);
            foreach (string claim in claims)
            {
                if (string.IsNullOrEmpty(claim))
                {
                    return [];
                }
            }
            return new ArrayOf<string>(claims.ToArray());
        }

        private void AdvanceParallelMissionLocked(
            ISystemContext context, MissionEntry mission, IntentEntry source, IntentOutcome outcome)
        {
            ParallelMission parallel = mission.Parallel!;
            if (!parallel.Operations.TryGetValue(source.IntentId, out string? stepId))
            {
                return;
            }
            int index = MissionRules.IndexOfStep(mission.Mission.Steps, stepId);
            MissionRules.SetStatus(mission.Mission.Steps, index, outcome.State, source.Node?.NodeId);
            if (mission.Compensation is { } compensation && compensation.StepId == stepId)
            {
                compensation.Operation = source.Node?.NodeId ?? NodeId.Null;
                compensation.Result = outcome;
            }
            if (mission.CancellationRequested)
            {
                parallel.Operations.Remove(source.IntentId);
                FinishCancelledMissionLocked(context, mission);
                return;
            }

            MissionStepDataType step = mission.Mission.Steps[index];
            if (step.ErrorPolicy == ErrorPolicyEnum.Compensate &&
                outcome.State is ExecutionStateEnum.Failed or ExecutionStateEnum.Retriable &&
                parallel.End?.State != ExecutionStateEnum.Cancelled)
            {
                // The result describes only the controlling failure, but a sibling
                // that fails while stopping can still require its own recovery.
                parallel.PendingCompensations.Enqueue(step.FallbackStepId!);
                if (parallel.End is null)
                {
                    mission.Compensation = new MissionCompensation(
                        step.FallbackStepId!, stepId, source.Node?.NodeId ?? NodeId.Null, outcome);
                }
            }
            if (parallel.End is not null)
            {
                parallel.Operations.Remove(source.IntentId);
                StartParallelStepsLocked(context, mission, ControlOwner);
                return;
            }
            if (outcome.State == ExecutionStateEnum.Cancelled)
            {
                parallel.Operations.Remove(source.IntentId);
                StopParallelMissionLocked(context, mission, new ParallelEnd(
                    ExecutionStateEnum.Cancelled, outcome.Failure, outcome.Message ?? string.Empty,
                    stepId, source.Node?.NodeId ?? NodeId.Null));
                return;
            }

            if (outcome.State != ExecutionStateEnum.Succeeded)
            {
                switch (step.ErrorPolicy)
                {
                    case ErrorPolicyEnum.Retry when outcome.State == ExecutionStateEnum.Retriable &&
                        mission.StepAttempts[stepId] <= mission.RetryLimit:
                        parallel.Operations.Remove(source.IntentId);
                        StartParallelStepsLocked(context, mission, ControlOwner);
                        return;
                    case ErrorPolicyEnum.Fallback:
                        parallel.Decisions.Add(stepId, [step.FallbackStepId!]);
                        parallel.Operations.Remove(source.IntentId);
                        StartParallelStepsLocked(context, mission, ControlOwner);
                        return;
                    case ErrorPolicyEnum.Skip:
                        break;
                    default:
                        parallel.Operations.Remove(source.IntentId);
                        StopParallelMissionLocked(context, mission, new ParallelEnd(
                            ExecutionStateEnum.Failed, outcome.Failure, outcome.Message ?? "The mission step failed.",
                            stepId, source.Node?.NodeId ?? NodeId.Null));
                        return;
                }
            }

            var completion = new MissionCompletionRecord(outcome.State, outcome.Failure, source.IntentId,
                ExpandedNodeId.ToNodeId(source.Intent.TypeId, m_namespaceUris), source.Node?.NodeId ?? NodeId.Null);
            MissionTransitionSelection selected = SelectTransitionUnlocked(mission.Mission.Transitions, stepId,
                completion);
            parallel.Operations.Remove(source.IntentId);
            if (mission.CancellationRequested)
            {
                FinishCancelledMissionLocked(context, mission);
            }
            else if (parallel.End is not null)
            {
                StartParallelStepsLocked(context, mission, ControlOwner);
            }
            else if (selected.EvaluationError is { } error)
            {
                StopParallelMissionLocked(context, mission, new ParallelEnd(ExecutionStateEnum.Failed,
                    IntentFailureEnum.ConditionEvaluationFailed, $"Condition from step '{stepId}' failed: {error}"));
            }
            else if (selected.HasOutgoingTransitions && selected.Transitions.IsEmpty)
            {
                StopParallelMissionLocked(context, mission,
                    new ParallelEnd(ExecutionStateEnum.Failed, IntentFailureEnum.NoTransition, string.Empty));
            }
            else
            {
                parallel.Decisions.Add(stepId, [.. selected.Transitions.ToList().Select(edge => edge.ToStepId!)]);
                StartParallelStepsLocked(context, mission, ControlOwner);
            }
        }

        private void StopParallelMissionLocked(ISystemContext context, MissionEntry mission, ParallelEnd end)
        {
            ParallelMission parallel = mission.Parallel!;
            parallel.End ??= end;
            // Cancelling queued work completes it inline, and CanCancel releases the
            // lock. Neither may start a recovery that this stop would then cancel.
            parallel.Stopping = true;
            try
            {
                foreach (IntentEntry queued in m_queue.Where(intent => intent.MissionId == mission.MissionId).ToArray())
                {
                    CancelLocked(context, queued, IntentFailureEnum.None, StopModeEnum.OnPath);
                }
                HashSet<IntentEntry> confirmed = ConfirmCancellationLocked(mission.MissionId);
                foreach (IntentEntry executing in confirmed)
                {
                    if (m_active.Contains(executing) &&
                        executing.State == ExecutionStateEnum.Executing &&
                        CapabilityPermitsCancelLocked(executing.Intent))
                    {
                        CancelLocked(context, executing, IntentFailureEnum.None, StopModeEnum.OnPath);
                    }
                }
            }
            finally
            {
                parallel.Stopping = false;
            }
            StartParallelStepsLocked(context, mission, ControlOwner);
        }

        private sealed record ParallelEnd(
            ExecutionStateEnum State, IntentFailureEnum Failure, string Message, string StepId = "",
            NodeId Operation = default);

        private sealed class ParallelMission
        {
            public Dictionary<string, string> Operations { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, ArrayOf<string>> Decisions { get; } = new(StringComparer.Ordinal);
            public Queue<string> PendingCompensations { get; } = new();
            public bool Stopping { get; set; }
            public ParallelEnd? End { get; set; }

            public ArrayOf<int> ReadySteps(MissionEntry mission)
            {
                ArrayOf<MissionStepDataType> steps = mission.Mission.Steps;
                var indices = new Dictionary<string, int>(steps.Count, StringComparer.Ordinal);
                for (int i = 0; i < steps.Count; i++)
                {
                    indices.Add(steps[i].StepId!, i);
                }
                var successors = new List<int>?[steps.Count];
                var incoming = new int[steps.Count];
                foreach (MissionTransitionDataType transition in mission.Mission.Transitions)
                {
                    AddEdge(indices[transition.FromStepId!], indices[transition.ToStepId!]);
                }
                foreach (KeyValuePair<int, int> recovery in mission.RecoveryOwners)
                {
                    AddEdge(recovery.Value, recovery.Key);
                }

                var order = new Queue<int>();
                for (int i = 0; i < incoming.Length; i++)
                {
                    if (incoming[i] == 0)
                    {
                        order.Enqueue(i);
                    }
                }
                var selected = new bool[steps.Count];
                selected[0] = true;
                var pending = new bool[steps.Count];
                var busy = new HashSet<string>(Operations.Values, StringComparer.Ordinal);
                var ready = new List<int>();
                while (order.Count > 0)
                {
                    int from = order.Dequeue();
                    string stepId = steps[from].StepId!;
                    bool decided = Decisions.TryGetValue(stepId, out ArrayOf<string> targets);
                    if (selected[from] && !pending[from] && !decided && !busy.Contains(stepId))
                    {
                        ready.Add(from);
                    }
                    if (successors[from] is not { } edges)
                    {
                        continue;
                    }
                    foreach (int to in edges)
                    {
                        if (decided)
                        {
                            selected[to] |= targets.Contains(steps[to].StepId!);
                        }
                        else
                        {
                            pending[to] |= selected[from] || pending[from];
                        }
                        if (--incoming[to] == 0)
                        {
                            order.Enqueue(to);
                        }
                    }
                }
                ready.Sort();
                return [.. ready];

                void AddEdge(int from, int to)
                {
                    (successors[from] ??= []).Add(to);
                    incoming[to]++;
                }
            }
        }
    }
}
