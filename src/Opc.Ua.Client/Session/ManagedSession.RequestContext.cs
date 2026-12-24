// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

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
            bool requireConfidentiality, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return CallServiceCoreAsync(
                (owner: this, requireConfidentiality),
                static (session, args, _) => new ValueTask<SessionRequestContext>(
                    session.CreateRequestContext(args.owner, args.requireConfidentiality)),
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
