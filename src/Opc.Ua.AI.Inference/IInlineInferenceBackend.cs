// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.AI.Inference
{
    /// <summary>
    /// Opts a local inference provider into exact answering-model attribution.
    /// </summary>
    public interface IInlineInferenceBackend : IInferenceBackend
    {
        /// <summary>
        /// Validates provider-specific requirements without starting execution or changing provider state.
        /// </summary>
        ServiceResult ValidateInlineRequest(InlineInferenceRequest request);

        /// <summary>
        /// Reports the accepted outcome and the target captured at actual dispatch, not at completion.
        /// Supply the actual finalization timestamp. Return no target only if no model executed.
        /// Do not mutate the result after returning it. Held results and transfers are not supported here.
        /// </summary>
        ValueTask<InlineInferenceExecution> InvokeInlineAsync(
            InlineInferenceRequest request, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The inline finalization facts and captured target. The stack owns ModelUsed and ModelUsedIdentity.
    /// </summary>
    public sealed record InlineInferenceExecution(InvokeMethodStateResult Result, InferenceAnsweringTarget? Target);

    /// <summary>
    /// An admitted local request. Configured model information is a dispatch hint, not proof of execution.
    /// </summary>
    /// <param name="DeploymentId">The deployment receiving the call.</param>
    /// <param name="ConfiguredModelId">The model NodeId from initial composition, not execution evidence.</param>
    /// <param name="ModelName">The model name configured for dispatch.</param>
    /// <param name="SessionId">The caller's session, or null for a local call.</param>
    /// <param name="Payload">The supplied inline body, which may be empty.</param>
    /// <param name="ContentType">The media type supplied by the caller.</param>
    /// <param name="Parameters">The ordered, typed parameters.</param>
    /// <param name="Timeout">The requested timeout in milliseconds; zero requests the default.</param>
    /// <param name="MaxInlineResponseBytes">The deployment's inline response-body limit.</param>
    public sealed record InlineInferenceRequest(
        NodeId DeploymentId,
        NodeId ConfiguredModelId,
        string ModelName,
        NodeId SessionId,
        ByteString Payload,
        string? ContentType,
        ArrayOf<KeyValuePair> Parameters,
        double Timeout,
        uint MaxInlineResponseBytes);
}
