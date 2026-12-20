// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Reads the runtime identity state of a session that the caller holds through its
    /// <see cref="ISession"/> view.
    /// </summary>
    /// <remarks>
    /// A session that no <see cref="SessionManager"/> created has no runtime state: its identity
    /// is never re-evaluated, so it never counts as stale and has generation zero. The checks that
    /// authorize such a session (notification authorization, sampled reads) fail closed on their
    /// own.
    /// </remarks>
    internal static class SessionRuntimeState
    {
        /// <summary>
        /// Whether the session's effective identity must be re-evaluated before it is used.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <returns>True when the identity of a session the server created is stale.</returns>
        public static bool HasStaleIdentity(this ISession session)
        {
            return Session.Resolve(session) is { IsIdentityStale: true };
        }

        /// <summary>
        /// The identity refresh generation of the session, or zero for a session the server did
        /// not create.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <returns>The current identity refresh generation.</returns>
        public static long GetIdentityGeneration(this ISession session)
        {
            return Session.Resolve(session)?.CaptureIdentityRefreshSnapshot().Generation ?? 0;
        }
    }
}
