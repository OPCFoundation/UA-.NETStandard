// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using Opc.Ua;

namespace Alarms
{
    /// <summary>
    /// Drives a source whose rate of change, not its value, runs through the alarm cycle.
    /// </summary>
    /// <remarks>
    /// The rate in units per second is the level of the common sawtooth relative to its midpoint, so a
    /// RateOfChange alarm changes its state on the same step as the level alarms of the other sources.
    /// The value is the integral of the rate over the time that passed between two samples: a client
    /// that computes the rate from two values and their source timestamps gets the same result. The
    /// controller publishes the values that clients write too, with the time it calculates the rate with.
    /// </remarks>
    public class RateOfChangeAlarmController : AlarmController
    {
        /// <summary>
        /// Creates the controller for a variable of the DataType Double.
        /// </summary>
        public RateOfChangeAlarmController(
            BaseVariableState variable,
            int interval,
            bool isBoolean,
            ITelemetryContext telemetry)
            : base(variable, interval, isBoolean, telemetry)
        {
        }

        /// <summary>
        /// The rate of change between the last two samples in units per second.
        /// </summary>
        public double RateOfChange { get; private set; }

        /// <summary>
        /// Returns the rate of change that belongs to the sample with a source timestamp.
        /// </summary>
        public double GetRateOfChange(DateTimeUtc time)
        {
            return FindSample(time) ?? 0;
        }

        /// <inheritdoc/>
        public override void Stop()
        {
            base.Stop();

            // The time until the next sample is no part of the cycle.
            m_hasSample = false;
        }

        /// <inheritdoc/>
        protected override void Publish(ISystemContext systemContext)
        {
            DateTime now = GetSampleTime();
            // A new cycle starts at 0: added to a very large written value the steps would be lost.
            double value = 0;
            if (m_hasSample)
            {
                double rate = Level - AlarmDefines.NORMAL_START_VALUE;
                value = m_lastValue + (rate * (now - m_lastSample).TotalSeconds);
            }
            AddSample(systemContext, value, StatusCodes.Good, now);
        }

        /// <summary>
        /// Publishes a value written by a client as the next sample.
        /// </summary>
        public void AddManualSample(ISystemContext systemContext, double value, StatusCode statusCode)
        {
            CancelReset();
            AddSample(systemContext, value, statusCode, GetSampleTime());
        }

        /// <summary>
        /// The time of a new sample, always later than the last one. The system clock of the .NET
        /// Framework advances in steps of up to 16 ms, so two quick writes could get the same time.
        /// </summary>
        private DateTime GetSampleTime()
        {
            if (!m_hasSample)
            {
                m_clockStart = DateTime.UtcNow;
                m_clock.Restart();
            }
            DateTime now = m_clockStart + m_clock.Elapsed;
            return m_hasSample && now <= m_lastSample ? m_lastSample.AddTicks(1) : now;
        }

        private void AddSample(ISystemContext systemContext, double value, StatusCode statusCode, DateTime now)
        {
            double seconds = (now - m_lastSample).TotalSeconds;
            RateOfChange = m_hasSample && seconds > 0 ? (value - m_lastValue) / seconds : 0;
            m_lastValue = value;
            m_lastSample = now;
            m_hasSample = true;
            AddSample(now, RateOfChange);

            // Stored in one step, so that no client reads the value with the time of another sample.
            m_variable.CompleteValueWrite(
                new ValueWriteRequest(new Variant(value), default, statusCode, now),
                new AttributeWriteResult(ServiceResult.Good),
                null);
            m_variable.ClearChangeMasks(systemContext, false);
        }

        private double m_lastValue;
        private DateTime m_lastSample;
        private bool m_hasSample;
        private DateTime m_clockStart;
        private readonly Stopwatch m_clock = new();
    }
}
