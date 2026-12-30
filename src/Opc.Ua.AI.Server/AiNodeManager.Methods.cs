// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.AI.Inference;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        /// <summary>
        /// Attaches handlers to the methods a deployment offers.
        /// </summary>
        /// <remarks>
        /// Only the asynchronous handlers are attached. Inference is a network call
        /// on any deployment worth having, and blocking a Server thread on one would
        /// make throughput a function of model latency.
        /// </remarks>
        private void WireDeploymentMethods(DeploymentState deployment, AIInferenceBinding binding)
        {
            if (binding.Options.MaxInlinePayloadSize != 0)
            {
                InvokeMethodState invoke = Child<InvokeMethodState>(deployment, BrowseNames.Invoke);
                invoke.OnCall =
                    (context, method, objectId, payload, payloadUri, contentType, parameters, timeout) =>
                        InvokeAsync(
                            context.SystemContext,
                            method,
                            objectId,
                            payload,
                            payloadUri,
                            contentType,
                            parameters,
                            timeout,
                            context.CancellationToken);

                Child<InvokeAsyncMethodState>(deployment, BrowseNames.InvokeAsync).OnCall =
                    (context, method, objectId, payload, payloadUri, contentType, parameters) =>
                        StartJobAsync(
                            context.SystemContext,
                            method,
                            objectId,
                            payload,
                            payloadUri,
                            contentType,
                            parameters,
                            context.CancellationToken);
            }

            Child<GetCapabilitiesMethodState>(deployment, BrowseNames.GetCapabilities)
                .OnCall =
                (context, method, objectId) => GetCapabilitiesAsync(objectId, context.CancellationToken);

            Child<BeginTransferMethodState>(deployment, BrowseNames.BeginTransfer).OnCall =
                (context, method, objectId, contentType, requestSize) =>
                    BeginTransferAsync(
                        context.SystemContext, method, objectId, contentType, requestSize, null, context.CancellationToken);
        }

        /// <summary>
        /// Runs one inference and reports which model answered.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The oversize check happens before the backend is touched. A payload the
        /// Server has already said it will not take inline should be refused by the
        /// Server, not discovered by a remote endpoint - and the refusal names the
        /// transfer that will carry it, so a caller that reads the answer can act on
        /// it without a second round trip to work out what to do.
        /// </para>
        /// <para>
        /// When the primary fails and policy allows it, the fallback answers and
        /// <c>ModelUsed</c> names the fallback's model. That substitution is the
        /// entire reason the output exists: a caller that cannot see which model
        /// produced a result cannot tell a degraded answer from a good one, and a
        /// fallback that answers silently looks exactly like a healthy primary.
        /// </para>
        /// </remarks>
        private async ValueTask<InvokeMethodStateResult> InvokeAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ByteString payload,
            string payloadUri,
            string contentType,
            ArrayOf<KeyValuePair> parameters,
            double timeout,
            CancellationToken ct)
        {
            DeploymentState? deployment = FindDeployment(objectId);
            if (deployment is null)
            {
                return new InvokeMethodStateResult
                {
                    ServiceResult = StatusCodes.BadNodeIdUnknown
                };
            }

            // Clause 8.4. Exactly one of Payload and PayloadUri says where the input
            // is; a call supplying both would not say which was read, and one
            // supplying neither carries no input at all.
            if (payload.IsNull == string.IsNullOrEmpty(payloadUri))
            {
                return new InvokeMethodStateResult
                {
                    ServiceResult = StatusCodes.BadInvalidArgument
                };
            }

            if (!string.IsNullOrEmpty(payloadUri))
            {
                return new InvokeMethodStateResult
                {
                    ServiceResult = StatusCodes.BadNotSupported
                };
            }

            AIInferenceBinding binding = BindingFor(deployment);
            if (binding.Provider is IInlineInferenceBackend provider)
            {
                return await InvokeWithAnsweringTargetAsync(
                    context, method, deployment, binding, provider, payload, contentType, parameters, timeout, ct)
                    .ConfigureAwait(false);
            }

            if (!TryNormalizeParameters(parameters, out Dictionary<string, string>? normalized))
            {
                return new InvokeMethodStateResult
                {
                    ServiceResult = StatusCodes.BadInvalidArgument
                };
            }

            ReadOnlyMemory<byte> body = payload.Memory;

            if (body.Length > binding.Options.MaxInlinePayloadSize)
            {
                BeginTransferMethodStateResult transfer =
                    await BeginTransferAsync(
                        context,
                        method,
                        objectId,
                        contentType,
                        (ulong)body.Length,
                        normalized,
                        ct).ConfigureAwait(false);

                if (!transfer.Accepted)
                {
                    // The refusal travels. Reporting Good with a null Transfer would
                    // tell the caller "too large for inline, use transfer null",
                    // which is indistinguishable from a real transfer it cannot
                    // find - and once MaxConcurrentTransfers is reached that is the
                    // ordinary outcome rather than an edge case.
                    return new InvokeMethodStateResult
                    {
                        ServiceResult = ServiceResult.IsGood(transfer.ServiceResult)
                            ? new ServiceResult(StatusCodes.BadResourceUnavailable)
                            : transfer.ServiceResult,
                        ResponsePayload = ByteString.Empty,
                        ResponseContentType = string.Empty,
                        ModelUsed = NodeId.Null,
                        Usage = new UsageDataType(),
                        SafetyAssessment = [],
                        TransferRequired = true,
                        Transfer = NodeId.Null
                    };
                }

                return new InvokeMethodStateResult
                {
                    ServiceResult = ServiceResult.Good,
                    ResponsePayload = ByteString.Empty,
                    ResponseContentType = string.Empty,
                    ModelUsed = NodeId.Null,
                    Usage = new UsageDataType(),
                    FinishReason = FinishReasonEnum.Length,
                    SafetyAssessment = [],
                    TransferRequired = true,
                    Transfer = transfer.Transfer
                };
            }

            ServiceResult access = await AuthorizeDeploymentAsync(context, deployment, method.NodeId, ct)
                .ConfigureAwait(false);
            if (!ServiceResult.IsGood(access))
            {
                return new InvokeMethodStateResult { ServiceResult = access };
            }

            InferenceOutcome outcome;
            try
            {
                outcome = await RunWithFallbackAsync(
                    context,
                    method.NodeId,
                    deployment,
                    body,
                    contentType,
                    normalized,
                    TimeoutOrDefault(timeout),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                return new InvokeMethodStateResult
                {
                    ServiceResult = StatusCodes.BadInvalidArgument
                };
            }

            if (!outcome.Result.Ok)
            {
                return new InvokeMethodStateResult
                {
                    ServiceResult = outcome.Result.RetryAfter > TimeSpan.Zero
                        ? StatusCodes.BadTooManyOperations
                        : StatusCodes.BadRequestNotAllowed,
                    RetryAfter = outcome.Result.RetryAfter.TotalMilliseconds,
                    ModelUsed = NodeId.Null,
                    Usage = new UsageDataType(),
                    SafetyAssessment = [],
                    ResponsePayload = ByteString.Empty,
                    ResponseContentType = string.Empty,
                    Transfer = NodeId.Null
                };
            }

            ct.ThrowIfCancellationRequested();
            RetainedInferenceModel? answeringModel = RetainConfiguredAnswer(outcome);
            if (answeringModel is null)
            {
                return new InvokeMethodStateResult
                {
                    ServiceResult = ServiceResult.Create(
                        StatusCodes.BadUnexpectedError, "The provider did not identify a registered answering model.")
                };
            }

            return ProjectInlineResult(new InvokeMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                ResponsePayload = new ByteString(outcome.Result.Payload.ToArray()),
                ResponseContentType = outcome.Result.ContentType,
                ResultTimestamp = DateTime.UtcNow,
                Usage = ToUsage(outcome.Result),
                FinishReason = ToFinishReason(outcome.Result.Finish),
                SafetyAssessment = [],
                RetryAfter = 0,
                TransferRequired = false,
                Transfer = NodeId.Null
            }, answeringModel);
        }

        /// <summary>
        /// What a deployment can do, answered from the backend rather than from
        /// configuration.
        /// </summary>
        /// <remarks>
        /// Configuration says what an operator believes; the backend says what is
        /// actually there. Where they disagree the second one is the one a caller
        /// needs, so the probe is what decides <c>Reachable</c> here.
        /// </remarks>
        private async ValueTask<GetCapabilitiesMethodStateResult> GetCapabilitiesAsync(
            NodeId objectId,
            CancellationToken ct)
        {
            DeploymentState? deployment = FindDeployment(objectId);
            if (deployment is null)
            {
                return new GetCapabilitiesMethodStateResult
                {
                    ServiceResult = StatusCodes.BadNodeIdUnknown,
                    Capabilities = []
                };
            }

            AIInferenceBinding binding = BindingFor(deployment);
            BackendProbe probe = await binding.Provider.ProbeAsync(ct).ConfigureAwait(false);

            IReadOnlyList<BackendModel> models = probe.Reachable
                ? await binding.Provider.ListModelsAsync(binding.Model.Name, 0, ct).ConfigureAwait(false)
                : Array.Empty<BackendModel>();

            var capabilities = new List<CapabilityDataType>
            {
                new() { Name = "reachable", Supported = probe.Reachable },
                new() { Name = "inline-payload", Supported = deployment.Invoke?.OnCall is not null },
                new() { Name = "chunked-transfer", Supported = deployment.BeginTransfer?.OnCall is not null },
                new()
                {
                    Name = "async-inference",
                    Supported = deployment.InvokeAsync?.OnCall is not null
                }
            };

            var seen = new HashSet<string>(StringComparer.Ordinal)
            {
                "reachable", "inline-payload", "chunked-transfer", "async-inference"
            };
            foreach (BackendModel model in models)
            {
                if (model.Publisher != binding.Model.Publisher ||
                    model.Name != binding.Model.Name ||
                    model.Version != binding.Model.Version)
                {
                    continue;
                }
                foreach (string capability in model.Capabilities)
                {
                    if (!string.IsNullOrWhiteSpace(capability) && seen.Add(capability))
                    {
                        capabilities.Add(new CapabilityDataType
                        {
                            Name = capability,
                            Supported = true
                        });
                    }
                }
            }

            UpdateReachability(deployment, probe.Reachable);

            return new GetCapabilitiesMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Capabilities = new ArrayOf<CapabilityDataType>(capabilities.ToArray())
            };
        }

        /// <inheritdoc/>
        protected override async ValueTask<ServiceResult> CallAsync(
            ISystemContext context,
            CallMethodRequest methodToCall,
            MethodState method,
            CallMethodResult result,
            CancellationToken cancellationToken = default)
        {
            ServiceResult operation = await base.CallAsync(context, methodToCall, method, result, cancellationToken)
                .ConfigureAwait(false);
            // Both methods use the same input position. Replacing MethodState.OnCall
            // would unbind the generated typed handler, including for direct callers.
            const int parametersIndex = 3;
            if (operation.StatusCode == StatusCodes.BadInvalidArgument &&
                method is InvokeMethodState or InvokeAsyncMethodState &&
                result.InputArgumentResults.Count > parametersIndex &&
                StatusCode.IsGood(result.InputArgumentResults[parametersIndex]) &&
                methodToCall.InputArguments[parametersIndex].TryGetStructure(
                    context.AsMessageContext(), out ArrayOf<KeyValuePair> parameters) &&
                !HasUniqueInlineParameterNames(parameters))
            {
                result.InputArgumentResults = result.InputArgumentResults.ReplaceItem(
                    StatusCodes.BadInvalidArgument, parametersIndex);
            }
            return operation;
        }

        private static double TimeoutOrDefault(double timeoutMilliseconds)
        {
            return timeoutMilliseconds > 0 ? timeoutMilliseconds : 30000;
        }

        private static bool TryNormalizeParameters(
            ArrayOf<KeyValuePair> parameters,
            out Dictionary<string, string> normalized)
        {
            normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int ii = 0; ii < parameters.Count; ii++)
            {
                KeyValuePair parameter = parameters[ii];
                if (parameter == null || parameter.Key.NamespaceIndex != 0 ||
                    string.IsNullOrWhiteSpace(parameter.Key.Name) ||
                    !TryFormatParameterValue(parameter.Value, out string value) ||
                    !normalized.TryAdd(parameter.Key.Name, value))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryFormatParameterValue(Variant value, out string formatted)
        {
            formatted = string.Empty;

            // Each accessor matches exactly one built-in type, so every encoding a
            // client may legitimately choose has to be probed individually.
            if (value.TryGetValue(out string text))
            {
                if (text is null)
                {
                    return false;
                }

                formatted = text;
                return true;
            }

            if (value.TryGetValue(out double number))
            {
                if (!double.IsFinite(number))
                {
                    return false;
                }

                formatted = number.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out float single))
            {
                if (!float.IsFinite(single))
                {
                    return false;
                }

                formatted = single.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out int integer))
            {
                formatted = integer.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out uint unsigned))
            {
                formatted = unsigned.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out long signed64))
            {
                formatted = signed64.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out ulong unsigned64))
            {
                formatted = unsigned64.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out short signed16))
            {
                formatted = signed16.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out ushort unsigned16))
            {
                formatted = unsigned16.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out sbyte signed8))
            {
                formatted = signed8.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out byte unsigned8))
            {
                formatted = unsigned8.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value.TryGetValue(out bool flag))
            {
                formatted = flag ? "true" : "false";
                return true;
            }

            return false;
        }

        private static UsageDataType ToUsage(InferenceResult result)
        {
            return new UsageDataType
            {
                UnitKind = result.UsageUnit,
                InputUnits = result.InputUnits,
                OutputUnits = result.OutputUnits,
                TotalUnits = result.TotalUnits
            };
        }

        /// <summary>
        /// Maps the backend's finish reason onto the model's.
        /// </summary>
        /// <remarks>
        /// The two enumerations carry the same members, which is not a coincidence:
        /// the backend abstraction was written against the specification. Mapping
        /// explicitly rather than casting keeps it that way, because a cast would
        /// silently produce nonsense the day either side gained a member.
        /// </remarks>
        private static FinishReasonEnum ToFinishReason(InferenceFinish finish)
        {
            return finish switch
            {
                InferenceFinish.Length => FinishReasonEnum.Length,
                InferenceFinish.ToolCall => FinishReasonEnum.ToolCall,
                InferenceFinish.Filtered => FinishReasonEnum.Filtered,
                InferenceFinish.Cancelled => FinishReasonEnum.Cancelled,
                InferenceFinish.Error => FinishReasonEnum.Error,
                _ => FinishReasonEnum.Stop
            };
        }
    }
}
