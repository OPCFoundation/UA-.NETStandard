// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua;

namespace Alarms
{
    public class NonExclusiveDeviationAlarmTypeHolder : NonExclusiveLimitHolder
    {
        public NonExclusiveDeviationAlarmTypeHolder(
            AlarmNodeManager alarmNodeManager,
            BaseInstanceState parent,
            SourceController trigger,
            string name,
            SupportedAlarmConditionType alarmConditionType,
            Type controllerType,
            int interval,
            BaseDataVariableState setpoint,
            bool optional = true,
            double maxShelveTime = AlarmDefines.NORMAL_MAX_TIME_SHELVED,
            bool create = true)
            : base(
                alarmNodeManager.Context.Telemetry.CreateLogger<NonExclusiveDeviationAlarmTypeHolder>(),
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
            m_setpoint = setpoint;
            if (create)
            {
                Initialize(ObjectTypes.NonExclusiveDeviationAlarmType, name, maxShelveTime);
            }
        }

        public new void Initialize(
            uint alarmTypeIdentifier,
            string name,
            double maxTimeShelved = AlarmDefines.NORMAL_MAX_TIME_SHELVED)
        {
            m_alarm ??= new NonExclusiveDeviationAlarmState(m_parent);

            base.Initialize(alarmTypeIdentifier, name, maxTimeShelved);

            NonExclusiveDeviationAlarmState alarm = GetAlarm();
            alarm.SetpointNode!.Value = m_setpoint.NodeId;
        }

        /// <inheritdoc/>
        protected override double HighHighLimit => AlarmDefines.HIGHHIGH_DEVIATION;

        /// <inheritdoc/>
        protected override double HighLimit => AlarmDefines.HIGH_DEVIATION;

        /// <inheritdoc/>
        protected override double LowLimit => AlarmDefines.LOW_DEVIATION;

        /// <inheritdoc/>
        protected override double LowLowLimit => AlarmDefines.LOWLOW_DEVIATION;

        /// <summary>
        /// Returns the deviation of the source from the setpoint.
        /// </summary>
        protected override double GetLimitInput()
        {
            return m_setpoint.Value.TryGetValue(out int setpoint)
                ? base.GetLimitInput() - setpoint
                : 0;
        }

        private NonExclusiveDeviationAlarmState GetAlarm()
        {
            return (NonExclusiveDeviationAlarmState)m_alarm;
        }

        private readonly BaseDataVariableState m_setpoint;
    }
}
