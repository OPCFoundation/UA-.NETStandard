// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// The result of comparing the input of an alarm with its limits, setpoint or normal value.
    /// </summary>
    public readonly record struct AlarmEvaluation
    {
        /// <summary>
        /// Gets the state the alarm is in with the current input.
        /// </summary>
        public LimitAlarmStates State { get; init; }

        /// <summary>
        /// Gets the compared value: the input, its deviation from the setpoint or its rate of change.
        /// </summary>
        public Variant Value { get; init; }

        /// <summary>
        /// Gets the quality of the input. With a bad quality the alarm keeps its last state.
        /// </summary>
        public StatusCode Quality { get; init; }

        /// <summary>
        /// Gets the source timestamp of the input.
        /// </summary>
        public DateTimeUtc Time { get; init; }
    }
}
