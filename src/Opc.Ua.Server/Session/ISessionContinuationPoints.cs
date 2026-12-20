// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The continuation points a session is holding on behalf of its client, for browses
    /// and for historical reads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A continuation point survives between service calls, so the session owns its lifetime.
    /// Saved points can be dropped when the per-session limit is reached or when the session
    /// closes. The built-in store also invalidates points associated with a retiring generation.
    /// The retirement reclaimer does not notify custom stores.
    /// </para>
    /// <para>
    /// A Browse point's generation identity is weak, but its cursor data or node handle can
    /// retain its NodeManager and other objects after the point is disposed.
    /// </para>
    /// <para>
    /// The history members take the <see cref="OperationContext"/> the server passed to the
    /// node manager. One session can carry several concurrent HistoryRead requests, and the
    /// context identifies the request, the manager callback and the resumed read. The
    /// dispatcher pins a point to its request and keeps the slot of a resumed read reserved
    /// (Part 4 §7.9) when the session store is the built-in store of a <see cref="Session"/>, or
    /// a wrapper that implements <see cref="IDelegatingSessionContinuationPoints"/> to expose the
    /// built-in store it passes its calls and their context on to. The dispatcher opens those
    /// scopes on the built-in store and still makes every call through the wrapper. Any other
    /// custom store gets no request pinning or slot reservation.
    /// </para>
    /// </remarks>
    public interface ISessionContinuationPoints
    {
        /// <summary>
        /// The number of browse continuation points the session will hold before it starts
        /// dropping the oldest.
        /// </summary>
        int MaxBrowse { get; }

        /// <summary>
        /// Saves a browse continuation point, dropping the oldest when the limit is reached.
        /// </summary>
        /// <param name="continuationPoint">The continuation point.</param>
        void SaveBrowse(ContinuationPoint continuationPoint);

        /// <summary>
        /// Restores and removes an available browse continuation point. The caller must
        /// dispose it or save its next page.
        /// </summary>
        /// <param name="continuationPoint">The identifier the client returned.</param>
        /// <returns>The continuation point, or <c>null</c> when it is not held.</returns>
        ContinuationPoint? RestoreBrowse(ByteString continuationPoint);

        /// <summary>
        /// Saves a history continuation point for the HistoryRead request of an operation,
        /// dropping and disposing the oldest when the limit is reached. Ownership transfers to
        /// the session when this method is called; the implementation disposes the point if it
        /// cannot retain it.
        /// </summary>
        /// <param name="context">The context the server passed to the node manager.</param>
        /// <param name="continuationPoint">The continuation point.</param>
        void SaveHistory(OperationContext context, IHistoryContinuationPoint continuationPoint);

        /// <summary>
        /// Saves and durably mirrors a portable history continuation point for the HistoryRead
        /// request of an operation. Ownership transfers to the session when this method is
        /// called; the implementation disposes the point if persistence fails.
        /// </summary>
        /// <param name="context">The context the server passed to the node manager.</param>
        /// <param name="continuationPoint">The continuation point.</param>
        /// <param name="cancellationToken">The token used to cancel persistence.</param>
        ValueTask SaveHistoryAsync(
            OperationContext context,
            IHistoryContinuationPoint continuationPoint,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Restores and removes an available history continuation point for the HistoryRead
        /// request of an operation. The caller must dispose it or save its next page.
        /// </summary>
        /// <remarks>
        /// Gives the same result as <see cref="RestoreHistoryAsync"/> for every kind of point. The built-in
        /// store claims a portable point from its durable history store and blocks the caller until the store
        /// answers; prefer <see cref="RestoreHistoryAsync"/>.
        /// </remarks>
        /// <param name="context">The context the server passed to the node manager.</param>
        /// <param name="continuationPoint">The identifier the client returned.</param>
        /// <returns>The continuation point, or <c>null</c> when it is not held.</returns>
        IHistoryContinuationPoint? RestoreHistory(OperationContext context, ByteString continuationPoint);

        /// <summary>
        /// Releases and disposes a history continuation point without resuming it.
        /// Portable records are scheduled for durable removal.
        /// </summary>
        bool ReleaseHistory(ByteString continuationPoint);

        /// <summary>
        /// Atomically claims and removes a portable history continuation point for the
        /// HistoryRead request of an operation, transferring ownership to the caller. The caller
        /// must dispose it, save a successor, or save it again when the resumed operation does
        /// not complete.
        /// </summary>
        /// <param name="context">The context the server passed to the node manager.</param>
        /// <param name="continuationPoint">The identifier the client returned.</param>
        /// <param name="cancellationToken">The token used to cancel a portable claim.</param>
        /// <returns>The continuation point, or <c>null</c> when it is not held.</returns>
        ValueTask<IHistoryContinuationPoint?> RestoreHistoryAsync(
            OperationContext context,
            ByteString continuationPoint,
            CancellationToken cancellationToken = default);
    }
}
