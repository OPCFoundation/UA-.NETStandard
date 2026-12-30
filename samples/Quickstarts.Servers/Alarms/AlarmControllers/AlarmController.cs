// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Quickstarts.Servers;

namespace Alarms
{
    /// <summary>
    /// Moves a source through all alarm levels and back while the simulation is started.
    /// </summary>
    public class AlarmController
    {
        /// <summary>
        /// Creates the controller for a variable of the DataType Int32 or Boolean.
        /// </summary>
        public AlarmController(
            BaseVariableState variable, int interval, bool isBoolean, ITelemetryContext telemetry)
        {
            m_logger = telemetry.CreateLogger<AlarmController>();
            m_variable = variable;
            m_interval = interval;
            m_isBoolean = isBoolean;
        }

        /// <summary>
        /// The current level between 0 and 100. A boolean source has one too, which decides its value.
        /// </summary>
        public int Level { get; private set; } = AlarmDefines.NORMAL_START_VALUE;

        /// <summary>
        /// Whether the level is beyond a limit.
        /// </summary>
        public bool IsActive => IsBeyondLimit(Level);

        /// <summary>
        /// Returns the level of a sample of the boolean source, which can be older than the current one.
        /// </summary>
        /// <param name="value">The value of the sample.</param>
        /// <param name="time">The source timestamp of the sample.</param>
        public int GetLevel(Variant value, DateTimeUtc time)
        {
            // A client can write another value with the timestamp of a sample.
            bool isActive = value.TryGetValue(out bool active) && active;
            return FindSample(time) is { } level && IsBeyondLimit((int)level) == isActive
                ? (int)level
                : GetLevel(isActive);
        }

        /// <summary>
        /// Starts the alarm cycles for the given time; 0 stands for three minutes.
        /// </summary>
        public void Start(uint seconds = 0)
        {
            Stop();
            m_logger.StartAlarms(seconds);
            m_nextTime = DateTime.Now;
            m_stopTime = m_nextTime.AddSeconds(seconds == 0 ? kDefaultCycleTime : seconds);
            m_allowChanges = true;
        }

        /// <summary>
        /// Ends the alarm cycles. The next cycle starts at the normal level.
        /// </summary>
        public virtual void Stop()
        {
            m_logger.StopAlarms();
            Level = AlarmDefines.NORMAL_START_VALUE;
            m_increment = true;
            m_allowChanges = false;
            m_reset = true;
        }

        /// <summary>
        /// Publishes the next value if it is due.
        /// </summary>
        public void Update(ISystemContext systemContext)
        {
            if (CanSetValue())
            {
                Step();
                m_logger.UpdateValue(Level);
                Publish(systemContext);
            }
        }

        /// <summary>
        /// Continues the cycle from a value written by a client, unless it is out of range.
        /// </summary>
        public void ManualWrite(int value)
        {
            CancelReset();
            if (value is >= AlarmDefines.MIN_VALUE and <= AlarmDefines.MAX_VALUE)
            {
                Level = value;
            }
            else
            {
                m_logger.OutOfRangeManualWrite(value);
            }
        }

        /// <summary>
        /// Continues the cycle from a value written by a client.
        /// </summary>
        public void ManualWrite(bool value)
        {
            CancelReset();
            Level = GetLevel(value);
            m_increment |= value;
        }

        /// <summary>
        /// Keeps the value a client writes after the end of the cycles: the last value of the ended cycle must
        /// not replace it.
        /// </summary>
        protected void CancelReset()
        {
            m_reset = false;
        }

        /// <summary>
        /// Writes the level to the source.
        /// </summary>
        protected virtual void Publish(ISystemContext systemContext)
        {
            DateTime now = DateTime.UtcNow;
            AddSample(now, Level);
            m_variable.Value = m_isBoolean ? new Variant(IsActive) : new Variant(Level);
            m_variable.Timestamp = now;
            m_variable.ClearChangeMasks(systemContext, false);
        }

        /// <summary>
        /// Keeps what the simulation knows about a sample until the alarms evaluated it.
        /// </summary>
        protected void AddSample(DateTime time, double data)
        {
            lock (m_samplesLock)
            {
                m_samples.Enqueue((time, data));
                if (m_samples.Count > kMaxSamples)
                {
                    m_samples.Dequeue();
                }
            }
        }

