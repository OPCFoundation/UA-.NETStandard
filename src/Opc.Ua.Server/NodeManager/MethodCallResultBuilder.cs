// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Builds Call results using the receiving service's diagnostic StringTable.
    /// </summary>
    internal static class MethodCallResultBuilder
    {
        /// <summary>
        /// Populates the Call result without discarding operation diagnostics or input positions.
        /// </summary>
        /// <param name="operation">The callback's operation result, or null for legacy successful completion.</param>
        /// <param name="argumentResults">The ordered per-input results.</param>
        /// <param name="outputs">The ordered output arguments.</param>
        /// <param name="result">The result populated for the Call service response.</param>
        /// <param name="context">The receiving operation's diagnostics mask and string table.</param>
        /// <param name="logger">The contextual logger used when encoding diagnostics.</param>
        /// <param name="canReduce">Whether the dispatcher can project smaller outputs after dispatch.</param>
        public static ServiceResult Apply(
            ServiceResult? operation,
            ArrayOf<ServiceResult> argumentResults,
            ArrayOf<Variant> outputs,
            CallMethodResult result,
            OperationContext? context,
            ILogger logger,
            bool canReduce)
        {
            operation ??= ServiceResult.Good;
            if (ServiceResult.IsBad(operation) && operation.StatusCode != StatusCodes.BadInvalidArgument)
            {
                return operation;
            }
            bool failedArgument = false;
            foreach (ServiceResult input in argumentResults)
            {
                failedArgument |= ServiceResult.IsBad(input);
            }
            if (failedArgument || (operation.StatusCode == StatusCodes.BadInvalidArgument && !argumentResults.IsEmpty))
            {
                var statuses = new List<StatusCode>(argumentResults.Count);
                var diagnostics = new List<DiagnosticInfo>(argumentResults.Count);
                bool includeDiagnostics = context is not null &&
                    (context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0;
                foreach (ServiceResult input in argumentResults)
                {
                    statuses.Add(input?.StatusCode ?? StatusCodes.Good);
                    if (includeDiagnostics)
                    {
                        diagnostics.Add(HasDiagnosticDetails(input)
                            ? new DiagnosticInfo(input, context!.DiagnosticsMask, false, context.StringTable, logger)
                            : null!);
                    }
                }
                result.InputArgumentResults = statuses;
                result.InputArgumentDiagnosticInfos = diagnostics;
                result.StatusCode = StatusCodes.BadInvalidArgument;
                return operation.StatusCode == StatusCodes.BadInvalidArgument
                    ? operation : new ServiceResult(StatusCodes.BadInvalidArgument);
            }
            if (ServiceResult.IsGoodOrUncertain(operation))
            {
                // The dispatcher reserved every result's framing. Charge required output
                // bytes now so an impossible batch stops before invoking more methods.
                if (!(canReduce && context is { FitsOptionalResults: true }) &&
                    context != null && context.Execution.ResponseBytesRemaining >= 0 &&
                    !context.Execution.TryChargeResponse(
                        ResponseSizeEstimator.Estimate(outputs, context.ResponseEncoding) -
                        ResponseSizeEstimator.GetMinCallMethodResultSize(context.ResponseEncoding)))
                {
                    return StatusCodes.BadResponseTooLarge;
                }
                result.OutputArguments = outputs;
            }
            return operation;
        }

        /// <summary>
        /// Projects the current result as soon as retaining more original outputs would exceed
        /// the budget. Its final representation is then required, like any non-projectable result.
        /// </summary>
        internal static void RetainOutputs(
            OperationContext context,
            CallOperation operation,
            CallMethodResult result,
            Func<ArrayOf<Variant>, ArrayOf<Variant>> fallback,
            IServiceMessageContext messageContext,
            ILogger logger)
        {
            long remaining = context.Execution.ResponseBytesRemaining;
            long limit = remaining + ResponseSizeEstimator.MinCallMethodResultSize;
            long size = ResponseSizeEstimator.Measure(result, messageContext, limit);
            if (operation.TryRetainOutputs(size - ResponseSizeEstimator.MinCallMethodResultSize, remaining))
            {
                return;
            }
            size = Project(result, fallback, messageContext, limit, size, logger);
            if (!context.Execution.TryChargeResponse(size - ResponseSizeEstimator.MinCallMethodResultSize))
            {
                result.OutputArguments = default;
            }
        }

        /// <summary>
        /// Fits the finalized batch, including failed operations, argument diagnostics and
        /// header strings. A result is projected at most once, without repeating its method.
        /// </summary>
        internal static void FitResponse(
            OperationContext context,
            IServiceMessageContext messageContext,
            long limit,
            CallMethodResult[] results,
            MethodState?[] methods,
            long[]? projections,
            ArrayOf<DiagnosticInfo> diagnostics,
            ILogger logger)
        {
            // The empty results array contributes its length. Each entry is encoded separately
            // so reducing several entries never requires repeatedly encoding the entire batch.
            var envelope = new CallResponse { DiagnosticInfos = diagnostics };
            StringTable? strings = context.Execution.CreatedStringTable;
            if (context.Execution.GetResponseHeader(context) is { } header)
            {
                envelope.ResponseHeader = header;
                strings = null;
            }
            messageContext = ResponseSizeEstimator.BoundStrings(messageContext, limit);
            long size = ResponseSizeEstimator.Measure(envelope, messageContext, limit, strings);
            for (int i = 0; i < results.Length; i++)
            {
                size += ResponseSizeEstimator.Measure(results[i], messageContext, limit);
            }

            // Prefer keeping earlier results intact, but revisit them if a later
            // result is required or cannot supply a usable projection.
            for (int i = results.Length - 1; size > limit && i >= 0; i--)
            {
                CallMethodResult result = results[i];
                if (projections?[i] == -1 || StatusCode.IsBad(result.StatusCode) || result.OutputArguments.IsEmpty ||
                    methods[i]?.OnResponseBudgetFallback is not { } fallback)
                {
                    continue;
                }
                long before = ResponseSizeEstimator.Measure(result, messageContext, limit);
                long after = Project(result, fallback, messageContext, limit, before, logger);
                size -= before - after;
            }

            long charged = limit - context.Execution.ResponseBytesRemaining;
            if (size > charged && !context.Execution.TryChargeResponse(size - charged))
            {
                throw new ServiceResultException(
                    StatusCodes.BadResponseTooLarge,
                    "The results of the Call exceed the response size limit.");
            }
        }

        private static long Project(
            CallMethodResult result,
            Func<ArrayOf<Variant>, ArrayOf<Variant>> fallback,
            IServiceMessageContext context,
            long limit,
            long originalSize,
            ILogger logger)
        {
            ArrayOf<Variant> original = result.OutputArguments;
            try
            {
                ArrayOf<Variant> smaller = fallback(original);
                if (!smaller.IsNull && smaller.Count == original.Count)
                {
                    result.OutputArguments = smaller;
                    long size = ResponseSizeEstimator.Measure(result, context, limit);
                    if (size < originalSize)
                    {
                        return size;
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.ResponseBudgetFallbackFailed(ex);
            }
            result.OutputArguments = original;
            return originalSize;
        }

        /// <summary>
        /// Identifies diagnostic information worth encoding, including text on a Good result.
        /// </summary>
        /// <param name="input">The operation or input result to inspect.</param>
        internal static bool HasDiagnosticDetails([NotNullWhen(true)] ServiceResult? input)
        {
            return input is not null &&
                (input.StatusCode != StatusCodes.Good ||
                    input.SymbolicId != StatusCodes.Good.SymbolicId ||
                    !string.IsNullOrEmpty(input.NamespaceUri) ||
                    !input.LocalizedText.IsNullOrEmpty ||
                    input.AdditionalInfo is not null ||
                    input.InnerResult is not null);
        }
    }
}
