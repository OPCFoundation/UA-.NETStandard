// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Machinery.ProcessValues;
using Opc.Ua.Server;
using PadimBrowseNames = Opc.Ua.PADIM.BrowseNames;

namespace Opc.Ua.Machinery.Server.Builders
{
    /// <summary>
    /// Assembles one OPC 40001-2 process value.
    /// </summary>
    /// <remarks>
    /// <c>ProcessValueType</c> derives from the OPC 30081 PADIM
    /// <c>AnalogSignalType</c>, and its mandatory <c>AnalogSignal</c> child
    /// keeps PADIM's <c>AnalogSignalVariableType</c> as its declared type.
    /// OPC 40001-2 adds <c>ProcessValueVariableType</c> as a subtype of it,
    /// carrying the four limits and the percentage value; an instance may use
    /// it in that slot, and the builder does, so the limits are reachable
    /// without breaking the type declaration.
    /// </remarks>
    public interface IProcessValueBuilder
    {
        /// <summary>
        /// Gets the process value being configured.
        /// </summary>
        ProcessValueState State { get; }

        /// <summary>
        /// Gets the <c>AnalogSignal</c> variable that carries the value, typed
        /// with OPC 40001-2's <c>ProcessValueVariableType</c> subtype so the
        /// limits below are reachable.
        /// </summary>
        ProcessValueVariableState Signal { get; }

        /// <summary>
        /// Writes the mandatory OPC 30081 <c>SignalTag</c> — the unique name
        /// the process value is known by. Defaults to the process value's
        /// browse name.
        /// </summary>
        /// <param name="signalTag">The tag.</param>
        IProcessValueBuilder WithSignalTag(string signalTag);

        /// <summary>
        /// Writes the engineering unit and the instrument range of the value.
        /// </summary>
        /// <param name="engineeringUnits">The engineering unit.</param>
        /// <param name="euRange">The nominal range.</param>
        IProcessValueBuilder WithEngineeringUnits(
            EUInformation engineeringUnits,
            Opc.Ua.Range? euRange = null);

        /// <summary>
        /// Adds the optional limits OPC 40001-2 declares on the signal.
        /// </summary>
        IProcessValueBuilder WithLimits(
            double? lowLow = null,
            double? low = null,
            double? high = null,
            double? highHigh = null);

        /// <summary>
        /// Adds the optional <c>ProcessValueSetpoint</c> variable.
        /// </summary>
        /// <param name="setpoint">The initial setpoint.</param>
        IProcessValueBuilder WithSetpoint(double setpoint);

        /// <summary>
        /// Adds the four deviation variables OPC 40001-2 declares on
        /// <c>ProcessValueSetpointVariableType</c>. They are deviations from
        /// the setpoint, not absolute values, and are what
        /// <see cref="WithDeviationAlarm"/> defaults its limits to.
        /// </summary>
        /// <param name="lowLow">Low-low deviation.</param>
        /// <param name="low">Low deviation.</param>
        /// <param name="high">High deviation.</param>
        /// <param name="highHigh">High-high deviation.</param>
        /// <param name="autoAdjustment">
        /// Whether the server adjusts the deviations by itself.
        /// </param>
        /// <param name="sensitivity">
        /// Optional dead band, in per mille of the deviation, before a
        /// crossing counts.
        /// </param>
        /// <exception cref="ServiceResultException">
        /// The process value publishes no setpoint.
        /// </exception>
        IProcessValueBuilder WithDeviationLimits(
            double? lowLow = null,
            double? low = null,
            double? high = null,
            double? highHigh = null,
            bool? autoAdjustment = null,
            ushort? sensitivity = null);

        /// <summary>
        /// Adds the optional exclusive <c>LimitAlarm</c> and couples it to the
        /// signal.
        /// </summary>
        /// <remarks>
        /// The alarm takes the four limits already written with
        /// <see cref="WithLimits"/> unless they are overridden here, watches
        /// the signal as its <c>InputNode</c>, and activates whenever
        /// <see cref="IProcessValueHandle.SetValueAsync"/> crosses one of
        /// them. Creating the object alone would leave a node that never
        /// reports.
        /// </remarks>
        /// <param name="lowLow">Overrides the signal's low-low limit.</param>
        /// <param name="low">Overrides the signal's low limit.</param>
        /// <param name="high">Overrides the signal's high limit.</param>
        /// <param name="highHigh">Overrides the signal's high-high limit.</param>
        /// <param name="configure">Optional further configuration.</param>
        IProcessValueBuilder WithLimitAlarm(
            double? lowLow = null,
            double? low = null,
            double? high = null,
            double? highHigh = null,
            Action<ExclusiveLimitAlarmState>? configure = null);

        /// <summary>
        /// Adds the optional exclusive <c>DeviationAlarm</c>, which compares
        /// the value against the setpoint.
        /// </summary>
        /// <remarks>
        /// The limits are deviations from the setpoint, not absolute values,
        /// and the alarm's <c>SetpointNode</c> points at the
        /// <c>ProcessValueSetpoint</c> variable — so
        /// <see cref="WithSetpoint"/> has to have run first.
        /// </remarks>
        /// <param name="lowLow">The low-low deviation.</param>
        /// <param name="low">The low deviation.</param>
        /// <param name="high">The high deviation.</param>
        /// <param name="highHigh">The high-high deviation.</param>
        /// <param name="configure">Optional further configuration.</param>
        IProcessValueBuilder WithDeviationAlarm(
            double? lowLow = null,
            double? low = null,
            double? high = null,
            double? highHigh = null,
            Action<ExclusiveDeviationAlarmState>? configure = null);

        /// <summary>
        /// Adds the optional <c>PercentageValue</c> variable OPC 40001-2
        /// declares on <c>ProcessValueVariableType</c>. It is kept in step with
        /// the value and the instrument range by
        /// <see cref="IProcessValueHandle.SetValueAsync"/>.
        /// </summary>
        IProcessValueBuilder WithPercentageValue();

