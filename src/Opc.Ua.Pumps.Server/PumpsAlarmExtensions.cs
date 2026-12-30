// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Di;
using Opc.Ua.Machinery.Server;
using Opc.Ua.Pumps.Server.Builders;
using Opc.Ua.Server.Alarms;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Pumps.Server
{
    /// <summary>
    /// Attaches standard alarm conditions to explicitly configured pump inputs.
    /// </summary>
    public static class PumpsAlarmExtensions
    {
        /// <summary>
        /// Creates a DI NE107 diagnostic alarm for a Boolean supervision input.
        /// The application explicitly selects the diagnostic category; no category is inferred from a browse name.
        /// Evaluate the returned binding after updating the input.
        /// </summary>
        /// <param name="runtime">The owning pump runtime.</param>
        /// <param name="group">The supervision group containing the input.</param>
        /// <param name="input">The actual Boolean variable, not its containing object.</param>
        /// <param name="browseName">A unique alarm name in the instance namespace.</param>
        /// <param name="category">One of the four non-normal NE107 categories.</param>
        /// <param name="activeValue">The input value indicating an abnormal condition.</param>
        /// <param name="cancellationToken">Cancels creation before publication.</param>
        /// <returns>The condition and its explicit evaluation binding.</returns>
        public static ValueTask<PumpAlarmBinding> AddDiagnosticAlarmAsync(
            this PumpsRuntime runtime,
            IPumpGroupBuilder group,
            BaseVariableState input,
            string browseName,
            DeviceHealthEnumeration category,
            bool activeValue = true,
            CancellationToken cancellationToken = default)
        {
            return runtime.AddDiagnosticAlarmAsync(
                group, input, browseName, category, new PumpAlarmOptions(), activeValue, cancellationToken);
        }

        /// <summary>
        /// Creates a diagnostic with explicit severity and optional standard suppression/shelving support.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="options"/> is <see langword="null"/>;
        /// <paramref name="runtime"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static async ValueTask<PumpAlarmBinding> AddDiagnosticAlarmAsync(
            this PumpsRuntime runtime,
            IPumpGroupBuilder group,
            BaseVariableState input,
            string browseName,
            DeviceHealthEnumeration category,
            PumpAlarmOptions options,
            bool activeValue = true,
            CancellationToken cancellationToken = default)
        {
            if (runtime == null)
            {
                throw new ArgumentNullException(nameof(runtime));
            }
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            options.Validate();
            NodeManagerBuilder builder;
            AlarmConditionState alarm;
            lock (s_registrationGates.GetValue(runtime, static _ => new Lock()))
            {
                Validate(runtime, group, input, browseName, cancellationToken);
                if (!input.WrappedValue.TryGetValue(out bool _))
                {
                    throw new ArgumentException("The supervision input must contain a Boolean value.", nameof(input));
                }
                Func<NodeState, AlarmConditionState> factory = category switch
                {
                    DeviceHealthEnumeration.FAILURE => static parent => new FailureAlarmState(parent),
                    DeviceHealthEnumeration.CHECK_FUNCTION => static parent => new CheckFunctionAlarmState(parent),
                    DeviceHealthEnumeration.OFF_SPEC => static parent => new OffSpecAlarmState(parent),
                    DeviceHealthEnumeration.MAINTENANCE_REQUIRED =>
                        static parent => new MaintenanceRequiredAlarmState(parent),
                    _ => throw new ArgumentOutOfRangeException(nameof(category))
                };
                builder = runtime.Manager.CreateFluentBuilder(runtime.InstanceNamespaceIndex);
                alarm = builder.Node(group.Node.NodeId)
                    .CreateAlarm(new QualifiedName(browseName, runtime.InstanceNamespaceIndex),
                        factory)
                    .MonitorVariable(input)
                    .WithLifecycle(options).Alarm;
                Initialize(runtime, group.Node, input, alarm);
                alarm.SetSeverity(runtime.SystemContext, EventSeverity.Min);
            }
            await builder.SealAsync(CancellationToken.None).ConfigureAwait(false);
            return await RegisterBindingAsync(runtime, input, alarm, activeValue, null, options.ActiveSeverity)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Creates an exclusive limit alarm for a Double measurement input.
        /// Crossings are strict; equality with an outer limit can remain beyond a configured inner limit.
        /// Evaluate the returned binding after updating the input.
        /// </summary>
        /// <param name="runtime">The owning pump runtime.</param>
        /// <param name="group">The measurement group containing the input.</param>
        /// <param name="input">The actual Double measurement variable.</param>
        /// <param name="browseName">A unique alarm name in the instance namespace.</param>
        /// <param name="limits">Explicit, ordered measurement limits.</param>
        /// <param name="cancellationToken">Cancels creation before publication.</param>
        /// <returns>The condition and its explicit evaluation binding.</returns>
        public static ValueTask<PumpAlarmBinding> AddMeasurementAlarmAsync(
            this PumpsRuntime runtime,
            IPumpGroupBuilder group,
            BaseVariableState input,
            string browseName,
            PumpMeasurementLimits limits,
            CancellationToken cancellationToken = default)
        {
            return runtime.AddMeasurementAlarmAsync(
                group, input, browseName, limits, new PumpAlarmOptions(), cancellationToken);
        }

        /// <summary>
        /// Creates an exclusive limit condition with explicit severity and optional standard lifecycle support.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="options"/> is <see langword="null"/>;
        /// <paramref name="runtime"/> compares equal to <see langword="null"/>.
        /// </exception>
        public static async ValueTask<PumpAlarmBinding> AddMeasurementAlarmAsync(
            this PumpsRuntime runtime,
            IPumpGroupBuilder group,
            BaseVariableState input,
            string browseName,
            PumpMeasurementLimits limits,
            PumpAlarmOptions options,
            CancellationToken cancellationToken = default)
        {
            if (runtime == null)
            {
                throw new ArgumentNullException(nameof(runtime));
            }
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            options.Validate();
            NodeManagerBuilder builder;
            ExclusiveLimitAlarmState alarm;
            lock (s_registrationGates.GetValue(runtime, static _ => new Lock()))
            {
                Validate(runtime, group, input, browseName, cancellationToken);
                if (limits == null)
                {
                    throw new ArgumentNullException(nameof(limits));
                }
                limits.Validate();
                if (!input.WrappedValue.TryGetValue(out double _))
                {
                    throw new ArgumentException("The measurement input must contain a Double value.", nameof(input));
                }
                builder = runtime.Manager.CreateFluentBuilder(runtime.InstanceNamespaceIndex);
                alarm = builder.Node(group.Node.NodeId)
                    .CreateAlarm(new QualifiedName(browseName, runtime.InstanceNamespaceIndex),
                        static parent => new ExclusiveLimitAlarmState(parent))
                    .WithLimits(limits.HighHigh, limits.High, limits.Low, limits.LowLow)
                    .MonitorVariable(input)
                    .WithLifecycle(options).Alarm;
                Initialize(runtime, group.Node, input, alarm);
                alarm.SetSeverity(runtime.SystemContext, EventSeverity.Min);
                uint[] measurementTypes =
                [
                    ObjectTypes.MeasurementsType,
                    ObjectTypes.DriveMeasurementsType,
                    ObjectTypes.InletConnectionMeasurementsType,
                    ObjectTypes.OutletConnectionMeasurementsType
                ];
                foreach (uint identifier in measurementTypes)
                {
                    NodeId typeId = PumpsModel.TypeNodeId(identifier, runtime.SystemContext.NamespaceUris);
                    if (runtime.Manager.FindPredefinedNode(typeId) is not NodeState type)
                    {
                        throw new InvalidOperationException("The Pumps measurement type model is not loaded.");
                    }
                    AddGeneratesEvent(type, alarm.TypeDefinitionId);
                }
            }
            await builder.SealAsync(CancellationToken.None).ConfigureAwait(false);
            return await RegisterBindingAsync(runtime, input, alarm, true, alarm, options.ActiveSeverity)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Gives the binding the node manager's lifetime and releases it if registration fails.
        /// </summary>
        private static async ValueTask<PumpAlarmBinding> RegisterBindingAsync(
            PumpsRuntime runtime,
            BaseVariableState input,
            AlarmConditionState alarm,
            bool activeValue,
            LimitAlarmState? limits,
            EventSeverity activeSeverity)
        {
            var binding = new PumpAlarmBinding(runtime.SystemContext, input, alarm, activeValue, limits, activeSeverity);
            try
            {
                runtime.Manager.RegisterMachineryResource(binding);
                return binding;
            }
            catch
            {
                await binding.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Adds the selected optional capabilities to the condition.
        /// </summary>
        /// <typeparam name="TAlarm">The concrete standard alarm condition type.</typeparam>
        private static IAlarmBuilder<TAlarm> WithLifecycle<TAlarm>(
            this IAlarmBuilder<TAlarm> builder, PumpAlarmOptions options)
            where TAlarm : AlarmConditionState
        {
            if (options.Suppression)
            {
                builder.WithSuppression();
            }
            if (options.Shelving)
            {
                builder.WithShelving(options.MaximumShelvingTime);
            }
            return builder;
        }

        /// <summary>
        /// Rejects foreign inputs and duplicate names before changing the address space.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="group"/> compares equal to <see langword="null"/>;
        /// <paramref name="input"/> compares equal to <see langword="null"/>;
        /// <paramref name="runtime"/> compares equal to <see langword="null"/>.
        /// </exception>
        private static void Validate(
            PumpsRuntime runtime,
            IPumpGroupBuilder group,
            BaseVariableState input,
            string browseName,
            CancellationToken cancellationToken)
        {
            if (runtime == null)
            {
                throw new ArgumentNullException(nameof(runtime));
            }
            if (group == null)
            {
                throw new ArgumentNullException(nameof(group));
            }
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }
            if (string.IsNullOrWhiteSpace(browseName))
            {
                throw new ArgumentException("An alarm name is required.", nameof(browseName));
            }
            cancellationToken.ThrowIfCancellationRequested();
            NodeState? ancestor = input.Parent;
            while (ancestor != null && !ReferenceEquals(ancestor, group.Node))
            {
                ancestor = (ancestor as BaseInstanceState)?.Parent;
            }
            if (ancestor == null || !ReferenceEquals(runtime.Manager.FindPredefinedNode(input.NodeId), input))
            {
                throw new ArgumentException("The input must belong to this runtime and group.", nameof(input));
            }
            while (ancestor != null && ancestor is not PumpState)
            {
                ancestor = (ancestor as BaseInstanceState)?.Parent;
            }
            if (ancestor is not PumpState pump || runtime.Pump(pump.NodeId) == null)
            {
                throw new ArgumentException("The group must belong to a registered pump.", nameof(group));
            }
            var children = new List<BaseInstanceState>();
            group.Node.GetChildren(runtime.SystemContext, children);
            var name = new QualifiedName(browseName, runtime.InstanceNamespaceIndex);
            if (children.Exists(child => child.BrowseName == name))
            {
                throw new ArgumentException("The alarm name is already in use.", nameof(browseName));
            }
        }

        /// <summary>
        /// Establishes standard lifecycle state and advertises the concrete event type.
        /// </summary>
        private static void Initialize(
            PumpsRuntime runtime,
            NodeState source,
            BaseVariableState input,
            AlarmConditionState alarm)
        {
            alarm.AutoReportStateChanges = true;
            alarm.SetActiveState(runtime.SystemContext, false);
            alarm.SetAcknowledgedState(runtime.SystemContext, true);
            if (alarm.SupportsConfirm())
            {
                alarm.SetConfirmedState(runtime.SystemContext, true);
            }
            alarm.EventType!.Value = alarm.TypeDefinitionId;
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            alarm.Quality!.Value = StatusCodes.Good;
            AddGeneratesEvent(source, alarm.TypeDefinitionId);
            AddGeneratesEvent(input, alarm.TypeDefinitionId);
            if (source is BaseInstanceState instance &&
                runtime.Manager.FindPredefinedNode(instance.TypeDefinitionId) is NodeState type)
            {
                AddGeneratesEvent(type, alarm.TypeDefinitionId);
            }
        }

        /// <summary>
        /// Adds one idempotent event-type declaration.
        /// </summary>
        private static void AddGeneratesEvent(NodeState source, NodeId eventType)
        {
            if (!source.ReferenceExists(Opc.Ua.Types.ReferenceTypeIds.GeneratesEvent, false, eventType))
            {
                source.AddReference(Opc.Ua.Types.ReferenceTypeIds.GeneratesEvent, false, eventType);
            }
        }

        /// <summary>Serializes registration per runtime without retaining disposed owners.</summary>
        private static readonly ConditionalWeakTable<PumpsRuntime, Lock> s_registrationGates = new();
    }

    /// <summary>
    /// Application-selected alarm severity and optional standard lifecycle capabilities.
    /// </summary>
    public sealed record PumpAlarmOptions
    {
        /// <summary>
        /// Gets the severity of an active diagnostic or exceeded limit.
        /// </summary>
        public EventSeverity ActiveSeverity { get; init; } = EventSeverity.High;

        /// <summary>
        /// Gets whether standard suppression and unsuppression methods are exposed.
        /// </summary>
        public bool Suppression { get; init; }

        /// <summary>
        /// Gets whether standard one-shot, timed shelving and unshelving methods are exposed.
        /// </summary>
        public bool Shelving { get; init; }

        /// <summary>
        /// Gets the explicit positive shelving-time limit required when shelving is enabled.
        /// </summary>
        public TimeSpan MaximumShelvingTime { get; init; }

        /// <summary>
        /// Rejects invalid lifecycle options before creating any condition.
        /// </summary>
        internal void Validate()
        {
            if (ActiveSeverity is < EventSeverity.Min or > EventSeverity.Max)
            {
                throw new ArgumentOutOfRangeException(nameof(ActiveSeverity));
            }
            if (Shelving && MaximumShelvingTime <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(MaximumShelvingTime));
            }
        }
    }

    /// <summary>
    /// Explicit measurement thresholds. NaN omits a threshold; configured thresholds must be strictly increasing.
    /// </summary>
    public sealed record PumpMeasurementLimits
    {
        /// <summary>
        /// Gets the optional low-low threshold.
        /// </summary>
        public double LowLow { get; init; } = double.NaN;

        /// <summary>
        /// Gets the optional low threshold.
        /// </summary>
        public double Low { get; init; } = double.NaN;

        /// <summary>
        /// Gets the optional high threshold.
        /// </summary>
        public double High { get; init; } = double.NaN;

        /// <summary>
        /// Gets the optional high-high threshold.
        /// </summary>
        public double HighHigh { get; init; } = double.NaN;

        /// <summary>
        /// Validates the configured thresholds.
        /// </summary>
        internal void Validate()
        {
            double previous = double.NegativeInfinity;
            bool any = false;
            foreach (double value in new[] { LowLow, Low, High, HighHigh })
            {
                if (double.IsNaN(value))
                {
                    continue;
                }
                if (double.IsInfinity(value) || value <= previous)
                {
                    throw new ArgumentException("Configured limits must be finite and strictly increasing.");
                }
                previous = value;
                any = true;
            }
            if (!any)
            {
                throw new ArgumentException("At least one measurement limit is required.");
            }
        }
    }

    /// <summary>
    /// Evaluates a pump input while delegating acknowledgement, enable/disable, retain and refresh to ConditionState.
    /// </summary>
    public sealed class PumpAlarmBinding : IAsyncDisposable
    {
        /// <summary>
        /// Creates an evaluation binding for an initialized condition.
        /// </summary>
        internal PumpAlarmBinding(
            ISystemContext context,
            BaseVariableState input,
            AlarmConditionState alarm,
            bool activeValue,
            LimitAlarmState? limits,
            EventSeverity activeSeverity)
        {
            m_reporter = new AlarmConditionReporter(
                context, alarm, new AlarmReporterOptions { ReportInitialState = true });
            Input = input;
            Alarm = alarm;
            m_activeValue = activeValue;
            m_limits = limits;
            m_activeSeverity = activeSeverity;
        }

        /// <summary>
        /// Gets the registered standard condition, including its client-callable lifecycle methods.
        /// </summary>
        public AlarmConditionState Alarm { get; }

        /// <summary>
        /// Gets the actual input variable also exposed by the condition's InputNode.
        /// </summary>
        public BaseVariableState Input { get; }

        /// <summary>
        /// Evaluates the current input and reports only changed condition state.
        /// Bad-quality or non-finite readings update Quality without fabricating a normal measurement.
        /// This method does not overwrite input values or enable a condition disabled by a client.
        /// </summary>
        /// <param name="cancellationToken">Cancels before evaluating.</param>
        public ValueTask EvaluateAsync(CancellationToken cancellationToken = default)
        {
            return m_reporter.EvaluateAsync(Evaluate, cancellationToken);
        }

        /// <summary>
        /// Stops new evaluations and drains admitted evaluations, including event reports.
        /// The node manager calls this automatically. Notification sinks must not await disposal of their binding.
        /// </summary>
        public ValueTask DisposeAsync()
        {
            return m_reporter.DisposeAsync();
        }

        /// <summary>
        /// Derives the condition state from the input, keeping the current state for an unusable reading.
        /// </summary>
        private AlarmTransition Evaluate(LimitAlarmStates current)
        {
            LimitAlarmStates state = current;
            StatusCode quality = Input.StatusCode;
            if (StatusCode.IsGood(quality))
            {
                if (m_limits == null)
                {
                    if (!Input.WrappedValue.TryGetValue(out bool value))
                    {
                        quality = StatusCodes.BadTypeMismatch;
                    }
                    else
                    {
                        state = value == m_activeValue ? LimitAlarmStates.High : LimitAlarmStates.Inactive;
                    }
                }
                else if (!Input.WrappedValue.TryGetValue(out double value))
                {
                    quality = StatusCodes.BadTypeMismatch;
                }
                else if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    quality = StatusCodes.BadOutOfRange;
                }
                else
                {
                    state = AlarmLimitEvaluator.GetState(m_limits, value, current, activeAtLimit: false);
                }
            }
            bool active = state != LimitAlarmStates.Inactive;
            return new AlarmTransition
            {
                State = state,
                Quality = quality,
                Severity = active ? m_activeSeverity : EventSeverity.Min,
                Message = new LocalizedText(
                    active ? "Input is outside its configured normal state." : "Input is normal."),
                Time = Input.Timestamp
            };
        }

        /// <summary>Updates the condition and reports its events in order.</summary>
        private readonly AlarmConditionReporter m_reporter;

        /// <summary>The configured abnormal Boolean value.</summary>
        private readonly bool m_activeValue;

        /// <summary>The condition with the configured measurement limits, or null for a diagnostic.</summary>
        private readonly LimitAlarmState? m_limits;

        /// <summary>The explicitly selected active severity.</summary>
        private readonly EventSeverity m_activeSeverity;
    }
}
