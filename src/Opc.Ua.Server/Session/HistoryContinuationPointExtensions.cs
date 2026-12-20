// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Saves and restores history continuation points for the HistoryRead request an
    /// <see cref="OperationContext"/> belongs to.
    /// </summary>
    /// <remarks>
    /// One session can carry several concurrent HistoryRead requests. The context that the server passes to
    /// a node manager's HistoryRead identifies the request, the manager callback and the resumed read, so a
    /// point saved through it is pinned and attributed to that request and callback (Part 4 §7.9). These
    /// methods resolve the session's <see cref="ISessionContinuationPoints"/> from the context and pass the
    /// context on to it.
    /// </remarks>
    public static class HistoryContinuationPointExtensions
    {
        /// <summary>
        /// Saves a history continuation point for the context's HistoryRead request, dropping and disposing the
        /// oldest when the limit is reached. Ownership transfers to the session when this method is called; the
        /// point is disposed if it cannot be retained.
        /// </summary>
        /// <param name="context">The context passed to the node manager.</param>
        /// <param name="continuationPoint">The continuation point.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">The context has no session.</exception>
        public static void SaveHistoryContinuationPoint(
            this OperationContext context,
            IHistoryContinuationPoint continuationPoint)
        {
            if (continuationPoint == null)
            {
                throw new ArgumentNullException(nameof(continuationPoint));
            }
            GetContinuationPointsForSave(context, continuationPoint).SaveHistory(context, continuationPoint);
        }

        /// <summary>
        /// Saves and durably mirrors a history continuation point for the context's HistoryRead request.
        /// Ownership transfers to the session when this method is called; the point is disposed if it cannot be
        /// retained or persistence fails.
        /// </summary>
        /// <param name="context">The context passed to the node manager.</param>
        /// <param name="continuationPoint">The continuation point.</param>
        /// <param name="cancellationToken">The token used to cancel persistence.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">The context has no session.</exception>
        public static ValueTask SaveHistoryContinuationPointAsync(
            this OperationContext context,
            IHistoryContinuationPoint continuationPoint,
            CancellationToken cancellationToken = default)
        {
            if (continuationPoint == null)
            {
                throw new ArgumentNullException(nameof(continuationPoint));
            }
            return GetContinuationPointsForSave(context, continuationPoint)
                .SaveHistoryAsync(context, continuationPoint, cancellationToken);
        }

        /// <summary>
        /// Restores and removes an available history continuation point for the context's HistoryRead request.
        /// The caller must dispose it or save its next page.
        /// </summary>
        /// <remarks>
        /// Gives the same result as <see cref="RestoreHistoryContinuationPointAsync"/>; a portable point blocks
        /// the caller until the durable history store has answered the claim.
        /// </remarks>
        /// <param name="context">The context passed to the node manager.</param>
        /// <param name="continuationPoint">The identifier the client returned.</param>
        /// <returns>The continuation point, or <c>null</c> when it is not held or the context has no session.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        public static IHistoryContinuationPoint? RestoreHistoryContinuationPoint(
            this OperationContext context,
            ByteString continuationPoint)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            return context.Session?.ContinuationPoints?.RestoreHistory(context, continuationPoint);
        }

        /// <summary>
        /// Restores and removes an available history continuation point for the context's HistoryRead request,
        /// atomically claiming a portable point. The caller must dispose it, save a successor, or save it again
        /// when the resumed operation does not complete.
        /// </summary>
        /// <param name="context">The context passed to the node manager.</param>
        /// <param name="continuationPoint">The identifier the client returned.</param>
        /// <param name="cancellationToken">The token used to cancel a portable claim.</param>
        /// <returns>The continuation point, or <c>null</c> when it is not held or the context has no session.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        public static ValueTask<IHistoryContinuationPoint?> RestoreHistoryContinuationPointAsync(
            this OperationContext context,
            ByteString continuationPoint,
            CancellationToken cancellationToken = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ISessionContinuationPoints? points = context.Session?.ContinuationPoints;
            return points is null
                ? new ValueTask<IHistoryContinuationPoint?>((IHistoryContinuationPoint?)null)
                : points.RestoreHistoryAsync(context, continuationPoint, cancellationToken);
        }

        /// <summary>
        /// Saves a point in a session's store for the HistoryRead flow of an operation, if one is known.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// A custom store gets no <paramref name="context"/>; the point is disposed.
        /// </exception>
        internal static ValueTask SaveHistoryAsync(
            ISessionContinuationPoints points,
            OperationContext? context,
            IHistoryContinuationPoint continuationPoint,
            CancellationToken cancellationToken)
        {
            if (points is SessionContinuationPoints session)
            {
                return session.SaveHistoryAsync(
                    continuationPoint, context?.HistoryFlow ?? default, cancellationToken);
            }
            return points.SaveHistoryAsync(
                RequireContext(context, continuationPoint), continuationPoint, cancellationToken);
        }

        /// <summary>
        /// Saves a point locally in a session's store for the HistoryRead flow of an operation, if one is known.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// A custom store gets no <paramref name="context"/>; the point is disposed.
        /// </exception>
        internal static void SaveHistory(
            ISessionContinuationPoints points,
            OperationContext? context,
            IHistoryContinuationPoint continuationPoint)
        {
            if (points is SessionContinuationPoints session)
            {
                session.SaveHistory(continuationPoint, context?.HistoryFlow ?? default);
                return;
            }
            points.SaveHistory(RequireContext(context, continuationPoint), continuationPoint);
        }

        /// <summary>
        /// Restores a point from a session's store for the HistoryRead flow of an operation, if one is known.
        /// </summary>
        internal static IHistoryContinuationPoint? RestoreHistory(
            ISessionContinuationPoints? points,
            OperationContext? context,
            ByteString continuationPoint)
        {
            if (points is SessionContinuationPoints session)
            {
                return session.RestoreHistory(continuationPoint, context?.HistoryFlow ?? default);
            }
            return context is null ? null : points?.RestoreHistory(context, continuationPoint);
        }

        /// <summary>
        /// Restores or claims a point from a session's store for the HistoryRead flow of an operation, if one
        /// is known.
        /// </summary>
        internal static ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
            ISessionContinuationPoints points,
            OperationContext? context,
            ByteString continuationPoint,
            CancellationToken cancellationToken)
        {
            if (points is SessionContinuationPoints session)
            {
                return session.RestoreHistoryAsync(
                    continuationPoint, context?.HistoryFlow ?? default, cancellationToken);
            }
            return context is null
                ? new ValueTask<IHistoryContinuationPoint?>((IHistoryContinuationPoint?)null)
                : points.RestoreHistoryAsync(context, continuationPoint, cancellationToken);
        }

        /// <summary>
        /// Returns the context a custom store needs, disposing the point when there is none.
        /// </summary>
        private static OperationContext RequireContext(
            OperationContext? context,
            IHistoryContinuationPoint continuationPoint)
        {
            if (context is null)
            {
                continuationPoint.Dispose();
                throw new ArgumentNullException(nameof(context));
            }
            return context;
        }

        /// <summary>
        /// Gets the session store for a save, disposing the point when no session can take ownership.
        /// </summary>
        private static ISessionContinuationPoints GetContinuationPointsForSave(
            OperationContext context,
            IHistoryContinuationPoint continuationPoint)
        {
            if (context == null)
            {
                continuationPoint.Dispose();
                throw new ArgumentNullException(nameof(context));
            }
            if (context.Session?.ContinuationPoints is { } points)
            {
                return points;
            }
            continuationPoint.Dispose();
            throw new ServiceResultException(
                StatusCodes.BadSessionIdInvalid,
                "History continuation points require a session.");
        }
    }
}
