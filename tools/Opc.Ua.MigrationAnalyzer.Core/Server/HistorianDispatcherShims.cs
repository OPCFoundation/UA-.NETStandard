// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server.Historian
{
    /// <summary>
    /// Migration shim for the synchronous
    /// <c>HistorianDispatcher.ReleaseContinuationPoint</c> that 2.1 removed
    /// when history continuation points became asynchronous only.
    /// </summary>
    /// <remarks>
    /// The member blocks on its asynchronous replacement. With a durable
    /// <see cref="IHistoryContinuationPointStore"/> it claims a portable point
    /// before releasing it, so a point another server already took reports
    /// <see cref="StatusCodes.BadContinuationPointInvalid"/>, where 2.0.3
    /// reported <see cref="StatusCodes.Good"/>.
    /// </remarks>
    public static class HistorianDispatcherShims
    {
        extension(HistorianDispatcher)
        {
            /// <summary>
            /// Releases a continuation point that the dispatcher saved,
            /// blocking on
            /// <see cref="HistorianDispatcher.ReleaseContinuationPointAsync(ServerSystemContext, HistoryReadValueId, System.Threading.CancellationToken)"/>.
            /// </summary>
            /// <param name="systemContext">The system context of the request.</param>
            /// <param name="nodeToRead">The node and continuation point to release.</param>
            /// <returns>The result of the release.</returns>
            [Obsolete(MigrationShim.Removed + MigrationShim.HistoryContinuationAsyncOnly)]
            public static ServiceResult ReleaseContinuationPoint(
                ServerSystemContext systemContext,
                HistoryReadValueId nodeToRead)
            {
                return MigrationShim.Wait(
                    HistorianDispatcher.ReleaseContinuationPointAsync(systemContext, nodeToRead));
            }
        }
    }
}
