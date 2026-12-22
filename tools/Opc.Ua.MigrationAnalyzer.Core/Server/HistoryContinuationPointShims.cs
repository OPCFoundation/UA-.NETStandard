// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Migration shims for the synchronous history continuation point
    /// extensions on <see cref="OperationContext"/> that 2.1 removed when
    /// history continuation points became asynchronous only.
    /// </summary>
    /// <remarks>
    /// Each member blocks on its asynchronous replacement. The result can
    /// differ from 2.0.3 when the server has a durable
    /// <see cref="IHistoryContinuationPointStore"/>: the save also persists
    /// the point and blocks until the store has written it, and the restore
    /// claims a portable point that 2.0.3 returned as <see langword="null"/>.
    /// Blocking inside a request ties up a thread-pool thread while the store
    /// works; move to the asynchronous members.
    /// </remarks>
    public static class HistoryContinuationPointShims
    {
        private const string kAsyncOnly = MigrationShim.Removed + MigrationShim.HistoryContinuationAsyncOnly;

        extension(OperationContext context)
        {
            /// <summary>
            /// Saves a history continuation point for the context's
            /// HistoryRead request, blocking on
            /// <see cref="HistoryContinuationPointExtensions.SaveHistoryContinuationPointAsync(OperationContext, IHistoryContinuationPoint, System.Threading.CancellationToken)"/>.
            /// </summary>
            /// <param name="continuationPoint">The continuation point.</param>
            [Obsolete(kAsyncOnly)]
            public void SaveHistoryContinuationPoint(IHistoryContinuationPoint continuationPoint)
            {
                MigrationShim.Wait(context.SaveHistoryContinuationPointAsync(continuationPoint));
            }

            /// <summary>
            /// Restores and removes a history continuation point for the
            /// context's HistoryRead request, blocking on
            /// <see cref="HistoryContinuationPointExtensions.RestoreHistoryContinuationPointAsync(OperationContext, ByteString, System.Threading.CancellationToken)"/>.
            /// </summary>
            /// <param name="continuationPoint">The identifier the client returned.</param>
            /// <returns>The continuation point, or <see langword="null"/>.</returns>
            [Obsolete(kAsyncOnly)]
            public IHistoryContinuationPoint? RestoreHistoryContinuationPoint(ByteString continuationPoint)
            {
                return MigrationShim.Wait(context.RestoreHistoryContinuationPointAsync(continuationPoint));
            }
        }
    }
}
