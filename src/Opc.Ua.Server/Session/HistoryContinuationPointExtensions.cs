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
    /// point saved through it is pinned and attributed to that request and callback (Part 4 §7.9). The
    /// context-free <see cref="ISessionContinuationPoints"/> methods do not know the request: a point they save
    /// is not pinned or attributed, and they cannot restore the point of a resumed read. They are obsolete.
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
            ISessionContinuationPoints points = GetContinuationPointsForSave(context, continuationPoint);
            if (points is SessionContinuationPoints session)
            {
                session.SaveHistory(continuationPoint, context.HistoryFlow);
                return;
            }
#pragma warning disable CS0618 // A custom store has no request-bound overload.
            points.SaveHistory(continuationPoint);
#pragma warning restore CS0618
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
            ISessionContinuationPoints points = GetContinuationPointsForSave(context, continuationPoint);
            return SaveHistoryAsync(points, context, continuationPoint, cancellationToken);
        }

        /// <summary>
        /// Restores and removes an available history continuation point for the context's HistoryRead request.
        /// The caller must dispose it or save its next page.
        /// </summary>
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
            return RestoreHistory(context.Session?.ContinuationPoints, context, continuationPoint);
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
                : RestoreHistoryAsync(points, context, continuationPoint, cancellationToken);
        }

        /// <summary>
        /// Saves a point in a session's store for the HistoryRead flow of an operation, if one is known.
        /// </summary>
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
#pragma warning disable CS0618 // A custom store has no request-bound overload.
            return points.SaveHistoryAsync(continuationPoint, cancellationToken);
#pragma warning restore CS0618
        }

        /// <summary>
        /// Saves a point locally in a session's store for the HistoryRead flow of an operation, if one is known.
        /// </summary>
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
#pragma warning disable CS0618 // A custom store has no request-bound overload.
            points.SaveHistory(continuationPoint);
#pragma warning restore CS0618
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
#pragma warning disable CS0618 // A custom store has no request-bound overload.
            return points?.RestoreHistory(continuationPoint);
#pragma warning restore CS0618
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
#pragma warning disable CS0618 // A custom store has no request-bound overload.
            return points.RestoreHistoryAsync(continuationPoint, cancellationToken);
#pragma warning restore CS0618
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

    /// <summary>
    /// Messages for the context-free history continuation members.
    /// </summary>
    internal static class HistoryContinuationDeprecation
    {
        /// <summary>
        /// The context-free save cannot tell which concurrent HistoryRead request it belongs to.
        /// </summary>
        public const string ContextFreeSave =
            "Use OperationContext.SaveHistoryContinuationPoint or SaveHistoryContinuationPointAsync with the " +
            "context passed to the node manager; a context-free save is not pinned to or attributed to its " +
            "HistoryRead request.";

        /// <summary>
        /// The context-free restore cannot tell which concurrent HistoryRead request it belongs to.
        /// </summary>
        public const string ContextFreeRestore =
            "Use OperationContext.RestoreHistoryContinuationPoint or RestoreHistoryContinuationPointAsync with the " +
            "context passed to the node manager; a context-free restore does not reserve a slot for its " +
            "HistoryRead request and cannot resume the point the request is reading.";
    }
}
