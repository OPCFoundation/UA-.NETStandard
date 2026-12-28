// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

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
        /// Whether the connection may have been lost.
        /// </summary>
        public bool IsLost => m_isLost;

        /// <summary>
        /// Marks the connection as lost. It never becomes valid again.
        /// </summary>
        public void Lose()
        {
            m_isLost = true;
        }

        private volatile bool m_isLost;
    }
}
