// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Quickstarts.Servers;

namespace Alarms
{
    public abstract class AlarmHolder
    {
        protected AlarmHolder(
            ILogger logger,
            AlarmNodeManager alarmNodeManager,
            BaseInstanceState parent,
            SourceController trigger,
            Type controllerType,
            int interval)
        {
            m_alarmNodeManager = alarmNodeManager;
            m_logger = logger;
            m_parent = parent;
            m_trigger = trigger.Source;
            m_alarmController = trigger.Controller;
            m_alarmControllerType = trigger.Controller.GetType();
            m_interval = interval;
        }

        protected void Initialize(uint alarmTypeIdentifier, string name)
        {
            m_alarmTypeIdentifier = alarmTypeIdentifier;
            m_alarmTypeName = GetAlarmTypeName(m_alarmTypeIdentifier);

            string extraName = string.Empty;
            if (name.Length > 0)
            {
                extraName = "." + name;
            }

            m_alarmRootName = m_alarmTypeName + extraName;
            m_mapName = m_parent.NodeId.IdentifierAsString + "." + m_alarmRootName;

            InitializeInternal(m_alarm);
        }

        public bool HasBranches()
        {
            bool hasBranches = false;

            if (m_alarm is ConditionState alarm)
            {
                hasBranches = alarm.GetBranchCount() > 0;
            }

            return hasBranches;
        }

        public BaseEventState? GetBranch(ByteString eventId)
        {
            BaseEventState? state = null;

            if (m_alarm is ConditionState alarm)
            {
                state = alarm.GetBranch(eventId);
            }

            return state;
        }

        public virtual void ClearBranches()
        {
            if (m_alarm is ConditionState alarm)
            {
                alarm.ClearBranches();
                m_alarmController.SetBranchCount(0);
            }
        }

        /// <summary>
        /// Adds the current branches to the events of a refresh.
        /// </summary>
        [Obsolete("Use ConditionState.ConditionRefresh, which adds the retained branches of the condition.")]
        public void GetBranchesForConditionRefresh(List<IFilterTarget> events)
        {
            if (m_alarm is ConditionState alarm)
            {
                Dictionary<string, ConditionState> branches = alarm.GetBranches();
                events.AddRange(branches.Values);
            }
        }

        protected virtual void CreateBranch()
        {
        }

        private void InitializeInternal(BaseEventState alarm, NodeId branchId = default)
        {
            string alarmName = AlarmName;
            string alarmNodeId = m_parent.NodeId.IdentifierAsString + "." + AlarmName;

            alarm.SymbolicName = alarmName;
            var createQualifiedName = new QualifiedName(alarmName, NamespaceIndex);

            bool isBranch = IsBranch(branchId);
            var createNodeId = new NodeId(alarmNodeId, NamespaceIndex);
            var createLocalizedText = new LocalizedText(alarmName);
            alarm.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            alarm.Create(
                SystemContext,
                createNodeId,
                createQualifiedName,
                createLocalizedText,
                true);

            if (!isBranch)
            {
                m_trigger.AddReference(ReferenceTypeIds.HasCondition, false, m_alarm.NodeId);
                m_parent.AddChild(alarm);
            }
        }

        private static bool IsBranch(NodeId branchId)
        {
            bool isBranch = false;
            if (!branchId.IsNull)
            {
                isBranch = true;
            }
            return isBranch;
        }

        public NodeId GetNewBranchId()
        {
            return new NodeId(++m_branchCounter, NamespaceIndex);
        }

        public virtual void Update(bool updated)
        {
            DelayedEvents();
            if (updated)
            {
                // Before the new state is applied: the branch is a copy of the state that ends.
                CreateBranch();
                SetValue();
            }
        }

        /// <summary>
        /// Updates the alarm after the simulation changed its source.
        /// </summary>
        /// <param name="updated">Whether the source has a new value.</param>
        /// <param name="sourceTimestamp">
        /// The SourceTimestamp of the new value. An event caused by the value occurred at that
        /// time (Part 5, 6.4.2 Time), however long the simulation takes to reach this alarm.
        /// </param>
        public void Update(bool updated, DateTimeUtc sourceTimestamp)
        {
            s_changeTime = updated ? sourceTimestamp : default;
            try
            {
                Update(updated);
            }
            finally
            {
                s_changeTime = default;
            }
        }