        /// <summary>
        /// Sets the initial reading.
        /// </summary>
        /// <param name="value">The value to publish.</param>
        IProcessValueBuilder WithValue(double value);

        /// <summary>
        /// Hands back the runtime handle the application drives the process
        /// value with after the machine is built.
        /// </summary>
        /// <param name="handle">Receives the handle.</param>
        IProcessValueBuilder Bind(out IProcessValueHandle handle);

        /// <summary>
        /// Adds the optional <c>Status</c> and <c>AlarmSuppression</c> discrete
        /// variables.
        /// </summary>
        IProcessValueBuilder WithStatus(ushort status = 0, ushort alarmSuppression = 0);

        /// <summary>
        /// Adds the optional <c>ZeroPointAdjustment</c> method OPC 30081
        /// declares on the analog signal, and reports the
        /// <c>ZeroPointAdjustmentEventType</c> event OPC 40001-2 attaches to
        /// it on every call.
        /// </summary>
        /// <remarks>
        /// <para>
        /// OPC 40001-2's conformance unit is explicit that <em>all</em>
        /// instances supporting the method generate the event, so the event is
        /// reported by the builder rather than left to the handler: the
        /// handler only decides the <c>ZeroPointAdjustmentResult</c> status it
        /// carries.
        /// </para>
        /// <para>
        /// <c>ZeroPointAdjustmentEventType</c> is abstract, so the event is
        /// reported with a concrete subtype minted into the server's instance
        /// namespace; a client filtering on a concrete type would otherwise
        /// never see it.
        /// </para>
        /// </remarks>
        /// <param name="onAdjust">
        /// Performs the adjustment and returns the status the event reports.
        /// A bad status is reported in the event and returned to the caller;
        /// any other exception the handler throws is reported in the event as
        /// <c>BadUnexpectedError</c> and fails the call.
        /// </param>
        IProcessValueBuilder WithZeroPointAdjustment(
            Func<ProcessValueState, CancellationToken, ValueTask<StatusCode>> onAdjust);

        /// <summary>
        /// Adds OPC 30081's <c>ActualValue</c>, <c>SimulationValue</c> and
        /// <c>SimulationState</c> to the analog signal, satisfying
        /// <c>3:PA-DIM AnalogSignalVariable Simulation</c>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// While <c>SimulationState</c> is set, the signal reports
        /// <c>SimulationValue</c> and <c>ActualValue</c> keeps carrying the
        /// real reading, which is what lets a client tell a simulated plant
        /// from a running one. Everything derived from the signal — the
        /// percentage, the limit alarm and the deviation alarm — follows the
        /// reported value, because that is the value the plant is acting on.
        /// </para>
        /// <para>
        /// <see cref="IProcessValueHandle.SetSimulationAsync"/> drives it at
        /// runtime.
        /// </para>
        /// </remarks>
        /// <param name="simulationValue">The initial simulated reading.</param>
        /// <param name="simulationState">
        /// Whether simulation starts active. A server that comes up simulating
        /// is unusual, so this defaults to <see langword="false"/>.
        /// </param>
        IProcessValueBuilder WithSimulation(
            double simulationValue = 0,
            bool simulationState = false);
    }

    /// <summary>
    /// The runtime surface of one OPC 40001-2 process value.
    /// </summary>
    /// <remarks>
    /// Writing a new reading through this handle is what keeps the derived
    /// state consistent: the percentage value, the limit alarm and the
    /// deviation alarm are all recomputed from it, which is the behaviour the
    /// part's alarm conformance units describe.
    /// </remarks>
    public interface IProcessValueHandle
    {
        /// <summary>
        /// Gets the process value's NodeId.
        /// </summary>
        NodeId NodeId { get; }

        /// <summary>
        /// Gets the process value object.
        /// </summary>
        ProcessValueState State { get; }

        /// <summary>
        /// Gets the <c>AnalogSignal</c> variable that carries the reading.
        /// </summary>
        ProcessValueVariableState Signal { get; }

        /// <summary>
        /// Gets the last reading written.
        /// </summary>
        double Value { get; }

        /// <summary>
        /// Gets the setpoint, or <see langword="null"/> when the process value
        /// publishes none.
        /// </summary>
        double? Setpoint { get; }

        /// <summary>
        /// Publishes a new reading and re-evaluates everything derived from
        /// it.
        /// </summary>
        /// <remarks>
        /// A state-change handler of the signal can write it, too: that reading
        /// is published after all handlers got the current one, also if the
        /// handler awaits the call.
        /// </remarks>
        /// <param name="value">The reading.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask SetValueAsync(double value, CancellationToken cancellationToken = default);

