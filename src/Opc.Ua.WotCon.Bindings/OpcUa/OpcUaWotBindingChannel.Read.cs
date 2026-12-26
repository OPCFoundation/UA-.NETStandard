// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.WotCon.Bindings.OpcUa
{
    internal sealed partial class OpcUaWotBindingChannel
    {
        /// <summary>
        /// Executes one native Read for ordinary property items and maps each result by request position.
        /// </summary>
        /// <remarks>
        /// The caller must admit every item for the same selected Session and supply its message context.
        /// This is not a form-selection, field-mapping, or authorization entry point.
        /// </remarks>
        internal static async ValueTask<NativeReadOutcome> ReadNativeAsync(
            ISession session, ArrayOf<ReadValueId> requests, DiagnosticsMasks diagnosticsMask,
            IServiceMessageContext context, CancellationToken cancellationToken)
        {
            if (requests.IsEmpty)
            {
                throw new ServiceResultException(StatusCodes.BadNothingToDo, "The native Read request is empty.");
            }
            if (requests.Count > 1)
            {
                uint limit = session.OperationLimits.MaxNodesPerRead;
                if (limit != 0 && requests.Count > limit)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadTooManyOperations, "The items do not fit in one native Read request.");
                }
            }

            RequestHeader? header = diagnosticsMask == DiagnosticsMasks.None
                ? null : new RequestHeader { ReturnDiagnostics = (uint)diagnosticsMask };
            ReadResponse response;
            try
            {
                response = await session.ReadAsync(header, 0, TimestampsToReturn.Both, requests, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                return new NativeReadOutcome([], ex.Result);
            }

            ResponseHeader responseHeader = response.ResponseHeader;
            if (StatusCode.IsBad(responseHeader.ServiceResult))
            {
                ValidateDiagnosticIndexes(responseHeader.ServiceDiagnostics, responseHeader.StringTable.Count);
                return new NativeReadOutcome([], new ServiceResult(
                    responseHeader.ServiceResult, responseHeader.ServiceDiagnostics, responseHeader.StringTable));
            }

            ClientBase.ValidateResponse(response.Results, requests);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);
            foreach (DiagnosticInfo? diagnostic in response.DiagnosticInfos)
            {
                ValidateDiagnosticIndexes(diagnostic, responseHeader.StringTable.Count);
            }
            var results = new WotReadResult[requests.Count];
            for (int i = 0; i < results.Length; i++)
            {
                DataValue value = response.Results[i];
                ServiceResult operation = ClientBase.GetResult(value.StatusCode, i,
                    response.DiagnosticInfos, responseHeader);
                results[i] = WotReadResult.FromOperation(value, operation, context);
            }
            return new NativeReadOutcome(results, null);
        }

        /// <summary>
        /// The native Read results, with a service failure separate from the item positions.
        /// </summary>
        /// <param name="OperationResults">Item results in request order, empty on request failure.</param>
        /// <param name="RequestFailure">The resolved native service failure, if any.</param>
        internal readonly record struct NativeReadOutcome(
            ArrayOf<WotReadResult> OperationResults, ServiceResult? RequestFailure);
    }
}
