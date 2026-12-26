// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Configures how an alarm created with the fluent builder is evaluated.
    /// </summary>
    public sealed class AlarmEvaluationOptions
    {
        /// <summary>
        /// Gets or sets the deadband of every limit of the alarm, which delays its return to normal. It is
        /// published as the HighHighDeadband, HighDeadband, LowDeadband and LowLowDeadband of the alarm.
        /// Zero, the default, adds no deadband. Alarms without limits do not support it.
        /// </summary>
        public double Deadband { get; set; }

        /// <summary>
        /// Gets or sets whether a value equal to a limit is in alarm; true by default.
        /// </summary>
        public bool ActiveAtLimit { get; set; } = true;

        /// <summary>
        /// Gets or sets how long the input has to stay in alarm before the alarm becomes active. It is
        /// published as the OnDelay of the alarm. With zero, the default, an alarm that already has an OnDelay
        /// keeps it; without one there is no delay.
        /// </summary>
        public TimeSpan OnDelay { get; set; }

        /// <summary>
        /// Gets or sets how long the input has to stay normal before the alarm becomes inactive. It is
        /// published as the OffDelay of the alarm. With zero, the default, an alarm that already has an OffDelay
        /// keeps it; without one there is no delay.
        /// </summary>
        public TimeSpan OffDelay { get; set; }

        /// <summary>
        /// Gets or sets the severity of the active alarm. The SeverityHighHigh, SeverityHigh, SeverityLow and
        /// SeverityLowLow of a limit alarm take precedence.
        /// </summary>
        public EventSeverity Severity { get; set; } = EventSeverity.High;

        /// <summary>
        /// Gets or sets the severity of the inactive alarm.
        /// </summary>
        public EventSeverity NormalSeverity { get; set; } = EventSeverity.Low;

        /// <summary>
        /// Gets or sets the function that returns the severity of the active alarm, for severities that depend
        /// on the state but are not published on the alarm. It replaces <see cref="Severity"/>.
        /// </summary>
        public Func<AlarmEvaluation, EventSeverity>? SeveritySelector { get; set; }

        /// <summary>
        /// Gets or sets whether each new active state has to be acknowledged; true by default.
        /// </summary>
        public bool RequireAcknowledgement { get; set; } = true;

        /// <summary>
        /// Gets or sets when a previous state is kept as a branch; by default never.
        /// </summary>
        public AlarmBranchPolicy BranchPolicy { get; set; }

        /// <summary>
        /// Gets or sets the largest number of branches the alarm keeps.
        /// </summary>
        public int MaxBranches { get; set; } = 10;

        /// <summary>
        /// Gets or sets the function that creates the message of an event, or null for the default message.
        /// </summary>
        public Func<AlarmEvaluation, LocalizedText>? Message { get; set; }
    }
}
