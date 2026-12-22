// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Migration shims for the static-call form of the synchronous history
    /// continuation point extensions, such as
    /// <c>HistoryContinuationPointExtensions.SaveHistoryContinuationPoint(context, point)</c>,
    /// that 2.1 removed when history continuation points became
    /// asynchronous only.
    /// </summary>
    /// <remarks>
    /// The extension-call form (<c>context.SaveHistoryContinuationPoint(point)</c>)
    /// is restored by <see cref="HistoryContinuationPointShims"/>. Both
    /// forms block on the same asynchronous replacements and differ from
    /// 2.0.3 in the same way when the server has a durable
    /// <see cref="IHistoryContinuationPointStore"/>.
    /// </remarks>
    public static class HistoryContinuationPointExtensionsShims
    {
        private const string kAsyncOnly = MigrationShim.Removed + MigrationShim.HistoryContinuationAsyncOnly;

        extension(HistoryContinuationPointExtensions)
        {
            /// <summary>
            /// Saves a history continuation point for the context's
            /// HistoryRead request, blocking on
            /// <see cref="HistoryContinuationPointExtensions.SaveHistoryContinuationPointAsync(OperationContext, IHistoryContinuationPoint, System.Threading.CancellationToken)"/>.
            /// </summary>
            /// <param name="context">The operation context.</param>
            /// <param name="continuationPoint">The continuation point.</param>
            [Obsolete(kAsyncOnly)]
            public static void SaveHistoryContinuationPoint(
                OperationContext context,
                IHistoryContinuationPoint continuationPoint)
            {
                MigrationShim.Wait(context.SaveHistoryContinuationPointAsync(continuationPoint));
            }

            /// <summary>
            /// Restores and removes a history continuation point for the
            /// context's HistoryRead request, blocking on
            /// <see cref="HistoryContinuationPointExtensions.RestoreHistoryContinuationPointAsync(OperationContext, ByteString, System.Threading.CancellationToken)"/>.
            /// </summary>
            /// <param name="context">The operation context.</param>
            /// <param name="continuationPoint">The identifier the client returned.</param>
            /// <returns>The continuation point, or <see langword="null"/>.</returns>
            [Obsolete(kAsyncOnly)]
            public static IHistoryContinuationPoint? RestoreHistoryContinuationPoint(
                OperationContext context,
                ByteString continuationPoint)
            {
                return MigrationShim.Wait(context.RestoreHistoryContinuationPointAsync(continuationPoint));
            }
        }
    }
}
