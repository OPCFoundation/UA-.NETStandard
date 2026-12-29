// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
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
        /// Such an item calculates no aggregates. The check also reads an attribute whose value
        /// depends on the user, because the source cannot know the value for the subscriber.
        /// </remarks>
        /// <param name="session">
        /// The session that creates the item. The item does not know it before it is part of its
        /// subscription, and does not keep it afterwards.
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
                m_staged = new StagedDeliveries(
                    session, maxQueueSize, MonitoredReadAuthorization.DependsOnUser(AttributeId), check);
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
            SampleSchedule schedule = m_dataChangeQueueHandler?.Schedule ?? default;
            return staged.Covered is { } previous
                ? new ReportBatch(previous, schedule)
                : new ReportBatch(new ReportSelection(m_lastValue, m_lastError, schedule));
        }

        /// <summary>
        /// Adds a report to those that wait for the next check, in the steps in which the item
        /// would queue it now. The steps depend on what the subscriber saw last and on when the last
        /// sample was, so they are applied for every case a batch distinguishes.
        /// </summary>
        private void AddReportLocked(StagedDeliveries staged, in Report report)
        {
            ReportBatch batch = staged.Waiting ??= CreateBatchLocked(staged);
            if (staged.ReadsValue)
            {
                // the check reads the value once for all reports it covers.
                LinkedList<Report> reports = batch.Reported.Reports;
                if (reports.First is { } first)
                {
                    first.Value = first.Value with
                    {
                        IgnoreFilters = first.Value.IgnoreFilters || report.IgnoreFilters,
                        InitialValue = first.Value.InitialValue || report.InitialValue
                    };
                }
                else
                {
                    reports.AddLast(report);
                }
                return;
            }
            bool selected = TrySelect(batch.Expected, report);
            foreach (ReportSelection alternative in batch.Alternatives)
            {
                _ = TrySelect(alternative, report);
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
                report.IsRequired ||
                ValueChanged(
                    report.Value,
                    report.Error!,
                    selection.LastValue,
                    selection.LastError!,
                    (FilterToUse as DataChangeFilter)!,
                    m_range);
        }

        /// <summary>
        /// Selects a report when the filter does.
        /// </summary>
        /// <returns><c>false</c> when the filter skips the value.</returns>
        private bool TrySelect(ReportSelection selection, in Report report)
        {
            if (!IsNews(selection, report))
            {
                return false;
            }
            Select(selection, report);
            return true;
        }

        /// <summary>
        /// Selects a report and applies the sampling interval: a value that comes before the next
        /// sample is due replaces the last one. A required report is no sample.
        /// </summary>
        private void Select(ReportSelection selection, in Report report)
        {
            selection.LastValue = report.Value;
            selection.LastError = report.Error;
            bool tooSoon = false;
            if (!report.IsRequired && report.ReceivedAt is { } now)
            {
                SampleSchedule schedule = selection.Schedule.WithInterval(report.SamplingInterval);
                tooSoon = schedule.IsTooSoon(now);
                selection.Schedule = tooSoon ? schedule : schedule.After(now);
                if (tooSoon && selection.Reports.Last is { Value.IsRequired: false } last)
                {
                    last.Value = report with
                    {
                        ReceivedAt = last.Value.ReceivedAt,
                        SamplingInterval = last.Value.SamplingInterval,
                        TooSoon = last.Value.TooSoon,
                        Overflow = last.Value.Overflow || report.Overflow
                    };
                    return;
                }
            }
            Append(selection, report with { TooSoon = tooSoon });
        }

        /// <summary>
        /// Selects the one report that stands for all of a batch, after the value the item queued
        /// last: the status of a denied access, or the value the check read for the subscriber.
        /// </summary>
        /// <remarks>
        /// The first status in place of a value has to reach the client, whichever way the source
        /// reported the value; see <see cref="TryKeepLocked"/> for one that finds no room in the
        /// queue. After any status the sampling starts anew, so the value of a subscriber who regains
        /// the access is neither delayed nor taken for the same sample.
        /// </remarks>
        private ReportSelection SelectOutcome(ReportBatch batch, in DeliveryAccess access)
        {
            var selection = new ReportSelection(m_lastValue, m_lastError, batch.Schedule);
            Report? first = batch.Reported.Reports.First?.Value;
            if (!ServiceResult.IsBad(access.Status))
            {
                DataValue value = ToReportedValue(access.Value, null);
                if (first is { } report &&
                    !TrySelect(selection, report with { Value = value, Error = null }))
                {
                    ServerUtils.ReportFilteredValue(NodeId, Id, value);
                }
                return selection;
            }
            // the filter does not apply: neither how often the source reports nor whether it asks
            // to report every value may show while the subscriber has no access.
            DataValue status = ToReportedValue(default, access.Status);
            if (!m_lastValue.WrappedValue.IsNull || m_lastValue.StatusCode != status.StatusCode)
            {
                Report denial = first ??
                    CreateReportLocked(status, access.Status, ignoreFilters: false, initialValue: true);
                Select(selection, denial with
                {
                    Value = status,
                    Error = access.Status,
                    InitialValue = denial.InitialValue || m_lastValue.IsNull,
                    Overflow = false
                });
            }
            selection.Schedule = selection.Schedule.Restart();
            return selection;
        }

        /// <summary>
        /// Adds a report. A loss follows the discard policy of the item and is reported with the
        /// Overflow bit. A required report is never lost.
        /// </summary>
        private void Append(ReportSelection selection, in Report report)
        {
            LinkedList<Report> reports = selection.Reports;
            if (reports.Count < Math.Max(QueueSize, 1))
            {
                reports.AddLast(report);
                return;
            }
            // only a queue with room for more than one value reports a loss.
            if (QueueSize > 1)
            {
                selection.Lost++;
                LinkedListNode<Report> displaced = m_discardOldest ? reports.First! : reports.Last!;
                if (displaced.Value.IsRequired)
                {
                    displaced.Value = displaced.Value with { Overflow = true };
                    return;
                }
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
        /// were added before it started. The source, whose node manager runs the check, is not taken
        /// down before the reports are queued; what a source that is gone reported is dropped.
        /// </summary>
        private async Task DeliverAsync(StagedDeliveries staged, DeliveryScope scope)
        {
            while (TryCoverWaiting(staged, scope))
            {
                try
                {
                    bool admitted = NodeManagerEventSources.TryCaptureItemEmission(
                        m_server,
                        NodeManager,
                        Generation,
                        out NodeManagerEventSources.SourceEmissionAdmission? emission);
                    using var emissionLease = emission;
                    if (!admitted)
                    {
                        DropCovered(staged, scope);
                        continue;
                    }
                    ISession? session = GetSubscriberSession(staged);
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
                    DropCovered(staged, scope);
                }
            }
        }

        /// <summary>
        /// The session whose access counts: the one that creates the item until the item is part of its
        /// subscription, then the one the subscription currently has.
        /// </summary>
        private ISession? GetSubscriberSession(StagedDeliveries staged)
        {
            lock (m_lock)
            {
                if (m_subscription == null)
                {
                    return staged.CreatingSession;
                }
            }
            return Session;
        }

        private void DropCovered(StagedDeliveries staged, DeliveryScope scope)
        {
            lock (m_lock)
            {
                if (ReferenceEquals(staged.Scope, scope))
                {
                    staged.Complete(null);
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
                QueueKeptReportsLocked();

                bool isDenied = ServiceResult.IsBad(access.Status);
                bool isRecovered = staged.IsDenied && !isDenied;
                ReportSelection selection = staged.ReadsValue || isDenied
                    ? SelectOutcome(batch, access)
                    : batch.Expected;
                if (isDenied)
                {
                    staged.IsDenied = true;
                }
                else if (isRecovered && selection.Reports.Count != 0)
                {
                    // the status in place of a value was no sample, so it does not hold back the
                    // first value of a subscriber who regained the access.
                    staged.IsDenied = false;
                    m_nextSamplingTime = Math.Min(
                        m_nextSamplingTime, m_timeProvider.GetTimestampMilliseconds());
                }
                foreach (Report report in selection.Reports)
                {
                    m_overflowPending |= report.Overflow && QueueSize > 1;
                    if (!TryKeepLocked(staged, report, isDenied, isRecovered))
                    {
                        QueueValueCore(
                            report.Value,
                            report.Error,
                            ignoreFilters: true,
                            report.InitialValue,
                            tooSoon: report.TooSoon,
                            isReportedValue: true);
                    }
                    // the values after the first one follow the discard policy.
                    isRecovered = false;
                }
                if (!NotificationAuthorization.IsCurrent(context.Session, context.NotificationAuthorization))
                {
                    // also restarts the batch, which needs a new check.
                    ClearQueuedNotifications();
                    return;
                }
                if (m_dataChangeQueueHandler is { } queue)
                {
                    queue.Schedule = selection.Schedule.WithInterval(queue.Schedule.Interval);
                }
                for (int ii = 0; ii < selection.Lost; ii++)
                {
                    QueueOverflowHandler();
                }
                QueueKeptReportsLocked();
                staged.Complete(selection);
                // the next batch needs the state after the last report only.
                selection.Reports.Clear();
            }
        }

        /// <summary>
        /// Keeps a report until the queue has room. An entry that is never discarded can take the room
        /// of the status of a denied access, or of the first value of a subscriber who regained the
        /// access. The source does not know that the client was not told, so it need not report again.
        /// That value also must not replace the status, which is the last entry of a queue that discards
        /// the newest one.
        /// </summary>
        /// <returns><c>false</c> when the report goes to the queue at once.</returns>
        private bool TryKeepLocked(StagedDeliveries staged, in Report report, bool isDenied, bool isRecovered)
        {
            if (m_dataChangeQueueHandler is not { } queue ||
                m_isDeleted ||
                m_valuePublication != null ||
                !CanQueueSourceEmission())
            {
                return false;
            }
            bool isBlocked =
                (isDenied && queue.HasRequiredValues) ||
                (isRecovered && queue.IsFull && (queue.HasRequiredValues || !m_discardOldest));
            // what is kept already comes first.
            if (!isBlocked && !staged.HasKept)
            {
                return false;
            }
            if (staged.Keep(new KeptReport(report.Value, report.Error, m_overflowPending), isDenied, report.TooSoon))
            {
                QueueOverflowHandler();
            }
            m_overflowPending = false;
            m_lastValue = report.Value;
            m_lastValueOptional = OmitValueOnResponseOverflow;
            m_lastError = report.Error;
            m_readyToPublish = true;
            m_readyToTrigger = true;
            SignalReady();
            return true;
        }

        /// <summary>
        /// Queues the reports that were kept, as far as there is room. The caller holds the lock.
        /// </summary>
        private void QueueKeptReportsLocked()
        {
            if (m_staged is not { HasKept: true } staged)
            {
                return;
            }
            if (m_dataChangeQueueHandler is not { } queue)
            {
                // without a queue the client gets the last value.
                staged.ForgetKept();
                return;
            }
            while (!queue.IsFull && staged.TryTakeKept(out KeptReport kept))
            {
                DataValue value = kept.Value;
                ServiceResult error = kept.Error!;
                if (kept.Overflow)
                {
                    DataChangeQueueHandler.SetOverflowBit(ref value, ref error);
                }
                queue.QueueSample(value, error, tooSoon: false, OmitValueOnResponseOverflow);
            }
        }

        /// <summary>
        /// A report that waits for room in the queue.
        /// </summary>
        private readonly record struct KeptReport(DataValue Value, ServiceResult? Error, bool Overflow);

        /// <summary>
        /// Something the source reported, with a value of <see cref="ToReportedValue"/>.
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

            /// <summary>
            /// Whether it tells that the item has no first value. The queue takes it without
            /// sampling and never discards it.
            /// </summary>
            public bool IsRequired => InitialValue && ServiceResult.IsBad(Error);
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
            /// Starts a selection for the reports that follow.
            /// </summary>
            public ReportSelection Continue()
            {
                return new ReportSelection(LastValue, LastError, Schedule);
            }
        }

        /// <summary>
        /// The reports one check covers.
        /// </summary>
        /// <remarks>
        /// The filter compares a value with the last one the subscriber saw, and the sampling
        /// interval starts at the last sample. Whether that is the last value of the batch before is
        /// not known until the check of that batch completes, so the batch is ready for each outcome.
        /// </remarks>
        private sealed class ReportBatch
        {
            /// <summary>
            /// Starts a batch while no other one is being checked.
            /// </summary>
            /// <param name="continued">Continues what the item queued last.</param>
            public ReportBatch(ReportSelection continued)
            {
                Schedule = continued.Schedule;
                Reported = new ReportSelection(default, null, Schedule.Restart());
                Expected = continued;
                Alternatives = [Reported];
            }

            /// <summary>
            /// Starts a batch while the one before it is being checked.
            /// </summary>
            /// <param name="previous">The batch being checked.</param>
            /// <param name="schedule">When the next sample is due without that batch.</param>
            public ReportBatch(ReportBatch previous, SampleSchedule schedule)
            {
                Schedule = schedule.Restart();
                Reported = new ReportSelection(default, null, Schedule);
                Expected = previous.Expected.Continue();
                m_outcomes.Add((previous.Expected, Expected));
                if (!ReferenceEquals(previous.Expected, previous.Reported))
                {
                    m_outcomes.Add((previous.Reported, previous.Reported.Continue()));
                }
                Alternatives = [Reported, .. m_outcomes.Skip(1).Select(outcome => outcome.Next)];
            }

            /// <summary>
            /// The selection the batch delivers if the subscriber has access and nothing changes
            /// until the check.
            /// </summary>
            public ReportSelection Expected { get; private set; }

            /// <summary>
            /// The selections the batch could deliver instead.
            /// </summary>
            public IReadOnlyList<ReportSelection> Alternatives { get; private set; }

            /// <summary>
            /// What remains when the subscriber did not see the values before the batch, so the first
            /// one is news and a sample. When the check reads the value, it is one report without a
            /// selection.
            /// </summary>
            public ReportSelection Reported { get; }

            /// <summary>
            /// When the first sample of the batch is due.
            /// </summary>
            public SampleSchedule Schedule { get; private set; }

            /// <summary>
            /// Takes over what the check of the batch before delivered.
            /// </summary>
            public void Follow(ReportSelection? delivered)
            {
                if (m_outcomes.Count == 0)
                {
                    return;
                }
                ReportSelection? next = m_outcomes
                    .Find(outcome => ReferenceEquals(outcome.Previous, delivered)).Next;
                Settle(next ?? Reported, delivered?.Schedule ?? Schedule);
            }

            /// <summary>
            /// Does not rely on what the subscriber saw before the batch.
            /// </summary>
            public void Restart()
            {
                Settle(Reported, Schedule.Restart());
            }

            private void Settle(ReportSelection expected, SampleSchedule schedule)
            {
                Schedule = schedule;
                Expected = expected;
                Alternatives = ReferenceEquals(expected, Reported) ? [] : [Reported];
                m_outcomes.Clear();
            }

            /// <summary>
            /// What the check of the batch before can deliver, with the selection that continues it.
            /// </summary>
            private readonly List<(ReportSelection Previous, ReportSelection Next)> m_outcomes = [];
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
            ISession? creatingSession,
            uint maxQueueSize,
            bool readsValue,
            Func<OperationContext, CancellationToken, ValueTask<DeliveryAccess>> check)
        {
            /// <summary>
            /// The session that creates the item. Null once the item is part of its subscription, which
            /// can outlive the session or get another one.
            /// </summary>
            public ISession? CreatingSession { get; private set; } = creatingSession;

            /// <summary>
            /// The largest queue the source can give the item.
            /// </summary>
            public uint MaxQueueSize { get; } = maxQueueSize;

            /// <summary>
            /// Whether the check reads the value for the subscriber, so a report only tells that
            /// the value changed.
            /// </summary>
            public bool ReadsValue { get; } = readsValue;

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
            /// Whether the reports are being delivered.
            /// </summary>
            public bool IsDelivering { get; set; }

            /// <summary>
            /// Whether anything was reported for the item.
            /// </summary>
            public bool HasReported { get; set; }

            /// <summary>
            /// Whether the subscriber had no access and got no value since then.
            /// </summary>
            public bool IsDenied { get; set; }

            /// <summary>
            /// The session of the subscription counts from now on.
            /// </summary>
            public void ReleaseCreatingSession()
            {
                CreatingSession = null;
            }

            /// <summary>
            /// Completes the reports the check covered.
            /// </summary>
            public void Complete(ReportSelection? delivered)
            {
                Covered = null;
                Delivered = delivered;
            }

            /// <summary>
            /// Whether reports wait for room in the queue.
            /// </summary>
            public bool HasKept => m_keptDenial != null || m_keptValue != null;

            /// <summary>
            /// Keeps a report: the status of a denied access, and the newest value after it.
            /// </summary>
            /// <returns>Whether a value was lost.</returns>
            public bool Keep(in KeptReport report, bool isDenied, bool isSameSample)
            {
                bool isLost = m_keptValue != null && !isSameSample;
                KeptReport kept = report with
                {
                    Overflow = report.Overflow || isLost || m_keptValue is { Overflow: true }
                };
                if (isDenied)
                {
                    m_keptDenial = kept with { Overflow = kept.Overflow || m_keptDenial is { Overflow: true } };
                    m_keptValue = null;
                }
                else
                {
                    m_keptValue = kept;
                }
                return isLost;
            }

            /// <summary>
            /// Takes the oldest report that waits for room.
            /// </summary>
            public bool TryTakeKept(out KeptReport report)
            {
                KeptReport? kept = m_keptDenial ?? m_keptValue;
                if (m_keptDenial != null)
                {
                    m_keptDenial = null;
                }
                else
                {
                    m_keptValue = null;
                }
                report = kept.GetValueOrDefault();
                return kept != null;
            }

            /// <summary>
            /// Drops the reports that wait for room.
            /// </summary>
            public void ForgetKept()
            {
                m_keptDenial = null;
                m_keptValue = null;
            }

            /// <summary>
            /// The subscriber does not see what the item queued before.
            /// </summary>
            public void Forget()
            {
                ForgetKept();
                Delivered = null;
                // the waiting reports still follow those the check covers.
                (Covered ?? Waiting)?.Restart();
            }

            /// <summary>
            /// Drops the reports and ends the check under way.
            /// </summary>
            public void Reset()
            {
                ForgetKept();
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

            private KeptReport? m_keptDenial;
            private KeptReport? m_keptValue;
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
    /// <param name="Value">
    /// What the subscriber reads, for an attribute whose value depends on the user.
    /// </param>
    internal readonly record struct DeliveryAccess(ServiceResult Status, DataValue Value = default);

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
