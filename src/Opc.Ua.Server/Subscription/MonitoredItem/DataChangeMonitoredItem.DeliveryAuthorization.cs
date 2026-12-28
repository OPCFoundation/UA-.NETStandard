// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    public sealed partial class DataChangeMonitoredItem
    {
        /// <summary>
        /// Checks the access of the subscriber before every value the source reports from now on,
        /// and for the values it reported while it created the item.
        /// </summary>
        /// <remarks>
        /// For the items of a source outside the server, which only reports values and does not
        /// know who receives them. The nodes of the in-memory tier check their items themselves.
        /// </remarks>
        /// <param name="context">The request that creates the item.</param>
        /// <param name="validate">Validates the access for the context of the subscriber.</param>
        internal async ValueTask AuthorizeDeliveriesAsync(
            OperationContext context,
            Func<OperationContext, ValueTask<ServiceResult>> validate)
        {
            var deliveries = new AuthorizedDeliveries(context.Session, validate);
            lock (m_lock)
            {
                // from here on no value is queued without the check.
                Volatile.Write(ref m_deliveries, deliveries);
            }
            ServiceResult access = await deliveries.ValidateAsync(context).ConfigureAwait(false);
            if (ServiceResult.IsBad(access))
            {
                // the client does not have the item yet, so it receives the status only.
                lock (m_lock)
                {
                    ClearQueuedNotifications();
                    _ = QueueValueCore(default, access, ignoreFilters: true, initialValue: true);
                }
            }
        }

        /// <summary>
        /// Queues a value the source reports, after the access check when the item has one.
        /// </summary>
        private void QueueReportedValue(
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters,
            bool initialValue)
        {
            if (!TryDeliverAuthorized(in value, error, ignoreFilters, initialValue) &&
                !QueueValueCore(in value, error, ignoreFilters, initialValue, authorized: false))
            {
                // the check was bound in between.
                _ = TryDeliverAuthorized(in value, error, ignoreFilters, initialValue);
            }
        }

        /// <summary>
        /// Passes a value on to the access check, when the item has one.
        /// </summary>
        /// <returns><c>false</c> when the item has no check and the caller queues the value.</returns>
        private bool TryDeliverAuthorized(
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters,
            bool initialValue)
        {
            if (Volatile.Read(ref m_deliveries) is not { } deliveries)
            {
                return false;
            }
            var delivery = new Delivery(value.IsNull ? value : value.Copy(), error, ignoreFilters, initialValue);
            if (deliveries.Add(delivery, QueueSize))
            {
                // completes before it returns when the check needs no I/O.
                _ = DeliverAsync(deliveries);
            }
            return true;
        }

        /// <summary>
        /// Checks and queues the pending values in their order. One check covers the values that
        /// were reported before it started.
        /// </summary>
        private async Task DeliverAsync(AuthorizedDeliveries deliveries)
        {
            while (deliveries.TakePending() is { } pending)
            {
                try
                {
                    int next = 0;
                    while (next < pending.Count)
                    {
                        next = await DeliverAsync(deliveries, pending, next).ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    m_logger.ValueDeliveryFailed(exception, Id, SubscriptionId);
                }
            }
        }

        /// <summary>
        /// Checks the access once and queues the values from <paramref name="next"/> on, until the
        /// identity of the subscriber changes.
        /// </summary>
        /// <returns>The index of the first value that needs a new check.</returns>
        private async ValueTask<int> DeliverAsync(AuthorizedDeliveries deliveries, List<Delivery> pending, int next)
        {
            ISession? session = Volatile.Read(ref m_subscription) == null ? deliveries.Session : Session;
            _ = MonitoredReadAuthorization.TryRefreshIdentity(m_server, session);
            // the shared context is owned by the session's entry and never disposed by callers.
#pragma warning disable CA2000
            OperationContext context = MonitoredReadAuthorization.GetSubscriberContext(
                this, session, DiagnosticsMasks.SymbolicId);
#pragma warning restore CA2000

            // a session that no SessionManager created is an unknown session: no grants.
            bool known = session?.HasStaleIdentity() != true && !EventDeliveryEngine.IsUnknownSession(session);
            ServiceResult access = known
                ? await deliveries.ValidateAsync(context).ConfigureAwait(false)
                : StatusCodes.BadUserAccessDenied;
            bool denied = ServiceResult.IsBad(access);
            for (; next < pending.Count; next++)
            {
                Delivery delivery = pending[next];
                bool queued = QueueValueIfCurrent(
                    context,
                    denied ? default : delivery.Value,
                    denied ? access : delivery.Error,
                    delivery.IgnoreFilters,
                    delivery.InitialValue);
                if (!queued && known)
                {
                    break;
                }
            }
            return next;
        }

        /// <summary>
        /// A value the source reported.
        /// </summary>
        private readonly record struct Delivery(
            DataValue Value,
            ServiceResult? Error,
            bool IgnoreFilters,
            bool InitialValue);

        /// <summary>
        /// The access check of an item and the values that wait for it.
        /// </summary>
        private sealed class AuthorizedDeliveries(
            ISession? session,
            Func<OperationContext, ValueTask<ServiceResult>> validate)
        {
            /// <summary>
            /// The session that created the item: the item does not know it before it is part of
            /// its subscription.
            /// </summary>
            public ISession? Session { get; } = session;

            /// <summary>
            /// Validates the access for the context of the subscriber. A check that fails denies it.
            /// </summary>
            public async ValueTask<ServiceResult> ValidateAsync(OperationContext context)
            {
                try
                {
                    return await validate(context).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    return ServiceResult.Create(
                        exception,
                        StatusCodes.BadUnexpectedError,
                        "The access of the subscriber could not be checked.");
                }
            }

            /// <summary>
            /// Adds a value. While a check takes long, only as many values wait as overflow the
            /// queue of the item, which then reports the loss.
            /// </summary>
            /// <returns><c>true</c> when the caller has to deliver the pending values.</returns>
            public bool Add(in Delivery delivery, uint queueSize)
            {
                lock (m_pendingLock)
                {
                    if (m_pending.Count > Math.Max(queueSize, kMinPending))
                    {
                        m_pending.Dequeue();
                    }
                    m_pending.Enqueue(delivery);
                    if (m_delivering)
                    {
                        return false;
                    }
                    m_delivering = true;
                    return true;
                }
            }

            /// <summary>
            /// Takes the values that wait, or ends the delivery when there are none.
            /// </summary>
            public List<Delivery>? TakePending()
            {
                lock (m_pendingLock)
                {
                    if (m_pending.Count == 0)
                    {
                        m_delivering = false;
                        return null;
                    }
                    var pending = new List<Delivery>(m_pending);
                    m_pending.Clear();
                    return pending;
                }
            }

            private const uint kMinPending = 16;

            private readonly Lock m_pendingLock = new();
            private readonly Queue<Delivery> m_pending = new();
            private bool m_delivering;
        }

        private AuthorizedDeliveries? m_deliveries;
    }

    /// <summary>
    /// Source-generated log messages of the access check of a monitored item.
    /// </summary>
    internal static partial class DataChangeMonitoredItemDeliveryLog
    {
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 18, Level = LogLevel.Error,
            Message = "Delivering a value of monitored item {MonitoredItemId} of subscription {SubscriptionId} failed.")]
        public static partial void ValueDeliveryFailed(
            this ILogger logger,
            Exception exception,
            uint monitoredItemId,
            uint subscriptionId);
    }
}
