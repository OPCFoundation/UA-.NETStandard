// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.WotCon.Client
{
    /// <summary>
    /// Status-preserving operations on an explicitly selected WoT document node.
    /// </summary>
    public static class WoTDocumentTypeClientExtensions
    {
        /// <summary>
        /// Validates the exact document represented by the proxy, returning the server's status and outcome.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        public static async ValueTask<(StatusCode StatusCode, WoTValidationOutcomeDataType Outcome)>
            ValidateWithResultAsync(this WoTDocumentTypeClient document, CancellationToken ct = default)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            ISessionClient target = await ObjectTypeClient.RequireTypedOutputsAsync(document.Session, ct)
                .ConfigureAwait(false);
            if (!ReferenceEquals(target, document.Session))
            {
                document = new WoTDocumentTypeClient(target, document.ObjectId, document.Telemetry);
            }
            CallMethodResult result = await document.CallWithResultAsync(
                MethodIds.WoTDocumentType_Validate, [], ct).ConfigureAwait(false);
            if (StatusCode.IsBad(result.StatusCode))
            {
                throw new ServiceResultException(result.StatusCode);
            }
            if (result.OutputArguments.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError, "Validate returned no outcome.");
            }
            if (WotRegistryClient.TryDecodeStructure(result.OutputArguments[0], target.MessageContext,
                out WoTValidationOutcomeDataType? outcome) &&
                outcome != null)
            {
                return (result.StatusCode, outcome);
            }
            throw new ServiceResultException(StatusCodes.BadDecodingError, "Validate returned an invalid outcome.");
        }
    }
}
