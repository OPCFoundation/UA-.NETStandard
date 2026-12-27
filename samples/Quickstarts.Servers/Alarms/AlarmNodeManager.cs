// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Server;
using Opc.Ua.Server.Alarms;
using Opc.Ua.Server.Fluent;
using Quickstarts.Servers;

namespace Alarms
{
    /// <summary>
    /// The factory for the Alarm Node Manager.
    /// </summary>
    public class AlarmNodeManagerFactory : IAsyncNodeManagerFactory
    {
        /// <inheritdoc/>
        public ValueTask<IAsyncNodeManager> CreateAsync(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            // CA2000: ownership of the returned IAsyncNodeManager
            // transfers to the MasterNodeManager which disposes it.
#pragma warning disable CA2000
            return new ValueTask<IAsyncNodeManager>(
                new AlarmNodeManager(server, configuration, NamespacesUris.ToArray()!, SimulationInterval));
#pragma warning restore CA2000
        }

        /// <summary>
        /// The period in milliseconds at which the simulated alarm sources change their value.
        /// A full alarm cycle through all limits takes 40 periods.
        /// </summary>
        public int SimulationInterval { get; set; } = AlarmNodeManager.DefaultSimulationInterval;

        /// <inheritdoc/>
        public ArrayOf<string> NamespacesUris
        {
            get
            {
                const string uri = Namespaces.Alarms;
                const string instanceUri = uri + "Instance";
                return [uri, instanceUri];
            }
        }
    }

    /// <summary>
    /// A node manager for a server that exposes several variables.
    /// </summary>
    public class AlarmNodeManager : FluentNodeManagerBase
    {
        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        public AlarmNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            string[] namespaceUris)
            : this(server, configuration, namespaceUris, DefaultSimulationInterval)
        {
        }

