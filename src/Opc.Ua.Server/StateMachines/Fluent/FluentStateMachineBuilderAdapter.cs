// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Server.StateMachines
{
    /// <summary>
    /// Implements the narrow Fluent <see cref="IStateMachineBuilder{TState}"/>
    /// contract on top of <see cref="StateMachineBuilder{TState}"/>, which
    /// owns every transition hook (enter, exit, transition, guard, cause).
    /// </summary>
    /// <typeparam name="TState">Concrete finite state machine state type.</typeparam>
    /// <remarks>
    /// <para>
    /// Two parts of the Fluent contract have no public equivalent on
    /// <see cref="StateMachineBuilder{TState}"/> and are kept here:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="OnBeforeTransition"/> guards receive the source state and
    /// run after the machine's pre-existing <c>OnBeforeTransition</c>
    /// handler; guard exceptions become the transition result.
    /// </description></item>
    /// <item><description>
    /// <see cref="WithTimedTransition"/> fires a cause from the owning
    /// manager's simulation loop and retries every tick while the guard
    /// rejects it. <see cref="StateMachineBuilder{TState}.WithTimedCause"/>
    /// fires once from a timer instead.
    /// </description></item>
    /// </list>
    /// </remarks>
    internal sealed class FluentStateMachineBuilderAdapter<TState> : IStateMachineBuilder<TState>
        where TState : FiniteStateMachineState
    {
        /// <summary>
        /// Adopts the node builder's state machine in lifecycle mode.
        /// </summary>
        /// <param name="nodeBuilder">The node builder that resolved the machine.</param>
        /// <param name="timedTransitionTickInterval">
        /// Poll interval for <see cref="WithTimedTransition"/>; <c>null</c> uses 100 ms.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="nodeBuilder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="timedTransitionTickInterval"/> is zero or negative.
        /// </exception>
        public FluentStateMachineBuilderAdapter(
            INodeBuilder<TState> nodeBuilder,
            TimeSpan? timedTransitionTickInterval = null)
        {
            m_nodeBuilder = nodeBuilder ?? throw new ArgumentNullException(nameof(nodeBuilder));
            if (timedTransitionTickInterval is TimeSpan interval && interval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timedTransitionTickInterval),
                    interval,
                    "Tick interval must be positive.");
            }
            m_tickInterval = timedTransitionTickInterval ?? s_defaultTickInterval;
            StateMachine = nodeBuilder.Node;
            Inner = StateMachineBuilder.For(StateMachine, nodeBuilder.Builder.Context);
        }

        /// <inheritdoc/>
        public TState StateMachine { get; }

        /// <inheritdoc/>
        public INodeBuilder Builder => m_nodeBuilder;

        /// <summary>
        /// The builder that owns the transition hooks.
        /// </summary>
        internal StateMachineBuilder<TState> Inner { get; }

        /// <summary>
        /// The polled scheduler behind <see cref="WithTimedTransition"/>;
        /// <c>null</c> until the first timed transition is registered.
        /// </summary>
        internal PolledTimedCauseScheduler<TState>? TimedCauses => m_timedCauses;

        /// <inheritdoc/>
        public IStateMachineBuilder<TState> WithInitialState(uint stateId)
        {
            ThrowIfZero(stateId, nameof(stateId), "State");
            Inner.WithInitialState(stateId);
            return this;
        }

        /// <inheritdoc/>
        public IStateMachineBuilder<TState> OnEnterState(
            uint stateId,
            Action<ISystemContext, TState> handler)
        {
            ThrowIfZero(stateId, nameof(stateId), "State");
            Inner.OnEnterState(stateId, handler ?? throw new ArgumentNullException(nameof(handler)));
            return this;
        }

        /// <inheritdoc/>
        public IStateMachineBuilder<TState> OnExitState(
            uint stateId,
            Action<ISystemContext, TState> handler)
        {
            ThrowIfZero(stateId, nameof(stateId), "State");
            Inner.OnExitState(stateId, handler ?? throw new ArgumentNullException(nameof(handler)));
            return this;
        }

        /// <inheritdoc/>
        public IStateMachineBuilder<TState> OnTransition(
            Action<ISystemContext, TState, uint, uint> handler)
        {
            Inner.OnTransition(handler ?? throw new ArgumentNullException(nameof(handler)));
            return this;
        }

        /// <inheritdoc/>
        public IStateMachineBuilder<TState> OnBeforeTransition(
            Func<ISystemContext, TState, uint, ServiceResult> guard)
        {
            if (guard == null)
            {
                throw new ArgumentNullException(nameof(guard));
            }
            Inner.AddSourceStateGuard((context, machine, fromStateId) =>
            {
                try
                {
                    return guard(context, machine, fromStateId);
                }
                catch (Exception ex)
                {
                    return new ServiceResult(ex);
                }
            });
            return this;
        }

        /// <inheritdoc/>
        public IStateMachineBuilder<TState> WithCause(
            NodeId methodNodeId,
            uint causeId,
            bool reportExecutable = true)
        {
            if (methodNodeId.IsNull)
            {
                throw new ArgumentNullException(nameof(methodNodeId));
            }
            ThrowIfZero(causeId, nameof(causeId), "Cause");

            // INodeManagerBuilder.Node(NodeId) throws BadNodeIdUnknown when
            // the node cannot be resolved; unlike
            // StateMachineBuilder.WithCause(NodeId) the method may live
            // anywhere in the manager, not only under the machine.
            NodeState? methodNode = m_nodeBuilder.Builder.Node(methodNodeId).Node;
            if (methodNode is not MethodState method)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNodeIdUnknown,
                    "WithCause requires a MethodState node; '{0}' is '{1}'.",
                    methodNodeId,
                    methodNode?.GetType().Name ?? "(not found)");
            }

            // A built-in binding (such as the default cause handler of a program state
            // machine) may be replaced; an application handler may not.
            if (!method.CanBindDefaultOnCall &&
                !ProgramStateMachineState.IsDefaultCauseBinding(method.OnCall))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "Method '{0}' already has an OnCall handler.",
                    method.BrowseName);
            }

            Inner.WithCause(method, causeId, reportExecutable);
            return this;
        }

        /// <inheritdoc/>
        public IStateMachineBuilder<TState> WithTimedTransition(
            uint fromStateId,
            TimeSpan timeout,
            uint causeId)
        {
            ThrowIfZero(fromStateId, nameof(fromStateId), "State");
            ThrowIfZero(causeId, nameof(causeId), "Cause");
            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeout), timeout, "Timeout must be positive.");
            }

            if (m_nodeBuilder.Builder is not NodeManagerBuilder root ||
                root.Simulations == null)
            {
                throw new InvalidOperationException(
                    "WithTimedTransition requires the owning manager to derive " +
                    "from FluentNodeManagerBase. The simulation registry is not " +
                    "available on this manager.");
            }

            if (m_timedCauses == null)
            {
                ISystemContext context = m_nodeBuilder.Builder.Context;
                TimeProvider timeProvider =
                    ((context as ServerSystemContext)?.Server as ITimeProviderProvider)?.TimeProvider
                    ?? TimeProvider.System;
                m_timedCauses = new PolledTimedCauseScheduler<TState>(
                    StateMachine,
                    timeProvider,
                    context.Telemetry.CreateLogger<FluentStateMachineBuilderAdapter<TState>>());

                // Re-arm on every committed transition, including the
                // transitions the scheduler fires itself.
                PolledTimedCauseScheduler<TState> scheduler = m_timedCauses;
                Inner.OnTransition((_, _, _, _) => scheduler.OnTransitionCommitted());

                // Reaches the registry directly rather than through
                // Simulation(...), so it has to register the lifecycle
                // behavior itself — that behavior is what starts the
                // loops and releases them again.
                root.EnsureSimulationLifecycleRegistered();
                root.Simulations
                    .NewSimulation(m_tickInterval)
                    .OnTick(scheduler.OnTick);
            }
            m_timedCauses.Add(fromStateId, timeout, causeId);
            return this;
        }

        /// <inheritdoc/>
        public IStateMachineBuilder<TState> ConfigureStateMachine(Action<TState> configure)
        {
            Inner.ConfigureStateMachine(configure ?? throw new ArgumentNullException(nameof(configure)));
            return this;
        }

        private static void ThrowIfZero(uint id, string parameterName, string kind)
        {
            if (id == 0)
            {
                throw new ArgumentOutOfRangeException(
                    parameterName, id, kind + " ID must be non-zero.");
            }
        }

        private readonly INodeBuilder<TState> m_nodeBuilder;
        private readonly TimeSpan m_tickInterval;
        private PolledTimedCauseScheduler<TState>? m_timedCauses;

        private static readonly TimeSpan s_defaultTickInterval =
            TimeSpan.FromMilliseconds(100);
    }
}
