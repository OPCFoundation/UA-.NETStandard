// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Quickstarts.Servers;

namespace Alarms
{
    public abstract class ConditionTypeHolder : BaseEventTypeHolder
    {
        protected ConditionTypeHolder(
            ILogger logger,
            AlarmNodeManager alarmNodeManager,
            BaseInstanceState parent,
            SourceController trigger,
            string name,
            SupportedAlarmConditionType alarmConditionType,
            Type controllerType,
            int interval,
            bool optional)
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
            m_alarmConditionType = alarmConditionType;
        }

        protected new void Initialize(uint alarmTypeIdentifier, string name)
        {
            // this is invalid
            m_alarm ??= new ConditionState(m_parent);

            ConditionState alarm = GetAlarm();

            // Call the base class to set parameters
            base.Initialize(alarmTypeIdentifier, name);

            // Set all ConditionType Parameters
            alarm.ClientUserId!.Value = "Anonymous";
            alarm.ConditionClassId!.Value = m_alarmConditionType.Node;
            alarm.ConditionClassName!.Value
                = new LocalizedText(string.Empty, m_alarmConditionType.ConditionName);
            alarm.ConditionName!.Value = m_alarmRootName;
            m_logger.AlarmConditionName(alarm.ConditionName.Value);

            alarm.BranchId!.Value = new NodeId();
            alarm.Retain!.Value = false;

            EnsureTransitionTime(alarm.EnabledState!);
            alarm.SetEnableState(SystemContext, true);
            alarm.Quality!.Value = StatusCodes.Good;
            alarm.LastSeverity!.Value = AlarmDefines.INACTIVE_SEVERITY;
            alarm.Severity!.Value = AlarmDefines.INACTIVE_SEVERITY;
            alarm.Comment!.Value = new LocalizedText("en", string.Empty);

            // Set Method Handlers
            alarm.OnEnableDisable = OnEnableDisableAlarm;
            alarm.OnAddComment = OnAddComment;

            alarm.ConditionSubClassId = null;
            alarm.ConditionSubClassName = null;
        }

        public BaseEventState? FindBranch()
        {
            return null;
        }

        protected override void CreateBranch()
        {
            ConditionState alarm = GetAlarm();

            int currentSeverity = alarm.Severity!.Value;
            int newSeverity = GetSeverity();
            if (newSeverity == currentSeverity)
            {
                return;
            }

            // A branch is created at the end of an active cycle
            // This could be a transition between alarm states,
            // or a transition to inactive
            // So a branch can only be created when the severity changes.
            // Only a state that still has to be acknowledged or confirmed is kept (Part 9 4.4).
            if (SupportsBranching &&
                m_alarmController.CanCreateBranches &&
                currentSeverity > AlarmDefines.INACTIVE_SEVERITY &&
                alarm.EnabledState!.Id!.Value &&
                alarm is AcknowledgeableConditionState acknowledgeable &&
                (!acknowledgeable.AckedState!.Id!.Value ||
                    (acknowledgeable.SupportsConfirm() && !acknowledgeable.ConfirmedState!.Id!.Value)))
            {
                NodeId branchId = GetNewBranchId();
                ConditionState branch = alarm.CreateBranch(SystemContext, branchId, GetEventTime(alarm))!;

                string postEventId = branch.EventId!.Value.ToHexString();

                Log(
                    "CreateBranch",
                    " Branch " +
                    branchId +
                    " EventId " +
                    postEventId +
                    " created, Message " +
                    alarm.Message!.Value.Text);

                if (alarm.GetBranchCount() > AlarmDefines.MAX_BRANCHES)
                {
                    RemoveOldestBranch(alarm);
                }
                m_alarmController.SetBranchCount(alarm.GetBranchCount());
            }
            else
            {
                // The state ends without a branch, e.g. while the condition is disabled. Its EventIds do not
                // identify the branch that keeps the next state.
                alarm.BeginOccurrence();
            }
        }