        /// <summary>
        /// Initializes the node manager with the period of the alarm simulation in milliseconds.
        /// </summary>
        internal AlarmNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            string[] namespaceUris,
            int simulationInterval)
            : base(
                  server,
                  configuration,
                  server.Telemetry.CreateLogger<AlarmNodeManager>(),
                  namespaceUris)
        {
            if (simulationInterval <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(simulationInterval));
            }
            m_simulationInterval = simulationInterval;
            m_logger.CreatedAlarmNodeManager();
        }

        /// <summary>
        /// The default period in milliseconds at which the simulated alarm sources change their value.
        /// </summary>
        public const int DefaultSimulationInterval = 1000;

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // The simulation lease owns the timer and releases it from
                // DeleteAddressSpaceAsync, which MasterNodeManager.ShutdownAsync
                // calls before disposing its managers. This stays as the backstop
                // for the direct-construction path, where nothing deletes the
                // address space first. DisposeTimer nulls the field, so running
                // on both paths is harmless.
                DisposeTimer();
                m_suppressionEngine?.Dispose();
                m_suppressionEngine = null;

                m_logger.DisposedAlarmNodeManager();
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// Does any initialization required before the address space can be used.
        /// </summary>
        /// <remarks>
        /// The alarms folder carries an inverse Organizes reference to the Objects
        /// folder; the activation publishes the forward reference on its owner.
        /// </remarks>
        /// <exception cref="InvalidOperationException">The Alarms.AlarmController type could not be found.</exception>
        protected override async ValueTask ConfigureAsync(
            INodeManagerBuilder builder,
            CancellationToken cancellationToken)
        {
            FolderState? alarmsFolder = null;
            MethodState? startMethod = null;
            MethodState? startBranchMethod = null;
            MethodState? endMethod = null;
            try
            {
                const string alarmsName = "Alarms";
                const string alarmsNodeName = alarmsName;

                Type alarmControllerType = Type.GetType("Alarms.AlarmController") ??
                    throw new InvalidOperationException(
                        "Alarms.AlarmController type not found.");
                int interval = m_simulationInterval;
                string intervalString = interval.ToString(CultureInfo.InvariantCulture);

                int conditionTypeIndex = 0;

                alarmsFolder = CreateFolder(null, alarmsNodeName, alarmsName);
                alarmsFolder.AddReference(
                    ReferenceTypeIds.Organizes,
                    true,
                    ObjectIds.ObjectsFolder);
                alarmsFolder.EventNotifier = EventNotifiers.SubscribeToEvents;
                await AddRootNotifierAsync(alarmsFolder, cancellationToken).ConfigureAwait(false);

                const string startMethodName = "Start";
                const string startMethodNodeName = alarmsNodeName + "." + startMethodName;
                startMethod = AlarmHelpers.CreateMethod(
                    alarmsFolder,
                    NamespaceIndex,
                    startMethodNodeName,
                    startMethodName);
                AlarmHelpers.AddStartInputParameters(startMethod, NamespaceIndex);
                startMethod.OnCall = MethodCall.FromSync(OnStart);

                const string startBranchMethodName = "StartBranch";
                const string startBranchMethodNodeName = alarmsNodeName +
                    "." +
                    startBranchMethodName;
                startBranchMethod = AlarmHelpers.CreateMethod(
                    alarmsFolder,
                    NamespaceIndex,
                    startBranchMethodNodeName,
                    startBranchMethodName);
                AlarmHelpers.AddStartInputParameters(startBranchMethod, NamespaceIndex);
                startBranchMethod.OnCall
                    = MethodCall.FromSync(OnStartBranch);

                const string endMethodName = "End";
                const string endMethodNodeName = alarmsNodeName + "." + endMethodName;
                endMethod = AlarmHelpers.CreateMethod(
                    alarmsFolder,
                    NamespaceIndex,
                    endMethodNodeName,
                    endMethodName);
                endMethod.OnCall = MethodCall.FromSync(OnEnd);

                const string analogTriggerName = "AnalogSource";
                const string analogTriggerNodeName = alarmsNodeName + "." + analogTriggerName;
                BaseDataVariableState analogTrigger = AlarmHelpers.CreateVariable(
                    alarmsFolder,
                    NamespaceIndex,
                    analogTriggerNodeName,
                    analogTriggerName);
                analogTrigger.OnWrite(OnWriteAlarmTrigger);
                var analogAlarmController = (AlarmController)
                    Activator.CreateInstance(
                        alarmControllerType,
                        analogTrigger,
                        interval,
                        false,
                        Context.Telemetry)!;
                var analogSourceController = new SourceController(
                    analogTrigger,
                    analogAlarmController);
                m_triggerMap.Add("Analog", analogSourceController);

                const string booleanTriggerName = "BooleanSource";
                const string booleanTriggerNodeName = alarmsNodeName + "." + booleanTriggerName;
                BaseDataVariableState booleanTrigger = AlarmHelpers.CreateVariable(
                    alarmsFolder,
                    NamespaceIndex,
                    booleanTriggerNodeName,
                    booleanTriggerName,
                    boolValue: true);
                booleanTrigger.OnWrite(OnWriteAlarmTrigger);
                var booleanAlarmController = (AlarmController)
                    Activator.CreateInstance(
                        alarmControllerType,
                        booleanTrigger,
                        interval,
                        true,
                        Context.Telemetry)!;
                var booleanSourceController = new SourceController(
                    booleanTrigger,
                    booleanAlarmController);
                m_triggerMap.Add("Boolean", booleanSourceController);

                // The value of the analog source changes at a constant rate, so the
                // RateOfChange alarms have a source of their own.
                const string rateTriggerName = "RateSource";
                const string rateTriggerNodeName = alarmsNodeName + "." + rateTriggerName;
                BaseDataVariableState rateTrigger = AlarmHelpers.CreateVariable(
                    alarmsFolder,
                    NamespaceIndex,
                    rateTriggerNodeName,
                    rateTriggerName,
                    DataTypes.Double);
                rateTrigger.Value = 0.0;
                rateTrigger.OnWrite(OnWriteRateSourceAsync);
                var rateSourceController = new SourceController(
                    rateTrigger,
                    new RateOfChangeAlarmController(rateTrigger, interval, false, Context.Telemetry));
                m_triggerMap.Add("Rate", rateSourceController);

                const string setpointSourceName = "SetpointSource";
                const string setpointSourceNodeName =
                    alarmsNodeName +
                    "." +
                    setpointSourceName;
                BaseDataVariableState setpointSource = AlarmHelpers.CreateVariable(
                    alarmsFolder,
                    NamespaceIndex,
                    setpointSourceNodeName,
                    setpointSourceName);
                setpointSource.OnWrite(OnWriteSetpoint);

                const string discrepancyTargetSourceName = AlarmDefines.DISCREPANCY_TARGET_NAME;
                const string discrepancyTargetSourceNodeName =
                    alarmsNodeName +
                    "." +
                    discrepancyTargetSourceName;
                BaseDataVariableState discrepancyTargetSource = AlarmHelpers.CreateVariable(
                    alarmsFolder,
                    NamespaceIndex,
                    discrepancyTargetSourceNodeName,
                    discrepancyTargetSourceName);

                AlarmHolder mandatoryExclusiveLevel = new ExclusiveLevelHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);

                m_alarms.Add(mandatoryExclusiveLevel.AlarmNodeName, mandatoryExclusiveLevel);

                AlarmHolder acknowledgeableCondition = new AcknowledgeableConditionHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval);
                m_alarms.Add(
                    acknowledgeableCondition.AlarmNodeName,
                    acknowledgeableCondition);

                AlarmHolder mandatoryNonExclusiveLevel = new NonExclusiveLevelHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(
                    mandatoryNonExclusiveLevel.AlarmNodeName,
                    mandatoryNonExclusiveLevel);

                AlarmHolder offNormal = new OffNormalAlarmTypeHolder(
                    this,
                    booleanTrigger,
                    booleanSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(offNormal.AlarmNodeName, offNormal);

                AlarmHolder alarmCondition = new AlarmConditionHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(alarmCondition.AlarmNodeName, alarmCondition);

                AlarmHolder discrepancyAlarm = new DiscrepancyAlarmTypeHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    discrepancyTargetSource.NodeId,
                    optional: true);
                m_alarms.Add(discrepancyAlarm.AlarmNodeName, discrepancyAlarm);

                AlarmHolder limitAlarm = new LimitAlarmHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(limitAlarm.AlarmNodeName, limitAlarm);

                AlarmHolder exclusiveLimitAlarm = new ExclusiveLimitAlarmHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(exclusiveLimitAlarm.AlarmNodeName, exclusiveLimitAlarm);

                AlarmHolder exclusiveDeviationAlarm = new ExclusiveDeviationAlarmTypeHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    setpointSource,
                    optional: true);
                m_alarms.Add(exclusiveDeviationAlarm.AlarmNodeName, exclusiveDeviationAlarm);

                AlarmHolder exclusiveRateOfChangeAlarm = new ExclusiveRateOfChangeAlarmTypeHolder(
                    this,
                    rateTrigger,
                    rateSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(exclusiveRateOfChangeAlarm.AlarmNodeName, exclusiveRateOfChangeAlarm);

                AlarmHolder nonExclusiveLimitAlarm = new NonExclusiveLimitAlarmHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(nonExclusiveLimitAlarm.AlarmNodeName, nonExclusiveLimitAlarm);

                AlarmHolder nonExclusiveDeviationAlarm = new NonExclusiveDeviationAlarmTypeHolder(
                    this,
                    analogTrigger,
                    analogSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    setpointSource,
                    optional: true);
                m_alarms.Add(nonExclusiveDeviationAlarm.AlarmNodeName, nonExclusiveDeviationAlarm);

                AlarmHolder nonExclusiveRateOfChangeAlarm = new NonExclusiveRateOfChangeAlarmTypeHolder(
                    this,
                    rateTrigger,
                    rateSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(
                    nonExclusiveRateOfChangeAlarm.AlarmNodeName,
                    nonExclusiveRateOfChangeAlarm);

                AlarmHolder discreteAlarm = new DiscreteAlarmHolder(
                    this,
                    booleanTrigger,
                    booleanSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(discreteAlarm.AlarmNodeName, discreteAlarm);

                AlarmHolder systemOffNormalAlarm = new SystemOffNormalAlarmTypeHolder(
                    this,
                    booleanTrigger,
                    booleanSourceController,
                    intervalString,
                    GetSupportedAlarmConditionType(ref conditionTypeIndex),
                    alarmControllerType,
                    interval,
                    optional: true);
                m_alarms.Add(systemOffNormalAlarm.AlarmNodeName, systemOffNormalAlarm);

                // Set up the alarm group + suppression engine demo. The
                // analog alarms are added to an AlarmGroupState and a
                // MaintenanceMode boolean is registered as the
                // suppression source. When the source flips true, the
                // engine suppresses every alarm member; when it flips
                // back to false the suppression clears automatically.
                m_analogGroup = CreateAlarmGroup(alarmsFolder, "AnalogGroup");
                foreach (AlarmHolder holder in m_alarms.Values)
                {
                    if (holder.Alarm is AlarmConditionState alarmState)
                    {
                        m_analogGroup.AddMember(alarmState);
                    }
                }

                m_maintenanceMode = AlarmHelpers.CreateVariable(
                    alarmsFolder,
                    NamespaceIndex,
                    alarmsNodeName + ".MaintenanceMode",
                    "MaintenanceMode",
                    boolValue: true);
                m_maintenanceMode.OnWrite(OnMaintenanceModeWritten);

                m_suppressionEngine = new AlarmSuppressionEngine();
                m_suppressionEngine.RegisterSuppressionGroup(
                    m_analogGroup.State,
                    () => m_maintenanceMode != null &&
                        m_maintenanceMode.Value.TryGetValue(out bool b) &&
                        b,
                    [.. GetAlarmStates()]);

                await AddressSpace.AddNodeAsync(alarmsFolder, cancellationToken).ConfigureAwait(false);

                // ownership transferred to predefined nodes
                alarmsFolder = null;
                startMethod = null;
                startBranchMethod = null;
                endMethod = null;

            }
            catch (Exception e)
            {
                m_logger.ErrorCreatingAddressSpace(e);
            }

            // Deliberately outside the catch above. That catch swallows everything so a
            // sample server still comes up with a partial address space, which is a
            // reasonable trade for node construction and the wrong one for sealing: a
            // swallowed seal failure would leave a manager that looks built but has
            // activated none of its behaviors.
            //
            // The simulation timer is a resource with a lifetime, so it is attached as a
            // manager-scoped behavior instead of being started by hand. The activation's seal activates
            // it, and the lease returned here is what stops it again — released in
            // reverse order with every other behavior when the address space is deleted,
            // rather than depending on Dispose remembering to.
            builder.Attach((_, _) =>
            {
                StartTimer();
                m_allowEntry = true;
                return new ValueTask<IAsyncDisposable?>(new SimulationLease(this));
            });
        }

        /// <summary>
        /// Owns the alarm simulation timer for as long as the address space lives.
        /// </summary>
        private sealed class SimulationLease : IAsyncDisposable
        {
            public SimulationLease(AlarmNodeManager owner)
            {
                m_owner = owner;
            }

            public ValueTask DisposeAsync()
            {
                // Disposing the timer is the stop: no further callback is scheduled.
                // m_allowEntry is not touched here — it is a reentrancy guard that every
                // pass re-arms on its way out, so clearing it would neither stop a pass
                // already running nor stay cleared.
                m_owner.DisposeTimer();
                return default;
            }

            private readonly AlarmNodeManager m_owner;
        }

        /// <summary>
        /// Creates an <see cref="AlarmGroupState"/> inside the given
        /// folder and wraps it in an <see cref="AlarmGroup"/> helper.
        /// </summary>
        private AlarmGroup CreateAlarmGroup(FolderState parent, string name)
        {
            var state = new AlarmGroupState(parent)
            {
                SymbolicName = name,
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = ObjectTypeIds.AlarmGroupType,
                NodeId = new NodeId(parent.NodeId.IdentifierAsString + "." + name, NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText("en", name)
            };
            parent.AddChild(state);

            // Opt the group + its parent into NodeVersion-based model
            // change tracking so any future Create/DeleteNodeAsync on
            // members of the group emits a GeneralModelChangeEvent.
            EnableModelChangeTrackingFor(state);
            EnableModelChangeTrackingFor(parent);

            return new AlarmGroup(state);
        }

        /// <summary>
        /// Returns every <see cref="AlarmConditionState"/> instance the
        /// node manager currently owns; used to register the suppression
        /// engine members.
        /// </summary>
        private IEnumerable<AlarmConditionState> GetAlarmStates()
        {
            foreach (AlarmHolder holder in m_alarms.Values)
            {
                if (holder.Alarm is AlarmConditionState alarm)
                {
                    yield return alarm;
                }
            }
        }

        /// <summary>
        /// Re-evaluates the suppression engine whenever the
        /// <c>MaintenanceMode</c> variable is written. Suppresses every
        /// alarm in the analog group when MaintenanceMode is true and
        /// reports the change of every active alarm (Part 9 Table B.3).
        /// </summary>
        private ServiceResult OnMaintenanceModeWritten(
            NodeCallbackContext callContext,
            BaseVariableState node,
            ref Variant value)
        {
            if (node is BaseDataVariableState variable)
            {
                variable.Value = value;
            }

            lock (m_alarmsLock)
            {
                var active = new List<(ConditionTypeHolder Holder, AlarmConditionState Alarm, bool Suppressed)>();
                foreach (AlarmHolder holder in m_alarms.Values)
                {
                    if (holder is ConditionTypeHolder conditionHolder &&
                        holder.Alarm is AlarmConditionState { ActiveState.Id.Value: true } alarm)
                    {
                        active.Add((conditionHolder, alarm, IsSuppressed(alarm)));
                    }
                }

                m_suppressionEngine?.Evaluate(SystemContext);

                foreach ((ConditionTypeHolder holder, AlarmConditionState alarm, bool suppressed) in active)
                {
                    if (IsSuppressed(alarm) != suppressed)
                    {
                        alarm.Message!.Value = LocalizedText.From(
                            suppressed ? "The alarm is no longer suppressed" : "The alarm is suppressed");
                        holder.ReportEvent();
                    }
                }
            }
            return ServiceResult.Good;

            static bool IsSuppressed(AlarmConditionState alarm)
            {
                return alarm.SuppressedState?.Id?.Value == true;
            }
        }

        /// <summary>
        /// Creates a new folder.
        /// </summary>
        private FolderState CreateFolder(NodeState? parent, string path, string name)
        {
            var folder = new FolderState(parent)
            {
                SymbolicName = name,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = ObjectTypeIds.FolderType,
                NodeId = new NodeId(path, NamespaceIndex),
                BrowseName = new QualifiedName(path, NamespaceIndex),
                DisplayName = new LocalizedText("en", name),
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None,
                EventNotifier = EventNotifiers.None
            };

            parent?.AddChild(folder);

            return folder;
        }

        /// <summary>
        /// Moves the setpoint of the Deviation alarms and evaluates them again.
        /// </summary>
        private ServiceResult OnWriteSetpoint(
            NodeCallbackContext callContext,
            BaseVariableState node,
            ref Variant value)
        {
            if (!value.TryGetValue(out int setpoint))
            {
                return StatusCodes.BadTypeMismatch;
            }

            lock (m_alarmsLock)
            {
                node.Value = setpoint;
                foreach (AlarmHolder holder in m_alarms.Values)
                {
                    if (holder is ExclusiveDeviationAlarmTypeHolder or NonExclusiveDeviationAlarmTypeHolder)
                    {
                        holder.Update(true);
                    }
                }
            }

            return ServiceResult.Good;
        }

        private void DoSimulation(object? state)
        {
            if (m_allowEntry)
            {
                m_allowEntry = false;

                lock (m_alarmsLock)
                {
                    m_success++;
                    try
                    {
                        foreach (SourceController controller in m_triggerMap.Values)
                        {
                            bool updated = controller.Controller.Update(SystemContext);

                            IList<IReference> references = [];
                            controller.Source.GetReferences(
                                SystemContext,
                                references,
                                ReferenceTypeIds.HasCondition,
                                false);
                            foreach (IReference reference in references)
                            {
                                string identifier = reference.TargetId.ToString();
                                if (m_alarms.TryGetValue(identifier, out AlarmHolder? holder))
                                {
                                    holder.Update(updated, controller.Source.Timestamp);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        m_logger.AlarmLoopException(ex);
                    }
                }
                m_allowEntry = true;
            }
            else if (m_success > 0)
            {
                m_missed++;
                m_logger.MissedLoop(m_missed, m_success);
            }
        }

        public ServiceResult OnStart(NodeCallbackContext callContext, MethodCall call)
        {
            NodeState node = call.Method;
            ArrayOf<Variant> inputArguments = call.InputArguments;

            // all arguments must be provided.
            uint seconds;
            if (inputArguments.Count < 1)
            {
                return StatusCodes.BadArgumentsMissing;
            }

            try
            {
                seconds = (uint)inputArguments[0];
            }
            catch
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument);
            }

            Dictionary<string, SourceController> sourceControllers = GetUnitAlarms(node);
            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.StartingAlarmGroup(GetUnitFromNodeId(node.NodeId));
            }

            lock (m_alarmsLock)
            {
                foreach (SourceController sourceController in sourceControllers.Values)
                {
                    IList<IReference> references = [];
                    sourceController.Source.GetReferences(
                        SystemContext,
                        references,
                        ReferenceTypeIds.HasCondition,
                        false);
                    foreach (IReference reference in references)
                    {
                        string identifier = reference.TargetId.ToString();
                        if (m_alarms.TryGetValue(identifier, out AlarmHolder? holder))
                        {
                            holder.SetBranching(false);
                            holder.Start(seconds);
                            bool updated = holder.Controller.Update(SystemContext);
                            holder.Update(updated, sourceController.Source.Timestamp);
                        }
                    }
                }
            }

            return ServiceResult.Good;
        }

        public ServiceResult OnStartBranch(NodeCallbackContext callContext, MethodCall call)
        {
            NodeState node = call.Method;
            ArrayOf<Variant> inputArguments = call.InputArguments;

            // all arguments must be provided.
            uint seconds;
            if (inputArguments.Count < 1)
            {
                return StatusCodes.BadArgumentsMissing;
            }

            try
            {
                seconds = (uint)inputArguments[0];
            }
            catch
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument);
            }

            Dictionary<string, SourceController> sourceControllers = GetUnitAlarms(node);
            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.StartingBranchForAlarmGroup(GetUnitFromNodeId(node.NodeId));
            }

            lock (m_alarmsLock)
            {
                foreach (SourceController sourceController in sourceControllers.Values)
                {
                    IList<IReference> references = [];
                    sourceController.Source.GetReferences(
                        SystemContext,
                        references,
                        ReferenceTypeIds.HasCondition,
                        false);
                    foreach (IReference reference in references)
                    {
                        string identifier = reference.TargetId.ToString();
                        if (m_alarms.TryGetValue(identifier, out AlarmHolder? holder))
                        {
                            holder.SetBranching(true);
                            holder.Start(seconds);
                            bool updated = holder.Controller.Update(SystemContext);
                            holder.Update(updated, sourceController.Source.Timestamp);
                        }
                    }
                }
            }

            return ServiceResult.Good;
        }

        public ServiceResult OnEnd(NodeCallbackContext callContext, MethodCall call)
        {
            NodeState node = call.Method;

            Dictionary<string, SourceController> sourceControllers = GetUnitAlarms(node);
            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.StoppingAlarmGroup(GetUnitFromNodeId(node.NodeId));
            }

            lock (m_alarmsLock)
            {
                foreach (SourceController sourceController in sourceControllers.Values)
                {
                    IList<IReference> references = [];
                    sourceController.Source.GetReferences(
                        SystemContext,
                        references,
                        ReferenceTypeIds.HasCondition,
                        false);
                    foreach (IReference reference in references)
                    {
                        string identifier = reference.TargetId.ToString();
                        if (m_alarms.TryGetValue(identifier, out AlarmHolder? holder))
                        {
                            holder.ClearBranches();
                        }
                    }

                    sourceController.Controller.Stop();
                }
            }

            return ServiceResult.Good;
        }

        public ServiceResult OnWriteAlarmTrigger(
            NodeCallbackContext callContext,
            BaseVariableState node,
            ref Variant value)
        {
            Dictionary<string, SourceController> sourceControllers = GetUnitAlarms(node);
            SourceController? sourceController = GetSourceControllerFromNodeState(
                node,
                sourceControllers);

            if (sourceController == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            m_logger.ManualWrite(value, node.NodeId);

            lock (m_alarmsLock)
            {
                if (value.TryGetValue(out int intValue))
                {
                    sourceController.Source.Value = intValue;
                    sourceController.Controller.ManualWrite(intValue);
                }
                else if (value.TryGetValue(out bool boolValue))
                {
                    sourceController.Source.Value = boolValue;
                    sourceController.Controller.ManualWrite(boolValue);
                }
                else
                {
                    return StatusCodes.BadTypeMismatch;
                }
                UpdateAlarms(sourceController);
            }

            return StatusCodes.Good;
        }

        /// <summary>
        /// Passes a written value to the controller of the RateOfChange alarms. The controller publishes
        /// it, so that the source timestamp is the time the rate is calculated with.
        /// </summary>
        private ValueTask<AttributeWriteResult> OnWriteRateSourceAsync(
            NodeCallbackContext callContext,
            BaseVariableState node,
            ValueWriteRequest request)
        {
            SourceController? sourceController = GetSourceControllerFromNodeState(node, GetUnitAlarms(node));
            if (sourceController?.Controller is not RateOfChangeAlarmController controller)
            {
                return new ValueTask<AttributeWriteResult>(StatusCodes.BadNodeIdUnknown);
            }
            if (!request.Value.TryGetValue(out double value))
            {
                return new ValueTask<AttributeWriteResult>(StatusCodes.BadTypeMismatch);
            }
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                // The rate of this and of all following samples would be undefined.
                return new ValueTask<AttributeWriteResult>(StatusCodes.BadOutOfRange);
            }

            m_logger.ManualWrite(request.Value, node.NodeId);

            lock (m_alarmsLock)
            {
                controller.AddManualSample(SystemContext, value, request.StatusCode);
                UpdateAlarms(sourceController);
            }

            return new ValueTask<AttributeWriteResult>(
                new AttributeWriteResult(ServiceResult.Good) { SuppressCacheUpdate = true });
        }

        /// <summary>
        /// Evaluates the alarms of a source after a client wrote its value.
        /// </summary>
        private void UpdateAlarms(SourceController sourceController)
        {
            IList<IReference> references = [];
            sourceController.Source.GetReferences(
                SystemContext,
                references,
                ReferenceTypeIds.HasCondition,
                false);
            foreach (IReference reference in references)
            {
                string identifier = reference.TargetId.ToString();
                if (m_alarms.TryGetValue(identifier, out AlarmHolder? holder))
                {
                    holder.Update(true);
                }
            }
        }

        private AlarmHolder? GetAlarmHolder(NodeId node)
        {
            AlarmHolder? alarmHolder = null;

            if (node.TryGetValue(out string unmodifiedName))
            {
                // This is bad, but I'm not sure why the NodeName is being attached with an underscore.
                // It messes with this lookup.
#if NET5_0_OR_GREATER
                string name = unmodifiedName.Replace(
                    "Alarms_",
                    "Alarms.",
                    StringComparison.Ordinal);
#else
                string name = unmodifiedName.Replace("Alarms_", "Alarms.");
#endif

                string mapName = name;
                if (name.EndsWith(AlarmDefines.TRIGGER_EXTENSION, StringComparison.Ordinal) ||
                    name.EndsWith(AlarmDefines.ALARM_EXTENSION, StringComparison.Ordinal))
                {
                    int lastDot = name.LastIndexOf('.', StringComparison.Ordinal);
                    mapName = name[..lastDot];
                }

                if (m_alarms.TryGetValue(mapName, out AlarmHolder? value))
                {
                    alarmHolder = value;
                }
            }

            return alarmHolder;
        }

        public ServiceResult OnEnableDisableAlarm(
            ISystemContext context,
            ConditionState condition,
            bool enabling)
        {
            return ServiceResult.Good;
        }

        public Dictionary<string, SourceController> GetUnitAlarms(NodeState nodeState)
        {
            return m_triggerMap;
        }

        public string GetUnitFromNodeState(NodeState nodeState)
        {
            return GetUnitFromNodeId(nodeState.NodeId);
        }

        public string GetUnitFromNodeId(NodeId nodeId)
        {
            string unit = string.Empty;

            if (nodeId.TryGetValue(out string nodeIdString))
            {
                string[] splitString = nodeIdString.Split('.');
                // Alarms.UnitName.MethodName
                if (splitString.Length >= 1)
                {
                    unit = splitString[1];
                }
            }

            return unit;
        }

        public SourceController? GetSourceControllerFromNodeState(
            NodeState nodeState,
            Dictionary<string, SourceController> map)
        {
            SourceController? sourceController = null;

            string name = GetSourceNameFromNodeState(nodeState);
            if (map.TryGetValue(name, out SourceController? value))
            {
                sourceController = value;
            }

            return sourceController;
        }

        public string GetSourceNameFromNodeState(NodeState nodeState)
        {
            return GetSourceNameFromNodeId(nodeState.NodeId);
        }

        public string GetSourceNameFromNodeId(NodeId nodeId)
        {
            string sourceName = string.Empty;

            if (nodeId.TryGetValue(out string nodeIdString))
            {
                string[] splitString = nodeIdString.Split('.');
                // Alarms.UnitName.AnalogSource
                if (splitString.Length >= 2)
                {
#if NET5_0_OR_GREATER
                    sourceName = splitString[^1].Replace(
                        "Source",
                        string.Empty,
                        StringComparison.Ordinal);
#else
                    sourceName = splitString[^1].Replace("Source", string.Empty);
#endif
                }
            }

            return sourceName;
        }

        public SupportedAlarmConditionType GetSupportedAlarmConditionType(ref int index)
        {
            SupportedAlarmConditionType conditionType = m_conditionTypes[index];
            index++;
            if (index >= m_conditionTypes.Length)
            {
                index = 0;
            }
            return conditionType;
        }

        /// <summary>
        /// Frees any resources allocated for the address space.
        /// </summary>
        public override ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            // TBD
            return base.DeleteAddressSpaceAsync(cancellationToken);
        }

        /// <summary>
        /// Calls the methods routed to this node manager, operating on the alarm branch an
        /// Acknowledge or Confirm call names.
        /// </summary>
        /// <remarks>
        /// The dispatcher routes a call by its ObjectId, so this node manager only receives
        /// calls on its own conditions. Calls on the ConditionType or the Server object
        /// (ConditionRefresh) are handled by the server.
        /// </remarks>
        public override async ValueTask CallAsync(
            OperationContext context,
            ReadOnlyMemory<CallOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = SystemContext.Copy(context);
            IDictionary<NodeId, NodeState> operationCache = new NodeIdDictionary<NodeState>();

            for (int ii = 0; ii < operations.Length; ii++)
            {
                CallOperation operation = operations.Span[ii];
                CallMethodRequest methodToCall = operation.Request;

                // the handle the dispatcher routed the call by.
                NodeHandle? initialHandle = operation.Handle
                    ?? (operation.Node is { } node ? new NodeHandle(node.NodeId, node) : null);

                if (initialHandle == null)
                {
                    operation.SetError(StatusCodes.BadNodeIdUnknown);
                    continue;
                }

                // Look for an alarm branchId to operate on.
                NodeHandle handle = FindBranchNodeHandle(
                    systemContext,
                    initialHandle,
                    methodToCall);

                // validate the source node.
                NodeState? source = await ValidateNodeAsync(
                    systemContext,
                    handle,
                    operationCache,
                    cancellationToken).ConfigureAwait(false);

                if (source == null)
                {
                    operation.SetError(StatusCodes.BadNodeIdUnknown);
                    continue;
                }

                // the method the dispatcher resolved on the object of the call.
                MethodState? method = operation.Method;

                if (method == null)
                {
                    operation.SetError(StatusCodes.BadMethodInvalid);
                    continue;
                }

                // call the method. The methods of the conditions complete synchronously, so the lock
                // keeps their changes apart from those of the simulation and of writes to the sources.
                var result = new CallMethodResult();
                ValueTask<ServiceResult> call;
                lock (m_alarmsLock)
                {
                    call = CallAsync(systemContext, methodToCall, method, result, cancellationToken);
                }

                operation.SetResult(result, await call.ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Override ConditionRefresh.
        /// </summary>
        public override ValueTask<ServiceResult> ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = SystemContext.Copy(context);

            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                IEventMonitoredItem monitoredItem = monitoredItems[ii];

                if (monitoredItem == null)
                {
                    continue;
                }

                var events = new List<IFilterTarget>();
                var nodesToRefresh = new List<NodeState>();

                // check for server subscription.
                if (monitoredItem.NodeId == ObjectIds.Server)
                {
                    if (RootNotifiers != null)
                    {
                        nodesToRefresh.AddRange(RootNotifiers.Values);
                    }
                }
                else
                {
                    // check if monitored Item is managed by this node manager
                    if (!MonitoredItems.ContainsKey(monitoredItem.Id) ||
                        monitoredItem.ManagerHandle is not NodeHandle handle)
                    {
                        continue;
                    }

                    // get the refresh events.
                    nodesToRefresh.Add(handle.Node);
                }

                // block and wait for the refresh.
                for (int jj = 0; jj < nodesToRefresh.Count; jj++)
                {
                    nodesToRefresh[jj].ConditionRefresh(systemContext, events, true);
                }

                // queue each event once: a condition can be both a child and an event source of a node.
                var queued = new HashSet<IFilterTarget>();
                for (int jj = 0; jj < events.Count; jj++)
                {
                    if (queued.Add(events[jj]))
                    {
                        monitoredItem.QueueEvent(events[jj]);
                    }
                }
            }

            // all done.
            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        public NodeHandle FindBranchNodeHandle(
            ISystemContext systemContext,
            NodeHandle initialHandle,
            CallMethodRequest methodToCall)
        {
            NodeHandle nodeHandle = initialHandle;

            if (IsAckConfirm(methodToCall.MethodId))
            {
                AlarmHolder? holder = GetAlarmHolder(methodToCall.ObjectId);

                if (holder != null && holder.HasBranches())
                {
                    ByteString eventId = GetEventIdFromAckConfirmMethod(methodToCall);

                    if (!eventId.IsEmpty)
                    {
                        BaseEventState? state = holder.GetBranch(eventId);

                        if (state != null)
                        {
                            nodeHandle = new NodeHandle
                            {
                                NodeId = methodToCall.ObjectId,
                                Node = state,
                                Validated = true
                            };
                        }
                    }
                }
            }

            return nodeHandle;
        }

        /// <summary>
        /// Adds the current branches of all alarms to the events of a refresh.
        /// </summary>
        [Obsolete("Use ConditionState.ConditionRefresh, which adds the retained branches of the condition.")]
        public void GetBranchesForConditionRefresh(List<IFilterTarget> events)
        {
            // Don't look at Certificates, they won't have branches
            foreach (AlarmHolder alarmHolder in m_alarms.Values)
            {
                alarmHolder.GetBranchesForConditionRefresh(events);
            }
        }

        /// <summary>
        /// Changes the state of an alarm from a timer, apart from the changes of the simulation, of writes
        /// to the sources and of condition methods.
        /// </summary>
        internal void UpdateAlarmState(Action update)
        {
            lock (m_alarmsLock)
            {
                update();
            }
        }

        private static bool IsAckConfirm(NodeId methodId)
        {
            bool isAckConfirm = false;
            if (methodId.Equals(MethodIds.AcknowledgeableConditionType_Acknowledge) ||
                methodId.Equals(MethodIds.AcknowledgeableConditionType_Confirm))
            {
                isAckConfirm = true;
            }
            return isAckConfirm;
        }

        private static ByteString GetEventIdFromAckConfirmMethod(CallMethodRequest request)
        {
            ByteString eventId = default;

            // Bad magic Numbers hereStart
            if (request.InputArguments.Count == 2 &&
                request.InputArguments[0].TryGetValue(out ByteString byteString))
            {
                eventId = byteString;
            }
            return eventId;
        }

        /// <summary>
        /// Starts the timer to detect Alarms.
        /// </summary>
        private void StartTimer()
        {
            m_logger.StartingSimulation();

            TimeProvider timeProvider = Context.TimeProvider;
            m_simulationTimer?.Dispose();
            m_simulationTimer = timeProvider.CreateTimer(
                DoSimulation,
                null,
                TimeSpan.FromMilliseconds(kSimulationInterval),
                TimeSpan.FromMilliseconds(kSimulationInterval));
        }

        /// <summary>
        /// Disposes the timer.
        /// </summary>
        private void DisposeTimer()
        {
            m_simulationTimer?.Dispose();
            m_simulationTimer = null;

            m_logger.StoppedSimulation();
        }

        private readonly Dictionary<string, AlarmHolder> m_alarms = [];
        private readonly Dictionary<string, SourceController> m_triggerMap = [];
        private readonly Lock m_alarmsLock = new();
        private bool m_allowEntry;
        private uint m_success;
        private uint m_missed;

        private readonly SupportedAlarmConditionType[] m_conditionTypes =
        [
            new SupportedAlarmConditionType(
                "Process",
                "ProcessConditionClassType",
                ObjectTypeIds.ProcessConditionClassType
            ),
            new SupportedAlarmConditionType(
                "Maintenance",
                "MaintenanceConditionClassType",
                ObjectTypeIds.MaintenanceConditionClassType
            ),
            new SupportedAlarmConditionType(
                "System",
                "SystemConditionClassType",
                ObjectTypeIds.SystemConditionClassType)
        ];

        private const ushort kSimulationInterval = 100;
        private readonly int m_simulationInterval;
        private ITimer? m_simulationTimer;
        private AlarmGroup? m_analogGroup;
        private BaseDataVariableState? m_maintenanceMode;
        private AlarmSuppressionEngine? m_suppressionEngine;
    }

    internal static partial class AlarmNodeManagerLog
    {
        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 0, Level = LogLevel.Information,
            Message = "Alarms: Created AlarmNodeManager")]
        public static partial void CreatedAlarmNodeManager(this ILogger logger);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 1, Level = LogLevel.Information,
            Message = "Alarms: Disposed AlarmNodeManager")]
        public static partial void DisposedAlarmNodeManager(this ILogger logger);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 2, Level = LogLevel.Error,
            Message = "Error creating the AlarmNodeManager address space.")]
        public static partial void ErrorCreatingAddressSpace(this ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 3, Level = LogLevel.Information,
            Message = "Alarm Loop Exception")]
        public static partial void AlarmLoopException(this ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 4, Level = LogLevel.Information,
            Message = "Alarms: Missed Loop {Missed} Success {Success}")]
        public static partial void MissedLoop(this ILogger logger, uint missed, uint success);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 5, Level = LogLevel.Information,
            Message = "Starting up alarm group {NodeId}")]
        public static partial void StartingAlarmGroup(this ILogger logger, string nodeId);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 6, Level = LogLevel.Information,
            Message = "Starting up Branch for alarm group {Name}")]
        public static partial void StartingBranchForAlarmGroup(this ILogger logger, string name);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 7, Level = LogLevel.Information,
            Message = "Stopping alarm group {Name}")]
        public static partial void StoppingAlarmGroup(this ILogger logger, string name);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 8, Level = LogLevel.Information,
            Message = "Manual Write {Value} to {NodeId}")]
        public static partial void ManualWrite(this ILogger logger, Variant value, NodeId nodeId);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 9, Level = LogLevel.Information,
            Message = "Alarms: Starting simulation")]
        public static partial void StartingSimulation(this ILogger logger);

        [LoggerMessage(
            EventId = QuickstartsServersEventIds.AlarmNodeManager + 10, Level = LogLevel.Information,
            Message = "Alarms: Stopped simulation")]
        public static partial void StoppedSimulation(this ILogger logger);
    }

}
