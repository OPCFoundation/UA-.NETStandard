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
        /// Checks the access of the subscriber before every value the source reports. Call it
        /// before the source gets the item, so no value is queued without the check.
        /// </summary>
        /// <remarks>
        /// For the items of a source outside the server, which only reports values and does not
        /// know who receives them. The nodes of the in-memory tier check their items themselves.
        /// Such an item calculates no aggregates.
        /// </remarks>
        /// <param name="session">
        /// The session that creates the item. The item does not know it before it is part of its
        /// subscription.
        /// </param>
        /// <param name="maxQueueSize">The largest queue the source can give the item.</param>
        /// <param name="check">Checks the access for the context of the subscriber.</param>
        internal void CheckDeliveries(
            ISession? session,
            uint maxQueueSize,
            Func<OperationContext, ValueTask<DeliveryAccess>> check)
        {
            lock (m_lock)
            {
                m_staged = new StagedDeliveries(session, maxQueueSize, check);
            }
        }

        /// <summary>
        /// Whether the item checks the access of the subscriber before every value.
        /// </summary>
        internal bool ChecksDeliveries => m_staged != null;

        /// <summary>
        /// Reports why the subscriber has no access when the source did not report a value yet.
        /// </summary>
        internal void ReportDeniedAccess()
        {
            StagedDeliveries staged = m_staged!;
            lock (m_lock)
            {
                if (m_isDisposed || MonitoringMode == MonitoringMode.Disabled || staged.HasReported)
                {
                    return;
                }
                staged.HasReported = true;
                staged.IsDelivering = true;
                staged.Waiting.AddLast(new Delivery(DeliveryKind.DenialOnly, default, null, false, InitialValue: true));
            }
            _ = DeliverAsync(staged);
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
            StagedDeliveries? staged = m_staged;
            if (staged == null)
            {
                QueueValueCore(in value, error, ignoreFilters, initialValue);
                return;
            }
            lock (m_lock)
            {
                // the item could not queue the value now, so it must not appear later either.
                if (m_isDisposed || MonitoringMode == MonitoringMode.Disabled)
                {
                    return;
                }
                DataValue reported = ToReportedValue(value, error);
                if (reported.IsNull)
                {
                    return;
                }
                staged.HasReported = true;
                AddWaitingLocked(staged, reported, error, ignoreFilters, initialValue);
                if (staged.IsDelivering)
                {
                    return;
                }
                staged.IsDelivering = true;
            }
            // completes before it returns when the check needs no I/O.
            _ = DeliverAsync(staged);
        }

        /// <summary>
        /// Adds a value to those that wait for the next check, in the steps in which the item would
        /// queue it now: the filter compares it with the last value that passed, a value that comes
        /// before the next sample is due replaces the last one, and a loss follows the discard
        /// policy and is reported with the Overflow bit.
        /// </summary>
        private void AddWaitingLocked(
            StagedDeliveries staged,
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters,
            bool initialValue)
        {
            LinkedList<Delivery> waiting = staged.Waiting;
            DataChangeQueueHandler? queue = m_dataChangeQueueHandler;
            if (waiting.Count == 0 && staged.Covered.Count == 0)
            {
                staged.LastValue = m_lastValue;
                staged.LastError = m_lastError;
                staged.NextSampleTime = queue?.NextSampleTime ?? 0;
            }

            var delivery = new Delivery(DeliveryKind.Value, value, error, ignoreFilters, initialValue)
            {
                ReceivedAt = queue?.Now
            };
            if (!ignoreFilters &&
                !AlwaysReportUpdates &&
                !(initialValue && ServiceResult.IsBad(error)) &&
                !ValueChanged(
                    value, error!, staged.LastValue, staged.LastError!, (FilterToUse as DataChangeFilter)!, m_range))
            {
                if (waiting.Count == 0)
                {
                    // the value it is equal to may be denied, and this one not.
                    waiting.AddLast(delivery with { Kind = DeliveryKind.Unchanged });
                    return;
                }
                // the next check covers the value it is equal to as well.
                ServerUtils.ReportFilteredValue(NodeId, Id, value);
                return;
            }
            staged.LastValue = value;
            staged.LastError = error;

            // only the first entry can be something other than a value that passed the filter.
            LinkedListNode<Delivery>? last = waiting.Last?.Value.Kind == DeliveryKind.Value ? waiting.Last : null;
            if (queue != null)
            {
                long now = delivery.ReceivedAt!.Value;
                if (now < staged.NextSampleTime && last != null)
                {
                    last.Value = delivery with { ReceivedAt = last.Value.ReceivedAt, Overflow = last.Value.Overflow };
                    return;
                }
                staged.NextSampleTime = queue.GetNextSampleTime(staged.NextSampleTime, now);
            }

            if (waiting.Count < Math.Max(QueueSize, 1))
            {
                waiting.AddLast(delivery);
                return;
            }
            // only a queue with room for more than one value reports a loss.
            bool reportsLoss = QueueSize > 1 && waiting.First!.Value.Kind == DeliveryKind.Value;
            if (reportsLoss)
            {
                QueueOverflowHandler();
                if (!m_discardOldest)
                {
                    last!.Value = delivery with { Overflow = true };
                    return;
                }
            }
            waiting.RemoveFirst();
            if (reportsLoss && waiting.First is { } oldest)
            {
                oldest.Value = oldest.Value with { Overflow = true };
            }
            waiting.AddLast(delivery);
        }

        /// <summary>
        /// Checks and queues the waiting entries in their order. One check covers the entries that
        /// were added before it started.
        /// </summary>
        private async Task DeliverAsync(StagedDeliveries staged)
        {
            while (TryCoverWaiting(staged))
            {
                try
                {
                    ISession? session = Volatile.Read(ref m_subscription) == null ? staged.Session : Session;
                    _ = MonitoredReadAuthorization.TryRefreshIdentity(m_server, session);
                    // the shared context is owned by the session's entry and never disposed by callers.
#pragma warning disable CA2000
                    OperationContext context = MonitoredReadAuthorization.GetSubscriberContext(
                        this, session, DiagnosticsMasks.SymbolicId);
#pragma warning restore CA2000

                    // a session that no SessionManager created, or without an identity, has no grants.
                    bool known = session == null ||
                        (context.NotificationAuthorization != null &&
                            !session.HasStaleIdentity() &&
                            !EventDeliveryEngine.IsUnknownSession(session));
                    DeliveryAccess access = known
                        ? await CheckAccessAsync(staged, context).ConfigureAwait(false)
                        : new DeliveryAccess(StatusCodes.BadUserAccessDenied);
                    QueueCovered(staged, context, access, known);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    m_logger.ValueDeliveryFailed(exception, Id, SubscriptionId);
                    lock (m_lock)
                    {
                        staged.Covered.Clear();
                    }
                }
            }
        }

        /// <summary>
        /// Starts the next check, or ends the delivery when nothing waits for one. The entries it
        /// covers leave the waiting ones, so a source that reports faster than the checks complete
        /// cannot displace them.
        /// </summary>
        private bool TryCoverWaiting(StagedDeliveries staged)
        {
            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    staged.Clear();
                }
                // entries left over from an outdated check come first.
                if (staged.Covered.Count == 0)
                {
                    (staged.Covered, staged.Waiting) = (staged.Waiting, staged.Covered);
                }
                staged.IsDelivering = staged.Covered.Count > 0;
                return staged.IsDelivering;
            }
        }

        /// <summary>
        /// Runs the check. One that fails denies the access.
        /// </summary>
        private static async ValueTask<DeliveryAccess> CheckAccessAsync(
            StagedDeliveries staged,
            OperationContext context)
        {
            try
            {
                return await staged.Check(context).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return new DeliveryAccess(ServiceResult.Create(
                    exception,
                    StatusCodes.BadUnexpectedError,
                    "The access of the subscriber could not be checked."));
            }
        }

        /// <summary>
        /// Queues the entries the check covers, until the identity of the subscriber changes: the
        /// rest needs a new check. The entries of a subscriber without grants are dropped.
        /// </summary>
        private void QueueCovered(
            StagedDeliveries staged,
            OperationContext context,
            in DeliveryAccess access,
            bool known)
        {
            lock (m_lock)
            {
                while (staged.Covered.First is { } first &&
                    (TryQueueCovered(first.Value, context, access) || !known))
                {
                    staged.Covered.RemoveFirst();
                }
            }
        }

        /// <summary>
        /// Queues what the subscriber may see of an entry.
        /// </summary>
        /// <returns><c>false</c> when the identity changed since the check.</returns>
        private bool TryQueueCovered(in Delivery delivery, OperationContext context, in DeliveryAccess access)
        {
            bool denied = ServiceResult.IsBad(access.Status);
            if (delivery.Kind == DeliveryKind.DenialOnly && !denied)
            {
                return NotificationAuthorization.IsCurrent(context.Session, context.NotificationAuthorization);
            }
            m_overflowPending |= delivery.Overflow && QueueSize > 1;
            // the filter applies to what the subscriber sees, so it decides again when that is not
            // the value it passed before.
            bool passedFilter = delivery.Kind == DeliveryKind.Value && !denied && !access.IsRestricted;
            return QueueValueIfCurrent(
                context,
                denied ? default : access.Restrict(delivery.Value),
                denied ? access.Status : delivery.Error,
                ignoreFilters: delivery.IgnoreFilters || passedFilter,
                initialValue: delivery.InitialValue,
                receivedAt: delivery.ReceivedAt);
        }

        private enum DeliveryKind
        {
            /// <summary>A value that passed the filter of the item.</summary>
            Value,

            /// <summary>
            /// A value the filter skips, unless the subscriber may not see the one before it.
            /// </summary>
            Unchanged,

            /// <summary>Nothing; only a denied access is reported.</summary>
            DenialOnly
        }

        /// <summary>
        /// Something the source reported.
        /// </summary>
        private readonly record struct Delivery(
            DeliveryKind Kind,
            DataValue Value,
            ServiceResult? Error,
            bool IgnoreFilters,
            bool InitialValue)
        {
            /// <summary>
            /// When the source reported the value, on the clock of the queue; null without a queue.
            /// </summary>
            public long? ReceivedAt { get; init; }

            /// <summary>
            /// Whether values before this one were lost.
            /// </summary>
            public bool Overflow { get; init; }
        }

        /// <summary>
        /// The access check of an item and the entries that wait for it, guarded by the lock of the
        /// item.
        /// </summary>
        private sealed class StagedDeliveries(
            ISession? session,
            uint maxQueueSize,
            Func<OperationContext, ValueTask<DeliveryAccess>> check)
        {
            /// <summary>
            /// The session that created the item.
            /// </summary>
            public ISession? Session { get; } = session;

            /// <summary>
            /// The largest queue the source can give the item.
            /// </summary>
            public uint MaxQueueSize { get; } = maxQueueSize;

            /// <summary>
            /// Checks the access for the context of the subscriber.
            /// </summary>
            public Func<OperationContext, ValueTask<DeliveryAccess>> Check { get; } = check;

            /// <summary>
            /// The entries the check under way covers, oldest first. They were waiting ones, so
            /// there are never more than the queue of the item holds.
            /// </summary>
            public LinkedList<Delivery> Covered { get; set; } = new();

            /// <summary>
            /// The entries that wait for the next check, oldest first; never more than the queue of
            /// the item holds.
            /// </summary>
            public LinkedList<Delivery> Waiting { get; set; } = new();

            /// <summary>
            /// The last value that passed the filter.
            /// </summary>
            public DataValue LastValue { get; set; }

            /// <summary>
            /// The error of <see cref="LastValue"/>.
            /// </summary>
            public ServiceResult? LastError { get; set; }

            /// <summary>
            /// When the next sample is due, on the clock of the queue.
            /// </summary>
            public long NextSampleTime { get; set; }

            /// <summary>
            /// Whether the entries are being delivered.
            /// </summary>
            public bool IsDelivering { get; set; }

            /// <summary>
            /// Whether anything was reported for the item.
            /// </summary>
            public bool HasReported { get; set; }

            /// <summary>
            /// Drops the entries; the check under way covers nothing any more.
            /// </summary>
            public void Clear()
            {
                Covered.Clear();
                Waiting.Clear();
            }
        }

        private StagedDeliveries? m_staged;

        /// <summary>
        /// Whether the next queued value has to report that values before it were lost.
        /// </summary>
        private bool m_overflowPending;
    }

    /// <summary>
    /// What a subscriber may currently see of a monitored attribute.
    /// </summary>
    /// <param name="Status">Whether the subscriber may read the attribute.</param>
    /// <param name="WritableAttributes">
    /// For the UserWriteMask, the bits of the attributes the subscriber has the permission to write.
    /// </param>
    internal readonly record struct DeliveryAccess(ServiceResult Status, uint WritableAttributes = uint.MaxValue)
    {
        /// <summary>
        /// Whether the subscriber may see a value other than the one the source reports.
        /// </summary>
        public bool IsRestricted => WritableAttributes != uint.MaxValue;

        /// <summary>
        /// The value as the subscriber may see it.
        /// </summary>
        public DataValue Restrict(in DataValue value)
        {
            return IsRestricted && value.WrappedValue.TryGetValue(out uint mask)
                ? value.WithWrappedValue(Variant.From(mask & WritableAttributes))
                : value;
        }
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
