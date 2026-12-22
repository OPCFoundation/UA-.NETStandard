// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.AI.Inference
{
    /// <summary>
    /// A trusted in-process primary that can distinguish unavailability from execution failure.
    /// </summary>
    public interface IInlineFallbackPrimary : IInlineInferenceBackend
    {
        /// <summary>
        /// Attempts the primary request without egress and under the admitted retention policy.
        /// </summary>
        /// <remarks>
        /// Report Unavailable only if no model executed and the primary could not serve the request.
        /// Filtering, throttling, cancellation, timeout, and general failure are not Unavailable.
        /// </remarks>
        ValueTask<InlineFallbackPrimaryOutcome> TryInvokeInlinePrimaryAsync(
            InlineInferenceRequest request, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A primary completion or explicit unavailability before model execution.
    /// </summary>
    public sealed class InlineFallbackPrimaryOutcome
    {
        private InlineFallbackPrimaryOutcome(InlineInferenceExecution? execution)
        {
            Execution = execution;
        }

        /// <summary>
        /// Gets the primary execution outcome, absent only on explicit unavailability.
        /// </summary>
        public InlineInferenceExecution? Execution { get; }

        /// <summary>
        /// Gets the explicit pre-execution unavailability outcome.
        /// </summary>
        public static InlineFallbackPrimaryOutcome Unavailable { get; } = new(null);

        /// <summary>
        /// Records the actual primary outcome without permitting alternate dispatch.
        /// </summary>
        public static InlineFallbackPrimaryOutcome Completed(InlineInferenceExecution execution)
        {
            ArgumentNullException.ThrowIfNull(execution);
            return new InlineFallbackPrimaryOutcome(execution);
        }
    }

    /// <summary>
    /// A trusted in-process alternate that honors the original inline contract without egress.
    /// </summary>
    public interface IInlineFallbackTarget : IInlineInferenceBackend
    {
        /// <summary>
        /// Affirms compatibility without execution, retention, state changes or input mutation.
        /// </summary>
        ServiceResult ValidateInlineFallbackRequest(InlineFallbackRequest request);

        /// <summary>
        /// Executes once within the remaining budget and reports the actual immutable answering target.
        /// </summary>
        ValueTask<InlineInferenceExecution> InvokeInlineFallbackAsync(
            InlineFallbackRequest request, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Preserves the accepted original input while naming the one selected local dispatch.
    /// </summary>
    /// <param name="Original">The accepted request; its model fields are context, never result identity.</param>
    /// <param name="Dispatch">
    /// The selected dispatch with the same body, media, ordered parameters and response limit,
    /// and the remaining timeout. Its configured model fields are not result identity either.
    /// </param>
    public sealed record InlineFallbackRequest(InlineInferenceRequest Original, InlineInferenceRequest Dispatch);
}
