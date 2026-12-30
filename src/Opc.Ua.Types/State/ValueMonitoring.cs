// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// A value source that wants to know which of its values are monitored and how often.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A node manager keeps one <see cref="MonitoredValue"/> per monitored variable. When the
    /// first monitored item of a variable's Value is created, or the smallest sampling
    /// interval of its items changes, the value is passed to
    /// <see cref="StartMonitoringAsync"/> with the new
    /// <see cref="MonitoredValue.SamplingInterval"/>; when the last item is deleted or
    /// disabled it is passed to <see cref="StopMonitoringAsync"/>. The notifications of a
    /// monitored-item service call are batched: each monitor receives one call per
    /// direction with all its values.
    /// </para>
    /// <para>
    /// The notifications of one node manager do not overlap, so a stop never overtakes the
    /// start of the same value. A monitor that can push changes reports them with
    /// <see cref="MonitoredValue.ReportAsync"/>; that can happen on any thread, at any time
    /// between start and stop.
    /// </para>
    /// <para>
    /// An <see cref="IValueIo"/> that implements this interface is the default
    /// <see cref="VariableValueSource.Monitor"/> of its external sources, and those sources
    /// report changes (<see cref="VariableValueSource.ReportsChanges"/>), so their monitored
    /// items are not sampled.
    /// </para>
    /// </remarks>
    public interface IValueMonitor
    {
        /// <summary>
        /// Starts monitoring the values, or changes their sampling interval.
        /// </summary>
        /// <param name="context">The context of the monitored-item service call.</param>
        /// <param name="values">The values whose monitoring starts or whose interval changed.</param>
        ValueTask StartMonitoringAsync(NodeCallbackContext context, ReadOnlyMemory<MonitoredValue> values);

        /// <summary>
        /// Stops monitoring the values: no monitored item samples or reports them any more.
        /// </summary>
        /// <param name="context">The context of the monitored-item service call.</param>
        /// <param name="values">The values that are no longer monitored.</param>
        ValueTask StopMonitoringAsync(NodeCallbackContext context, ReadOnlyMemory<MonitoredValue> values);
    }

    /// <summary>
    /// Receives the changes that monitored value sources report.
    /// </summary>
    /// <remarks>
    /// The server implements it: a node manager hands a reported value to the monitored
    /// items of the variable as a Value change, with the permission checks, filters, index
    /// ranges and data encodings of each item.
    /// </remarks>
    public interface IMonitoringSink
    {
        /// <summary>
        /// Reports a new value of a monitored variable.
        /// </summary>
        /// <param name="source">The monitored value.</param>
        /// <param name="value">The new value with its status code and source timestamp.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask OnValueChangedAsync(
            MonitoredValue source,
            DataValue value,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// The Value of one variable that monitored items of a node manager monitor.
    /// </summary>
    public sealed class MonitoredValue
    {
        /// <summary>
        /// Creates a monitored value.
        /// </summary>
        /// <param name="variable">The variable.</param>
        /// <param name="address">What identifies the variable to its source.</param>
        /// <param name="sink">Where reported values go.</param>
        /// <exception cref="ArgumentNullException">A required argument is <c>null</c>.</exception>
        public MonitoredValue(BaseVariableState variable, object? address, IMonitoringSink sink)
        {
            Variable = variable ?? throw new ArgumentNullException(nameof(variable));
            Address = address;
            m_sink = sink ?? throw new ArgumentNullException(nameof(sink));
            // the source the reports come from: a report after the source was replaced
            // does not make the cache of the new source fresh.
            m_source = variable.ValueSource;
        }

        /// <summary>
        /// The variable.
        /// </summary>
        public BaseVariableState Variable { get; }

        /// <summary>
        /// What identifies the variable to its source (<see cref="ExternalValueSource.Address"/>),
        /// or <c>null</c>.
        /// </summary>
        public object? Address { get; }

        /// <summary>
        /// The effective sampling interval in milliseconds: the smallest revised sampling
        /// interval of the monitored items of the variable that are not disabled. <c>0</c>
        /// asks for every change (report by exception).
        /// </summary>
        public double SamplingInterval => Volatile.Read(ref m_samplingInterval);

        /// <summary>
        /// Whether monitored items monitor the value (between a start and a stop
        /// notification).
        /// </summary>
        public bool IsMonitored => Volatile.Read(ref m_monitored) != 0;

        /// <summary>
        /// Free for the source, for example the handle of a device subscription.
        /// </summary>
        public object? State { get; set; }

        /// <summary>
        /// Reports a new value to the monitored items of the variable and stores it as the
        /// cached value of the variable (<see cref="BaseVariableState.Value"/>, its status
        /// code and timestamp). A value reported while the variable is not monitored only
        /// updates the cache.
        /// </summary>
        /// <param name="value">The new value with its status code and source timestamp.</param>
        /// <param name="cancellationToken">The cancellation token; the report waits while the
        /// notification queue of the variable is full.</param>
        public ValueTask ReportAsync(DataValue value, CancellationToken cancellationToken = default)
        {
            // stamped once, so the monitored items and a Read of the cache see the same
            // source and server timestamps.
            DataValue stamped = Variable.StoreReportedValue(value, m_source, out long order);
            if (order != 0)
            {
                return ReportToObserversAsync(stamped, order, cancellationToken);
            }
            return NotifyAsync(stamped, cancellationToken);
        }

        /// <summary>
        /// Reports a value of a variable with observers. A separate method, so the closure is only allocated then.
        /// </summary>
        private ValueTask ReportToObserversAsync(DataValue value, long order, CancellationToken cancellationToken)
        {
            return Variable.PublishReportedValueAsync(
                value, order, () => NotifyAsync(value, cancellationToken));
        }

        private ValueTask NotifyAsync(DataValue value, CancellationToken cancellationToken)
        {
            return IsMonitored ? m_sink.OnValueChangedAsync(this, value, cancellationToken) : default;
        }

        /// <summary>
        /// Sets the effective sampling interval.
        /// </summary>
        internal void SetSamplingInterval(double samplingInterval)
        {
            Volatile.Write(ref m_samplingInterval, samplingInterval);
        }

        /// <summary>
        /// Sets whether the value is monitored.
        /// </summary>
        internal void SetMonitored(bool monitored)
        {
            Volatile.Write(ref m_monitored, monitored ? 1 : 0);
        }

        private readonly IMonitoringSink m_sink;
        private readonly VariableValueSource m_source;
        private double m_samplingInterval;
        private int m_monitored;
    }
}
