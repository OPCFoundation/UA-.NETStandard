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
                NodeManager is not IAnnotationTimestampSource ||
                AggregateFilter?.Calculator is not CountAggregateCalculator calculator)
            {
                return false;
            }

            PendingAnnotationCounts pending = m_pendingAnnotationCounts ??= new PendingAnnotationCounts();
            pending.Intervals.Add(new AnnotationInterval(
                value.SourceTimestamp,
                value.ServerTimestamp,
                calculator.StartOfData,
                calculator.EndOfData));

            // Keep what the queue of the item can hold, so a slow historian cannot grow the list.
            if (pending.Intervals.Count > Math.Max(QueueSize, 1))
            {
                DiscardPendingInterval(pending.Intervals);
            }

            if (!pending.IsReading)
            {
                pending.IsReading = true;

                // the read belongs to the item and not to the request that completed the interval.
                using AsyncFlowControl? flow = ExecutionContext.IsFlowSuppressed()
                    ? null
                    : ExecutionContext.SuppressFlow();
                _ = Task.Run(() => ReadAnnotationCountsAsync(pending));
            }

            return true;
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
                lock (m_lock)
                {
                    if (!CanQueueAnnotationCounts(pending) || pending.Intervals.Count == 0)
                    {
                        pending.IsReading = false;
                        return;
                    }

                    intervals = pending.Intervals;
                    pending.Intervals = [];
                }

                List<DataValue> counts = await ReadWithDeadlineAsync(pending, intervals).ConfigureAwait(false);

                lock (m_lock)
                {
                    EnsureNotificationAuthorizationLocked();
                    if (CanQueueAnnotationCounts(pending))
                    {
                        foreach (DataValue count in counts)
                        {
                            // the read delays the intervals, so several can be queued at once.
                            AddValueToQueue(count, null!, isSample: false);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Checks that the item still reports the intervals: the filter, the identity and the
        /// monitoring mode they were calculated for are current.
        /// </summary>
        private bool CanQueueAnnotationCounts(PendingAnnotationCounts pending)
        {
            return ReferenceEquals(m_pendingAnnotationCounts, pending) &&
                !m_isDisposed &&
                !m_isDeleted &&
                m_valuePublication == null;
        }

        /// <summary>
        /// Counts the annotations of the intervals and reports Bad_Timeout for them at the deadline,
        /// also if the historian does not react to the cancellation of its read.
        /// </summary>
        /// <remarks>
        /// A read that outlives its deadline stays the outstanding read of the item, and the next
        /// one starts after it has ended. A historian that hangs is therefore called once per item.
        /// </remarks>
        private async Task<List<DataValue>> ReadWithDeadlineAsync(
            PendingAnnotationCounts pending,
            List<AnnotationInterval> intervals)
        {
            Task<List<DataValue>>? read;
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
                    if (!CanQueueAnnotationCounts(pending))
                    {
                        return [];
                    }

                    IAsyncNodeManager? nodeManager = NodeManager;
                    NodeManagerGenerationReference? generation = Generation;
                    NodeHandle? handle = ManagerHandle;
                    read = Task.Run(() => CountAnnotationsAsync(nodeManager, generation, handle, intervals));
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
        private async Task<List<DataValue>> CountAnnotationsAsync(
            IAsyncNodeManager? nodeManager,
            NodeManagerGenerationReference? generation,
            NodeHandle? handle,
            List<AnnotationInterval> intervals)
        {
            bool admitted = NodeManagerEventSources.TryCaptureItemEmission(
                m_server,
                nodeManager,
                generation,
                out NodeManagerEventSources.SourceEmissionAdmission? emission);
            using NodeManagerEventSources.SourceEmissionAdmission? emissionLease = emission;
            if (!admitted || handle == null || nodeManager is not IAnnotationTimestampSource source)
            {
                return [];
            }

            try
            {
                using var timeout = new CancellationTokenSource(AnnotationReadTimeout);
                AnnotationTimestamps annotations = await source.ReadAnnotationTimestampsAsync(
                    this,
                    handle,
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

        private Task<List<DataValue>>? m_annotationRead;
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
