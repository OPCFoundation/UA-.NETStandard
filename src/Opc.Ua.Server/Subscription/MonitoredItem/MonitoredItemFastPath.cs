// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The queue entry points of the server's own monitored items.
    /// </summary>
    /// <remarks>
    /// The server's own items check the session, the notification authorization and the
    /// source generation under their lock before they queue a value or an event. Those
    /// checks take internal types, which a public interface cannot carry, so the node
    /// managers reach them through the one type test per entry point in this class; any
    /// other implementation of the public interfaces queues through them directly. The
    /// tested types are sealed, so each test is an exact type compare.
    /// </remarks>
    internal static class MonitoredItemFastPath
    {
        /// <summary>
        /// Native items capture the policy when binding the source. Custom implementations
        /// expose the source through the sampled data change interface.
        /// </summary>
        public static bool CanOmitValue(IMonitoredItem item)
        {
            if (item is DataChangeMonitoredItem native)
            {
                return native.OmitValueOnResponseOverflow;
            }
            return (item as ISampledDataChangeMonitoredItem ?? item.DataChangeItem) is
            {
                AttributeId: Attributes.Value,
                ManagerHandle.Node: BaseVariableState { OmitValueOnResponseOverflow: true }
            };
        }

        /// <summary>
        /// Returns the server's own data change item behind <paramref name="item"/>.
        /// </summary>
        public static bool TryGetNative(
            ISampledDataChangeMonitoredItem? item,
            [NotNullWhen(true)] out DataChangeMonitoredItem? native)
        {
            // the one type test of the data change entry point (see the class remarks).
            native = item as DataChangeMonitoredItem;
            return native != null;
        }

        /// <summary>
        /// Returns the server's own event item behind <paramref name="item"/>.
        /// </summary>
        public static bool TryGetNative(
            IEventMonitoredItem? item,
            [NotNullWhen(true)] out EventMonitoredItem? native)
        {
            // the one type test of the event entry point (see the class remarks).
            native = item as EventMonitoredItem;
            return native != null;
        }
    }
}
