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
        /// <param name="check">
        /// Checks the access for the context of the subscriber. The token is cancelled when the item
        /// is disabled or disposed.
        /// </param>
        internal void CheckDeliveries(
            ISession? session,
            uint maxQueueSize,
            Func<OperationContext, CancellationToken, ValueTask<DeliveryAccess>> check)
        {
            lock (m_lock)
            {
                bool restrictsValues = AttributeId == Attributes.UserWriteMask;
                m_staged = new StagedDeliveries(session, maxQueueSize, restrictsValues, check)
                {
                    Access = restrictsValues ? null : new DeliveryAccess(ServiceResult.Good)
                };
            }
        }

        /// <summary>
        /// Whether the item checks the access of the subscriber before every value.
        /// </summary>
        internal bool ChecksDeliveries => m_staged != null;

        /// <summary>
        /// Whether reported values wait for the check.
        /// </summary>
        internal bool IsCheckingDelivery
        {
            get
            {
                lock (m_lock)
                {
                    return m_staged is { IsDelivering: true };
                }
            }
        }

        /// <summary>
        /// Reports why the subscriber has no access when the source did not report a value yet.
        /// </summary>
        internal void ReportDeniedAccess()
        {
            StagedDeliveries staged = m_staged!;
            DeliveryScope scope;
            lock (m_lock)
            {
                if (m_isDisposed || MonitoringMode == MonitoringMode.Disabled || staged.HasReported)
                {
                    return;
                }
                staged.HasReported = true;
                staged.IsDelivering = true;
                staged.Waiting = CreateBatchLocked(staged);
                scope = staged.Scope;
            }
            _ = DeliverAsync(staged, scope);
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
            DeliveryScope scope;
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
                AddReportLocked(staged, CreateReportLocked(reported, error, ignoreFilters, initialValue));
                if (staged.IsDelivering)
                {
                    return;
                }
                staged.IsDelivering = true;
                scope = staged.Scope;
            }
            // completes before it returns when the check needs no I/O.
            _ = DeliverAsync(staged, scope);
        }

        /// <summary>
        /// A report with the sampling state that applies to it: the client can change the sampling
        /// interval before the report is delivered.
        /// </summary>
        private Report CreateReportLocked(
            in DataValue value, ServiceResult? error, bool ignoreFilters, bool initialValue)
        {
            return new Report(value, error, ignoreFilters, initialValue)
            {
                ReceivedAt = m_dataChangeQueueHandler?.Now,
                SamplingInterval = m_dataChangeQueueHandler?.Schedule.Interval ?? 0
            };
        }

        /// <summary>
        /// Starts the reports the next check covers.
        /// </summary>
        private ReportBatch CreateBatchLocked(StagedDeliveries staged)
        {
            ReportSelection? previous = staged.Covered?.Expected;
            SampleSchedule schedule = previous?.Schedule ?? m_dataChangeQueueHandler?.Schedule ?? default;
            ReportSelection? continued = null;
            if (previous != null)
            {
                continued = new ReportSelection(previous.LastValue, previous.LastError, schedule);
            }
            else if (staged is { Covered: null, Access: not null })
            {
                continued = new ReportSelection(m_lastValue, m_lastError, schedule);
            }
            return new ReportBatch(staged, continued, schedule);
        }

        /// <summary>
        /// Adds a report to those that wait for the next check, in the steps in which the item
        /// would queue it now. The filter compares it with the value the subscriber saw last, so it
        /// is applied for both cases a batch distinguishes.
        /// </summary>
        private void AddReportLocked(StagedDeliveries staged, in Report report)
        {
            ReportBatch batch = staged.Waiting ??= CreateBatchLocked(staged);
            bool selected = batch.Continued is not { } continued ||
                TrySelect(continued, report with { Value = batch.Access.Restrict(report.Value) });
            if (!staged.RestrictsValues)
            {
                _ = TrySelect(batch.Reported, report);
            }
            else if (IsNews(batch.Reported, report))
            {
                // the check can reveal other bits than the one before, so the changes of the source
                // are kept too. The sampling interval applies to those the subscriber sees.
                batch.Reported.LastValue = report.Value;
                batch.Reported.LastError = report.Error;
                Append(batch.Reported, report, staged.MaxQueueSize);
            }
            if (!selected)
            {
                ServerUtils.ReportFilteredValue(NodeId, Id, report.Value);
            }
        }

        /// <summary>
        /// Whether the filter selects a report.
        /// </summary>
        private bool IsNews(ReportSelection selection, in Report report)
        {
            return report.IgnoreFilters ||
                AlwaysReportUpdates ||
                (report.InitialValue && ServiceResult.IsBad(report.Error)) ||
                ValueChanged(
                    report.Value,
                    report.Error!,
                    selection.LastValue,
                    selection.LastError!,
                    (FilterToUse as DataChangeFilter)!,
                    m_range);
        }

        /// <summary>
        /// Applies the filter and the sampling interval: a value that comes before the next sample
        /// is due replaces the last one.
        /// </summary>
        /// <returns><c>false</c> when the filter skips the value.</returns>
        private bool TrySelect(ReportSelection selection, in Report report)
        {
            if (!IsNews(selection, report))
            {
                return false;
            }
            selection.LastValue = report.Value;
            selection.LastError = report.Error;
            bool tooSoon = false;
            if (report.ReceivedAt is { } now)
            {
                SampleSchedule schedule = selection.Schedule.WithInterval(report.SamplingInterval);
                tooSoon = schedule.IsTooSoon(now);
                selection.Schedule = tooSoon ? schedule : schedule.After(now);
                if (tooSoon && selection.Reports.Last is { } last)
                {
                    last.Value = report with
                    {
                        ReceivedAt = last.Value.ReceivedAt,
                        SamplingInterval = last.Value.SamplingInterval,
                        TooSoon = last.Value.TooSoon,
                        Overflow = last.Value.Overflow || report.Overflow
                    };
                    return true;
                }
            }
            Append(selection, report with { TooSoon = tooSoon }, QueueSize);
            return true;
        }

        /// <summary>
        /// Selects what a subscriber with the given access sees of the reports of a batch, which
        /// follow the value the item queued last. A denied access is reported with its status.
        /// </summary>
        private ReportSelection SelectVisible(ReportBatch batch, in DeliveryAccess access)
        {
            var selection = new ReportSelection(m_lastValue, m_lastError, batch.Schedule);
            if (ServiceResult.IsBad(access.Status))
            {
                DataValue status = ToReportedValue(default, access.Status);
                if (batch.Reported.Reports.Count == 0)
                {
                    _ = TrySelect(selection, CreateReportLocked(status, access.Status, false, initialValue: true));
                }
                foreach (Report report in batch.Reported.Reports)
                {
                    _ = TrySelect(selection, report with { Value = status, Error = access.Status, Overflow = false });
                }
                return selection;
            }
            bool overflow = false;
            foreach (Report report in batch.Reported.Reports)
            {
                overflow |= report.Overflow;
                if (TrySelect(selection, report with { Value = access.Restrict(report.Value), Overflow = overflow }))
                {
                    overflow = false;
                }
            }
            selection.Lost += batch.Reported.Lost;
            selection.OverflowPending = overflow;
            return selection;
        }

        /// <summary>
        /// Adds a report. A loss follows the discard policy of the item and is reported with the
        /// Overflow bit.
        /// </summary>
        private void Append(ReportSelection selection, in Report report, uint limit)
        {
            LinkedList<Report> reports = selection.Reports;
            if (reports.Count < Math.Max(limit, 1))
            {
                reports.AddLast(report);
                return;
            }
            // only a queue with room for more than one value reports a loss.
            if (QueueSize > 1)
            {
                selection.Lost++;
                if (!m_discardOldest)
                {
                    reports.Last!.Value = report with { Overflow = true };
                    return;
                }
            }
            reports.RemoveFirst();
            if (QueueSize > 1 && reports.First is { } oldest)
            {
                oldest.Value = oldest.Value with { Overflow = true };
            }
            reports.AddLast(report);
        }

        /// <summary>
        /// Checks and queues the waiting reports in their order. One check covers the reports that
        /// were added before it started.
        /// </summary>
        private async Task DeliverAsync(StagedDeliveries staged, DeliveryScope scope)
        {
            while (TryCoverWaiting(staged, scope))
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
                        ? await CheckAccessAsync(staged, context, scope.Ended).ConfigureAwait(false)
                        : new DeliveryAccess(StatusCodes.BadUserAccessDenied);
                    QueueCovered(staged, scope, context, access, known);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    m_logger.ValueDeliveryFailed(exception, Id, SubscriptionId);
                    lock (m_lock)
                    {
                        if (ReferenceEquals(staged.Scope, scope))
                        {
                            staged.Complete(null);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Starts the next check, or ends the delivery when nothing waits for one. The reports it
        /// covers leave the waiting ones, so a source that reports faster than the checks complete
        /// cannot displace them.
        /// </summary>
        /// <returns><c>false</c> also when the item was disabled or disposed.</returns>
        private bool TryCoverWaiting(StagedDeliveries staged, DeliveryScope scope)
        {
            lock (m_lock)
            {
                if (!ReferenceEquals(staged.Scope, scope))
                {
                    return false;
                }
                // reports left over from an outdated check come first.
                if (staged.Covered == null)
                {
                    staged.Covered = staged.Waiting;
                    staged.Waiting = null;
                    staged.Covered?.Follow(staged.Delivered);
                }
                if (staged is { Covered: { Expected: null } covered, Access: { } access })
                {
                    // the next batch continues what this one delivers if the access stays the same.
                    covered.Expect(SelectVisible(covered, access), access);
                }
                staged.IsDelivering = staged.Covered != null;
                return staged.IsDelivering;
            }
        }

        /// <summary>
        /// Runs the check. One that fails denies the access.
        /// </summary>
        private static async ValueTask<DeliveryAccess> CheckAccessAsync(
            StagedDeliveries staged,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            try
            {
                return await staged.Check(context, cancellationToken).ConfigureAwait(false);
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
        /// Queues what the subscriber may see of the reports the check covers. They need a new check
        /// when the identity of the subscriber changed meanwhile. The reports of a subscriber without
        /// grants are dropped.
        /// </summary>
        private void QueueCovered(
            StagedDeliveries staged,
            DeliveryScope scope,
            OperationContext context,
            in DeliveryAccess access,
            bool known)
        {
            lock (m_lock)
            {
                if (!ReferenceEquals(staged.Scope, scope) || staged.Covered is not { } batch)
                {
                    return;
                }
                if (!TryAdmitLocked(context))
                {
                    if (!known)
                    {
                        staged.Complete(null);
                    }
                    return;
                }
                // drops what another identity was to see, before the selection depends on it.
                EnsureNotificationAuthorizationLocked();

                bool denied = ServiceResult.IsBad(access.Status);
                ReportSelection selection =
                    !denied &&
                    batch.Expected is { } expected &&
                    batch.Access.WritableAttributes == access.WritableAttributes
                        ? expected
                        : SelectVisible(batch, access);
                foreach (Report report in selection.Reports)
                {
                    m_overflowPending |= report.Overflow && QueueSize > 1;
                    QueueValueCore(
                        report.Value,
                        report.Error,
                        ignoreFilters: true,
                        report.InitialValue,
                        tooSoon: report.TooSoon);
                }
                if (!NotificationAuthorization.IsCurrent(context.Session, context.NotificationAuthorization))
                {
                    // also restarts the batch, which needs a new check.
                    ClearQueuedNotifications();
                    return;
                }
                m_overflowPending |= selection.OverflowPending && QueueSize > 1;
                if (m_dataChangeQueueHandler is { } queue)
                {
                    queue.Schedule = selection.Schedule.WithInterval(queue.Schedule.Interval);
                }
                for (int ii = 0; ii < selection.Lost; ii++)
                {
                    QueueOverflowHandler();
                }
                if (!denied)
                {
                    staged.Access = access;
                }
                staged.Complete(selection);
                // the next batch needs the state after the last report only.
                selection.Reports.Clear();
            }
        }

        /// <summary>
        /// Something the source reported.
        /// </summary>
        private readonly record struct Report(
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
            /// The sampling interval at that time.
            /// </summary>
            public long SamplingInterval { get; init; }

            /// <summary>
            /// Whether the value came before the next sample was due, so it replaces the last one
            /// that is still in the queue.
            /// </summary>
            public bool TooSoon { get; init; }

            /// <summary>
            /// Whether values before this one were lost.
            /// </summary>
            public bool Overflow { get; init; }
        }

        /// <summary>
        /// The reports that remain after the filter, the sampling interval and the discard policy,
        /// oldest first; never more than the queue of the item holds.
        /// </summary>
        private sealed class ReportSelection(DataValue lastValue, ServiceResult? lastError, SampleSchedule schedule)
        {
            public LinkedList<Report> Reports { get; } = new();

            /// <summary>
            /// The last value the filter selected, or the one the subscriber saw before.
            /// </summary>
            public DataValue LastValue { get; set; } = lastValue;

            /// <summary>
            /// The error of <see cref="LastValue"/>.
            /// </summary>
            public ServiceResult? LastError { get; set; } = lastError;

            /// <summary>
            /// When the next sample is due.
            /// </summary>
            public SampleSchedule Schedule { get; set; } = schedule;

            /// <summary>
            /// The number of values the discard policy dropped.
            /// </summary>
            public int Lost { get; set; }

            /// <summary>
            /// Whether values after the last one were lost, which the next value has to report.
            /// </summary>
            public bool OverflowPending { get; set; }
        }

        /// <summary>
        /// The reports one check covers.
        /// </summary>
        /// <remarks>
        /// The filter compares a value with the last one the subscriber saw. Whether that is the
        /// last value of the batch before is not known until the check of that batch completes, so
        /// the batch is ready for both outcomes.
        /// </remarks>
        private sealed class ReportBatch
        {
            /// <summary>
            /// Starts a batch.
            /// </summary>
            /// <param name="staged">The deliveries it is part of.</param>
            /// <param name="continued">
            /// Continues what the subscriber saw last if nothing changes until the check, or null when
            /// that is not known.
            /// </param>
            /// <param name="schedule">When the next sample is due.</param>
            public ReportBatch(StagedDeliveries staged, ReportSelection? continued, SampleSchedule schedule)
            {
                m_follows = staged.Covered != null;
                m_previous = staged.Covered?.Expected;
                m_restrictsValues = staged.RestrictsValues;
                Access = staged.Access ?? default;
                Continued = continued;
                Reported = new ReportSelection(default, null, schedule);
                Schedule = schedule;
            }

            /// <summary>
            /// What remains when the subscriber saw the values before the batch; null when it did not.
            /// </summary>
            public ReportSelection? Continued { get; private set; }

            /// <summary>
            /// The access for which <see cref="Continued"/> was selected.
            /// </summary>
            public DeliveryAccess Access { get; private set; }

            /// <summary>
            /// What remains when the subscriber did not see the values before the batch, so the first
            /// one is news. For the UserWriteMask it is every change of the source, from which
            /// <see cref="SelectVisible"/> selects.
            /// </summary>
            public ReportSelection Reported { get; }

            /// <summary>
            /// When the first sample of the batch is due.
            /// </summary>
            public SampleSchedule Schedule { get; private set; }

            /// <summary>
            /// The selection the batch delivers if the access does not change; null when it is not
            /// known yet.
            /// </summary>
            public ReportSelection? Expected => Continued ?? (m_restrictsValues ? null : Reported);

            /// <summary>
            /// Takes over what the check of the batch before delivered.
            /// </summary>
            public void Follow(ReportSelection? delivered)
            {
                if (!m_follows)
                {
                    return;
                }
                Schedule = delivered?.Schedule ?? Schedule;
                if (m_previous == null || !ReferenceEquals(m_previous, delivered))
                {
                    Restart();
                }
            }

            /// <summary>
            /// Sets the selection the batch delivers if the access does not change.
            /// </summary>
            public void Expect(ReportSelection selection, in DeliveryAccess access)
            {
                Continued = selection;
                Access = access;
            }

            /// <summary>
            /// Does not rely on what the subscriber saw before the batch.
            /// </summary>
            public void Restart()
            {
                Continued = null;
            }

            private readonly bool m_follows;
            private readonly ReportSelection? m_previous;
            private readonly bool m_restrictsValues;
        }

        /// <summary>
        /// The time in which the checks of an item are of use: until it is disabled or disposed.
        /// </summary>
        private sealed class DeliveryScope : IDisposable
        {
            public DeliveryScope()
            {
                Ended = m_ended.Token;
            }

            /// <summary>
            /// Cancelled when the scope ends.
            /// </summary>
            public CancellationToken Ended { get; }

            /// <summary>
            /// Ends the scope. The check under way continues on another thread, because the caller
            /// holds the lock of the item.
            /// </summary>
            public void Dispose()
            {
                _ = EndAsync();
            }

            private async Task EndAsync()
            {
                await m_ended.CancelAsync().ConfigureAwait(false);
                m_ended.Dispose();
            }

            private readonly CancellationTokenSource m_ended = new();
        }

        /// <summary>
        /// The access check of an item and the reports that wait for it, guarded by the lock of the
        /// item.
        /// </summary>
        private sealed class StagedDeliveries(
            ISession? session,
            uint maxQueueSize,
            bool restrictsValues,
            Func<OperationContext, CancellationToken, ValueTask<DeliveryAccess>> check)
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
            /// Whether the check decides what the subscriber sees of a value, as for the
            /// UserWriteMask, and not only whether it sees the value.
            /// </summary>
            public bool RestrictsValues { get; } = restrictsValues;

            /// <summary>
            /// Checks the access for the context of the subscriber.
            /// </summary>
            public Func<OperationContext, CancellationToken, ValueTask<DeliveryAccess>> Check { get; } = check;

            /// <summary>
            /// The reports the check under way covers.
            /// </summary>
            public ReportBatch? Covered { get; set; }

            /// <summary>
            /// The reports that wait for the next check.
            /// </summary>
            public ReportBatch? Waiting { get; set; }

            /// <summary>
            /// The selection the subscriber saw last; null when it saw something else since then.
            /// </summary>
            public ReportSelection? Delivered { get; private set; }

            /// <summary>
            /// Replaced when the item is disabled or disposed, so a check that is under way then has
            /// no effect and does not hold up later ones.
            /// </summary>
            public DeliveryScope Scope { get; private set; } = new();

            /// <summary>
            /// The access the last check allowed; null when that is not known yet and
            /// <see cref="RestrictsValues"/>.
            /// </summary>
            public DeliveryAccess? Access { get; set; }

            /// <summary>
            /// Whether the reports are being delivered.
            /// </summary>
            public bool IsDelivering { get; set; }

            /// <summary>
            /// Whether anything was reported for the item.
            /// </summary>
            public bool HasReported { get; set; }

            /// <summary>
            /// Completes the reports the check covered.
            /// </summary>
            public void Complete(ReportSelection? delivered)
            {
                Covered = null;
                Delivered = delivered;
            }

            /// <summary>
            /// The subscriber does not see what the item queued before.
            /// </summary>
            public void Forget()
            {
                Delivered = null;
                Covered?.Restart();
                Waiting?.Restart();
            }

            /// <summary>
            /// Drops the reports and ends the check under way.
            /// </summary>
            public void Reset()
            {
                if (!IsDelivering)
                {
                    return;
                }
                IsDelivering = false;
                Waiting = null;
                Complete(null);
                DeliveryScope ended = Scope;
                Scope = new DeliveryScope();
                ended.Dispose();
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
