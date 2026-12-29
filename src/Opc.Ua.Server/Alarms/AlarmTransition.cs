// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// The state an alarm is moved to by an <see cref="AlarmConditionReporter"/>.
    /// </summary>
    public readonly record struct AlarmTransition
    {
        /// <summary>
        /// Gets the limit state. An alarm without limits is active in every state other than
        /// <see cref="LimitAlarmStates.Inactive"/>.
        /// </summary>
        public LimitAlarmStates State { get; init; }

        /// <summary>
        /// Gets the quality of the value the state was derived from.
        /// </summary>
        public StatusCode Quality { get; init; }

        /// <summary>
        /// Gets the severity of the alarm in this state, between 1 and 1000. It has no default: the
        /// <see cref="AlarmConditionReporter"/> rejects a transition without a severity.
        /// </summary>
        public EventSeverity Severity { get; init; }

        /// <summary>
        /// Gets the message of the event; a null message keeps the message of the alarm.
        /// </summary>
        public LocalizedText Message { get; init; }

        /// <summary>
        /// Gets the time of the transition, usually the source timestamp of the value.
        /// <see cref="DateTimeUtc.MinValue"/> stands for the time the event is created, which also replaces a
        /// time before the last event of the alarm.
        /// </summary>
        public DateTimeUtc Time { get; init; }
    }
}
