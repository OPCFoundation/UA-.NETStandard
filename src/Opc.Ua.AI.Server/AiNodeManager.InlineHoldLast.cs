// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.AI.Inference;
using Opc.Ua.Server;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        private TimeProvider InlineHoldLastClock =>
            (Server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System;

        private IHoldLastInlineInferenceBackend? InlineHoldLastProvider(AIInferenceBinding binding)
        {
            return ReferenceEquals(binding, m_definition.Primary) &&
                m_definition.Fallback is null &&
                binding.Options.Site == InferenceSite.OnServer &&
                !binding.Options.EgressPermitted &&
                binding.Options.MaxInlinePayloadSize != 0
                    ? binding.Provider as IHoldLastInlineInferenceBackend
                    : null;
        }

        private static void WireHoldLastParameterResults(MethodState invoke)
        {
            const int parametersIndex = 3;
            MethodCallHandler invokeTyped = invoke.OnCall!;
            invoke.OnCall = async (context, call) =>
            {
                ServiceResult result = await invokeTyped(context, call).ConfigureAwait(false);
                if (result.StatusCode == StatusCodes.BadInvalidArgument &&
                    call.InputArguments[parametersIndex].TryGetStructure(
                        context.SystemContext.AsMessageContext(), out ArrayOf<KeyValuePair> parameters) &&
                    !HasUniqueInlineParameterNames(parameters))
                {
                    call.SetInputArgumentResult(parametersIndex, StatusCodes.BadInvalidArgument);
                }
                return result;
            };
        }

        private async ValueTask<InvokeMethodStateResult> InvokeHoldLastAsync(
            ISystemContext context,
            MethodState method,
            DeploymentState deployment,
            AIInferenceBinding binding,
            IHoldLastInlineInferenceBackend provider,
            InlineInferenceRequest request,
            long started,
            CancellationToken ct)
        {
            TimeProvider clock = InlineHoldLastClock;
            double timeout = request.Timeout == 0 ? k_inlineHoldLastWindowMs : request.Timeout;
            OperationContext? operation = (context as ServerSystemContext)?.OperationContext;
            InferenceOwner? owner = HasCurrentInlineIdentity(operation)
                ? CaptureOwner(context, sessionBound: true)
                : null;
            ByteString key = owner?.ContinuityKey is not null
                ? ComputeInlineHoldLastKey(request, context.AsMessageContext())
                : default;

            CheckInlineOperation(operation, ct);
            if (clock.GetElapsedTime(started).TotalMilliseconds >= timeout)
            {
                return FailInlineHoldLast(deployment, clock);
            }

            ServiceResult dispatch = CheckPayloadDispatch(deployment, binding);
            if (ServiceResult.IsBad(dispatch))
            {
                return new InvokeMethodStateResult { ServiceResult = dispatch };
            }
            InlineHoldLastOutcome outcome = await provider.InvokeWithHoldLastAsync(request, ct).ConfigureAwait(false);
            CheckInlineOperation(operation, ct);
            if (clock.GetElapsedTime(started).TotalMilliseconds >= timeout)
            {
                return FailInlineHoldLast(deployment, clock);
            }

            if (outcome?.Execution is not { } execution)
            {
                if (outcome?.Receipt is not HeldInlineReceipt receipt ||
                    !receipt.IsCommitted ||
                    receipt.Issuer != m_inlineHoldLastIssuer ||
                    !ReferenceEquals(receipt.Provider, provider) ||
                    receipt.DeploymentId != deployment.NodeId ||
                    key.IsNull || key != receipt.Key ||
                    !IsOwner(context, receipt.Owner) ||
                    clock.GetElapsedTime(receipt.Issued).TotalMilliseconds >= k_inlineHoldLastWindowMs)
                {
                    return FailInlineHoldLast(deployment, clock);
                }

                ServiceResult authorization = await AuthorizeDeploymentAsync(context, deployment, method.NodeId, ct)
                    .ConfigureAwait(false);
                CheckInlineOperation(operation, ct);
                if (!ServiceResult.IsGood(authorization) ||
                    deployment.FallbackPolicy?.Value != FallbackPolicyEnum.HoldLast)
                {
                    return FailInlineHoldLast(deployment, clock);
                }

                bool modelResolves = receipt.ModelNode.TryGetTarget(out ModelState? originalNode) &&
                    ReferenceEquals(FindPredefinedNode<ModelState>(receipt.Model.ModelNodeId), originalNode);
                InvokeMethodStateResult held = ProjectInlineResult(
                    CopyInlineAnswer(receipt.Answer), receipt.Model, held: true, modelResolves);
                using RetainedInferenceModelInvocation? heldRetainedInvocation = modelResolves
                    ? await OfferRetainedInferenceModelAsync(context, method, deployment, receipt.Model, ct)
                        .ConfigureAwait(false)
                    : null;
                bool matchesTarget = ReferenceEquals(
                    provider.GetCurrentHoldLastTarget(deployment.NodeId), receipt.Target);
                CheckInlineOperation(operation, ct);
                if (!matchesTarget ||
                    clock.GetElapsedTime(started).TotalMilliseconds >= timeout ||
                    clock.GetElapsedTime(receipt.Issued).TotalMilliseconds >= k_inlineHoldLastWindowMs ||
                    !HasCurrentInlineIdentity(operation) ||
                    !IsOwner(context, receipt.Owner))
                {
                    return FailInlineHoldLast(deployment, clock);
                }

                RecordAttempt(deployment, succeeded: false);
                heldRetainedInvocation?.Commit();
                return held;
            }

            InvokeMethodStateResult result = execution.Result;
            if (result is null ||
                !IsCompleteInlineResult(result, execution.Target, binding.DeploymentId, request.MaxInlineResponseBytes))
            {
                return InvalidAnsweringEvidence();
            }
            if (result.FinishReason is FinishReasonEnum.Error or FinishReasonEnum.Cancelled)
            {
                return FailInlineHoldLast(deployment, clock, result.FinishReason, result.RetryAfter);
            }

            ServiceResult freshAuthorization = await AuthorizeDeploymentAsync(context, deployment, method.NodeId, ct)
                .ConfigureAwait(false);
            CheckInlineOperation(operation, ct);
            if (!ServiceResult.IsGood(freshAuthorization))
            {
                return new InvokeMethodStateResult { ServiceResult = freshAuthorization };
            }

            RetainedInferenceModel? model;
            lock (m_sync)
            {
                CheckInlineOperation(operation, ct);
                model = execution.Target is { } target ? RetainAnsweringModel(deployment.NodeId, target) : null;
            }
            using RetainedInferenceModelInvocation? freshRetainedInvocation = model is null
                ? null
                : await OfferRetainedInferenceModelAsync(context, method, deployment, model, ct)
                    .ConfigureAwait(false);
            NodeId freshModelId = model?.ModelNodeId ?? NodeId.Null;
            HeldInlineReceipt? issued = null;
            if (owner?.ContinuityKey is not null && !key.IsNull && model is not null &&
                result.ServiceResult.StatusCode == StatusCodes.Good && result.FinishReason == FinishReasonEnum.Stop &&
                execution.Target is { } actual && IsImmutableInlineTarget(actual) &&
                FindPredefinedNode<ModelState>(freshModelId) is { } modelNode &&
                HasCompleteInlineSafety(result.SafetyAssessment) &&
                HasCurrentInlineIdentity(operation) &&
                IsOwner(context, owner))
            {
                InvokeMethodStateResult frozen = CopyInlineAnswer(result);
                CheckInlineOperation(operation, ct);
                if (clock.GetElapsedTime(started).TotalMilliseconds >= timeout)
                {
                    return FailInlineHoldLast(deployment, clock);
                }
                issued = new HeldInlineReceipt(
                    m_inlineHoldLastIssuer, provider, deployment.NodeId, owner, key, actual, model,
                    new WeakReference<ModelState>(modelNode), frozen, clock.GetTimestamp());
                provider.StoreHoldLastReceipt(issued);
                result = CopyInlineAnswer(frozen);
            }

            InvokeMethodStateResult fresh = ProjectInlineResult(result, model);
            CheckInlineOperation(operation, ct);
            if (clock.GetElapsedTime(started).TotalMilliseconds >= timeout)
            {
                return FailInlineHoldLast(deployment, clock);
            }
            RecordAttempt(deployment, succeeded: true);
            if (issued is not null && HasCurrentInlineIdentity(operation) && IsOwner(context, issued.Owner))
            {
                issued.Commit();
            }
            freshRetainedInvocation?.Commit();
            return fresh;
        }

        private static bool HasCurrentInlineIdentity(OperationContext? operation)
        {
            return operation is
                {
                    Session: { } session,
                    ChannelContext.EndpointDescription.SecurityMode: MessageSecurityMode.SignAndEncrypt
                } &&
                ReferenceEquals(operation.UserIdentity, session.EffectiveIdentity);
        }

        private static void CheckInlineOperation(OperationContext? operation, CancellationToken ct)
        {
            if (operation is not null)
            {
                if (StatusCode.IsBad(operation.OperationStatus))
                {
                    throw new ServiceResultException(operation.OperationStatus);
                }
                if (DateTime.UtcNow >= operation.OperationDeadline)
                {
                    throw new ServiceResultException(StatusCodes.BadTimeout);
                }
            }
            ct.ThrowIfCancellationRequested();
        }

        private InvokeMethodStateResult FailInlineHoldLast(
            DeploymentState deployment,
            TimeProvider clock,
            FinishReasonEnum reason = FinishReasonEnum.Error,
            double retryAfter = 0)
        {
            RecordAttempt(deployment, succeeded: false);
            return ProjectInlineResult(new InvokeMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                ResponsePayload = ByteString.Empty,
                ResponseContentType = string.Empty,
                ResultTimestamp = clock.GetUtcNow().UtcDateTime,
                Usage = new UsageDataType(),
                FinishReason = reason,
                SafetyAssessment = [],
                RetryAfter = retryAfter,
                Transfer = NodeId.Null
            }, null);
        }

        private static bool IsImmutableInlineTarget(InferenceAnsweringTarget target)
        {
            return target.Model.Digest.Length == 32 &&
                string.Equals(target.Model.DigestAlgorithm, "SHA-256", StringComparison.OrdinalIgnoreCase) &&
                target.DigestProvenance is
                    DigestProvenanceEnum.ComputedByServer or DigestProvenanceEnum.VerifiedOnStage;
        }

        private static bool HasCompleteInlineSafety(ArrayOf<SafetyAssessmentDataType> safety)
        {
            foreach (SafetyAssessmentDataType item in safety)
            {
                if (item is null)
                {
                    return false;
                }
            }
            return true;
        }

        private static InvokeMethodStateResult CopyInlineAnswer(InvokeMethodStateResult answer)
        {
            var safety = new SafetyAssessmentDataType[answer.SafetyAssessment.Count];
            for (int i = 0; i < safety.Length; i++)
            {
                SafetyAssessmentDataType item = answer.SafetyAssessment[i];
                safety[i] = new SafetyAssessmentDataType
                {
                    Category = item.Category,
                    Severity = item.Severity,
                    Filtered = item.Filtered,
                    Detail = item.Detail
                };
            }
            return new InvokeMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                ResponsePayload = ByteString.From(answer.ResponsePayload.Memory.Span),
                ResponseContentType = answer.ResponseContentType,
                ResultTimestamp = answer.ResultTimestamp,
                Usage = new UsageDataType
                {
                    UnitKind = answer.Usage.UnitKind,
                    InputUnits = answer.Usage.InputUnits,
                    OutputUnits = answer.Usage.OutputUnits,
                    TotalUnits = answer.Usage.TotalUnits
                },
                FinishReason = FinishReasonEnum.Stop,
                SafetyAssessment = safety,
                RetryAfter = answer.RetryAfter,
                Transfer = NodeId.Null
            };
        }

        /// <summary>
        /// Hashes length-delimited UA binary without storing a second copy of the input body.
        /// </summary>
        private static ByteString ComputeInlineHoldLastKey(
            InlineInferenceRequest request,
            IServiceMessageContext messageContext)
        {
            using SHA256 hash = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            using (var encoder = new BinaryEncoder(stream, messageContext, leaveOpen: true))
            {
                try
                {
                    WriteStrictInlineString(encoder, request.ContentType);
                    encoder.WriteByteString(null, request.Payload);
                    ArrayOf<KeyValuePair> parameters = request.Parameters;
                    encoder.WriteInt32(null, parameters.IsNull ? -1 : parameters.Count);
                    foreach (KeyValuePair parameter in parameters)
                    {
                        Variant value = parameter.Value;
                        TypeInfo type = value.TypeInfo;
                        if (!IsLosslessInlineParameter(value, type))
                        {
                            return default;
                        }

                        encoder.WriteUInt16(null, parameter.Key.NamespaceIndex);
                        WriteStrictInlineString(encoder, parameter.Key.Name);
                        encoder.WriteInt32(null, type.ValueRank);
                        encoder.WriteVariant(null, value);
                    }
                }
                catch (EncoderFallbackException)
                {
                    return default;
                }
                catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadEncodingLimitsExceeded)
                {
                    return default;
                }
            }
            stream.FlushFinalBlock();
            return hash.Hash is { Length: 32 } digest ? ByteString.From(digest) : default;
        }

        private static bool IsLosslessInlineParameter(in Variant value, TypeInfo type)
        {
            return !value.IsNull &&
                type.BuiltInType is >= BuiltInType.Boolean and <= BuiltInType.Double &&
                (type.ValueRank is ValueRanks.Scalar or ValueRanks.OneDimension ||
                    (type.IsMatrix && type.BuiltInType == BuiltInType.Int32 &&
                        value.TryGetValue(out MatrixOf<int> matrix) && matrix.Count > 0 &&
                        matrix.Dimensions.Length == type.ValueRank));
        }

        private static void WriteStrictInlineString(BinaryEncoder encoder, string? value)
        {
            if (value is null)
            {
                encoder.WriteInt32(null, -1);
                return;
            }

            // A UA binary String and ByteString share the same length-prefix encoding.
            byte[] utf8 = s_inlineHoldLastUtf8.GetBytes(value);
            try
            {
                encoder.WriteByteString(null, ByteString.From(utf8));
            }
            finally
            {
                CryptoUtils.ZeroMemory(utf8);
            }
        }

        /// <summary>
        /// Server-owned snapshot carried only by the provider. No request values are retained.
        /// </summary>
        private sealed class HeldInlineReceipt(
            Guid issuer,
            IHoldLastInlineInferenceBackend provider,
            NodeId deploymentId,
            InferenceOwner owner,
            ByteString key,
            InferenceAnsweringTarget target,
            RetainedInferenceModel model,
            WeakReference<ModelState> modelNode,
            InvokeMethodStateResult answer,
            long issued) : InlineHoldLastReceipt
        {
            public Guid Issuer { get; } = issuer;
            public IHoldLastInlineInferenceBackend Provider { get; } = provider;
            public NodeId DeploymentId { get; } = deploymentId;
            public InferenceOwner Owner { get; } = owner;
            public ByteString Key { get; } = key;
            public InferenceAnsweringTarget Target { get; } = target;
            public RetainedInferenceModel Model { get; } = model;
            public WeakReference<ModelState> ModelNode { get; } = modelNode;
            public InvokeMethodStateResult Answer { get; } = answer;
            public long Issued { get; } = issued;
            public bool IsCommitted => Volatile.Read(ref m_committed) != 0;

            public void Commit()
            {
                Volatile.Write(ref m_committed, 1);
            }

            private int m_committed;
        }

        private const int k_inlineHoldLastWindowMs = 30_000;
        private static readonly UTF8Encoding s_inlineHoldLastUtf8 = new(false, true);
        private readonly Guid m_inlineHoldLastIssuer = Guid.NewGuid();
    }
}
