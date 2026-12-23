// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Server.Alarms;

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

            m_alarm ??= new AlarmConditionState(m_alarmNodeManager.Server.Telemetry, m_parent);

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

        /// <summary>
        /// Moves the alarm to the state of its source and reports the change.
        /// </summary>
        public override void SetValue(string message = "")
        {
            ushort severity = GetSeverity();
            m_reporter ??= new AlarmConditionReporter(SystemContext, GetAlarm(), new AlarmReporterOptions
            {
                BranchPolicy = SupportsBranching
                    ? AlarmBranchPolicy.UnacknowledgedStates
                    : AlarmBranchPolicy.None,
                MaxBranches = kMaxBranches
            });
            ValueTask transition = m_reporter.ApplyAsync(new AlarmTransition
            {
                State = GetLimitState(severity),
                Severity = (EventSeverity)severity,
                Quality = StatusCodes.Good,
                Message = new LocalizedText(
                    "en", message.Length == 0 ? "Alarm Event Value = " + m_trigger.Value : message)
            });

            // The caller holds the lock of the simulation. The reporter keeps the order of the events.
            if (transition.IsCompleted)
            {
                transition.GetAwaiter().GetResult();
            }
            else
            {
                _ = ObserveAsync(transition);
            }
        }

        private async Task ObserveAsync(ValueTask transition)
        {
            try
            {
                await transition.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("SetValue", ex.Message);
            }
        }

        private static LimitAlarmStates GetLimitState(ushort severity)
        {
            return severity switch
            {
                AlarmDefines.HIGHHIGH_SEVERITY => LimitAlarmStates.HighHigh,
                AlarmDefines.HIGH_SEVERITY => LimitAlarmStates.High,
                AlarmDefines.LOW_SEVERITY => LimitAlarmStates.Low,
                AlarmDefines.LOWLOW_SEVERITY => LimitAlarmStates.LowLow,
                _ => LimitAlarmStates.Inactive
            };
        }

        protected override bool GetRetainState()
        {
            AlarmConditionState alarm = GetAlarm();

            if (!alarm.EnabledState!.Id!.Value)
            {
                return false;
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
            // update the alarm state and produce and event.
            alarm.Message!.Value = LocalizedText.From("The timed shelving period expired.");
            alarm.SetShelvingState(context, false, false, 0);

            base.SetValue(alarm.Message!.Value.Text!);

            return ServiceResult.Good;
        }

        private const int kMaxBranches = 100;

        /// <summary>Created with the first value, when the alarm is initialized.</summary>
        protected AlarmConditionReporter? m_reporter;
    }
}