        /// <summary>
        /// Publishes a new setpoint and re-evaluates the deviation alarm.
        /// </summary>
        /// <param name="setpoint">The setpoint.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ServiceResultException">
        /// The process value publishes no setpoint.
        /// </exception>
        ValueTask SetSetpointAsync(
            double setpoint,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Publishes a new OPC 40001-2 <c>Status</c> word.
        /// </summary>
        /// <param name="status">The vendor-specific status.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ServiceResultException">
        /// The process value publishes no status.
        /// </exception>
        ValueTask SetStatusAsync(ushort status, CancellationToken cancellationToken = default);

        /// <summary>
        /// Switches OPC 30081 simulation on or off and optionally writes a new
        /// simulated reading.
        /// </summary>
        /// <param name="simulationState">Whether simulation is active.</param>
        /// <param name="simulationValue">
        /// The simulated reading, or <see langword="null"/> to keep the
        /// current one.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ServiceResultException">
        /// The process value publishes no simulation members.
        /// </exception>
        ValueTask SetSimulationAsync(
            bool simulationState,
            double? simulationValue = null,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Implements both <see cref="IProcessValueBuilder"/> and
    /// <see cref="IProcessValueHandle"/> for one OPC 40001-2 process value:
    /// stages the <c>ProcessValueType</c> object with its
    /// <c>ProcessValueVariableType</c> signal, and at runtime publishes each
    /// reading and re-evaluates the percentage value and the alarms derived
    /// from it.
    /// </summary>
#pragma warning disable CA1001 // The build scope owns the alarms (RegisteredResources) and ends them with the machine.
    // TODO: remove the suppression when the analyzer recognizes the transfer to the scope.
    internal sealed class ProcessValueBuilder : IProcessValueBuilder, IProcessValueHandle
#pragma warning restore CA1001
    {
        public static ProcessValueBuilder Create(
            MachineryBuildScope scope,
            NodeState machine,
            QualifiedName browseName)
        {
            ProcessValueState processValue = MachineryBuilderUtilities.AddComponentChild(
                scope.Context,
                machine,
                browseName,
                static (ctx, parent, name) => ctx.CreateInstanceOfProcessValueType(parent, name));

            // The generated factory materialises AnalogSignal with the declared
            // PADIM AnalogSignalVariableType. OPC 40001-2 puts its limits on
            // ProcessValueVariableType, a subtype of that - so substituting the
            // subtype in the instance is what makes LowLimit / HighLimit
            // reachable, and it stays within the type declaration because an
            // instance may always use a subtype of the declared type.
            ushort padimNamespaceIndex = MachineryBuilderUtilities.NamespaceIndex(
                scope.Context,
                Opc.Ua.PADIM.Namespaces.PADIM);
            var signalName = new QualifiedName(
                PadimBrowseNames.AnalogSignal,
                padimNamespaceIndex);
            ProcessValueVariableState signal =
                scope.Context.CreateInstanceOfProcessValueVariableType(
                    processValue,
                    signalName);
            signal.ReferenceTypeId = Opc.Ua.Types.ReferenceTypeIds.HasComponent;
            signal.ModellingRuleId = NodeId.Null;
            processValue.CreateOrReplaceAnalogSignal(scope.Context, signal);
            ApplyDefaultSignalTag(processValue);

            scope.RecordFacet(MachineryFacet.ProcessValues);
            return new ProcessValueBuilder(scope, processValue, signal);
        }

        /// <summary>
        /// Binds a companion-declared process value and its existing typed analog signal.
        /// </summary>
        internal static ProcessValueBuilder Adopt(MachineryBuildScope scope, ProcessValueState processValue)
        {
            NodeId processType = NodeId.Create(
                Opc.Ua.Machinery.ProcessValues.ObjectTypes.ProcessValueType,
                Opc.Ua.Machinery.ProcessValues.Namespaces.MachineryProcessValues,
                scope.Context.NamespaceUris);
            NodeId signalType = NodeId.Create(
                Opc.Ua.Machinery.ProcessValues.VariableTypes.ProcessValueVariableType,
                Opc.Ua.Machinery.ProcessValues.Namespaces.MachineryProcessValues,
                scope.Context.NamespaceUris);
            ushort padimIndex = MachineryBuilderUtilities.NamespaceIndex(
                scope.Context,
                Opc.Ua.PADIM.Namespaces.PADIM);
            if (!scope.Context.TypeTable.IsTypeOf(processValue.TypeDefinitionId, processType) ||
                processValue.AnalogSignal is not ProcessValueVariableState signal ||
                !scope.Context.TypeTable.IsTypeOf(signal.TypeDefinitionId, signalType) ||
                signal.BrowseName != new QualifiedName(PadimBrowseNames.AnalogSignal, padimIndex) ||
                !ReferenceEquals(signal.Parent, processValue) ||
                processValue.SignalTag == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "An adopted process value requires its declared SignalTag and a PADIM-qualified " +
                    "AnalogSignal using ProcessValueVariableType or a subtype.");
            }
            ApplyDefaultSignalTag(processValue);
            scope.RecordFacet(MachineryFacet.ProcessValues);
            return new ProcessValueBuilder(scope, processValue, signal);
        }

        /// <summary>
        /// Applies the default <c>SignalTag</c> value.
        /// </summary>
        /// <remarks>
        /// OPC 30081 makes <c>SignalTag</c> mandatory and wants it unique; the
        /// process value's own browse name is the one identifier the builder
        /// can be sure of. <see cref="WithSignalTag"/> overrides it.
        /// </remarks>
        private static void ApplyDefaultSignalTag(ProcessValueState processValue)
        {
            if (processValue.SignalTag == null ||
                !string.IsNullOrEmpty(processValue.SignalTag.Value))
            {
                return;
            }
            processValue.SignalTag.Value = processValue.BrowseName.Name ?? string.Empty;
        }

        private ProcessValueBuilder(
            MachineryBuildScope scope,
            ProcessValueState state,
            ProcessValueVariableState signal)
        {
            m_scope = scope;
            State = state;
            Signal = signal;
            m_timeProvider = scope.BuildContext.GetService<TimeProvider>() ?? TimeProvider.System;
            m_reading = new DataValue(signal.WrappedValue, signal.StatusCode, signal.Timestamp);
            if (TryGetNumericReading(signal.WrappedValue, out double initialValue))
            {
                m_value = initialValue;
            }
        }

        public ProcessValueState State { get; }

        public ProcessValueVariableState Signal { get; }

        public IProcessValueBuilder WithSignalTag(string signalTag)
        {
            m_scope.EnsureMutable();
            if (string.IsNullOrEmpty(signalTag))
            {
                throw new ArgumentException(
                    "OPC 30081 requires a non-empty SignalTag.",
                    nameof(signalTag));
            }
            State.SignalTag!.Value = signalTag;
            return this;
        }

        public IProcessValueBuilder WithSimulation(
            double simulationValue = 0,
            bool simulationState = false)
        {
            m_scope.EnsureMutable();
            ISystemContext context = m_scope.Context;
            Signal.AddActualValue(context, v => v.WrappedValue = Variant.From(m_value));
            Signal.AddSimulationValue(
                context,
                v => v.WrappedValue = Variant.From(simulationValue));
            Signal.AddSimulationState(context, v => v.Value = simulationState);
            m_simulationValue = simulationValue;
            m_simulating = simulationState;
            m_scope.RecordFacet(MachineryFacet.ProcessValuesSimulation);
            UpdateReading();
            Signal.ClearChangeMasks(context, includeChildren: true);
            m_scope.PostRegistrationActions.Add(EvaluateAlarmsAsync);
            return this;
        }

        public IProcessValueBuilder WithEngineeringUnits(
            EUInformation engineeringUnits,
            Opc.Ua.Range? euRange = null)
        {
            m_scope.EnsureMutable();
            Signal.AddEngineeringUnits(m_scope.Context, v => v.Value = engineeringUnits);
            if (euRange != null)
            {
                Signal.AddEURange(m_scope.Context, v => v.Value = euRange);
            }
            return this;
        }

        public IProcessValueBuilder WithLimits(
            double? lowLow = null,
            double? low = null,
            double? high = null,
            double? highHigh = null)
        {
            m_scope.EnsureMutable();
            m_lowLow = lowLow ?? m_lowLow;
            m_low = low ?? m_low;
            m_high = high ?? m_high;
            m_highHigh = highHigh ?? m_highHigh;
            m_scope.RecordFacet(MachineryFacet.ProcessValueLimits);
            if (lowLow.HasValue)
            {
                Signal.AddLowLowLimit(
                    m_scope.Context,
                    v => v.WrappedValue = Variant.From(lowLow.Value));
            }
            if (low.HasValue)
            {
                Signal.AddLowLimit(
                    m_scope.Context,
                    v => v.WrappedValue = Variant.From(low.Value));
            }
            if (high.HasValue)
            {
                Signal.AddHighLimit(
                    m_scope.Context,
                    v => v.WrappedValue = Variant.From(high.Value));
            }
            if (highHigh.HasValue)
            {
                Signal.AddHighHighLimit(
                    m_scope.Context,
                    v => v.WrappedValue = Variant.From(highHigh.Value));
            }
            return this;
        }

        public IProcessValueBuilder WithSetpoint(double setpoint)
        {
            m_scope.EnsureMutable();
            State.AddProcessValueSetpoint(
                m_scope.Context,
                v =>
                {
                    v.WrappedValue = Variant.From(setpoint);
                    v.Timestamp = m_timeProvider.GetUtcNow().UtcDateTime;
                });
            m_setpoint = setpoint;
            m_scope.RecordFacet(MachineryFacet.ProcessValueSetpoint);
            return this;
        }

        public IProcessValueBuilder WithDeviationLimits(
            double? lowLow = null,
            double? low = null,
            double? high = null,
            double? highHigh = null,
            bool? autoAdjustment = null,
            ushort? sensitivity = null)
        {
            m_scope.EnsureMutable();
            ProcessValueSetpointVariableState setpoint = State.ProcessValueSetpoint ??
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "Deviations are declared on the setpoint, so WithSetpoint must be " +
                    "called before WithDeviationLimits.");

            m_lowLowDeviation = lowLow ?? m_lowLowDeviation;
            m_lowDeviation = low ?? m_lowDeviation;
            m_highDeviation = high ?? m_highDeviation;
            m_highHighDeviation = highHigh ?? m_highHighDeviation;

            if (lowLow.HasValue)
            {
                setpoint.AddLowLowDeviation(
                    m_scope.Context,
                    v => v.WrappedValue = Variant.From(lowLow.Value));
            }
            if (low.HasValue)
            {
                setpoint.AddLowDeviation(
                    m_scope.Context,
                    v => v.WrappedValue = Variant.From(low.Value));
            }
            if (high.HasValue)
            {
                setpoint.AddHighDeviation(
                    m_scope.Context,
                    v => v.WrappedValue = Variant.From(high.Value));
            }
            if (highHigh.HasValue)
            {
                setpoint.AddHighHighDeviation(
                    m_scope.Context,
                    v => v.WrappedValue = Variant.From(highHigh.Value));
            }
            if (autoAdjustment.HasValue)
            {
                setpoint.AddAutoDeviationAdjustment(
                    m_scope.Context,
                    v => v.Value = autoAdjustment.Value);
                m_scope.RecordFacet(MachineryFacet.ProcessValueDeviationAutoAdjustment);
            }
            if (sensitivity.HasValue)
            {
                setpoint.AddDeviationSensitivity(
                    m_scope.Context,
                    v => v.Value = sensitivity.Value);
                m_scope.RecordFacet(MachineryFacet.ProcessValueDeviationSensitivity);
            }
            if (lowLow.HasValue || low.HasValue || high.HasValue || highHigh.HasValue)
            {
                m_scope.RecordFacet(MachineryFacet.ProcessValueDeviationBase);
            }
            return this;
        }

        public IProcessValueBuilder WithLimitAlarm(
            double? lowLow = null,
            double? low = null,
            double? high = null,
            double? highHigh = null,
            Action<ExclusiveLimitAlarmState>? configure = null)
        {
            m_scope.EnsureMutable();
            State.AddLimitAlarm(m_scope.Context);
            m_limitAlarm = new MachineryProcessValueAlarm(
                m_scope,
                State,
                Signal,
                State.LimitAlarm!,
                deviation: false,
                m_timeProvider);
            m_scope.RegisteredResources.Add(m_limitAlarm);

            // The limits are already on the signal; mirroring them onto the
            // alarm is what makes it fire, and is the only place OPC 10000-9
            // looks for them.
            m_limitAlarm.SetLimits(
                lowLow ?? m_lowLow,
                low ?? m_low,
                high ?? m_high,
                highHigh ?? m_highHigh);
            EnsureNotifier();
            configure?.Invoke(State.LimitAlarm!);
            m_scope.RecordFacet(MachineryFacet.ProcessValueLimitAlarm);
            return this;
        }

        public IProcessValueBuilder WithDeviationAlarm(
            double? lowLow = null,
            double? low = null,
            double? high = null,
            double? highHigh = null,
            Action<ExclusiveDeviationAlarmState>? configure = null)
        {
            m_scope.EnsureMutable();
            if (State.ProcessValueSetpoint == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "A deviation alarm measures against the setpoint, so " +
                    "WithSetpoint must be called before WithDeviationAlarm.");
            }
            State.AddDeviationAlarm(m_scope.Context);
            m_deviationAlarm = new MachineryProcessValueAlarm(
                m_scope,
                State,
                Signal,
                State.DeviationAlarm!,
                deviation: true,
                m_timeProvider);
            m_scope.RegisteredResources.Add(m_deviationAlarm);
            m_deviationAlarm.SetLimits(
                lowLow ?? m_lowLowDeviation,
                low ?? m_lowDeviation,
                high ?? m_highDeviation,
                highHigh ?? m_highHighDeviation);
            m_deviationAlarm.SetSetpointNode(State.ProcessValueSetpoint);
            EnsureNotifier();
            configure?.Invoke(State.DeviationAlarm!);
            m_scope.RecordFacet(MachineryFacet.ProcessValueDeviationAlarm);
            return this;
        }

