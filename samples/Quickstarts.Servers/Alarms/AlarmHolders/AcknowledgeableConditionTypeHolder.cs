// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Opc.Ua;

namespace Alarms
{
    // Ignore all optionals for Confirm, as it should be supported.
    // For this object, that means remove all optional conditions.

    public abstract class AcknowledgeableConditionTypeHolder : ConditionTypeHolder
    {
        protected AcknowledgeableConditionTypeHolder(
            ILogger logger,
            AlarmNodeManager alarmNodeManager,
            BaseInstanceState parent,
            SourceController trigger,
            string name,
            SupportedAlarmConditionType alarmConditionType,
            Type controllerType,
            int interval,
            bool optional = true,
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
                optional)
        {
            if (create)
            {
                Initialize(ObjectTypes.AcknowledgeableConditionType, name);
            }
        }

        protected new void Initialize(uint alarmTypeIdentifier, string name)
        {
            // Create an alarm and trigger name - Create a base method for creating the trigger, just provide the name

            m_alarm ??= new AcknowledgeableConditionState(m_parent);

            AcknowledgeableConditionState alarm = GetAlarm();
            InitializeInternal(alarm);

            // Call the base class to set parameters
            base.Initialize(alarmTypeIdentifier, name);

            EnsureTransitionTime(alarm.AckedState!);
            if (alarm.ConfirmedState != null)
            {
                EnsureTransitionTime(alarm.ConfirmedState);
            }

            alarm.SetAcknowledgedState(SystemContext, acknowledged: true);

            if (alarm.ConfirmedState != null)
            {
                alarm.SetConfirmedState(SystemContext, confirmed: true);
                alarm.OnConfirm = OnConfirm;
            }

            alarm.Retain!.Value = GetRetainState();
            alarm.AutoReportStateChanges = true;
        }

        private void InitializeInternal(AcknowledgeableConditionState alarm)
        {
            alarm.OnAcknowledge = OnAcknowledge;

            if (Optional)
            {
                alarm.AddConfirmedState(SystemContext).AddConfirm(SystemContext);
            }
        }

        public override void SetValue(string message = "")
        {
            bool requiresUpdate = false;

            if (ShouldEvent() || message.Length > 0)
            {
                requiresUpdate = true;
                AcknowledgeableConditionState alarm = GetAlarm();
                if (IsActive())
                {
                    Log("AcknowledgeableConditionTypeHolder", "Setting Acked State to false");
                    alarm.SetAcknowledgedState(SystemContext, acknowledged: false);
                    if (alarm.SupportsConfirm())
                    {
                        alarm.SetConfirmedState(SystemContext, confirmed: false);
                    }
                    // A disabled condition is never retained (Part 9 §5.5.2).
                    alarm.Retain!.Value = alarm.EnabledState!.Id!.Value;
                }
                else
                {
                    alarm.Retain!.Value = GetRetainState();
                }
            }

            if (requiresUpdate)
            {
                base.SetValue(message);
            }
        }

        protected override bool GetRetainState()
        {
            AcknowledgeableConditionState alarm = GetAlarm();

            if (!alarm.EnabledState!.Id!.Value)
            {
                return false;
            }

            if (HasBranches())
            {
                // Retained as long as a branch needs attention (Part 9 5.5.2).
                return true;
            }

            bool retainState = true;
            if (alarm.AckedState!.Id!.Value &&
                (!alarm.SupportsConfirm() || alarm.ConfirmedState!.Id!.Value))
            {
                retainState = false;
            }

            return retainState;
        }

        private AcknowledgeableConditionState GetAlarm(BaseEventState? alarm = null)
        {
            alarm ??= m_alarm;
            return (AcknowledgeableConditionState)alarm;
        }

        private AcknowledgeableConditionState? GetAlarmOrBranch(ByteString eventId)
        {
            AcknowledgeableConditionState? alarmOrBranch = null;

            AcknowledgeableConditionState alarm = GetAlarm();
            ConditionState? alarmOrBranchConditionState = alarm.GetEventByEventId(eventId);
            if (alarmOrBranchConditionState != null)
            {
                alarmOrBranch = (AcknowledgeableConditionState)alarmOrBranchConditionState;
            }
            return alarmOrBranch;
        }

        private ServiceResult OnAcknowledge(
            ISystemContext context,
            ConditionState condition,
            ByteString eventId,
            LocalizedText comment)
        {
            string eventIdString = eventId.ToHexString();

            if (m_acked.Contains(eventIdString))
            {
                LogError("OnAcknowledge", EventErrorMessage(eventId) + " already acknowledged");
                return StatusCodes.BadConditionBranchAlreadyAcked;
            }

            AcknowledgeableConditionState? alarm = GetAlarmOrBranch(eventId);

            if (alarm == null)
            {
                LogError("OnAcknowledge", EventErrorMessage(eventId));
                return StatusCodes.BadEventIdUnknown;
            }

            m_acked.Add(eventIdString);

            if (alarm.AckedState!.Id!.Value)
            {
                return StatusCodes.BadConditionBranchAlreadyAcked;
            }

            // No Confirming on Acknowledge tests
            if (m_alarmNodeManager.GetUnitFromNodeState(alarm) == "Acknowledge")
            {
                alarm.SetConfirmedState(SystemContext, confirmed: true);
                Log("OnAcknowledge", "Ignore Confirmed State, setting confirmed to true");
            }
            else
            {
                alarm.Message!.Value = LocalizedText.From("User Acknowledged Event " + DateTime.Now.ToShortTimeString());
                Log("OnAcknowledge", "Setting Confirmed State to False");
                alarm.SetConfirmedState(SystemContext, confirmed: false);
            }

            if (CanSetComment(comment))
            {
                alarm.SetComment(SystemContext, comment, context?.UserId ?? string.Empty);
            }

            m_alarmController.OnAcknowledge();

            // TODO This will need to go away
            alarm.Retain!.Value = GetRetainState();

            return ServiceResult.Good;
        }

        private ServiceResult OnConfirm(
            ISystemContext context,
            ConditionState condition,
            ByteString eventId,
            LocalizedText comment)
        {
            string eventIdString = eventId.ToHexString();

            Log(
                "OnConfirm",
                $"Called with eventId {eventIdString} Comment {comment.Text ?? "(empty)"}");

            if (m_confirmed.Contains(eventIdString))
            {
                LogError("OnConfirm", EventErrorMessage(eventId) + " already confirmed");
                return StatusCodes.BadConditionBranchAlreadyConfirmed;
            }

            AcknowledgeableConditionState? alarm = GetAlarmOrBranch(eventId);

            if (alarm == null)
            {
                LogError("OnConfirm", EventErrorMessage(eventId));

                return StatusCodes.BadEventIdUnknown;
            }

            m_confirmed.Add(eventIdString);

            alarm.Message!.Value = LocalizedText.From("User Confirmed Event " + DateTime.Now.ToShortTimeString());

            if (CanSetComment(comment))
            {
                alarm.SetComment(SystemContext, comment, context?.UserId ?? string.Empty);
            }

            m_alarmController.OnAcknowledge();

            // TODO Go Away?
            alarm.Retain!.Value = GetRetainState();

            return ServiceResult.Good;
        }

        protected HashSet<string> m_acked = [];
        protected HashSet<string> m_confirmed = [];
    }
}
