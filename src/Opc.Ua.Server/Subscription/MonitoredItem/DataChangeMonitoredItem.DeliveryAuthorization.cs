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
                m_staged = new StagedDeliveries(session, maxQueueSize, check);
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
        /// Sets the EURange the item applies together with its next filter with a percent deadband.
        /// </summary>
        internal void PrepareRange(Range range)
        {
            lock (m_lock)
            {
                m_staged!.PreparedRange = range;
            }
        }

        /// <summary>
        /// Drops the prepared EURange unless a later modification prepared another one.
        /// </summary>
        internal void ReleaseRange(Range range)
        {
            lock (m_lock)
            {
                if (ReferenceEquals(m_staged!.PreparedRange, range))
                {
                    m_staged.PreparedRange = null;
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
                AddReportLocked(
                    staged,
                    new Report(reported, error, ignoreFilters, initialValue)
                    {
                        ReceivedAt = m_dataChangeQueueHandler?.Now
                    });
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
        /// Starts the reports the next check covers.
        /// </summary>
        private ReportBatch CreateBatchLocked(StagedDeliveries staged)
        {
            long nextSampleTime = m_dataChangeQueueHandler?.NextSampleTime ?? 0;
            return staged.Covered?.Selected is { } previous
                ? new ReportBatch(previous, previous.LastValue, previous.LastError, previous.NextSampleTime)
                : new ReportBatch(null, m_lastValue, m_lastError, nextSampleTime);
        }

        /// <summary>
        /// Adds a report to those that wait for the next check, in the steps in which the item
        /// would queue it now. The filter compares it with the value the subscriber saw last, so it
        /// is applied for both cases a batch distinguishes.
        /// </summary>
        private void AddReportLocked(StagedDeliveries staged, in Report report)
        {
            ReportBatch batch = staged.Waiting ??= CreateBatchLocked(staged);
            if (AttributeId == Attributes.UserWriteMask)
            {
                // the check decides which bits the subscriber sees, and the filter compares those.
                // They are unknown here, so every report waits.
                batch.Restart();
                Append(batch.Restarted, report, staged.MaxQueueSize);
                return;
            }
            bool changed = TrySelect(batch.Continued, report);
            _ = TrySelect(batch.Restarted, report);
            if (!changed)
            {
                ServerUtils.ReportFilteredValue(NodeId, Id, report.Value);
            }
        }

        /// <summary>
        /// Applies the filter and the sampling interval: a value that comes before the next sample
        /// is due replaces the last one.
        /// </summary>
        /// <returns><c>false</c> when the filter skips the value.</returns>
        private bool TrySelect(ReportSelection selection, in Report report)
        {
            if (!report.IgnoreFilters &&
                !AlwaysReportUpdates &&
                !(report.InitialValue && ServiceResult.IsBad(report.Error)) &&
                !ValueChanged(
                    report.Value,
                    report.Error!,
                    selection.LastValue,
                    selection.LastError!,
                    (FilterToUse as DataChangeFilter)!,
                    m_range))
            {
                return false;
            }
            selection.LastValue = report.Value;
            selection.LastError = report.Error;
            if (m_dataChangeQueueHandler is { } queue && report.ReceivedAt is { } now)
            {
                if (now < selection.NextSampleTime && selection.Reports.Last is { } last)
                {
                    last.Value = report with { ReceivedAt = last.Value.ReceivedAt, Overflow = last.Value.Overflow };
                    return true;
                }
                selection.NextSampleTime = queue.GetNextSampleTime(selection.NextSampleTime, now);
            }
            Append(selection, report, QueueSize);
            return true;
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
                    staged.Covered?.Select(staged.Delivered);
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
        /// Queues what the subscriber may see of the reports the check covers, until the identity of
        /// the subscriber changes: the rest needs a new check. The reports of a subscriber without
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
                ReportSelection selection = denied ? batch.Restarted : batch.Selected;
                if (denied &&
                    selection.Reports.Count == 0 &&
                    !TryQueueReport(new Report(default, null, false, InitialValue: true), context, access) &&
                    known)
                {
                    return;
                }
                while (selection.Reports.First is { } first)
                {
                    if (!TryQueueReport(first.Value, context, access) && known)
                    {
                        return;
                    }
                    selection.Reports.RemoveFirst();
                }
                for (; selection.Lost > 0; selection.Lost--)
                {
                    QueueOverflowHandler();
                }
                staged.Complete(denied ? null : selection);
            }
        }

        /// <summary>
        /// Queues what the subscriber may see of a report.
        /// </summary>
        /// <returns><c>false</c> when the identity changed since the check.</returns>
        private bool TryQueueReport(in Report report, OperationContext context, in DeliveryAccess access)
        {
            bool denied = ServiceResult.IsBad(access.Status);
            m_overflowPending |= report.Overflow && QueueSize > 1;
            // the filter selected the value before, but not the status of a denied access or a mask
            // of which the subscriber sees only a part.
            bool selected = !denied && AttributeId != Attributes.UserWriteMask;
            return QueueValueIfCurrent(
                context,
                denied ? default : access.Restrict(report.Value),
                denied ? access.Status : report.Error,
                ignoreFilters: report.IgnoreFilters || selected,
                initialValue: report.InitialValue,
                receivedAt: report.ReceivedAt);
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
            /// Whether values before this one were lost.
            /// </summary>
            public bool Overflow { get; init; }
        }

        /// <summary>
        /// The reports that remain after the filter, the sampling interval and the discard policy,
        /// oldest first; never more than the queue of the item holds.
        /// </summary>
        private sealed class ReportSelection(DataValue lastValue, ServiceResult? lastError, long nextSampleTime)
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
            /// When the next sample is due, on the clock of the queue.
            /// </summary>
            public long NextSampleTime { get; set; } = nextSampleTime;

            /// <summary>
            /// The number of values the discard policy dropped.
            /// </summary>
            public int Lost { get; set; }
        }

        /// <summary>
        /// The reports one check covers.
        /// </summary>
        /// <remarks>
        /// The filter compares a value with the last one the subscriber saw. Whether that is the
        /// last value of the batch before is not known until the check of that batch completes, so
        /// the batch is ready for both outcomes.
        /// </remarks>
        /// <param name="previous">
        /// The selection the batch continues, or null when it continues what the item queued last.
        /// </param>
        /// <param name="lastValue">The value the subscriber saw last if nothing changes until the check.</param>
        /// <param name="lastError">The error of <paramref name="lastValue"/>.</param>
        /// <param name="nextSampleTime">When the next sample is due, on the clock of the queue.</param>
        private sealed class ReportBatch(
            ReportSelection? previous,
            DataValue lastValue,
            ServiceResult? lastError,
            long nextSampleTime)
        {
            /// <summary>
            /// What remains when the subscriber saw the values before the batch.
            /// </summary>
            public ReportSelection Continued { get; } = new(lastValue, lastError, nextSampleTime);

            /// <summary>
            /// What remains when the subscriber did not see them, so the first value is news. For the
            /// UserWriteMask it is every report.
            /// </summary>
            public ReportSelection Restarted { get; } = new(default, null, nextSampleTime);

            /// <summary>
            /// The selection an allowed access queues.
            /// </summary>
            public ReportSelection Selected { get; private set; } = null!;

            /// <summary>
            /// Decides which selection applies once the check of the batch before has completed.
            /// </summary>
            /// <param name="delivered">The selection the subscriber saw last.</param>
            public void Select(ReportSelection? delivered)
            {
                Selected = !m_restarted && (previous == null || ReferenceEquals(previous, delivered))
                    ? Continued
                    : Restarted;
            }

            /// <summary>
            /// Does not rely on what the subscriber saw before the batch.
            /// </summary>
            public void Restart()
            {
                m_restarted = true;
                Selected = Restarted;
            }

            private bool m_restarted;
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
            /// The EURange that belongs to the filter of a modification under way.
            /// </summary>
            public Range? PreparedRange { get; set; }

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
