// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;

namespace Opc.Ua.Client.Historian
{
    /// <summary>
    /// Options for <see cref="HistoryClient"/>.
    /// </summary>
    public sealed record HistoryClientOptions
    {
        /// <summary>
        /// Default maximum values per HistoryRead request. The framework
        /// passes this through as <c>NumValuesPerNode</c> when the caller
        /// does not override it. Zero means "let the server decide".
        /// </summary>
        public uint DefaultMaxValuesPerNode { get; init; }

        /// <summary>
        /// Maximum decoded values or events accepted in one server response.
        /// Zero preserves the unbounded legacy behavior. This bounds client-side page copies and yields,
        /// not the transport decoder; configure message and array quotas separately.
        /// </summary>
        public int MaxDecodedPageItems { get; init; }

        /// <summary>
        /// Captures a managed session generation for each history enumeration and its continuation cleanup.
        /// The default preserves legacy behavior. For a policy decision that precedes the enumeration,
        /// construct this client with <see cref="SessionRequestContext.Session"/> captured before that decision.
        /// </summary>
        public bool BindSessionGeneration { get; init; }

        /// <summary>
        /// Default timestamps mode for reads.
        /// </summary>
        public TimestampsToReturn DefaultTimestampsToReturn { get; init; }
            = TimestampsToReturn.Source;

        /// <summary>
        /// Maximum number of HistoryRead pages followed by one async enumeration.
        /// Zero means unlimited.
        /// </summary>
        public uint MaxPagesPerRead { get; init; } = 100_000;

        /// <summary>
        /// Maximum elapsed time spent following HistoryRead continuation points.
        /// Zero means unlimited.
        /// </summary>
        public TimeSpan MaxReadDuration { get; init; }

        /// <summary>
        /// Upper bound for releasing the live continuation point of an
        /// enumeration that ends early (the caller stops enumerating, the
        /// read fails or is cancelled). Zero, the default, means the release
        /// is bounded only by the operation timeout of the session.
        /// </summary>
        /// <remarks>
        /// The release does not use the token of the enumeration, which is
        /// usually already cancelled when the enumeration ends early.
        /// </remarks>
        public TimeSpan ContinuationPointReleaseTimeout { get; init; }

        /// <summary>
        /// Optional token that cancels the release of a live continuation
        /// point, for example the shutdown token of the application. By
        /// default a release cannot be cancelled.
        /// </summary>
        public CancellationToken ContinuationPointReleaseToken { get; init; }

        /// <summary>
        /// Called once for every attempt to release the live continuation
        /// point of an enumeration that ends early, with the node and the
        /// outcome: Good, the status of the node or the service,
        /// <see cref="StatusCodes.BadTimeout"/> when the
        /// <see cref="ContinuationPointReleaseTimeout"/> elapsed, or
        /// <see cref="StatusCodes.BadRequestCancelledByClient"/> when the
        /// <see cref="ContinuationPointReleaseToken"/> was cancelled. A bad
        /// outcome means the server may still hold the continuation point
        /// until the session closes.
        /// </summary>
        /// <remarks>
        /// The callback runs while the enumeration is disposed, but not necessarily on
        /// the thread that disposes it: after the release request completes it can run on
        /// a thread-pool thread. Marshal thread-affine work (for example UI updates)
        /// yourself, and return quickly. An exception the callback throws is logged and
        /// ignored, so it never replaces the exception of the enumeration.
        /// </remarks>
        public Action<NodeId, ServiceResult>? ContinuationPointReleased { get; init; }
    }
}
