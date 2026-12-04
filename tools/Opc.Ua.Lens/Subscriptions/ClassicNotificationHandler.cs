// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Client.Subscriptions;

namespace UaLens.Subscriptions
{
    /// <summary>
    /// Whole-message handler for a classic subscription that forwards the data change
    /// and event payloads of each complete notification message to callbacks, together
    /// with that message's sequence number and publish time.
    /// </summary>
    internal sealed class ClassicNotificationHandler : ISubscriptionNotificationMessageHandler
    {
        private readonly Action<uint, DateTime, ArrayOf<DataValueChange>>? m_onDataChanges;
        private readonly Action<uint, DateTime, ArrayOf<EventNotification>>? m_onEvents;

        public ClassicNotificationHandler(
            Action<uint, DateTime, ArrayOf<DataValueChange>>? onDataChanges,
            Action<uint, DateTime, ArrayOf<EventNotification>>? onEvents)
        {
            m_onDataChanges = onDataChanges;
            m_onEvents = onEvents;
        }

        public ValueTask OnNotificationMessageAsync(
            SubscriptionNotificationMessage message,
            CancellationToken ct = default)
        {
            uint sequenceNumber = message.Acknowledgement.SequenceNumber;
            foreach (SubscriptionNotificationPayload payload in message.Notifications)
            {
                if (payload.Kind == SubscriptionNotificationKind.DataChange)
                {
                    m_onDataChanges?.Invoke(sequenceNumber, message.PublishTime, payload.DataChanges);
                }
                else if (payload.Kind == SubscriptionNotificationKind.Event)
                {
                    m_onEvents?.Invoke(sequenceNumber, message.PublishTime, payload.Events);
                }
            }
            return default;
        }
    }
}
