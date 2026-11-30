// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.StateMachines
{
    /// <summary>
    /// Fires timed causes from a simulation tick: once the machine has been
    /// in a registered state for the timeout, every tick attempts the cause
    /// until a transition commits. Backs the Fluent
    /// <see cref="Fluent.IStateMachineBuilder{TState}.WithTimedTransition"/>
    /// contract.
    /// </summary>
    /// <typeparam name="TState">Concrete finite state machine state type.</typeparam>
    /// <remarks>
    /// Each state entry is identified by the machine's
    /// <see cref="FiniteStateMachineState.StateRevision"/>, so a cause armed
    /// for one entry never fires for a later entry of the same state.
    /// </remarks>
    internal sealed class PolledTimedCauseScheduler<TState>
        where TState : FiniteStateMachineState
    {
        /// <summary>
        /// Creates a scheduler for <paramref name="stateMachine"/>.
        /// </summary>
        public PolledTimedCauseScheduler(
            TState stateMachine,
            TimeProvider timeProvider,
            ILogger logger)
        {
            m_stateMachine = stateMachine;
            m_timeProvider = timeProvider;
            m_logger = logger;
        }

        /// <summary>
        /// Registers a cause that fires after <paramref name="timeout"/> in
        /// <paramref name="fromStateId"/>.
        /// </summary>
        public void Add(uint fromStateId, TimeSpan timeout, uint causeId)
        {
            m_timedCauses.Add(new TimedCause(fromStateId, timeout, causeId));
        }

        /// <summary>
        /// Records the entry time of the state a committed transition
        /// reached. The state and revision are read from the machine, so a
        /// transition nested inside another transition's callbacks cannot
        /// leave a stale entry behind.
        /// </summary>
        public void OnTransitionCommitted()
        {
            m_currentStateEnteredAt = m_timeProvider.GetTimestamp();
            m_currentStateForTimer = ReadCurrentStateId();
            m_currentStateRevision = m_stateMachine.StateRevision;
        }

        /// <summary>
        /// Fires an elapsed timed cause only while its observed state revision remains current.
        /// </summary>
        public void OnTick(ISystemContext context, TimeSpan elapsed)
        {
            // No-op on the first tick after registration if we have not
            // observed any state entry yet.
            if (m_currentStateForTimer == 0 || m_currentStateRevision != m_stateMachine.StateRevision)
            {
                m_currentStateForTimer = ReadCurrentStateId();
                m_currentStateEnteredAt = m_timeProvider.GetTimestamp();
                m_currentStateRevision = m_stateMachine.StateRevision;
                m_lastRejection = null;
                return;
            }

            uint stateId = m_currentStateForTimer;
            long revision = m_currentStateRevision;
            double elapsedSinceEnter = m_timeProvider.GetElapsedTime(m_currentStateEnteredAt).TotalSeconds;

            for (int i = 0; i < m_timedCauses.Count; i++)
            {
                TimedCause t = m_timedCauses[i];
                if (t.FromStateId != stateId || elapsedSinceEnter < t.Timeout.TotalSeconds)
                {
                    continue;
                }
                // Re-check the current state right before firing the
                // cause; an interleaving server-driven transition may
                // have moved us off the armed state.
                if (ReadCurrentStateId() != t.FromStateId)
                {
                    continue;
                }

                ServiceResult result = m_stateMachine.TryTimedTransition(
                    context, t.FromStateId, revision, transitionId: 0, t.CauseId, static () => true);
                if (ServiceResult.IsBad(result) && result.StatusCode != StatusCodes.BadInvalidState)
                {
                    var rejection = (t.FromStateId, revision, result.StatusCode);
                    if (m_lastRejection != rejection)
                    {
                        m_lastRejection = rejection;
                        m_logger.FluentTimedTransitionRejected(t.FromStateId, result);
                    }
                }
                else
                {
                    m_lastRejection = null;
                }
                // After firing, the entered-at field has been refreshed
                // by OnTransitionCommitted.
                break;
            }
        }

        private uint ReadCurrentStateId()
        {
            if (m_stateMachine.CurrentState?.Id == null)
            {
                return 0;
            }

            // One shared resolve rule: the machine's own mapping first
            // (materialized state NodeIds), then the namespace-agnostic
            // numeric fallback for externally-written vendor ids.
            return StateMachineBuilder.ResolveStateId(
                m_stateMachine, m_stateMachine.CurrentState.Id.Value);
        }

        private readonly TState m_stateMachine;
        private readonly TimeProvider m_timeProvider;
        private readonly ILogger m_logger;
        private readonly List<TimedCause> m_timedCauses = [];

        /// <summary>
        /// Identifies the state entry for which the current timer was armed.
        /// </summary>
        private long m_currentStateRevision;
        private uint m_currentStateForTimer;
        private long m_currentStateEnteredAt;

        /// <summary>
        /// Suppresses repeated reports of the same rejection within one state revision.
        /// </summary>
        private (uint StateId, long Revision, StatusCode Status)? m_lastRejection;

        private readonly struct TimedCause
        {
            public TimedCause(uint fromStateId, TimeSpan timeout, uint causeId)
            {
                FromStateId = fromStateId;
                Timeout = timeout;
                CauseId = causeId;
            }

            public uint FromStateId { get; }
            public TimeSpan Timeout { get; }
            public uint CauseId { get; }
        }
    }
}
