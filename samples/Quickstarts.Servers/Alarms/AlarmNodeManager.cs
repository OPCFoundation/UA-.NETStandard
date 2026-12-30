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
    /// A node manager with one instance of each alarm type, driven by simulated sources that clients can
    /// write too.
    /// </summary>
    /// <remarks>
    /// The alarms are declared with the fluent alarm builder, which evaluates them when their source changes
    /// and reports their events. This class adds the simulation, the texts and severities, and the maintenance
    /// mode. Test configurations refer to the nodes by their string identifiers, so the nodes are created
    /// here instead of with the Add methods of the builder that assign an identifier.
    /// </remarks>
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
            : base(server, configuration, server.Telemetry.CreateLogger<AlarmNodeManager>(), namespaceUris)
        {
            if (simulationInterval <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(simulationInterval));
            }
            m_simulationInterval = simulationInterval;
        }

        /// <summary>
        /// The default period in milliseconds at which the simulated alarm sources change their value.
        /// </summary>
        public const int DefaultSimulationInterval = 1000;

        /// <inheritdoc/>
        protected override ValueTask ConfigureAsync(
            INodeManagerBuilder builder, CancellationToken cancellationToken)
        {
            FolderState folder = AddFolder(builder);
            IVariableBuilder<int> analog = AddSource<int>(
                builder, folder, "AnalogSource", DataTypeIds.Int32, AlarmDefines.NORMAL_START_VALUE);
            IVariableBuilder<bool> boolean = AddSource<bool>(
                builder, folder, "BooleanSource", DataTypeIds.Boolean, false);
            IVariableBuilder<double> rate = AddSource<double>(
                builder, folder, "RateSource", DataTypeIds.Double, 0.0);
            IVariableBuilder<int> setpoint = AddSource<int>(
                builder, folder, "SetpointSource", DataTypeIds.Int32, AlarmDefines.NORMAL_START_VALUE);
            IVariableBuilder<int> target = AddSource<int>(
                builder, folder, "TargetValueNodeId", DataTypeIds.Int32, AlarmDefines.NORMAL_START_VALUE);
            IVariableBuilder<bool> maintenance = AddSource<bool>(
                builder, folder, "MaintenanceMode", DataTypeIds.Boolean, false);
            AlarmGroupState group = AddAlarmGroup(builder, folder);

            // The sources step alike, so all alarms change their state on the same step.
            var analogController = new AlarmController(
                analog.Node, m_simulationInterval, false, Context.Telemetry);
            var booleanController = new AlarmController(
                boolean.Node, m_simulationInterval, true, Context.Telemetry);
            var rateController = new RateOfChangeAlarmController(
                rate.Node, m_simulationInterval, false, Context.Telemetry);
            AlarmController[] controllers = [analogController, booleanController, rateController];

            Action<AlarmEvaluationOptions> analogEvents = ReportWith(
                evaluation => "Alarm Event Value = " + evaluation.Value);
            Action<AlarmEvaluationOptions> deviationEvents = ReportWith(
                evaluation => "Alarm Event Deviation = " + evaluation.Value);
            Action<AlarmEvaluationOptions> booleanEvents = ReportWith(evaluation => string.Format(
                CultureInfo.InvariantCulture,
                "Discrete Alarm analog value = {0}, active = {1}",
                booleanController.GetLevel(evaluation.Value, evaluation.Time),
                evaluation.State != LimitAlarmStates.Inactive));

            AddLevelAlarm(BrowseNames.ExclusiveLevelAlarmType, new ExclusiveLevelAlarmState(analog.Node))
                .EvaluateLimits(analogEvents);
            ConditionState[] branched =
            [
                AddAcknowledgeableCondition(builder, analog.Node),
                new BranchingAlarmState(this, analog.Node)
            ];
            AddLevelAlarm(BrowseNames.NonExclusiveLevelAlarmType, (BranchingAlarmState)branched[1])
                .EvaluateLimits(options =>
                {
                    analogEvents(options);
                    options.BranchPolicy = AlarmBranchPolicy.UnacknowledgedStates;
                    options.MaxBranches = AlarmDefines.MAX_BRANCHES;
                });
            AddAlarm(BrowseNames.OffNormalAlarmType, new OffNormalAlarmState(boolean.Node))
                .EvaluateState((sample, _) => GetBooleanState(sample), booleanEvents);
            AddAlarm(BrowseNames.AlarmConditionType, new AlarmConditionState(Context.Telemetry, analog.Node))
                .EvaluateState((sample, _) => GetState(sample.WrappedValue), analogEvents);
            AddAlarm(BrowseNames.DiscrepancyAlarmType, new DiscrepancyAlarmState(analog.Node))
                .ConfigureAlarm(alarm => alarm.TargetValueNode!.Value = target.Node.NodeId)
                .EvaluateState((sample, _) => GetState(sample.WrappedValue), analogEvents);
            AddLevelAlarm(BrowseNames.LimitAlarmType, new LimitAlarmState(analog.Node))
                .EvaluateLimits(analogEvents);
            AddLevelAlarm(BrowseNames.ExclusiveLimitAlarmType, new ExclusiveLimitAlarmState(analog.Node))
                .EvaluateLimits(analogEvents);
            AddDeviationAlarm(BrowseNames.ExclusiveDeviationAlarmType, new ExclusiveDeviationAlarmState(analog.Node));
            AddRateAlarm(BrowseNames.ExclusiveRateOfChangeAlarmType, new ExclusiveRateOfChangeAlarmState(rate.Node));
            AddLevelAlarm(BrowseNames.NonExclusiveLimitAlarmType, new NonExclusiveLimitAlarmState(analog.Node))
                .EvaluateLimits(analogEvents);
            AddDeviationAlarm(
                BrowseNames.NonExclusiveDeviationAlarmType, new NonExclusiveDeviationAlarmState(analog.Node));
            AddRateAlarm(
                BrowseNames.NonExclusiveRateOfChangeAlarmType, new NonExclusiveRateOfChangeAlarmState(rate.Node));
            AddAlarm(BrowseNames.DiscreteAlarmType, new DiscreteAlarmState(boolean.Node))
                .EvaluateState((sample, _) => GetBooleanState(sample), booleanEvents);
            AddAlarm(BrowseNames.SystemOffNormalAlarmType, new SystemOffNormalAlarmState(boolean.Node))
                .EvaluateState((sample, _) => GetBooleanState(sample), booleanEvents);

            AddMethod(builder, folder, "Start", StartAsync);
            AddMethod(builder, folder, "End", _ => EndAsync());

            analog.OnWrite(async (value, _) =>
                await SynchronizedAsync(() =>
                {
                    m_createBranches = true;
                    analogController.ManualWrite(value);
                }).ConfigureAwait(false));
            boolean.OnWrite(async (value, _) =>
                await SynchronizedAsync(() => booleanController.ManualWrite(value)).ConfigureAwait(false));
            rate.OnWrite(OnWriteRateAsync);
            maintenance.OnWrite(
                (_, node, value, ct) => SetMaintenanceModeAsync((BaseVariableState)node, value, ct));

            // Looks more often than the sources step, so that all of them step on time.
            builder.Simulation(TimeSpan.FromMilliseconds(100)).OnTick((context, _, _) => new ValueTask(
                SynchronizedAsync(
                    () => Array.ForEach(controllers, controller => controller.Update(context)), isTick: true)));
            return default;

            LimitAlarmStates GetBooleanState(DataValue sample)
            {
                return GetState(booleanController.GetLevel(sample.WrappedValue, sample.SourceTimestamp));
            }

            IAlarmBuilder<TState> AddAlarm<TState>(string typeName, TState alarm)
                where TState : AlarmConditionState
            {
                return this.AddAlarm(builder, group, typeName, alarm);
            }

            IAlarmBuilder<TState> AddLevelAlarm<TState>(string typeName, TState alarm)
                where TState : LimitAlarmState
            {
                return WithLimits(
                    AddAlarm(typeName, alarm),
                    AlarmDefines.HIGHHIGH_ALARM,
                    AlarmDefines.HIGH_ALARM,
                    AlarmDefines.LOW_ALARM,
                    AlarmDefines.LOWLOW_ALARM);
            }

            void AddDeviationAlarm<TState>(string typeName, TState alarm)
                where TState : LimitAlarmState
            {
                WithLimits(
                    AddAlarm(typeName, alarm),
                    AlarmDefines.HIGHHIGH_DEVIATION,
                    AlarmDefines.HIGH_DEVIATION,
                    AlarmDefines.LOW_DEVIATION,
                    AlarmDefines.LOWLOW_DEVIATION).EvaluateDeviation(setpoint.Node, deviationEvents);
            }

            void AddRateAlarm<TState>(string typeName, TState alarm)
                where TState : LimitAlarmState
            {
                // The controller knows the exact time between two samples, EvaluateRateOfChange would
                // sample the source with a timer of its own.
                WithLimits(
                    AddAlarm(typeName, alarm),
                    AlarmDefines.HIGHHIGH_RATE,
                    AlarmDefines.HIGH_RATE,
                    AlarmDefines.LOW_RATE,
                    AlarmDefines.LOWLOW_RATE).EvaluateState(
                        (sample, _) => AlarmLimitEvaluator.GetState(
                            alarm, rateController.GetRateOfChange(sample.SourceTimestamp)),
                        analogEvents);
            }

            async ValueTask<ServiceResult> StartAsync(MethodCall call)
            {
                if (!call.InputArguments[0].TryGetValue(out uint seconds))
                {
                    return StatusCodes.BadInvalidArgument;
                }
                await SynchronizedAsync(() =>
                {
                    Array.ForEach(branched, condition => condition.EndBranches(SystemContext));
                    m_createBranches = true;
                    foreach (AlarmController controller in controllers)
                    {
                        controller.Start(seconds);
                        controller.Update(SystemContext);
                    }
                }).ConfigureAwait(false);
                return ServiceResult.Good;
            }

            async ValueTask<ServiceResult> EndAsync()
            {
                await SynchronizedAsync(() =>
                {
                    // The reset of the sources that follows creates no branches.
                    m_createBranches = false;
                    Array.ForEach(branched, condition => condition.EndBranches(SystemContext));
                    Array.ForEach(controllers, controller => controller.Stop());
                }).ConfigureAwait(false);
                return ServiceResult.Good;
            }

            async ValueTask<AttributeWriteResult> OnWriteRateAsync(
                NodeCallbackContext context, BaseVariableState node, ValueWriteRequest request)
            {
                if (!request.Value.TryGetValue(out double value))
                {
                    return StatusCodes.BadTypeMismatch;
                }
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    // The rate of this and of all following samples would be undefined.
                    return StatusCodes.BadOutOfRange;
                }

                // The controller publishes the value, with the timestamp it calculates the rate with.
                await SynchronizedAsync(
                    () => rateController.AddManualSample(SystemContext, value, request.StatusCode))
                    .ConfigureAwait(false);
                return new AttributeWriteResult(ServiceResult.Good) { SuppressCacheUpdate = true };
            }
        }

        private FolderState AddFolder(INodeManagerBuilder builder)
        {
            var folder = new FolderState(null)
            {
                SymbolicName = "Alarms",
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = ObjectTypeIds.FolderType,
                NodeId = new NodeId("Alarms", NamespaceIndex),
                BrowseName = new QualifiedName("Alarms", NamespaceIndex),
                DisplayName = new LocalizedText("en", "Alarms")
            };
            EnableModelChangeTrackingFor(folder);
            return builder.Add(folder).Node;
        }

        private AlarmGroupState AddAlarmGroup(INodeManagerBuilder builder, FolderState folder)
        {
            var group = new AlarmGroupState(folder)
            {
                SymbolicName = "AnalogGroup",
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = ObjectTypeIds.AlarmGroupType,
                NodeId = new NodeId("Alarms.AnalogGroup", NamespaceIndex),
                BrowseName = new QualifiedName("AnalogGroup", NamespaceIndex),
                DisplayName = new LocalizedText("en", "AnalogGroup")
            };
            EnableModelChangeTrackingFor(group);
            return builder.Add(group, folder.NodeId).Node;
        }

        /// <summary>
        /// Adds a variable that clients can write.
        /// </summary>
        /// <typeparam name="TValue">The type of the value.</typeparam>
        private IVariableBuilder<TValue> AddSource<TValue>(
            INodeManagerBuilder builder, FolderState folder, string name, NodeId dataType, Variant value)
        {
            return builder.Add(
                new BaseDataVariableState(folder)
                {
                    SymbolicName = name,
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                    NodeId = new NodeId("Alarms." + name, NamespaceIndex),
                    BrowseName = new QualifiedName(name, NamespaceIndex),
                    DisplayName = new LocalizedText("en", name),
                    WriteMask = AttributeWriteMask.DisplayName | AttributeWriteMask.Description,
                    UserWriteMask = AttributeWriteMask.DisplayName | AttributeWriteMask.Description,
                    DataType = dataType,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentReadOrWrite,
                    UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                    Value = value,
                    Timestamp = DateTime.UtcNow
                },
                folder.NodeId).AsVariable<TValue>();
        }

        /// <summary>
        /// Adds a method that controls the simulation. The Start methods take the runtime.
        /// </summary>
        private void AddMethod(
            INodeManagerBuilder builder,
            FolderState folder,
            string name,
            Func<MethodCall, ValueTask<ServiceResult>> handler)
        {
            string id = "Alarms." + name;
            var method = new MethodState(folder)
            {
                SymbolicName = name,
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                NodeId = new NodeId(id, NamespaceIndex),
                BrowseName = new QualifiedName(id, NamespaceIndex),
                DisplayName = new LocalizedText("en", name),
                Executable = true,
                UserExecutable = true
            };
            if (name != "End")
            {
                method.AddInputArguments(SystemContext, new Argument
                {
                    Name = "UInt32 value",
                    Description = LocalizedText.From("Runtime of Alarms in seconds."),
                    DataType = DataTypeIds.UInt32,
                    ValueRank = ValueRanks.Scalar
                });
                method.InputArguments!.NodeId = new NodeId(id + "InArgs", NamespaceIndex);
            }
            builder.Add(method, folder.NodeId).OnCall((_, call) => handler(call));
        }

        /// <summary>
        /// Adds a condition to its source.
        /// </summary>
        /// <typeparam name="TState">The condition type.</typeparam>
        private IAlarmBuilder<TState> AddCondition<TState>(
            INodeManagerBuilder builder, string typeName, TState condition)
            where TState : AcknowledgeableConditionState
        {
            NodeState source = condition.Parent!;
            string conditionName = string.Format(
                CultureInfo.InvariantCulture, "{0}.{1}", typeName, m_simulationInterval);
            string name = conditionName + ".Alarm";
            condition.SymbolicName = name;
            condition.Create(
                SystemContext,
                new NodeId(source.NodeId.IdentifierAsString + "." + name, NamespaceIndex),
                new QualifiedName(name, NamespaceIndex),
                new LocalizedText(name),
                assignNodeIds: true);
            condition.ReferenceTypeId = ReferenceTypeIds.HasCondition;

            (NodeId classId, string className) = s_conditionClasses[m_conditionCount++ % s_conditionClasses.Length];
            condition.ConditionClassId!.Value = classId;
            condition.ConditionClassName!.Value = new LocalizedText(string.Empty, className);
            condition.ConditionName!.Value = conditionName;
            condition.ClientUserId!.Value = "Anonymous";
            condition.Comment!.Value = new LocalizedText("en", string.Empty);
            condition.Message!.Value = LocalizedText.From(string.Format(
                CultureInfo.InvariantCulture, "{0} Initialized", m_simulationInterval));
            condition.Severity!.Value = AlarmDefines.INACTIVE_SEVERITY;
            condition.LastSeverity!.Value = AlarmDefines.INACTIVE_SEVERITY;
            condition.SetAcknowledgedState(SystemContext, true);
            condition.AutoReportStateChanges = true;

            // Tell the clients which operation caused an event.
            condition.OnEnableDisable = (_, state, enabling) =>
            {
                state.Message!.Value = LocalizedText.From(enabling
                    ? "Enabling"
                    : "Disabling alarm " + source.NodeId.IdentifierAsString + "." + conditionName);
                return ServiceResult.Good;
            };
            condition.OnAcknowledge = (_, state, eventId, _) => SetMessage(state, eventId, "Acknowledged");
            condition.OnConfirm = (_, state, eventId, _) => SetMessage(state, eventId, "Confirmed");
            return builder.Add(condition, source.NodeId).AsAlarm().MonitorVariable(source);

            static ServiceResult SetMessage(ConditionState state, ByteString eventId, string operation)
            {
                // The SDK also accepts an earlier event of the same state. Here each new event replaces
                // the one before, so that clients can test the answer to an outdated event. An alarm with
                // branches leaves that to the SDK, which knows the events of a state that became a branch.
                ConditionState? current = state.GetEventByEventId(eventId);
                if (current == null && state.GetBranchCount() == 0 && state.BranchId is not { Value.IsNull: false })
                {
                    return StatusCodes.BadEventIdUnknown;
                }
                (current ?? state).Message!.Value = LocalizedText.From(
                    "User " + operation + " Event " + DateTime.Now.ToShortTimeString());
                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// Adds an alarm with all optional parts to its source and to the group.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        private IAlarmBuilder<TState> AddAlarm<TState>(
            INodeManagerBuilder builder, AlarmGroupState group, string typeName, TState alarm)
            where TState : AlarmConditionState
        {
            m_alarms.Add(alarm);
            IAlarmBuilder<TState> alarmBuilder = AddCondition(builder, typeName, alarm)
                .WithConfirm()
                .WithShelving(TimeSpan.FromMilliseconds(AlarmDefines.NORMAL_MAX_TIME_SHELVED))
                .WithSuppression(clientMethods: false)
                .WithOutOfService(clientMethods: false)
                .WithSilence(clientMethods: false)
                .WithLatching()
                .InAlarmGroup(group);
            alarm.ShelvingState!.AddLastTransition(SystemContext);
            alarm.UnshelveTimeUpdateRate = 2000;
            if (alarm is NonExclusiveLimitAlarmState limits)
            {
                limits.AddHighHighState(SystemContext)
                    .AddHighState(SystemContext)
                    .AddLowState(SystemContext)
                    .AddLowLowState(SystemContext)
                    .SetLimitState(SystemContext, LimitAlarmStates.Inactive);
            }

            AlarmConditionShelveEventHandler shelve = alarm.OnShelve!;
            alarm.OnShelve = (context, state, shelving, oneShot, duration) =>
            {
                ServiceResult result = shelve(context, state, shelving, oneShot, duration);
                if (ServiceResult.IsGood(result))
                {
                    state.Message!.Value = LocalizedText.From(
                        !shelving ? "The alarm is Unshelved"
                        : oneShot ? "The alarm is Shelved due to OneShotShelve"
                        : string.Format(
                            CultureInfo.InvariantCulture, "The alarm is Shelved due to TimedShelve of {0}", duration));
                }
                return result;
            };
            return alarmBuilder;
        }

        private IAlarmBuilder<TState> WithLimits<TState>(
            IAlarmBuilder<TState> builder, double highHigh, double high, double low, double lowLow)
            where TState : LimitAlarmState
        {
            LimitAlarmState alarm = builder.Alarm;
            alarm.AddBaseHighHighLimit(SystemContext)
                .AddBaseHighLimit(SystemContext)
                .AddBaseLowLimit(SystemContext)
                .AddBaseLowLowLimit(SystemContext);
            alarm.BaseHighHighLimit!.Value = highHigh;
            alarm.BaseHighLimit!.Value = high;
            alarm.BaseLowLimit!.Value = low;
            alarm.BaseLowLowLimit!.Value = lowLow;
            return builder.WithLimits(highHigh, high, low, lowLow);
        }

        /// <summary>
        /// Adds the AcknowledgeableCondition, which has no active state: each new level of its source has to be
        /// acknowledged. A level that ends before that stays as a branch, like the active states of an alarm with
        /// <see cref="AlarmBranchPolicy.UnacknowledgedStates"/>.
        /// </summary>
        private AcknowledgeableConditionState AddAcknowledgeableCondition(
            INodeManagerBuilder builder, BaseVariableState source)
        {
            var acknowledgeable = new AcknowledgeableConditionState(source);
            AddCondition(builder, BrowseNames.AcknowledgeableConditionType, acknowledgeable)
                .UpdateOnChange((condition, sample) =>
                {
                    LimitAlarmStates state = GetState(sample.WrappedValue);
                    EventSeverity severity = GetSeverity(state);
                    if ((EventSeverity)condition.Severity!.Value == severity)
                    {
                        return false;
                    }
                    ConditionState? branch = null;
                    if (m_createBranches &&
                        condition.EnabledState!.Id!.Value &&
                        condition.Severity.Value != AlarmDefines.INACTIVE_SEVERITY &&
                        !condition.AckedState!.Id!.Value &&
                        condition.GetBranchCount() < AlarmDefines.MAX_BRANCHES)
                    {
                        branch = condition.CreateBranch(
                            SystemContext, new NodeId(Uuid.NewUuid(), NamespaceIndex), sample.SourceTimestamp);
                    }
                    if (state != LimitAlarmStates.Inactive)
                    {
                        if (branch == null)
                        {
                            condition.ReplaceReportedState();
                        }
                        condition.SetAcknowledgedState(SystemContext, false);
                    }
                    else if (branch != null)
                    {
                        // The branch is what has to be acknowledged now.
                        condition.SetAcknowledgedState(SystemContext, true);
                    }
                    condition.SetSeverity(SystemContext, severity);
                    condition.Message!.Value = new LocalizedText("en", "Alarm Event Value = " + sample.WrappedValue);
                    return true;
                });
            return acknowledgeable;
        }

        /// <summary>
        /// Suppresses all alarms while the maintenance mode is on and reports the change of the active ones
        /// (Part 9 Table B.3). The variable has the mode before that: it stays in step with the alarms, also if a
        /// sink rejects a value or an event and the write fails.
        /// </summary>
        private async ValueTask<AttributeWriteResult> SetMaintenanceModeAsync(
            BaseVariableState mode, Variant value, CancellationToken cancellationToken)
        {
            if (!value.TryGetValue(out bool _))
            {
                return StatusCodes.BadTypeMismatch;
            }
            cancellationToken.ThrowIfCancellationRequested();
            mode.WrappedValue = value;
            mode.StatusCode = StatusCodes.Good;
            mode.Timestamp = DateTimeUtc.Now;
            try
            {
                await mode.ClearChangeMasksAsync(SystemContext, includeChildren: false, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                // Changes every alarm, also when the event of one is rejected.
                await Task.WhenAll(m_alarms.ConvertAll(alarm => alarm.ReportChangeAsync(
                    SystemContext, () => Suppress(alarm), cancellationToken: CancellationToken.None).AsTask()))
                    .ConfigureAwait(false);
            }
            return new AttributeWriteResult(ServiceResult.Good) { SuppressCacheUpdate = true };

            bool Suppress(AlarmConditionState alarm)
            {
                // Another client can have changed the mode in the meantime: the last one counts.
                bool suppressed = mode.WrappedValue.GetBoolean();
                if (alarm.SuppressedState!.Id!.Value == suppressed)
                {
                    return false;
                }
                alarm.SetSuppressedState(SystemContext, suppressed);
                if (!alarm.ActiveState!.Id!.Value)
                {
                    return false;
                }
                alarm.Message!.Value = new LocalizedText(
                    "en", suppressed ? "The alarm is suppressed" : "The alarm is no longer suppressed");
                return true;
            }
        }

        /// <summary>
        /// Serializes the simulation with the methods and writes of the clients. The actions publish values, so no
        /// lock is held while they run. One that is requested in the meantime runs after the current one, on the
        /// same thread.
        /// </summary>
        /// <param name="action">The action.</param>
        /// <param name="isTick">Whether to skip the action while another one runs, because it is repeated.</param>
        /// <returns>
        /// Completes with the action. A handler of a published value does not wait: its action runs after the one
        /// that waits for the handler.
        /// </returns>
        private Task SynchronizedAsync(Action action, bool isTick = false)
        {
            TaskCompletionSource<bool>? current = m_current.Value;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (m_lock)
            {
                if (m_running && isTick)
                {
                    return Task.CompletedTask;
                }
                m_actions.Enqueue((action, completion));
                if (m_running)
                {
                    return current is { Task.IsCompleted: false } ? Task.CompletedTask : completion.Task;
                }
                m_running = true;
            }
            while (true)
            {
                TaskCompletionSource<bool> next;
                lock (m_lock)
                {
                    if (m_actions.Count == 0)
                    {
                        m_running = false;
                        break;
                    }
                    (action, next) = m_actions.Dequeue();
                }
                m_current.Value = next;
                try
                {
                    action();
                    next.SetResult(true);
                }
                catch (Exception ex)
                {
                    next.SetException(ex);
                }
            }
            m_current.Value = current;
            return completion.Task;
        }

        /// <summary>
        /// Returns the options that give the events of an alarm their severity and message.
        /// </summary>
        private static Action<AlarmEvaluationOptions> ReportWith(Func<AlarmEvaluation, string> message)
        {
            return options =>
            {
                options.NormalSeverity = GetSeverity(LimitAlarmStates.Inactive);
                options.SeveritySelector = evaluation => GetSeverity(evaluation.State);
                options.Message = evaluation => new LocalizedText("en", message(evaluation));
            };
        }

        private static LimitAlarmStates GetState(in Variant value)
        {
            return value.TryGetValue(out int level) ? GetState(level) : LimitAlarmStates.Inactive;
        }

        /// <summary>
        /// Returns the state of the alarms without limits, which use the same levels as the limit alarms.
        /// </summary>
        private static LimitAlarmStates GetState(int level)
        {
            return level switch
            {
                >= AlarmDefines.HIGHHIGH_ALARM => LimitAlarmStates.HighHigh,
                >= AlarmDefines.HIGH_ALARM => LimitAlarmStates.High,
                <= AlarmDefines.LOWLOW_ALARM => LimitAlarmStates.LowLow,
                <= AlarmDefines.LOW_ALARM => LimitAlarmStates.Low,
                _ => LimitAlarmStates.Inactive
            };
        }

        private static EventSeverity GetSeverity(LimitAlarmStates state)
        {
            return (EventSeverity)(state switch
            {
                LimitAlarmStates.HighHigh => AlarmDefines.HIGHHIGH_SEVERITY,
                LimitAlarmStates.High => AlarmDefines.HIGH_SEVERITY,
                LimitAlarmStates.Low => AlarmDefines.LOW_SEVERITY,
                LimitAlarmStates.LowLow => AlarmDefines.LOWLOW_SEVERITY,
                _ => AlarmDefines.INACTIVE_SEVERITY
            });
        }

        /// <summary>
        /// A level alarm that keeps its unacknowledged states as branches, but not after End.
        /// </summary>
        private sealed class BranchingAlarmState : NonExclusiveLevelAlarmState
        {
            public BranchingAlarmState(AlarmNodeManager manager, NodeState? parent)
                : base(parent)
            {
                m_manager = manager;
            }

            /// <inheritdoc/>
            protected override ConditionState? CreateBranchInstance()
            {
                return m_manager.m_createBranches ? new NonExclusiveLevelAlarmState(this) : null;
            }

            private readonly AlarmNodeManager m_manager;
        }

        /// <summary>
        /// The condition classes, used by one alarm after the other.
        /// </summary>
        private static readonly (NodeId Id, string Name)[] s_conditionClasses =
        [
            (ObjectTypeIds.ProcessConditionClassType, BrowseNames.ProcessConditionClassType),
            (ObjectTypeIds.MaintenanceConditionClassType, BrowseNames.MaintenanceConditionClassType),
            (ObjectTypeIds.SystemConditionClassType, BrowseNames.SystemConditionClassType)
        ];

        private readonly int m_simulationInterval;
        private readonly Lock m_lock = new();
        private readonly List<AlarmConditionState> m_alarms = [];
        private int m_conditionCount;

        /// <summary>
        /// Whether a state that ends unacknowledged becomes a branch: not after End, until the simulation starts
        /// or a client writes the source.
        /// </summary>
        private volatile bool m_createBranches = true;

        /// <summary>The actions to run one after the other; protected by the lock.</summary>
        private readonly Queue<(Action Action, TaskCompletionSource<bool> Completion)> m_actions = new();
        private bool m_running;

        /// <summary>The action whose published value a handler gets.</summary>
        private readonly AsyncLocal<TaskCompletionSource<bool>?> m_current = new();
    }
}
