// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.StateMachines
{
    /// <summary>
    /// Unified fluent builder for Part 16 finite state machines.
    /// Combines two complementary modes in a single API:
    /// </summary>
    /// <typeparam name="TState"></typeparam>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>
    /// <strong>Definition mode</strong> —
    /// <see cref="StateMachineBuilder.Create"/> constructs a new
    /// <see cref="FluentFiniteStateMachineState"/> in the address space
    /// and exposes <see cref="AddState"/> / <see cref="AddTransition"/>
    /// / <see cref="OnCause"/> for declarative table construction.
    /// </description></item>
    /// <item><description>
    /// <strong>Lifecycle mode</strong> —
    /// <see cref="StateMachineBuilder.For{TState}"/> adopts an
    /// already-Created state machine (stack-shipped, generator-emitted,
    /// or vendor) and wires
    /// <see cref="OnEnterState"/> / <see cref="OnExitState"/> /
    /// <see cref="OnTransition"/> / <see cref="OnBeforeTransition"/> /
    /// <see cref="WithCause(NodeId, bool)"/> / <see cref="WithTimedTransition"/>
    /// behavior on top of the existing tables.
    /// </description></item>
    /// </list>
    /// <para>
    /// Both modes share the same lifecycle surface. The first call to
    /// any lifecycle method (or the first access to
    /// <see cref="StateMachine"/>) freezes the underlying definition
    /// holder — subsequent <see cref="AddState"/> / etc. calls throw.
    /// </para>
    /// <para>
    /// Lifecycle hooks remain attached to the state machine. Call
    /// <see cref="StopTimedTransitions"/> when automatic transitions are
    /// no longer needed to retire timers and reject queued callbacks.
    /// </para>
    /// </remarks>
    public sealed class StateMachineBuilder<TState>
        where TState : FiniteStateMachineState
    {
        private readonly TState m_stateMachine;
        private readonly ISystemContext m_context;
        private readonly MutableStateMachineDefinition? m_definition;
        private readonly StateMachineDispatcher<TState> m_dispatcher;

        internal StateMachineBuilder(
            TState stateMachine,
            ISystemContext context,
            MutableStateMachineDefinition? definition,
            NodeId deferredCreateNodeId = default,
            QualifiedName deferredCreateBrowseName = default,
            bool suppressInitialStateAutoSeed = false)
        {
            m_stateMachine = stateMachine
                ?? throw new ArgumentNullException(nameof(stateMachine));
            m_context = context
                ?? throw new ArgumentNullException(nameof(context));
            m_definition = definition;
            m_deferredCreateNodeId = deferredCreateNodeId;
            m_deferredCreateBrowseName = deferredCreateBrowseName;
            m_suppressInitialStateAutoSeed = suppressInitialStateAutoSeed;
            TimeProvider timeProvider =
                ((context as ServerSystemContext)?.Server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            m_dispatcher = new StateMachineDispatcher<TState>(stateMachine, context, timeProvider);
        }

        private readonly NodeId m_deferredCreateNodeId;
        private readonly QualifiedName m_deferredCreateBrowseName;

        /// <summary>
        /// Sub-state-machine child builders suppress the freeze-time
        /// initial-state auto-seed: a sub-SM only receives its initial
        /// state when its parent is in the attached state — Part 16
        /// expects an inactive machine to publish no current state.
        /// </summary>
        private readonly bool m_suppressInitialStateAutoSeed;

        /// <summary>
        /// The underlying state machine. Reading this property freezes
        /// the definition holder (if any).
        /// </summary>
        public TState StateMachine
        {
            get
            {
                FreezeDefinition();
                return m_stateMachine;
            }
        }

        /// <summary>
        /// Stops automatic transitions without removing the state machine.
        /// </summary>
        public void StopTimedTransitions()
        {
            m_dispatcher.StopTimers();
        }

        /// <summary>
        /// Adds a state to the machine. Definition-mode only — the
        /// underlying state machine must be a
        /// <see cref="FluentFiniteStateMachineState"/>.
        /// </summary>
        /// <param name="id">The numeric state id.</param>
        /// <param name="browseName">The browse name.</param>
        /// <param name="isInitial">Whether this is the initial state.</param>
        /// <exception cref="ArgumentException">
        /// <paramref name="browseName"/> is null/empty or
        /// <paramref name="id"/> is already declared.</exception>
        /// <exception cref="InvalidOperationException">
        /// The builder is in lifecycle mode (no definition), the
        /// definition has been frozen, or another state was already
        /// marked initial.</exception>
        public StateMachineBuilder<TState> AddState(
            uint id,
            string browseName,
            bool isInitial = false)
        {
            MutableStateMachineDefinition def = RequireDefinition();
            def.EnsureNotFrozen();

            if (id == 0)
            {
                // 0 is the "no state" sentinel throughout
                // FiniteStateMachineState (GetCurrentStateId, the
                // mapping hooks, UpdateStateVariable) — a state with
                // id 0 could never be entered.
                throw new ArgumentException(
                    "State id 0 is reserved as the \"no state\" sentinel.",
                    nameof(id));
            }

            if (string.IsNullOrEmpty(browseName))
            {
                throw new ArgumentException("Browse name must not be empty.",
                    nameof(browseName));
            }

            foreach (StateMachineStateDefinition existing in def.States)
            {
                if (existing.Id == id)
                {
                    throw new ArgumentException(
                        $"State id {id} is already declared.", nameof(id));
                }
            }

            // Validate BEFORE mutating, so a caller that catches the
            // exception is not left with a phantom state in the holder.
            if (isInitial &&
                def.InitialStateId.HasValue &&
                def.InitialStateId.Value != id)
            {
                throw new InvalidOperationException(
                    "Only one state may be marked as the initial state.");
            }

            def.States.Add(new StateMachineStateDefinition(id, browseName, isInitial));
            if (isInitial)
            {
                def.InitialStateId = id;
            }

            def.Version++;
            return this;
        }

        /// <summary>
        /// Adds a transition between two states. Definition-mode only.
        /// </summary>
        /// <param name="id">The numeric transition id.</param>
        /// <param name="browseName">The browse name.</param>
        /// <param name="from">The from-state id.</param>
        /// <param name="to">The to-state id.</param>
        /// <param name="hasEffect">Whether the transition fires a
        /// <c>TransitionEventType</c>.</param>
        /// <exception cref="ArgumentException">
        /// <paramref name="browseName"/> is null/empty or
        /// <paramref name="id"/> is already declared.</exception>
        public StateMachineBuilder<TState> AddTransition(
            uint id,
            string browseName,
            uint from,
            uint to,
            bool hasEffect = true)
        {
            MutableStateMachineDefinition def = RequireDefinition();
            def.EnsureNotFrozen();

            if (id == 0)
            {
                // 0 is the "no transition" sentinel — see AddState.
                throw new ArgumentException(
                    "Transition id 0 is reserved as the \"no transition\" sentinel.",
                    nameof(id));
            }

            if (string.IsNullOrEmpty(browseName))
            {
                throw new ArgumentException("Browse name must not be empty.",
                    nameof(browseName));
            }

            foreach (StateMachineTransitionDefinition existing in def.Transitions)
            {
                if (existing.Id == id)
                {
                    throw new ArgumentException(
                        $"Transition id {id} is already declared.", nameof(id));
                }
            }

            def.Transitions.Add(new StateMachineTransitionDefinition(
                id, browseName, from, to, hasEffect));
            def.Version++;
            return this;
        }

        /// <summary>
        /// Adds a cause-to-transition mapping. When the method with
        /// the given cause id is invoked while the machine is in the
        /// given from-state, the named transition fires.
        /// Definition-mode only.
        /// </summary>
        public StateMachineBuilder<TState> OnCause(
            uint causeId,
            uint from,
            uint transition)
        {
            MutableStateMachineDefinition def = RequireDefinition();
            def.EnsureNotFrozen();

            def.CauseMappings.Add(new StateMachineCauseMapping(
                causeId, from, transition));
            def.Version++;
            return this;
        }

        /// <summary>
        /// Designates the namespace URI that qualifies the state and
        /// transition numeric NodeIds. Defaults to the standard UA
        /// namespace. Definition-mode only.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// <paramref name="namespaceUri"/> is null or empty.</exception>
        public StateMachineBuilder<TState> UseElementNamespace(string namespaceUri)
        {
            MutableStateMachineDefinition def = RequireDefinition();
            def.EnsureNotFrozen();

            if (string.IsNullOrEmpty(namespaceUri))
            {
                throw new ArgumentException("Namespace URI must not be empty.",
                    nameof(namespaceUri));
            }
            def.ElementNamespaceUri = namespaceUri;
            def.Version++;
            return this;
        }

        /// <summary>
        /// Sets the initial state — applied immediately via
        /// <see cref="FiniteStateMachineState.SetState"/>. Does not
        /// invoke lifecycle handlers (initial state assignment is not
        /// a transition).
        /// </summary>
        public StateMachineBuilder<TState> WithInitialState(uint stateId)
        {
            FreezeDefinition();
            ValidateDefinitionStateExists(stateId);
            m_stateMachine.SetState(m_context, stateId);
            // SetState is not a transition, so no lifecycle handler
            // runs — but a sub-state-machine attached to the initial
            // state still has to activate, whichever order
            // WithInitialState and WithSubStateMachine were called in.
            m_dispatcher.SynchronizeInitialState(m_context, stateId);
            return this;
        }

        /// <summary>
        /// Registers a handler invoked when the state machine enters
        /// the given state. Order within a single transition is
        /// <c>OnExitState(from) → OnTransition(from, to) → OnEnterState(to)</c>.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public StateMachineBuilder<TState> OnEnterState(
            uint stateId,
            Action<ISystemContext, TState> handler)
        {
            if (handler is null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            FreezeDefinition();
            m_dispatcher.AddEnterStateHandler(stateId, handler);
            return this;
        }

        /// <summary>
        /// Async overload of <see cref="OnEnterState"/>. The handler
        /// is invoked fire-and-forget on the thread pool from the sync
        /// transition path, so the handler runs on a fully-async path
        /// (no <c>GetAwaiter().GetResult()</c> / <c>Wait()</c> /
        /// <c>Result</c>) and never blocks the transition. Exceptions
        /// are captured and logged.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
#pragma warning disable RCS1047 // 'Async' suffix marks the registered callback as async, not this registration method.
        public StateMachineBuilder<TState> OnEnterStateAsync(
            uint stateId,
            Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask> handler)
#pragma warning restore RCS1047
        {
            if (handler is null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            FreezeDefinition();
            m_dispatcher.AddEnterStateHandlerAsync(stateId, handler);
            return this;
        }

        /// <summary>
        /// Registers a handler invoked when the state machine leaves
        /// the given state.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public StateMachineBuilder<TState> OnExitState(
            uint stateId,
            Action<ISystemContext, TState> handler)
        {
            if (handler is null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            FreezeDefinition();
            m_dispatcher.AddExitStateHandler(stateId, handler);
            return this;
        }

        /// <summary>
        /// Async overload of <see cref="OnExitState"/>. See
        /// <see cref="OnEnterStateAsync"/> for invocation semantics.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
#pragma warning disable RCS1047 // 'Async' suffix marks the registered callback as async, not this registration method.
        public StateMachineBuilder<TState> OnExitStateAsync(
            uint stateId,
            Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask> handler)
#pragma warning restore RCS1047
        {
            if (handler is null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            FreezeDefinition();
            m_dispatcher.AddExitStateHandlerAsync(stateId, handler);
            return this;
        }

        /// <summary>
        /// Registers a generic transition observer invoked after every
        /// completed transition. Receives the resolved <c>from</c> and
        /// <c>to</c> state ids (extracted from <c>LastState</c> /
        /// <c>CurrentState</c>).
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public StateMachineBuilder<TState> OnTransition(
            Action<ISystemContext, TState, uint, uint> handler)
        {
            if (handler is null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            FreezeDefinition();
            m_dispatcher.AddTransitionObserver(handler);
            return this;
        }

        /// <summary>
        /// Async overload of <see cref="OnTransition"/>. See
        /// <see cref="OnEnterStateAsync"/> for invocation semantics.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
#pragma warning disable RCS1047 // 'Async' suffix marks the registered callback as async, not this registration method.
        public StateMachineBuilder<TState> OnTransitionAsync(
            Func<ISystemContext, TState, uint, uint, CancellationToken, System.Threading.Tasks.ValueTask> handler)
#pragma warning restore RCS1047
        {
            if (handler is null)
            {
                throw new ArgumentNullException(nameof(handler));
            }
            FreezeDefinition();
            m_dispatcher.AddTransitionObserverAsync(handler);
            return this;
        }

        /// <summary>
        /// Registers a pre-transition guard. Returning a non-Good
        /// <see cref="ServiceResult"/> cancels the transition. The
        /// builder guards run BEFORE any pre-existing
        /// <c>OnBeforeTransition</c> delegate the state machine had
        /// when the builder adopted it.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public StateMachineBuilder<TState> OnBeforeTransition(
            Func<ISystemContext, TState, uint, uint, ServiceResult> guard)
        {
            if (guard is null)
            {
                throw new ArgumentNullException(nameof(guard));
            }
            FreezeDefinition();
            m_dispatcher.AddBeforeTransitionGuard(guard);
            return this;
        }

        /// <summary>
        /// Adds a transition-scoped guard. The predicate fires only
        /// when the inbound transition matches
        /// <paramref name="transitionId"/>; returning <c>false</c>
        /// vetoes the transition with
        /// <see cref="StatusCodes.BadUserAccessDenied"/>. Guards
        /// registered via the <c>When*</c> family compose with
        /// <see cref="OnBeforeTransition"/> in registration order —
        /// the first failing guard wins.
        /// </summary>
        public StateMachineBuilder<TState> WhenTransition(
            uint transitionId,
            Func<ISystemContext, TState, bool> predicate)
        {
            return WhenTransition(transitionId, predicate, StatusCodes.BadUserAccessDenied);
        }

        /// <summary>
        /// Overload of <see cref="WhenTransition(uint, Func{ISystemContext, TState, bool})"/>
        /// that lets the caller customize the deny status returned
        /// when the predicate evaluates to <c>false</c>.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public StateMachineBuilder<TState> WhenTransition(
            uint transitionId,
            Func<ISystemContext, TState, bool> predicate,
            ServiceResult denyStatus)
        {
            if (predicate is null)
            {
                throw new ArgumentNullException(nameof(predicate));
            }
            FreezeDefinition();
            m_dispatcher.AddBeforeTransitionGuard((ctx, sm, tid, cid) =>
            {
                if (tid != transitionId)
                {
                    return ServiceResult.Good;
                }
                return predicate(ctx, sm) ? ServiceResult.Good : denyStatus;
            });
            return this;
        }

        /// <summary>
        /// Adds a cause-scoped guard. The predicate fires only when
        /// the inbound cause id matches <paramref name="causeId"/>.
        /// Useful for permission checks on specific method-driven
        /// transitions (e.g. <c>Acknowledge</c>, <c>Suspend</c>).
        /// </summary>
        public StateMachineBuilder<TState> WhenCause(
            uint causeId,
            Func<ISystemContext, TState, bool> predicate)
        {
            return WhenCause(causeId, predicate, StatusCodes.BadUserAccessDenied);
        }

        /// <summary>
        /// Overload of <see cref="WhenCause(uint, Func{ISystemContext, TState, bool})"/>
        /// with a caller-supplied deny status.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public StateMachineBuilder<TState> WhenCause(
            uint causeId,
            Func<ISystemContext, TState, bool> predicate,
            ServiceResult denyStatus)
        {
            if (predicate is null)
            {
                throw new ArgumentNullException(nameof(predicate));
            }
            FreezeDefinition();
            m_dispatcher.AddBeforeTransitionGuard((ctx, sm, tid, cid) =>
            {
                if (cid != causeId)
                {
                    return ServiceResult.Good;
                }
                return predicate(ctx, sm) ? ServiceResult.Good : denyStatus;
            });
            return this;
        }

        /// <summary>
        /// Adds an enter-state-scoped guard. The predicate fires only
        /// when the inbound transition would put the machine into
        /// <paramref name="toStateId"/>. Definition-mode only — the
        /// builder uses its own transition table to resolve the
        /// to-state from the transition id.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The builder is in lifecycle mode (no definition).
        /// </exception>
        public StateMachineBuilder<TState> WhenEnter(
            uint toStateId,
            Func<ISystemContext, TState, bool> predicate)
        {
            return WhenEnter(toStateId, predicate, StatusCodes.BadUserAccessDenied);
        }

        /// <summary>
        /// Overload of <see cref="WhenEnter(uint, Func{ISystemContext, TState, bool})"/>
        /// with a caller-supplied deny status.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="InvalidOperationException"></exception>
        public StateMachineBuilder<TState> WhenEnter(
            uint toStateId,
            Func<ISystemContext, TState, bool> predicate,
            ServiceResult denyStatus)
        {
            if (predicate is null)
            {
                throw new ArgumentNullException(nameof(predicate));
            }
            if (m_definition == null)
            {
                throw new InvalidOperationException(
                    "WhenEnter is only available in definition mode. " +
                    "Use WhenTransition with the relevant transition id " +
                    "in lifecycle mode.");
            }
            FreezeDefinition();
            // Snapshot the matching transitions at registration time;
            // the definition is frozen so this list is stable.
            HashSet<uint> matchingTransitions = [];
            foreach (StateMachineTransitionDefinition t in m_definition.Transitions)
            {
                if (t.ToStateId == toStateId)
                {
                    matchingTransitions.Add(t.Id);
                }
            }
            m_dispatcher.AddBeforeTransitionGuard((ctx, sm, tid, cid) =>
            {
                if (!matchingTransitions.Contains(tid))
                {
                    return ServiceResult.Good;
                }
                return predicate(ctx, sm) ? ServiceResult.Good : denyStatus;
            });
            return this;
        }

        /// <summary>
        /// Adds an exit-state-scoped guard. The predicate fires only
        /// when the inbound transition would leave
        /// <paramref name="fromStateId"/>. Works in both definition
        /// and lifecycle modes — the dispatcher captures the current
        /// state in <c>DispatchBefore</c> and matches against
        /// <paramref name="fromStateId"/>.
        /// </summary>
        public StateMachineBuilder<TState> WhenExit(
            uint fromStateId,
            Func<ISystemContext, TState, bool> predicate)
        {
            return WhenExit(fromStateId, predicate, StatusCodes.BadUserAccessDenied);
        }

        /// <summary>
        /// Overload of <see cref="WhenExit(uint, Func{ISystemContext, TState, bool})"/>
        /// with a caller-supplied deny status.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public StateMachineBuilder<TState> WhenExit(
            uint fromStateId,
            Func<ISystemContext, TState, bool> predicate,
            ServiceResult denyStatus)
        {
            if (predicate is null)
            {
                throw new ArgumentNullException(nameof(predicate));
            }
            FreezeDefinition();
            m_dispatcher.AddBeforeTransitionGuard((ctx, sm, tid, cid) =>
            {
                uint currentFrom = ExtractCurrentStateId(sm);
                if (currentFrom != fromStateId)
                {
                    return ServiceResult.Good;
                }
                return predicate(ctx, sm) ? ServiceResult.Good : denyStatus;
            });
            return this;
        }

        private static uint ExtractCurrentStateId(TState sm)
        {
            NodeId id = sm.CurrentState?.Id?.Value ?? NodeId.Null;
            if (id.IsNull)
            {
                return 0;
            }
            return StateMachineBuilder.ResolveStateId(sm, id);
        }

        /// <summary>
        /// Attaches a sub-state-machine to the parent state identified
        /// by <paramref name="parentStateId"/>. The sub-SM is added as
        /// a <c>HasComponent</c> child of the parent FSM and referenced
        /// by <c>HasSubStateMachine</c> from the parent <em>state</em>
        /// node per Part 16 §4.4.16, configured through the nested
        /// <paramref name="configure"/> builder, and managed by the
        /// dispatcher lifecycle:
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item><description>
        /// When the parent enters <paramref name="parentStateId"/>,
        /// the child sub-SM's <see cref="FluentFiniteStateMachineState.IsSuspended"/>
        /// is set to <c>false</c> and (unless
        /// <paramref name="preserveOnReentry"/> is <c>true</c>) the
        /// child is reset to its declared initial state.
        /// </description></item>
        /// <item><description>
        /// When the parent exits <paramref name="parentStateId"/>,
        /// the child is suspended — subsequent <c>DoTransition</c> /
        /// <c>DoCause</c> calls on the child return
        /// <see cref="StatusCodes.BadInvalidState"/> until the parent
        /// re-enters the attached state.
        /// </description></item>
        /// </list>
        /// <para>
        /// Definition-mode only: the parent must be a
        /// <see cref="FluentFiniteStateMachineState"/>. In lifecycle
        /// mode (when adopting a stack-shipped or vendor FSM) the
        /// sub-SM is already part of the type definition; observe it
        /// through the client-side sub-SM accessors instead.
        /// </para>
        /// <para>
        /// Order-independent with respect to
        /// <see cref="WithInitialState"/>: whichever is called second
        /// brings the sub-SM in line with the parent's current state.
        /// </para>
        /// </remarks>
        /// <param name="parentStateId">The parent state whose entry
        /// activates the sub-SM.</param>
        /// <param name="browseName">The sub-SM's browse name (becomes
        /// the child node's BrowseName).</param>
        /// <param name="configure">Nested builder action that defines
        /// the sub-SM's states, transitions, and behavior.</param>
        /// <param name="preserveOnReentry">When <c>true</c>, the
        /// sub-SM retains its last state across parent re-entries;
        /// otherwise it resets to its declared initial state.</param>
        /// <exception cref="InvalidOperationException">
        /// Definition-mode only — the builder must own a
        /// <see cref="FluentFiniteStateMachineState"/>.
        /// </exception>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentException"></exception>
        public StateMachineBuilder<TState> WithSubStateMachine(
            uint parentStateId,
            QualifiedName browseName,
            Action<StateMachineBuilder<FluentFiniteStateMachineState>> configure,
            bool preserveOnReentry = false)
        {
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }
            if (browseName.IsNull)
            {
                throw new ArgumentException(
                    "Browse name must not be null.", nameof(browseName));
            }
            if (m_definition == null)
            {
                throw new InvalidOperationException(
                    "WithSubStateMachine is only available in definition " +
                    "mode (use StateMachineBuilder.Create). Lifecycle-mode " +
                    "FSMs already declare their sub-state-machines as part " +
                    "of the type definition.");
            }

            FreezeDefinition();
            ValidateDefinitionStateExists(parentStateId);

            // The sub-SM's NodeId is composed the same way as the
            // element NodeIds, so its browse name must not collide with
            // a declared state or transition (or a repeated sub-SM).
            foreach (StateMachineStateDefinition s in m_definition.States)
            {
                if (string.Equals(s.BrowseName, browseName.Name, StringComparison.Ordinal) ||
                    string.Equals(
                        s.BrowseName + "_" + BrowseNames.StateNumber,
                        browseName.Name,
                        StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"Sub-state-machine browse name '{browseName.Name}' " +
                        "collides with a declared state or its " +
                        "StateNumber property.", nameof(browseName));
                }
            }
            foreach (StateMachineTransitionDefinition t in m_definition.Transitions)
            {
                if (string.Equals(t.BrowseName, browseName.Name, StringComparison.Ordinal) ||
                    string.Equals(
                        t.BrowseName + "_" + BrowseNames.TransitionNumber,
                        browseName.Name,
                        StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"Sub-state-machine browse name '{browseName.Name}' " +
                        "collides with a declared transition or its " +
                        "TransitionNumber property.", nameof(browseName));
                }
            }

            // The parent state node carries the HasSubStateMachine
            // reference, so it has to exist. FreezeDefinition creates
            // the parent, whose OnAfterCreate materializes the states.
            if (m_stateMachine is not FluentFiniteStateMachineState parentFsm)
            {
                throw new InvalidOperationException(
                    "WithSubStateMachine requires a builder that owns a " +
                    "FluentFiniteStateMachineState (use StateMachineBuilder.Create).");
            }
            BaseObjectState parentStateNode = parentFsm.FindStateNode(parentStateId)
                ?? throw new InvalidOperationException(
                    $"No state node was materialized for state {parentStateId}; " +
                    "the parent state machine must be created before a " +
                    "sub-state-machine can be attached to one of its states.");

            // Configure the sub-SM through a nested builder. The
            // sub-SM's NodeId is derived from the parent's NodeId so
            // it lives under the parent in the address space. Creation
            // is deferred to the child's own FreezeDefinition so its
            // states are declared by the time they are materialized.
            var subHolder = new MutableStateMachineDefinition();
            var child =
                FluentFiniteStateMachineState.CreateWithHolder(m_stateMachine, subHolder);
            NodeId childNodeId = m_stateMachine.NodeId.IsNull
                ? new NodeId(Guid.NewGuid())
                : ComposeChildNodeId(m_stateMachine.NodeId, browseName);

            // A repeated sub-SM browse name composes the same child
            // NodeId — reject it before wiring anything. The BrowseName
            // comparison backstops the NodeId one for machines whose
            // children were renumbered by a NodeId factory (or created
            // without a NodeId), where the composed id never matches.
            var existingChildren = new List<BaseInstanceState>();
            m_stateMachine.GetChildren(m_context, existingChildren);
            if (existingChildren.Exists(
                c => c.NodeId == childNodeId || c.BrowseName == browseName))
            {
                throw new ArgumentException(
                    $"A child with browse name '{browseName.Name}' already " +
                    "exists on the state machine.", nameof(browseName));
            }

            var childBuilder = new StateMachineBuilder<FluentFiniteStateMachineState>(
                child, m_context, subHolder,
                deferredCreateNodeId: childNodeId,
                deferredCreateBrowseName: browseName,
                suppressInitialStateAutoSeed: true);
            configure(childBuilder);
            // Read StateMachine to freeze the child's definition and
            // ensure it is fully constructed.
            FluentFiniteStateMachineState materializedChild = childBuilder.StateMachine;

            // HasSubStateMachine is non-hierarchical, so it cannot
            // double as the parent/child reference — the sub-SM is a
            // HasComponent child (matching the standard NodeSets) and
            // the spec reference hangs off the parent state node.
            materializedChild.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            m_stateMachine.AddChild(materializedChild);
            parentStateNode.AddReference(
                ReferenceTypeIds.HasSubStateMachine,
                false,
                materializedChild.NodeId);
            materializedChild.AddReference(
                ReferenceTypeIds.HasSubStateMachine,
                true,
                parentStateNode.NodeId);

            return BindSubStateMachineCore(
                parentStateId, childBuilder, subHolder.InitialStateId ?? 0, preserveOnReentry);
        }

        /// <summary>
        /// Binds an already modelled child machine to a state of a generated or standard parent machine.
        /// </summary>
        /// <typeparam name="TChild">The generated or declarative child state-machine type.</typeparam>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="child"/> is <see langword="null"/>.
        /// </exception>
        /// <remarks>
        /// The information model must declare HasSubStateMachine on the parent state.
        /// This method attaches execution behavior without modifying shared type definitions.
        /// Preserve on reentry is appropriate for a Program's suspend/resume path.
        /// </remarks>
        public StateMachineBuilder<TState> BindSubStateMachine<TChild>(
            uint parentStateId,
            StateMachineBuilder<TChild> child,
            uint initialChildStateId,
            bool preserveOnReentry = false)
            where TChild : FiniteStateMachineState
        {
            if (child is null)
            {
                throw new ArgumentNullException(nameof(child));
            }
            FreezeDefinition();
            if (!ReferenceEquals(child.StateMachine.Parent, m_stateMachine))
            {
                throw new ArgumentException("The nested machine must be a child of this parent.", nameof(child));
            }
            if (!m_stateMachine.IsKnownState(parentStateId))
            {
                throw new ArgumentOutOfRangeException(nameof(parentStateId));
            }
            if (!child.StateMachine.IsKnownState(initialChildStateId))
            {
                throw new ArgumentOutOfRangeException(nameof(initialChildStateId));
            }
            return BindSubStateMachineCore(parentStateId, child, initialChildStateId, preserveOnReentry);
        }

        private StateMachineBuilder<TState> BindSubStateMachineCore<TChild>(
            uint parentStateId,
            StateMachineBuilder<TChild> childBuilder,
            uint initialChildStateId,
            bool preserveOnReentry)
            where TChild : FiniteStateMachineState
        {
            TChild materializedChild = childBuilder.StateMachine;
            int resetOnNextActivation = 0;
            m_stateMachine.SubStateResetting += () =>
            {
                Interlocked.Exchange(ref resetOnNextActivation, 1);
                materializedChild.ResetSubStates();
            };
            // One rule brings the sub-SM in line with the parent's
            // state, shared by all three activation paths: attach time
            // (covering WithInitialState BEFORE this call), the
            // initial-state synchronizer (WithInitialState AFTER — it
            // goes through SetState, which fires no enter handler), and
            // the enter-state handler for real transitions. A
            // preserveOnReentry child keeps its state across
            // re-activations but is still seeded the first time it
            // activates with no state at all.
            void SyncChildToParentState(ISystemContext ctx, uint parentCurrentStateId)
            {
                bool attached = parentCurrentStateId == parentStateId;
                if (!attached)
                {
                    // Part 16: an inactive sub-SM's state variables read
                    // Bad_StateNotActive (applied by SetSuspended). A
                    // preserveOnReentry child additionally keeps its
                    // internal state for the next activation.
                    if (!preserveOnReentry)
                    {
                        materializedChild.SetState(ctx, 0);
                    }
                    childBuilder.m_dispatcher.SynchronizeInitialState(ctx, 0);
                    SetChildActive(ctx, false);
                    return;
                }

                SetChildActive(ctx, true);
                if (initialChildStateId == 0)
                {
                    return;
                }
                bool childHasState =
                    !(materializedChild.CurrentState?.Value.IsNullOrEmpty ?? true);
                if (Interlocked.Exchange(ref resetOnNextActivation, 0) != 0 ||
                    !preserveOnReentry ||
                    !childHasState)
                {
                    materializedChild.SetState(ctx, initialChildStateId);
                    materializedChild.PublishChanges(ctx, materializedChild);
                }
                childBuilder.m_dispatcher.SynchronizeInitialState(
                    ctx,
                    StateMachineBuilder.ResolveStateId(
                        materializedChild,
                        materializedChild.CurrentState?.Id?.Value ?? NodeId.Null));
            }

            SyncChildToParentState(m_context, ExtractCurrentStateId(m_stateMachine));
            m_dispatcher.AddInitialStateSynchronizer(SyncChildToParentState);
            m_stateMachine.InitialStateSynchronization += SyncChildToParentState;

            async ValueTask SyncChildToParentStateAsync(ISystemContext ctx, uint parentCurrentStateId)
            {
                bool attached = parentCurrentStateId == parentStateId;
                uint? selectedState = null;
                if (!attached)
                {
                    if (!preserveOnReentry)
                    {
                        selectedState = 0;
                    }
                }
                else if (initialChildStateId != 0)
                {
                    bool childHasState = !(materializedChild.CurrentState?.Value.IsNullOrEmpty ?? true);
                    if (Interlocked.Exchange(ref resetOnNextActivation, 0) != 0 ||
                        !preserveOnReentry ||
                        !childHasState)
                    {
                        selectedState = initialChildStateId;
                    }
                }
                if (materializedChild is FluentFiniteStateMachineState fluent)
                {
                    await fluent.SetSuspendedAsync(ctx, !attached, selectedState).ConfigureAwait(false);
                }
                else
                {
                    await materializedChild.SetStateAndActiveAsync(ctx, selectedState, attached)
                        .ConfigureAwait(false);
                }
            }

            m_stateMachine.InitialStateSynchronizationAsync += SyncChildToParentStateAsync;

            void ScheduleChildSynchronization(ISystemContext ctx, TState parent)
            {
                parent.ScheduleTransitionCompletion(materializedChild.NodeId, () =>
                {
                    // A child handler can advance the parent while an earlier completion is pending.
                    if (ExtractCurrentStateId(parent) == parentStateId)
                    {
                        SyncChildToParentState(ctx, parentStateId);
                    }
                    else
                    {
                        childBuilder.m_dispatcher.SynchronizeInitialState(ctx, 0);
                        SetChildActive(ctx, false);
                    }
                });
            }

            m_dispatcher.AddTransitionSynchronizer((ctx, parent, from, to) =>
            {
                if (from == parentStateId || to == parentStateId)
                {
                    ScheduleChildSynchronization(ctx, parent);
                }
            });

            m_dispatcher.AddAsyncTransitionSynchronizer((ctx, parent, from, to) =>
            {
                if (from == parentStateId || to == parentStateId)
                {
                    parent.ScheduleAsyncTransitionCompletion(
                        materializedChild.NodeId,
                        () => SyncChildToParentStateAsync(ctx, ExtractCurrentStateId(parent)));
                }
            });

            return this;

            void SetChildActive(ISystemContext context, bool active)
            {
                if (materializedChild is FluentFiniteStateMachineState fluent)
                {
                    fluent.SetSuspended(context, !active);
                }
                else
                {
                    materializedChild.SetActive(context, active);
                }
            }
        }

        private static NodeId ComposeChildNodeId(NodeId parentNodeId, QualifiedName browseName)
        {
            // Derive a deterministic child NodeId from the parent
            // and the child's browse name so multiple
            // WithSubStateMachine calls produce stable, distinct ids.
            return FluentFiniteStateMachineState.ComposeElementNodeId(
                parentNodeId,
                browseName.Name ?? "Child",
                parentNodeId.NamespaceIndex);
        }

        /// <summary>
        /// Binds an inbound method call on the given method node to
        /// the cause-processing pipeline. The cause id is derived from
        /// <paramref name="methodNodeId"/>'s numeric identifier (the
        /// OPC UA convention). The cause-to-transition mapping must
        /// already exist on the state machine — either via
        /// <see cref="OnCause"/> (definition mode) or hardcoded in a
        /// stack/vendor subclass.
        /// </summary>
        /// <param name="methodNodeId">The method node whose
        /// <c>OnCall</c> handler will be installed.</param>
        /// <param name="reportExecutable">When <c>true</c> (the
        /// default) the method's <c>Executable</c> and
        /// <c>UserExecutable</c> attributes are answered from
        /// <see cref="FiniteStateMachineState.IsCausePermitted"/>, so a
        /// client can see which causes apply in the current state and a
        /// call made anyway is refused with <c>Bad_NotExecutable</c>
        /// (Part 4 §5.11.2). Pass <c>false</c> for servers that
        /// deliberately keep the method executable at all times and
        /// answer at call time instead.</param>
        /// <exception cref="ArgumentException">
        /// <paramref name="methodNodeId"/> is null, has a non-numeric
        /// identifier, or could not be resolved to a child method
        /// of the state machine.
        /// </exception>
        public StateMachineBuilder<TState> WithCause(
            NodeId methodNodeId,
            bool reportExecutable = true)
        {
            FreezeDefinition();

            if (methodNodeId.IsNull)
            {
                throw new ArgumentException(
                    "Method node id must not be null.",
                    nameof(methodNodeId));
            }

            if (!methodNodeId.TryGetValue(out uint causeId))
            {
                throw new ArgumentException(
                    "Method node id must have a numeric identifier; " +
                    $"got '{methodNodeId.IdentifierAsString}' " +
                    $"(type {methodNodeId.IdType}).",
                    nameof(methodNodeId));
            }

            MethodState? method = FindMethodInTree(m_stateMachine, methodNodeId) ??
                throw new ArgumentException(
                    $"Method '{methodNodeId}' not found among the state " +
                    "machine's children.",
                    nameof(methodNodeId));

            InstallCause(method, causeId, reportExecutable);
            return this;
        }

        /// <summary>
        /// Binds an inbound call on <paramref name="method"/> to
        /// <c>FiniteStateMachineState.DoCause</c> with an explicit
        /// <paramref name="causeId"/>. Use this overload when the method
        /// node is not a child of the state machine, or when its NodeId
        /// does not carry the cause id (string or GUID NodeIds, or a
        /// vendor cause numbering). The cause-to-transition mapping must
        /// already exist on the state machine.
        /// </summary>
        /// <param name="method">The method node whose
        /// <c>OnCall</c> handler will be installed.</param>
        /// <param name="causeId">The internal cause id (for example
        /// <c>Methods.ProgramStateMachineType_Start</c>).</param>
        /// <param name="reportExecutable">See
        /// <see cref="WithCause(NodeId, bool)"/>.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="method"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="causeId"/> is zero.</exception>
        public StateMachineBuilder<TState> WithCause(
            MethodState method,
            uint causeId,
            bool reportExecutable = true)
        {
            if (method is null)
            {
                throw new ArgumentNullException(nameof(method));
            }
            if (causeId == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(causeId), causeId, "Cause ID must be non-zero.");
            }
            FreezeDefinition();
            InstallCause(method, causeId, reportExecutable);
            return this;
        }

        private void InstallCause(MethodState method, uint causeId, bool reportExecutable)
        {
            m_dispatcher.InstallCauseMethod(method, causeId, reportExecutable);

            // Part 16 §4.4.11: every transition this cause can trigger
            // gets a HasCause reference to the method node. Only
            // definition mode knows the cause-to-transition mapping;
            // lifecycle-mode FSMs declare it in their type definition.
            if (m_stateMachine is FluentFiniteStateMachineState fluent)
            {
                fluent.AddCauseReferences(causeId, method);
            }
        }

        /// <summary>
        /// Registers an automatic cause that fires after the machine has
        /// been in <paramref name="fromStateId"/> for at least
        /// <paramref name="timeout"/>. Unlike
        /// <see cref="WithTimedTransition"/> the transition is resolved
        /// from the machine's cause mappings
        /// (<c>FiniteStateMachineState.DoCause</c>), so the same cause a
        /// client could call fires automatically. The timer arms and
        /// cancels exactly like <see cref="WithTimedTransition"/>.
        /// </summary>
        /// <param name="fromStateId">The state whose entry arms the
        /// timer.</param>
        /// <param name="timeout">The duration to wait before firing
        /// the cause.</param>
        /// <param name="causeId">The cause to fire.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="timeout"/> is zero or negative, or
        /// <paramref name="causeId"/> is zero.</exception>
        /// <exception cref="InvalidOperationException">
        /// In definition mode, <paramref name="fromStateId"/> is not a
        /// declared state.</exception>
        public StateMachineBuilder<TState> WithTimedCause(
            uint fromStateId,
            TimeSpan timeout,
            uint causeId)
        {
            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout),
                    "Timeout must be positive.");
            }
            if (causeId == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(causeId), causeId, "Cause ID must be non-zero.");
            }
            FreezeDefinition();
            ValidateDefinitionStateExists(fromStateId);
            m_dispatcher.AddTimedTransition(
                fromStateId, timeout, transitionId: 0, causeId);
            return this;
        }

        /// <summary>
        /// Registers a guard that runs AFTER the machine's pre-existing
        /// <c>OnBeforeTransition</c> handler and receives the captured
        /// source state. Backs the Fluent
        /// <see cref="Fluent.IStateMachineBuilder{TState}.OnBeforeTransition"/>
        /// contract, which differs from <see cref="OnBeforeTransition"/>
        /// in both order and arguments.
        /// </summary>
        internal void AddSourceStateGuard(
            Func<ISystemContext, TState, uint, ServiceResult> guard)
        {
            FreezeDefinition();
            m_dispatcher.AddSourceStateGuard(guard);
        }

        /// <summary>
        /// Registers an automatic transition that fires after the
        /// machine has been in <paramref name="fromStateId"/> for at
        /// least <paramref name="timeout"/>. The timer is armed on
        /// entry into <paramref name="fromStateId"/> and cancelled on
        /// exit; multiple entries re-arm a fresh timer.
        /// </summary>
        /// <param name="fromStateId">The state whose entry arms the
        /// timer.</param>
        /// <param name="timeout">The duration to wait before firing
        /// the transition.</param>
        /// <param name="transitionId">The transition to fire when the
        /// timer expires — driven via
        /// <c>FiniteStateMachineState.DoTransition</c>.</param>
        /// <param name="causeId">The cause id reported in the audit
        /// event (0 if no human-meaningful cause).</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="timeout"/> is zero or negative.</exception>
        public StateMachineBuilder<TState> WithTimedTransition(
            uint fromStateId,
            TimeSpan timeout,
            uint transitionId,
            uint causeId = 0)
        {
            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout),
                    "Timeout must be positive.");
            }
            FreezeDefinition();
            ValidateTimedTransition(fromStateId, transitionId);
            m_dispatcher.AddTimedTransition(
                fromStateId, timeout, transitionId, causeId);
            return this;
        }

        private void ValidateTimedTransition(uint fromStateId, uint transitionId)
        {
            // Validate only when the builder owns the definition. For
            // lifecycle-mode (For()) we can't reach the FSM's protected
            // tables — the caller is responsible.
            if (m_definition == null)
            {
                return;
            }

            bool fromOk = false;
            foreach (StateMachineStateDefinition s in m_definition.States)
            {
                if (s.Id == fromStateId)
                {
                    fromOk = true;
                    break;
                }
            }
            if (!fromOk)
            {
                throw new InvalidOperationException(
                    "Timed transition references unknown from-state " +
                    $"{fromStateId}.");
            }

            bool transitionOk = false;
            foreach (StateMachineTransitionDefinition t in m_definition.Transitions)
            {
                if (t.Id == transitionId)
                {
                    if (t.FromStateId != fromStateId)
                    {
                        throw new InvalidOperationException(
                            $"Timed transition {transitionId} declares " +
                            $"from-state {t.FromStateId} but was " +
                            $"registered with fromStateId={fromStateId}.");
                    }
                    transitionOk = true;
                    break;
                }
            }
            if (!transitionOk)
            {
                throw new InvalidOperationException(
                    "Timed transition references unknown transition " +
                    $"{transitionId}.");
            }
        }

        /// <summary>
        /// Escape hatch — invokes <paramref name="configure"/> with the
        /// underlying state machine. Useful for setting properties or
        /// invoking generated-type setters that the builder does not
        /// surface directly.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public StateMachineBuilder<TState> ConfigureStateMachine(
            Action<TState> configure)
        {
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }
            FreezeDefinition();
            configure(m_stateMachine);
            return this;
        }

        private MutableStateMachineDefinition RequireDefinition()
        {
            if (m_definition == null)
            {
                throw new InvalidOperationException(
                    "Definition-mode methods (AddState / AddTransition / " +
                    "OnCause / UseElementNamespace) are only available " +
                    "when the builder owns the state-machine definition. " +
                    "Use StateMachineBuilder.Create(...) to create a " +
                    "FluentFiniteStateMachineState, or stick to lifecycle " +
                    "methods (OnEnterState / WithCause / ...) when " +
                    "wrapping an existing state machine via " +
                    "StateMachineBuilder.For(...).");
            }
            return m_definition;
        }

        private void FreezeDefinition()
        {
            if (m_definition != null && !m_definition.Frozen)
            {
                ValidateDefinition(m_definition);
                m_definition.Frozen = true;
                m_definition.Version++;

                // For definition-mode builders the FSM has not yet been
                // added to the address space — we defer
                // NodeState.Create() until freeze so callers can use
                // UseElementNamespace() to override the element
                // namespace URI before OnAfterCreate caches the
                // namespace index.
                if (!m_deferredCreateNodeId.IsNull && !m_deferredCreateBrowseName.IsNull)
                {
                    m_stateMachine.Create(
                        m_context,
                        m_deferredCreateNodeId,
                        m_deferredCreateBrowseName,
                        new LocalizedText(m_deferredCreateBrowseName.Name),
                        true);
                }

                // A state declared with isInitial: true is applied as
                // soon as the machine exists — otherwise a definition
                // that never calls WithInitialState (the documented
                // minimal example) is built with no current state and
                // can never transition. Sub-SM child builders opt out:
                // their initial state is applied only when the parent
                // is in the attached state.
                if (!m_suppressInitialStateAutoSeed &&
                    m_definition.InitialStateId is uint declaredInitialState)
                {
                    m_stateMachine.SetState(m_context, declaredInitialState);
                    m_dispatcher.SynchronizeInitialState(
                        m_context, declaredInitialState);
                }
            }
        }

        private void ValidateDefinitionStateExists(uint stateId)
        {
            if (m_definition == null)
            {
                return;
            }

            foreach (StateMachineStateDefinition s in m_definition.States)
            {
                if (s.Id == stateId)
                {
                    return;
                }
            }
            throw new InvalidOperationException(
                $"State {stateId} is not declared. Call AddState to " +
                "declare it first.");
        }

        private static void ValidateDefinition(MutableStateMachineDefinition def)
        {
            if (def.States.Count == 0)
            {
                throw new InvalidOperationException(
                    "At least one state must be declared before the " +
                    "definition is frozen.");
            }

            // Element NodeIds are derived from browse names — both the
            // element node ("{owner}_{name}") and its number property
            // ("{owner}_{name}_{StateNumber|TransitionNumber}") — so the
            // full set of derived name suffixes must be unique, or two
            // nodes would mint the same NodeId (e.g. a state "A" and a
            // transition "A_StateNumber").
            var elementNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (StateMachineStateDefinition s in def.States)
            {
                ValidateElementName(
                    elementNames, s.BrowseName, BrowseNames.StateNumber, "State");
            }
            foreach (StateMachineTransitionDefinition t in def.Transitions)
            {
                ValidateElementName(
                    elementNames, t.BrowseName, BrowseNames.TransitionNumber, "Transition");
            }

            var stateIds = new HashSet<uint>();
            foreach (StateMachineStateDefinition s in def.States)
            {
                stateIds.Add(s.Id);
            }

            foreach (StateMachineTransitionDefinition t in def.Transitions)
            {
                if (!stateIds.Contains(t.FromStateId))
                {
                    throw new InvalidOperationException(
                        $"Transition '{t.BrowseName}' references unknown " +
                        $"from-state {t.FromStateId}.");
                }
                if (!stateIds.Contains(t.ToStateId))
                {
                    throw new InvalidOperationException(
                        $"Transition '{t.BrowseName}' references unknown " +
                        $"to-state {t.ToStateId}.");
                }
            }

            var transitionIds = new HashSet<uint>();
            foreach (StateMachineTransitionDefinition t in def.Transitions)
            {
                transitionIds.Add(t.Id);
            }

            foreach (StateMachineCauseMapping c in def.CauseMappings)
            {
                if (!stateIds.Contains(c.FromStateId))
                {
                    throw new InvalidOperationException(
                        "Cause mapping references unknown from-state " +
                        $"{c.FromStateId}.");
                }
                if (!transitionIds.Contains(c.TransitionId))
                {
                    throw new InvalidOperationException(
                        "Cause mapping references unknown transition " +
                        $"{c.TransitionId}.");
                }
            }

            // Detect duplicate cause mappings — only the first match
            // would ever fire, so silently shadowed mappings are an
            // authoring bug.
            var seenCauseKeys = new HashSet<(uint, uint)>();
            foreach (StateMachineCauseMapping c in def.CauseMappings)
            {
                if (!seenCauseKeys.Add((c.CauseId, c.FromStateId)))
                {
                    throw new InvalidOperationException(
                        "Duplicate cause mapping for causeId=" +
                        $"{c.CauseId}, fromState={c.FromStateId} — " +
                        "subsequent mappings would be silently " +
                        "shadowed by the first.");
                }
            }
        }

        /// <summary>
        /// The browse names of the standard FiniteStateMachineType
        /// children the fluent machine materializes alongside its
        /// element nodes — a state or transition may not shadow them.
        /// </summary>
        private static readonly string[] s_reservedElementNames =
        [
            BrowseNames.CurrentState,
            BrowseNames.LastTransition,
            BrowseNames.AvailableStates,
            BrowseNames.AvailableTransitions
        ];

        private static void ValidateElementName(
            HashSet<string> seenNames,
            string browseName,
            string numberBrowseName,
            string elementKind)
        {
            if (Array.IndexOf(s_reservedElementNames, browseName) >= 0)
            {
                throw new InvalidOperationException(
                    $"{elementKind} browse name '{browseName}' shadows a " +
                    "standard FiniteStateMachineType child.");
            }
            if (!seenNames.Add(browseName))
            {
                throw new InvalidOperationException(
                    $"{elementKind} browse name '{browseName}' collides " +
                    "with another element or an element's number " +
                    "property — element NodeIds are derived from browse " +
                    "names, so the derived names must be unique.");
            }
            // Reserve the number-property suffix too, so no later
            // element can claim the NodeId this element's StateNumber /
            // TransitionNumber property will be minted with.
            if (!seenNames.Add(browseName + "_" + numberBrowseName))
            {
                throw new InvalidOperationException(
                    $"{elementKind} browse name '{browseName}' derives a " +
                    $"number-property NodeId ('{browseName}_{numberBrowseName}') " +
                    "that collides with another element — element NodeIds " +
                    "are derived from browse names, so the derived names " +
                    "must be unique.");
            }
        }

        private static MethodState? FindMethodInTree(
            NodeState root, NodeId methodNodeId)
        {
            var children = new List<BaseInstanceState>();
            root.GetChildren(null!, children);
            foreach (BaseInstanceState child in children)
            {
                if (child is MethodState method &&
                    method.NodeId == methodNodeId)
                {
                    return method;
                }
                MethodState? nested = FindMethodInTree(child, methodNodeId);
                if (nested != null)
                {
                    return nested;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Static facade for <see cref="StateMachineBuilder{TState}"/>.
    /// </summary>
    public static class StateMachineBuilder
    {
        /// <summary>
        /// Creates a new <see cref="FluentFiniteStateMachineState"/>
        /// in the address space and returns a builder ready for
        /// definition-mode chaining
        /// (<see cref="StateMachineBuilder{TState}.AddState"/> /
        /// <see cref="StateMachineBuilder{TState}.AddTransition"/> /
        /// <see cref="StateMachineBuilder{TState}.OnCause"/>).
        /// </summary>
        /// <param name="parent">The parent node (may be <c>null</c>
        /// for stand-alone machines).</param>
        /// <param name="context">The system context used for the
        /// underlying <see cref="NodeState.Create(ISystemContext, NodeId, QualifiedName, LocalizedText, bool)"/> call.</param>
        /// <param name="nodeId">The state machine's NodeId.</param>
        /// <param name="browseName">The state machine's browse
        /// name.</param>
        /// <exception cref="ArgumentException">
        /// <paramref name="nodeId"/> or <paramref name="browseName"/>
        /// is null.</exception>
        /// <exception cref="ArgumentNullException"></exception>
        public static StateMachineBuilder<FluentFiniteStateMachineState> Create(
            NodeState? parent,
            ISystemContext context,
            NodeId nodeId,
            QualifiedName browseName)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (nodeId.IsNull)
            {
                throw new ArgumentException(
                    "NodeId must not be null.", nameof(nodeId));
            }
            if (browseName.IsNull)
            {
                throw new ArgumentException(
                    "Browse name must not be null.", nameof(browseName));
            }

            var holder = new MutableStateMachineDefinition();
            var sm =
                FluentFiniteStateMachineState.CreateWithHolder(parent!, holder);
            // Defer sm.Create() until FreezeDefinition() so that
            // UseElementNamespace() called between Create() and the
            // first lifecycle method takes effect — OnAfterCreate
            // caches ElementNamespaceIndex from ElementNamespaceUri.
            return new StateMachineBuilder<FluentFiniteStateMachineState>(
                sm, context, holder,
                deferredCreateNodeId: nodeId,
                deferredCreateBrowseName: browseName);
        }

        /// <summary>
        /// Adopts an existing, already-Created
        /// <see cref="FiniteStateMachineState"/> instance and returns a
        /// builder ready for lifecycle-mode chaining. Definition
        /// methods (<see cref="StateMachineBuilder{TState}.AddState"/>
        /// etc.) throw <see cref="InvalidOperationException"/> in this
        /// mode.
        /// </summary>
        /// <typeparam name="TState">The concrete
        /// <see cref="FiniteStateMachineState"/> subclass of the
        /// existing state machine.</typeparam>
        /// <param name="stateMachine">The pre-existing state machine
        /// (e.g. a <c>ShelvedStateMachineState</c> or a
        /// generator-emitted vendor type).</param>
        /// <param name="context">The system context used to drive
        /// auto-transitions and method dispatch.</param>
        /// <exception cref="ArgumentNullException"></exception>
        public static StateMachineBuilder<TState> For<TState>(
            TState stateMachine,
            ISystemContext context)
            where TState : FiniteStateMachineState
        {
            if (stateMachine is null)
            {
                throw new ArgumentNullException(nameof(stateMachine));
            }
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            return new StateMachineBuilder<TState>(stateMachine, context, null);
        }

        /// <summary>
        /// Resolves a <c>CurrentState/Id</c> NodeId to the numeric state
        /// id: first through the machine's own mapping (so materialized
        /// state NodeIds resolve), then — for lifecycle-mode machines
        /// whose state variable is written by an external dispatcher in
        /// a namespace the machine does not know about — by the
        /// namespace-agnostic numeric convention the builder has always
        /// honoured.
        /// </summary>
        internal static uint ResolveStateId(
            FiniteStateMachineState sm,
            NodeId nodeId)
        {
            uint stateId = sm.GetStateId(nodeId);
            if (stateId != 0)
            {
                return stateId;
            }
            return nodeId.TryGetValue(out uint numericId) ? numericId : 0;
        }
    }

    /// <summary>
    /// Internal dispatcher that wires builder-collected handlers onto
    /// the state machine's <c>OnBefore/AfterTransition</c> delegates,
    /// resolves the <c>from</c>/<c>to</c> numeric state ids from
    /// <c>LastState</c>/<c>CurrentState</c>, and owns the per-state
    /// timed-transition registry.
    /// </summary>
    /// <typeparam name="TState">The concrete
    /// <see cref="FiniteStateMachineState"/> subclass the dispatcher
    /// wraps.</typeparam>
    internal sealed class StateMachineDispatcher<TState>
        where TState : FiniteStateMachineState
    {
        private readonly TState m_stateMachine;
        private readonly ISystemContext m_context;
        private readonly TimeProvider m_timeProvider;
        private readonly Dictionary<uint, List<Action<ISystemContext, TState>>> m_enterHandlers = [];
        private readonly List<Action<ISystemContext, uint>> m_initialStateSynchronizers = [];
        private readonly List<Action<ISystemContext, TState, uint, uint>> m_transitionSynchronizers = [];
        private readonly Dictionary<uint, List<Action<ISystemContext, TState>>> m_exitHandlers = [];
        private readonly List<Action<ISystemContext, TState, uint, uint>> m_transitionObservers = [];
        private readonly List<Func<ISystemContext, TState, uint, uint, ServiceResult>> m_guards = [];

        /// <summary>
        /// Guards evaluated after the original pre-transition callback with the captured source state.
        /// </summary>
        private readonly List<Func<ISystemContext, TState, uint, ServiceResult>> m_sourceStateGuards = [];
        private readonly Dictionary<uint, TimedTransitionEntry> m_timedTransitions = [];

        /// <summary>
        /// Async observer counterparts. Scheduled fire-and-forget from
        /// the sync transition path (which itself remains sync since
        /// FiniteStateMachineState.DoTransition is sync). Each invocation
        /// runs on the thread pool with ConfigureAwait(false), so no
        /// sync-over-async wait occurs anywhere; exceptions are
        /// captured and logged through the dispatcher logger in line with the
        /// existing SafeInvoke pattern.
        /// </summary>
        private readonly Dictionary<uint,
            List<Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask>>>
                m_enterHandlersAsync = [];

        private readonly Dictionary<uint,
            List<Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask>>>
                m_exitHandlersAsync = [];

        private readonly
            List<Func<ISystemContext, TState, uint, uint, CancellationToken, System.Threading.Tasks.ValueTask>>
                m_transitionObserversAsync = [];

        /// <summary>
        /// Preserves the machine's callback factory for composition with builder callbacks.
        /// Captured when this dispatcher installs itself, so a dispatcher installed earlier
        /// on the same machine is composed rather than overwritten.
        /// </summary>
        private StateMachineTransitionCallbackFactory? m_originalCallbacks;

        /// <summary>
        /// Preserves native asynchronous coordination installed before this dispatcher.
        /// Captured when this dispatcher installs itself.
        /// </summary>
        private StateMachineAsyncTransitionCallbackFactory? m_originalAsyncCallbacks;

        /// <summary>
        /// Schedules native hierarchical synchronization for an admitted asynchronous transition.
        /// </summary>
        private readonly List<Action<ISystemContext, TState, uint, uint>> m_transitionSynchronizersAsync = [];

        /// <summary>
        /// Protects timed-transition registrations and their shutdown state.
        /// </summary>
        private readonly Lock m_timerLock = new();

        /// <summary>
        /// Reports timed-transition failures and rejected transitions.
        /// </summary>
        private readonly ILogger m_logger;

        /// <summary>
        /// Prevents timed transitions from being registered or armed after timer shutdown.
        /// </summary>
        private bool m_disposed;
        private bool m_installed;

        public StateMachineDispatcher(TState stateMachine, ISystemContext context)
            : this(stateMachine, context, TimeProvider.System)
        {
        }

        /// <summary>
        /// Creates a transition dispatcher using the supplied clock and the machine's existing callback factory.
        /// </summary>
        public StateMachineDispatcher(
            TState stateMachine,
            ISystemContext context,
            TimeProvider timeProvider)
        {
            m_stateMachine = stateMachine;
            m_context = context;
            m_timeProvider = timeProvider ?? TimeProvider.System;
            m_logger = context.Telemetry.CreateLogger<StateMachineDispatcher<TState>>();
        }

        /// <summary>
        /// Stops admitting timed transitions and cancels all active timer registrations.
        /// </summary>
        public void StopTimers()
        {
            List<TimedTransitionRegistration> timers = [];
            lock (m_timerLock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                foreach (TimedTransitionEntry entry in m_timedTransitions.Values)
                {
                    TimedTransitionRegistration? active = Interlocked.Exchange(ref entry.Active, null);
                    if (active != null)
                    {
                        timers.Add(active);
                    }
                }
            }
            foreach (TimedTransitionRegistration timer in timers)
            {
                timer.Dispose();
            }
        }

        public void AddEnterStateHandler(
            uint stateId, Action<ISystemContext, TState> handler)
        {
            if (!m_enterHandlers.TryGetValue(stateId, out List<Action<ISystemContext, TState>>? list))
            {
                list = [];
                m_enterHandlers[stateId] = list;
            }
            list.Add(handler);
            EnsureInstalled();
        }

        /// <summary>
        /// Registers a callback that brings machine-owned state (today:
        /// sub-state-machine activation) in line with a state the
        /// machine was placed in by <c>SetState</c> rather than by a
        /// transition. Deliberately separate from the enter-state
        /// handlers so that <see cref="StateMachineBuilder{TState}.WithInitialState"/>
        /// keeps its contract of not running user lifecycle handlers.
        /// </summary>
        public void AddInitialStateSynchronizer(Action<ISystemContext, uint> synchronizer)
        {
            m_initialStateSynchronizers.Add(synchronizer);
        }

        public void AddTransitionSynchronizer(Action<ISystemContext, TState, uint, uint> synchronizer)
        {
            m_transitionSynchronizers.Add(synchronizer);
            EnsureInstalled();
        }

        /// <summary>
        /// Registers hierarchical completion scheduling for native asynchronous transitions.
        /// </summary>
        public void AddAsyncTransitionSynchronizer(Action<ISystemContext, TState, uint, uint> synchronizer)
        {
            m_transitionSynchronizersAsync.Add(synchronizer);
            EnsureInstalled();
        }

        /// <summary>
        /// Runs every registered synchronizer against
        /// <paramref name="stateId"/>, and re-arms the timed-transition
        /// timers to match — <c>SetState</c> fires no transition, so
        /// this is the only chance to arm a timer for a state entered
        /// that way (and to cancel timers for states left that way).
        /// </summary>
        public void SynchronizeInitialState(ISystemContext context, uint stateId)
        {
            foreach (Action<ISystemContext, uint> synchronizer in m_initialStateSynchronizers)
            {
                SafeInvoke(() => synchronizer(context, stateId), 0, stateId);
            }

            SynchronizeInitialTimers(stateId);
        }

        /// <summary>
        /// Brings timed registrations in line with initial state without invoking synchronous child synchronizers.
        /// </summary>
        private void SynchronizeInitialTimers(uint stateId, bool nativeAsync = false)
        {
            KeyValuePair<uint, TimedTransitionEntry>[] snapshot;
            lock (m_timerLock)
            {
                if (m_disposed)
                {
                    return;
                }
                snapshot = [.. m_timedTransitions];
            }
            foreach (KeyValuePair<uint, TimedTransitionEntry> timed in snapshot)
            {
                if (timed.Key == stateId)
                {
                    ArmTimer(timed.Key, timed.Value, nativeAsync);
                }
                else
                {
                    CancelTimer(timed.Key);
                }
            }
        }

        public void AddExitStateHandler(
            uint stateId, Action<ISystemContext, TState> handler)
        {
            if (!m_exitHandlers.TryGetValue(stateId, out List<Action<ISystemContext, TState>>? list))
            {
                list = [];
                m_exitHandlers[stateId] = list;
            }
            list.Add(handler);
            EnsureInstalled();
        }

        public void AddTransitionObserver(
            Action<ISystemContext, TState, uint, uint> handler)
        {
            m_transitionObservers.Add(handler);
            EnsureInstalled();
        }

#pragma warning disable RCS1047 // 'Async' suffix marks the registered callback as async, not this registration method.
        public void AddEnterStateHandlerAsync(
            uint stateId,
            Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask> handler)
#pragma warning restore RCS1047
        {
            if (!m_enterHandlersAsync.TryGetValue(stateId,
                out List<Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask>>? list))
            {
                list = [];
                m_enterHandlersAsync[stateId] = list;
            }
            list.Add(handler);
            EnsureInstalled();
        }

#pragma warning disable RCS1047 // 'Async' suffix marks the registered callback as async, not this registration method.
        public void AddExitStateHandlerAsync(
            uint stateId,
            Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask> handler)
#pragma warning restore RCS1047
        {
            if (!m_exitHandlersAsync.TryGetValue(stateId,
                out List<Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask>>? list))
            {
                list = [];
                m_exitHandlersAsync[stateId] = list;
            }
            list.Add(handler);
            EnsureInstalled();
        }

#pragma warning disable RCS1047 // 'Async' suffix marks the registered callback as async, not this registration method.
        public void AddTransitionObserverAsync(
            Func<ISystemContext, TState, uint, uint, CancellationToken, System.Threading.Tasks.ValueTask> handler)
#pragma warning restore RCS1047
        {
            m_transitionObserversAsync.Add(handler);
            EnsureInstalled();
        }

        public void AddBeforeTransitionGuard(
            Func<ISystemContext, TState, uint, uint, ServiceResult> guard)
        {
            m_guards.Add(guard);
            EnsureInstalled();
        }

        /// <summary>
        /// Registers a guard that runs after the original pre-transition callback and receives the source state.
        /// </summary>
        public void AddSourceStateGuard(
            Func<ISystemContext, TState, uint, ServiceResult> guard)
        {
            m_sourceStateGuards.Add(guard);
            EnsureInstalled();
        }

        public void InstallCauseMethod(
            MethodState method,
            uint causeId,
            bool reportExecutable = true)
        {
            method.OnCall = (ctx, call) =>
            {
                // DoCause fills a list of outputs.
                var outputs = new List<Variant>(call.OutputArguments);
                ServiceResult result = m_stateMachine.DoCause(
                    ctx.SystemContext, call.Method, causeId, call.InputArguments, outputs);
                for (int ii = 0; ii < outputs.Count && ii < call.OutputArguments.Length; ii++)
                {
                    call.OutputArguments[ii] = outputs[ii];
                }
                return new ValueTask<ServiceResult>(result);
            };

            if (!reportExecutable)
            {
                return;
            }

            // Part 3 §5.7: Executable / UserExecutable answer "may this
            // Method be called right now"; for a Part 16 cause that is
            // exactly IsCausePermitted. Without this the attributes stay
            // at the node's construction value (true) and a client can
            // only discover the answer by calling and being refused.
            method.OnReadExecutable =
                (ctx, node, ref value) =>
                {
                    value = m_stateMachine.IsCausePermitted(ctx, causeId, false);
                    return ServiceResult.Good;
                };
            method.OnReadUserExecutable =
                (ctx, node, ref value) =>
                {
                    value = m_stateMachine.IsCausePermitted(ctx, causeId, true);
                    return ServiceResult.Good;
                };
        }

        /// <summary>
        /// Replaces a state's timed transition and arms it immediately when that state is already current.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        public void AddTimedTransition(
            uint fromStateId,
            TimeSpan timeout,
            uint transitionId,
            uint causeId)
        {
            // Cancel any pre-existing entry for the same from-state
            // before replacing it, so a re-call of WithTimedTransition
            // doesn't leak a stale timer or fire it with stale ids.
            CancelTimer(fromStateId);

            var entry = new TimedTransitionEntry(timeout, transitionId, causeId);
            lock (m_timerLock)
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(StateMachineDispatcher<>));
                }
                m_timedTransitions[fromStateId] = entry;
            }
            EnsureInstalled();

            // If the machine is already in the matching from-state,
            // arm the timer now — otherwise the initial-state entry
            // (applied via SetState, which doesn't fire OnAfterTransition)
            // would never arm a timer.
            uint currentState = ExtractStateId(
                m_stateMachine.CurrentState?.Id?.Value ?? NodeId.Null);
            if (currentState == fromStateId)
            {
                ArmTimer(fromStateId, entry);
            }
        }

        /// <summary>
        /// Installs this dispatcher's composed transition-callback factory once.
        /// </summary>
        private void EnsureInstalled()
        {
            if (m_installed)
            {
                return;
            }
            m_installed = true;
            // Capture whatever is installed now (including another builder's
            // dispatcher for this machine) so it is composed, not replaced.
            m_originalCallbacks = m_stateMachine.TransitionCallbackFactory;
            m_originalAsyncCallbacks = m_stateMachine.AsyncTransitionCallbackFactory;
            m_stateMachine.TransitionCallbackFactory = CreateCallbacks;
            m_stateMachine.AsyncTransitionCallbackFactory = CreateAsyncCallbacks;
            m_stateMachine.InitialStateSynchronizationAsync += (_, stateId) =>
            {
                SynchronizeInitialTimers(stateId, nativeAsync: true);
                return default;
            };
        }

        /// <summary>
        /// Composes original and builder callbacks with source and destination snapshots for one transition.
        /// </summary>
        private (StateMachineTransitionHandler? Before, StateMachineTransitionHandler? After) CreateCallbacks(
            uint from,
            uint to,
            StateMachineTransitionHandler? before,
            StateMachineTransitionHandler? after)
        {
            if (m_originalCallbacks != null)
            {
                (before, after) = m_originalCallbacks(from, to, before, after);
            }
            return (
                (context, machine, transition, cause, inputs, outputs) =>
                    DispatchBefore(context, machine, transition, cause, inputs, outputs, from, before),
                (context, machine, transition, cause, inputs, outputs) =>
                    DispatchAfter(context, machine, transition, cause, inputs, outputs, from, to, after));
        }

        /// <summary>
        /// Composes native callbacks without using this dispatcher's synchronous notification coordinators.
        /// </summary>
        private (StateMachineTransitionHandler? Before, StateMachineTransitionAsyncHandler? After) CreateAsyncCallbacks(
            uint from,
            uint to,
            StateMachineTransitionHandler? before,
            StateMachineTransitionHandler? after,
            StateMachineTransitionAsyncHandler? afterAsync)
        {
            StateMachineTransitionAsyncHandler? originalAfterAsync = afterAsync;
            if (m_originalAsyncCallbacks != null)
            {
                (before, originalAfterAsync) = m_originalAsyncCallbacks(from, to, before, after, afterAsync);
                after = null;
            }
            else if (m_originalCallbacks != null)
            {
                (before, after) = m_originalCallbacks(from, to, before, after);
            }
            return (
                (context, machine, transition, cause, inputs, outputs) =>
                    DispatchBefore(context, machine, transition, cause, inputs, outputs, from, before),
                (context, machine, transition, cause, inputs, outputs, ct) =>
                    DispatchAfterAsync(
                        context, machine, transition, cause, inputs, outputs, from, to, after, originalAfterAsync));
        }

        /// <summary>
        /// Awaits original native coordination and schedules native child synchronization before lifecycle observers.
        /// </summary>
        private async ValueTask<ServiceResult> DispatchAfterAsync(
            ISystemContext context,
            StateMachineState machine,
            uint transitionId,
            uint causeId,
            ArrayOf<Variant> inputArguments,
            List<Variant>? outputArguments,
            uint from,
            uint to,
            StateMachineTransitionHandler? originalAfter,
            StateMachineTransitionAsyncHandler? originalAfterAsync)
        {
            long revision = m_stateMachine.StateRevision;
            if (from != 0)
            {
                CancelTimer(from);
            }
            List<Exception> failures = [];
            ServiceResult result = ServiceResult.Good;
            try
            {
                if (originalAfterAsync != null)
                {
                    result = await originalAfterAsync(
                        context, machine, transitionId, causeId,
                        inputArguments, outputArguments, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                else if (originalAfter != null)
                {
                    result = originalAfter(
                        context, machine, transitionId, causeId, inputArguments, outputArguments);
                }
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
            foreach (Action<ISystemContext, TState, uint, uint> synchronizer in m_transitionSynchronizersAsync)
            {
                try
                {
                    synchronizer(context, m_stateMachine, from, to);
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }
            m_stateMachine.ScheduleAsyncTransitionObserver(
                () => DispatchLifecycleAsync(context, from, to, revision));
            if (failures.Count != 0)
            {
                throw new AggregateException("Native transition coordination failed.", failures);
            }
            return result;
        }

        /// <summary>
        /// Evaluates builder guards before invoking the original pre-transition callback.
        /// </summary>
        private ServiceResult DispatchBefore(
            ISystemContext context,
            StateMachineState machine,
            uint transitionId,
            uint causeId,
            ArrayOf<Variant> inputArguments,
            List<Variant>? outputArguments,
            uint from,
            StateMachineTransitionHandler? originalBefore)
        {
            // Builder guards run before any pre-existing OnBefore.
            foreach (Func<ISystemContext, TState, uint, uint, ServiceResult> g in m_guards)
            {
                ServiceResult r = g(context, m_stateMachine, transitionId, causeId);
                if (ServiceResult.IsBad(r))
                {
                    return r;
                }
            }
            if (originalBefore != null)
            {
                ServiceResult originalResult = originalBefore(
                    context, machine, transitionId, causeId,
                    inputArguments, outputArguments);
                if (m_sourceStateGuards.Count == 0 || ServiceResult.IsBad(originalResult))
                {
                    return originalResult;
                }
            }
            // Source-state guards (the Fluent IStateMachineBuilder
            // contract) run after the pre-existing OnBefore, so its veto
            // short-circuits them.
            foreach (Func<ISystemContext, TState, uint, ServiceResult> g in m_sourceStateGuards)
            {
                ServiceResult r = g(context, m_stateMachine, from);
                if (ServiceResult.IsBad(r))
                {
                    return r;
                }
            }
            return ServiceResult.Good;
        }

        /// <summary>
        /// Dispatches ordered lifecycle observers with captured states and arms timers only for the current revision.
        /// </summary>
        private ServiceResult DispatchAfter(
            ISystemContext context,
            StateMachineState machine,
            uint transitionId,
            uint causeId,
            ArrayOf<Variant> inputArguments,
            List<Variant>? outputArguments,
            uint from,
            uint to,
            StateMachineTransitionHandler? originalAfter)
        {
            long revision = m_stateMachine.StateRevision;
            if (from != 0)
            {
                CancelTimer(from);
            }
            // Pre-existing OnAfter runs first so its side effects (e.g.
            // stack-shipped state-change reporting) complete before the
            // builder's observers see the new state. The state has already
            // committed, so a failing pre-existing handler must not suppress
            // the lifecycle callbacks (or timer re-arming); its failure is
            // reported to the caller after they are dispatched, as in the
            // asynchronous path.
            List<Exception>? failures = null;
            ServiceResult? originalResult = null;
            if (originalAfter != null)
            {
                try
                {
                    originalResult = originalAfter(
                        context, machine, transitionId, causeId,
                        inputArguments, outputArguments);
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(ex);
                }
            }

            if (m_transitionSynchronizers.Count != 0)
            {
                foreach (Action<ISystemContext, TState, uint, uint> synchronizer in m_transitionSynchronizers)
                {
                    try
                    {
                        synchronizer(context, m_stateMachine, from, to);
                    }
                    catch (Exception ex)
                    {
                        (failures ??= []).Add(ex);
                    }
                }
                m_stateMachine.ScheduleTransitionObserver(() => DispatchLifecycle(context, from, to, revision));
            }
            else
            {
                DispatchLifecycle(context, from, to, revision);
            }
            if (failures != null)
            {
                if (failures.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
                }
                throw new AggregateException("Transition coordination failed.", failures);
            }
            return originalResult ?? ServiceResult.Good;
        }

        private void DispatchLifecycle(ISystemContext context, uint from, uint to, long revision)
        {
            // Exit handlers fire first, then transition observers, then
            // enter handlers (standard reactive-FSM lifecycle order).
            if (from != 0 && m_exitHandlers.TryGetValue(from, out List<Action<ISystemContext, TState>>? exitList))
            {
                foreach (Action<ISystemContext, TState> h in exitList)
                {
                    SafeInvoke(() => h(context, m_stateMachine), from, 0);
                }
            }
            if (from != 0 &&
                m_exitHandlersAsync.TryGetValue(from,
                    out List<Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask>>? exitListAsync))
            {
                foreach (Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask> h in exitListAsync)
                {
                    Schedule(h, context, fromAt: from, toAt: 0);
                }
            }

            foreach (Action<ISystemContext, TState, uint, uint> observer in m_transitionObservers)
            {
                SafeInvoke(() => observer(context, m_stateMachine, from, to), from, to);
            }
            foreach (Func<ISystemContext, TState, uint, uint, CancellationToken, System.Threading.Tasks.ValueTask>
                observer in m_transitionObserversAsync)
            {
                Schedule(observer, context, from, to);
            }

            if (to != 0 && m_enterHandlers.TryGetValue(to, out List<Action<ISystemContext, TState>>? enterList))
            {
                foreach (Action<ISystemContext, TState> h in enterList)
                {
                    SafeInvoke(() => h(context, m_stateMachine), 0, to);
                }
            }
            if (to != 0 &&
                m_enterHandlersAsync.TryGetValue(to,
                    out List<Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask>>? enterListAsync))
            {
                foreach (Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask> h in enterListAsync)
                {
                    Schedule(h, context, fromAt: 0, toAt: to);
                }
            }

            TimedTransitionEntry? armEntry;
            lock (m_timerLock)
            {
                m_timedTransitions.TryGetValue(to, out armEntry);
            }
            if (to != 0 && armEntry != null && m_stateMachine.StateRevision == revision)
            {
                ArmTimer(to, armEntry);
            }
        }

        /// <summary>
        /// Awaits lifecycle callbacks in exit, transition, entry order while admission retains the live state.
        /// </summary>
        private async ValueTask DispatchLifecycleAsync(ISystemContext context, uint from, uint to, long revision)
        {
            List<Exception> failures = [];
            if (from != 0 && m_exitHandlers.TryGetValue(from, out List<Action<ISystemContext, TState>>? exits))
            {
                foreach (Action<ISystemContext, TState> handler in exits)
                {
                    InvokeObserved(() => handler(context, m_stateMachine), failures);
                }
            }
            if (from != 0 &&
                m_exitHandlersAsync.TryGetValue(
                    from, out List<Func<ISystemContext, TState, CancellationToken, ValueTask>>? asyncExits))
            {
                foreach (Func<ISystemContext, TState, CancellationToken, ValueTask> handler in asyncExits)
                {
                    await InvokeObservedAsync(
                        () => handler(context, m_stateMachine, CancellationToken.None), failures).ConfigureAwait(false);
                }
            }
            foreach (Action<ISystemContext, TState, uint, uint> observer in m_transitionObservers)
            {
                InvokeObserved(() => observer(context, m_stateMachine, from, to), failures);
            }
            foreach (Func<ISystemContext, TState, uint, uint, CancellationToken, ValueTask> observer
                in m_transitionObserversAsync)
            {
                await InvokeObservedAsync(
                    () => observer(context, m_stateMachine, from, to, CancellationToken.None), failures)
                    .ConfigureAwait(false);
            }
            if (to != 0 && m_enterHandlers.TryGetValue(to, out List<Action<ISystemContext, TState>>? entries))
            {
                foreach (Action<ISystemContext, TState> handler in entries)
                {
                    InvokeObserved(() => handler(context, m_stateMachine), failures);
                }
            }
            if (to != 0 &&
                m_enterHandlersAsync.TryGetValue(
                    to, out List<Func<ISystemContext, TState, CancellationToken, ValueTask>>? asyncEntries))
            {
                foreach (Func<ISystemContext, TState, CancellationToken, ValueTask> handler in asyncEntries)
                {
                    await InvokeObservedAsync(
                        () => handler(context, m_stateMachine, CancellationToken.None), failures).ConfigureAwait(false);
                }
            }
            TimedTransitionEntry? armEntry;
            lock (m_timerLock)
            {
                m_timedTransitions.TryGetValue(to, out armEntry);
            }
            if (to != 0 && armEntry != null && m_stateMachine.StateRevision == revision)
            {
                InvokeObserved(() => ArmTimer(to, armEntry, nativeAsync: true), failures);
            }
            if (failures.Count != 0)
            {
                throw new AggregateException("Native lifecycle observers failed.", failures);
            }
        }

        /// <summary>
        /// Retains a synchronous observer's failure without skipping subsequent lifecycle callbacks.
        /// </summary>
        private static void InvokeObserved(Action action, List<Exception> failures)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        /// <summary>
        /// Retains an asynchronous observer's failure without skipping subsequent lifecycle callbacks.
        /// </summary>
        private static async ValueTask InvokeObservedAsync(Func<ValueTask> action, List<Exception> failures)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        /// <summary>
        /// Arms a one-shot transition whose callback must still own its registration and state revision when fired.
        /// </summary>
        private void ArmTimer(uint stateId, TimedTransitionEntry entry, bool nativeAsync = false)
        {
            TimedTransitionRegistration? previous;
            TimedTransitionRegistration registration;
            lock (m_timerLock)
            {
                if (m_disposed ||
                    !m_timedTransitions.TryGetValue(stateId, out TimedTransitionEntry? current) ||
                    !ReferenceEquals(entry, current))
                {
                    return;
                }
                registration = new TimedTransitionRegistration();
                previous = Interlocked.Exchange(ref entry.Active, registration);
            }
            previous?.Dispose();
            long revision = m_stateMachine.StateRevision;
            try
            {
                registration.SetTimer(m_timeProvider.CreateTimer(_ =>
                {
                    if (nativeAsync)
                    {
                        // Timer providers can invoke callbacks in the arming operation's execution context.
                        // Do not inherit its admission: the expired transition must wait as a separate invocation.
                        QueueTimedTransition(stateId, revision, entry, registration, nativeAsync: true);
                        return;
                    }
                    bool deferred = false;
                    try
                    {
                        ServiceResult result = m_stateMachine.TryTimedTransition(
                            m_context, stateId, revision, entry.TransitionId, entry.CauseId,
                            () => !registration.IsDisposed &&
                                ReferenceEquals(
                                    Interlocked.CompareExchange(ref entry.Active, null, registration), registration));
                        if (result.StatusCode == StatusCodes.BadInvalidState &&
                            !registration.IsDisposed &&
                            m_stateMachine.StateRevision == revision &&
                            ReferenceEquals(Volatile.Read(ref entry.Active), registration))
                        {
                            QueueTimedTransition(stateId, revision, entry, registration, nativeAsync: false);
                            deferred = true;
                            return;
                        }
                        if (ServiceResult.IsGood(result))
                        {
                            m_stateMachine.ClearChangeMasks(m_context, true);
                        }
                        if (ServiceResult.IsBad(result) && result.StatusCode != StatusCodes.BadInvalidState)
                        {
                            m_logger.TimedTransitionRejected(stateId, result);
                        }
                    }
                    catch (Exception ex)
                    {
                        m_logger.TimedTransitionFailed(ex, stateId);
                    }
                    finally
                    {
                        if (!deferred)
                        {
                            Interlocked.CompareExchange(ref entry.Active, null, registration);
                            registration.Dispose();
                        }
                    }
                }, null, entry.Timeout, Timeout.InfiniteTimeSpan));
            }
            catch
            {
                Interlocked.CompareExchange(ref entry.Active, null, registration);
                registration.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Starts an independent invocation without inheriting the admission that armed or fired the timer.
        /// </summary>
        private void QueueTimedTransition(
            uint stateId,
            long revision,
            TimedTransitionEntry entry,
            TimedTransitionRegistration registration,
            bool nativeAsync)
        {
            ThreadPool.UnsafeQueueUserWorkItem(
                unused =>
                {
                    _ = ExecuteTimedTransitionAsync(stateId, revision, entry, registration, nativeAsync);
                }, null);
        }

        /// <summary>
        /// Waits for live notifications to finish before validating and executing an expired native timer.
        /// </summary>
        private async Task ExecuteTimedTransitionAsync(
            uint stateId,
            long revision,
            TimedTransitionEntry entry,
            TimedTransitionRegistration registration,
            bool nativeAsync)
        {
            try
            {
                if (!nativeAsync)
                {
                    await RetrySynchronousTimedTransitionAsync(stateId, revision, entry, registration)
                        .ConfigureAwait(false);
                    return;
                }
                ServiceResult result = await m_stateMachine.ExecuteStateOperationAsync(
                    m_context,
                    async cancellationToken =>
                    {
                        if (m_stateMachine.StateRevision != revision ||
                            ExtractStateId(m_stateMachine.CurrentState?.Id?.Value ?? NodeId.Null) != stateId ||
                            registration.IsDisposed ||
                            !ReferenceEquals(
                                Interlocked.CompareExchange(ref entry.Active, null, registration), registration))
                        {
                            return StatusCodes.BadInvalidState;
                        }
                        return entry.TransitionId == 0
                            ? await m_stateMachine.DoCauseAsync(
                                m_context, null, entry.CauseId, default, [], cancellationToken).ConfigureAwait(false)
                            : await m_stateMachine.DoTransitionAsync(
                                m_context, entry.TransitionId, entry.CauseId, default, [], cancellationToken)
                                .ConfigureAwait(false);
                    },
                    registration.CancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result) && result.StatusCode != StatusCodes.BadInvalidState)
                {
                    m_logger.TimedTransitionRejected(stateId, result);
                }
            }
            catch (OperationCanceledException) when (registration.IsDisposed)
            {
                // Retired timers must not retain an admission waiter or execute after shutdown.
            }
            catch (Exception ex)
            {
                m_logger.TimedTransitionFailed(ex, stateId);
            }
            finally
            {
                Interlocked.CompareExchange(ref entry.Active, null, registration);
                registration.Dispose();
            }
        }

        /// <summary>
        /// Waits outside the original invocation and retries synchronous dispatch without changing override semantics.
        /// </summary>
        private async Task RetrySynchronousTimedTransitionAsync(
            uint stateId,
            long revision,
            TimedTransitionEntry entry,
            TimedTransitionRegistration registration)
        {
            while (!registration.IsDisposed &&
                m_stateMachine.StateRevision == revision &&
                ReferenceEquals(Volatile.Read(ref entry.Active), registration))
            {
                ServiceResult admitted = await m_stateMachine.ExecuteStateOperationAsync(
                    m_context,
                    cancellationToken =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    },
                    registration.CancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(admitted))
                {
                    return;
                }
                registration.CancellationToken.ThrowIfCancellationRequested();
                ServiceResult result = m_stateMachine.TryTimedTransition(
                    m_context, stateId, revision, entry.TransitionId, entry.CauseId,
                    () => !registration.IsDisposed &&
                        ReferenceEquals(
                            Interlocked.CompareExchange(ref entry.Active, null, registration), registration));
                if (ServiceResult.IsGood(result))
                {
                    m_stateMachine.ClearChangeMasks(m_context, true);
                }
                else if (result.StatusCode != StatusCodes.BadInvalidState)
                {
                    m_logger.TimedTransitionRejected(stateId, result);
                }
                if (result.StatusCode != StatusCodes.BadInvalidState ||
                    ExtractStateId(m_stateMachine.CurrentState?.Id?.Value ?? NodeId.Null) != stateId)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Detaches and disposes the active timer registration for a state.
        /// </summary>
        private void CancelTimer(uint stateId)
        {
            TimedTransitionRegistration? active = null;
            lock (m_timerLock)
            {
                if (m_timedTransitions.TryGetValue(stateId, out TimedTransitionEntry? entry))
                {
                    active = Interlocked.Exchange(ref entry.Active, null);
                }
            }
            active?.Dispose();
        }

        private uint ExtractStateId(NodeId nodeId)
        {
            if (nodeId.IsNull)
            {
                return 0;
            }
            return StateMachineBuilder.ResolveStateId(m_stateMachine, nodeId);
        }

        private void SafeInvoke(Action action, uint from, uint to)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                // the transition is already committed; the failure must
                // reach the server log, not only a Debug build trace.
                m_logger.LifecycleHandlerFailed(ex, from, to);
            }
        }

        private void Schedule(
            Func<ISystemContext, TState, CancellationToken, System.Threading.Tasks.ValueTask> handler,
            ISystemContext context,
            uint fromAt,
            uint toAt)
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await handler(context, m_stateMachine, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.LifecycleHandlerFailed(ex, fromAt, toAt);
                }
            });
        }

        private void Schedule(
            Func<ISystemContext, TState, uint, uint, CancellationToken, System.Threading.Tasks.ValueTask> handler,
            ISystemContext context,
            uint from,
            uint to)
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await handler(context, m_stateMachine, from, to, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.LifecycleHandlerFailed(ex, from, to);
                }
            });
        }

        /// <summary>
        /// Describes a timed transition and retains its current one-shot registration.
        /// </summary>
        private sealed class TimedTransitionEntry
        {
            /// <summary>
            /// Captures the delay, transition identifier, and associated cause for a timed transition.
            /// </summary>
            public TimedTransitionEntry(TimeSpan timeout, uint transitionId, uint causeId)
            {
                Timeout = timeout;
                TransitionId = transitionId;
                CauseId = causeId;
            }

            /// <summary>
            /// Gets the delay from state entry until the transition may fire.
            /// </summary>
            public TimeSpan Timeout { get; }

            /// <summary>
            /// Gets the transition executed when the registration remains current at expiry.
            /// </summary>
            public uint TransitionId { get; }

            /// <summary>
            /// Gets the cause reported with the timed transition.
            /// </summary>
            public uint CauseId { get; }

            /// <summary>
            /// Holds the currently armed registration, or null after cancellation or callback ownership transfer.
            /// </summary>
            public TimedTransitionRegistration? Active;
        }

        /// <summary>
        /// Coordinates timer attachment and disposal so retired timed transitions cannot retain a live timer.
        /// </summary>
        private sealed class TimedTransitionRegistration : IDisposable
        {
            /// <summary>
            /// Captures the cancellation token before the registration can be disposed.
            /// </summary>
            public TimedTransitionRegistration()
            {
                CancellationToken = m_cancellation.Token;
            }

            /// <summary>
            /// Gets whether this registration has been retired and must no longer fire its transition.
            /// </summary>
            public bool IsDisposed => Volatile.Read(ref m_disposed) != 0;

            /// <summary>
            /// Gets the token that retires pending asynchronous admission.
            /// </summary>
            public CancellationToken CancellationToken { get; }

            /// <summary>
            /// Attaches the timer, disposing it immediately if the registration was already retired.
            /// </summary>
            public void SetTimer(ITimer timer)
            {
                Interlocked.Exchange(ref m_timer, timer)?.Dispose();
                if (IsDisposed)
                {
                    Interlocked.Exchange(ref m_timer, null)?.Dispose();
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_disposed, 1) != 0)
                {
                    return;
                }
                try
                {
                    m_cancellation.Cancel();
                }
                finally
                {
                    m_cancellation.Dispose();
                    Interlocked.Exchange(ref m_timer, null)?.Dispose();
                }
            }

            /// <summary>
            /// Cancels admission waits when this registration is replaced, stopped, or completed.
            /// </summary>
            private readonly CancellationTokenSource m_cancellation = new();

            /// <summary>
            /// Atomically records that the registration is no longer eligible to fire.
            /// </summary>
            private int m_disposed;

            /// <summary>
            /// Holds the timer owned by this registration until replacement or disposal.
            /// </summary>
            private ITimer? m_timer;
        }
    }

    /// <summary>
    /// Records failures and rejections from state-machine timer callbacks.
    /// </summary>
    internal static partial class StateMachineBuilderLog
    {
        /// <summary>
        /// Reports an exception raised while executing a timed transition.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.StateMachineBuilder, Level = LogLevel.Error,
            Message = "Timed transition from state {StateId} failed.")]
        public static partial void TimedTransitionFailed(this ILogger logger, Exception exception, uint stateId);

        /// <summary>
        /// Reports a timed transition rejected while its source state remains current.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.StateMachineBuilder + 1, Level = LogLevel.Warning,
            Message = "Timed transition from state {StateId} was rejected: {Result}.")]
        public static partial void TimedTransitionRejected(this ILogger logger, uint stateId, ServiceResult result);

        /// <summary>
        /// Reports an exception raised by an enter, exit, transition or
        /// synchronizer handler. A zero state id means "not applicable".
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.StateMachineBuilder + 2, Level = LogLevel.Error,
            Message = "State machine lifecycle handler (from state {FromState}, to state {ToState}) failed.")]
        public static partial void LifecycleHandlerFailed(this ILogger logger, Exception exception, uint fromState, uint toState);

        /// <summary>
        /// Reports a polled timed cause (Fluent <c>IStateMachineBuilder.WithTimedTransition</c>)
        /// rejected while its source state remains current.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.FluentStateMachineBuilder, Level = LogLevel.Warning,
            Message = "Timed cause from state {StateId} was rejected: {Result}.")]
        public static partial void FluentTimedTransitionRejected(this ILogger logger, uint stateId, ServiceResult result);
    }
}
