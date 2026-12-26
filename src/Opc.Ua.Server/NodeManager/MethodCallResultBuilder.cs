// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

using System;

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
        /// <param name="fallback">The optional method-specific projection to smaller successful outputs.</param>
        /// <param name="messageContext">The binary encoder context for projecting optional outputs.</param>
        public static ServiceResult Apply(
            ServiceResult? operation,
            ArrayOf<ServiceResult> argumentResults,
            ArrayOf<Variant> outputs,
            CallMethodResult result,
            OperationContext? context,
            ILogger logger,
            Func<ArrayOf<Variant>, ArrayOf<Variant>>? fallback = null,
            IServiceMessageContext? messageContext = null)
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
                // the outputs stay referenced until the response is sent: a call whose
                // results exceed the response byte budget keeps none of them.
                if (context is not null && context.Execution.ResponseBytesRemaining >= 0)
                {
                    if (fallback is null || messageContext is null)
                    {
                        if (!context.Execution.TryChargeResponse(ResponseSizeEstimator.Estimate(outputs)))
                        {
                            return StatusCodes.BadResponseTooLarge;
                        }
                    }
                    else if (!TryFitOutputs(context, messageContext, fallback, ref outputs))
                    {
                        return StatusCodes.BadResponseTooLarge;
                    }
                }
                result.OutputArguments = outputs;
            }
            return operation;
        }

        private static bool TryFitOutputs(
            OperationContext context,
            IServiceMessageContext messageContext,
            Func<ArrayOf<Variant>, ArrayOf<Variant>> fallback,
            ref ArrayOf<Variant> outputs)
        {
            long size = EncodeOutputSize(outputs, messageContext, context.Execution.ResponseBytesRemaining);
            if (context.Execution.TryChargeResponse(size, exhaustOnFailure: false))
            {
                return true;
            }
            ArrayOf<Variant> smaller = fallback(outputs);
            if (smaller.IsNull || smaller.Count != outputs.Count)
            {
                context.Execution.TryChargeResponse(long.MaxValue);
                return false;
            }
            outputs = smaller;
            size = EncodeOutputSize(outputs, messageContext, context.Execution.ResponseBytesRemaining);
            return context.Execution.TryChargeResponse(size);
        }

        private static long EncodeOutputSize(
            ArrayOf<Variant> outputs, IServiceMessageContext context, long remaining)
        {
            if (ResponseSizeEstimator.Estimate(outputs) > remaining)
            {
                return long.MaxValue;
            }
            using var stream = new ResponseByteCountingStream
            {
                Limit = remaining - ResponseSizeEstimator.MinCallMethodResultSize
            };
            using var encoder = new BinaryEncoder(stream, context, leaveOpen: true);
            try
            {
                foreach (Variant output in outputs)
                {
                    encoder.WriteVariant(null, output);
                }
                return stream.Length + ResponseSizeEstimator.MinCallMethodResultSize;
            }
            catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadEncodingLimitsExceeded)
            {
                return long.MaxValue;
            }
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
