// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The history continuation operations the server runtime performs on a session's
    /// <see cref="ISessionContinuationPoints"/>: saves and restores bound to the HistoryRead
    /// request they belong to, the value budget and the disposal of historian state.
    /// </summary>
    /// <remarks>
    /// <see cref="SessionContinuationPoints"/> implements it. Any other store is served by
    /// <see cref="HistoryContinuationStore.Of"/> with an adapter over the context-bound public
    /// members, so no runtime path branches on the store type.
    /// </remarks>
    internal interface IHistoryContinuationStore
    {
        /// <summary>
        /// The store as a request-bound runtime store, which the dispatcher resumes points
        /// through and pins to their node manager generation; <c>null</c> when the store
        /// is a custom one whose points the owning node manager resumes itself.
        /// </summary>
        SessionContinuationPoints? RequestBound { get; }

        /// <summary>
        /// Bounds the values the history continuation points of the session may buffer.
        /// </summary>
        int MaxHistoryValues { set; }

        /// <summary>
        /// Saves a history continuation point for the request of <paramref name="context"/>.
        /// </summary>
        void SaveHistory(IHistoryContinuationPoint continuationPoint, OperationContext? context);

        /// <summary>
        /// Saves a history continuation point for the request of <paramref name="context"/>.
        /// </summary>
        ValueTask SaveHistoryAsync(
            IHistoryContinuationPoint continuationPoint,
            OperationContext? context,
            CancellationToken cancellationToken);

        /// <summary>
        /// Restores a history continuation point for the request of <paramref name="context"/>.
        /// </summary>
        IHistoryContinuationPoint? RestoreHistory(ByteString continuationPoint, OperationContext? context);

        /// <summary>
        /// Restores a history continuation point for the request of <paramref name="context"/>.
        /// </summary>
        ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
            ByteString continuationPoint,
            OperationContext? context,
            CancellationToken cancellationToken);

        /// <summary>
        /// Disposes a historian continuation that was not handed to the store.
        /// </summary>
        void DisposeHistoryReadPoint(HistorianContinuationState state, bool checkSessionOwnership);
    }

    /// <summary>
    /// Resolves the <see cref="IHistoryContinuationStore"/> of a continuation-point store. The one
    /// place the runtime tells a <see cref="SessionContinuationPoints"/> from another
    /// <see cref="ISessionContinuationPoints"/> implementation.
    /// </summary>
    internal static class HistoryContinuationStore
    {
        /// <summary>
        /// The store itself when it is the runtime's, otherwise the adapter kept for it.
        /// </summary>
        public static IHistoryContinuationStore Of(ISessionContinuationPoints points)
        {
            return points as IHistoryContinuationStore ??
                s_foreign.GetValue(points, static p => new ForeignHistoryContinuationStore(p));
        }

        /// <summary>
        /// The request-bound store of the session, or <c>null</c> for no session or a custom store.
        /// </summary>
        public static SessionContinuationPoints? RequestBoundOf(ISession? session)
        {
            return session?.ContinuationPoints is { } points ? Of(points).RequestBound : null;
        }

        private static readonly ConditionalWeakTable<ISessionContinuationPoints, ForeignHistoryContinuationStore>
            s_foreign = new();
    }

    /// <summary>
    /// A custom <see cref="ISessionContinuationPoints"/> receives the request context. A wrapper
    /// exposing the built-in store also receives its request scopes and value budget.
    /// </summary>
    internal sealed class ForeignHistoryContinuationStore : IHistoryContinuationStore
    {
        public ForeignHistoryContinuationStore(ISessionContinuationPoints points)
        {
            m_points = points;
        }

        /// <inheritdoc/>
        public SessionContinuationPoints? RequestBound => SessionContinuationPoints.Resolve(m_points);

        /// <inheritdoc/>
        public int MaxHistoryValues
        {
            set
            {
                if (RequestBound is { } points)
                {
                    points.MaxHistoryValues = value;
                }
            }
        }

        /// <inheritdoc/>
        public void SaveHistory(IHistoryContinuationPoint continuationPoint, OperationContext? context)
        {
            m_points.SaveHistory(RequireContext(context, continuationPoint), continuationPoint);
        }

        /// <inheritdoc/>
        public ValueTask SaveHistoryAsync(
            IHistoryContinuationPoint continuationPoint,
            OperationContext? context,
            CancellationToken cancellationToken)
        {
            return m_points.SaveHistoryAsync(RequireContext(context, continuationPoint), continuationPoint, cancellationToken);
        }

        /// <inheritdoc/>
        public IHistoryContinuationPoint? RestoreHistory(
            ByteString continuationPoint,
            OperationContext? context)
        {
            return context is null ? null : m_points.RestoreHistory(context, continuationPoint);
        }

        /// <inheritdoc/>
        public ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
            ByteString continuationPoint,
            OperationContext? context,
            CancellationToken cancellationToken)
        {
            return context is null
                ? new ValueTask<IHistoryContinuationPoint?>((IHistoryContinuationPoint?)null)
                : m_points.RestoreHistoryAsync(context, continuationPoint, cancellationToken);
        }

        /// <inheritdoc/>
        public void DisposeHistoryReadPoint(HistorianContinuationState state, bool checkSessionOwnership)
        {
            if (RequestBound is { } points)
            {
                points.DisposeHistoryReadPoint(state, checkSessionOwnership);
            }
            else
            {
                state.Dispose();
            }
        }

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

        private readonly ISessionContinuationPoints m_points;
    }
}
