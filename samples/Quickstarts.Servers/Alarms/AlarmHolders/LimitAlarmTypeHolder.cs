// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.Logging;
using Opc.Ua;

namespace Alarms
{
    public abstract class LimitAlarmTypeHolder : AlarmConditionTypeHolder
    {
        protected LimitAlarmTypeHolder(
            ILogger logger,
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
                logger,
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
                Initialize(ObjectTypes.LimitAlarmType, name, maxShelveTime);
            }
        }

        public new void Initialize(
            uint alarmTypeIdentifier,
            string name,
            double maxTimeShelved = AlarmDefines.NORMAL_MAX_TIME_SHELVED)
        {
            // Create an alarm and trigger name - Create a base method for creating the trigger, just provide the name

            m_alarm ??= new LimitAlarmState(m_parent);

            LimitAlarmState alarm = GetAlarm();

            alarm.AddHighLimit(SystemContext)
                .AddHighHighLimit(SystemContext)
                .AddLowLimit(SystemContext)
                .AddLowLowLimit(SystemContext);

            if (Optional)
            {
                alarm.AddBaseHighLimit(SystemContext)
                    .AddBaseHighHighLimit(SystemContext)
                    .AddBaseLowLimit(SystemContext)
                    .AddBaseLowLowLimit(SystemContext);
            }

            // Call the base class to set parameters
            base.Initialize(alarmTypeIdentifier, name, maxTimeShelved);

            alarm.HighLimit!.Value = HighLimit;
            alarm.HighHighLimit!.Value = HighHighLimit;
            alarm.LowLimit!.Value = LowLimit;
            alarm.LowLowLimit!.Value = LowLowLimit;

            if (Optional)
            {
                alarm.BaseHighLimit!.Value = HighLimit;
                alarm.BaseHighHighLimit!.Value = HighHighLimit;
                alarm.BaseLowLimit!.Value = LowLimit;
                alarm.BaseLowLowLimit!.Value = LowLowLimit;
            }
            else
            {
                alarm.BaseHighHighLimit = null;
                alarm.BaseLowLimit = null;
                alarm.BaseLowLowLimit = null;
            }
        }

        /// <summary>
        /// The limit of the HighHigh state.
        /// </summary>
        protected virtual double HighHighLimit => AlarmDefines.HIGHHIGH_ALARM;

        /// <summary>
        /// The limit of the High state.
        /// </summary>
        protected virtual double HighLimit => AlarmDefines.HIGH_ALARM;

        /// <summary>
        /// The limit of the Low state.
        /// </summary>
        protected virtual double LowLimit => AlarmDefines.LOW_ALARM;

        /// <summary>
        /// The limit of the LowLow state.
        /// </summary>
        protected virtual double LowLowLimit => AlarmDefines.LOWLOW_ALARM;

        /// <summary>
        /// Returns the quantity that is compared with the limits: the value of the source for a level
        /// alarm, its deviation from the setpoint or its rate of change for the other limit alarms.
        /// </summary>
        protected virtual double GetLimitInput()
        {
            return m_alarmController.GetValue();
        }

        /// <inheritdoc/>
        protected override ushort GetSeverity()
        {
            double input = GetLimitInput();

            if (input <= LowLowLimit)
            {
                return AlarmDefines.LOWLOW_SEVERITY;
            }
            if (input <= LowLimit)
            {
                return AlarmDefines.LOW_SEVERITY;
            }
            if (input >= HighHighLimit)
            {
                return AlarmDefines.HIGHHIGH_SEVERITY;
            }
            if (input >= HighLimit)
            {
                return AlarmDefines.HIGH_SEVERITY;
            }
            return AlarmDefines.INACTIVE_SEVERITY;
        }

        private LimitAlarmState GetAlarm()
        {
            return (LimitAlarmState)m_alarm;
        }
    }
}
