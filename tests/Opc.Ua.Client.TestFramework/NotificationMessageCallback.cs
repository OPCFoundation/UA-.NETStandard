// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client.Subscriptions;

namespace Opc.Ua.Client.TestFramework
{
    /// <summary>
    /// Whole-message handler of a classic subscription that invokes a callback for each
    /// complete notification message, in place of the removed classic fast callbacks.
    /// </summary>
    public sealed class NotificationMessageCallback : ISubscriptionNotificationMessageHandler
    {
        /// <summary>
        /// Creates a handler that invokes <paramref name="onMessage"/> for each message.
        /// </summary>
        public NotificationMessageCallback(Action<SubscriptionNotificationMessage> onMessage)
        {
            m_onMessage = onMessage ?? throw new ArgumentNullException(nameof(onMessage));
        }

        /// <summary>
        /// Gets the sequence number of a message.
        /// </summary>
        public static uint SequenceNumber(SubscriptionNotificationMessage message)
        {
            return message.Acknowledgement.SequenceNumber;
        }

        /// <summary>
        /// Gets whether a message carries a data change notification, the
        /// messages the removed classic fast data change callback received.
        /// </summary>
        public static bool HasDataChange(SubscriptionNotificationMessage message)
        {
            foreach (SubscriptionNotificationPayload payload in message.Notifications)
            {
                if (payload.Kind == SubscriptionNotificationKind.DataChange)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Counts the data changes of a message.
        /// </summary>
        public static int DataChangeCount(SubscriptionNotificationMessage message)
        {
            int count = 0;
            foreach (SubscriptionNotificationPayload payload in message.Notifications)
            {
                if (payload.Kind == SubscriptionNotificationKind.DataChange)
                {
                    count += payload.DataChanges.Count;
                }
            }
            return count;
        }

        /// <summary>
        /// Counts the events of a message.
        /// </summary>
        public static int EventCount(SubscriptionNotificationMessage message)
        {
            int count = 0;
            foreach (SubscriptionNotificationPayload payload in message.Notifications)
            {
                if (payload.Kind == SubscriptionNotificationKind.Event)
                {
                    count += payload.Events.Count;
                }
            }
            return count;
        }

        /// <summary>
        /// Gets the data changes of a message.
        /// </summary>
        public static List<DataValueChange> DataChanges(SubscriptionNotificationMessage message)
        {
            var changes = new List<DataValueChange>();
            foreach (SubscriptionNotificationPayload payload in message.Notifications)
            {
                if (payload.Kind == SubscriptionNotificationKind.DataChange)
                {
                    foreach (DataValueChange change in payload.DataChanges)
                    {
                        changes.Add(change);
                    }
                }
            }
            return changes;
        }

        /// <summary>
        /// Gets the events of a message.
        /// </summary>
        public static List<EventNotification> Events(SubscriptionNotificationMessage message)
        {
            var events = new List<EventNotification>();
            foreach (SubscriptionNotificationPayload payload in message.Notifications)
            {
                if (payload.Kind == SubscriptionNotificationKind.Event)
                {
                    foreach (EventNotification notification in payload.Events)
                    {
                        events.Add(notification);
                    }
                }
            }
            return events;
        }

        /// <inheritdoc/>
        public ValueTask OnNotificationMessageAsync(
            SubscriptionNotificationMessage message,
            CancellationToken ct = default)
        {
            m_onMessage(message);
            return default;
        }

        private readonly Action<SubscriptionNotificationMessage> m_onMessage;
    }
}
