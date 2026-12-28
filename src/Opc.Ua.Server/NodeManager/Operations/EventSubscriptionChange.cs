// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The storage of one event subscription change that a node manager receives as an
    /// <see cref="EventSubscriptionOperation"/>.
    /// </summary>
    internal sealed class EventSubscriptionChange
    {
        /// <summary>
        /// Creates the change of one monitored item.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        /// <param name="owner">The node manager that receives the change.</param>
        /// <param name="handle">The notifier, or <c>null</c> for all event sources of the node manager.</param>
        /// <param name="subscriptionId">The subscription that owns the monitored item.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="unsubscribe">Whether to stop reporting the events.</param>
        /// <param name="binding">The logical owner of an all-events change.</param>
        public EventSubscriptionChange(
            int index,
            IAsyncNodeManager owner,
            NodeHandle? handle,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding = null)
        {
            Index = index;
            Owner = owner;
            Handle = handle;
            SubscriptionId = subscriptionId;
            MonitoredItem = monitoredItem;
            Unsubscribe = unsubscribe;
            Binding = binding;
        }

        /// <summary>
        /// Creates the change that subscribes an existing item of one notifier again, at the source
        /// the item has now. The change notices when the item moves to another source.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <returns>The change, or <c>null</c> when the item has no source.</returns>
        public static EventSubscriptionChange? Resubscribe(int index, IEventMonitoredItem monitoredItem)
        {
            // read first: a source that is bound after it makes the change outdated.
            long sourceRevision = GetSourceRevision(monitoredItem);
            if (monitoredItem.NodeManager is not { } owner || monitoredItem.ManagerHandle is not { } handle)
            {
                return null;
            }
            return new EventSubscriptionChange(
                index, owner, handle, monitoredItem.SubscriptionId, monitoredItem, unsubscribe: false)
            {
                m_sourceRevision = sourceRevision
            };
        }

        /// <summary>
        /// The index of the operation in the request.
        /// </summary>
        public int Index { get; }

        /// <summary>
        /// The node manager that receives the change.
        /// </summary>
        public IAsyncNodeManager Owner { get; }

        /// <summary>
        /// The notifier, or <c>null</c> for all event sources of the node manager.
        /// </summary>
        public NodeHandle? Handle { get; }

        /// <summary>
        /// The subscription that owns the monitored item.
        /// </summary>
        public uint SubscriptionId { get; }

        /// <summary>
        /// The monitored item.
        /// </summary>
        public IEventMonitoredItem MonitoredItem { get; }

        /// <summary>
        /// Whether to stop reporting the events.
        /// </summary>
        public bool Unsubscribe { get; }

        /// <summary>
        /// The logical owner of an all-events change.
        /// </summary>
        public AllEventsBinding? Binding { get; }

        /// <summary>
        /// The exception that failed the change, or <c>null</c>.
        /// </summary>
        public Exception? Exception { get; private set; }

        /// <summary>
        /// Whether the change was passed to the node manager.
        /// </summary>
        public bool IsDispatched { get; set; }

        /// <summary>
        /// Whether the monitored item still has the source the change was created for. Always
        /// <c>true</c> for a change that was not created by <see cref="Resubscribe"/>.
        /// </summary>
        public bool IsSourceCurrent => m_sourceRevision is not { } sourceRevision ||
            (ReferenceEquals(MonitoredItem.NodeManager, Owner) &&
                ReferenceEquals(MonitoredItem.ManagerHandle, Handle) &&
                GetSourceRevision(MonitoredItem) == sourceRevision);

        /// <summary>
        /// Whether the node manager reported a result.
        /// </summary>
        public bool HasOutcome => m_result != null || Exception != null;

        /// <summary>
        /// The result of the change. A notifier the node manager left alone does not exist; a
        /// node manager that leaves an all-events change alone has no event sources.
        /// </summary>
        public ServiceResult Result => m_result ??
            (Handle == null ? StatusCodes.BadNotSupported : StatusCodes.BadNodeIdUnknown);

        /// <summary>
        /// Sets the result of the change.
        /// </summary>
        /// <param name="result">The result; <c>null</c> or Good for success.</param>
        public void SetResult(ServiceResult? result)
        {
            m_result = result ?? ServiceResult.Good;
        }

        /// <summary>
        /// Fails the change with an exception.
        /// </summary>
        public void SetException(Exception exception)
        {
            Exception = exception;
        }

        /// <summary>
        /// Changes the subscription of one item to all event sources of a node manager.
        /// </summary>
        /// <remarks>
        /// All-events changes are not batched over items: every item has its own binding per node
        /// manager generation, whose state decides whether and when the node manager is called.
        /// </remarks>
        public static async ValueTask<ServiceResult> ChangeAllEventsAsync(
            int index,
            IAsyncNodeManager nodeManager,
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken)
        {
            var change = new EventSubscriptionChange(
                index, nodeManager, handle: null, subscriptionId, monitoredItem, unsubscribe, binding);
            await nodeManager.SubscribeToEventsAsync(
                context,
                new EventSubscriptionOperation[] { new(change) },
                cancellationToken).ConfigureAwait(false);
            if (change.Exception != null)
            {
                ExceptionDispatchInfo.Capture(change.Exception).Throw();
            }
            return change.Result;
        }

        /// <summary>
        /// Gets the revision of the source of an item; an item of another implementation has none.
        /// </summary>
        private static long GetSourceRevision(IEventMonitoredItem monitoredItem)
        {
            return MonitoredItemBinding.Find(monitoredItem)?.SourceRevision ?? 0;
        }

        private ServiceResult? m_result;
        private long? m_sourceRevision;
    }
}
