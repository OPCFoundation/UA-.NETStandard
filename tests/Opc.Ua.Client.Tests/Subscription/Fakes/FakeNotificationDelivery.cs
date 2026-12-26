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

        /// <summary>
        /// Gets a value indicating whether the processor must convert notifications before delivery.
        /// </summary>
        public bool RequiresMaterializedNotifications { get; init; } = true;

        /// <inheritdoc/>
        public bool NotificationRecoveryInProgress { get; set; }

        /// <summary>
        /// Gets the callback that observes a conversion failure and its acknowledgement handle.
        /// </summary>
        public Action<ComplexTypeDeliveryFailedEventArgs>? Failed { get; init; }

        /// <summary>
        /// Gets the callback that observes each successfully materialized message.
        /// </summary>
        public Action<NotificationMessage>? Notified { get; init; }

        /// <summary>
        /// Runs the test conversion with the ordered worker's cancellation token.
        /// </summary>
        public ValueTask<NotificationMessage> MaterializeNotificationAsync(
            NotificationMessage message, CancellationToken ct)
        {
            return m_convert(message, ct);
        }

        /// <summary>
        /// Forwards the failed message, subscription, error and acknowledgement to the test callback.
        /// </summary>
        public void ReportDeliveryFailure(
            uint subscriptionId, NotificationMessage message, ServiceResult error,
            AcknowledgementHandle acknowledgement)
        {
            Failed?.Invoke(new ComplexTypeDeliveryFailedEventArgs(subscriptionId, message, error, acknowledgement));
        }

        /// <summary>
        /// Passes the converted notification to the observer supplied by the test.
        /// </summary>
        public void OnMaterializedNotification(Client.Subscription subscription, NotificationMessage message)
        {
            Notified?.Invoke(message);
        }

        /// <summary>
        /// Conversion delegate used to pause or fail individual messages during delivery.
        /// </summary>
        private readonly Func<NotificationMessage, CancellationToken, ValueTask<NotificationMessage>> m_convert;
    }
}
