// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Provides a queue for data changes.
    /// </summary>
    public class DataChangeMonitoredItemQueue : IDataChangeMonitoredItemQueue
    {
        /// <summary>
        /// Creates an empty queue.
        /// </summary>
        public DataChangeMonitoredItemQueue(bool createDurable, uint monitoredItemId, ITelemetryContext telemetry)
        {
            m_logger = telemetry.CreateLogger<DataChangeMonitoredItemQueue>();
            if (createDurable)
            {
                m_logger.DataChangeMonitoredItemQueueDoesNotSupportDurable();
                throw new ArgumentException(
                    "DataChangeMonitoredItemQueue does not support durable Queues",
                    nameof(createDurable));
            }
            MonitoredItemId = monitoredItemId;
            m_values = null;
            m_errors = null;
            m_start = -1;
            m_end = -1;
        }

        /// <inheritdoc/>
        public uint MonitoredItemId { get; }

        /// <summary>
        /// Gets the current queue size.
        /// </summary>
        public uint QueueSize
        {
            get
            {
                if (m_values == null)
                {
                    return 0;
                }

                return (uint)m_queueSize;
            }
        }

        /// <summary>
        /// Gets number of elements actually contained in value queue.
        /// </summary>
        public int ItemsInQueue
        {
            get
            {
                if (m_values == null || m_start == -1)
                {
                    return 0;
                }

                if (m_start < m_end)
                {
                    return m_end - m_start;
                }

                return m_values.Length - m_start + m_end;
            }
        }

        /// <inheritdoc/>
        public virtual bool IsDurable => false;

        /// <summary>
        /// Adds the value to the queue.
        /// </summary>
        /// <param name="value">The value to queue.</param>
        /// <param name="error">The error to queue.</param>
        /// <exception cref="InvalidOperationException"></exception>
        public virtual void Enqueue(in DataValue value, ServiceResult error)
        {
            if (m_values == null || m_queueSize == 0)
            {
                throw new InvalidOperationException("Cannot enqueue Value. Queue size not set.");
            }

            //check for full queue
            if (ItemsInQueue == m_values.Length)
            {
                if (m_values.Length < m_queueSize)
                {
                    Grow();
                }
                else
                {
                    Dequeue(out _, out _);
                }
            }

            // check for empty queue.
            if (m_start < 0)
            {
                m_start = 0;
                m_end = 1;

                m_values[m_start] = value;

                m_errors?[m_start] = error;

                return;
            }

            int next = m_end;

            // check for wrap around.
            if (next >= m_values.Length)
            {
                next = 0;
            }

            // add value.
            m_values[next] = value;

            m_errors?[next] = error;

            m_end = next + 1;
        }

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
            //only needed for unmanaged resources
        }

        /// <inheritdoc/>
        public virtual void OverwriteLastValue(in DataValue value, ServiceResult error)
        {
            if (ItemsInQueue == 0)
            {
                throw new InvalidOperationException("Cannot overwrite Value. Queue is empty.");
            }

            int last = m_end - 1;

            if (last < 0)
            {
                last = m_values!.Length - 1;
            }

            // replace last value and error.
            m_values![last] = value;

            m_errors?[last] = error;
        }

        /// <inheritdoc/>
        public virtual void ResetQueue(uint queueSize, bool queueErrors)
        {
            // The buffer starts small and grows with the queued values up to the queue
            // size: an item that never queues more than a few values does not hold the
            // memory of the queue size the client asked for.
            int length = Math.Min((int)queueSize, kInitialCapacity);

            // create new queue.
            var values = new DataValue[length];
            ServiceResult[]? errors = null;

            if (queueErrors)
            {
                errors = new ServiceResult[length];
            }
            // update internals.
            m_queueSize = (int)queueSize;
            m_values = values;
            m_errors = errors;
            m_start = -1;
            m_end = 0;
        }

        /// <summary>
        /// Doubles the full buffer, up to the queue size, and moves the queued values
        /// to its start in queue order.
        /// </summary>
        private void Grow()
        {
            DataValue[] oldValues = m_values!;
            int count = oldValues.Length;
            int length = (int)Math.Min(m_queueSize, Math.Max(kInitialCapacity, (long)count * 2));
            int head = count - m_start;

            var values = new DataValue[length];
            Array.Copy(oldValues, m_start, values, 0, head);
            Array.Copy(oldValues, 0, values, head, count - head);
            m_values = values;

            if (m_errors != null)
            {
                var errors = new ServiceResult[length];
                Array.Copy(m_errors, m_start, errors, 0, head);
                Array.Copy(m_errors, 0, errors, head, count - head);
                m_errors = errors;
            }

            m_start = 0;
            m_end = count;
        }

        /// <inheritdoc/>
        public bool TryPeekLastValue(out DataValue value)
        {
            if (m_start < 0)
            {
                value = default;
                return false;
            }

            int last = m_end - 1;

            if (last < 0)
            {
                last = m_values!.Length - 1;
            }

            value = m_values![last];
            return true;
        }

        /// <inheritdoc/>
        public virtual bool Dequeue(out DataValue value, out ServiceResult error)
        {
            value = default;
            error = null!;

            // check for empty queue.
            if (m_start < 0)
            {
                return false;
            }

            value = m_values![m_start];
            m_values[m_start] = default;

            if (m_errors != null)
            {
                error = m_errors[m_start];
                m_errors[m_start] = null!;
            }

            m_start++;

            // check if queue has been emptied.
            if (m_start == m_end)
            {
                m_start = -1;
                m_end = 0;
            }
            // check for wrap around.
            else if (m_start >= m_values.Length)
            {
                m_start = 0;
            }

            return true;
        }

        /// <inheritdoc/>
        public bool TryPeekOldestValue(out DataValue value)
        {
            // check for empty queue.
            if (m_start < 0)
            {
                value = default;
                return false;
            }

            value = m_values![m_start];
            return true;
        }

        /// <summary>
        /// the stored data values. The buffer grows with the queued values, so it can
        /// be shorter than <see cref="QueueSize"/>.
        /// </summary>
        protected DataValue[]? m_values;

        /// <summary>
        /// the stored errors
        /// </summary>
        protected ServiceResult[]? m_errors;

        /// <summary>
        /// the start of the buffer
        /// </summary>
        protected int m_start;

        /// <summary>
        /// the end of the buffer
        /// </summary>
        protected int m_end;

        /// <summary>
        /// A logger to use
        /// </summary>
        protected ILogger m_logger;

        private const int kInitialCapacity = 4;
        private int m_queueSize;
    }

    /// <summary>
    /// Source-generated log messages for DataChangeMonitoredItemQueue.
    /// </summary>
    internal static partial class DataChangeMonitoredItemQueueLog
    {
        [LoggerMessage(EventId = ServerEventIds.DataChangeMonitoredItemQueue + 0, Level = LogLevel.Error,
            Message = "DataChangeMonitoredItemQueue does not support durable queues, please provide full " +
                "implementation of IDurableMonitoredItemQueue using " +
                "Server.CreateDurableMonitoredItemQueueFactory to supply own factory")]
        public static partial void DataChangeMonitoredItemQueueDoesNotSupportDurable(this ILogger logger);
    }

}