        /// <summary>
        /// Removes the oldest branch, and reports it a last time with Retain false. The simulation can run
        /// without a client that acknowledges the states, so the number of branches has to be limited.
        /// </summary>
        private void RemoveOldestBranch(ConditionState alarm)
        {
            ConditionState? oldest = null;
            uint oldestId = uint.MaxValue;
            foreach (ConditionState branch in alarm.GetBranches().Values)
            {
                if (branch.BranchId!.Value.TryGetValue(out uint id) && id < oldestId)
                {
                    oldest = branch;
                    oldestId = id;
                }
            }

            if (oldest != null)
            {
                alarm.RemoveBranch(oldest);
                oldest.Retain!.Value = false;
                ReportEvent(oldest);
            }
        }

        /// <summary>
        /// Removes the branches. Each is reported a last time, with Retain false, and the condition is
        /// reported if only a branch retained it (Part 9 5.5.2).
        /// </summary>
        public override void ClearBranches()
        {
            ConditionState alarm = GetAlarm();
            Dictionary<string, ConditionState> branches = alarm.GetBranches();
            base.ClearBranches();

            foreach (ConditionState branch in branches.Values)
            {
                branch.Retain!.Value = false;
                ReportEvent(branch);
            }

            if (branches.Count > 0 && alarm.Retain!.Value && !GetRetainState())
            {
                alarm.Retain.Value = false;
                ReportEvent();
            }
        }

        /// <summary>
        /// Gets the condition or the branch that an EventId of a method call identifies: the current event of
        /// the condition, or any event of an existing branch.
        /// </summary>
        protected ConditionState? GetConditionOrBranch(ByteString eventId)
        {
            ConditionState alarm = GetAlarm();
            ConditionState? reported = alarm.GetReportedCondition(eventId);
            return ReferenceEquals(reported, alarm) && alarm.EventId!.Value != eventId ? null : reported;
        }

        public override void SetValue(string message = "")
        {
            ConditionState alarm = GetAlarm();

            if (ShouldEvent() || message.Length > 0)
            {
                int newSeverity = GetSeverity();

                alarm.SetSeverity(SystemContext, (EventSeverity)newSeverity);
                if (message.Length == 0)
                {
                    message = "Alarm Event Value = " + m_trigger.Value;
                }

                alarm.Message!.Value = new LocalizedText("en", message);

                ReportEvent();
            }
        }

        /// <summary>
        /// An event caused by a source change carries the time of that change, unless the condition
        /// reported another event (e.g. a method call) since: Time never goes back.
        /// </summary>
        private static DateTimeUtc GetEventTime(ConditionState alarm)
        {
            return !s_changeTime.IsNull && s_changeTime > alarm.Time!.Value ? s_changeTime : DateTimeUtc.Now;
        }

        public void ReportEvent(ConditionState? alarm = null)
        {
            alarm ??= GetAlarm();

            if (alarm.EnabledState!.Id!.Value)
            {
                alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
                alarm.Time!.Value = GetEventTime(alarm);
                alarm.ReceiveTime!.Value = DateTimeUtc.Now;

                Log(
                    "ReportEvent",
                    " Value " +
                    m_alarmController.GetValue().ToString(CultureInfo.InvariantCulture) +
                    " Message " +
                    alarm.Message!.Value.Text);

                alarm.ClearChangeMasks(SystemContext, true);

                var eventSnapshot = new InstanceStateSnapshot();
                eventSnapshot.Initialize(SystemContext, alarm);
                alarm.ReportEvent(SystemContext, eventSnapshot);
            }
        }

        protected virtual ushort GetSeverity()
        {
            ushort severity = AlarmDefines.INACTIVE_SEVERITY;

            int level = m_alarmController.GetValue();

            // Discrete alarms use the same bands as the limit alarms, so all conditions
            // report on the same ticks (see AlarmController.TypicalGetValue).
            if (level <= AlarmDefines.LOWLOW_ALARM)
            {
                severity = AlarmDefines.LOWLOW_SEVERITY;
            }
            // Level is Low
            else if (level <= AlarmDefines.LOW_ALARM)
            {
                severity = AlarmDefines.LOW_SEVERITY;
            }
            // Level is HighHigh
            else if (level >= AlarmDefines.HIGHHIGH_ALARM)
            {
                severity = AlarmDefines.HIGHHIGH_SEVERITY;
            }
            // Level is High
            else if (level >= AlarmDefines.HIGH_ALARM)
            {
                severity = AlarmDefines.HIGH_SEVERITY;
            }

            return severity;
        }

