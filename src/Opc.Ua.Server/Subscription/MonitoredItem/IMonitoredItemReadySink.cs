// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Receives the ready signals of the monitored items of a subscription.
    /// </summary>
    /// <remarks>
    /// A monitored item with <see cref="IMonitoredItem.IsReadySignaling"/> acquires its ready
    /// signal when it gains pending notifications and calls <see cref="OnMonitoredItemReady"/>
    /// only when the acquisition succeeded, so the subscription hears about it once. The
    /// subscription keeps the signal while it tracks the item and releases it when it stops
    /// tracking it, then checks <see cref="IMonitoredItem.HasPendingNotifications"/> again.
    /// Items that do not signal are found by scanning all items of the subscription.
    /// </remarks>
    internal interface IMonitoredItemReadySink
    {
        /// <summary>
        /// Called by a monitored item that acquired its ready signal. Called while the item
        /// holds its own lock, so the sink must not take locks that are held while calling
        /// into monitored items.
        /// </summary>
        /// <param name="monitoredItem">The item that has something to report.</param>
        /// <param name="monitoredItemId">The id of the item, so the subscription can look
        /// it up without reading the item.</param>
        /// <param name="readyToReport">Whether the item was ready to report (REPORTING, with
        /// a value or a resend due now) when it signalled; <c>false</c> when the
        /// subscription has to check the item itself.</param>
        void OnMonitoredItemReady(IMonitoredItem monitoredItem, uint monitoredItemId, bool readyToReport);

        /// <summary>
        /// Called by a monitored item after a change outside of a publish that can take
        /// back a ready-to-report flag it signalled earlier (cleared notifications on an
        /// identity change, a rolled-back resend, a new sampling interval, monitoring mode,
        /// queue or filter). Called while the item holds its own lock.
        /// </summary>
        void OnMonitoredItemReadinessInvalidated();
    }
}
