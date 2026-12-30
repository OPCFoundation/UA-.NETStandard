// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server.Alarms;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Extension methods that let an alarm follow the variable set with
    /// <see cref="IAlarmBuilder{TState}.MonitorVariable"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The evaluation starts when the builder is sealed and ends with the node manager. It uses the values the
    /// variables publish with <c>ClearChangeMasks</c> or <c>ClearChangeMasksAsync</c>. The alarm starts
    /// inactive and acknowledged, and an input that is normal at the start reports no event.
    /// </para>
    /// <para>
    /// The methods need a node manager that derives from <see cref="FluentNodeManagerBase"/>. Others can use
    /// <see cref="AlarmConditionReporter"/> and <see cref="AlarmLimitEvaluator"/>.
    /// </para>
    /// </remarks>
    public static class AlarmEvaluationBuilderExtensions
    {
        /// <summary>
        /// Compares the monitored variable with the limits of the alarm.
        /// </summary>
        /// <typeparam name="TState">The limit alarm type.</typeparam>
        /// <param name="builder">The alarm, with its limits and monitored variable.</param>
        /// <param name="configure">Changes the options.</param>
        /// <returns>The builder.</returns>
        public static IAlarmBuilder<TState> EvaluateLimits<TState>(
            this IAlarmBuilder<TState> builder,
            Action<AlarmEvaluationOptions>? configure = null)
            where TState : LimitAlarmState
        {
            return builder.Evaluate(
                configure,
                static (alarm, options) => new LimitAlarmRule(alarm, null, options.ActiveAtLimit),
                comparesLimits: true);
        }

        /// <summary>
        /// Compares the deviation of the monitored variable from a setpoint with the limits of the alarm. The low
        /// limits are usually negative (Part 9 5.8.22). The setpoint becomes the SetpointNode of the alarm.
        /// </summary>
        /// <typeparam name="TState">The limit alarm type, usually a deviation alarm.</typeparam>
        /// <param name="builder">The alarm, with its limits and monitored variable.</param>
        /// <param name="setpoint">The setpoint.</param>
        /// <param name="configure">Changes the options.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setpoint"/> is <c>null</c>.</exception>
        public static IAlarmBuilder<TState> EvaluateDeviation<TState>(
            this IAlarmBuilder<TState> builder,
            BaseVariableState setpoint,
            Action<AlarmEvaluationOptions>? configure = null)
            where TState : LimitAlarmState
        {
            if (setpoint == null)
            {
                throw new ArgumentNullException(nameof(setpoint));
            }
            return builder.Evaluate(
                configure,
                (alarm, options) =>
                {
                    PropertyState<NodeId>? setpointNode = (alarm as ExclusiveDeviationAlarmState)?.SetpointNode ??
                        (alarm as NonExclusiveDeviationAlarmState)?.SetpointNode;
                    setpointNode?.Value = setpoint.NodeId;
                    return new LimitAlarmRule(alarm, setpoint, options.ActiveAtLimit);
                },
                comparesLimits: true);
        }

        /// <summary>
        /// Compares the rate of change of the monitored variable, in units per second, with the limits of the
        /// alarm. The variable is sampled with the given interval, so the rate of a constant value is zero.
        /// </summary>
        /// <typeparam name="TState">The limit alarm type, usually a rate of change alarm.</typeparam>
        /// <param name="builder">The alarm, with its limits and monitored variable.</param>
        /// <param name="samplingInterval">The interval the rate is calculated over.</param>
        /// <param name="configure">Changes the options.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="samplingInterval"/> is shorter than 1 ms or longer than a timer supports, about 49 days.
        /// </exception>
        public static IAlarmBuilder<TState> EvaluateRateOfChange<TState>(
            this IAlarmBuilder<TState> builder,
            TimeSpan samplingInterval,
            Action<AlarmEvaluationOptions>? configure = null)
            where TState : LimitAlarmState
        {
            if (samplingInterval < TimeSpan.FromMilliseconds(1) ||
                samplingInterval.TotalMilliseconds > AlarmMonitor.MaxTimerDueTime)
            {
                throw new ArgumentOutOfRangeException(nameof(samplingInterval));
            }
            return builder.Evaluate(
                configure,
                (alarm, options) => new RateOfChangeAlarmRule(alarm, samplingInterval, options.ActiveAtLimit),
                comparesLimits: true);
        }

        /// <summary>
        /// Activates the alarm while the monitored variable does not have its normal value.
        /// </summary>
        /// <typeparam name="TState">The alarm type, usually an off-normal alarm.</typeparam>
        /// <param name="builder">The alarm, with its monitored variable.</param>
        /// <param name="normalValue">The value in the normal state.</param>
        /// <param name="configure">Changes the options.</param>
        /// <returns>The builder.</returns>
        public static IAlarmBuilder<TState> EvaluateOffNormal<TState>(
            this IAlarmBuilder<TState> builder,
            Variant normalValue,
            Action<AlarmEvaluationOptions>? configure = null)
            where TState : AlarmConditionState
        {
            return builder.Evaluate(configure, (_, _) => new EqualityAlarmRule(normalValue));
        }

        /// <summary>
        /// Activates the alarm while the monitored variable differs from another variable, which becomes the
        /// NormalState of an off-normal alarm.
        /// </summary>
        /// <typeparam name="TState">The alarm type, usually an off-normal alarm.</typeparam>
        /// <param name="builder">The alarm, with its monitored variable.</param>
        /// <param name="normalState">The variable that has the value in the normal state.</param>
        /// <param name="configure">Changes the options.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="normalState"/> is <c>null</c>.</exception>
        public static IAlarmBuilder<TState> EvaluateOffNormal<TState>(
            this IAlarmBuilder<TState> builder,
            BaseVariableState normalState,
            Action<AlarmEvaluationOptions>? configure = null)
            where TState : AlarmConditionState
        {
            if (normalState == null)
            {
                throw new ArgumentNullException(nameof(normalState));
            }
            return builder.Evaluate(configure, (alarm, _) =>
            {
                (alarm as OffNormalAlarmState)?.NormalState?.Value = normalState.NodeId;
                return new EqualityAlarmRule(normalState, expectedTime: null, tolerance: 0);
            });
        }

        /// <summary>
        /// Activates the alarm when the monitored variable does not reach its target within the expected time,
        /// which starts again with each change of the target (Part 9 5.8.25).
        /// </summary>
        /// <typeparam name="TState">The discrepancy alarm type.</typeparam>
        /// <param name="builder">The alarm, with its monitored variable.</param>
        /// <param name="target">The variable that has the target value.</param>
        /// <param name="expectedTime">The time the monitored variable has to reach the target.</param>
        /// <param name="tolerance">The largest difference of numeric values that still counts as equal.</param>
        /// <param name="configure">Changes the options.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="target"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="expectedTime"/> or <paramref name="tolerance"/> is negative or not a number.
        /// </exception>
        public static IAlarmBuilder<TState> EvaluateDiscrepancy<TState>(
            this IAlarmBuilder<TState> builder,
            BaseVariableState target,
            TimeSpan expectedTime,
            double tolerance = 0,
            Action<AlarmEvaluationOptions>? configure = null)
            where TState : DiscrepancyAlarmState
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }
            if (expectedTime < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(expectedTime));
            }
            if (double.IsNaN(tolerance) || tolerance < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tolerance));
            }
            return builder.Evaluate(configure, (alarm, _) =>
            {
                alarm.TargetValueNode!.Value = target.NodeId;
                alarm.ExpectedTime!.Value = expectedTime.TotalMilliseconds;
                if (tolerance > 0 || alarm.Tolerance != null)
                {
                    builder.Materialize(alarm.Tolerance, c => alarm.AddTolerance(c).Tolerance).Value = tolerance;
                }
                return new EqualityAlarmRule(target, expectedTime, tolerance);
            });
        }

        /// <summary>
        /// Lets a function derive the state of the alarm from the monitored variable, for alarms with a logic
        /// the other methods do not cover.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <param name="builder">The alarm, with its monitored variable.</param>
        /// <param name="getState">
        /// Returns the new state for a sample of the variable and the current state. Use the value, quality and
        /// timestamp of the sample: the variable can already have a newer value. An alarm without limits is
        /// active in every state other than <see cref="LimitAlarmStates.Inactive"/>. The function runs for each
        /// change of the variable, unless its quality is bad: then the alarm keeps its state.
        /// </param>
        /// <param name="configure">Changes the options.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="getState"/> is <c>null</c>.</exception>
        public static IAlarmBuilder<TState> EvaluateState<TState>(
            this IAlarmBuilder<TState> builder,
            Func<DataValue, LimitAlarmStates, LimitAlarmStates> getState,
            Action<AlarmEvaluationOptions>? configure = null)
            where TState : AlarmConditionState
        {
            if (getState == null)
            {
                throw new ArgumentNullException(nameof(getState));
            }
            return builder.Evaluate(configure, (_, _) => new CustomAlarmRule(getState));
        }

        /// <summary>
        /// Lets a function update the condition for each value the monitored variable publishes, for conditions
        /// without an active state and for changes the other methods do not cover.
        /// </summary>
        /// <typeparam name="TState">The condition type.</typeparam>
        /// <param name="builder">The condition, with its monitored variable.</param>
        /// <param name="update">
        /// Changes the condition, for example its severity, acknowledgement and message, and returns whether to
        /// report it with one event. Use the value, quality and timestamp of the sample: the variable can already
        /// have a newer value. The function gets the samples in the order of their publication, each one after the
        /// clients got it, and runs while the condition is locked: it must not wait for anything. See
        /// <see cref="ConditionState.ReportChangeAsync"/>.
        /// </param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="update"/> is <c>null</c>.</exception>
        public static IAlarmBuilder<TState> UpdateOnChange<TState>(
            this IAlarmBuilder<TState> builder,
            Func<TState, DataValue, bool> update)
            where TState : ConditionState
        {
            if (update == null)
            {
                throw new ArgumentNullException(nameof(update));
            }
            return builder.Reserve((owner, input) =>
            {
                TState condition = builder.Alarm;
                condition.AutoReportStateChanges = true;
                owner.RegisterNodeAttachment(NodeAttachRegistration.ForNode(
                    condition,
                    static (node, context, _, state) =>
                    {
                        var (input, update) = ((BaseVariableState, Func<DataValue, bool>))state;
                        var monitor = new ConditionMonitor(
                            context.SystemContext,
                            (ConditionState)node,
                            input,
                            update,
                            context.TimeProvider,
                            context.Telemetry.CreateLogger<ConditionMonitor>(),
                            context.NodeManager.ReleaseEvaluation);
                        monitor.Start();
                        return new ValueTask<IAsyncDisposable?>(monitor);
                    },
                    (input, (Func<DataValue, bool>)(sample => update(condition, sample)))));
            });
        }

        /// <summary>
        /// Publishes the options on the alarm and registers its evaluation with the node manager.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        /// <param name="builder">The alarm, with its monitored variable.</param>
        /// <param name="configure">Changes the options.</param>
        /// <param name="createRule">Creates the rule.</param>
        /// <param name="comparesLimits">Whether the rule uses the limits and deadbands of the alarm.</param>
        private static IAlarmBuilder<TState> Evaluate<TState>(
            this IAlarmBuilder<TState> builder,
            Action<AlarmEvaluationOptions>? configure,
            Func<TState, AlarmEvaluationOptions, IAlarmRule> createRule,
            bool comparesLimits = false)
            where TState : AlarmConditionState
        {
            return builder.Reserve(
                (owner, input) => Register(builder, owner, input, configure, createRule, comparesLimits));
        }

        /// <summary>
        /// Registers the only evaluation of a condition with the node manager.
        /// </summary>
        /// <typeparam name="TState">The condition type.</typeparam>
        /// <param name="builder">The condition, with its monitored variable.</param>
        /// <param name="register">Registers the evaluation of the monitored variable.</param>
        private static IAlarmBuilder<TState> Reserve<TState>(
            this IAlarmBuilder<TState> builder, Action<NodeManagerBuilder, BaseVariableState> register)
            where TState : ConditionState
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            NodeManagerBuilder owner =
                FluentNodeManagerBase.ResolveAttachedBuilder(builder.Builder.Builder, "Alarm evaluation");
            owner.ThrowIfSealed();
            if (builder is not AlarmBuilder<TState> { MonitoredVariable: { } input })
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "Alarm '{0}' needs a Variable set with MonitorVariable before it can be evaluated.",
                    builder.Alarm.BrowseName);
            }
            TState alarm = builder.Alarm;
            FluentNodeManagerBase manager = owner.FluentOwner!; // An attached builder has an owner.
            if (!manager.TryReserveEvaluation(alarm, input))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState, "Alarm '{0}' is already evaluated.", alarm.BrowseName);
            }
            try
            {
                register(owner, input);
            }
            catch
            {
                manager.ReleaseEvaluation(alarm);
                throw;
            }
            return builder;
        }

        private static void Register<TState>(
            IAlarmBuilder<TState> builder,
            NodeManagerBuilder owner,
            BaseVariableState input,
            Action<AlarmEvaluationOptions>? configure,
            Func<TState, AlarmEvaluationOptions, IAlarmRule> createRule,
            bool comparesLimits)
            where TState : AlarmConditionState
        {
            TState alarm = builder.Alarm;
            var options = new AlarmEvaluationOptions();
            configure?.Invoke(options);
            AdoptDelays(alarm, options);
            PublishOptions(builder, options, comparesLimits);
            AddLimitStates(builder);
            IAlarmRule rule = createRule(alarm, options);
            Initialize(builder.Builder.Builder.Context, alarm, options);

            owner.RegisterNodeAttachment(NodeAttachRegistration.ForNode(
                alarm,
                static (node, context, _, state) =>
                {
                    var (input, rule, options) = ((BaseVariableState, IAlarmRule, AlarmEvaluationOptions))state;
                    var monitor = new AlarmMonitor(
                        context.SystemContext,
                        (AlarmConditionState)node,
                        input,
                        rule,
                        options,
                        context.TimeProvider,
                        context.Telemetry.CreateLogger<AlarmMonitor>(),
                        context.NodeManager.ReleaseEvaluation);
                    monitor.Start();
                    return new ValueTask<IAsyncDisposable?>(monitor);
                },
                (input, rule, options)));
        }

        /// <summary>
        /// Uses the delays an alarm of the address space already has unless the options set others, as the
        /// evaluation does with the limits and deadbands: the alarm shows the delays that apply.
        /// </summary>
        private static void AdoptDelays(AlarmConditionState alarm, AlarmEvaluationOptions options)
        {
            options.OnDelay = GetDelay(alarm.OnDelay, options.OnDelay);
            options.OffDelay = GetDelay(alarm.OffDelay, options.OffDelay);

            TimeSpan GetDelay(PropertyState<double>? published, TimeSpan configured)
            {
                if (published == null || configured != TimeSpan.Zero)
                {
                    return configured;
                }
                double milliseconds = published.Value;
                if (double.IsNaN(milliseconds) || milliseconds < 0 ||
                    milliseconds >= TimeSpan.MaxValue.TotalMilliseconds)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadConfigurationError,
                        "The {0} of alarm '{1}' is not a valid delay.",
                        published.BrowseName,
                        alarm.BrowseName);
                }
                return TimeSpan.FromMilliseconds(milliseconds);
            }
        }

        /// <summary>
        /// Checks the options and publishes them on the alarm. Rejected options leave the alarm as it is.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        private static void PublishOptions<TState>(
            IAlarmBuilder<TState> builder, AlarmEvaluationOptions options, bool comparesLimits)
            where TState : AlarmConditionState
        {
            if (options.OnDelay < TimeSpan.Zero ||
                options.OffDelay < TimeSpan.Zero ||
                double.IsNaN(options.Deadband) ||
                options.Deadband < 0 ||
                options.MaxBranches < 0 ||
                (options.BranchPolicy != AlarmBranchPolicy.None && !options.RequireAcknowledgement))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The delays, deadband and number of branches of alarm '{0}' must not be negative, and " +
                    "branches need RequireAcknowledgement.",
                    builder.Alarm.BrowseName);
            }
            AlarmOptionBuilderExtensions.CheckSeverity(builder.Alarm, options.Severity);
            AlarmOptionBuilderExtensions.CheckSeverity(builder.Alarm, options.NormalSeverity);

            AlarmConditionState alarm = builder.Alarm;
            if (alarm is LimitAlarmState published)
            {
                CheckPublishedSeverity(published.SeverityHighHigh);
                CheckPublishedSeverity(published.SeverityHigh);
                CheckPublishedSeverity(published.SeverityLow);
                CheckPublishedSeverity(published.SeverityLowLow);
            }
            LimitAlarmState? limits = comparesLimits ? alarm as LimitAlarmState : null;
            if (limits != null)
            {
                AlarmLimitEvaluator.Validate(limits, options.Deadband > 0 ? options.Deadband : null);
            }
            else if (options.Deadband > 0)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The evaluation of alarm '{0}' uses no limits a deadband applies to.",
                    alarm.BrowseName);
            }

            if (options.OnDelay > TimeSpan.Zero)
            {
                builder.Materialize(alarm.OnDelay, c => alarm.AddOnDelay(c).OnDelay).Value =
                    options.OnDelay.TotalMilliseconds;
            }
            if (options.OffDelay > TimeSpan.Zero)
            {
                builder.Materialize(alarm.OffDelay, c => alarm.AddOffDelay(c).OffDelay).Value =
                    options.OffDelay.TotalMilliseconds;
            }
            if (limits != null && options.Deadband > 0)
            {
                builder.SetDeadbands(limits, options.Deadband);
            }

            void CheckPublishedSeverity(PropertyState<ushort>? severity)
            {
                // A property of an imported alarm can have no value. Then the options have the severity.
                if (severity is { Value: > 0 })
                {
                    AlarmOptionBuilderExtensions.CheckSeverity(alarm, (EventSeverity)severity.Value);
                }
            }
        }

        /// <summary>
        /// Adds the state of each limit of a non-exclusive alarm, so that clients see which one is active.
        /// </summary>
        /// <typeparam name="TState">The alarm type.</typeparam>
        private static void AddLimitStates<TState>(IAlarmBuilder<TState> builder)
            where TState : AlarmConditionState
        {
            if (builder.Alarm is not NonExclusiveLimitAlarmState alarm)
            {
                return;
            }
            LimitAlarmStates state = AlarmConditionReporter.GetState(alarm);
            bool isComplete =
                (alarm.HighHighLimit == null || alarm.HighHighState != null) &&
                (alarm.HighLimit == null || alarm.HighState != null) &&
                (alarm.LowLimit == null || alarm.LowState != null) &&
                (alarm.LowLowLimit == null || alarm.LowLowState != null);
            if (isComplete)
            {
                return;
            }
            if (alarm.HighHighLimit != null)
            {
                builder.Materialize(alarm.HighHighState, c => alarm.AddHighHighState(c).HighHighState);
            }
            if (alarm.HighLimit != null)
            {
                builder.Materialize(alarm.HighState, c => alarm.AddHighState(c).HighState);
            }
            if (alarm.LowLimit != null)
            {
                builder.Materialize(alarm.LowState, c => alarm.AddLowState(c).LowState);
            }
            if (alarm.LowLowLimit != null)
            {
                builder.Materialize(alarm.LowLowState, c => alarm.AddLowLowState(c).LowLowState);
            }
            alarm.SetLimitState(builder.Builder.Builder.Context, state);
        }

        private static void SetDeadbands<TState>(
            this IAlarmBuilder<TState> builder, LimitAlarmState alarm, double deadband)
            where TState : AlarmConditionState
        {
            if (alarm.HighHighLimit != null)
            {
                builder.Materialize(alarm.HighHighDeadband, c => alarm.AddHighHighDeadband(c).HighHighDeadband)
                    .Value = deadband;
            }
            if (alarm.HighLimit != null)
            {
                builder.Materialize(alarm.HighDeadband, c => alarm.AddHighDeadband(c).HighDeadband)
                    .Value = deadband;
            }
            if (alarm.LowLimit != null)
            {
                builder.Materialize(alarm.LowDeadband, c => alarm.AddLowDeadband(c).LowDeadband)
                    .Value = deadband;
            }
            if (alarm.LowLowLimit != null)
            {
                builder.Materialize(alarm.LowLowDeadband, c => alarm.AddLowLowDeadband(c).LowLowDeadband)
                    .Value = deadband;
            }
        }

        /// <summary>
        /// Puts a new alarm into its normal state, which needs no acknowledgement. An alarm that is active or
        /// waits for its acknowledgement keeps its state, and the evaluation continues from it.
        /// </summary>
        private static void Initialize(
            ISystemContext context, AlarmConditionState alarm, AlarmEvaluationOptions options)
        {
            // Report acknowledgement, comments and the other changes clients make.
            alarm.AutoReportStateChanges = true;

            // An alarm that never had an event was not acknowledged either.
            bool isPending = !alarm.EventId!.Value.IsEmpty &&
                (!alarm.AckedState!.Id!.Value || (alarm.SupportsConfirm() && !alarm.ConfirmedState!.Id!.Value));
            if (alarm.ActiveState!.Id!.Value || isPending)
            {
                return;
            }
            if (alarm is NonExclusiveLimitAlarmState nonExclusive)
            {
                // SetActiveState leaves the four limit states of this type alone.
                nonExclusive.SetLimitState(context, LimitAlarmStates.Inactive);
            }
            alarm.SetActiveState(context, false);
            alarm.SetAcknowledgedState(context, true);
            if (alarm.SupportsConfirm())
            {
                alarm.SetConfirmedState(context, true);
            }
            alarm.SetSeverity(context, options.NormalSeverity);
            alarm.Quality!.Value = StatusCodes.Good;
        }
    }
}