        public virtual void DelayedEvents()
        {
            // Method calls are done by the core.
            // Delayed events are expected events to be logged to file.
            while (m_delayedMessages.Count > 0)
            {
                m_logger.DelayedEvent(m_delayedMessages[0], m_alarm.Time!.Value);
                m_delayedMessages.RemoveAt(0);
            }
        }

        protected void Log(string caller, string message, BaseEventState? alarm = null)
        {
            LogMessage(LogLevel.Information, caller, message);
        }

        protected void LogError(string caller, string message, BaseEventState? alarm = null)
        {
            LogMessage(LogLevel.Error, caller, message);
        }

        protected void LogMessage(LogLevel logLevel, string caller, string message)
        {
            if (m_logger.IsEnabled(logLevel))
            {
                m_logger.Log(
                    logLevel,
                    "{Caller}: {MapName} EventId {EventIdHex} {Message}",
                    caller,
                    m_mapName,
                    m_alarm.EventId!.Value.ToHexString(),
                    message);
            }
        }

        public virtual void SetValue(string message = "")
        {
            m_logger.SetValueShouldNotBeCalled();
        }

        public void Start(uint seconds)
        {
            ClearBranches();
            m_alarmController.Start(seconds);
        }

        public void Stop()
        {
            ClearBranches();
            m_alarmController.Stop();
        }

        protected virtual bool UpdateShelving()
        {
            m_logger.UpdateShelvingShouldNotBeCalled();
            return false;
        }

        protected virtual bool UpdateSuppression()
        {
            m_logger.UpdateSuppressionShouldNotBeCalled();
            return false;
        }

        protected virtual void SetActive(BaseEventState state, bool activeState)
        {
        }

        public ServiceResult OnWriteAlarmTrigger(
            ISystemContext context,
            NodeState node,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            ref Variant value,
            ref StatusCode statusCode,
            ref DateTime timestamp)
        {
            if (Trigger.Value != value)
            {
                Trigger.Value = value;
                SetValue("Manual Write to trigger " + value);
            }

            return StatusCodes.Good;
        }

        public ISystemContext SystemContext => GetNodeManager().SystemContext;

        public ushort NamespaceIndex => GetNodeManager().NamespaceIndex;

        public BaseEventState Alarm => m_alarm;

        public AlarmController Controller => m_alarmController;

        public BaseDataVariableState Trigger => m_trigger;

        public string MapName => m_mapName;

        public string TriggerName => m_alarmRootName + AlarmDefines.TRIGGER_EXTENSION;

        public string AlarmName => m_alarmRootName + AlarmDefines.ALARM_EXTENSION;

        public string AlarmNodeName => m_alarm.NodeId.ToString();

        public bool Optional => m_optional;

        public bool SupportsBranching => m_supportsBranching;

        /// <summary>
        /// Turns the branches of the alarm on or off, if the alarm supports it.
        /// </summary>
        [Obsolete("Alarms that support branches create them without this call.")]
        public virtual void SetBranching(bool value)
        {
        }

        public PropertyState<NodeId> GetEventType()
        {
            return m_alarm.EventType!;
        }

        protected AlarmNodeManager GetNodeManager()
        {
            return m_alarmNodeManager;
        }

