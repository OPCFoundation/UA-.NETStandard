// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Client.Subscriptions
{
    /// <summary>
    /// Provides the session settings, services and delivery policy used by a subscription.
    /// </summary>
    internal interface ISubscriptionContext
    {
        /// <summary>
        /// Gets the timeout of the session that owns the subscription.
        /// </summary>
        /// <value>The current session timeout interval.</value>
        TimeSpan SessionTimeout { get; }

        /// <summary>
        /// Gets the client used to manage subscriptions and recover missing messages.
        /// </summary>
        /// <value>The subscription service set for the current session.</value>
        ISubscriptionServiceSetClientMethods SubscriptionServiceSet { get; }

        /// <summary>
        /// Gets the receiving session's notification delivery policy.
        /// </summary>
        /// <value>The policy, or <see langword="null"/> to dispatch notifications without a conversion step.</value>
        INotificationDelivery? NotificationDelivery { get; }

        /// <summary>
        /// Gets the client used to create, modify and delete monitored items.
        /// </summary>
        /// <value>The monitored-item service set for the current session.</value>
        IMonitoredItemServiceSetClientMethods MonitoredItemServiceSet { get; }

        /// <summary>
        /// Gets the client used to invoke server methods on behalf of the subscription.
        /// </summary>
        /// <value>The method service set for the current session.</value>
        IMethodServiceSetClientMethods MethodServiceSet { get; }
    }
}
