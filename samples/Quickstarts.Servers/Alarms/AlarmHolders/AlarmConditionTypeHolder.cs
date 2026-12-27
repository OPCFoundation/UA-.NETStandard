// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Opc.Ua;

namespace Alarms
{
    public abstract class AlarmConditionTypeHolder : AcknowledgeableConditionTypeHolder
    {
        protected AlarmConditionTypeHolder(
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
                false)
        {
            if (create)
            {
                Initialize(ObjectTypes.AlarmConditionType, name, maxShelveTime);
            }
        }

        public void Initialize(
            uint alarmTypeIdentifier,
            string name,
            double maxTimeShelved = AlarmDefines.NORMAL_MAX_TIME_SHELVED)
        {
            // Create an alarm and trigger name - Create a base method for creating the trigger, just provide the name

            m_alarm ??= new AlarmConditionState(m_alarmNodeManager.Context.Telemetry, m_parent);

            AlarmConditionState alarm = GetAlarm();

            if (Optional)
            {
                // The generated factories set the BrowseName and the ReferenceType: a child
                // created with new() is an event field, but a client cannot find it by browsing.
                alarm.AddSuppressedState(SystemContext)
                    .AddOutOfServiceState(SystemContext)
                    .AddSilenceState(SystemContext)
                    .AddShelvingState(SystemContext)
                    .AddMaxTimeShelved(SystemContext)
                    .AddLatchedState(SystemContext)
                    // An active alarm latches; without Reset it would be retained forever.
                    .AddReset(SystemContext);
                alarm.ShelvingState!.AddLastTransition(SystemContext);
            }

            // Call the base class to set parameters
            base.Initialize(alarmTypeIdentifier, name);

            EnsureTransitionTime(alarm.ActiveState!);
            alarm.SetActiveState(SystemContext, active: false);
            alarm.InputNode!.Value = m_trigger.NodeId;

            if (Optional)
            {
                alarm.SetSuppressedState(SystemContext, suppressed: false);
                alarm.SetOutOfServiceState(SystemContext, outOfService: false);
                alarm.SetSilenceState(SystemContext, silenced: false);
                alarm.SetShelvingState(
                    SystemContext,
                    shelved: false,
                    oneShot: false,
                    shelvingTime: double.MaxValue);
                alarm.ShelvingState!.LastTransition!.Value = new LocalizedText(string.Empty);
                alarm.ShelvingState.LastTransition.Id!.Value = default;

                alarm.OnShelve = OnShelve;
                alarm.OnTimedUnshelve = OnTimedUnshelve;
                alarm.UnshelveTimeUpdateRate = 2000;

                alarm.MaxTimeShelved!.Value = maxTimeShelved;

                alarm.LatchedState!.Value = new LocalizedText(string.Empty);
                alarm.LatchedState.Id!.Value = false;
            }
            else
            {
                alarm.ShelvingState = null;
                alarm.LatchedState = null;
                alarm.SilenceState = null;
                alarm.OutOfServiceState = null;
            }

            alarm.AudibleSound = null;
            alarm.AudibleEnabled = null;
        }

        public override void SetValue(string message = "")
        {
            bool setValue = false;
            AlarmConditionState alarm = GetAlarm();

            if (ShouldEvent())
            {
                alarm.SetActiveState(SystemContext, IsActive());

                setValue = true;
            }

            if (UpdateShelving())
            {
                if (message.Length == 0)
                {
                    message = "Updating due to Shelving State Update: " +
                        alarm.ShelvingState!.CurrentState!.Value;
                }
                setValue = true;
            }
            else if (UpdateSuppression())
            {
                if (message.Length == 0)
                {
                    message = "Updating due to Suppression Update: " + alarm.SuppressedState!.Value;
                }
                setValue = true;
            }

            if (setValue)
            {
                base.SetValue(message);
            }
        }

        protected override bool GetRetainState()
        {
            AlarmConditionState alarm = GetAlarm();

            if (!alarm.EnabledState!.Id!.Value)
            {
                return false;
            }

            if (HasBranches())
            {
                // Retained as long as a branch needs attention (Part 9 5.5.2).
                return true;
            }

            if (alarm.LatchedState?.Id?.Value == true)
            {
                // Only Reset releases a latched alarm.
                return true;
            }

            bool retainState = true;

            if (!alarm.ActiveState!.Id!.Value && alarm.AckedState!.Id!.Value)
            {
                if (Optional)
                {
                    if (alarm.ConfirmedState!.Id!.Value)
                    {
                        retainState = false;
                    }
                }
                else
                {
                    retainState = false;
                }
            }

            return retainState;
        }

        protected override void SetActive(BaseEventState state, bool activeState)
        {
            AlarmConditionState alarm = GetAlarm(state);
            alarm.SetActiveState(SystemContext, activeState);
        }

        protected override bool UpdateShelving()
        {
            // Don't have to worry about changing state to Unshelved, there is an SDK timer to deal with that.
            return false;
        }

        protected override bool UpdateSuppression()
        {
            bool update = false;
            if (Optional)
            {
                AlarmConditionState alarm = GetAlarm();

                if (m_alarmController.ShouldSuppress())
                {
                    alarm.SetSuppressedState(SystemContext, true);
                    update = true;
                }

                if (m_alarmController.ShouldUnsuppress())
                {
                    alarm.SetSuppressedState(SystemContext, false);
                    update = true;
                }
            }
            return update;
        }

        private AlarmConditionState GetAlarm(BaseEventState? alarm = null)
        {
            alarm ??= m_alarm;
            return (AlarmConditionState)alarm;
        }

        private ServiceResult OnShelve(
            ISystemContext context,
            AlarmConditionState alarm,
            bool shelving,
            bool oneShot,
            double shelvingTime)
        {
            string shelved = "Shelved";
            string dueTo = string.Empty;

            if (shelving)
            {
                if (oneShot)
                {
                    dueTo = " due to OneShotShelve";
                }
                else
                {
                    dueTo = " due to TimedShelve of " +
                        shelvingTime.ToString(CultureInfo.InvariantCulture);
                }
            }
            else
            {
                shelved = "Unshelved";
            }

            alarm.Message!.Value = LocalizedText.From("The alarm is " + shelved + dueTo);
            alarm.SetShelvingState(context, shelving, oneShot, shelvingTime);

            return ServiceResult.Good;
        }

        /// <summary>
        /// Called when the alarm is shelved.
        /// </summary>
        private ServiceResult OnTimedUnshelve(ISystemContext context, AlarmConditionState alarm)
        {
            DateTime expired = alarm.UnshelveTime;

            GetNodeManager().UpdateAlarmState(() =>
            {
                // A method call may have unshelved the alarm or shelved it again before the timer got the
                // lock. UnshelveTime is MinValue once a read has seen the period expire.
                if (alarm.ShelvingState!.CurrentState!.Id!.Value == ObjectIds.ShelvedStateMachineType_Unshelved ||
                    (alarm.UnshelveTime != DateTime.MinValue && alarm.UnshelveTime != expired))
                {
                    return;
                }

                // update the alarm state and produce and event.
                alarm.Message!.Value = LocalizedText.From("The timed shelving period expired.");
                alarm.SetShelvingState(context, false, false, 0);

                base.SetValue(alarm.Message!.Value.Text!);
            });

            return ServiceResult.Good;
        }
    }
}