        public IProcessValueBuilder WithPercentageValue()
        {
            m_scope.EnsureMutable();
            Signal.AddPercentageValue(m_scope.Context);
            m_scope.RecordFacet(MachineryFacet.ProcessValuePercentage);
            UpdatePercentage();
            return this;
        }

        public IProcessValueBuilder WithValue(double value)
        {
            m_scope.EnsureMutable();
            m_value = value;
            m_reading = new DataValue(
                Variant.From(value),
                Signal.StatusCode,
                m_timeProvider.GetUtcNow().UtcDateTime);
            Signal.WrappedValue = Variant.From(Reported);
            Signal.Timestamp = m_reading.SourceTimestamp;
            UpdatePercentage();
            return this;
        }

        public IProcessValueBuilder Bind(out IProcessValueHandle handle)
        {
            handle = this;
            return this;
        }

        public IProcessValueBuilder WithStatus(ushort status = 0, ushort alarmSuppression = 0)
        {
            m_scope.EnsureMutable();
            State.AddStatus(m_scope.Context, v => v.Value = status);
            State.AddAlarmSuppression(m_scope.Context, v => v.Value = alarmSuppression);
            m_scope.RecordFacet(MachineryFacet.ProcessValueStatus);
            return this;
        }

        public IProcessValueBuilder WithZeroPointAdjustment(
            Func<ProcessValueState, CancellationToken, ValueTask<StatusCode>> onAdjust)
        {
            if (onAdjust == null)
            {
                throw new ArgumentNullException(nameof(onAdjust));
            }
            m_scope.EnsureMutable();

            State.AddZeroPointAdjustment(m_scope.Context);
            MethodState method = State.ZeroPointAdjustment ??
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The generated ProcessValueType instance is missing " +
                    "ZeroPointAdjustment.");