        /// <summary>
        /// Returns what the simulation knows about the sample with a source timestamp, or null.
        /// </summary>
        protected double? FindSample(DateTimeUtc time)
        {
            double? data = null;
            lock (m_samplesLock)
            {
                foreach ((DateTimeUtc sampleTime, double sampleData) in m_samples)
                {
                    data = sampleTime == time ? sampleData : data;
                }
            }
            return data;
        }

        private static bool IsBeyondLimit(int level)
        {
            return level is >= AlarmDefines.HIGH_ALARM or <= AlarmDefines.LOW_ALARM;
        }

        private static int GetLevel(bool active)
        {
            return active ? AlarmDefines.HIGH_ALARM : AlarmDefines.NORMAL_START_VALUE;
        }

        /// <summary>
        /// Moves the level one step up or down.
        /// </summary>
        /// <remarks>
        /// Boolean and analog sources step alike, so every alarm condition changes
        /// state on the same simulation tick. A client that waits for an event from
        /// each alarm type (CTT A and C Enable Test_003) then sees all of them in one
        /// notification instead of on two unrelated periods.
        /// </remarks>
        protected void Step()
        {
            const int step = 5;
            Level += m_increment ? step : -step;
            if (Level >= AlarmDefines.MAX_VALUE)
            {
                m_increment = false;
            }
            else if (Level <= AlarmDefines.MIN_VALUE)
            {
                m_increment = true;
            }
        }

        /// <summary>
        /// Returns the next whole multiple of <paramref name="interval"/> after
        /// <paramref name="now"/>.
        /// </summary>
        /// <remarks>
        /// Scheduling on shared boundaries instead of "now + interval" keeps controllers with
        /// the same interval in the same simulation pass. Relative scheduling lets each
        /// controller drift by the timer resolution, so the boolean and analog alarms ended up
        /// reporting a simulation tick (and a publish) apart.
        /// </remarks>
        protected static DateTime GetNextIntervalBoundary(DateTime now, int interval)
        {
            long intervalTicks = interval * TimeSpan.TicksPerMillisecond;
            return new DateTime(((now.Ticks / intervalTicks) + 1) * intervalTicks, now.Kind);
        }

        private bool CanSetValue()
        {
            DateTime now = DateTime.Now;
            if (m_allowChanges && now > m_stopTime)
            {
                Stop();
                return false;
            }
            if (!m_allowChanges && !m_reset)
            {
                return false;
            }
            m_reset = false;
            // Start asks for a value at once, and the clock can show the same time as in Start.
            if (now < m_nextTime)
            {
                return false;
            }
            m_nextTime = GetNextIntervalBoundary(now, m_interval);
            return true;
        }

        private const int kDefaultCycleTime = 180;

        // An evaluation of the SDK can have up to 200 samples waiting.
        private const int kMaxSamples = 300;

        /// <summary>The source.</summary>
        protected readonly BaseVariableState m_variable;
        private readonly Lock m_samplesLock = new();
        private readonly Queue<(DateTimeUtc Time, double Data)> m_samples = new();
        private readonly ILogger m_logger;
        private readonly int m_interval;
        private readonly bool m_isBoolean;
        private DateTime m_nextTime;
        private DateTime m_stopTime;
        private bool m_increment = true;
        private bool m_allowChanges;
        private bool m_reset;
    }

    internal static partial class AlarmControllerLog
    {
        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmController + 0, Level = LogLevel.Information,
            Message = "Start the Alarms for {Duration} seconds!")]
        public static partial void StartAlarms(this ILogger logger, uint duration);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmController + 1, Level = LogLevel.Information,
            Message = "Stop the Alarms!")]
        public static partial void StopAlarms(this ILogger logger);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmController + 2, Level = LogLevel.Information,
            Message = "AlarmController Update Value = {Value}")]
        public static partial void UpdateValue(this ILogger logger, int value);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmController + 3, Level = LogLevel.Error,
            Message = "AlarmController Received out of range manual write of {Value}")]
        public static partial void OutOfRangeManualWrite(this ILogger logger, int value);
    }
}
