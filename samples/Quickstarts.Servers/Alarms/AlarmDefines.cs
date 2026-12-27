// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Alarms
{
    public static class AlarmDefines
    {
        public const int MAX_VALUE = 100;
        public const int MIN_VALUE = 0;
        public const int NORMAL_START_VALUE = 50;

        public const int HIGHHIGH_ALARM = 90;
        public const int HIGH_ALARM = 70;
        public const int LOW_ALARM = 30;
        public const int LOWLOW_ALARM = 10;

        // Limits of the deviation from the setpoint. With the default setpoint
        // (NORMAL_START_VALUE) they are reached at the same values as the limits above.
        public const int HIGHHIGH_DEVIATION = HIGHHIGH_ALARM - NORMAL_START_VALUE;
        public const int HIGH_DEVIATION = HIGH_ALARM - NORMAL_START_VALUE;
        public const int LOW_DEVIATION = LOW_ALARM - NORMAL_START_VALUE;
        public const int LOWLOW_DEVIATION = LOWLOW_ALARM - NORMAL_START_VALUE;

        // Limits of the rate of change in units per second. The simulated rate is a multiple of 5;
        // the limits lie between two rates, so rounding cannot move a rate across its limit.
        public const double HIGHHIGH_RATE = HIGHHIGH_DEVIATION - 2.5;
        public const double HIGH_RATE = HIGH_DEVIATION - 2.5;
        public const double LOW_RATE = LOW_DEVIATION + 2.5;
        public const double LOWLOW_RATE = LOWLOW_DEVIATION + 2.5;

        public const int INACTIVE_SEVERITY = 100;

        public const int HIGHHIGH_SEVERITY = 850;
        public const int HIGH_SEVERITY = 450;
        public const int LOW_SEVERITY = 400;
        public const int LOWLOW_SEVERITY = 800;

        public const int BOOL_SEVERITY = 500;

        public const double NORMAL_MAX_TIME_SHELVED = 2000000;

        /// <summary>
        /// The number of branches that a condition keeps.
        /// </summary>
        public const int MAX_BRANCHES = 10;

        public const double SHORT_MAX_TIME_SHELVED = 30000;

        public const int MILLISECONDS_PER_SECOND = 1000;
        public const int MILLISECONDS_PER_MINUTE = 60 * MILLISECONDS_PER_SECOND;
        public const int MILLISECONDS_PER_HOUR = 60 * MILLISECONDS_PER_MINUTE;
        public const int MILLISECONDS_PER_DAY = 24 * MILLISECONDS_PER_HOUR;
        public const int MILLISECONDS_PER_WEEK = 7 * MILLISECONDS_PER_DAY;
        public const int MILLISECONDS_PER_TWO_WEEKS = 2 * MILLISECONDS_PER_WEEK;

        public const string TRIGGER_EXTENSION = ".Trigger";
        public const string ALARM_EXTENSION = ".Alarm";
        public const string DISCREPANCY_TARGET_NAME = "TargetValueNodeId";
    }
}
