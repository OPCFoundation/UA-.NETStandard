// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Creates response decoder contexts for requests from one session generation.
    /// Transports keep the factory with the request, never on the shared channel.
    /// </summary>
    internal interface IResponseContextFactory
    {
        /// <summary>
        /// Rechecks the originating session at dispatch, including after waiting for a managed channel.
        /// </summary>
        /// <exception cref="ServiceResultException">The originating generation has retired.</exception>
        void ValidateDispatch();

        /// <summary>
        /// Derives the response context synchronously without modifying the transport's context.
        /// Concurrent requests can use the same factory.
        /// </summary>
        /// <param name="source">The transport's message context at the time of response decoding.</param>
        /// <returns>The context to use for this response only, not for encoding the request.</returns>
        IServiceMessageContext Create(IServiceMessageContext source);
    }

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
        /// <param name="request">The service request to encode with the channel's normal context.</param>
        /// <param name="responseContextFactory">The factory associated with this pending wire request only.</param>
        /// <param name="ct">Cancels the pending request.</param>
        /// <returns>The matching service response decoded with the supplied factory's context.</returns>
        ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request,
            IResponseContextFactory responseContextFactory,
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
            IResponseContextFactory responseContextFactory,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            responseContextFactory.ValidateDispatch();
            if (channel is not IResponsePolicyChannel capable)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "This transport cannot select a per-request response decoder context.");
            }
            return capable.SendRequestAsync(request, responseContextFactory, ct);
        }
    }
}
