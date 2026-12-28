// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server-wide and per-subscription monitored item limits, and the room that running
    /// CreateMonitoredItems calls have reserved within them.
    /// </summary>
    /// <remarks>
    /// Locking: <c>m_lock</c> guards the reservations. <see cref="Reserve"/> reads the item
    /// counts of the subscriptions under it, and each count takes the lock of its subscription,
    /// one at a time. The order is <c>m_lock</c> -> Subscription.m_lock, so the quota must not
    /// be entered under a subscription lock. No other lock is taken under it.
    /// </remarks>
    internal sealed class MonitoredItemQuota
    {
        /// <summary>
        /// Creates the quota.
        /// </summary>
        /// <param name="maxPerSubscription">The limit of a subscription, or 0 for none.</param>
        /// <param name="maxTotal">The limit of the server, or 0 for none.</param>
        /// <param name="monitoredItemCount">Counts the monitored items of all subscriptions.</param>
        public MonitoredItemQuota(int maxPerSubscription, int maxTotal, Func<long> monitoredItemCount)
        {
            m_maxPerSubscription = maxPerSubscription;
            m_maxTotal = maxTotal;
            m_monitoredItemCount = monitoredItemCount;
        }

        /// <summary>
        /// Reserves room for up to <paramref name="requested"/> new monitored items within
        /// the configured server-wide and per-subscription limits. Returns <c>null</c> when
        /// no limit is configured; otherwise the reservation holds how many items may be
        /// created and must be released with <see cref="Release"/>.
        /// </summary>
        /// <remarks>
        /// The subscription records each item it adds in <paramref name="added"/> in the
        /// same step that makes the item part of <see cref="ISubscription.MonitoredItemCount"/>,
        /// so an in-flight reservation only counts the items that are not yet added and a
        /// concurrent create does not count the same item twice.
        /// </remarks>
        public Reservation? Reserve(ISubscription subscription, int requested, MonitoredItemCountChange added)
        {
            if (m_maxPerSubscription <= 0 && m_maxTotal <= 0)
            {
                return null;
            }

            lock (m_lock)
            {
                // read the outstanding reservations before the item counts: an item added
                // in between is then counted twice for a moment, never not at all.
                long outstandingForSubscription = 0;
                long outstandingTotal = 0;
                foreach (Reservation active in m_reservations)
                {
                    int outstanding = active.Outstanding;
                    outstandingTotal += outstanding;
                    if (active.SubscriptionId == subscription.Id)
                    {
                        outstandingForSubscription += outstanding;
                    }
                }

                int allowed = requested;
                if (m_maxPerSubscription > 0)
                {
                    long inUse = subscription.MonitoredItemCount + outstandingForSubscription;
                    allowed = (int)Math.Max(0, Math.Min(allowed, m_maxPerSubscription - inUse));
                }

                if (m_maxTotal > 0)
                {
                    long inUse = outstandingTotal + m_monitoredItemCount();
                    allowed = (int)Math.Max(0, Math.Min(allowed, m_maxTotal - inUse));
                }

                var reservation = new Reservation(subscription.Id, allowed, added);
                m_reservations.Add(reservation);
                return reservation;
            }
        }

        /// <summary>
        /// Releases a reservation made by <see cref="Reserve"/>.
        /// </summary>
        public void Release(Reservation? reservation)
        {
            if (reservation == null)
            {
                return;
            }

            lock (m_lock)
            {
                m_reservations.Remove(reservation);
            }
        }

        /// <summary>
        /// Room reserved for the monitored items of one CreateMonitoredItems call.
        /// </summary>
        internal sealed class Reservation
        {
            public Reservation(uint subscriptionId, int reserved, MonitoredItemCountChange added)
            {
                SubscriptionId = subscriptionId;
                Reserved = reserved;
                m_added = added;
            }

            /// <summary>
            /// The subscription the items are created in.
            /// </summary>
            public uint SubscriptionId { get; }

            /// <summary>
            /// The number of items that may be created.
            /// </summary>
            public int Reserved { get; }

            /// <summary>
            /// The reserved items that are not yet part of the subscription.
            /// </summary>
            public int Outstanding => Math.Max(0, Reserved - m_added.Count);

            private readonly MonitoredItemCountChange m_added;
        }

        private readonly Lock m_lock = new();
        private readonly HashSet<Reservation> m_reservations = [];
        private readonly int m_maxPerSubscription;
        private readonly int m_maxTotal;
        private readonly Func<long> m_monitoredItemCount;
    }
}
