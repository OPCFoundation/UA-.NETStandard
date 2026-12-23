// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// The session and the authorization that queued notifications belong to.
    /// </summary>
    /// <remarks>
    /// A subscription keeps the epoch of its retained messages and a monitored item that of its
    /// queue, each under its own lock. The owner discards what it holds when
    /// <see cref="IsReplacedBy"/> says so, and only then stores the new epoch.
    /// </remarks>
    internal readonly struct NotificationEpoch
    {
        /// <summary>
        /// Creates the epoch of an authorization that was captured before.
        /// </summary>
        public NotificationEpoch(ISession? session, NotificationAuthorization? authorization)
        {
            m_session = session;
            m_authorization = authorization;
        }

        /// <summary>
        /// Captures the current epoch of a session.
        /// </summary>
        public static NotificationEpoch Capture(ISession session)
        {
            return new NotificationEpoch(session, NotificationAuthorization.Capture(session));
        }

        /// <summary>
        /// Whether the epoch belongs to a session whose authorization has changed since.
        /// </summary>
        public bool IsStale => m_session != null &&
            !NotificationAuthorization.IsCurrent(m_session, m_authorization);

        /// <summary>
        /// Whether notifications of this epoch must not be sent in the next one. An
        /// equivalent authorization of the same or another session keeps them.
        /// </summary>
        public bool IsReplacedBy(in NotificationEpoch next)
        {
            if (m_session == null || ReferenceEquals(m_authorization, next.m_authorization))
            {
                return false;
            }
            return m_authorization == null ||
                next.m_authorization == null ||
                !m_authorization.IsEquivalentTo(
                    next.m_authorization,
                    sameSession: ReferenceEquals(m_session, next.m_session));
        }

        private readonly ISession? m_session;
        private readonly NotificationAuthorization? m_authorization;
    }
}
