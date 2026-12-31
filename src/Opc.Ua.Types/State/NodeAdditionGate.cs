// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Opc.Ua
{
    /// <summary>
    /// Admits concurrent additions until a removal reserves the node or address space.
    /// Neither side waits for the other: a callback may itself request the opposite operation.
    /// </summary>
    internal struct NodeAdditionGate
    {
        /// <summary>
        /// Admits an addition unless removal has already started.
        /// </summary>
        internal bool TryEnter()
        {
            int count = Volatile.Read(ref m_active);
            while (count >= 0)
            {
                int observed = Interlocked.CompareExchange(ref m_active, checked(count + 1), count);
                if (observed == count)
                {
                    return true;
                }
                count = observed;
            }
            return false;
        }

        /// <summary>
        /// Finishes one admitted addition.
        /// </summary>
        internal void Exit()
        {
            Interlocked.Decrement(ref m_active);
        }

        /// <summary>
        /// Reserves removal only when no addition or other removal is in progress.
        /// </summary>
        internal bool TryClose()
        {
            return Interlocked.CompareExchange(ref m_active, -1, 0) == 0;
        }

        /// <summary>
        /// Admits additions again after removal or a failed reservation.
        /// </summary>
        internal void Reopen()
        {
            Volatile.Write(ref m_active, 0);
        }

        private int m_active;
    }
}
