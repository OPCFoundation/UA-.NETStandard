// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.AI.Inference;
using Opc.Ua.Server;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        /// <inheritdoc/>
        public bool TryGetRetainedInferenceModel(
            NodeId modelUsed, [NotNullWhen(true)] out RetainedInferenceModel? model)
        {
            lock (m_sync)
            {
                return m_retainedModels.TryGetValue(modelUsed, out model);
            }
        }

        private async ValueTask<InvokeMethodStateResult> InvokeWithAnsweringTargetAsync(
            ISystemContext context,
            MethodState method,
            DeploymentState deployment,
            AIInferenceBinding binding,
            IInlineInferenceBackend provider,
            ByteString payload,
            string contentType,
            ArrayOf<KeyValuePair> parameters,
            double timeout,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            bool exactPair = ReferenceEquals(deployment, m_primary) && m_definition.SupportsExactInlineFallback;
            IHoldLastInlineInferenceBackend? holdLast = deployment.FallbackPolicy?.Value == FallbackPolicyEnum.HoldLast
                ? InlineHoldLastProvider(binding)
                : null;
            if (provider.Site != InferenceSite.OnServer ||
                binding.Options.Site != InferenceSite.OnServer ||
                (!exactPair && deployment.FallbackPolicy?.Value != FallbackPolicyEnum.Fail && holdLast is null))
            {
                return new InvokeMethodStateResult { ServiceResult = StatusCodes.BadNotSupported };
            }
            long started = exactPair || holdLast is not null ? InlineHoldLastClock.GetTimestamp() : 0;

            ServiceResult authorization = await AuthorizeDeploymentAsync(context, deployment, method.NodeId, ct)
                .ConfigureAwait(false);
            if (ServiceResult.IsBad(authorization))
            {
                return new InvokeMethodStateResult { ServiceResult = authorization };
            }

            uint limit = binding.Options.MaxInlinePayloadSize;
            if (ExceedsInlineLimit(binding, payload) ||
                !double.IsFinite(timeout) ||
                timeout < 0 ||
                !HasUniqueParameterKeys(context.NamespaceUris, parameters))
            {
                return new InvokeMethodStateResult { ServiceResult = StatusCodes.BadInvalidArgument };
            }

            NodeId configuredModelId = ReferenceEquals(deployment, m_primary)
                ? m_primaryModel!.NodeId
                : m_fallbackModel!.NodeId;
            var request = new InlineInferenceRequest(deployment.NodeId, configuredModelId, binding.Model.Name,
                (context as ISessionSystemContext)?.SessionId ?? NodeId.Null, payload, contentType, parameters,
                timeout, limit);
            ServiceResult dispatch = CheckPayloadDispatch(deployment, binding);
            if (ServiceResult.IsBad(dispatch))
            {
                return new InvokeMethodStateResult { ServiceResult = dispatch };
            }
            if (exactPair)
            {
                return await InvokeInlineWithFallbackAsync(context, method, deployment, binding, request, started, ct)
                    .ConfigureAwait(false);
            }
            ServiceResult validation = provider.ValidateInlineRequest(request);
            if (validation is null || StatusCode.IsUncertain(validation.StatusCode))
            {
                return InvalidAnsweringEvidence();
            }
            if (ServiceResult.IsBad(validation))
            {
                return new InvokeMethodStateResult { ServiceResult = validation };
            }
            authorization = await AuthorizeDeploymentAsync(context, deployment, method.NodeId, ct)
                .ConfigureAwait(false);
            if (!ServiceResult.IsGood(authorization))
            {
                return new InvokeMethodStateResult { ServiceResult = authorization };
            }
            if (holdLast is not null)
            {
                return await InvokeHoldLastAsync(context, method, deployment, binding, holdLast, request, started, ct)
                    .ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            dispatch = CheckPayloadDispatch(deployment, binding);
            if (ServiceResult.IsBad(dispatch))
            {
                return new InvokeMethodStateResult { ServiceResult = dispatch };
            }
            InlineInferenceExecution execution = await provider.InvokeInlineAsync(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (execution?.Result is not { } result ||
                !IsCompleteInlineResult(result, execution.Target, binding.DeploymentId, limit))
            {
                return InvalidAnsweringEvidence();
            }

            authorization = await AuthorizeDeploymentAsync(context, deployment, method.NodeId, ct)
                .ConfigureAwait(false);
            if (ServiceResult.IsBad(authorization))
            {
                return new InvokeMethodStateResult { ServiceResult = authorization };
            }

            RetainedInferenceModel? model;
            lock (m_sync)
            {
                ct.ThrowIfCancellationRequested();
                model = execution.Target is { } target
                    ? RetainAnsweringModel(deployment.NodeId, target)
                    : null;
            }
            RecordAttempt(
                deployment, result.FinishReason is not (FinishReasonEnum.Error or FinishReasonEnum.Cancelled));
            return ProjectInlineResult(result, model);
        }

        private static ModelIdentitySnapshotDataType SnapshotIdentity(RetainedInferenceModel? model)
        {
            InferenceModelIdentity? identity = model?.CopyIdentity();
            return new ModelIdentitySnapshotDataType
            {
                ModelId = identity?.ModelId ?? string.Empty,
                Version = identity?.Version ?? string.Empty,
                Digest = identity is null ? ByteString.Empty : identity.Digest,
                DigestAlgorithm = identity?.DigestAlgorithm ?? string.Empty,
                DigestProvenance = identity?.DigestProvenance ?? DigestProvenanceEnum.NotAvailable
            };
        }

        private static InvokeMethodStateResult ProjectInlineResult(
            InvokeMethodStateResult result, RetainedInferenceModel? model, bool held = false, bool modelResolves = true)
        {
            return new InvokeMethodStateResult
            {
                ServiceResult = result.ServiceResult,
                ResponsePayload = result.ResponsePayload,
                ResponseContentType = result.ResponseContentType,
                ModelUsed = model is not null && modelResolves ? model.ModelNodeId : NodeId.Null,
                ModelUsedIdentity = SnapshotIdentity(model),
                ResultIsHeld = held,
                ResultTimestamp = result.ResultTimestamp,
                Usage = result.Usage,
                FinishReason = result.FinishReason,
                SafetyAssessment = result.SafetyAssessment,
                RetryAfter = result.RetryAfter,
                TransferRequired = result.TransferRequired,
                Transfer = result.Transfer
            };
        }

        private RetainedInferenceModel? RetainConfiguredAnswer(InferenceOutcome outcome)
        {
            lock (m_sync)
            {
                bool primary = m_primaryModel?.NodeId == outcome.ModelUsed;
                ModelState? node = primary ? m_primaryModel : m_fallbackModel;
                DeploymentState? deployment = primary ? m_primary : m_fallback;
                AIInferenceBinding? binding = primary ? m_definition.Primary : m_definition.Fallback;
                if (node is null ||
                    deployment is null ||
                    binding is null ||
                    node.NodeId != outcome.ModelUsed ||
                    !ReferenceEquals(FindPredefinedNode<ModelState>(node.NodeId), node) ||
                    (!string.Equals(outcome.Result.ModelUsed, binding.Model.Name, StringComparison.Ordinal) &&
                        !binding.Options.AcceptedModelAliases.Contains(outcome.Result.ModelUsed)))
                {
                    return null;
                }

                if (!m_retainedModels.TryGetValue(node.NodeId, out RetainedInferenceModel? retained))
                {
                    BackendModel model = binding.Model;
                    var identity = new InferenceModelIdentity(ConfiguredModelId(model), model.Version,
                        new ByteString(model.Digest), model.DigestAlgorithm, ConfiguredDigestProvenance(model));
                    retained = new RetainedInferenceModel(
                        deployment.NodeId, binding.DeploymentId, node.NodeId, identity);
                    m_retainedModels.Add(node.NodeId, retained);
                }
                return retained;
            }
        }

        private RetainedInferenceModel RetainAnsweringModel(NodeId deploymentNodeId, InferenceAnsweringTarget target)
        {
            lock (m_sync)
            {
                var key = (deploymentNodeId, target);
                if (m_answeringModels.TryGetValue(key, out RetainedInferenceModel? model))
                {
                    return model;
                }

                InferenceModelIdentity identity = target.CopyIdentity();
                string browseName = FormattableString.Invariant($"AnsweringModel_{m_answeringModels.Count + 1}");
                ModelState node = CreateModel(target.Model, browseName, identity);
                AddressSpace.AddNode(node, new AddNodeOptions { EmitModelChange = false });

                model = new RetainedInferenceModel(deploymentNodeId, target.DeploymentId, node.NodeId, identity);
                m_answeringModels.Add(key, model);
                m_retainedModels.Add(node.NodeId, model);
                return model;
            }
        }

        private static bool IsCompleteInlineResult(
            InvokeMethodStateResult result, InferenceAnsweringTarget? target, string deploymentId, uint limit)
        {
            if (result.ServiceResult is not { } operation ||
                !StatusCode.IsGood(operation.StatusCode) ||
                result.ResultTimestamp.IsNull ||
                result.ResultIsHeld ||
                result.Usage is null ||
                result.SafetyAssessment.IsNull ||
                result.ResponsePayload.IsNull ||
                result.ResponseContentType is null ||
                result.ResponsePayload.Length > limit ||
                result.TransferRequired ||
                !result.Transfer.IsNull ||
                !double.IsFinite(result.RetryAfter) ||
                result.RetryAfter < 0 ||
                (result.FinishReason == FinishReasonEnum.Error &&
                    (result.ResponsePayload.Length != 0 || result.ResponseContentType.Length != 0)))
            {
                return false;
            }

            return target is null
                ? result.FinishReason is
                    FinishReasonEnum.Error or FinishReasonEnum.Cancelled or FinishReasonEnum.Filtered
                : string.Equals(target.DeploymentId, deploymentId, StringComparison.Ordinal);
        }

        private static bool HasUniqueParameterKeys(NamespaceTable namespaces, ArrayOf<KeyValuePair> parameters)
        {
            HashSet<(string Uri, string Name)>? names = parameters.Count > 1 ? [] : null;
            foreach (KeyValuePair parameter in parameters)
            {
                if (parameter?.Key.Name is not { Length: > 0 } name ||
                    namespaces.GetString(parameter.Key.NamespaceIndex) is not { } uri ||
                    (names != null && !names.Add((uri, name))))
                {
                    return false;
                }
            }
            return true;
        }

        private static InvokeMethodStateResult InvalidAnsweringEvidence()
        {
            return new InvokeMethodStateResult
            {
                ServiceResult = ServiceResult.Create(
                    StatusCodes.BadUnexpectedError, "The inline provider did not return valid answering evidence.")
            };
        }

        private readonly Dictionary<(NodeId, InferenceAnsweringTarget), RetainedInferenceModel> m_answeringModels = [];
        private readonly Dictionary<NodeId, RetainedInferenceModel> m_retainedModels = [];
    }
}
