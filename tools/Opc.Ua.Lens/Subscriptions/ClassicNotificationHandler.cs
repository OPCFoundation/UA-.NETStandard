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
    /// and event payloads of each complete notification message to callbacks.
    /// </summary>
    internal sealed class ClassicNotificationHandler : ISubscriptionNotificationMessageHandler
    {
        private readonly Action<ArrayOf<DataValueChange>>? m_onDataChanges;
        private readonly Action<ArrayOf<EventNotification>>? m_onEvents;

        public ClassicNotificationHandler(
            Action<ArrayOf<DataValueChange>>? onDataChanges,
            Action<ArrayOf<EventNotification>>? onEvents)
        {
            m_onDataChanges = onDataChanges;
            m_onEvents = onEvents;
        }

        public ValueTask OnNotificationMessageAsync(
            SubscriptionNotificationMessage message,
            CancellationToken ct = default)
        {
            foreach (SubscriptionNotificationPayload payload in message.Notifications)
            {
                if (payload.Kind == SubscriptionNotificationKind.DataChange)
                {
                    m_onDataChanges?.Invoke(payload.DataChanges);
                }
                else if (payload.Kind == SubscriptionNotificationKind.Event)
                {
                    m_onEvents?.Invoke(payload.Events);
                }
            }
            return default;
        }
    }
}
