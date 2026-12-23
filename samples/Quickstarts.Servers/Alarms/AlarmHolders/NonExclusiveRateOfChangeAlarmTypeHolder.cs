// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua;

namespace Alarms
{
    public class NonExclusiveRateOfChangeAlarmTypeHolder : NonExclusiveLimitHolder
    {
        public NonExclusiveRateOfChangeAlarmTypeHolder(
            AlarmNodeManager alarmNodeManager,
            BaseInstanceState parent,
            SourceController trigger,
            string name,
            SupportedAlarmConditionType alarmConditionType,
            Type controllerType,
            int interval,
            bool optional = true,
            double maxShelveTime = AlarmDefines.NORMAL_MAX_TIME_SHELVED,
            bool create = true)
            : base(
                alarmNodeManager.Context.Telemetry.CreateLogger<NonExclusiveRateOfChangeAlarmTypeHolder>(),
                alarmNodeManager,
                parent,
                trigger,
                name,
                alarmConditionType,
                controllerType,
                interval,
                optional,
                maxShelveTime,
                false)
        {
            if (create)
            {
                Initialize(ObjectTypes.NonExclusiveRateOfChangeAlarmType, name, maxShelveTime);
            }
        }

        public new void Initialize(
            uint alarmTypeIdentifier,
            string name,
            double maxTimeShelved = AlarmDefines.NORMAL_MAX_TIME_SHELVED)
        {
            m_alarm ??= new NonExclusiveRateOfChangeAlarmState(m_parent);

            base.Initialize(alarmTypeIdentifier, name, maxTimeShelved);
        }

        /// <inheritdoc/>
        protected override double HighHighLimit => AlarmDefines.HIGHHIGH_RATE;

        /// <inheritdoc/>
        protected override double HighLimit => AlarmDefines.HIGH_RATE;

        /// <inheritdoc/>
        protected override double LowLimit => AlarmDefines.LOW_RATE;

        /// <inheritdoc/>
        protected override double LowLowLimit => AlarmDefines.LOWLOW_RATE;

        /// <summary>
        /// Returns the rate of change of the source in units per second.
        /// </summary>
        protected override double GetLimitInput()
        {
            return m_alarmController is RateOfChangeAlarmController controller ? controller.RateOfChange : 0;
        }
    }
}
