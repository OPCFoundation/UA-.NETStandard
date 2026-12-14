// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Saves and restores history continuation points of the built-in session store outside any
    /// HistoryRead request, for tests that seed or inspect the store directly.
    /// </summary>
    /// <remarks>
    /// The public members take the <see cref="OperationContext"/> of a request. These helpers use
    /// the store's internal empty flow, which is what a save or restore through a context outside a
    /// dispatched HistoryRead request gets.
    /// </remarks>
    internal static class RequestFreeHistoryContinuationExtensions
    {
        public static void SaveHistory(
            this SessionContinuationPoints points,
            IHistoryContinuationPoint continuationPoint)
        {
            points.SaveHistory(continuationPoint, default(SessionContinuationPoints.HistoryFlow));
        }

        public static ValueTask SaveHistoryAsync(
            this SessionContinuationPoints points,
            IHistoryContinuationPoint continuationPoint,
            CancellationToken cancellationToken = default)
        {
            return points.SaveHistoryAsync(
                continuationPoint, default(SessionContinuationPoints.HistoryFlow), cancellationToken);
        }

        public static IHistoryContinuationPoint? RestoreHistory(
            this SessionContinuationPoints points,
            ByteString continuationPoint)
        {
            return points.RestoreHistory(continuationPoint, default(SessionContinuationPoints.HistoryFlow));
        }

        public static ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
            this SessionContinuationPoints points,
            ByteString continuationPoint,
            CancellationToken cancellationToken = default)
        {
            return points.RestoreHistoryAsync(
                continuationPoint, default(SessionContinuationPoints.HistoryFlow), cancellationToken);
        }

        public static void SaveHistory(
            this ISessionContinuationPoints points,
            IHistoryContinuationPoint continuationPoint)
        {
            HistoryContinuationPointExtensions.SaveHistory(points, null, continuationPoint);
        }

        public static ValueTask SaveHistoryAsync(
            this ISessionContinuationPoints points,
            IHistoryContinuationPoint continuationPoint,
            CancellationToken cancellationToken = default)
        {
            return HistoryContinuationPointExtensions.SaveHistoryAsync(
                points, null, continuationPoint, cancellationToken);
        }

        public static IHistoryContinuationPoint? RestoreHistory(
            this ISessionContinuationPoints points,
            ByteString continuationPoint)
        {
            return HistoryContinuationPointExtensions.RestoreHistory(points, null, continuationPoint);
        }

        public static ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
            this ISessionContinuationPoints points,
            ByteString continuationPoint,
            CancellationToken cancellationToken = default)
        {
            return HistoryContinuationPointExtensions.RestoreHistoryAsync(
                points, null, continuationPoint, cancellationToken);
        }
    }
}
