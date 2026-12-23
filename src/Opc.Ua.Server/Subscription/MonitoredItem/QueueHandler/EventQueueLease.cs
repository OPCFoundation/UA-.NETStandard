// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The part of an <see cref="EventQueueBudget"/> held by the event queue of one monitored item.
    /// </summary>
    /// <remarks>
    /// Not thread safe: the lock of the monitored item protects it like the queue. The lease
    /// reserves ahead while the budget has room, so most events only change its own counters.
    /// </remarks>
    internal sealed class EventQueueLease
    {
        /// <summary>
        /// Creates the lease of a queue.
        /// </summary>
        /// <param name="budget">The budget to reserve from.</param>
        public EventQueueLease(EventQueueBudget budget)
        {
            Budget = budget;
        }

        /// <summary>
        /// The budget the lease reserves from.
        /// </summary>
        public EventQueueBudget Budget { get; }

        /// <summary>
        /// The number of bytes charged for the queued events.
        /// </summary>
        public long Used { get; private set; }

        /// <summary>
        /// The estimated memory held by a queued event.
        /// </summary>
        /// <param name="fieldCount">The number of event fields.</param>
        public static long GetCost(int fieldCount)
        {
            return kEventOverhead + ((long)fieldCount * Unsafe.SizeOf<Variant>());
        }

        /// <summary>
        /// Makes sure that an event can be charged.
        /// </summary>
        /// <param name="cost">The cost of the event.</param>
        /// <returns>False when the budget is exhausted.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryReserve(long cost)
        {
            return Used + cost <= m_reserved || Grow(cost);
        }

        /// <summary>
        /// Charges an event that <see cref="TryReserve"/> made room for.
        /// </summary>
        /// <param name="cost">The cost of the event.</param>
        public void Add(long cost)
        {
            Used += cost;
            if (cost > m_maxCost)
            {
                m_maxCost = cost;
            }
        }

        /// <summary>
        /// Uncharges an event that left the queue.
        /// </summary>
        /// <param name="cost">The cost of the event.</param>
        public void Remove(long cost)
        {
            Used = Math.Max(0, Used - cost);
        }

        /// <summary>
        /// Charges events that are in the queue already.
        /// </summary>
        /// <param name="count">The number of queued events.</param>
        /// <param name="cost">The estimated cost of one of them.</param>
        /// <returns>False when the budget has no room for them; nothing is charged then.</returns>
        public bool TryAddExisting(int count, long cost)
        {
            long total = count * cost;
            if (!Budget.TryReserve(total))
            {
                return false;
            }
            m_reserved += total;
            Used += total;
            m_maxCost = Math.Max(m_maxCost, cost);
            return true;
        }

        /// <summary>
        /// Uncharges the events removed when the queue was cut to <paramref name="remaining"/>
        /// events. Which events were removed is not known, so the ones that stay are charged
        /// with the highest cost seen.
        /// </summary>
        /// <param name="remaining">The number of events that are still queued.</param>
        public void Truncate(int remaining)
        {
            Used = Math.Min(Used, remaining * m_maxCost);
            Settle(remaining);
        }

        /// <summary>
        /// Returns what the queue does not need any more to the budget. Called once after a
        /// number of events left the queue.
        /// </summary>
        /// <param name="remaining">The number of events that are still queued.</param>
        public void Settle(int remaining)
        {
            if (remaining == 0)
            {
                Used = 0;
                m_maxCost = 0;
            }

            long spare = m_reserved - Used;
            if (spare == 0)
            {
                return;
            }

            long keep = Budget.IsUnderPressure ? 0 : remaining == 0 ? kMinBlock : kMaxBlock;
            if (spare > keep)
            {
                m_reserved -= spare - keep;
                Budget.Release(spare - keep);
            }
        }

        /// <summary>
        /// Returns the whole lease to the budget.
        /// </summary>
        public void ReleaseAll()
        {
            long reserved = m_reserved;
            Used = 0;
            m_reserved = 0;
            m_maxCost = 0;
            if (reserved > 0)
            {
                Budget.Release(reserved);
            }
        }

        private bool Grow(long cost)
        {
            long needed = Used + cost - m_reserved;
            if (!Budget.IsUnderPressure)
            {
                // doubles the lease, so a queue that fills up reserves only a few times.
                long block = Math.Max(needed, Math.Min(Math.Max(m_reserved, kMinBlock), kMaxBlock));
                if (Budget.TryReserve(block))
                {
                    m_reserved += block;
                    return true;
                }
            }
            if (Budget.TryReserve(needed))
            {
                m_reserved += needed;
                return true;
            }
            return false;
        }

        /// <summary>
        /// The fixed part of the estimated memory of a queued event: its slot in the queue and
        /// in the index of recent events, the admission stamp, the array header, and a share of
        /// the event instance and of the values it refers to. It covers the measured memory of
        /// the events of a refresh of a single item.
        /// </summary>
        internal const int kEventOverhead = 2560;

        /// <summary>
        /// The smallest reservation, which an empty queue keeps.
        /// </summary>
        internal const long kMinBlock = 4 * 1024;

        /// <summary>
        /// The largest reservation ahead of the queued events.
        /// </summary>
        internal const long kMaxBlock = 64 * 1024;

        private long m_reserved;
        private long m_maxCost;
    }
}
