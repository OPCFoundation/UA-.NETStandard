// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Server;

namespace MemoryBuffer
{
    /// <summary>
    /// Connects the value items on the tags of a buffer to the scan of the buffer.
    /// </summary>
    internal sealed class MemoryBufferMonitoringObserver : NodeManagerObserver
    {
        /// <summary>
        /// Connects a new value item on a tag to the buffer scan.
        /// </summary>
        /// <remarks>
        /// Also runs for items restored after a restart. A push item gets no
        /// initial value from the stack, so the current value is queued here;
        /// a restored item gets one too, since it resumes with fresh data.
        /// </remarks>
        public override void OnMonitoredItemCreated(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            if (TryGetTag(handle, monitoredItem, out MemoryBufferState? buffer, out uint offset))
            {
                // read first: a failed read must leave nothing registered
                // with the scan, since a failed create does not delete.
                DataValue initialValue = buffer!.ReadDataValue(offset);
                buffer.AddMonitoredItem(monitoredItem, offset);
                monitoredItem.QueueValue(initialValue, null);
            }
        }

        /// <summary>
        /// Disconnects a deleted value item from the buffer scan.
        /// </summary>
        public override ValueTask OnMonitoredItemDeletedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            Disconnect(handle, monitoredItem);
            return default;
        }

        /// <summary>
        /// Connects a value item that moved to this manager to the buffer scan.
        /// </summary>
        public override ValueTask OnMonitoredItemAttachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            if (monitoredItem.DataChangeItem is { } dataItem &&
                TryGetTag(handle, dataItem, out MemoryBufferState? buffer, out uint offset))
            {
                buffer!.AddMonitoredItem(dataItem, offset);
            }
            return default;
        }

        /// <summary>
        /// Disconnects a value item that left this manager from the buffer scan.
        /// </summary>
        public override ValueTask OnMonitoredItemDetachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            if (monitoredItem.DataChangeItem is { } dataItem)
            {
                Disconnect(handle, dataItem);
            }
            return default;
        }

        /// <summary>
        /// Provides an immediate update when a value item on a tag is enabled again.
        /// </summary>
        public override ValueTask OnMonitoringModeChangedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode,
            CancellationToken cancellationToken)
        {
            if (previousMode == MonitoringMode.Disabled &&
                monitoringMode != MonitoringMode.Disabled &&
                TryGetTag(handle, monitoredItem, out MemoryBufferState? buffer, out uint offset))
            {
                monitoredItem.QueueValue(buffer!.ReadDataValue(offset), null);
            }
            return default;
        }

        private static void Disconnect(NodeHandle handle, ISampledDataChangeMonitoredItem monitoredItem)
        {
            if (TryGetTag(handle, monitoredItem, out MemoryBufferState? buffer, out uint offset))
            {
                buffer!.RemoveMonitoredItem(monitoredItem, offset);
            }
        }

        /// <summary>
        /// Gets the buffer and offset behind a value item on a tag.
        /// </summary>
        private static bool TryGetTag(
            NodeHandle? handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            out MemoryBufferState? buffer,
            out uint offset)
        {
            if (monitoredItem.AttributeId == Attributes.Value &&
                handle?.Node is MemoryTagState { Parent: MemoryBufferState parent } tag)
            {
                buffer = parent;
                offset = tag.Offset;
                return true;
            }

            buffer = null;
            offset = 0;
            return false;
        }
    }
}
