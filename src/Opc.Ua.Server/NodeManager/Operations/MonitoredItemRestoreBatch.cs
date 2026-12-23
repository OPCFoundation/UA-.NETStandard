// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The storage behind the <see cref="MonitoredItemRestoreOperation"/>s of one restored
    /// subscription. Owners that run concurrently write distinct indices only.
    /// </summary>
    internal sealed class MonitoredItemRestoreBatch
    {
        /// <summary>
        /// Creates the storage of one restore.
        /// </summary>
        /// <param name="storedItems">The persisted items.</param>
        /// <param name="monitoredItems">The restored items, by index of the persisted item.</param>
        public MonitoredItemRestoreBatch(
            IList<IStoredMonitoredItem> storedItems,
            IList<IMonitoredItem> monitoredItems)
        {
            StoredItems = storedItems;
            MonitoredItems = monitoredItems;
            Handles = new NodeHandle?[storedItems.Count];
            Errors = new ServiceResult?[storedItems.Count];
            HasOutcome = new bool[storedItems.Count];
        }

        /// <summary>
        /// The persisted items.
        /// </summary>
        public IList<IStoredMonitoredItem> StoredItems { get; }

        /// <summary>
        /// The restored items, by index of the persisted item.
        /// </summary>
        public IList<IMonitoredItem> MonitoredItems { get; }

        /// <summary>
        /// The handles of the routed items.
        /// </summary>
        public NodeHandle?[] Handles { get; }

        /// <summary>
        /// The reasons of the dropped items.
        /// </summary>
        public ServiceResult?[] Errors { get; }

        /// <summary>
        /// Whether the owner restored or dropped the item.
        /// </summary>
        public bool[] HasOutcome { get; }
    }
}
