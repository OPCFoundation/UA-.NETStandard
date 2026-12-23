// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Configures an <see cref="AlarmConditionReporter"/>.
    /// </summary>
    public sealed record AlarmReporterOptions
    {
        /// <summary>
        /// Gets whether the first state is reported even when it is inactive with good quality.
        /// By default an alarm that starts in its normal state reports nothing.
        /// </summary>
        public bool ReportInitialState { get; init; }

        /// <summary>
        /// Gets whether each new active state has to be acknowledged, and confirmed if the alarm supports it.
        /// </summary>
        public bool RequireAcknowledgement { get; init; } = true;

        /// <summary>
        /// Gets when a previous state is kept as a branch. Needs <see cref="RequireAcknowledgement"/>.
        /// </summary>
        public AlarmBranchPolicy BranchPolicy { get; init; }

        /// <summary>
        /// Gets the largest number of branches the alarm keeps. A state that ends while the alarm has this
        /// many branches is not kept.
        /// </summary>
        public int MaxBranches { get; init; } = 10;

        /// <summary>
        /// Gets the clock for the event times; the system clock by default.
        /// </summary>
        public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    }
}