            // The event is reported on the process value itself, so it has to
            // be a notifier; the root-notifier registration is what makes a
            // subscription on the Server object see it.
            EnsureNotifier();

            method.OnCall = async (callContext, _) =>
            {
                ISystemContext context = callContext.SystemContext;
                CancellationToken ct = callContext.CancellationToken;
                StatusCode status;
                try
                {
                    status = await onAdjust(State, ct).ConfigureAwait(false);
                }
                catch (ServiceResultException ex)
                {
                    status = ex.StatusCode;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // The adjustment may have run partly, and the part asks
                    // for the event on every call; the method call itself
                    // still fails with the exception.
                    RaiseZeroPointAdjustment(context, StatusCodes.BadUnexpectedError);
                    throw;
                }
                RaiseZeroPointAdjustment(context, status);
                return StatusCode.IsBad(status)
                    ? new ServiceResult(status.Code)
                    : ServiceResult.Good;
            };

            m_scope.PostRegistrationActions.Add(BindZeroPointAdjustmentAsync);
            m_scope.RecordFacet(MachineryFacet.ZeroPointAdjustment);
            return this;
        }

        private async ValueTask BindZeroPointAdjustmentAsync(CancellationToken cancellationToken)
        {
            if (m_scope.BuildContext.Manager is not AsyncCustomNodeManager manager)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "OPC 40001-2 zero-point adjustment requires an asynchronous custom " +
                    "node manager.");
            }
            m_zeroPointEventTypeId = await MachineryConcreteEventTypes.EnsureAsync(
                manager,
                m_scope.BuildContext.InstanceNamespaceIndex,
                NodeId.Create(
                    Opc.Ua.Machinery.ProcessValues.ObjectTypes.ZeroPointAdjustmentEventType,
                    Opc.Ua.Machinery.ProcessValues.Namespaces.MachineryProcessValues,
                    m_scope.Context.NamespaceUris),
                MachineryConcreteEventTypes.ZeroPointAdjustmentEventInstanceType,
                cancellationToken).ConfigureAwait(false);
        }

        private void RaiseZeroPointAdjustment(ISystemContext context, StatusCode status)
        {
            if (m_zeroPointEventTypeId.IsNull)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "The concrete ZeroPointAdjustmentEventType subtype has not been " +
                    "registered; OPC UA forbids reporting an event with an abstract " +
                    "type definition.");
            }
            ZeroPointAdjustmentEventState eventState =
                context.CreateInstanceOfZeroPointAdjustmentEventType(State, default);
            eventState.Initialize(
                context,
                State,
                StatusCode.IsBad(status) ? EventSeverity.High : EventSeverity.Medium,
                new LocalizedText(
                    $"Zero-point adjustment of '{State.BrowseName.Name}' completed."));
            eventState.ZeroPointAdjustmentResult!.Value = status;
            eventState.TypeDefinitionId = m_zeroPointEventTypeId;
            eventState.EventType!.Value = m_zeroPointEventTypeId;
            State.ReportEvent(context, eventState);
        }

        NodeId IProcessValueHandle.NodeId => State.NodeId;

        double IProcessValueHandle.Value => m_value;

        double? IProcessValueHandle.Setpoint => m_setpoint;

        public ValueTask SetValueAsync(
            double value,
            CancellationToken cancellationToken = default)
        {
            var reading = new DataValue(
                Variant.From(value),
                StatusCodes.Good,
                m_timeProvider.GetUtcNow().UtcDateTime);
            return SetValueAsync(reading, cancellationToken);
        }

        /// <summary>
        /// Publishes the original numeric sample after validating it without changing prior state.
        /// </summary>
        internal ValueTask SetValueAsync(in DataValue value, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.IsNull)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidArgument,
                    "A process-value sample must be initialized.");
            }
            double? numericValue = null;
            if (TryGetNumericReading(value.WrappedValue, out double number))
            {
                numericValue = number;
            }
            else if (!value.WrappedValue.IsNull || !StatusCode.IsBad(value.StatusCode))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTypeMismatch,
                    "A process-value sample requires a numeric scalar, or a null value with bad quality.");
            }
            return SetValueAsync(value, numericValue, cancellationToken);
        }

        private ValueTask SetValueAsync(DataValue value, double? numericValue, CancellationToken cancellationToken)
        {
            return WriteAsync(
                () =>
                {
                    m_value = numericValue ?? m_value;
                    m_reading = value;
                    UpdateReading();
                },
                Signal,
                cancellationToken);
        }

        public ValueTask SetSetpointAsync(
            double setpoint,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (State.ProcessValueSetpoint == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNotSupported,
                    "The process value '{0}' publishes no setpoint.",
                    State.BrowseName);
            }
            return WriteAsync(
                () =>
                {
                    m_setpoint = setpoint;
                    State.ProcessValueSetpoint.WrappedValue = Variant.From(setpoint);
                    State.ProcessValueSetpoint.Timestamp = m_timeProvider.GetUtcNow().UtcDateTime;
                },
                State.ProcessValueSetpoint,
                cancellationToken);
        }

        public ValueTask SetStatusAsync(
            ushort status,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (State.Status == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNotSupported,
                    "The process value '{0}' publishes no status.",
                    State.BrowseName);
            }
            State.Status.Value = status;
            State.Status.ClearChangeMasks(m_scope.Context, includeChildren: false);
            return default;
        }

        public ValueTask SetSimulationAsync(
            bool simulationState,
            double? simulationValue = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Signal.SimulationState == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNotSupported,
                    "The process value '{0}' publishes no simulation members.",
                    State.BrowseName);
            }
            return WriteAsync(
                () =>
                {
                    if (simulationValue.HasValue)
                    {
                        m_simulationValue = simulationValue.Value;
                        Signal.SimulationValue!.WrappedValue = Variant.From(m_simulationValue);
                    }
                    m_simulating = simulationState;
                    Signal.SimulationState.Value = simulationState;
                    UpdateReading();
                },
                Signal,
                cancellationToken);
        }

        /// <summary>
        /// Changes values, notifies their handlers and evaluates the alarms with them once the monitored items have
        /// them. Another write waits until
        /// the handlers and the evaluation ran, so clients get every value. A handler can write too: the values it
        /// sets are notified at once, but the alarms are evaluated with them after the handlers of this write ran.
        /// So the clients have a value before its event, and the events have the order of the writes. Only a write
        /// of the variable whose handlers run waits until all of them got its value. The handler that writes it does
        /// not wait for that, and the caller of the first write gets the exceptions of its handlers. The alarms are
        /// not evaluated with a value whose handlers failed: the clients may not have it.
        /// </summary>
        /// <remarks>
        /// The values are published, so nothing cancels their evaluation: the token only ends the wait for the
        /// earlier writes and for the delivery of the events. An event sink can write, too. Its write does not wait
        /// for its own events, because they are delivered after the event the sink handles.
        /// </remarks>
        /// <param name="change">Changes the values without notifying anybody.</param>
        /// <param name="changed">The variable to notify, or null.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private async ValueTask WriteAsync(
            Action change, BaseVariableState? changed, CancellationToken cancellationToken)
        {
            Publication? outer;
            SemaphoreSlim gate;
            while (true)
            {
                outer = m_publication.Value;
                while (outer is { IsEnded: true })
                {
                    outer = outer.Outer;
                }
                gate = outer?.Gate ?? m_writeGate;
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (outer is not { IsEnded: true })
                {
                    break;
                }
                // The handler that began this write ended without waiting for it.
                gate.Release();
            }

            Task delivery;
            ExceptionDispatchInfo? failure;
            try
            {
                // The gate keeps each outer publication from ending.
                for (Publication? running = outer; running != null; running = running.Outer)
                {
                    if (ReferenceEquals(running.Changed, changed))
                    {
                        running.Deferred.Enqueue(change);
                        return;
                    }
                }

                failure = await PublishAsync(change, changed, outer).ConfigureAwait(false);

                // The write whose handler wrote this value evaluates it: its own value has not reached the clients.
                delivery = outer == null ? StartEvaluations() : Task.CompletedTask;
            }
            finally
            {
                gate.Release();
            }
            try
            {
                await delivery.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // The failure of the write matters more than that of an event.
                failure?.Throw();
            }
        }

        /// <summary>
        /// Changes values and notifies their handlers, and then does the same for each value these handlers wrote
        /// to the same variable. The caller holds the gate.
        /// </summary>
        /// <param name="change">Changes the values without notifying anybody.</param>
        /// <param name="changed">The variable to notify, or null.</param>
        /// <param name="outer">The notification whose handler writes, or null.</param>
        /// <returns>The first failure of a handler, or null.</returns>
        private async ValueTask<ExceptionDispatchInfo?> PublishAsync(
            Action change, BaseVariableState? changed, Publication? outer)
        {
            var changes = new Queue<Action>();
            changes.Enqueue(change);
            ExceptionDispatchInfo? failure = null;
            while (changes.Count > 0)
            {
                changes.Dequeue()();
                if (changed != null)
                {
                    m_unpublished.Remove(changed);
                }
                int first = m_evaluations.Count;
                if (CaptureEvaluation(
                    limit: changed == null || !ReferenceEquals(changed, State.ProcessValueSetpoint)) is { } evaluation)
                {
                    m_evaluations.Add(evaluation);
                }
                if (changed == null)
                {
                    break;
                }

                var publication = new Publication(outer, changed, changes);
                m_publication.Value = publication;
                var delivery = new ValueDelivery(m_scope.Context);
                changed.AddValueObserver(delivery);
                try
                {
                    await changed.ClearChangeMasksAsync(
                        m_scope.Context, includeChildren: ReferenceEquals(changed, Signal), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A handler can already have written the next value and relies on it.
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                    m_unpublished.Add(changed);
                }
                finally
                {
                    changed.RemoveValueObserver(delivery);
                }
                await delivery.WaitAsync().ConfigureAwait(false);

                // Waits for a write of a handler that did not wait for it.
                await publication.Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                publication.IsEnded = true;
                publication.Gate.Release();
                if (m_unpublished.Contains(changed))
                {
                    // Also those of the values the handlers wrote: they contain this one.
                    m_evaluations.RemoveRange(first, m_evaluations.Count - first);
                }
            }
            return failure;
        }

        /// <summary>
        /// Sets the reading a client sees and the values derived from it without notifying anybody.
        /// </summary>
        /// <remarks>
        /// The reported value is the simulated one while OPC 30081 simulation
        /// is active and the measured one otherwise; <c>ActualValue</c>, when
        /// present, always carries the measured one.
        /// </remarks>
        private void UpdateReading()
        {
            DataValue reading = m_reading;
            if (Signal.ActualValue != null)
            {
                Signal.ActualValue.WrappedValue = reading.WrappedValue;
                Signal.ActualValue.StatusCode = reading.StatusCode;
                Signal.ActualValue.Timestamp = reading.SourceTimestamp;
            }

            Signal.WrappedValue = m_simulating ? Variant.From(m_simulationValue) : reading.WrappedValue;
            Signal.StatusCode = reading.StatusCode;
            Signal.Timestamp = m_simulating ? m_timeProvider.GetUtcNow().UtcDateTime : reading.SourceTimestamp;
            UpdatePercentage();
        }

        /// <summary>
        /// Compares the published reading with the limits of the alarms.
        /// </summary>
        private ValueTask EvaluateAlarmsAsync(CancellationToken cancellationToken)
        {
            return WriteAsync(static () => { }, changed: null, cancellationToken);
        }

        /// <summary>
        /// Captures what the alarms compare with their limits. They keep their state while the reading is not usable
        /// or its publication failed.
        /// </summary>
        /// <param name="limit">Whether the reading changed; otherwise only the deviation did.</param>
        private Evaluation? CaptureEvaluation(bool limit)
        {
            if (Signal.WrappedValue.IsNull || StatusCode.IsBad(Signal.StatusCode) || m_unpublished.Contains(Signal))
            {
                return null;
            }
            double reported = Reported;
            BaseVariableState? setpoint = State.ProcessValueSetpoint;
            double? deviation = setpoint != null && m_unpublished.Contains(setpoint) ? null : reported - m_setpoint;

            // A value that is not a number is not comparable: the alarms keep their state.
            return new Evaluation(
                limit && !double.IsNaN(reported) ? reported : null,
                deviation is { } number && !double.IsNaN(number) ? deviation : null,
                limit ? Signal.Timestamp : setpoint!.Timestamp); // the setpoint was written
        }

        /// <summary>
        /// Starts the captured evaluations. The caller holds the write gate, so the alarms see the writes in their
        /// order, and awaits the delivery of the events after releasing it.
        /// </summary>
        /// <returns>
        /// The delivery of the events. It is completed for a write of an event sink, whose event would wait for it.
        /// </returns>
        private Task StartEvaluations()
        {
            Delivery? outer = m_delivery.Value;
            while (outer is { Task.IsCompleted: true })
            {
                outer = outer.Outer;
            }
            var delivery = new Delivery(outer);
            m_delivery.Value = delivery;
            var deliveries = new List<Task>();
            try
            {
                foreach (Evaluation evaluation in m_evaluations)
                {
                    if (m_limitAlarm != null && evaluation.Reading is { } reading)
                    {
                        deliveries.Add(m_limitAlarm.EvaluateAsync(
                            reading, evaluation.Time, CancellationToken.None).AsTask());
                    }
                    if (m_deviationAlarm != null && evaluation.Deviation is { } deviation)
                    {
                        deliveries.Add(m_deviationAlarm.EvaluateAsync(
                            deviation, evaluation.Time, CancellationToken.None).AsTask());
                    }
                }
            }
            finally
            {
                m_evaluations.Clear();
                delivery.Task = Task.WhenAll(deliveries);
                m_delivery.Value = outer;
            }
            return outer == null ? delivery.Task! : Task.CompletedTask;
        }

        /// <summary>
        /// The reading a client sees: the simulated one while OPC 30081
        /// simulation is active, the measured one otherwise.
        /// </summary>
        private double Reported => m_simulating ? m_simulationValue : m_value;

        /// <summary>
        /// Keeps <c>PercentageValue</c> in step with the reading. OPC 40001-2
        /// defines it against the instrument range, so it is only meaningful
        /// once <c>EURange</c> is published.
        /// </summary>
        private void UpdatePercentage()
        {
            if (Signal.PercentageValue == null)
            {
                return;
            }
            Signal.PercentageValue.StatusCode = Signal.StatusCode;
            Signal.PercentageValue.Timestamp = Signal.Timestamp;
            if (Signal.WrappedValue.IsNull || StatusCode.IsBad(Signal.StatusCode))
            {
                Signal.PercentageValue.WrappedValue = Variant.Null;
                return;
            }
            if (Signal.EURange?.Value is not Opc.Ua.Range range || range.High <= range.Low)
            {
                return;
            }
            double percentage = (Reported - range.Low) / (range.High - range.Low) * 100.0;
            Signal.PercentageValue.WrappedValue = Variant.From(percentage);
        }

        /// <summary>
        /// Converts numeric scalars for calculations while leaving the published Variant unchanged.
        /// </summary>
        private static bool TryGetNumericReading(in Variant value, out double numericValue)
        {
            if (value.TypeInfo.ValueRank == ValueRanks.Scalar &&
                value.TypeInfo.BuiltInType is >= BuiltInType.SByte and <= BuiltInType.Double)
            {
                return value.ConvertToDouble().TryGetValue(out numericValue);
            }
            numericValue = default;
            return false;
        }

        /// <summary>
        /// An alarm is only observable through a notifier, and only reaches a
        /// client subscribing on the <c>Server</c> object through a root
        /// notifier registration.
        /// </summary>
        private void EnsureNotifier()
        {
            State.EventNotifier = EventNotifiers.SubscribeToEvents;
            if (m_notifierRegistered)
            {
                return;
            }
            m_notifierRegistered = true;

            // Before the first evaluation of the alarms, whatever the order of the builder calls: clients would
            // not get its events.
            m_scope.PostRegistrationActions.Insert(0, _ =>
            {
                m_scope.BuildContext.Nodes.NodeManager.AddRootNotifier(State);
                return default;
            });
        }

        /// <summary>
        /// The notification of the handlers of one write.
        /// </summary>
        /// <param name="outer">The notification whose handler writes, or null.</param>
        /// <param name="changed">The variable whose handlers run.</param>
        /// <param name="deferred">The changes of the same variable that wait for the end of the notification.</param>
        private sealed class Publication(
            Publication? outer, BaseVariableState changed, Queue<Action> deferred)
        {
            public Publication? Outer { get; } = outer;

            /// <summary>The variable whose handlers run. Its value must not change before they got it.</summary>
            public BaseVariableState Changed { get; } = changed;

            /// <summary>The changes the handlers make to the same variable. Used while the gate is held.</summary>
            public Queue<Action> Deferred { get; } = deferred;

            /// <summary>Serializes the writes of the handlers.</summary>
            public SemaphoreSlim Gate { get; } = new(1, 1);

            /// <summary>Whether the handlers ran. Set while the gate is held.</summary>
            public bool IsEnded { get; set; }
        }

        /// <summary>
        /// The delivery of the events of one write.
        /// </summary>
        /// <param name="outer">The delivery whose event sink writes, or null.</param>
        private sealed class Delivery(Delivery? outer)
        {
            public Delivery? Outer { get; } = outer;

            /// <summary>The deliveries; null until all of them started.</summary>
            public Task? Task { get; set; }
        }

        /// <summary>
        /// Leads from the delivery of an event to the writes of its sinks, which carry no token of the write.
        /// </summary>
        private readonly AsyncLocal<Delivery?> m_delivery = new();

        /// <summary>
        /// Serializes the writes, except those of the handlers of a write. A handler must not wait for a write
        /// that another flow of execution began.
        /// </summary>
        private readonly SemaphoreSlim m_writeGate = new(1, 1);

        /// <summary>
        /// Leads from a write to the writes of its handlers; the node handlers carry no token of the write.
        /// </summary>
        private readonly AsyncLocal<Publication?> m_publication = new();

        /// <summary>
        /// The readings and deviations the alarms are evaluated with after the handlers of the write ran.
        /// </summary>
        private readonly List<Evaluation> m_evaluations = [];

        /// <summary>
        /// The variables whose last value did not reach all handlers. Used while the write gate is held.
        /// </summary>
        private readonly HashSet<BaseVariableState> m_unpublished = [];

        /// <summary>
        /// What the alarms compare with their limits.
        /// </summary>
        /// <param name="Reading">The reading, or null if only the setpoint changed.</param>
        /// <param name="Deviation">The deviation of the reading from the setpoint, or null without one.</param>
        /// <param name="Time">The source timestamp of the reading, or the time the setpoint changed.</param>
        private readonly record struct Evaluation(double? Reading, double? Deviation, DateTimeUtc Time);

        private bool m_simulating;
        private double m_simulationValue;
        private readonly MachineryBuildScope m_scope;
        private readonly TimeProvider m_timeProvider;
        private DataValue m_reading;
        private NodeId m_zeroPointEventTypeId = NodeId.Null;
        private MachineryProcessValueAlarm? m_limitAlarm;
        private MachineryProcessValueAlarm? m_deviationAlarm;
        private double m_value;
        private double? m_setpoint;
        private double? m_lowLow;
        private double? m_low;
        private double? m_high;
        private double? m_highHigh;
        private double? m_lowLowDeviation;
        private double? m_lowDeviation;
        private double? m_highDeviation;
        private double? m_highHighDeviation;
        private bool m_notifierRegistered;
    }
}
