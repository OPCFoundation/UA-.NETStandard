// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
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
                if (m_retainedModels.TryGetValue(modelUsed, out model) && ResolvePublishedModel(model) is not null)
                {
                    return true;
                }
                model = null;
                return false;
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
            long started = exactPair || holdLast is not null || m_modelAdoptions is not null
                ? InlineHoldLastClock.GetTimestamp() : 0;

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
            using RetainedModelAdoption? retainedInvocation = model is null
                ? null
                : await OfferRetainedInferenceModelAsync(context, method, deployment, model, ct)
                    .ConfigureAwait(false);
            if (retainedInvocation is not null &&
                InlineHoldLastClock.GetElapsedTime(started).TotalMilliseconds >= TimeoutOrDefault(timeout))
            {
                return new InvokeMethodStateResult { ServiceResult = StatusCodes.BadTimeout };
            }
            RecordAttempt(
                deployment, result.FinishReason is not (FinishReasonEnum.Error or FinishReasonEnum.Cancelled));
            InvokeMethodStateResult response = ProjectInlineResult(result, model);
            retainedInvocation?.Commit(context);
            return response;
        }

        /// <summary>
        /// Grants the registered consumer a single acquisition capability for this accepted invocation.
        /// </summary>
        private async ValueTask<RetainedModelAdoption?> OfferRetainedInferenceModelAsync(
            ISystemContext context,
            MethodState method,
            DeploymentState deployment,
            RetainedInferenceModel model,
            CancellationToken ct)
        {
            if (m_modelAdoptions is null ||
                m_definition.RetainedModelConsumer is not { } consumer ||
                context is not ServerSystemContext { OperationContext: { } operation } ||
                !HasCurrentInlineIdentity(operation) ||
                Server.TryGetManagedNodeHost() is not { } host ||
                CaptureOwner(context, sessionBound: true) is not { } owner)
            {
                return null;
            }
            ModelState node = ResolvePublishedModel(model) ??
                throw new ServiceResultException(StatusCodes.BadInvalidState);
            var adoption = new RetainedModelAdoption(
                m_modelAdoptions,
                m_logger,
                model,
                () =>
                {
                    IDisposable? hold = host.TryAcquireRetainedNodeDependency(this, node);
                    return hold is null ? null : hold.Dispose;
                });
            try
            {
                CheckInlineOperation(operation, ct);
                ServiceResult initial = await AuthorizeDeploymentAsync(
                    context, deployment, method.NodeId, ct).ConfigureAwait(false);
                if (!ServiceResult.IsGood(initial))
                {
                    throw new ServiceResultException(initial);
                }
                await consumer.OnRetainedInferenceModelAsync(adoption.Invocation, ct).ConfigureAwait(false);
                adoption.Invocation.Seal();
                CheckInlineOperation(operation, ct);
                ServiceResult authorization = await AuthorizeDeploymentAsync(
                    context, deployment, method.NodeId, ct).ConfigureAwait(false);
                CheckInlineOperation(operation, ct);
                if (!ServiceResult.IsGood(authorization) ||
                    !IsCurrentInlineSession(operation) ||
                    !IsOwner(context, owner) ||
                    !ReferenceEquals(deployment.Invoke, method) ||
                    !ReferenceEquals(FindPredefinedNode<MethodState>(method.NodeId), method) ||
                    !ReferenceEquals(FindPredefinedNode<DeploymentState>(deployment.NodeId), deployment))
                {
                    throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
                }
                if (ResolvePublishedModel(model) is null)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                return adoption;
            }
            catch
            {
                adoption.Dispose();
                throw;
            }
        }

        private bool IsCurrentInlineSession(OperationContext operation)
        {
            return HasCurrentInlineIdentity(operation) &&
                operation.Session is { HasExpired: false, IsClosing: false } session &&
                SessionManager.ContainsRegisteredSession(Context.Services.SessionManager, session);
        }

        private ModelState? ResolvePublishedModel(RetainedInferenceModel model)
        {
            return model.PublishedNode.TryGetTarget(out ModelState? node) &&
                ReferenceEquals(FindPredefinedNode<ModelState>(model.ModelNodeId), node) ? node : null;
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
                        deployment.NodeId, binding.DeploymentId, node, identity);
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
                    if (ResolvePublishedModel(model) is not null)
                    {
                        return model;
                    }

                    m_answeringModels.Remove(key);
                    m_retainedModels.Remove(model.ModelNodeId);
                    // A consumer must not adopt a different instance on this stale invocation.
                    if (m_definition.RetainedModelConsumer is not null)
                    {
                        throw new ServiceResultException(StatusCodes.BadInvalidState);
                    }
                }

                if (m_root?.Models is not { } models ||
                    !ReferenceEquals(FindPredefinedNode<FolderState>(models.NodeId), models))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                InferenceModelIdentity identity = target.CopyIdentity();
                string browseName = FormattableString.Invariant($"AnsweringModel_{++m_answeringModelSequence}");
                ModelState node = CreateDetachedModel(target.Model, browseName, identity);
                AddressSpace.AddNode(node, new AddNodeOptions { ParentId = models.NodeId, EmitModelChange = false });

                model = new RetainedInferenceModel(deploymentNodeId, target.DeploymentId, node, identity);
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

        /// <summary>
        /// Keeps the producer admitted until it delivers the adoption outcome, including late aborts.
        /// </summary>
        private sealed class RetainedModelAdoption : IDisposable
        {
            public RetainedModelAdoption(
                GenerationGate gate, ILogger logger, RetainedInferenceModel model, Func<Action?> acquire)
            {
                if (!gate.TryEnter(out GenerationGate.Lease? lease) || lease is null)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                m_lease = lease;
                m_logger = logger;
                Invocation = new RetainedInferenceModelInvocation(model, acquire);
            }

            public RetainedInferenceModelInvocation Invocation { get; }

            public void Commit(ISystemContext context, HeldInlineReceipt? receipt = null)
            {
                if (context is CallResultContext call)
                {
                    m_receipt = receipt;
                    call.Completion = CompleteResponse;
                    m_deferred = true;
                    return;
                }
                Invocation.Complete(accepted: true);
                receipt?.Commit();
            }

            public void Dispose()
            {
                if (!m_deferred)
                {
                    try
                    {
                        CompleteResponse(accepted: false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        m_logger.RetainedModelAbortFailed(ex);
                    }
                }
            }

            private void CompleteResponse(bool accepted)
            {
                try
                {
                    Invocation.Complete(accepted);
                    if (accepted)
                    {
                        m_receipt?.Commit();
                    }
                }
                finally
                {
                    m_lease.Dispose();
                }
            }

            private readonly GenerationGate.Lease m_lease;
            private readonly ILogger m_logger;
            private HeldInlineReceipt? m_receipt;
            private bool m_deferred;
        }

        private readonly Dictionary<(NodeId, InferenceAnsweringTarget), RetainedInferenceModel> m_answeringModels = [];
        private readonly Dictionary<NodeId, RetainedInferenceModel> m_retainedModels = [];
        private long m_answeringModelSequence;
    }

    /// <summary>
    /// Reports retained-model consumer notification failures.
    /// </summary>
    internal static partial class AINodeManagerLog
    {
        /// <summary>
        /// A failed abort notification must not replace the original Invoke outcome.
        /// </summary>
        [LoggerMessage(EventId = AIServerEventIds.AINodeManager, Level = LogLevel.Warning,
            Message = "The retained model consumer failed to process an aborted adoption.")]
        public static partial void RetainedModelAbortFailed(this ILogger logger, Exception exception);
    }
}