        protected string GetAlarmTypeName(uint alarmTypeIdentifier)
        {
            switch (alarmTypeIdentifier)
            {
                case ObjectTypes.ConditionType:
                    return "ConditionType";
                case ObjectTypes.DialogConditionType:
                    return "DialogConditionType";
                case ObjectTypes.AcknowledgeableConditionType:
                    return "AcknowledgeableConditionType";
                case ObjectTypes.AlarmConditionType:
                    return "AlarmConditionType";
                case ObjectTypes.AlarmGroupType:
                    return "AlarmGroupType";
                case ObjectTypes.ShelvedStateMachineType:
                    return "ShelvedStateMachineType";
                case ObjectTypes.LimitAlarmType:
                    return "LimitAlarmType";
                case ObjectTypes.ExclusiveLimitStateMachineType:
                    return "ExclusiveLimitStateMachineType";
                case ObjectTypes.ExclusiveLimitAlarmType:
                    return "ExclusiveLimitAlarmType";
                case ObjectTypes.NonExclusiveLimitAlarmType:
                    return "NonExclusiveLimitAlarmType";
                case ObjectTypes.NonExclusiveLevelAlarmType:
                    return "NonExclusiveLevelAlarmType";
                case ObjectTypes.ExclusiveLevelAlarmType:
                    return "ExclusiveLevelAlarmType";
                case ObjectTypes.NonExclusiveDeviationAlarmType:
                    return "NonExclusiveDeviationAlarmType";
                case ObjectTypes.NonExclusiveRateOfChangeAlarmType:
                    return "NonExclusiveRateOfChangeAlarmType";
                case ObjectTypes.ExclusiveDeviationAlarmType:
                    return "ExclusiveDeviationAlarmType";
                case ObjectTypes.ExclusiveRateOfChangeAlarmType:
                    return "ExclusiveRateOfChangeAlarmType";
                case ObjectTypes.DiscreteAlarmType:
                    return "DiscreteAlarmType";
                case ObjectTypes.OffNormalAlarmType:
                    return "OffNormalAlarmType";
                case ObjectTypes.SystemOffNormalAlarmType:
                    return "SystemOffNormalAlarmType";
                case ObjectTypes.TripAlarmType:
                    return "TripAlarmType";
                case ObjectTypes.InstrumentDiagnosticAlarmType:
                    return "InstrumentDiagnosticAlarmType";
                case ObjectTypes.SystemDiagnosticAlarmType:
                    return "SystemDiagnosticAlarmType";
                case ObjectTypes.CertificateExpirationAlarmType:
                    return "CertificateExpirationAlarmType";
                case ObjectTypes.DiscrepancyAlarmType:
                    return "DiscrepancyAlarmType";
                default:
                    return string.Empty;
            }
        }

        /// <summary>
        /// Function is to modify the namespace if this is a derived type.
        /// If no derived types, it's 0
        /// </summary>
        /// <returns>ushort namespaceindex</returns>
        protected ushort GetNameSpaceIndex(uint alarmTypeIdentifier)
        {
            return 0;
        }

        protected ILogger m_logger;
        protected AlarmNodeManager m_alarmNodeManager;
        protected BaseEventState m_alarm = null!;
        protected Type m_alarmControllerType;
        protected AlarmController m_alarmController;
        protected BaseDataVariableState m_trigger;
        protected string m_alarmRootName = string.Empty;
        protected string m_mapName = string.Empty;
        protected bool m_optional;
        protected int m_interval;
        protected uint m_branchCounter;
        protected bool m_supportsBranching;
        protected BaseInstanceState m_parent;
        protected uint m_alarmTypeIdentifier;
        protected string m_alarmTypeName = string.Empty;
        protected SupportedAlarmConditionType m_alarmConditionType = null!;
        protected List<string> m_delayedMessages = [];

        /// <summary>
        /// The time of the source change the simulation processes on this thread; IsNull when an alarm
        /// changes for another reason. Per thread, because a timed unshelve reports from a timer
        /// thread while the simulation runs; the simulation reports synchronously.
        /// </summary>
        [ThreadStatic]
        protected static DateTimeUtc s_changeTime;
    }

    internal static partial class AlarmHolderLog
    {
        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmHolder + 0, Level = LogLevel.Warning,
            Message = "Delayed:{Message} Event Time: {EventTime}")]
        public static partial void DelayedEvent(this ILogger logger, string message, DateTimeUtc eventTime);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmHolder + 1, Level = LogLevel.Error,
            Message = "AlarmHolder.SetValue() - Should not be called")]
        public static partial void SetValueShouldNotBeCalled(this ILogger logger);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmHolder + 2, Level = LogLevel.Error,
            Message = "AlarmHolder.UpdateShelving() - Should not be called")]
        public static partial void UpdateShelvingShouldNotBeCalled(this ILogger logger);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmHolder + 3, Level = LogLevel.Error,
            Message = "AlarmHolder.UpdateSuppression() - Should not be called")]
        public static partial void UpdateSuppressionShouldNotBeCalled(this ILogger logger);
    }

}
