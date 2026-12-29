// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// When the next sample of a data change queue is due, in milliseconds on the clock of the queue.
    /// </summary>
    /// <param name="NextSampleTime">When the next sample is due; zero before the first one.</param>
    /// <param name="Interval">The sampling interval; every value is a sample when it is not positive.</param>
    internal readonly record struct SampleSchedule(long NextSampleTime, long Interval)
    {
        /// <summary>
        /// Whether a value received at the given time comes before the next sample is due, so it
        /// replaces the last one.
        /// </summary>
        public bool IsTooSoon(long now)
        {
            return now < NextSampleTime;
        }

        /// <summary>
        /// The schedule after a sample received at the given time.
        /// </summary>
        public SampleSchedule After(long now)
        {
            if (NextSampleTime <= 0)
            {
                return this with { NextSampleTime = now + Interval };
            }
            long delta = now - NextSampleTime;
            return Interval > 0 && delta >= 0
                ? this with { NextSampleTime = NextSampleTime + (((delta / Interval) + 1) * Interval) }
                : this;
        }

        /// <summary>
        /// The schedule that makes the next value a sample, whenever it comes.
        /// </summary>
        public SampleSchedule Restart()
        {
            return this with { NextSampleTime = 0 };
        }

        /// <summary>
        /// The schedule with another sampling interval.
        /// </summary>
        /// <remarks>
        /// Zero means no sample has been queued yet: the first one anchors the next sample time to
        /// the current clock. Only an absolute next sample time is rebased onto the new interval; a
        /// relative interval must never be used as an absolute timestamp, or samples coalesce while
        /// the host clock is below it.
        /// </remarks>
        public SampleSchedule WithInterval(long interval)
        {
            if (interval <= 0 || NextSampleTime <= 0)
            {
                return new SampleSchedule(0, interval);
            }
            if (interval == Interval)
            {
                return this;
            }
            long lastSampleTime = Interval <= NextSampleTime ? NextSampleTime - Interval : NextSampleTime;
            return new SampleSchedule(lastSampleTime + interval, interval);
        }
    }
}
