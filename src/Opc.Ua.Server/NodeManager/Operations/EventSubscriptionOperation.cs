// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One change of an event subscription, routed to the node manager that reports the
    /// events: start or stop reporting the events of one notifier, or of all event sources
    /// of the node manager, to one monitored item.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dispatcher passes each node manager the notifiers it owns, in one call per
    /// request. A monitored item on the Server object receives the events of every node
    /// manager; each node manager gets one operation with <see cref="IsAllEvents"/> for it.
    /// </para>
    /// <para>
    /// A node manager that forwards calls to another one passes the operations on unchanged.
    /// </para>
    /// </remarks>
    public readonly struct EventSubscriptionOperation
    {
        /// <summary>
        /// Creates the view of one change.
        /// </summary>
        /// <param name="change">The storage of the change.</param>
        internal EventSubscriptionOperation(EventSubscriptionChange change)
        {
            m_change = change;
        }

        /// <summary>
        /// The index of the operation in the request, or 0 for a change without a request, such as
        /// the subscription of an existing item to a new node manager.
        /// </summary>
        public int Index => m_change.Index;

        /// <summary>
        /// The handle the owning node manager returned from
        /// <see cref="IAsyncNodeManager.GetManagerHandleAsync"/> for the notifier, or
        /// <c>null</c> for all event sources of the node manager.
        /// </summary>
        public NodeHandle? Handle => m_change.Handle;

        /// <summary>
        /// Whether the change covers all event sources of the node manager.
        /// </summary>
        public bool IsAllEvents => m_change.Handle == null;

        /// <summary>
        /// The subscription that owns the monitored item.
        /// </summary>
        public uint SubscriptionId => m_change.SubscriptionId;

        /// <summary>
        /// The monitored item that receives the events.
        /// </summary>
        public IEventMonitoredItem MonitoredItem => m_change.MonitoredItem;

        /// <summary>
        /// Whether to stop reporting the events. Otherwise the node manager starts reporting
        /// them; it may be asked again for an item it already reports to, when the item or its
        /// user identity changes.
        /// </summary>
        public bool Unsubscribe => m_change.Unsubscribe;

        /// <summary>
        /// The logical owner of an all-events change, or <c>null</c>. The server passes one binding per
        /// node manager generation and monitored item, so the subscribe and the release of the same
        /// binding carry the same instance. Several bindings of one item can share the physical
        /// subscriptions; a release of one binding keeps what another binding still needs.
        /// </summary>
        public AllEventsBinding? Binding => m_change.Binding;

        /// <summary>
        /// Sets the operation result.
        /// </summary>
        /// <param name="error">The operation result; <c>null</c> or Good for success.</param>
        public void SetError(ServiceResult? error)
        {
            m_change.SetResult(error);
        }

        /// <summary>
        /// Fails the operation with an exception.
        /// </summary>
        internal void SetException(Exception exception)
        {
            m_change.SetException(exception);
        }

        /// <summary>
        /// The storage of the change.
        /// </summary>
        internal EventSubscriptionChange Change => m_change;

        private readonly EventSubscriptionChange m_change;
    }
}
