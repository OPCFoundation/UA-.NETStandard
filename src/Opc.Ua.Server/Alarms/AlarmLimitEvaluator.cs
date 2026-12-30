// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Compares a value with the limits of a <see cref="LimitAlarmState"/>.
    /// </summary>
    public static class AlarmLimitEvaluator
    {
        /// <summary>
        /// Returns the limit state of a value.
        /// </summary>
        /// <remarks>
        /// The limits and deadbands are read from the alarm; limits it does not have are ignored. A deadband only
        /// delays the return to normal: with a HighLimit of 20 and a HighDeadband of 1 the alarm stays active
        /// until the value is below 19 (Part 9 5.8.18).
        /// </remarks>
        /// <param name="alarm">The alarm that has the limits.</param>
        /// <param name="value">
        /// The value to compare: the input, its deviation from the setpoint or its rate of change.
        /// </param>
        /// <param name="current">The current state, which the deadbands apply to.</param>
        /// <param name="activeAtLimit">
        /// Whether a value equal to a limit is in alarm. Part 9 leaves this to the server.
        /// </param>
        /// <returns>The most severe limit state of the value, or Inactive.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="alarm"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="value"/> is not a number. Keep the state of the alarm and report a bad quality instead.
        /// </exception>
        public static LimitAlarmStates GetState(
            LimitAlarmState alarm,
            double value,
            LimitAlarmStates current = LimitAlarmStates.Inactive,
            bool activeAtLimit = true)
        {
            if (alarm == null)
            {
                throw new ArgumentNullException(nameof(alarm));
            }

            if (double.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A limit needs a number to compare.");
            }

            bool highHigh = (current & LimitAlarmStates.HighHigh) != 0;
            bool lowLow = (current & LimitAlarmStates.LowLow) != 0;
            if (IsAbove(value, alarm.HighHighLimit, alarm.HighHighDeadband, highHigh, activeAtLimit))
            {
                return LimitAlarmStates.HighHigh;
            }
            if (IsBelow(value, alarm.LowLowLimit, alarm.LowLowDeadband, lowLow, activeAtLimit))
            {
                return LimitAlarmStates.LowLow;
            }
            bool high = highHigh || (current & LimitAlarmStates.High) != 0;
            if (IsAbove(value, alarm.HighLimit, alarm.HighDeadband, high, activeAtLimit))
            {
                return LimitAlarmStates.High;
            }
            bool low = lowLow || (current & LimitAlarmStates.Low) != 0;
            return IsBelow(value, alarm.LowLimit, alarm.LowDeadband, low, activeAtLimit)
                ? LimitAlarmStates.Low
                : LimitAlarmStates.Inactive;
        }

        /// <summary>
        /// Checks that the alarm has at least one limit, that its limits are finite and in order, and that no
        /// deadband reaches the next limit (Part 9 5.8.18).
        /// </summary>
        /// <param name="alarm">The alarm to check.</param>
        /// <exception cref="ArgumentNullException"><paramref name="alarm"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadConfigurationError"/> when the limits or deadbands are not usable.
        /// </exception>
        public static void Validate(LimitAlarmState alarm)
        {
            if (alarm == null)
            {
                throw new ArgumentNullException(nameof(alarm));
            }
            Validate(alarm, null);
        }

        /// <summary>
        /// Checks the limits of an alarm with the deadband they are going to have.
        /// </summary>
        /// <param name="alarm">The alarm.</param>
        /// <param name="newDeadband">The deadband of all limits, or null to check the deadbands of the alarm.</param>
        internal static void Validate(LimitAlarmState alarm, double? newDeadband)
        {
            // From low to high: each limit, and the value at which the alarm leaves its state.
            (double? Limit, double Release)[] limits =
            [
                Get(alarm.LowLowLimit, alarm.LowLowDeadband, 1),
                Get(alarm.LowLimit, alarm.LowDeadband, 1),
                Get(alarm.HighLimit, alarm.HighDeadband, -1),
                Get(alarm.HighHighLimit, alarm.HighHighDeadband, -1)
            ];

            (double? Limit, double Release) Get(
                PropertyState<double>? limit, PropertyState<double>? deadband, int direction)
            {
                if (limit == null)
                {
                    return (null, 0);
                }
                double width = newDeadband ?? deadband?.Value ?? 0;
                return (limit.Value, width >= 0 ? limit.Value + (direction * width) : double.NaN);
            }

            double previous = double.NegativeInfinity;
            double previousRelease = double.NegativeInfinity;
            foreach ((double? limit, double release) in limits)
            {
                if (limit is not { } value)
                {
                    continue;
                }
                if (double.IsNaN(value) ||
                    double.IsInfinity(value) ||
                    double.IsNaN(release) ||
                    double.IsInfinity(release) ||
                    Math.Min(value, release) <= previous ||
                    value <= previousRelease)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadConfigurationError,
                        "The limits of alarm '{0}' must be finite and in ascending order, and a deadband must not " +
                        "reach the next limit.",
                        alarm.BrowseName);
                }
                previous = value;
                previousRelease = release;
            }
            if (double.IsNegativeInfinity(previous))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError, "Alarm '{0}' has no limit.", alarm.BrowseName);
            }
        }

        private static bool IsAbove(
            double value, PropertyState<double>? limit, PropertyState<double>? deadband, bool held, bool activeAtLimit)
        {
            return limit != null && IsBeyond(value - limit.Value, deadband, held, activeAtLimit);
        }

        private static bool IsBelow(
            double value, PropertyState<double>? limit, PropertyState<double>? deadband, bool held, bool activeAtLimit)
        {
            return limit != null && IsBeyond(limit.Value - value, deadband, held, activeAtLimit);
        }

        private static bool IsBeyond(double excess, PropertyState<double>? deadband, bool held, bool activeAtLimit)
        {
            if (excess > 0 || (activeAtLimit && excess == 0))
            {
                return true;
            }
            return held && deadband is { Value: > 0 } && excess >= -deadband.Value;
        }
    }
}
