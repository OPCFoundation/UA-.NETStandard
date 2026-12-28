// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Represents subscription state persisted by an <see cref="ISubscriptionStore"/>.
    /// </summary>
    public interface IStoredSubscription
    {
        /// <summary>
        /// Gets or sets the server identifier of the subscription.
        /// </summary>
        /// <value>The identifier retained across restoration.</value>
        uint Id { get; set; }

        /// <summary>
        /// Gets or sets whether the subscription is durable.
        /// </summary>
        /// <value><c>true</c> for a durable subscription; otherwise, <c>false</c>.</value>
        bool IsDurable { get; set; }

        /// <summary>
        /// Gets or sets the elapsed lifetime counter.
        /// </summary>
        /// <value>The number of publishing cycles consumed from the subscription's lifetime.</value>
        uint LifetimeCounter { get; set; }

        /// <summary>
        /// Gets or sets the maximum lifetime count.
        /// </summary>
        /// <value>The lifetime limit in publishing cycles.</value>
        uint MaxLifetimeCount { get; set; }

        /// <summary>
        /// Gets or sets the maximum keepalive count.
        /// </summary>
        /// <value>The number of idle publishing cycles before a keepalive is due.</value>
        uint MaxKeepaliveCount { get; set; }

        /// <summary>
        /// Gets or sets the retransmission message capacity.
        /// </summary>
        /// <value>The stored capacity; a zero value uses the live queue's minimum capacity of one message.</value>
        uint MaxMessageCount { get; set; }

        /// <summary>
        /// Gets or sets the maximum notifications in a single Publish response.
        /// </summary>
        /// <value>The notification limit, or zero for no subscription-specific limit.</value>
        uint MaxNotificationsPerPublish { get; set; }

        /// <summary>
        /// Gets or sets the monitored items owned by the subscription.
        /// </summary>
        /// <value>The persisted monitored-item states to restore with the subscription.</value>
        IEnumerable<IStoredMonitoredItem> MonitoredItems { get; set; }

        /// <summary>
        /// Gets or sets the subscription priority.
        /// </summary>
        /// <value>The priority used when selecting subscriptions for publication.</value>
        byte Priority { get; set; }

        /// <summary>
        /// Gets or sets the publishing interval.
        /// </summary>
        /// <value>The publishing interval in milliseconds.</value>
        double PublishingInterval { get; set; }

        /// <summary>
        /// Gets or sets retained messages that have been sent or are queued for publication.
        /// </summary>
        /// <value>The retained messages in publication order.</value>
        List<NotificationMessage> SentMessages { get; set; }

        /// <summary>
        /// Gets or sets the position of the next queued message to publish.
        /// </summary>
        /// <value>The zero-based index in <see cref="SentMessages"/> immediately after the last sent message.</value>
        int LastSentMessage { get; set; }

        /// <summary>
        /// Gets or sets the next notification sequence number.
        /// </summary>
        /// <value>The sequence number to assign to the next newly constructed notification message.</value>
        uint SequenceNumber { get; set; }

        /// <summary>
        /// Gets or sets the subscription owner's persisted user identity token.
        /// </summary>
        /// <value>The owner's token, or <c>null</c> when no token was persisted.</value>
        UserIdentityToken? UserIdentityToken { get; set; }
    }

    /// <summary>
    /// Extends persisted subscription state with publishing mode and owner application identity.
    /// </summary>
    public interface IStoredSubscriptionState : IStoredSubscription
    {
        /// <summary>
        /// Gets or sets whether publishing was enabled when the subscription was stored.
        /// </summary>
        /// <value><c>true</c> when publishing was enabled; otherwise, <c>false</c>.</value>
        /// <remarks>
        /// Stores that did not persist this field should restore it as <c>true</c> for backward compatibility.
        /// </remarks>
        bool PublishingEnabled { get; set; }

        /// <summary>
        /// Gets or sets the application URI of the client that owns the subscription.
        /// </summary>
        /// <value>The owner application's URI, or <c>null</c> when it was not persisted.</value>
        string? OwnerClientApplicationUri { get; set; }
    }

    /// <summary>
    /// Extends a subscription snapshot with the values that may be omitted on first Publish.
    /// </summary>
    public interface IStoredSubscriptionOmissions : IStoredSubscription
    {
        /// <summary>
        /// Gets or sets the zero-based indices in each unsent message's
        /// <see cref="DataChangeNotification.MonitoredItems"/>, keyed by message sequence number.
        /// A missing entry or a legacy snapshot without this map permits no omissions.
        /// </summary>
        IReadOnlyDictionary<uint, ArrayOf<int>>? OptionalNotificationIndices { get; set; }
    }
}
