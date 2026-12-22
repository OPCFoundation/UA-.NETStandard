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
        /// the calculator is fed. The calculator supplies the interval and its status with a count
        /// of 0, and the count comes from the annotation history, which is read outside the item
        /// lock. The lock is held by the caller.
        /// </remarks>
        /// <param name="value">
        /// The processed value; its timestamps are the start and the end of the interval.
        /// </param>
        /// <returns>False if the value has to be queued as it is.</returns>
        private bool TryQueueAnnotationCount(in DataValue value)
        {
            if (FilterToUse is not ServerAggregateFilter filter ||
                filter.AggregateType != ObjectIds.AggregateFunction_AnnotationCount ||
                NodeManager is not IAnnotationTimestampSource)
            {
                return false;
            }

            PendingAnnotationCounts pending = m_pendingAnnotationCounts ??= new PendingAnnotationCounts();
            pending.Intervals.Add(value);

            // Keep what the queue of the item can hold plus one value that makes it overflow, so
            // a slow historian cannot grow the list and the client still sees the Overflow bit.
            if (pending.Intervals.Count > (long)Math.Max(QueueSize, 1) + 1)
            {
                pending.Intervals.RemoveAt(m_discardOldest ? 0 : pending.Intervals.Count - 2);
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
        /// Reads the annotations of the pending intervals and queues their counts in order, until
        /// no interval is left.
        /// </summary>
        private async Task ReadAnnotationCountsAsync(PendingAnnotationCounts pending)
        {
            while (true)
            {
                List<DataValue> intervals;
                IAsyncNodeManager? nodeManager;
                NodeManagerGenerationReference? generation;
                NodeHandle? handle;
                lock (m_lock)
                {
                    if (!CanQueueAnnotationCounts(pending) || pending.Intervals.Count == 0)
                    {
                        pending.IsReading = false;
                        return;
                    }

                    intervals = pending.Intervals;
                    pending.Intervals = [];
                    nodeManager = NodeManager;
                    generation = Generation;
                    handle = ManagerHandle;
                }

                List<DataValue> counts = await CountAnnotationsAsync(nodeManager, generation, handle, intervals)
                    .ConfigureAwait(false);

                lock (m_lock)
                {
                    EnsureNotificationAuthorizationLocked();
                    if (CanQueueAnnotationCounts(pending))
                    {
                        foreach (DataValue count in counts)
                        {
                            AddValueToQueue(count, null!);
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

        private async Task<List<DataValue>> CountAnnotationsAsync(
            IAsyncNodeManager? nodeManager,
            NodeManagerGenerationReference? generation,
            NodeHandle? handle,
            List<DataValue> intervals)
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

            StatusCode error;
            try
            {
                using var timeout = new CancellationTokenSource(s_annotationReadTimeout);
                List<DateTimeUtc> timestamps = await source.ReadAnnotationTimestampsAsync(
                    this,
                    handle,
                    intervals[0].SourceTimestamp,
                    intervals[^1].ServerTimestamp,
                    timeout.Token).ConfigureAwait(false);
                return CountAnnotations(intervals, timestamps);
            }
            catch (ServiceResultException exception)
            {
                error = exception.StatusCode;
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                error = StatusCodes.BadTimeout;
            }
            catch (Exception exception)
            {
                m_logger.AnnotationCountReadFailed(exception, Id, SubscriptionId);
                error = StatusCodes.BadUnexpectedError;
            }

            return intervals.ConvertAll(
                interval => new DataValue(Variant.Null, error, interval.SourceTimestamp, interval.ServerTimestamp));
        }

        /// <summary>
        /// Sets the number of annotations in each interval. The intervals are ascending and
        /// include their start and exclude their end.
        /// </summary>
        private static List<DataValue> CountAnnotations(List<DataValue> intervals, List<DateTimeUtc> timestamps)
        {
            timestamps.Sort();
            var counts = new List<DataValue>(intervals.Count);
            int index = 0;
            foreach (DataValue interval in intervals)
            {
                while (index < timestamps.Count && timestamps[index] < interval.SourceTimestamp)
                {
                    index++;
                }

                int first = index;
                while (index < timestamps.Count && timestamps[index] < interval.ServerTimestamp)
                {
                    index++;
                }

                int count = index - first;
                if (count == 0)
                {
                    counts.Add(interval);
                    continue;
                }

                // annotations are data: an interval that has them but no raw data overlaps the
                // edge of the data instead of lying outside it.
                DataValue value = interval.WithWrappedValue(Variant.From(count));
                counts.Add(StatusCode.IsBad(interval.StatusCode)
                    ? value.WithStatus(((StatusCode)StatusCodes.Good)
                        .WithAggregateBits(AggregateBits.Calculated | AggregateBits.Partial))
                    : value);
            }

            return counts;
        }

        /// <summary>
        /// The AnnotationCount intervals of one calculator that wait for their annotations. A
        /// new filter, identity or monitoring mode drops the instance and with it a running read.
        /// </summary>
        private sealed class PendingAnnotationCounts
        {
            /// <summary>
            /// The intervals, ascending, with their start and end as source and server timestamp.
            /// </summary>
            public List<DataValue> Intervals { get; set; } = [];

            /// <summary>
            /// Whether a read runs, which also takes the intervals added meanwhile.
            /// </summary>
            public bool IsReading { get; set; }
        }

        private static readonly TimeSpan s_annotationReadTimeout = TimeSpan.FromSeconds(30);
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
