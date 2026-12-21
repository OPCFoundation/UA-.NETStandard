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
    /// dispatched HistoryRead request gets. The synchronous restore helpers wait for the
    /// asynchronous restore, which completes inline for a local point.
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
            return Wait(points.RestoreHistoryAsync(continuationPoint));
        }

        /// <summary>
        /// Restores a point for an explicit HistoryRead flow and waits for the result.
        /// </summary>
        public static IHistoryContinuationPoint? RestoreHistory(
            this SessionContinuationPoints points,
            ByteString continuationPoint,
            SessionContinuationPoints.HistoryFlow flow)
        {
            return Wait(points.RestoreHistoryAsync(continuationPoint, flow, CancellationToken.None));
        }

        public static ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
            this SessionContinuationPoints points,
            ByteString continuationPoint,
            CancellationToken cancellationToken = default)
        {
            return points.RestoreHistoryAsync(
                continuationPoint, default(SessionContinuationPoints.HistoryFlow), cancellationToken);
        }

        /// <summary>
        /// Saves a point locally in the built-in store a session exposes, or saves it through a custom store.
        /// </summary>
        public static void SaveHistory(
            this ISessionContinuationPoints points,
            IHistoryContinuationPoint continuationPoint)
        {
            _ = Wait(HistoryContinuationPointExtensions.SaveHistoryLocallyAsync(points, null, continuationPoint));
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
            return Wait(points.RestoreHistoryAsync(continuationPoint));
        }

        public static ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
            this ISessionContinuationPoints points,
            ByteString continuationPoint,
            CancellationToken cancellationToken = default)
        {
            return HistoryContinuationPointExtensions.RestoreHistoryAsync(
                points, null, continuationPoint, cancellationToken);
        }

        /// <summary>
        /// Saves a point through the context, the way a node manager does, and waits for the save.
        /// </summary>
        public static void SaveHistoryContinuationPointAndWait(
            this OperationContext context,
            IHistoryContinuationPoint continuationPoint)
        {
            Wait(context.SaveHistoryContinuationPointAsync(continuationPoint));
        }

        /// <summary>
        /// Restores a point through the context, the way a node manager does, and waits for the result.
        /// </summary>
        public static IHistoryContinuationPoint? RestoreHistoryContinuationPointAndWait(
            this OperationContext context,
            ByteString continuationPoint)
        {
            return Wait(context.RestoreHistoryContinuationPointAsync(continuationPoint));
        }

        private static T Wait<T>(ValueTask<T> operation)
        {
            return operation.IsCompletedSuccessfully ? operation.Result : operation.AsTask().GetAwaiter().GetResult();
        }

        private static void Wait(ValueTask operation)
        {
            if (!operation.IsCompletedSuccessfully)
            {
                operation.AsTask().GetAwaiter().GetResult();
            }
        }
    }
}
