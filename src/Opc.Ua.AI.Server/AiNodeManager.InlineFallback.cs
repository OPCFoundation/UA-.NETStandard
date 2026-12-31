// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.AI.Inference;
using Opc.Ua.Server;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        private async ValueTask<InvokeMethodStateResult> InvokeInlineWithFallbackAsync(
            ISystemContext context, MethodState method, DeploymentState primary, AIInferenceBinding primaryBinding,
            InlineInferenceRequest request, long started, CancellationToken ct)
        {
            if (context is not ServerSystemContext { OperationContext: { } operation } ||
                !IsCurrentInlineSession(operation) ||
                CaptureOwner(context, sessionBound: true) is not { ContinuityKey: not null } owner)
            {
                return new InvokeMethodStateResult { ServiceResult = StatusCodes.BadUserAccessDenied };
            }

            var source = (IInlineFallbackPrimary)primaryBinding.Provider;
            AIInferenceBinding targetBinding = m_definition.Fallback!;
            var alternate = (IInlineFallbackTarget)targetBinding.Provider;
            DeploymentState target = m_fallback!;
            TimeProvider clock = InlineHoldLastClock;
            double timeout = request.Timeout == 0 ? 30_000 : request.Timeout;

            CheckInlineOperation(operation, ct);
            if (RemainingTime() <= 0 || !HasExactFallbackLink(primary, target))
            {
                return RefuseHandoff();
            }

            InlineInferenceRequest primaryRequest = CopyFallbackInput(request);
            ServiceResult validation = source.ValidateInlineRequest(primaryRequest);
            if (validation is null || StatusCode.IsUncertain(validation.StatusCode))
            {
                return InvalidAnsweringEvidence();
            }
            if (ServiceResult.IsBad(validation))
            {
                return new InvokeMethodStateResult { ServiceResult = validation };
            }

            bool primaryAllowed = await CanCallAsync(primary, method).ConfigureAwait(false);
            CheckInlineOperation(operation, ct);
            if (!primaryAllowed ||
                !HasCurrentCaller() ||
                !HasExactFallbackLink(primary, target) ||
                RemainingTime() <= 0)
            {
                return RefuseHandoff();
            }

            InlineFallbackPrimaryOutcome outcome = await source.TryInvokeInlinePrimaryAsync(primaryRequest, ct)
                .ConfigureAwait(false);
            CheckInlineOperation(operation, ct);
            if (!ReferenceEquals(outcome, InlineFallbackPrimaryOutcome.Unavailable))
            {
                return await FinalizeAsync(primary, method, primaryBinding, outcome?.Execution, isAlternate: false)
                    .ConfigureAwait(false);
            }

            if (target.Invoke is not { } targetMethod ||
                !CanHandoff(targetMethod) ||
                !await CanCallBothAsync(targetMethod).ConfigureAwait(false) ||
                !CanHandoff(targetMethod))
            {
                return RefuseHandoff();
            }

            var handoff = new InlineFallbackRequest(request, request with
            {
                DeploymentId = target.NodeId,
                ConfiguredModelId = m_fallbackModel!.NodeId,
                ModelName = targetBinding.Model.Name,
                Timeout = RemainingTime()
            });
            CheckInlineOperation(operation, ct);
            InlineInferenceRequest validationInput = CopyFallbackInput(request);
            validation = alternate.ValidateInlineFallbackRequest(new InlineFallbackRequest(
                validationInput, handoff.Dispatch with
                {
                    Payload = validationInput.Payload,
                    Parameters = validationInput.Parameters
                }));
            CheckInlineOperation(operation, ct);
            // The provider ran a contract check. Do not carry the earlier permission decision across it.
            if (validation is null ||
                !ServiceResult.IsGood(validation) ||
                !CanHandoff(targetMethod) ||
                !await CanCallBothAsync(targetMethod).ConfigureAwait(false) ||
                !CanHandoff(targetMethod))
            {
                return RefuseHandoff();
            }
            double remaining = RemainingTime();
            if (remaining <= 0)
            {
                return RefuseHandoff();
            }

            CheckInlineOperation(operation, ct);
            ValueTask<InlineInferenceExecution> pending = alternate.InvokeInlineFallbackAsync(
                handoff with { Dispatch = handoff.Dispatch with { Timeout = remaining } }, ct);
            RecordAttempt(primary, succeeded: false);
            InlineInferenceExecution answer = await pending.ConfigureAwait(false);
            return await FinalizeAsync(target, targetMethod, targetBinding, answer, isAlternate: true)
                .ConfigureAwait(false);

            double RemainingTime()
            {
                return Math.Min(timeout - clock.GetElapsedTime(started).TotalMilliseconds,
                    (operation.OperationDeadline - DateTime.UtcNow).TotalMilliseconds);
            }

            bool HasCurrentCaller()
            {
                return IsCurrentInlineSession(operation) && IsOwner(context, owner);
            }

            bool CanHandoff(MethodState targetMethod)
            {
                CheckInlineOperation(operation, ct);
                return HasExactFallbackLink(primary, target) &&
                    ReferenceEquals(primary.Invoke, method) &&
                    ReferenceEquals(target.Invoke, targetMethod) &&
                    HasCurrentCaller() &&
                    RemainingTime() > 0;
            }

            async ValueTask<bool> CanCallAsync(DeploymentState deployment, MethodState call)
            {
                return ReferenceEquals(deployment.Invoke, call) &&
                    ReferenceEquals(FindPredefinedNode<MethodState>(call.NodeId), call) &&
                    ServiceResult.IsGood(await AuthorizeDeploymentAsync(context, deployment, call.NodeId, ct)
                        .ConfigureAwait(false));
            }

            async ValueTask<bool> CanCallBothAsync(MethodState targetMethod)
            {
                return await CanCallAsync(primary, method).ConfigureAwait(false) &&
                    await CanCallAsync(target, targetMethod).ConfigureAwait(false);
            }

            async ValueTask<InvokeMethodStateResult> FinalizeAsync(
                DeploymentState answering, MethodState call, AIInferenceBinding binding,
                InlineInferenceExecution? result, bool isAlternate)
            {
                CheckInlineOperation(operation, ct);
                if (result?.Result is not { } exact ||
                    !IsCompleteInlineResult(exact, result.Target, binding.DeploymentId,
                        request.MaxInlineResponseBytes) ||
                    (isAlternate && result.Target is { } actual && !IsImmutableInlineTarget(actual)))
                {
                    return InvalidAnsweringEvidence();
                }

                bool allowed = isAlternate ? await CanCallBothAsync(call).ConfigureAwait(false)
                    : await CanCallAsync(answering, call).ConfigureAwait(false);
                CheckInlineOperation(operation, ct);
                if (!allowed || !HasCurrentCaller())
                {
                    return new InvokeMethodStateResult { ServiceResult = StatusCodes.BadUserAccessDenied };
                }
                if (RemainingTime() <= 0)
                {
                    return new InvokeMethodStateResult { ServiceResult = StatusCodes.BadTimeout };
                }

                RetainedInferenceModel? model;
                lock (m_sync)
                {
                    CheckInlineOperation(operation, ct);
                    model = result.Target is { } exactTarget
                        ? RetainAnsweringModel(answering.NodeId, exactTarget)
                        : null;
                }
                using RetainedModelAdoption? retainedInvocation = model is null
                    ? null
                    : await OfferRetainedInferenceModelAsync(context, call, answering, model, ct)
                        .ConfigureAwait(false);
                if (retainedInvocation is not null)
                {
                    if ((isAlternate &&
                        (!await CanCallAsync(primary, method).ConfigureAwait(false) ||
                            !HasExactFallbackLink(primary, target) ||
                            !ReferenceEquals(target.Invoke, call))) ||
                        !HasCurrentCaller())
                    {
                        return new InvokeMethodStateResult { ServiceResult = StatusCodes.BadUserAccessDenied };
                    }
                    CheckInlineOperation(operation, ct);
                    if (RemainingTime() <= 0)
                    {
                        return new InvokeMethodStateResult { ServiceResult = StatusCodes.BadTimeout };
                    }
                }
                RecordAttempt(answering,
                    exact.FinishReason is not (FinishReasonEnum.Error or FinishReasonEnum.Cancelled));
                InvokeMethodStateResult response = ProjectInlineResult(exact, model);
                retainedInvocation?.Commit(context);
                return response;
            }

            InvokeMethodStateResult RefuseHandoff()
            {
                RecordAttempt(primary, succeeded: false);
                return ProjectInlineResult(new InvokeMethodStateResult
                {
                    ServiceResult = ServiceResult.Good,
                    ResponsePayload = ByteString.Empty,
                    ResponseContentType = string.Empty,
                    ResultTimestamp = clock.GetUtcNow().UtcDateTime,
                    Usage = new UsageDataType(),
                    FinishReason = FinishReasonEnum.Error,
                    SafetyAssessment = [],
                    Transfer = NodeId.Null
                }, null);
            }
        }

        private bool HasExactFallbackLink(DeploymentState primary, DeploymentState target)
        {
            if (!ReferenceEquals(FindDeployment(primary.NodeId), primary) ||
                !ReferenceEquals(FindDeployment(target.NodeId), target) ||
                primary.FallbackPolicy?.Value != FallbackPolicyEnum.FallBackTo ||
                target.FallbackPolicy?.Value != FallbackPolicyEnum.Fail ||
                !MatchesFallbackDeclarations(primary, m_definition.Primary) ||
                !MatchesFallbackDeclarations(target, m_definition.Fallback!) ||
                m_primaryModel is not { } primaryModel ||
                m_fallbackModel is not { } targetModel ||
                !ReferenceEquals(FindPredefinedNode<ModelState>(primaryModel.NodeId), primaryModel) ||
                !ReferenceEquals(FindPredefinedNode<ModelState>(targetModel.NodeId), targetModel))
            {
                return false;
            }

            NodeId link = RefType(Opc.Ua.AI.ReferenceTypeIds.FallsBackTo);
            NodeId uses = RefType(Opc.Ua.AI.ReferenceTypeIds.UsesModel);
            return !link.IsNull &&
                !uses.IsNull &&
                MatchesExactReference(primary, link, inverse: false, target.NodeId) &&
                MatchesExactReference(target, link, inverse: true, primary.NodeId) &&
                MatchesExactReference(target, link, inverse: false, NodeId.Null) &&
                MatchesExactReference(primary, uses, inverse: false, primaryModel.NodeId) &&
                MatchesExactReference(target, uses, inverse: false, targetModel.NodeId);
        }

        private static bool MatchesFallbackDeclarations(DeploymentState node, AIInferenceBinding binding)
        {
            return ServiceResult.IsGood(CheckPayloadDispatch(node, binding)) &&
                binding.Provider.Site == InferenceSite.OnServer &&
                node.DeploymentId?.Value == binding.DeploymentId &&
                node.InferenceLocation?.Value == InferenceLocationEnum.OnServer &&
                node.EgressPermitted?.Value == false &&
                node.RetainsInput?.Value == binding.Options.RetainsInput &&
                string.Equals(node.DataJurisdiction?.Value, binding.Options.DataJurisdiction,
                    StringComparison.Ordinal) &&
                node.VersionBinding?.Value == VersionBindingEnum.Pinned &&
                node.MaxInlinePayloadSize?.Value == binding.Options.MaxInlinePayloadSize;
        }

        private bool MatchesExactReference(DeploymentState node, NodeId type, bool inverse, NodeId target)
        {
            var references = new List<IReference>();
            node.GetReferences(SystemContext, references);
            bool matched = false;
            foreach (IReference reference in references)
            {
                if (reference.IsInverse != inverse ||
                    (reference.ReferenceTypeId != type && !Context.TypeTree.IsTypeOf(reference.ReferenceTypeId, type)))
                {
                    continue;
                }
                if (matched ||
                    target.IsNull ||
                    reference.ReferenceTypeId != type ||
                    reference.TargetId != (ExpandedNodeId)target)
                {
                    return false;
                }
                matched = true;
            }
            return matched || target.IsNull;
        }

        private static InlineInferenceRequest CopyFallbackInput(InlineInferenceRequest request)
        {
            var parameters = new KeyValuePair[request.Parameters.Count];
            for (int i = 0; i < parameters.Length; i++)
            {
                KeyValuePair parameter = request.Parameters[i];
                parameters[i] = new KeyValuePair { Key = parameter.Key, Value = parameter.Value.Copy() };
            }
            return request with
            {
                Payload = request.Payload.Copy(),
                Parameters = new ArrayOf<KeyValuePair>(parameters)
            };
        }
    }
}
