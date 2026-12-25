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
    internal sealed class FakeNotificationDelivery : INotificationDelivery
    {
        /// <summary>
        /// Supplies the conversion to run on the ordered delivery worker.
        /// </summary>
        internal FakeNotificationDelivery(
            Func<NotificationMessage, CancellationToken, ValueTask<NotificationMessage>> convert)
        {
            m_convert = convert;
        }

        public bool RequiresMaterializedNotifications { get; init; } = true;

        public Action<ComplexTypeDeliveryFailedEventArgs>? Failed { get; init; }

        public Action<NotificationMessage>? Notified { get; init; }

        public ValueTask<NotificationMessage> MaterializeNotificationAsync(
            NotificationMessage message, CancellationToken ct)
        {
            return m_convert(message, ct);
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

        private readonly Func<NotificationMessage, CancellationToken, ValueTask<NotificationMessage>> m_convert;
    }
}
