// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    public partial class Subscription
    {
        /// <summary>
        /// Registers without acquiring the subscription lock while a monitored-item lock is held.
        /// </summary>
        internal bool RegisterValuePublication(MonitoredValuePublication publication, ISession session)
        {
            if (IsValuePublicationSessionUnavailable(session))
            {
                return false;
            }
            if (!ReferenceEquals(Session, session))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState, "The subscription was transferred.");
            }
            m_valuePublications.Register(publication);

            // Teardown may have taken its snapshot before this registration was visible.
            if (IsValuePublicationSessionUnavailable(session))
            {
                publication.Complete(published: false);
            }
            else if (!ReferenceEquals(Session, session))
            {
                publication.Fail(StatusCodes.BadInvalidState);
            }
            return true;
        }

        /// <summary>
        /// Associates the notification just added to <paramref name="notifications"/> by its
        /// position in the publish pass, never by the potentially duplicated client handle.
        /// Called by the monitored item under the subscription lock while it publishes.
        /// </summary>
        internal bool TrackValuePublication(
            MonitoredValuePublication publication,
            Queue<MonitoredItemNotification> notifications)
        {
            // only the queue of the publish pass ends up in a message of this subscription.
            if (!ReferenceEquals(notifications, m_publishDataChanges))
            {
                return false;
            }
            m_valuePublications.Track(publication, notifications.Count);
            return true;
        }

        /// <summary>
        /// Removes all references retained for a completed, failed, timed out, or cancelled waiter.
        /// </summary>
        internal void UnregisterValuePublication(MonitoredValuePublication publication)
        {
            m_valuePublications.Unregister(publication);
        }

        private bool IsValuePublicationSessionUnavailable(ISession session)
        {
            return IsDeleted || Volatile.Read(ref m_expired) || Session == null || session.IsClosing;
        }

        /// <summary>
        /// Observes only the message selected for a constructed Publish response, not its prebatched successors.
        /// </summary>
        internal void CompleteValuePublications(NotificationMessage message)
        {
            m_valuePublications.Complete(message);
        }

        private readonly ValuePublicationTracker m_valuePublications = new();
    }
}