        protected bool IsActive()
        {
            bool isActive = false;
            if (GetSeverity() > AlarmDefines.INACTIVE_SEVERITY)
            {
                isActive = true;
            }
            return isActive;
        }

        protected bool WasActive()
        {
            bool wasActive = false;
            ConditionState alarm = GetAlarm();
            if (alarm.Severity!.Value > AlarmDefines.INACTIVE_SEVERITY)
            {
                wasActive = true;
            }
            return wasActive;
        }

        protected bool ShouldEvent()
        {
            bool shouldEvent = false;
            ConditionState alarm = GetAlarm();
            ushort newSeverity = GetSeverity();
            if (newSeverity != alarm.Severity!.Value)
            {
                shouldEvent = true;
            }

            return shouldEvent;
        }

        private ConditionState GetAlarm(BaseEventState? alarm = null)
        {
            alarm ??= m_alarm;
            return (ConditionState)alarm;
        }

        protected bool IsEvent(string caller, ByteString eventId)
        {
            bool isEvent = IsEvent(eventId);

            if (!isEvent)
            {
                LogError(caller, EventErrorMessage(eventId));
            }

            return isEvent;
        }

        protected string EventErrorMessage(ByteString eventId)
        {
            return " Requested Event " + eventId.ToHexString();
        }

        public ServiceResult OnEnableDisableAlarm(
            ISystemContext context,
            ConditionState condition,
            bool enabling)
        {
            StatusCode status = StatusCodes.Good;

            ConditionState alarm = GetAlarm();

            if (enabling != alarm.EnabledState!.Id!.Value)
            {
                alarm.Message!.Value = enabling ?
                    LocalizedText.From("Enabling") :
                    LocalizedText.From("Disabling alarm " + MapName);

                // This runs before ConditionState.OnEnableCalled/OnDisableCalled change the EnabledState.
                // A condition with AutoReportStateChanges reports that change itself; reporting here as well
                // sent two Event Notifications for one Enable (Part 9 5.5.2: a change of EnabledState causes
                // one ConditionType Event Notification).
                if (!alarm.AutoReportStateChanges)
                {
                    alarm.SetEnableState(SystemContext, enabling);

                    // if disabled, it will not fire
                    ReportEvent();
                }
            }
            else if (enabling)
            {
                status = StatusCodes.BadConditionAlreadyEnabled;
            }
            else
            {
                status = StatusCodes.BadConditionAlreadyDisabled;
            }

            return status;
        }

        private ServiceResult OnAddComment(
            ISystemContext context,
            ConditionState condition,
            ByteString eventId,
            LocalizedText comment)
        {
            ConditionState alarm = GetAlarm();

            ConditionState? alarmOrBranch = GetConditionOrBranch(eventId);
            if (alarmOrBranch == null)
            {
                string errorMessage = "Unknown event id " + eventId.ToHexString();
                alarm.Message!.Value = LocalizedText.From("OnAddComment " + errorMessage);
                LogError("OnAddComment", errorMessage);
                return StatusCodes.BadEventIdUnknown;
            }

            m_alarmController.OnAddComment();

            // Don't call ReportEvent,  Core will send the event.

            m_delayedMessages.Add("OnAddComment");

            return ServiceResult.Good;
        }

        protected bool CanSetComment(LocalizedText comment)
        {
            bool emptyComment = string.IsNullOrEmpty(comment.Text);
            bool emptyLocale = string.IsNullOrEmpty(comment.Locale);

            return !(emptyComment && emptyLocale);
        }

        protected static void EnsureTransitionTime(TwoStateVariableState state)
        {
            // No-op: TransitionTime is declared Optional on TwoStateVariableType.
            // Dynamic creation here would leave the property without a NodeId
            // because the parent state's NodeId is not yet assigned during
            // alarm initialization, which surfaces as BadNodeIdInvalid on
            // subsequent address-space reads. Tests that rely on
            // TransitionTime must gracefully handle its absence.
            _ = state;
        }

        protected virtual bool GetRetainState()
        {
            return true;
        }
    }

    internal static partial class ConditionTypeHolderLog
    {
        [LoggerMessage(
            EventId = QuickstartsServersEventIds.ConditionTypeHolder + 0, Level = LogLevel.Trace,
            Message = "Alarm ConditionName = {ConditionName}")]
        public static partial void AlarmConditionName(this ILogger logger, string conditionName);
    }

}
