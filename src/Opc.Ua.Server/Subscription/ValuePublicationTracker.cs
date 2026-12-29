// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The observations of a subscription that wait until the notification of a value was
    /// published or the subscription ends.
    /// </summary>
    /// <remarks>
    /// The sets are lock-free: a monitored item registers under its own lock, where the
    /// subscription lock must not be taken, and a waiter unregisters without any lock.
    /// <see cref="Track"/> and <see cref="AssignMessage"/> are called under the subscription
    /// lock, which guards the ordinal.
    /// </remarks>
    internal sealed class ValuePublicationTracker
    {
        /// <summary>
        /// Adds an observation.
        /// </summary>
        public void Register(MonitoredValuePublication publication)
        {
            m_publications.TryAdd(publication, 0);
        }

        /// <summary>
        /// Removes all references retained for a completed, failed, timed out, or cancelled waiter.
        /// </summary>
        public void Unregister(MonitoredValuePublication publication)
        {
            m_publications.TryRemove(publication, out _);
            m_tracked.TryRemove(publication, out _);
        }

        /// <summary>
        /// Associates an observation with the newest notification of the publish queue by its
        /// position in the publish pass, never by the potentially duplicated client handle.
        /// </summary>
        /// <param name="publication">The observation.</param>
        /// <param name="queuedCount">The notifications in the queue, the newest included.</param>
        public void Track(MonitoredValuePublication publication, int queuedCount)
        {
            publication.NotificationOrdinal = m_nextOrdinal + queuedCount - 1;
            m_tracked.TryAdd(publication, 0);
        }

        /// <summary>
        /// Notes that data changes were taken out of the publish queue and assigns the
        /// observations tracked among them to their message.
        /// </summary>
        /// <param name="message">The message, or <c>null</c> when the data changes were dropped.</param>
        /// <param name="count">The number of data changes.</param>
        /// <param name="optionalIndices">The payloads eligible for omission, excluding tracked samples.</param>
        public void AssignMessage(NotificationMessage? message, int count, List<int>? optionalIndices = null)
        {
            long first = m_nextOrdinal;
            m_nextOrdinal += count;
            if (message == null || m_tracked.IsEmpty)
            {
                return;
            }
            foreach (MonitoredValuePublication publication in m_tracked.Keys)
            {
                if (publication.NotificationOrdinal >= first &&
                    publication.NotificationOrdinal < m_nextOrdinal)
                {
                    publication.Message = message;
                    optionalIndices?.Remove((int)(publication.NotificationOrdinal - first));
                }
            }
        }

        /// <summary>
        /// Observes only the message selected for a constructed Publish response, not its prebatched successors.
        /// </summary>
        public void Complete(NotificationMessage message)
        {
            if (m_tracked.IsEmpty)
            {
                return;
            }
            foreach (MonitoredValuePublication publication in m_tracked.Keys)
            {
                if (ReferenceEquals(publication.Message, message) &&
                    m_tracked.TryRemove(publication, out _))
                {
                    publication.Complete(published: true);
                }
            }
        }

        /// <summary>
        /// Ends all observations because the subscription ends or changes its owner.
        /// </summary>
        /// <param name="failure">The error to report, or good when the value was just not published.</param>
        public void End(StatusCode failure = default)
        {
            foreach (MonitoredValuePublication publication in m_publications.Keys)
            {
                if (StatusCode.IsBad(failure))
                {
                    publication.Fail(failure);
                }
                else
                {
                    publication.Complete(published: false);
                }
            }
        }

        /// <summary>Observations waiting for either publication or subscriber teardown.</summary>
        private readonly ConcurrentDictionary<MonitoredValuePublication, byte> m_publications = new();

        /// <summary>Observations whose final notification is queued for, or already in, a message.</summary>
        private readonly ConcurrentDictionary<MonitoredValuePublication, byte> m_tracked = new();

        /// <summary>
        /// Ordinal of the next data change taken out of the publish queue. It only grows, so
        /// the ordinal of a queued notification is unique for the subscription.
        /// </summary>
        private long m_nextOrdinal;
    }
}
