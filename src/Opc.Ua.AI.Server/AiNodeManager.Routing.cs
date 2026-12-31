// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.AI;
using Opc.Ua.AI.Inference;
using BrowseNames = Opc.Ua.AI.BrowseNames;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        /// <summary>
        /// One inference, and the model that actually produced it.
        /// </summary>
        /// <remarks>
        /// The two travel together deliberately. Every path that produces a result
        /// has to produce the model NodeId alongside it, so there is no way to
        /// return an answer while forgetting to say where it came from.
        /// </remarks>
        private readonly record struct InferenceOutcome(
            InferenceResult Result,
            NodeId ModelUsed);

        /// <summary>
        /// Calls the deployment's backend, and the fallback's if policy allows it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Substitution happens only when <c>FallbackPolicy</c> says
        /// <c>FallBackTo</c>. <c>Fail</c> is the default and it means what it says:
        /// a caller that asked this deployment for an answer gets this deployment's
        /// answer or none, because for some callers a different model's answer is
        /// worse than no answer at all.
        /// </para>
        /// <para>
        /// A safety refusal is not a failure and is never retried elsewhere. The
        /// content filter declined, which is a result; sending the same payload to a
        /// second model until one accepts it would turn a policy into an obstacle.
        /// </para>
        /// </remarks>
        private async ValueTask<InferenceOutcome> RunWithFallbackAsync(
            ISystemContext context,
            NodeId invocationMethodId,
            DeploymentState deployment,
            ReadOnlyMemory<byte> payload,
            string contentType,
            IReadOnlyDictionary<string, string> parameters,
            double timeoutMilliseconds,
            CancellationToken ct)
        {
            AIInferenceBinding binding = BindingFor(deployment);
            NodeId modelId = ReferenceEquals(deployment, m_primary)
                ? m_primaryModel!.NodeId
                : m_fallbackModel!.NodeId;

            var request = new InferenceRequest
            {
                Model = binding.Model.Name,
                Payload = payload,
                ContentType = contentType,
                Parameters = parameters,
                Timeout = TimeSpan.FromMilliseconds(timeoutMilliseconds)
            };

            if (ServiceResult.IsBad(CheckPayloadDispatch(deployment, binding)))
            {
                return RefusedCloudDispatch();
            }
            InferenceResult result = await binding.Provider
                .InvokeAsync(request, ct)
                .ConfigureAwait(false);

            RecordAttempt(deployment, result.Ok);

            if (result.Ok || !ShouldFallBack(deployment, result))
            {
                return new InferenceOutcome(result, modelId);
            }

            DeploymentState? substitute = m_fallback;
            if (substitute is null ||
                m_definition.Fallback is not { } fallback ||
                ReferenceEquals(substitute, deployment))
            {
                return new InferenceOutcome(result, modelId);
            }

            // Falling back is a new dispatch, not a continuation of the first provider's grant.
            if (!ReferenceEquals(context, SystemContext))
            {
                MethodState? alternate = deployment.InvokeAsync?.NodeId == invocationMethodId
                    ? substitute.InvokeAsync
                    : deployment.BeginTransfer?.NodeId == invocationMethodId
                        ? substitute.BeginTransfer
                        : substitute.Invoke;
                if (alternate is null ||
                    !ServiceResult.IsGood(await AuthorizeDeploymentAsync(context, deployment, invocationMethodId, ct)
                        .ConfigureAwait(false)) ||
                    !ServiceResult.IsGood(await AuthorizeDeploymentAsync(context, substitute, alternate.NodeId, ct)
                        .ConfigureAwait(false)))
                {
                    return new InferenceOutcome(result, modelId);
                }
            }

            m_logger.LogWarning(
                "Primary deployment failed ({Reason}); falling back.",
                result.Message ?? "no detail");

            NodeId substituteModelId = m_fallbackModel!.NodeId;
            if (ServiceResult.IsBad(CheckPayloadDispatch(substitute, fallback)))
            {
                return RefusedCloudDispatch();
            }
            InferenceResult fallbackResult = await fallback.Provider
                .InvokeAsync(
                    request with { Model = fallback.Model.Name },
                    ct)
                .ConfigureAwait(false);

            RecordAttempt(substitute, fallbackResult.Ok);

            // The substituted model, not the one that was asked for. Reporting the
            // requested model here would be the single most damaging thing this
            // sample could get wrong, because everything downstream would look
            // correct while attributing answers to a model that never ran.
            return new InferenceOutcome(fallbackResult, substituteModelId);
        }

        /// <summary>
        /// Refuses to give input to a Cloud provider unless the admitted binding,
        /// current provider, and live deployment agree and both policies permit egress.
        /// </summary>
        private static ServiceResult CheckPayloadDispatch(DeploymentState deployment, AIInferenceBinding binding)
        {
            InferenceSite admittedSite = binding.Options.Site;
            InferenceSite providerSite = binding.Provider.Site;
            InferenceLocationEnum? location = deployment.InferenceLocation?.Value;
            if (admittedSite != InferenceSite.Cloud &&
                providerSite != InferenceSite.Cloud &&
                location != InferenceLocationEnum.Cloud)
            {
                return ServiceResult.Good;
            }

            return admittedSite == InferenceSite.Cloud &&
                providerSite == InferenceSite.Cloud &&
                location == InferenceLocationEnum.Cloud &&
                binding.Options.EgressPermitted &&
                deployment.EgressPermitted?.Value == true
                    ? ServiceResult.Good
                    : ServiceResult.Create(StatusCodes.BadSecurityChecksFailed, k_cloudDispatchRefused);
        }

        private static InferenceOutcome RefusedCloudDispatch()
        {
            return new(
                new InferenceResult { Finish = InferenceFinish.Error, Message = k_cloudDispatchRefused }, NodeId.Null);
        }

        /// <summary>
        /// Whether a failed call may be retried on the fallback.
        /// </summary>
        private bool ShouldFallBack(DeploymentState deployment, InferenceResult result)
        {
            if (result.Finish == InferenceFinish.Filtered)
            {
                return false;
            }

            var policy =
                deployment.FindChild(
                    SystemContext,
                    new QualifiedName(BrowseNames.FallbackPolicy, NamespaceIndex)) as
                PropertyState<FallbackPolicyEnum>;

            return policy?.Value == FallbackPolicyEnum.FallBackTo;
        }

        /// <summary>
        /// Resolves the frozen binding; an unadmitted deployment cannot use the primary provider.
        /// </summary>
        private AIInferenceBinding BindingFor(DeploymentState deployment)
        {
            if (ReferenceEquals(deployment, m_primary))
            {
                return m_definition.Primary;
            }
            if (ReferenceEquals(deployment, m_fallback) && m_definition.Fallback is { } fallback)
            {
                return fallback;
            }
            throw new ServiceResultException(StatusCodes.BadNotSupported, "The deployment has no inference binding.");
        }

        /// <summary>
        /// Resolves the deployment a method was invoked on.
        /// </summary>
        private DeploymentState? FindDeployment(NodeId objectId)
        {
            if (!PredefinedNodes.TryGetValue(objectId, out NodeState? node) || node is not DeploymentState deployment)
            {
                return null;
            }
            return ReferenceEquals(deployment, m_primary) || ReferenceEquals(deployment, m_fallback)
                ? deployment
                : null;
        }

        /// <summary>
        /// Updates the health a deployment publishes after an attempt.
        /// </summary>
        /// <remarks>
        /// <c>ConsecutiveFailures</c> resets on success rather than decrementing,
        /// because the question it answers is "is it failing now", not "how often
        /// has it ever failed".
        /// </remarks>
        private void RecordAttempt(DeploymentState deployment, bool succeeded)
        {
            var failures = deployment.FindChild(
                SystemContext,
                new QualifiedName(BrowseNames.ConsecutiveFailures, NamespaceIndex)) as
                PropertyState<uint>;

            if (failures is not null)
            {
                failures.Value = succeeded ? 0 : failures.Value + 1;
                failures.ClearChangeMasks(SystemContext, false);
            }

            if (succeeded)
            {
                var lastSuccess = deployment.FindChild(
                    SystemContext,
                    new QualifiedName(BrowseNames.LastSuccessAt, NamespaceIndex)) as
                    PropertyState<DateTimeUtc>;

                if (lastSuccess is not null)
                {
                    lastSuccess.Value = DateTime.UtcNow;
                    lastSuccess.ClearChangeMasks(SystemContext, false);
                }
            }

            UpdateReachability(deployment, succeeded);
        }

        private void UpdateReachability(DeploymentState deployment, bool reachable)
        {
            if (!(deployment.FindChild(
                SystemContext,
                new QualifiedName(BrowseNames.Reachability, NamespaceIndex)) is PropertyState<ReachabilityEnum> state))
            {
                return;
            }

            state.Value = reachable ? ReachabilityEnum.Reachable : ReachabilityEnum.Unreachable;
            state.ClearChangeMasks(SystemContext, false);
        }

        private const string k_cloudDispatchRefused = "Cloud inference egress is not permitted by the current binding.";
    }
}
