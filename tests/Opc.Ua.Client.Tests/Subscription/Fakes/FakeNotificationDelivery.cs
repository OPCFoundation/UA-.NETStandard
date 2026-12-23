// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client.Subscriptions.Fakes
{
    /// <summary>
    /// Allows a test to block discovery without blocking the Publish worker.
    /// </summary>
    internal sealed class FakeNotificationDelivery(
        Func<NotificationMessage, CancellationToken, ValueTask<NotificationMessage>> convert)
        : INotificationDelivery
    {
        public bool RequiresMaterializedNotifications { get; init; } = true;

        public Action<ComplexTypeDeliveryFailedEventArgs>? Failed { get; init; }

        public Action<NotificationMessage>? Notified { get; init; }

        public ValueTask<NotificationMessage> MaterializeNotificationAsync(
            NotificationMessage message, CancellationToken ct)
        {
            return convert(message, ct);
        }

        public void ReportDeliveryFailure(
            uint subscriptionId, NotificationMessage message, ServiceResult error,
            AcknowledgementHandle acknowledgement)
        {
            Failed?.Invoke(new ComplexTypeDeliveryFailedEventArgs(subscriptionId, message, error, acknowledgement));
        }

        public void OnMaterializedNotification(Client.Subscription subscription, NotificationMessage message)
        {
            Notified?.Invoke(message);
        }
    }
}
