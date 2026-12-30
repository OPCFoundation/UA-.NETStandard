// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Manages the data-value queue of a data-change monitored item.
    /// </summary>
    public interface IDataChangeQueueHandler : IDisposable
    {
        /// <summary>
        /// Sets the queue size.
        /// </summary>
        /// <param name="queueSize">The maximum number of values retained in the queue.</param>
        /// <param name="discardOldest">Whether to discard the oldest values if the queue overflows.</param>
        /// <param name="diagnosticsMasks">The diagnostic information to retain with queued values.</param>
        void SetQueueSize(uint queueSize, bool discardOldest, DiagnosticsMasks diagnosticsMasks);

        /// <summary>
        /// Sets the sampling interval used to coalesce incoming values.
        /// </summary>
        /// <param name="samplingInterval">The interval in milliseconds, or zero to disable coalescing.</param>
        void SetSamplingInterval(double samplingInterval);

        /// <summary>
        /// Gets the number of retained data values.
        /// </summary>
        /// <value>The number of values currently in the queue.</value>
        int ItemsInQueue { get; }

        /// <summary>
        /// Queues a sampled value and its associated diagnostic result.
        /// </summary>
        /// <param name="value">The sampled data value.</param>
        /// <param name="error">The diagnostic result associated with the value.</param>
        /// <returns><c>true</c> if queue overflow discarded a value; otherwise, <c>false</c>.</returns>
        bool QueueValue(in DataValue value, ServiceResult error);

        /// <summary>
        /// Dequeues the next data value for publication.
        /// </summary>
        /// <param name="value">Receives the dequeued value, or its default value when the queue is empty.</param>
        /// <param name="error">Receives the value's diagnostic result, or <c>null</c> when none is available.</param>
        /// <param name="noEventLog"><c>true</c> to suppress the dequeue trace; otherwise, <c>false</c>.</param>
        /// <returns><c>true</c> if a value was dequeued; otherwise, <c>false</c>.</returns>
        bool PublishSingleValue(
            out DataValue value,
            out ServiceResult error,
            bool noEventLog = false);
    }

    /// <summary>
    /// Mangages a data value queue for a data change monitoredItem
    /// </summary>
    public class DataChangeQueueHandler : IDataChangeQueueHandler
    {
        /// <summary>
        /// Creates a new Queue
        /// </summary>
        /// <param name="monitoredItemId">the id of the monitored item</param>
        /// <param name="createDurable">true if a durable queue shall be created</param>
        /// <param name="queueFactory">the factory for <see cref="IDataChangeMonitoredItemQueue"/></param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="discardedValueHandler">Handler for discarded values</param>
        /// <param name="timeProvider">
        /// Supplies the per-sample timestamp used for sampling-interval throttling, so it can be
        /// mocked in tests. Defaults to <see cref="TimeProvider.System"/>.
        /// </param>
        public DataChangeQueueHandler(
            uint monitoredItemId,
            bool createDurable,
            IMonitoredItemQueueFactory queueFactory,
            ITelemetryContext telemetry,
            Action? discardedValueHandler = null,
            TimeProvider? timeProvider = null)
        {
            m_logger = telemetry.CreateLogger<DataChangeQueueHandler>();
            m_dataValueQueue = queueFactory.CreateDataChangeQueue(createDurable, monitoredItemId);
            m_timeProvider = timeProvider ?? TimeProvider.System;

            m_discardedValueHandler = discardedValueHandler!;
            m_monitoredItemId = monitoredItemId;
            m_discardOldest = false;
            m_nextSampleTime = 0;
            m_samplingInterval = 0;
        }

        /// <summary>
        /// Create a DatachangeQueueHandler from an existing queue
        /// Used for restore after a server restart
        /// </summary>
        /// <param name="dataValueQueue">The queue to take over.</param>
        /// <param name="discardOldest">Whether to discard the oldest values if the queue overflows.</param>
        /// <param name="samplingInterval">The sampling interval.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="discardedValueHandler">Handler for discarded values</param>
        /// <param name="timeProvider">
        /// Supplies the per-sample timestamp used for sampling-interval throttling, so it can be
        /// mocked in tests. Defaults to <see cref="TimeProvider.System"/>.
        /// </param>
        public DataChangeQueueHandler(
            IDataChangeMonitoredItemQueue dataValueQueue,
            bool discardOldest,
            double samplingInterval,
            ITelemetryContext telemetry,
            Action? discardedValueHandler = null,
            TimeProvider? timeProvider = null)
        {
            m_logger = telemetry.CreateLogger<DataChangeQueueHandler>();

            m_dataValueQueue = dataValueQueue;
            m_monitoredItemId = dataValueQueue.MonitoredItemId;
            m_discardOldest = discardOldest;
            m_discardedValueHandler = discardedValueHandler!;
            m_nextSampleTime = 0;
            m_timeProvider = timeProvider ?? TimeProvider.System;
            SetSamplingInterval(samplingInterval);
        }

        /// <summary>
        /// Sets the queue size.
        /// </summary>
        /// <param name="queueSize">The new queue size.</param>
        /// <param name="discardOldest">Whether to discard the oldest values if the queue overflows.</param>
        /// <param name="diagnosticsMasks">Specifies which diagnostics which should be kept in the queue.</param>
        public void SetQueueSize(
            uint queueSize,
            bool discardOldest,
            DiagnosticsMasks diagnosticsMasks)
        {
            bool queueErrors = (diagnosticsMasks & DiagnosticsMasks.OperationAll) != 0;

            m_discardOldest = discardOldest;
            m_queueErrors = queueErrors;

            // copy existing values.
            List<(DataValue Value, bool Optional)>? existingValues = null;
            List<ServiceResult>? existingErrors = null;
            ServiceResult? requiredError = m_requiredError;
            int requiredIndex = -1;

            if (ItemsInQueue > 0)
            {
                existingValues = new List<(DataValue, bool)>((int)queueSize);
                existingErrors = new List<ServiceResult>((int)queueSize);

                while (PublishSingleValue(
                    out DataValue value,
                    out ServiceResult error,
                    out bool wasRequired,
                    noEventLog: true,
                    retryOnEmpty: true))
                {
                    if (wasRequired)
                    {
                        requiredIndex = existingValues.Count;
                    }
                    existingValues.Add((value, LastDequeuedWasOptional));
                    existingErrors.Add(error);
                }
            }

            m_dataValueQueue.ResetQueue(queueSize, queueErrors);
            m_optionalPositions?.Clear();

            m_overflowIndex = -1;
            m_required = default;
            m_requiredError = null;
            m_requiredIndex = -1;

            // requeue the data.
            if (existingValues != null)
            {
                for (int ii = 0; ii < existingValues.Count; ii++)
                {
                    if (ii == requiredIndex)
                    {
                        DataValue requiredValue = existingValues[ii].Value;
                        ServiceResult requeueError =
                            requiredError ?? existingErrors![ii];
                        if (requiredValue.StatusCode.Overflow)
                        {
                            SetOverflowBit(
                                ref requiredValue,
                                ref requeueError);
                        }
                        EnqueueRequired(
                            requiredValue,
                            requeueError,
                            replaceExisting: false);
                    }
                    else
                    {
                        Enqueue(existingValues[ii].Value, existingErrors![ii], existingValues[ii].Optional);
                    }
                }
            }
        }

        /// <summary>
        /// Set the sampling interval of the queue
        /// </summary>
        /// <param name="samplingInterval">the sampling interval</param>
        public void SetSamplingInterval(double samplingInterval)
        {
            long previousInterval = m_samplingInterval;
            m_samplingInterval = (long)samplingInterval;

            if (m_samplingInterval <= 0)
            {
                m_nextSampleTime = 0;
                return;
            }

            // Zero means no sample has been queued yet: the first QueueValue anchors the
            // next sample time to the current clock. Only an absolute next sample time is
            // rebased onto the new interval; a relative interval must never be used as an
            // absolute timestamp, or samples coalesce while the host clock is below it.
            if (m_nextSampleTime > 0)
            {
                if (previousInterval <= m_nextSampleTime)
                {
                    m_nextSampleTime -= previousInterval;
                }

                m_nextSampleTime += m_samplingInterval;
            }
        }

        /// <summary>
        /// Number of DataValues in the queue
        /// </summary>
        public int ItemsInQueue => m_dataValueQueue.ItemsInQueue;

        /// <summary>
        /// Removes every pending value while preserving the queue's configured capacity.
        /// </summary>
        internal void Clear()
        {
            m_dataValueQueue.ResetQueue(m_dataValueQueue.QueueSize, m_queueErrors);
            m_optionalPositions?.Clear();
            m_overflowIndex = -1;
            m_required = default;
            m_requiredError = null;
            m_requiredIndex = -1;
            m_nextSampleTime = 0;
        }

        /// <summary>
        /// Queues a value
        /// </summary>
        /// <param name="value">the dataValue</param>
        /// <param name="error">the error</param>
        /// <returns>true of overflow occured</returns>
        public bool QueueValue(in DataValue value, ServiceResult error)
        {
            return QueueValue(value, error, optional: false);
        }

        /// <summary>
        /// Queues a sample with the overflow policy of the source that produced it.
        /// </summary>
        internal bool QueueValue(in DataValue value, ServiceResult error, bool optional)
        {
            long now = m_timeProvider.GetTimestampMilliseconds();

            if (m_dataValueQueue.ItemsInQueue > 0)
            {
                // check if too soon for another sample.
                if (now < m_nextSampleTime)
                {
                    if (!m_dataValueQueue.TryPeekLastValue(out DataValue overwrittenValue) ||
                        m_requiredIndex == m_dataValueQueue.ItemsInQueue - 1)
                    {
                        // The missing-node marker has to reach the Client, so it is never
                        // replaced. The sample arrived too soon to be queued in its own right,
                        // so it is dropped instead.
                        return false;
                    }

                    m_logger.OVERWRITTENVALUETOOSOONFORANOTHERSAMPLE(
                        overwrittenValue.WrappedValue,
                        overwrittenValue.StatusCodeValue,
                        m_samplingInterval,
                        now,
                        m_nextSampleTime);

                    DataValue replacement = value;
                    bool overwritesOverflow = m_overflowIndex == m_dataValueQueue.ItemsInQueue - 1;
                    if (overwritesOverflow || overwrittenValue.StatusCode.Overflow)
                    {
                        SetOverflowBit(ref replacement, ref error);
                    }
                    if (overwritesOverflow)
                    {
                        m_overflowIndex = -1;
                    }
                    // a value replaced because the next sampling interval has not elapsed
                    // is sampling, not a queue overflow: it is not counted as a discard
                    // (Part 5 12.15 MonitoringQueueOverflowCount).
                    m_dataValueQueue.OverwriteLastValue(replacement, error);
                    RecordTailPolicy(optional);

                    return false;
                }
            }

            // update next sample time.
            if (m_nextSampleTime > 0)
            {
                long delta = now - m_nextSampleTime;

                if (m_samplingInterval > 0 && delta >= 0)
                {
                    m_nextSampleTime += ((delta / m_samplingInterval) + 1) * m_samplingInterval;
                }
            }
            else
            {
                m_nextSampleTime = now + m_samplingInterval;
            }

            // queue next value.
            return Enqueue(value, error, optional);
        }

        /// <summary>
        /// Queues a value that is no sample, such as a completed aggregate interval. It is not
        /// subject to the sampling interval, so several values queued at once are all kept as far
        /// as the queue has room.
        /// </summary>
        /// <param name="value">The value.</param>
        /// <param name="error">The error.</param>
        /// <param name="optional">Whether this sample's payload may be omitted on overflow.</param>
        /// <returns>True if the queue overflowed.</returns>
        internal bool QueueUnsampledValue(in DataValue value, ServiceResult error, bool optional = false)
        {
            // the next sample must not replace this value.
            m_nextSampleTime = 0;
            return Enqueue(value, error, optional);
        }

        /// <summary>
        /// Queues a required notification without sampling or overflow replacement.
        /// </summary>
        /// <param name="value">The required notification value.</param>
        /// <param name="error">The required notification error.</param>
        /// <param name="replaceExisting">
        /// Whether a different pending required notification is superseded.
        /// </param>
        internal void QueueRequiredValue(
            in DataValue value,
            ServiceResult error,
            bool replaceExisting = false)
        {
            EnqueueRequired(value, error, replaceExisting);
        }

        /// <summary>
        /// Gets whether a required missing-node marker is pending.
        /// </summary>
        internal bool HasRequiredValues => m_requiredIndex >= 0;

        /// <summary>
        /// The recorded source policy of the last sample removed from this item queue.
        /// </summary>
        internal bool LastDequeuedWasOptional { get; private set; }

        /// <summary>
        /// Deques the last item
        /// </summary>
        public bool PublishSingleValue(
            out DataValue value,
            out ServiceResult error,
            bool noEventLog = false)
        {
            return PublishSingleValue(
                out value,
                out error,
                out _,
                noEventLog,
                retryOnEmpty: false);
        }

        /// <summary>
        /// Dequeues a value and identifies whether it is the protected required observation.
        /// </summary>
        internal bool PublishSingleValue(
            out DataValue value,
            out ServiceResult error,
            out bool wasRequired)
        {
            return PublishSingleValue(out value, out error, out wasRequired, noEventLog: false, retryOnEmpty: false);
        }

        /// <summary>
        /// Releases protection when a final-value waiter ends, leaving its sample in the normal queue.
        /// </summary>
        internal void ReleaseRequiredValue(in DataValue value)
        {
            if (HasRequiredValues && AreEquivalentRequiredValues(m_required, value))
            {
                m_required = default;
                m_requiredError = null;
                m_requiredIndex = -1;
            }
        }

        private bool PublishSingleValue(
            out DataValue value,
            out ServiceResult error,
            out bool wasRequired,
            bool noEventLog,
            bool retryOnEmpty)
        {
            bool requiredAtHead = m_requiredIndex == 0;
            bool overflowAtHead = m_overflowIndex == 0;
            bool dequeued = retryOnEmpty
                ? DequeueWithRetry(out value, out error)
                : TryDequeue(out value, out error);
            if (dequeued)
            {
                wasRequired = requiredAtHead;
                if (wasRequired)
                {
                    if (m_required.StatusCode.Overflow &&
                        !value.StatusCode.Overflow)
                    {
                        value = m_required;
                        error = m_requiredError ?? error;
                    }
                    m_required = default;
                    m_requiredError = null;
                }

                if (overflowAtHead)
                {
                    SetOverflowBit(ref value, ref error);
                }

                if (!noEventLog)
                {
                    m_logger.DequeueValue(
                        value.WrappedValue,
                        value.StatusCode.Code,
                        value.StatusCode.Overflow,
                        m_monitoredItemId);
                }

                return true;
            }

            wasRequired = false;
            return false;
        }

        /// <summary>
        /// Enque value
        /// </summary>
        /// <returns>true of overflow occured</returns>
        /// <exception cref="ServiceResultException">A full queue cannot discard its oldest value.</exception>
        private bool Enqueue(DataValue value, ServiceResult error, bool optional = false)
        {
            // check for empty queue.
            if (m_dataValueQueue.ItemsInQueue == 0)
            {
                m_logger.ENQUEUEVALUEValueValue(value.WrappedValue);

                m_dataValueQueue.Enqueue(value, error);
                RecordTailPolicy(optional);

                return false;
            }

            // check if the latest value has initial dummy data
            if (m_dataValueQueue.TryPeekLastValue(out DataValue lastValue) &&
                lastValue.StatusCode == StatusCodes.BadWaitingForInitialData &&
                m_requiredIndex != m_dataValueQueue.ItemsInQueue - 1)
            {
                // overwrite the last value
                m_dataValueQueue.OverwriteLastValue(value, error);
                RecordTailPolicy(optional);

                return false;
            }

            // check if queue is full.
            if (m_dataValueQueue.ItemsInQueue == m_dataValueQueue.QueueSize)
            {
                if (!m_discardOldest)
                {
                    if (m_requiredIndex == m_dataValueQueue.ItemsInQueue - 1)
                    {
                        // The missing-node marker has to reach the Client, so the incoming value
                        // is discarded instead of the marker, and the marker reports the loss.
                        DiscardIncomingValue(value, m_requiredIndex);
                        return true;
                    }

                    m_discardedValueHandler?.Invoke();
                    ServerUtils.ReportDiscardedValue(default, m_monitoredItemId, lastValue);

                    // the newest value reports the loss. The Overflow bit is stored with the
                    // queued value, so a durable queue keeps it across a restore.
                    SetOverflowBit(ref value, ref error);

                    // overwrite last value
                    m_dataValueQueue.OverwriteLastValue(value, error);
                    RecordTailPolicy(optional);

                    return true;
                }

                if (m_requiredIndex == 0)
                {
                    // The missing-node marker has to reach the Client, so the incoming value is
                    // discarded instead of the marker, and the marker reports the loss.
                    DiscardIncomingValue(value, m_requiredIndex);
                    return true;
                }

                m_discardedValueHandler?.Invoke();

                // remove oldest value.
                if (DequeueWithRetry(out DataValue discardedValue, out _))
                {
                    ServerUtils.ReportDiscardedValue(default, m_monitoredItemId, discardedValue);
                }
                else
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInternalError,
                        "Error queueing DataValue. DataValueQueue was full but it was not possible to discard the oldest value.");
                }

                // the value that is now the oldest reports the loss.
                if (m_dataValueQueue.ItemsInQueue > 0)
                {
                    m_overflowIndex = 0;
                }

                m_dataValueQueue.Enqueue(value, error);
                RecordTailPolicy(optional);

                return true;
            }

            m_logger.ENQUEUEVALUEValueValue(value.WrappedValue);

            m_dataValueQueue.Enqueue(value, error);
            RecordTailPolicy(optional);

            return false;
        }

        private void RecordTailPolicy(bool optional)
        {
            if (optional || m_optionalPositions != null)
            {
                long tail = m_headPosition + m_dataValueQueue.ItemsInQueue - 1;
                if (optional)
                {
                    (m_optionalPositions ??= []).Add(tail);
                }
                else
                {
                    m_optionalPositions?.Remove(tail);
                }
            }
        }

        /// <summary>
        /// Queues the marker that tells the Client the monitored Node is gone. It is queued like
        /// any other value, so Part 4 5.13.1.5 ordering holds, and from then on it is the one
        /// value that is never discarded, so a full queue cannot swallow the notification that
        /// Part 4 5.8.4.1 requires.
        /// <para>
        /// The specification does not say how a mandatory data change Notification survives a full
        /// queue: the protected, over capacity entry it defines applies to
        /// EventQueueOverflowEventType only. Issue #4102 records the ambiguity and where to change
        /// this if the behaviour chosen here turns out to be non-compliant.
        /// </para>
        /// </summary>
        /// <param name="value">The marker value.</param>
        /// <param name="error">The marker error.</param>
        /// <param name="replaceExisting">
        /// Whether a different pending marker is superseded.
        /// </param>
        private void EnqueueRequired(
            DataValue value,
            ServiceResult error,
            bool replaceExisting)
        {
            if (HasRequiredValues)
            {
                if (m_required.StatusCode == value.StatusCode ||
                    !replaceExisting)
                {
                    return;
                }
                ReplaceRequired(value, error);
                return;
            }

            Enqueue(value, error);
            m_required = value;
            m_requiredError = error;
            m_requiredIndex = m_dataValueQueue.ItemsInQueue - 1;
        }

        private void ReplaceRequired(
            DataValue value,
            ServiceResult error)
        {
            var existingValues = new List<(DataValue Value, bool Optional)>(
                Math.Max(m_dataValueQueue.ItemsInQueue - 1, 0));
            var existingErrors = new List<ServiceResult>(
                existingValues.Capacity);
            while (PublishSingleValue(
                out DataValue existingValue,
                out ServiceResult existingError,
                out bool wasRequired,
                noEventLog: true,
                retryOnEmpty: true))
            {
                if (wasRequired)
                {
                    if (existingValue.StatusCode.Overflow)
                    {
                        SetOverflowBit(ref value, ref error);
                    }
                }
                else
                {
                    existingValues.Add((existingValue, LastDequeuedWasOptional));
                    existingErrors.Add(existingError);
                }
            }

            for (int ii = 0; ii < existingValues.Count; ii++)
            {
                Enqueue(existingValues[ii].Value, existingErrors[ii], existingValues[ii].Optional);
            }
            Enqueue(value, error);
            m_required = value;
            m_requiredError = error;
            m_requiredIndex = m_dataValueQueue.ItemsInQueue - 1;
        }

        private static bool AreEquivalentRequiredValues(
            in DataValue left,
            in DataValue right)
        {
            return left.WithStatus(left.StatusCode.SetOverflow(false)) ==
                right.WithStatus(right.StatusCode.SetOverflow(false));
        }

        /// <summary>
        /// Discards the incoming value because the value it would have displaced is the marker,
        /// and lets the marker report the loss instead.
        /// </summary>
        /// <param name="value">The value that is not queued.</param>
        /// <param name="markerIndex">The marker's unchanged position after dropping the incoming value.</param>
        private void DiscardIncomingValue(in DataValue value, int markerIndex)
        {
            m_discardedValueHandler?.Invoke();
            ServerUtils.ReportDiscardedValue(default, m_monitoredItemId, value);
            m_overflowIndex = markerIndex;
        }

        /// <summary>
        /// Advances transient entry positions only after a successful FIFO removal.
        /// </summary>
        private bool TryDequeue(out DataValue value, out ServiceResult error)
        {
            if (!m_dataValueQueue.Dequeue(out value, out error))
            {
                return false;
            }
            LastDequeuedWasOptional = m_optionalPositions?.Remove(m_headPosition++) == true;
            if (m_requiredIndex >= 0)
            {
                m_requiredIndex--;
            }
            if (m_overflowIndex >= 0)
            {
                m_overflowIndex--;
            }
            return true;
        }

        /// <summary>
        /// Dequeues a value, tolerating a durable queue that transiently reports no value while it
        /// restores a persisted batch. The retry is bounded, because a queue that permanently
        /// stops handing back the values it reports as queued would otherwise spin a server
        /// thread forever.
        /// </summary>
        /// <param name="value">The value that was dequeued.</param>
        /// <param name="error">The error that belongs to the value.</param>
        private bool DequeueWithRetry(out DataValue value, out ServiceResult error)
        {
            var spinWait = new SpinWait();
            for (int attempt = 0; attempt <= kMaxDrainAttempts; attempt++)
            {
                if (TryDequeue(out value, out error))
                {
                    return true;
                }

                if (m_dataValueQueue.ItemsInQueue == 0)
                {
                    return false;
                }

                spinWait.SpinOnce();
            }

            value = default;
            error = ServiceResult.Good;
            return false;
        }

        /// <summary>
        /// Sets the overflow bit in the value and error.
        /// </summary>
        /// <param name="value">The value to update.</param>
        /// <param name="error">The error to update.</param>
        private static void SetOverflowBit(ref DataValue value, ref ServiceResult error)
        {
            value = value.WithStatus(value.StatusCode.SetOverflow(true));

            if (error != null)
            {
                // have to copy before updating because the ServiceResult is invariant.
                error = new ServiceResult(
                    error.NamespaceUri,
                    error.StatusCode.SetOverflow(true),
                    error.LocalizedText,
                    error.AdditionalInfo,
                    error.InnerResult);
            }
        }

        /// <summary>
        /// The queue, when it supports a staged restore.
        /// </summary>
        internal IRestorableMonitoredItemQueue? RestorableQueue => m_dataValueQueue as IRestorableMonitoredItemQueue;

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Overridable method to dispose of resources.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_dataValueQueue?.Dispose();
            }
        }

        /// <summary>
        /// The number of consecutive failed dequeue attempts tolerated while draining, before the
        /// queue is treated as broken. A durable queue only fails transiently while it restores a
        /// persisted batch, so exceeding this means it will not recover.
        /// </summary>
        private const int kMaxDrainAttempts = 10000;

        private readonly IDataChangeMonitoredItemQueue m_dataValueQueue;
        private readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;
        private readonly uint m_monitoredItemId;
        private bool m_discardOldest;
        private long m_nextSampleTime;
        private long m_samplingInterval;
        private bool m_queueErrors;
        private readonly Action m_discardedValueHandler;

        // Queue entries can outlive a source rebind. Only items that queue optional
        // payloads need a side table; unknown provenance after restore is required.
        private HashSet<long>? m_optionalPositions;
        private long m_headPosition;

        /// <summary>The FIFO position carrying pending overflow, or -1 when none is pending.</summary>
        private int m_overflowIndex = -1;
        private DataValue m_required;
        private ServiceResult? m_requiredError;

        /// <summary>The exact required entry's FIFO position, or -1 when no entry is protected.</summary>
        private int m_requiredIndex = -1;
    }

    /// <summary>
    /// Source-generated log messages for DataChangeQueueHandler.
    /// </summary>
    internal static partial class DataChangeQueueHandlerLog
    {
        /// <summary>
        /// Logs a queued value overwritten because the next sampling interval has not elapsed.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.DataChangeQueueHandler + 0, Level = LogLevel.Trace,
            Message = "OVERWRITTEN VALUE (TOO SOON FOR ANOTHER SAMPLE): Value={Value} CODE={Code}<{Code:X8}> " +
                "SamplingInterval={SamplingInterval}QueueValueCall {Now} NextSampleTime {NextSampleTime}")]
        public static partial void OVERWRITTENVALUETOOSOONFORANOTHERSAMPLE(
            this ILogger logger,
            Variant value,
            uint code,
            long samplingInterval,
            long now,
            long nextSampleTime);

        /// <summary>
        /// Logs a value being added to the data-change queue.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.DataChangeQueueHandler + 1, Level = LogLevel.Trace,
            Message = "ENQUEUE VALUE: Value={Value}")]
        public static partial void ENQUEUEVALUEValueValue(this ILogger logger, Variant value);
    }
}
