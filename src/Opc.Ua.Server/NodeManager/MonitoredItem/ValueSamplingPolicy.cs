// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Which data-change monitored items of a node manager its shared sampler polls.
    /// Every other data-change item receives the changes its value source pushes.
    /// </summary>
    /// <remarks>
    /// The decision is made per item when it is created (or restored), from the value
    /// source of its node: see <see cref="VariableValueSource.ReportsChanges"/>. Event
    /// items are never sampled.
    /// </remarks>
    public enum ValueSamplingPolicy
    {
        /// <summary>
        /// Sample the Value items of variables whose value source does not report its
        /// changes (<see cref="VariableValueSource.ReportsChanges"/> is <c>false</c>), for
        /// example an external source whose value I/O is not an <see cref="IValueMonitor"/>.
        /// Every other item is pushed. The default.
        /// </summary>
        Auto,

        /// <summary>
        /// Sample every data-change item, whatever its source (the former
        /// <c>useSamplingGroups: true</c>). Writes and <c>ClearChangeMasks</c> reach
        /// subscribers at the next sample.
        /// </summary>
        Always,

        /// <summary>
        /// Never sample: values reach monitored items only when they are pushed (writes,
        /// <c>ClearChangeMasks</c>, <see cref="MonitoredValue.ReportAsync"/>). The former
        /// default (<c>useSamplingGroups: false</c>).
        /// </summary>
        Never
    }
}
