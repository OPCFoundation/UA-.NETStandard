// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Fluent
{
    /// <summary>
    /// Undoes everything attaching an alarm changed in the address space.
    /// </summary>
    /// <remarks>
    /// Held by the node manager as a behavior, so release runs in exact reverse order
    /// with every other behavior and is aggregated with their failures rather than
    /// being lost.
    /// </remarks>
    internal sealed class AlarmRelease : IAsyncDisposable
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="AlarmRelease"/> class.
        /// </summary>
        /// <param name="alarm">The alarm to release.</param>
        /// <param name="context">The context to release it in.</param>
        /// <param name="eventSource">What registering the alarm changed.</param>
        /// <param name="enabledByUs">
        /// Whether attaching the alarm was what enabled it. False when it arrived
        /// already enabled, in which case its enable state was never ours to undo.
        /// </param>
        public AlarmRelease(
            ConditionState alarm,
            ISystemContext context,
            AlarmEventSourceRegistration eventSource,
            bool enabledByUs)
        {
            m_alarm = alarm;
            m_context = context;
            m_eventSource = eventSource;
            m_enabledByUs = enabledByUs;
        }

        public async ValueTask DisposeAsync()
        {
            if (m_released)
            {
                return;
            }
            m_released = true;

            // No shelving time ends after the alarm is gone.
            (m_alarm as AlarmConditionState)?.StopShelvingTimers();

            // A failure here must not cost us the rest of the cleanup, but it must not
            // vanish either: the engine promises to aggregate release failures, and an
            // operator otherwise gets no sign that teardown left registration state
            // behind. It is retained and rethrown once the rest has run.
            Exception? rootNotifierFailure = null;
            try
            {
                await m_eventSource.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                rootNotifierFailure = ex;
            }

            // The OnAcknowledge/OnConfirm slots are plain delegates on a node that is
            // being deleted, so they are left alone: they hold nothing to release, and
            // the fields are not nullable.

            // Disable only what attaching enabled, and only while it is still enabled.
            // Both halves matter, and for different reasons.
            //
            // The ownership half is parity with everything else this class reverses: the
            // notifier bits list only nodes whose bit we set, and the root notifier is
            // claimed only when we inserted it. The enable state was the one thing
            // reversed unconditionally.
            //
            // The still-enabled half guards a case ownership does not cover. A client may
            // disable the condition at runtime through the Disable method, and that path
            // refuses a redundant transition — ProcessBeforeEnableDisable answers
            // BadConditionAlreadyDisabled. SetEnableState is the programmatic path and
            // makes no such check, so disabling an already-disabled condition would
            // rewrite EnabledState, clear Retain and stamp a fresh TransitionTime: a
            // second, spurious disable transition emitted on the way out.
            if (m_enabledByUs && m_alarm.EnabledState?.Id?.Value == true)
            {
                m_alarm.SetEnableState(m_context, enabled: false);
            }

            if (rootNotifierFailure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo
                    .Capture(rootNotifierFailure)
                    .Throw();
            }
        }

        private readonly ConditionState m_alarm;
        private readonly ISystemContext m_context;
        private readonly AlarmEventSourceRegistration m_eventSource;
        private readonly bool m_enabledByUs;
        private bool m_released;
    }

    /// <summary>
    /// Strongly-typed fluent builder for an alarm/condition state
    /// instance. Returned by the <c>CreateLimitAlarm</c> /
    /// <c>CreateExclusiveLimitAlarm</c> / <c>CreateOffNormalAlarm</c>
    /// helpers on <see cref="INodeBuilder"/>, and by <c>CreateAlarm</c> for
    /// any other condition type.
    /// </summary>
    /// <remarks>
    /// <para>
    /// MVP scope: the builder surfaces only the most common alarm
    /// settings (limits, source variable, acknowledge / confirm
    /// callbacks). For anything more advanced use the
    /// <see cref="AlarmBuilderExtensions.ConfigureAlarm{TState}(IAlarmBuilder{TState}, Action{TState})"/>
    /// escape hatch to mutate the underlying
    /// <see cref="ConditionState"/> directly.
    /// </para>
    /// </remarks>
    /// <typeparam name="TState">
    /// Concrete alarm state class — must derive from
    /// <see cref="ConditionState"/>.
    /// </typeparam>
    public interface IAlarmBuilder<TState> where TState : ConditionState
    {
        /// <summary>
        /// The underlying alarm state instance.
        /// </summary>
        TState Alarm { get; }

        /// <summary>
        /// The owning node builder, for chain termination.
        /// </summary>
        INodeBuilder Builder { get; }

        /// <summary>
        /// Sets the <see cref="LimitAlarmState.HighHighLimit"/> /
        /// <see cref="LimitAlarmState.HighLimit"/> /
        /// <see cref="LimitAlarmState.LowLimit"/> /
        /// <see cref="LimitAlarmState.LowLowLimit"/> property values on
        /// a limit-style alarm. Throws
        /// <see cref="StatusCodes.BadTypeMismatch"/> when invoked on
        /// a non-limit alarm. Pass <c>double.NaN</c> for any limit you
        /// don't want to set.
        /// </summary>
        /// <param name="highHigh">The high-high limit, or NaN to leave it unchanged.</param>
        /// <param name="high">The high limit, or NaN to leave it unchanged.</param>
        /// <param name="low">The low limit, or NaN to leave it unchanged.</param>
        /// <param name="lowLow">The low-low limit, or NaN to leave it unchanged.</param>
        /// <returns>This builder for further alarm configuration.</returns>
        IAlarmBuilder<TState> WithLimits(
            double highHigh = double.NaN,
            double high = double.NaN,
            double low = double.NaN,
            double lowLow = double.NaN);

        /// <summary>
        /// Sets the alarm's <c>SourceNode</c> and <c>SourceName</c> to the
        /// supplied target. A Variable target also becomes the alarm's
        /// <c>InputNode</c> (Part 9 5.8.2) and a ConditionSource: it gets a
        /// HasCondition reference to the alarm and the Object the alarm was
        /// created on gets a HasEventSource reference to it (Part 9 5.5.2).
        /// </summary>
        /// <param name="source">The source node monitored by the alarm.</param>
        /// <returns>This builder for further alarm configuration.</returns>
        /// <exception cref="ServiceResultException">
        /// The alarm is already evaluated with another Variable.
        /// </exception>
        IAlarmBuilder<TState> MonitorVariable(NodeState source);

        /// <summary>
        /// Wires <see cref="AcknowledgeableConditionState.OnAcknowledge"/>.
        /// Return <see cref="ServiceResult.Good"/> from the handler to
        /// permit the acknowledge transition; any other code cancels it.
        /// </summary>
        /// <param name="handler">The callback that accepts or rejects acknowledgement.</param>
        /// <returns>This builder for further alarm configuration.</returns>
        IAlarmBuilder<TState> OnAcknowledge(ConditionAddCommentEventHandler handler);

        /// <summary>
        /// Wires <see cref="AcknowledgeableConditionState.OnConfirm"/>.
        /// </summary>
        /// <param name="handler">The callback that accepts or rejects confirmation.</param>
        /// <returns>This builder for further alarm configuration.</returns>
        IAlarmBuilder<TState> OnConfirm(ConditionAddCommentEventHandler handler);
    }

    /// <summary>
    /// Extension methods that create alarm instances under a parent node
    /// resolved through the fluent builder.
    /// </summary>
    public static class AlarmBuilderExtensions
    {
        /// <summary>
        /// Creates a new <see cref="NonExclusiveLimitAlarmState"/> child
        /// under the resolved parent. The alarm is attached to the
        /// parent, registered with the owning node manager, and the
        /// parent object is promoted as an event notifier.
        /// </summary>
        public static IAlarmBuilder<NonExclusiveLimitAlarmState> CreateLimitAlarm(
            this INodeBuilder parent,
            QualifiedName browseName)
        {
            NonExclusiveLimitAlarmState alarm = AttachAlarm(
                parent, browseName, p => new NonExclusiveLimitAlarmState(p));
            return new AlarmBuilder<NonExclusiveLimitAlarmState>(parent, alarm);
        }

        /// <summary>
        /// Creates a new <see cref="ExclusiveLimitAlarmState"/> child.
        /// </summary>
        public static IAlarmBuilder<ExclusiveLimitAlarmState> CreateExclusiveLimitAlarm(
            this INodeBuilder parent,
            QualifiedName browseName)
        {
            ExclusiveLimitAlarmState alarm = AttachAlarm(
                parent, browseName, p => new ExclusiveLimitAlarmState(p));
            return new AlarmBuilder<ExclusiveLimitAlarmState>(parent, alarm);
        }

        /// <summary>
        /// Creates a new <see cref="OffNormalAlarmState"/> child.
        /// </summary>
        public static IAlarmBuilder<OffNormalAlarmState> CreateOffNormalAlarm(
            this INodeBuilder parent,
            QualifiedName browseName)
        {
            OffNormalAlarmState alarm = AttachAlarm(
                parent, browseName, p => new OffNormalAlarmState(p));
            return new AlarmBuilder<OffNormalAlarmState>(parent, alarm);
        }

        /// <summary>
        /// Creates an alarm of any condition type under the resolved
        /// parent, for the types the dedicated helpers do not cover - a
        /// companion specification's alarm or condition type, or a server
        /// specific subtype. The alarm is attached and registered exactly
        /// as the dedicated helpers attach theirs: it is enabled, the
        /// parent becomes its <c>SourceNode</c>, <c>SourceName</c> and
        /// event notifier, and a fluent node manager releases all of that
        /// again on teardown.
        /// </summary>
        /// <typeparam name="TState">The condition state the factory creates.</typeparam>
        /// <param name="parent">The Object the alarm is created on.</param>
        /// <param name="browseName">The browse name of the alarm.</param>
        /// <param name="factory">
        /// Creates the uninitialized alarm for the parent it is handed, for
        /// example <c>parent =&gt; new OffNormalAlarmState(parent)</c>. The
        /// builder assigns the identity and initializes the alarm.
        /// </param>
        /// <returns>A builder for further configuration of the alarm.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="parent"/>, <paramref name="browseName"/> or
        /// <paramref name="factory"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadTypeMismatch"/> when the parent is not an
        /// Object.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="factory"/> returned <c>null</c>.
        /// </exception>
        public static IAlarmBuilder<TState> CreateAlarm<TState>(
            this INodeBuilder parent,
            QualifiedName browseName,
            Func<NodeState, TState> factory)
            where TState : ConditionState
        {
            TState alarm = AttachAlarm(parent, browseName, factory);
            return new AlarmBuilder<TState>(parent, alarm);
        }

        /// <summary>
        /// Continues with an alarm that is already part of the address space, for example one of an imported
        /// model or one added with <see cref="INodeManagerBuilder.Add{TState}(TState, NodeId)"/>. The alarm
        /// keeps its identity and its place. It is enabled, its parent becomes its <c>SourceNode</c> and
        /// <c>SourceName</c> and its type the <c>EventType</c> unless they are set, and the Objects above it
        /// become event notifiers. A fluent
        /// node manager releases all of that again on teardown.
        /// </summary>
        /// <typeparam name="TState">The condition type.</typeparam>
        /// <param name="alarm">The alarm, which needs a parent.</param>
        /// <returns>
        /// A builder for further configuration of the alarm. Its <see cref="IAlarmBuilder{TState}.Builder"/>
        /// is <paramref name="alarm"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="alarm"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadInvalidState"/> when the alarm has no parent.
        /// </exception>
        public static IAlarmBuilder<TState> AsAlarm<TState>(this INodeBuilder<TState> alarm)
            where TState : ConditionState
        {
            if (alarm == null)
            {
                throw new ArgumentNullException(nameof(alarm));
            }
            TState state = alarm.Node;
            NodeState parent = state.Parent ??
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "Alarm '{0}' has no parent that could report its events.",
                    state.BrowseName);
            UseTimeProvider(alarm.Builder, state);
            bool enabledByUs = Enable(alarm.Builder, state);
            InitializeAlarmSource(parent, state);
            RegisterEventSource(alarm.Builder, parent, state, enabledByUs);
            return new AlarmBuilder<TState>(alarm, state);
        }

        /// <summary>
        /// Escape hatch: directly mutate the underlying alarm state.
        /// Use for properties not covered by the narrow MVP surface
        /// (e.g. severity table, retain flag, branches).
        /// </summary>
        /// <typeparam name="TState">Concrete alarm condition state type.</typeparam>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IAlarmBuilder<TState> ConfigureAlarm<TState>(
            this IAlarmBuilder<TState> builder,
            Action<TState> configure)
            where TState : ConditionState
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (configure == null)
            {
                throw new ArgumentNullException(nameof(configure));
            }
            configure(builder.Alarm);
            return builder;
        }

        /// <summary>
        /// Returns control to the owning node builder so subsequent
        /// fluent calls operate on the alarm's parent again. Use this
        /// when chaining multiple alarms.
        /// </summary>
        /// <typeparam name="TState">Concrete alarm condition state type.</typeparam>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static INodeBuilder Done<TState>(this IAlarmBuilder<TState> builder)
            where TState : ConditionState
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            return builder.Builder;
        }

        /// <summary>
        /// Creates and registers an alarm beneath an object, assigning child identifiers and event-source ownership.
        /// </summary>
        /// <typeparam name="TState">The concrete alarm state created by the factory.</typeparam>
        /// <exception cref="ArgumentNullException"><paramref name="parent"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="InvalidOperationException">The factory returned <c>null</c>.</exception>
        private static TState AttachAlarm<TState>(
            INodeBuilder parent,
            QualifiedName browseName,
            Func<NodeState, TState> factory)
            where TState : ConditionState
        {
            if (parent == null)
            {
                throw new ArgumentNullException(nameof(parent));
            }
            if (browseName.IsNull)
            {
                throw new ArgumentNullException(nameof(browseName));
            }
            if (factory == null)
            {
                throw new ArgumentNullException(nameof(factory));
            }
            if (parent.Node is not BaseObjectState)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTypeMismatch,
                    "Alarm parent '{0}' must be an Object; resolved node is '{1}'.",
                    parent.Node.BrowseName,
                    parent.Node.NodeClass);
            }
            string symbolicName = browseName.Name ?? string.Empty;
            TState alarm = factory(parent.Node)
                ?? throw new InvalidOperationException("The alarm factory returned no alarm.");
            UseTimeProvider(parent.Builder, alarm);
            alarm.SymbolicName = symbolicName;
            alarm.BrowseName = browseName;
            alarm.DisplayName = new LocalizedText(symbolicName);

            FluentNodeRegistration.AssignNodeId(parent.Builder, alarm);

            // Initialize standard alarm state surface so the alarm is
            // immediately addressable as a valid OPC UA condition.
            alarm.Create(
                parent.Builder.Context,
                alarm.NodeId,
                browseName,
                displayName: new LocalizedText(symbolicName),
                assignNodeIds: false);
            parent.Builder.Context.AssignInstanceChildNodeIds(alarm);

            bool enabledByUs = Enable(parent.Builder, alarm);

            alarm.ReferenceTypeId = ReferenceTypeIds.HasCondition;
            parent.Node.AddChild(alarm);
            InitializeAlarmSource(parent.Node, alarm);

            // The parent's EventNotifier is promoted by RegisterEventSource below,
            // which walks the whole notifier chain starting at this very node and
            // records what it changed so teardown can undo it. Promoting here as well
            // would set the bit first and leave that record empty.
            parent.Node.AddReference(
                ReferenceTypeIds.HasEventSource,
                isInverse: false,
                alarm.NodeId);
            alarm.AddReference(
                ReferenceTypeIds.HasEventSource,
                isInverse: true,
                parent.Node.NodeId);

            // Index the alarm so it is browsable and resolvable by NodeId,
            // then promote the notifier chain above it and register the
            // source as a root notifier so clients subscribing on the
            // Server Object receive the condition events.
            FluentNodeRegistration.RegisterCreatedNode(parent.Builder, alarm);
            RegisterEventSource(parent.Builder, parent.Node, alarm, enabledByUs);
            return alarm;
        }

        /// <summary>
        /// Gives the alarm the clock of the server, for its events and its shelving, unless it has its own.
        /// </summary>
        private static void UseTimeProvider(INodeManagerBuilder builder, ConditionState alarm)
        {
            if ((builder.Context as ServerSystemContext)?.Server is ITimeProviderProvider { TimeProvider: { } clock })
            {
                alarm.UseTimeProvider(clock);
            }
        }

        /// <summary>
        /// Enables the alarm and returns whether it was disabled, which teardown restores.
        /// </summary>
        private static bool Enable(INodeManagerBuilder builder, ConditionState alarm)
        {
            if (alarm.EnabledState?.Id?.Value == true)
            {
                return false;
            }
            alarm.SetEnableState(builder.Context, enabled: true);
            return true;
        }

        /// <summary>
        /// Lets clients receive the events of the alarm and registers what teardown has to undo.
        /// </summary>
        private static void RegisterEventSource(
            INodeManagerBuilder builder, NodeState parent, ConditionState alarm, bool enabledByUs)
        {
            AlarmEventSourceRegistration eventSource =
                FluentNodeRegistration.RegisterAlarmEventSource(builder, parent);

            // Hand release to the behavior mechanism. Everything above mutates the
            // address space and, until now, nothing undid any of it: an alarm survived
            // its own node manager's teardown as an enabled condition with a promoted
            // notifier chain and a root-notifier registration still in place.
            // Alarms work on any node manager, so a manager that has not opted into the
            // fluent surface keeps the behavior it always had: it simply gets no
            // automatic release.
            NodeManagerBuilder? concrete =
                FluentNodeManagerBase.TryResolveAttachedBuilder(builder);
            concrete?.RegisterNodeAttachment(
                NodeAttachRegistration.ForNode(
                    alarm,
                    static (_, _, _, state) => new ValueTask<IAsyncDisposable?>(
                        (AlarmRelease)state),
                    new AlarmRelease(
                        alarm,
                        builder.Context,
                        eventSource,
                        enabledByUs)));
        }

        private static void InitializeAlarmSource<TState>(
            NodeState source,
            TState alarm)
            where TState : ConditionState
        {
            if (alarm.SourceNode != null &&
                alarm.SourceNode.Value.IsNull)
            {
                alarm.SourceNode.Value = source.NodeId;
            }

            if (alarm.SourceName != null &&
                string.IsNullOrEmpty(alarm.SourceName.Value))
            {
                QualifiedName browseName = source.BrowseName;
                alarm.SourceName.Value = browseName.IsNull ? string.Empty : browseName.Name ?? string.Empty;
            }

            if (alarm.ConditionName != null &&
                string.IsNullOrEmpty(alarm.ConditionName.Value))
            {
                alarm.ConditionName.Value = alarm.BrowseName.Name ?? string.Empty;
            }

            // Clients select the events of an alarm and decode them by their EventType.
            if (alarm.EventType is { Value.IsNull: true })
            {
                alarm.EventType.Value = alarm.TypeDefinitionId;
            }

            // InputNode stays NULL until MonitorVariable supplies the Variable
            // (Part 9 5.8.2).
        }
    }

    /// <summary>
    /// Internal implementation of <see cref="IAlarmBuilder{TState}"/>.
    /// </summary>
    /// <typeparam name="TState">Concrete alarm condition state type.</typeparam>
    internal sealed class AlarmBuilder<TState> : IAlarmBuilder<TState>
        where TState : ConditionState
    {
        public AlarmBuilder(INodeBuilder parent, TState alarm)
        {
            Builder = parent ?? throw new ArgumentNullException(nameof(parent));
            Alarm = alarm ?? throw new ArgumentNullException(nameof(alarm));
        }

        public TState Alarm { get; }
        public INodeBuilder Builder { get; }

        /// <summary>
        /// Gets the Variable set with <see cref="MonitorVariable"/>, the input of the alarm.
        /// </summary>
        internal BaseVariableState? MonitoredVariable { get; private set; }

        /// <inheritdoc/>
        public IAlarmBuilder<TState> WithLimits(
            double highHigh = double.NaN,
            double high = double.NaN,
            double low = double.NaN,
            double lowLow = double.NaN)
        {
            if (Alarm is not LimitAlarmState limit)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTypeMismatch,
                    "WithLimits requires a LimitAlarmState; alarm '{0}' is '{1}'.",
                    Alarm.BrowseName,
                    Alarm.GetType().Name);
            }

            ISystemContext context = Builder.Builder.Context;
            if (!double.IsNaN(highHigh))
            {
                if (limit.HighHighLimit == null)
                {
                    FluentNodeRegistration.RegisterCreatedNode(
                        Builder.Builder, limit.AddHighHighLimit(context).HighHighLimit!);
                }
                limit.HighHighLimit!.Value = highHigh;
            }
            if (!double.IsNaN(high))
            {
                if (limit.HighLimit == null)
                {
                    FluentNodeRegistration.RegisterCreatedNode(
                        Builder.Builder, limit.AddHighLimit(context).HighLimit!);
                }
                limit.HighLimit!.Value = high;
            }
            if (!double.IsNaN(low))
            {
                if (limit.LowLimit == null)
                {
                    FluentNodeRegistration.RegisterCreatedNode(
                        Builder.Builder, limit.AddLowLimit(context).LowLimit!);
                }
                limit.LowLimit!.Value = low;
            }
            if (!double.IsNaN(lowLow))
            {
                if (limit.LowLowLimit == null)
                {
                    FluentNodeRegistration.RegisterCreatedNode(
                        Builder.Builder, limit.AddLowLowLimit(context).LowLowLimit!);
                }
                limit.LowLowLimit!.Value = lowLow;
            }
            return this;
        }

        public IAlarmBuilder<TState> MonitorVariable(NodeState source)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            // Another instance with the same NodeId is another variable: the evaluation would not follow it.
            if (FluentNodeManagerBase.TryResolveAttachedBuilder(Builder.Builder)?.FluentOwner is { } manager &&
                manager.GetEvaluatedInput(Alarm) is { } input &&
                !ReferenceEquals(input, source))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "Alarm '{0}' is already evaluated with another Variable.",
                    Alarm.BrowseName);
            }

            if (source is BaseVariableState)
            {
                // Part 9 5.8.2: a monitored Variable is the alarm's InputNode.
                if (Alarm is AlarmConditionState alarmCondition &&
                    alarmCondition.InputNode != null)
                {
                    alarmCondition.InputNode.Value = source.NodeId;
                }

                // Part 9 5.5.2: SourceNode names the ConditionSource. Make the Variable
                // one: HasCondition to the alarm, and HasEventSource from the Object
                // that owns the notifier chain, so the source the events name leads to
                // the condition. An alarm can also belong to the Variable. Deleting the
                // alarm removes these references again.
                bool belongsToSource = ReferenceEquals(Alarm.Parent, source) &&
                    Alarm.ReferenceTypeId == ReferenceTypeIds.HasCondition;
                if (!belongsToSource &&
                    !source.ReferenceExists(ReferenceTypeIds.HasCondition, false, Alarm.NodeId))
                {
                    source.AddReference(ReferenceTypeIds.HasCondition, false, Alarm.NodeId);
                    Alarm.AddReference(ReferenceTypeIds.HasCondition, true, source.NodeId);
                }
                NodeState? owner = Alarm.Parent;
                if (owner is BaseObjectState &&
                    !owner.ReferenceExists(ReferenceTypeIds.HasEventSource, false, source.NodeId))
                {
                    owner.AddReference(ReferenceTypeIds.HasEventSource, false, source.NodeId);
                    source.AddReference(ReferenceTypeIds.HasEventSource, true, owner.NodeId);
                }
            }

            MonitoredVariable = source as BaseVariableState;
            Alarm.SourceNode!.Value = source.NodeId;
            QualifiedName srcName = source.BrowseName;
            Alarm.SourceName!.Value = srcName.IsNull ? string.Empty : (srcName.Name ?? string.Empty);
            return this;
        }

        public IAlarmBuilder<TState> OnAcknowledge(ConditionAddCommentEventHandler handler)
        {
            if (Alarm is not AcknowledgeableConditionState ack)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTypeMismatch,
                    "OnAcknowledge requires an AcknowledgeableConditionState; alarm '{0}' is '{1}'.",
                    Alarm.BrowseName,
                    Alarm.GetType().Name);
            }
            ack.OnAcknowledge = handler ?? throw new ArgumentNullException(nameof(handler));
            return this;
        }

        public IAlarmBuilder<TState> OnConfirm(ConditionAddCommentEventHandler handler)
        {
            if (Alarm is not AcknowledgeableConditionState ack)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTypeMismatch,
                    "OnConfirm requires an AcknowledgeableConditionState; alarm '{0}' is '{1}'.",
                    Alarm.BrowseName,
                    Alarm.GetType().Name);
            }
            ack.OnConfirm = handler ?? throw new ArgumentNullException(nameof(handler));
            return this;
        }
    }
}
