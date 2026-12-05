// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using V2 = Opc.Ua.Client.Subscriptions;

namespace Opc.Ua.Perf.ServerLoadHarness
{
    /// <summary>
    /// Whole-message handler of a classic subscription: forwards the data change and
    /// event payloads of each complete notification message to callbacks.
    /// </summary>
    internal sealed class ClassicMessageHandler : V2.ISubscriptionNotificationMessageHandler
    {
        public ClassicMessageHandler(
            Action<ArrayOf<V2.DataValueChange>>? onDataChanges,
            Action<ArrayOf<V2.EventNotification>>? onEvents)
        {
            m_onDataChanges = onDataChanges;
            m_onEvents = onEvents;
        }

        public ValueTask OnNotificationMessageAsync(
            V2.SubscriptionNotificationMessage message,
            CancellationToken ct = default)
        {
            foreach (V2.SubscriptionNotificationPayload payload in message.Notifications)
            {
                if (payload.Kind == V2.SubscriptionNotificationKind.DataChange)
                {
                    m_onDataChanges?.Invoke(payload.DataChanges);
                }
                else if (payload.Kind == V2.SubscriptionNotificationKind.Event)
                {
                    m_onEvents?.Invoke(payload.Events);
                }
            }
            return default;
        }

        private readonly Action<ArrayOf<V2.DataValueChange>>? m_onDataChanges;
        private readonly Action<ArrayOf<V2.EventNotification>>? m_onEvents;
    }
}
