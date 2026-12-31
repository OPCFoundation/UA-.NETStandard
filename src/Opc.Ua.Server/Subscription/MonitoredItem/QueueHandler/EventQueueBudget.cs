// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The memory that the queued events of a subscription, or of all subscriptions of the
    /// server, may hold.
    /// </summary>
    /// <remarks>
    /// Budgets are nested: the budget of a subscription draws from the budget of the server in
    /// blocks of <see cref="kParentBlock"/>, and an item draws from the budget of its
    /// subscription through an <see cref="EventQueueLease"/>. Queueing an event therefore
    /// usually touches only the lease, which the item lock protects, and the counter shared by
    /// the whole server changes only once per block.
    /// </remarks>
    internal sealed class EventQueueBudget
    {
        /// <summary>
        /// Creates a budget.
        /// </summary>
        /// <param name="limit">The number of bytes that can be reserved; zero or less for no limit.</param>
        /// <param name="parent">The budget this one draws from, if any.</param>
        /// <param name="guaranteed">
        /// The number of bytes available without drawing from <paramref name="parent"/>, so that
        /// other subscriptions cannot take all the memory from this one.
        /// </param>
        public EventQueueBudget(long limit, EventQueueBudget? parent = null, long guaranteed = 0)
        {
            m_limit = limit > 0 ? limit : long.MaxValue;
            m_parent = parent;
            m_guaranteed = guaranteed;
            m_covered = parent != null ? guaranteed : long.MaxValue;
        }

        /// <summary>
        /// The number of bytes reserved.
        /// </summary>
        public long Reserved => Volatile.Read(ref m_reserved);

        /// <summary>
        /// Whether more than half of the budget is reserved. Leases then hold no more than
        /// their queued events need, so spare reservations never take more than half of it.
        /// </summary>
        public bool IsUnderPressure =>
            Volatile.Read(ref m_reserved) > m_limit / 2 || m_parent?.IsUnderPressure == true;

        /// <summary>
        /// Whether the budget could hold <paramref name="bytes"/> if nothing else were reserved.
        /// </summary>
        /// <param name="bytes">The number of bytes.</param>
        public bool CanHold(long bytes)
        {
            return bytes <= m_limit && m_parent?.CanHold(bytes - m_guaranteed) != false;
        }

        /// <summary>
        /// Reserves memory.
        /// </summary>
        /// <param name="bytes">The number of bytes to reserve.</param>
        /// <returns>False when the budget is exhausted; nothing is reserved then.</returns>
        public bool TryReserve(long bytes)
        {
            long reserved = Interlocked.Add(ref m_reserved, bytes);
            if (reserved <= m_limit && (reserved <= Volatile.Read(ref m_covered) || Cover()))
            {
                return true;
            }
            Interlocked.Add(ref m_reserved, -bytes);
            return false;
        }

        /// <summary>
        /// Returns reserved memory.
        /// </summary>
        /// <param name="bytes">The number of bytes to return.</param>
        public void Release(long bytes)
        {
            long reserved = Interlocked.Add(ref m_reserved, -bytes);
            if (m_parent != null &&
                Volatile.Read(ref m_covered) - Math.Max(reserved, m_guaranteed) >=
                    (reserved <= m_guaranteed ? 1 : 2 * kParentBlock))
            {
                ReturnSpareBlocks();
            }
            if (Volatile.Read(ref m_exhaustionReported) != 0 && !IsUnderPressure)
            {
                Volatile.Write(ref m_exhaustionReported, 0);
            }
        }

        /// <summary>
        /// Whether the caller reports that the budget is exhausted: true once until less than
        /// half of the budget is reserved again.
        /// </summary>
        public bool TryBeginExhaustionReport()
        {
            return Interlocked.Exchange(ref m_exhaustionReported, 1) == 0;
        }

        /// <summary>
        /// Returns everything drawn from the parent budget; later reservations fail.
        /// </summary>
        public void Close()
        {
            if (m_parent == null)
            {
                return;
            }
            lock (m_lock)
            {
                if (!m_closed)
                {
                    m_closed = true;
                    long drawn = m_covered - m_guaranteed;
                    Volatile.Write(ref m_covered, 0);
                    if (drawn > 0)
                    {
                        m_parent.Release(drawn);
                    }
                }
            }
        }

        /// <summary>
        /// Draws enough from the parent budget to cover everything reserved: whole blocks, or
        /// less when the parent has no room for them.
        /// </summary>
        private bool Cover()
        {
            lock (m_lock)
            {
                if (m_closed)
                {
                    return false;
                }
                long missing = Volatile.Read(ref m_reserved) - m_covered;
                if (missing <= 0)
                {
                    return true;
                }
                long drawn = (missing + kParentBlock - 1) / kParentBlock * kParentBlock;
                while (!m_parent!.TryReserve(drawn))
                {
                    if (drawn == missing)
                    {
                        return false;
                    }
                    drawn = Math.Max(drawn / 2, missing);
                }
                Volatile.Write(ref m_covered, m_covered + drawn);
                return true;
            }
        }

        private void ReturnSpareBlocks()
        {
            lock (m_lock)
            {
                if (m_closed)
                {
                    return;
                }

                // keeps one spare block, so that a queue that drains and fills does not
                // draw from the parent every time. A subscription that fits in its guaranteed
                // part keeps none: it may stay idle and would hold it from the others.
                long reserved = Volatile.Read(ref m_reserved);
                long spare = m_covered -
                    Math.Max(reserved, m_guaranteed) -
                    (reserved <= m_guaranteed ? 0 : kParentBlock);
                if (spare <= 0)
                {
                    return;
                }
                ReturningSpareBlocks?.Invoke();

                // TryReserve does not take the lock: it adds to m_reserved, then reads
                // m_covered. Lowering m_covered before m_reserved is read again means that a
                // concurrent reservation either sees the lower value and waits in Cover, or is
                // seen here and keeps its blocks. Both sides need the full fence.
                long lowered = m_covered - spare;
                Interlocked.Exchange(ref m_covered, lowered);
                long missing = Interlocked.Read(ref m_reserved) - lowered;
                if (missing > 0)
                {
                    long kept = Math.Min(spare, (missing + kParentBlock - 1) / kParentBlock * kParentBlock);
                    Volatile.Write(ref m_covered, lowered + kept);
                    spare -= kept;
                }
                if (spare > 0)
                {
                    m_parent!.Release(spare);
                }
            }
        }

        /// <summary>
        /// Invoked after the memory to return was calculated. Lets a test reserve
        /// memory at that point.
        /// </summary>
        internal Action? ReturningSpareBlocks { get; set; }

        /// <summary>
        /// The number of bytes drawn from the parent budget at once.
        /// </summary>
        internal const long kParentBlock = 256 * 1024;

        private readonly Lock m_lock = new();
        private readonly long m_limit;
        private readonly EventQueueBudget? m_parent;
        private readonly long m_guaranteed;
        private long m_reserved;
        private long m_covered;
        private int m_exhaustionReported;
        private bool m_closed;
    }
}
