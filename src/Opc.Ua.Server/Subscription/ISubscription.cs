// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A read-only view of a subscription created by a client, for node managers,
    /// monitored items, event handlers and diagnostics.
    /// </summary>
    /// <remarks>
    /// The server runs only <see cref="Subscription"/> objects that a
    /// <see cref="SubscriptionManager"/> created. The subscription services, the publish
    /// pipeline and the lifecycle (modify, delete, transfer, condition refresh, resend,
    /// republish, storage) are internal to <see cref="Subscription"/> and are reached through
    /// <see cref="SubscriptionManager"/>.
    /// </remarks>
    public interface ISubscription
    {
        /// <summary>
        /// The session that owns the monitored item.
        /// </summary>
        ISession Session { get; }

        /// <summary>
        /// The subscriptions owner identity.
        /// </summary>
        IUserIdentity EffectiveIdentity { get; }

        /// <summary>
        /// The identifier for the item that is unique within the server.
        /// </summary>
        uint Id { get; }

        /// <summary>
        /// The identifier for the session that owns the subscription.
        /// </summary>
        NodeId SessionId { get; }

        /// <summary>
        /// The number of monitored items.
        /// </summary>
        int MonitoredItemCount { get; }

        /// <summary>
        /// The priority assigned to the subscription.
        /// </summary>
        byte Priority { get; }

        /// <summary>
        /// The publishing rate for the subscription.
        /// </summary>
        double PublishingInterval { get; }

        /// <summary>
        /// True if the subscription is set to durable and supports long lifetime and queue size
        /// </summary>
        bool IsDurable { get; }

        /// <summary>
        /// True once the subscription has been deleted. The subscription services throw
        /// Bad_SubscriptionIdInvalid once this is set.
        /// </summary>
        bool IsDeleted { get; }

        /// <summary>
        /// Reads a value derived from the subscription diagnostics while holding the
        /// subscription's diagnostics lock.
        /// </summary>
        /// <remarks>
        /// Do not let the diagnostics object escape the callback: once the lock is
        /// released, any field read from it is unsynchronized.
        /// </remarks>
        /// <typeparam name="TResult">The type of the value produced.</typeparam>
        /// <param name="read">The projection applied to the diagnostics.</param>
        TResult ReadDiagnostics<TResult>(Func<SubscriptionDiagnosticsDataType, TResult> read);

        /// <summary>
        /// Gets the current diagnostics for the subscription.
        /// </summary>
        SubscriptionDiagnosticsDataType Diagnostics { get; }

        /// <summary>
        /// Gets the monitored items for the subscription.
        /// </summary>
        void GetMonitoredItems(
            out ArrayOf<uint> serverHandles,
            out ArrayOf<uint> clientHandles);
    }
}
