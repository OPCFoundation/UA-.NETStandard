// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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
    /// that computes the rate from two values and their source timestamps gets the same result.
    /// </remarks>
    public class RateOfChangeAlarmController : AlarmController
    {
        /// <summary>
        /// Creates the controller for a variable of the DataType Double.
        /// </summary>
        public RateOfChangeAlarmController(
            BaseDataVariableState variable,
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

        /// <inheritdoc/>
        public override void Stop()
        {
            base.Stop();

            // The time until the next sample is no part of the cycle.
            m_hasSample = false;
        }

        /// <inheritdoc/>
        public override bool Update(ISystemContext systemContext)
        {
            if (!CanSetValue())
            {
                return false;
            }

            int level = 0;
            bool active = false;
            GetValue(ref level, ref active);

            DateTime now = DateTime.UtcNow;
            double value = m_lastValue;
            if (m_hasSample)
            {
                value += (level - m_midpoint) * (now - m_lastSample).TotalSeconds;
            }
            AddSample(value, now);

            m_variable.Value = value;
            m_variable.Timestamp = now;
            m_variable.ClearChangeMasks(systemContext, false);
            return true;
        }

        /// <summary>
        /// Takes a value written by a client as the next sample.
        /// </summary>
        public void AddManualSample(double value)
        {
            AddSample(value, DateTime.UtcNow);
        }

        private void AddSample(double value, DateTime now)
        {
            double seconds = (now - m_lastSample).TotalSeconds;
            RateOfChange = m_hasSample && seconds > 0 ? (value - m_lastValue) / seconds : 0;
            m_lastValue = value;
            m_lastSample = now;
            m_hasSample = true;
        }

        private double m_lastValue;
        private DateTime m_lastSample;
        private bool m_hasSample;
    }
}
