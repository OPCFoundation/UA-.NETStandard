// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// A channel that can select a decoder context for one response without changing
    /// request encoding or other operations on the same transport.
    /// </summary>
    internal interface IResponsePolicyChannel
    {
        /// <summary>
        /// Sends a request and derives its response context from the wire operation's
        /// normal context. The derivation must be synchronous and free of side effects.
        /// </summary>
        ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request,
            Func<IServiceMessageContext, IServiceMessageContext> responseContext,
            CancellationToken ct);
    }

    /// <summary>
    /// Dispatches requests that require a local response decoding policy.
    /// </summary>
    internal static class ResponsePolicyChannel
    {
        /// <summary>
        /// Rejects an unsupported transport before it can send the request.
        /// </summary>
        internal static ValueTask<IServiceResponse> SendAsync(
            ITransportChannel channel,
            IServiceRequest request,
            Func<IServiceMessageContext, IServiceMessageContext> responseContext,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (channel is not IResponsePolicyChannel capable)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "This transport cannot select a per-request response decoder context.");
            }
            return capable.SendRequestAsync(request, responseContext, ct);
        }
    }
}
