// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Numerics;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Derives the state of an alarm from its input.
    /// </summary>
    internal interface IAlarmRule
    {
        /// <summary>
        /// Gets the variable the input is compared with, or null.
        /// </summary>
        BaseVariableState? Reference { get; }

        /// <summary>
        /// Gets how often the input is sampled, or null to evaluate every change of the input.
        /// </summary>
        TimeSpan? SamplingInterval { get; }

        /// <summary>
        /// Gets the time the input has to follow a change of the reference, or null.
        /// </summary>
        TimeSpan? ExpectedTime { get; }

        /// <summary>
        /// Evaluates a sample.
        /// </summary>
        /// <param name="input">The input.</param>
        /// <param name="reference">The value of <see cref="Reference"/>.</param>
        /// <param name="elapsed">The time since the last sample; zero for the first one.</param>
        /// <param name="current">The current state of the alarm.</param>
        /// <returns>The evaluation, or null if the sample is not enough for one.</returns>
        AlarmEvaluation? Evaluate(
            in DataValue input, in DataValue reference, TimeSpan elapsed, LimitAlarmStates current);
    }

    /// <summary>
    /// Compares the input, or its deviation from a setpoint, with the limits of the alarm.
    /// </summary>
    internal sealed class LimitAlarmRule : IAlarmRule
    {
        public LimitAlarmRule(LimitAlarmState alarm, BaseVariableState? setpoint, bool activeAtLimit)
        {
            m_alarm = alarm;
            Reference = setpoint;
            m_activeAtLimit = activeAtLimit;
        }

        /// <inheritdoc/>
        public BaseVariableState? Reference { get; }

        /// <inheritdoc/>
        public TimeSpan? SamplingInterval => null;

        /// <inheritdoc/>
        public TimeSpan? ExpectedTime => null;

        /// <inheritdoc/>
        public AlarmEvaluation? Evaluate(
            in DataValue input, in DataValue reference, TimeSpan elapsed, LimitAlarmStates current)
        {
            StatusCode quality = AlarmInput.GetNumber(input, out double value);
            if (Reference != null && !StatusCode.IsBad(quality))
            {
                StatusCode setpointQuality = AlarmInput.GetNumber(reference, out double setpoint);
                value -= setpoint;
                quality = AlarmInput.GetWorst(quality, setpointQuality);
            }
            bool bad = StatusCode.IsBad(quality);
            return new AlarmEvaluation
            {
                State = bad ? current : AlarmLimitEvaluator.GetState(m_alarm, value, current, m_activeAtLimit),
                Value = bad ? Variant.Null : new Variant(value),
                Quality = quality,
                Time = AlarmInput.GetTime(input, reference)
            };
        }

        private readonly LimitAlarmState m_alarm;
        private readonly bool m_activeAtLimit;
    }

    /// <summary>
    /// Compares the change of the input per second with the limits of the alarm.
    /// </summary>
    internal sealed class RateOfChangeAlarmRule : IAlarmRule
    {
        public RateOfChangeAlarmRule(LimitAlarmState alarm, TimeSpan samplingInterval, bool activeAtLimit)
        {
            m_alarm = alarm;
            SamplingInterval = samplingInterval;
            m_activeAtLimit = activeAtLimit;
        }

        /// <inheritdoc/>
        public BaseVariableState? Reference => null;

        /// <inheritdoc/>
        public TimeSpan? SamplingInterval { get; }

        /// <inheritdoc/>
        public TimeSpan? ExpectedTime => null;

        /// <inheritdoc/>
        public AlarmEvaluation? Evaluate(
            in DataValue input, in DataValue reference, TimeSpan elapsed, LimitAlarmStates current)
        {
            StatusCode quality = AlarmInput.GetNumber(input, out double value);
            if (StatusCode.IsBad(quality))
            {
                m_last = null;
                return new AlarmEvaluation { State = current, Quality = quality, Time = input.SourceTimestamp };
            }

            double? last = m_last;
            m_last = value;
            if (last == null || elapsed <= TimeSpan.Zero)
            {
                return null;
            }

            double rate = (value - last.Value) / elapsed.TotalSeconds;
            return new AlarmEvaluation
            {
                State = AlarmLimitEvaluator.GetState(m_alarm, rate, current, m_activeAtLimit),
                Value = new Variant(rate),
                Quality = quality,

                // The rate belongs to the sample, not to the last change of the input.
                Time = DateTimeUtc.MinValue
            };
        }

        private readonly LimitAlarmState m_alarm;
        private readonly bool m_activeAtLimit;
        private double? m_last;
    }

    /// <summary>
    /// Compares the input with the value it has in the normal state.
    /// </summary>
    internal sealed class EqualityAlarmRule : IAlarmRule
    {
        /// <summary>
        /// Creates the rule for a constant normal value.
        /// </summary>
        public EqualityAlarmRule(Variant normalValue)
        {
            m_normalValue = normalValue;
        }

        /// <summary>
        /// Creates the rule for a variable that has the normal value.
        /// </summary>
        public EqualityAlarmRule(BaseVariableState reference, TimeSpan? expectedTime, double tolerance)
        {
            Reference = reference;
            ExpectedTime = expectedTime;
            m_tolerance = tolerance;
        }

        /// <inheritdoc/>
        public BaseVariableState? Reference { get; }

        /// <inheritdoc/>
        public TimeSpan? SamplingInterval => null;

        /// <inheritdoc/>
        public TimeSpan? ExpectedTime { get; }

        /// <inheritdoc/>
        public AlarmEvaluation? Evaluate(
            in DataValue input, in DataValue reference, TimeSpan elapsed, LimitAlarmStates current)
        {
            StatusCode quality = Reference == null
                ? input.StatusCode
                : AlarmInput.GetWorst(input.StatusCode, reference.StatusCode);
            LimitAlarmStates state = current;
            if (!StatusCode.IsBad(quality))
            {
                state = IsNormal(input.WrappedValue, Reference == null ? m_normalValue : reference.WrappedValue)
                    ? LimitAlarmStates.Inactive
                    : LimitAlarmStates.High;
            }
            return new AlarmEvaluation
            {
                State = state,
                Value = input.WrappedValue,
                Quality = quality,
                Time = AlarmInput.GetTime(input, reference)
            };
        }

        private bool IsNormal(in Variant value, in Variant normalValue)
        {
            if (value == normalValue)
            {
                return true;
            }
            // A double does not hold every 64 bit integer.
            bool isInteger = AlarmInput.TryGetInteger(value, out decimal integer);
            bool isNormalInteger = AlarmInput.TryGetInteger(normalValue, out decimal normalInteger);
            if (isInteger && isNormalInteger)
            {
                return (double)Math.Abs(integer - normalInteger) <= m_tolerance;
            }
            if (!AlarmInput.TryGetNumber(value, out double number) ||
                !AlarmInput.TryGetNumber(normalValue, out double normalNumber))
            {
                return false;
            }
            double difference = isInteger ? GetDifference(integer, normalNumber)
                : isNormalInteger ? GetDifference(normalInteger, number)
                : number - normalNumber;
            return Math.Abs(difference) <= m_tolerance;
        }

        /// <summary>
        /// Subtracts a floating point value from an integer without rounding the integer first.
        /// </summary>
        private static double GetDifference(decimal integer, double number)
        {
            if (double.IsNaN(number) || double.IsInfinity(number))
            {
                return double.NaN;
            }
            double whole = Math.Truncate(number);
            return (double)(new BigInteger(integer) - new BigInteger(whole)) - (number - whole);
        }

        private readonly Variant m_normalValue;
        private readonly double m_tolerance;
    }

    /// <summary>
    /// Leaves the decision about the state to a function of the application.
    /// </summary>
    internal sealed class CustomAlarmRule : IAlarmRule
    {
        public CustomAlarmRule(Func<DataValue, LimitAlarmStates, LimitAlarmStates> getState)
        {
            m_getState = getState;
        }

        /// <inheritdoc/>
        public BaseVariableState? Reference => null;

        /// <inheritdoc/>
        public TimeSpan? SamplingInterval => null;

        /// <inheritdoc/>
        public TimeSpan? ExpectedTime => null;

        /// <inheritdoc/>
        public AlarmEvaluation? Evaluate(
            in DataValue input, in DataValue reference, TimeSpan elapsed, LimitAlarmStates current)
        {
            return new AlarmEvaluation
            {
                State = StatusCode.IsBad(input.StatusCode) ? current : m_getState(input, current),
                Value = input.WrappedValue,
                Quality = input.StatusCode,
                Time = input.SourceTimestamp
            };
        }

        private readonly Func<DataValue, LimitAlarmStates, LimitAlarmStates> m_getState;
    }

    /// <summary>
    /// Reads the values alarms compare.
    /// </summary>
    internal static class AlarmInput
    {
        /// <summary>
        /// Converts a numeric scalar.
        /// </summary>
        public static bool TryGetNumber(in Variant value, out double number)
        {
            number = 0;
            return value.TypeInfo.ValueRank == ValueRanks.Scalar &&
                value.TypeInfo.BuiltInType is >= BuiltInType.SByte and <= BuiltInType.Double &&
                value.ConvertToDouble().TryGetValue(out number);
        }

        /// <summary>
        /// Converts an integer scalar without a loss of precision.
        /// </summary>
        public static bool TryGetInteger(in Variant value, out decimal number)
        {
            number = 0;
            if (value.TypeInfo.ValueRank != ValueRanks.Scalar ||
                value.TypeInfo.BuiltInType is < BuiltInType.SByte or > BuiltInType.UInt64)
            {
                return false;
            }
            if (value.TryGetValue(out ulong unsigned))
            {
                number = unsigned;
                return true;
            }
            if (value.ConvertToInt64().TryGetValue(out long signed))
            {
                number = signed;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Reads a finite number and returns its quality, which is bad if there is none.
        /// </summary>
        public static StatusCode GetNumber(in DataValue value, out double number)
        {
            number = 0;
            if (StatusCode.IsBad(value.StatusCode))
            {
                return value.StatusCode;
            }
            if (!TryGetNumber(value.WrappedValue, out number))
            {
                return StatusCodes.BadTypeMismatch;
            }
            return double.IsNaN(number) || double.IsInfinity(number) ? StatusCodes.BadOutOfRange : value.StatusCode;
        }

        /// <summary>
        /// Returns the worse of two qualities, the first one if they are equally bad.
        /// </summary>
        public static StatusCode GetWorst(StatusCode first, StatusCode second)
        {
            return GetRank(second) > GetRank(first) ? second : first;
        }

        /// <summary>
        /// Returns the time the input or the value it is compared with changed last.
        /// </summary>
        public static DateTimeUtc GetTime(in DataValue input, in DataValue reference)
        {
            return reference.SourceTimestamp > input.SourceTimestamp
                ? reference.SourceTimestamp
                : input.SourceTimestamp;
        }

        private static int GetRank(StatusCode quality)
        {
            return StatusCode.IsBad(quality) ? 2 : StatusCode.IsUncertain(quality) ? 1 : 0;
        }
    }
}
