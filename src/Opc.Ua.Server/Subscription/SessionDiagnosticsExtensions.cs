// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Updates of the session diagnostics that the subscription services share.
    /// </summary>
    internal static class SessionDiagnosticsExtensions
    {
        /// <summary>
        /// Changes the current monitored item count of a session, not below zero.
        /// </summary>
        /// <param name="diagnostics">The session diagnostics.</param>
        /// <param name="change">The number of items added, negative for removed ones.</param>
        public static void AddCurrentMonitoredItems(this SessionDiagnosticsDataType diagnostics, int change)
        {
            long count = diagnostics.CurrentMonitoredItemsCount + (long)change;
            diagnostics.CurrentMonitoredItemsCount = count > 0 ? (uint)count : 0;
        }
    }
}
