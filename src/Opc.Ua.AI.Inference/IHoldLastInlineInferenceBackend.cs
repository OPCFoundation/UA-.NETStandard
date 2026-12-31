// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.AI.Inference
{
    /// <summary>
    /// Opts a standalone OnServer deployment into provider-owned receipts for synchronous Invoke.
    /// </summary>
    public interface IHoldLastInlineInferenceBackend : IInlineInferenceBackend
    {
        /// <summary>
        /// Runs the admitted invocation, or reports eligible unavailability and offers an earlier receipt.
        /// </summary>
        /// <remarks>
        /// Execute only in-process. Only an unavailable execution site before dispatch is eligible.
        /// Errors, cancellation, and timeouts are not eligible. Do not retain request data.
        /// Honor cancellation and the accepted timeout (zero uses the server's 30-second default).
        /// </remarks>
        ValueTask<InlineHoldLastOutcome> InvokeWithHoldLastAsync(
            InlineInferenceRequest request,
            CancellationToken cancellationToken);

        /// <summary>
        /// Returns the currently bound immutable execution target, or null when it cannot be established.
        /// </summary>
        /// <remarks>
        /// Read the actual deployment binding without I/O, not the offered receipt or catalog metadata.
        /// Use the same target instance reported by fresh executions until the binding changes.
        /// </remarks>
        InferenceAnsweringTarget? GetCurrentHoldLastTarget(NodeId deploymentId);

        /// <summary>
        /// Offers a server-issued receipt for the provider's bounded, in-memory retention policy.
        /// </summary>
        /// <remarks>
        /// Do not block or perform I/O. A provider may discard the receipt; if it stores receipts it must
        /// offer only the latest retained one for an invocation and evict them within 30 seconds. Keep
        /// the receipt opaque, private to the provider, and never serialize, persist or log it.
        /// </remarks>
        void StoreHoldLastReceipt(InlineHoldLastReceipt receipt);
    }

    /// <summary>
    /// An opaque receipt that only the server can issue for a validated fresh inline result.
    /// </summary>
    public abstract class InlineHoldLastReceipt
    {
        /// <summary>
        /// Restricts receipt construction to the server.
        /// </summary>
        internal InlineHoldLastReceipt()
        {
        }
    }

    /// <summary>
    /// Either a normal execution outcome or eligible unavailability with an optional receipt.
    /// </summary>
    public sealed class InlineHoldLastOutcome
    {
        private InlineHoldLastOutcome(InlineInferenceExecution? execution, InlineHoldLastReceipt? receipt)
        {
            Execution = execution;
            Receipt = receipt;
        }

        /// <summary>
        /// Gets the fresh execution, if this was not an eligible unavailability outcome.
        /// </summary>
        internal InlineInferenceExecution? Execution { get; }

        /// <summary>
        /// Gets the provider's candidate receipt, if one is available.
        /// </summary>
        internal InlineHoldLastReceipt? Receipt { get; }

        /// <summary>
        /// Reports a normal execution outcome, including a non-eligible failure.
        /// </summary>
        public static InlineHoldLastOutcome Executed(InlineInferenceExecution execution)
        {
            return new InlineHoldLastOutcome(execution.ThrowIfNull(nameof(execution)), null);
        }

        /// <summary>
        /// Reports that the execution site was unavailable before dispatch.
        /// </summary>
        public static InlineHoldLastOutcome Unavailable(InlineHoldLastReceipt? receipt = null)
        {
            return new InlineHoldLastOutcome(null, receipt);
        }
    }
}
