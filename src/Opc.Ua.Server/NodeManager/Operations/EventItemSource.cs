// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// The source an event monitored item of one notifier had when an operation was routed. The
    /// callback of a node manager, or a change of the node managers, can replace it before the
    /// operation reaches its owner.
    /// </summary>
    /// <param name="Owner">The node manager of the notifier, or <c>null</c> when the item has no source.</param>
    /// <param name="Handle">The handle of the notifier.</param>
    /// <param name="Revision">The revision of the source binding of the item.</param>
    internal readonly record struct EventItemSource(IAsyncNodeManager? Owner, NodeHandle? Handle, long Revision)
    {
        /// <summary>
        /// Captures the source an item has now.
        /// </summary>
        public static EventItemSource Capture(IEventMonitoredItem monitoredItem)
        {
            // read first: a source that is bound after it makes the capture outdated.
            long revision = GetRevision(monitoredItem);
            return new EventItemSource(monitoredItem.NodeManager, monitoredItem.ManagerHandle, revision);
        }

        /// <summary>
        /// Whether the item still has this source.
        /// </summary>
        public bool IsCurrent(IEventMonitoredItem monitoredItem)
        {
            return ReferenceEquals(monitoredItem.NodeManager, Owner) &&
                ReferenceEquals(monitoredItem.ManagerHandle, Handle) &&
                GetRevision(monitoredItem) == Revision;
        }

        /// <summary>
        /// Gets the revision of the source of an item; an item of another implementation has none.
        /// </summary>
        private static long GetRevision(IEventMonitoredItem monitoredItem)
        {
            return MonitoredItemBinding.Find(monitoredItem)?.SourceRevision ?? 0;
        }
    }
}
