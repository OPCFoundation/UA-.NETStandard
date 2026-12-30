// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;

namespace Opc.Ua
{
    /// <summary>
    /// Stands for the time a channel is connected to the same Server without interruption. A
    /// version of the Server's tables is only used on the connection it was read on: a Server
    /// that starts again could use the same version for other tables.
    /// </summary>
    internal sealed class SessionlessInvokeConnection
    {
        /// <summary>
        /// Creates the token for a connection.
        /// </summary>
        /// <param name="isCurrent">Tells whether the channel still has the connection. <c>null</c> if
        /// only <see cref="Lose"/> ends it.</param>
        public SessionlessInvokeConnection(Func<bool>? isCurrent = null)
        {
            m_isCurrent = isCurrent;
        }

        /// <summary>
        /// Whether the connection may have been lost.
        /// </summary>
        public bool IsLost => m_isLost || m_isCurrent?.Invoke() == false;

        /// <summary>
        /// Marks the connection as lost. It never becomes valid again.
        /// </summary>
        public void Lose()
        {
            m_isLost = true;
        }

        /// <summary>
        /// Marks a connection as lost and puts another one in its place. In this order, so that
        /// nobody can use the old one as valid when another call has replaced it.
        /// </summary>
        /// <param name="connection">The connection.</param>
        /// <param name="isCurrent">Tells whether the channel still has the new connection.</param>
        public static void Replace(ref SessionlessInvokeConnection connection, Func<bool>? isCurrent = null)
        {
            var replacement = new SessionlessInvokeConnection(isCurrent);
            SessionlessInvokeConnection current = Volatile.Read(ref connection);
            while (true)
            {
                current.Lose();
                SessionlessInvokeConnection seen = Interlocked.CompareExchange(
                    ref connection, replacement, current);
                if (ReferenceEquals(seen, current))
                {
                    return;
                }
                // another call replaced it meanwhile, maybe before this loss
                current = seen;
            }
        }

        private readonly Func<bool>? m_isCurrent;
        private volatile bool m_isLost;
    }
}
