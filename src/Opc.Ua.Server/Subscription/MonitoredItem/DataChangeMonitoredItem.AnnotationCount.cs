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
        /// Defers an AnnotationCount interval until the annotations of the node are read.
        /// </summary>
        /// <remarks>
        /// Part 13 §5.4.3.20: AnnotationCount counts Annotations, which are not in the data stream
        /// the calculator is fed. The calculator supplies the interval and the extent of the raw
        /// data; the count comes from the annotation history, which is read outside the item lock.
        /// The lock is held by the caller.
        /// </remarks>
        /// <param name="value">
        /// The processed value; its timestamps are the start and the end of the interval.
        /// </param>
        /// <returns>False if the value has to be queued as it is.</returns>
        private bool TryQueueAnnotationCount(in DataValue value)
        {
            if (FilterToUse is not ServerAggregateFilter filter ||
                filter.AggregateType != ObjectIds.AggregateFunction_AnnotationCount ||
                AggregateFilter?.Calculator is not CountAggregateCalculator calculator)
            {
                return false;
            }

            // Without annotations the value is final. Intervals that waited for a previous source
            // are queued first, so later ones follow them.
            if (m_pendingAnnotationCounts == null &&
                NodeManager != null &&
                NodeManager is not IAnnotationTimestampSource)
            {
                return false;
            }

            PendingAnnotationCounts pending = m_pendingAnnotationCounts ??= new PendingAnnotationCounts();
            pending.Intervals.Add(new AnnotationInterval(
                value.SourceTimestamp,
                value.ServerTimestamp,
                calculator.StartOfData,
                calculator.EndOfData));

            LimitPendingIntervals(pending.Intervals);
            StartAnnotationRead();
            return true;
        }

        /// <summary>
        /// Starts to read the annotations of the pending intervals if no read runs. The intervals
        /// wait while the item has no source or no subscription: the subscription supplies the
        /// user and the channel the read is authorized for, and it is assigned after the initial
        /// history was queued. The lock is held by the caller.
        /// </summary>
        private void StartAnnotationRead()
        {
            if (m_pendingAnnotationCounts is not { IsReading: false } pending || !CanReadAnnotations(pending))
            {
                return;
            }

            pending.IsReading = true;

            // the read belongs to the item and not to the request that completed the interval.
            using AsyncFlowControl? flow = ExecutionContext.IsFlowSuppressed()
                ? null
                : ExecutionContext.SuppressFlow();
            _ = Task.Run(() => ReadAnnotationCountsAsync(pending));
        }

        /// <summary>
        /// Keeps what the queue of the item can hold, so a slow historian cannot grow the list.
        /// </summary>
        private void LimitPendingIntervals(List<AnnotationInterval> intervals)
        {
            while (intervals.Count > Math.Max(QueueSize, 1))
            {
                DiscardPendingInterval(intervals);
            }
        }

        /// <summary>
        /// Discards an interval like the queue of the item does: the loss is counted, and the
        /// value next to the discarded one has the Overflow bit (Part 4 §5.13.1.5). The bit is set
        /// here because the queue can have room again when the counts are queued. A queue with a
        /// size of 1 reports no overflow (Part 4 §7.38.1).
        /// </summary>
        private void DiscardPendingInterval(List<AnnotationInterval> intervals)
        {
            int discarded = m_discardOldest ? 0 : intervals.Count - 2;
            intervals.RemoveAt(discarded);
            if (QueueSize > 1)
            {
                intervals[discarded] = intervals[discarded] with { Overflow = true };
                QueueOverflowHandler();
            }
        }

        /// <summary>
        /// Reads the annotations of the pending intervals and queues their counts in order, until
        /// no interval is left.
        /// </summary>
        private async Task ReadAnnotationCountsAsync(PendingAnnotationCounts pending)
        {
            while (true)
            {
                List<AnnotationInterval> intervals;
                AnnotationSource source;
                lock (m_lock)
                {
                    if (!CanReadAnnotations(pending))
                    {
                        pending.IsReading = false;
                        return;
                    }

                    intervals = pending.Intervals;
                    pending.Intervals = [];
                    source = new AnnotationSource(NodeManager, Generation, ManagerHandle, m_sourceRevision);
                }

                List<DataValue>? counts = await ReadWithDeadlineAsync(pending, source, intervals)
                    .ConfigureAwait(false);

                lock (m_lock)
                {
                    EnsureNotificationAuthorizationLocked();
                    if (!IsCurrentPending(pending))
                    {
                        pending.IsReading = false;
                        return;
                    }

                    bool sameSource = !m_isDeleted &&
                        m_sourceRevision == source.Revision &&
                        ReferenceEquals(Generation, source.Generation);
                    if (counts != null && sameSource)
                    {
                        foreach (DataValue count in counts)
                        {
                            // the read delays the intervals, so several can be queued at once.
                            AddValueToQueue(count, null!, isSample: false);
                        }
                        continue;
                    }

                    // The counts were read from, and authorized by, a source the item no longer
                    // has. The intervals are read again from the source that replaces it.
                    pending.Intervals.InsertRange(0, intervals);
                    LimitPendingIntervals(pending.Intervals);
                    if (sameSource)
                    {
                        // the source is being released; the next one starts the read.
                        pending.IsReading = false;
                        return;
                    }
                }
            }
        }

        /// <summary>
        /// Checks that the item still reports the intervals: the filter, the identity and the
        /// monitoring mode they were calculated for are current.
        /// </summary>
        private bool IsCurrentPending(PendingAnnotationCounts pending)
        {
            return ReferenceEquals(m_pendingAnnotationCounts, pending) &&
                !m_isDisposed &&
                m_valuePublication == null;
        }

        /// <summary>
        /// Checks that intervals wait and that the item has the source and the subscriber to read
        /// their annotations.
        /// </summary>
        private bool CanReadAnnotations(PendingAnnotationCounts pending)
        {
            return IsCurrentPending(pending) &&
                pending.Intervals.Count > 0 &&
                !m_isDeleted &&
                NodeManager != null &&
                m_subscription != null;
        }

        /// <summary>
        /// Counts the annotations of the intervals and reports Bad_Timeout for them at the deadline,
        /// also if the historian does not react to the cancellation of its read.
        /// </summary>
        /// <remarks>
        /// A read that outlives its deadline stays the outstanding read of the item, and the next
        /// one starts after it has ended. A historian that hangs is therefore called once per item.
        /// </remarks>
        /// <returns>The counts; null if the source or the pending instance is no longer current.</returns>
        private async Task<List<DataValue>?> ReadWithDeadlineAsync(
            PendingAnnotationCounts pending,
            AnnotationSource source,
            List<AnnotationInterval> intervals)
        {
            Task<List<DataValue>?>? read;
            lock (m_lock)
            {
                read = m_annotationRead;
            }

            try
            {
                if (read != null)
                {
                    await ((Task)read).WaitAsync(AnnotationReadTimeout).ConfigureAwait(false);
                }

                lock (m_lock)
                {
                    // only the current instance starts a read, so there is one at a time.
                    if (!IsCurrentPending(pending))
                    {
                        return null;
                    }

                    read = Task.Run(() => CountAnnotationsAsync(source, intervals));
                    m_annotationRead = read;
                }

                await ((Task)read).WaitAsync(AnnotationReadTimeout).ConfigureAwait(false);
                return await read.ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return CreateBadIntervals(intervals, StatusCodes.BadTimeout);
            }
        }

        /// <summary>
        /// Reads and counts the annotations of the intervals. Does not throw: a failed read is
        /// reported with the intervals. The node manager is held until the historian returns.
        /// </summary>
        /// <returns>The counts; null if the source is no longer available.</returns>
        private async Task<List<DataValue>?> CountAnnotationsAsync(
            AnnotationSource source,
            List<AnnotationInterval> intervals)
        {
            bool admitted = NodeManagerEventSources.TryCaptureItemEmission(
                m_server,
                source.NodeManager,
                source.Generation,
                out NodeManagerEventSources.SourceEmissionAdmission? emission);
            using NodeManagerEventSources.SourceEmissionAdmission? emissionLease = emission;
            if (!admitted || source.Handle == null)
            {
                return null;
            }
            if (source.NodeManager is not IAnnotationTimestampSource annotationSource)
            {
                return CountAnnotations(intervals, AnnotationTimestamps.None);
            }

            try
            {
                using var timeout = new CancellationTokenSource(AnnotationReadTimeout);
                AnnotationTimestamps annotations = await annotationSource.ReadAnnotationTimestampsAsync(
                    this,
                    source.Handle,
                    intervals[0].Start,
                    intervals[^1].End,
                    // surrounding annotations matter only where the raw data does not cover an interval.
                    readBefore: intervals.Exists(interval => interval.StartOfData > interval.Start),
                    readAfter: intervals.Exists(interval => interval.EndOfData < interval.End),
                    timeout.Token).ConfigureAwait(false);
                return CountAnnotations(intervals, annotations);
            }
            catch (ServiceResultException exception)
            {
                return CreateBadIntervals(intervals, exception.StatusCode);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                return CreateBadIntervals(intervals, StatusCodes.BadTimeout);
            }
            catch (Exception exception)
            {
                m_logger.AnnotationCountReadFailed(exception, Id, SubscriptionId);
                return CreateBadIntervals(intervals, StatusCodes.BadUnexpectedError);
            }
        }

        private static List<DataValue> CreateBadIntervals(List<AnnotationInterval> intervals, StatusCode error)
        {
            return intervals.ConvertAll(
                interval => new DataValue(
                    Variant.Null,
                    interval.Overflow ? error.SetOverflow(true) : error,
                    interval.Start,
                    interval.End));
        }

        /// <summary>
        /// Counts the annotations in each interval. The intervals are ascending and include their
        /// start and exclude their end. The status follows from the raw values and the annotations
        /// together, as for a history read.
        /// </summary>
        private static List<DataValue> CountAnnotations(
            List<AnnotationInterval> intervals,
            AnnotationTimestamps annotations)
        {
            List<DateTimeUtc> timestamps = annotations.InRange;
            timestamps.Sort();
            var counts = new List<DataValue>(intervals.Count);
            int index = 0;
            foreach (AnnotationInterval interval in intervals)
            {
                while (index < timestamps.Count && timestamps[index] < interval.Start)
                {
                    index++;
                }

                int first = index;
                while (index < timestamps.Count && timestamps[index] < interval.End)
                {
                    index++;
                }

                DataValue count = CountAggregateCalculator.CreateAnnotationCountValue(
                    index - first,
                    interval.Start,
                    interval.End,
                    annotations.StartOfData < interval.StartOfData ? annotations.StartOfData : interval.StartOfData,
                    annotations.EndOfData > interval.EndOfData ? annotations.EndOfData : interval.EndOfData,
                    forward: true).WithServerTimestamp(interval.End);
                counts.Add(interval.Overflow
                    ? count.WithStatus(count.StatusCode.SetOverflow(true))
                    : count);
            }

            return counts;
        }

        /// <summary>
        /// The source of the item when a read starts.
        /// </summary>
        private readonly record struct AnnotationSource(
            IAsyncNodeManager? NodeManager,
            NodeManagerGenerationReference? Generation,
            NodeHandle? Handle,
            long Revision);

        /// <summary>
        /// A completed interval, the extent of the raw data when it was completed, and whether a
        /// neighbouring interval was discarded.
        /// </summary>
        private readonly record struct AnnotationInterval(
            DateTimeUtc Start,
            DateTimeUtc End,
            DateTimeUtc StartOfData,
            DateTimeUtc EndOfData,
            bool Overflow = false);

        /// <summary>
        /// The AnnotationCount intervals of one calculator that wait for their annotations. A
        /// new filter, identity or monitoring mode drops the instance and with it a running read.
        /// </summary>
        private sealed class PendingAnnotationCounts
        {
            /// <summary>
            /// The intervals, ascending.
            /// </summary>
            public List<AnnotationInterval> Intervals { get; set; } = [];

            /// <summary>
            /// Whether a read runs, which also takes the intervals added meanwhile.
            /// </summary>
            public bool IsReading { get; set; }
        }

        /// <summary>
        /// The deadline of a read of the annotation history.
        /// </summary>
        internal TimeSpan AnnotationReadTimeout { get; set; } = TimeSpan.FromSeconds(30);

        private Task<List<DataValue>?>? m_annotationRead;
        private PendingAnnotationCounts? m_pendingAnnotationCounts;
    }

    /// <summary>
    /// Source-generated log messages of the AnnotationCount aggregate of a monitored item.
    /// </summary>
    internal static partial class DataChangeMonitoredItemAnnotationCountLog
    {
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 19, Level = LogLevel.Error,
            Message = "Reading the annotations of monitored item {MonitoredItemId} of subscription {SubscriptionId} failed.")]
        public static partial void AnnotationCountReadFailed(
            this ILogger logger,
            Exception exception,
            uint monitoredItemId,
            uint subscriptionId);
    }
}
