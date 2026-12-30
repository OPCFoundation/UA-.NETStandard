// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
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
        /// Creates the change of an item of one notifier at the source the item has now. The change
        /// notices when the item moves to another source.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        /// <param name="subscriptionId">The subscription that owns the monitored item.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="unsubscribe">Whether to stop reporting the events.</param>
        /// <returns>The change, or <c>null</c> when the item has no source.</returns>
        public static EventSubscriptionChange? AtCurrentSource(
            int index,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe)
        {
            var source = EventItemSource.Capture(monitoredItem);
            if (source.Owner is not { } owner || source.Handle is not { } handle)
            {
                return null;
            }
            return new EventSubscriptionChange(
                index, owner, handle, subscriptionId, monitoredItem, unsubscribe)
            {
                m_source = source
            };
        }

        /// <summary>
        /// Creates the change that subscribes a new item to the notifier it was routed to. The
        /// change notices when the item moved to another source.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        /// <param name="owner">The node manager of the notifier.</param>
        /// <param name="handle">The notifier.</param>
        /// <param name="subscriptionId">The subscription that owns the monitored item.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        public static EventSubscriptionChange AtRoutedSource(
            int index,
            IAsyncNodeManager owner,
            NodeHandle handle,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem)
        {
            return new EventSubscriptionChange(
                index, owner, handle, subscriptionId, monitoredItem, unsubscribe: false)
            {
                // only the items of the server can be bound to another source.
                m_source = MonitoredItemBinding.Find(monitoredItem) is { } binding
                    ? new EventItemSource(owner, handle, binding.SourceRevision)
                    : null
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
        /// <c>true</c> for a change without a tracked source.
        /// </summary>
        public bool IsSourceCurrent => m_source is not { } source || source.IsCurrent(MonitoredItem);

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
        /// The sources the item left whose owners did not release it yet, one per owner.
        /// </summary>
        public List<LeftSource> LeftSources { get; private set; } = [];

        /// <summary>
        /// Why an owner the item left did not release it, or <c>null</c>.
        /// </summary>
        public ServiceResult? ReleaseFailure => LeftSources.Find(static left => left.Failure != null)?.Failure;

        /// <summary>
        /// The result to report for the item: the one of the change, or else the failed release at
        /// an owner the item left.
        /// </summary>
        public ServiceResult ItemResult => ServiceResult.IsBad(Result) ? Result : ReleaseFailure ?? Result;

        /// <summary>
        /// Takes over the sources that an earlier change of the item still has to release.
        /// </summary>
        public void TakeLeftSources(EventSubscriptionChange previous)
        {
            LeftSources = previous.LeftSources;
        }

        /// <summary>
        /// Notes that the item left the source of a change, whose owner has to release it. The owners
        /// that failed to release it before are asked again.
        /// </summary>
        public void Leave(EventSubscriptionChange change)
        {
            LeftSources.RemoveAll(left => ReferenceEquals(left.Owner, change.Owner));
            LeftSources.Add(new LeftSource(change.Owner, change.Handle));
            foreach (LeftSource left in LeftSources)
            {
                left.Failure = null;
            }
        }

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
        /// A source the item left.
        /// </summary>
        public sealed class LeftSource
        {
            /// <summary>
            /// Creates the source an owner has to release.
            /// </summary>
            public LeftSource(IAsyncNodeManager owner, NodeHandle? handle)
            {
                Owner = owner;
                Handle = handle;
            }

            /// <summary>
            /// The node manager that has to release the item.
            /// </summary>
            public IAsyncNodeManager Owner { get; }

            /// <summary>
            /// The notifier.
            /// </summary>
            public NodeHandle? Handle { get; }

            /// <summary>
            /// Why the owner did not release the item, or <c>null</c> when it was not asked yet.
            /// </summary>
            public ServiceResult? Failure { get; set; }
        }

        private ServiceResult? m_result;
        private EventItemSource? m_source;
    }
}
