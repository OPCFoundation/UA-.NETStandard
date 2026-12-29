// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Integrates generation-bound borrowed clients with managed service dispatch.
    /// </summary>
    public partial class ManagedSession
    {
        /// <summary>
        /// Runs custom session hooks on the actual inner client selected under the managed service gate.
        /// </summary>
        /// <typeparam name="T">The result of handle acquisition.</typeparam>
        internal ValueTask<T> CallCustomHandleOwnerAsync<T>(
            Session expected, Func<CallOwner, ValueTask<T>> operation, CancellationToken ct)
        {
            return CallServiceCoreAsync((expected, operation), static (session, args, _) =>
            {
                if (!ReferenceEquals(session, args.expected))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                return args.operation(new CallOwner(session, session.CaptureDispatchValidation()));
            }, ct);
        }

        /// <summary>
        /// Borrows the metadata client after recovery, only if the initiating generation still owns it.
        /// </summary>
        internal ValueTask<SessionRequestContext> CaptureMetadataAsync(
            ComplexTypeCoordinator expected, CancellationToken ct)
        {
            return CallServiceCoreAsync(
                (owner: this, expected),
                static (session, args, _) => new ValueTask<SessionRequestContext>(
                    session.CaptureMetadata(args.expected, args.owner)),
                ct);
        }

        /// <summary>
        /// Captures the real session only after entering the same gate as ordinary service requests.
        /// </summary>
        internal ValueTask<SessionRequestContext> CaptureRequestContextAsync(
            bool requireConfidentiality, CancellationToken ct, bool handleOwner = false)
        {
            ct.ThrowIfCancellationRequested();
            return CallServiceCoreAsync(
                (owner: this, requireConfidentiality, handleOwner),
                static (session, args, _) => new ValueTask<SessionRequestContext>(
                    session.CreateRequestContext(args.owner, args.requireConfidentiality,
                        handleOwner: args.handleOwner)),
                ct);
        }

        /// <summary>
        /// Rechecks the captured identity at dispatch, including after waiting behind recovery.
        /// </summary>
        internal ValueTask<IServiceResponse> SendRequestContextAsync(
            SessionRequestContext context,
            IServiceRequest request,
            CancellationToken ct,
            IResponseContextFactory? responseContextFactory = null)
        {
            return CallServiceCoreAsync(
                (context, request, responseContextFactory),
                static (session, args, token) => session.SendRequestContextAsync(
                    args.context, args.request, token, args.responseContextFactory),
                ct);
        }
    }
}
