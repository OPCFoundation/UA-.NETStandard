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
        /// </remarks>
        /// <param name="session">
        /// The session that creates the item. The item does not know it before it is part of its
        /// subscription.
        /// </param>
        /// <param name="check">Checks the access for the context of the subscriber.</param>
        internal void CheckDeliveries(
            ISession? session,
            Func<OperationContext, ValueTask<DeliveryAccess>> check)
        {
            lock (m_lock)
            {
                m_staged = new StagedDeliveries(session, check);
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
            Stage(new Delivery(DeliveryKind.DenialOnly, default, null, IgnoreFilters: true));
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
            if (m_staged == null)
            {
                QueueValueCore(in value, error, ignoreFilters, initialValue);
                return;
            }
            Stage(new Delivery(
                initialValue ? DeliveryKind.InitialValue : DeliveryKind.Value,
                value.IsNull ? value : value.Copy(),
                error,
                ignoreFilters));
        }

        /// <summary>
        /// Adds an entry to those that wait for the check, and checks them unless that is under way.
        /// </summary>
        private void Stage(in Delivery delivery)
        {
            StagedDeliveries staged = m_staged!;
            lock (m_lock)
            {
                // the item could not queue the value now, so it must not appear later either.
                if (m_isDisposed || MonitoringMode == MonitoringMode.Disabled)
                {
                    return;
                }
                if (delivery.Kind == DeliveryKind.DenialOnly && staged.HasReported)
                {
                    return;
                }
                staged.HasReported = true;
                AddStagedLocked(staged, delivery);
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
        /// Adds an entry the way the queue of the item would when it got the value now: a value
        /// that comes before the next sample is due replaces the last one, and a loss follows the
        /// discard policy and is reported with the Overflow bit.
        /// </summary>
        private void AddStagedLocked(StagedDeliveries staged, Delivery delivery)
        {
            LinkedList<Delivery> entries = staged.Entries;
            LinkedListNode<Delivery>? last = entries.Last;
            bool aggregates = AggregateFilter != null;
            if (m_dataChangeQueueHandler is { } queue && !aggregates)
            {
                if (last == null)
                {
                    staged.NextSampleTime = queue.NextSampleTime;
                }
                long now = queue.Now;
                // the check under way does not cover the new value, so it must not replace an entry
                // that the check covers. The queue does that later, by the time of the values.
                if (now < staged.NextSampleTime &&
                    delivery.Kind == DeliveryKind.Value &&
                    last?.Value.Kind == DeliveryKind.Value &&
                    entries.Count > staged.Covered)
                {
                    last.Value = delivery with { ReceivedAt = last.Value.ReceivedAt, Overflow = last.Value.Overflow };
                    return;
                }
                staged.NextSampleTime = queue.GetNextSampleTime(staged.NextSampleTime, now);
                delivery = delivery with { ReceivedAt = now };
            }

            uint capacity = aggregates
                ? AggregationFilterHandler.MaxPendingValues
                : Math.Max(QueueSize, kMinStagedValues);
            if (delivery.Kind != DeliveryKind.Value || entries.Count < capacity)
            {
                entries.AddLast(delivery);
                return;
            }

            // only a queue with room for more than one value reports a loss.
            bool reportsLoss = QueueSize > 1 && !aggregates;
            if (reportsLoss)
            {
                QueueOverflowHandler();
            }
            if (reportsLoss && !m_discardOldest && last!.Value.Kind == DeliveryKind.Value)
            {
                last.Value = delivery with { Overflow = true };
                staged.Covered = Math.Min(staged.Covered, entries.Count - 1);
                return;
            }
            DiscardOldestStaged(staged, reportsLoss);
            entries.AddLast(delivery);
        }

        /// <summary>
        /// Drops the oldest value, and has the one that follows it report the loss.
        /// </summary>
        private static void DiscardOldestStaged(StagedDeliveries staged, bool reportsLoss)
        {
            int index = 0;
            for (LinkedListNode<Delivery>? node = staged.Entries.First; node != null; node = node.Next, index++)
            {
                if (node.Value.Kind != DeliveryKind.Value)
                {
                    continue;
                }
                if (reportsLoss && node.Next is { } next)
                {
                    next.Value = next.Value with { Overflow = true };
                }
                staged.Entries.Remove(node);
                if (index < staged.Covered)
                {
                    staged.Covered--;
                }
                return;
            }
        }

        /// <summary>
        /// Checks and queues the waiting entries in their order. One check covers the entries that
        /// were added before it started.
        /// </summary>
        private async Task DeliverAsync(StagedDeliveries staged)
        {
            while (TryCoverStaged(staged))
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
                    DropCovered(staged);
                }
            }
        }

        /// <summary>
        /// Starts the next check, or ends the delivery when nothing waits for one.
        /// </summary>
        private bool TryCoverStaged(StagedDeliveries staged)
        {
            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    staged.Clear();
                }
                staged.Covered = staged.Entries.Count;
                staged.IsDelivering = staged.Covered > 0;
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
                while (staged.Covered > 0)
                {
                    if (!TryQueueStaged(staged.Entries.First!.Value, context, access) && known)
                    {
                        break;
                    }
                    staged.Entries.RemoveFirst();
                    staged.Covered--;
                }
                staged.Covered = 0;
            }
        }

        /// <summary>
        /// Queues what the subscriber may see of an entry.
        /// </summary>
        /// <returns><c>false</c> when the identity changed since the check.</returns>
        private bool TryQueueStaged(in Delivery delivery, OperationContext context, in DeliveryAccess access)
        {
            bool denied = ServiceResult.IsBad(access.Status);
            switch (delivery.Kind)
            {
                case DeliveryKind.InitialValuesComplete:
                    ServiceResult completion = AggregateFilter?.CompleteInitialValue(QueueBufferedValue) ??
                        ServiceResult.Good;
                    return ServiceResult.IsGood(completion) ||
                        QueueValueIfCurrent(context, default, completion, ignoreFilters: true, initialValue: true);
                case DeliveryKind.DenialOnly when !denied:
                    return NotificationAuthorization.IsCurrent(context.Session, context.NotificationAuthorization);
                default:
                    m_overflowPending |= delivery.Overflow && QueueSize > 1;
                    return QueueValueIfCurrent(
                        context,
                        denied ? default : access.Restrict(delivery.Value),
                        denied ? access.Status : delivery.Error,
                        delivery.IgnoreFilters,
                        initialValue: delivery.Kind != DeliveryKind.Value,
                        receivedAt: delivery.ReceivedAt);
            }
        }

        /// <summary>
        /// Drops the entries the check covers.
        /// </summary>
        private void DropCovered(StagedDeliveries staged)
        {
            lock (m_lock)
            {
                for (; staged.Covered > 0; staged.Covered--)
                {
                    staged.Entries.RemoveFirst();
                }
            }
        }

        /// <summary>
        /// The least number of values that can wait, so a short queue does not lose a value because
        /// of others that its filter skips. All samples of an aggregate wait, up to a large limit.
        /// </summary>
        private const uint kMinStagedValues = 16;

        private enum DeliveryKind
        {
            /// <summary>A value the source reported.</summary>
            Value,

            /// <summary>A value the source reported to initialize the item.</summary>
            InitialValue,

            /// <summary>The source reported all values that initialize the item.</summary>
            InitialValuesComplete,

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
            bool IgnoreFilters)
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
            Func<OperationContext, ValueTask<DeliveryAccess>> check)
        {
            /// <summary>
            /// The session that created the item.
            /// </summary>
            public ISession? Session { get; } = session;

            /// <summary>
            /// Checks the access for the context of the subscriber.
            /// </summary>
            public Func<OperationContext, ValueTask<DeliveryAccess>> Check { get; } = check;

            /// <summary>
            /// The entries, oldest first.
            /// </summary>
            public LinkedList<Delivery> Entries { get; } = new();

            /// <summary>
            /// How many of the entries, from the oldest on, the check under way covers.
            /// </summary>
            public int Covered { get; set; }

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
                Entries.Clear();
                Covered = 0;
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
        /// The value as the subscriber may see it.
        /// </summary>
        public DataValue Restrict(in DataValue value)
        {
            return WritableAttributes != uint.MaxValue && value.WrappedValue.TryGetValue(out uint mask)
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
