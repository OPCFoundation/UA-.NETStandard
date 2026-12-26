// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Moves an alarm to a new state and reports the change as one event.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One transition updates the active and limit state, severity, quality, acknowledgement, confirmation,
    /// Retain and the message, then reports a single event with a new EventId. Nothing is reported when the
    /// state, quality and severity are unchanged. Shelving, suppression, latching, enabling and the condition
    /// methods stay with the <see cref="AlarmConditionState"/>.
    /// </para>
    /// <para>
    /// The state of a disabled alarm is updated but not reported. Transitions are serialized and their events
    /// are delivered in order. A call that finds a delivery running leaves its events to it, unless
    /// <see cref="AlarmReporterOptions.WaitForDelivery"/> is set. If the delivery of an event fails, the
    /// exception is passed to the caller that delivers it and the next transition or evaluation delivers the
    /// same event again.
    /// </para>
    /// <para>
    /// The alarm keeps up to <see cref="kMaxPendingEvents"/> events for a sink that is slower than the
    /// transitions or fails. Then a new event of the alarm replaces its newest waiting one, and events of
    /// branches that ended are dropped: the last state and the event of each branch that still exists are always
    /// delivered. A caller that waits for the delivery then waits for the event that replaced its own.
    /// </para>
    /// <para>
    /// Event and state-change sinks of the alarm must not wait for another transition or for the disposal of
    /// its reporter.
    /// </para>
    /// </remarks>
    public sealed class AlarmConditionReporter : IAsyncDisposable
    {
        /// <summary>
        /// Creates a reporter for an initialized alarm. An alarm has at most one reporter.
        /// </summary>
        /// <param name="context">The system context of the owning node manager.</param>
        /// <param name="alarm">The alarm to drive.</param>
        /// <param name="options">The options, or null for the defaults.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="context"/> or <paramref name="alarm"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="ArgumentException">The options contradict each other.</exception>
        public AlarmConditionReporter(
            ISystemContext context,
            AlarmConditionState alarm,
            AlarmReporterOptions? options = null)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            Alarm = alarm ?? throw new ArgumentNullException(nameof(alarm));
            m_options = options ?? new AlarmReporterOptions();
            if (m_options.BranchPolicy != AlarmBranchPolicy.None && !m_options.RequireAcknowledgement)
            {
                throw new ArgumentException("Branches need states that require acknowledgement.", nameof(options));
            }
            if (m_options.MaxBranches < 0)
            {
                throw new ArgumentException("The number of branches must not be negative.", nameof(options));
            }
        }

        /// <summary>
        /// Gets the alarm.
        /// </summary>
        public AlarmConditionState Alarm { get; }

        /// <summary>
        /// Moves the alarm to a state and reports the change.
        /// </summary>
        /// <param name="transition">The new state.</param>
        /// <param name="cancellationToken">
        /// Cancels before the state is changed, or the delivery of the event, which the next call repeats.
        /// </param>
        /// <exception cref="ObjectDisposedException">The reporter is disposed.</exception>
        public ValueTask ApplyAsync(AlarmTransition transition, CancellationToken cancellationToken = default)
        {
            return EvaluateAsync(_ => transition, cancellationToken);
        }

        /// <summary>
        /// Derives the next state of the alarm from its current state and reports the change.
        /// </summary>
        /// <param name="evaluate">
        /// Returns the new state for the current one. It runs while no other transition does, so the last of
        /// several concurrent evaluations sees the latest input.
        /// </param>
        /// <param name="cancellationToken">
        /// Cancels before the evaluation, or the delivery of the event, which the next call repeats. A caller
        /// that already committed the input passes <see cref="CancellationToken.None"/>, or the alarm would
        /// miss it.
        /// </param>
        /// <exception cref="OperationCanceledException">The call was canceled.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="evaluate"/> is <c>null</c>.</exception>
        /// <exception cref="ObjectDisposedException">The reporter is disposed.</exception>
        public async ValueTask EvaluateAsync(
            Func<LimitAlarmStates, AlarmTransition> evaluate,
            CancellationToken cancellationToken = default)
        {
            if (evaluate == null)
            {
                throw new ArgumentNullException(nameof(evaluate));
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (m_lifetimeLock)
            {
                if (m_disposed != null)
                {
                    throw new ObjectDisposedException(nameof(AlarmConditionReporter));
                }
                m_running++;
            }
            try
            {
                await EvaluateCoreAsync(evaluate, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (m_lifetimeLock)
                {
                    m_running--;
                    CompleteDisposal();
                }
            }
        }

        /// <summary>
        /// Rejects new transitions and waits for the running ones, including the delivery of their events.
        /// </summary>
        public ValueTask DisposeAsync()
        {
            lock (m_lifetimeLock)
            {
                if (m_disposed == null)
                {
                    m_disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    CompleteDisposal();
                }
                return new ValueTask(m_disposed.Task);
            }
        }

        /// <summary>
        /// Releases the gate once the reporter is disposed and idle. The caller holds the lifetime lock.
        /// </summary>
        private void CompleteDisposal()
        {
            if (m_running == 0 && m_disposed != null)
            {
                m_gate.Dispose();
                m_delivery.Dispose();
                m_disposed.TrySetResult(true);
            }
        }

        private async ValueTask EvaluateCoreAsync(
            Func<LimitAlarmStates, AlarmTransition> evaluate,
            CancellationToken cancellationToken)
        {
            bool caused = false;
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!m_evaluated && !m_updatePending)
                {
                    ReadAlarm();
                }
                AlarmTransition transition = evaluate(m_state);
                if (m_updatePending || HasChanged(transition))
                {
                    // A failed state-change sink leaves a partly updated alarm: the next evaluation completes it.
                    bool repeated = m_updatePending;
                    m_updatePending = true;
                    caused = await UpdateAlarmAsync(transition, repeated).ConfigureAwait(false);
                    m_updatePending = false;
                }
                m_evaluated = true;
            }
            finally
            {
                m_gate.Release();
            }
            if (caused || HasPendingEvents)
            {
                await ReportPendingEventsAsync(caused && m_options.WaitForDelivery, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Continues from the state the alarm has at the first evaluation, which is not Inactive if it was
        /// restored or driven otherwise before.
        /// </summary>
        private void ReadAlarm()
        {
            m_quality = Alarm.Quality!.Value;
            m_severity = (EventSeverity)Alarm.Severity!.Value;
            m_state = LimitAlarmStates.Inactive;
            if (Alarm.ActiveState?.Id?.Value != true)
            {
                return;
            }
            m_state = Alarm switch
            {
                ExclusiveLimitAlarmState exclusive =>
                    GetState(exclusive.LimitState?.CurrentState?.Id?.Value ?? default),
                NonExclusiveLimitAlarmState { HighHighState.Id.Value: true } => LimitAlarmStates.HighHigh,
                NonExclusiveLimitAlarmState { LowLowState.Id.Value: true } => LimitAlarmStates.LowLow,
                NonExclusiveLimitAlarmState { LowState.Id.Value: true } => LimitAlarmStates.Low,
                _ => LimitAlarmStates.High
            };

            static LimitAlarmStates GetState(NodeId stateId)
            {
                if (stateId == ObjectIds.ExclusiveLimitStateMachineType_HighHigh)
                {
                    return LimitAlarmStates.HighHigh;
                }
                if (stateId == ObjectIds.ExclusiveLimitStateMachineType_LowLow)
                {
                    return LimitAlarmStates.LowLow;
                }
                return stateId == ObjectIds.ExclusiveLimitStateMachineType_Low
                    ? LimitAlarmStates.Low
                    : LimitAlarmStates.High;
            }
        }

        private bool HasChanged(in AlarmTransition transition)
        {
            return (!m_evaluated && m_options.ReportInitialState) ||
                transition.State != m_state ||
                transition.Quality != m_quality ||
                transition.Severity != m_severity;
        }

        /// <summary>
        /// Applies one transition and queues its events. The caller holds the gate.
        /// </summary>
        /// <param name="transition">The new state.</param>
        /// <param name="repeated">Whether an earlier update failed and left the alarm partly updated.</param>
        /// <returns>Whether events were queued.</returns>
        private async ValueTask<bool> UpdateAlarmAsync(AlarmTransition transition, bool repeated)
        {
            bool stateChanged = transition.State != m_state;
            bool active = transition.State != LimitAlarmStates.Inactive;
            if (stateChanged && m_newBranch == null)
            {
                m_newBranch = CreateBranch();
            }

            Alarm.Quality!.Value = transition.Quality;
            if (Alarm.Severity!.Value != (ushort)transition.Severity)
            {
                // Setting the same severity again would replace the LastSeverity.
                await Alarm.SetSeverityAsync(m_context, transition.Severity, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            if (stateChanged && active && m_options.RequireAcknowledgement)
            {
                if (m_newBranch == null && Alarm.EnabledState!.Id!.Value)
                {
                    // A client that acknowledges the previous state now must not acknowledge the new one, which
                    // has not been reported. A new branch already gave the alarm another EventId, and a disabled
                    // alarm cannot be acknowledged.
                    Alarm.ReserveEventId();
                }
                await SetAcknowledgementAsync(false).ConfigureAwait(false);
            }
            else if (m_newBranch != null)
            {
                // The branch is what has to be acknowledged now.
                await SetAcknowledgementAsync(true).ConfigureAwait(false);
            }
            if (stateChanged || repeated || (!m_evaluated && !active))
            {
                await SetStateAsync(transition.State).ConfigureAwait(false);
            }
            else
            {
                // Setting the same state again would end a silence or a one-shot shelving.
                Alarm.RefreshRetain();
            }
            if (!transition.Message.IsNull)
            {
                Alarm.Message!.Value = transition.Message;
            }

            bool initial = !m_evaluated && !stateChanged && !active && !m_options.ReportInitialState &&
                StatusCode.IsGood(transition.Quality);
            PendingEvent? trunkEvent = null;
            PendingEvent? branchEvent = null;
            if (!initial && Alarm.EnabledState!.Id!.Value)
            {
                DateTimeUtc now = m_options.TimeProvider.GetUtcNow();
                // Another event, for example of a method call, can be newer than the cause of this one: the Time
                // of the events of a condition never goes back.
                DateTimeUtc last = Alarm.Time!.Value;
                DateTimeUtc time = transition.Time != DateTimeUtc.MinValue && transition.Time >= last
                    ? transition.Time
                    : now >= last ? now : last;
                trunkEvent = CreateEvent(Alarm, time, now);
                if (m_newBranch != null)
                {
                    branchEvent = CreateEvent(m_newBranch, time, now);
                }
            }
            await Alarm.ClearChangeMasksAsync(m_context, true, CancellationToken.None).ConfigureAwait(false);

            m_state = transition.State;
            m_quality = transition.Quality;
            m_severity = transition.Severity;
            m_newBranch = null;
            if (trunkEvent is not { } first)
            {
                return false;
            }
            Enqueue(first);
            if (branchEvent is { } second)
            {
                Enqueue(second);
            }
            return true;
        }

        /// <summary>
        /// Whether events wait for their delivery.
        /// </summary>
        private bool HasPendingEvents
        {
            get
            {
                lock (m_pendingEventsLock)
                {
                    return m_pendingEvents.Count > 0;
                }
            }
        }

        /// <summary>
        /// Queues an event. If too many wait, makes room without losing the last state or an existing branch.
        /// </summary>
        private void Enqueue(in PendingEvent pending)
        {
            lock (m_pendingEventsLock)
            {
                if (m_pendingEvents.Count >= kMaxPendingEvents)
                {
                    MakeRoom(ReferenceEquals(pending.Condition, Alarm));
                }
                m_pendingEvents.AddLast(pending);
            }
        }

        /// <summary>
        /// Drops the events of ended branches and, for a new event of the alarm, its newest waiting one. The first
        /// event stays because its delivery may be running. The caller holds the lock.
        /// </summary>
        private void MakeRoom(bool replaceNewest)
        {
            LinkedListNode<PendingEvent>? newest = null;
            LinkedListNode<PendingEvent>? node = m_pendingEvents.First!.Next;
            while (node != null)
            {
                LinkedListNode<PendingEvent>? next = node.Next;
                if (ReferenceEquals(node.Value.Condition, Alarm))
                {
                    newest = node;
                }
                else if (!Alarm.HasBranch(node.Value.Condition))
                {
                    m_pendingEvents.Remove(node);
                }
                node = next;
            }
            if (replaceNewest && newest != null)
            {
                m_pendingEvents.Remove(newest);
            }
        }

        private bool TryGetPendingEvent(out PendingEvent pending)
        {
            lock (m_pendingEventsLock)
            {
                pending = m_pendingEvents.First?.Value ?? default;
                return m_pendingEvents.Count > 0;
            }
        }

        /// <summary>
        /// Keeps the current state as a branch if it is active, not acknowledged and the policy asks for it.
        /// </summary>
        private ConditionState? CreateBranch()
        {
            if (m_options.BranchPolicy != AlarmBranchPolicy.UnacknowledgedStates ||
                m_state == LimitAlarmStates.Inactive ||
                !Alarm.EnabledState!.Id!.Value ||
                Alarm.AckedState!.Id!.Value ||
                Alarm.GetBranchCount() >= m_options.MaxBranches)
            {
                return null;
            }
            return Alarm.CreateUnreportedBranch(
                m_context,
                new NodeId(Uuid.NewUuid(), Alarm.NodeId.NamespaceIndex));
        }

        private async ValueTask SetAcknowledgementAsync(bool acknowledged)
        {
            await Alarm.SetAcknowledgedStateAsync(m_context, acknowledged, CancellationToken.None)
                .ConfigureAwait(false);
            if (Alarm.SupportsConfirm())
            {
                await Alarm.SetConfirmedStateAsync(m_context, acknowledged, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        private ValueTask SetStateAsync(LimitAlarmStates state)
        {
            if (Alarm is ExclusiveLimitAlarmState exclusive)
            {
                return exclusive.SetLimitStateAsync(m_context, state, CancellationToken.None);
            }
            if (Alarm is NonExclusiveLimitAlarmState nonExclusive)
            {
                // Sets the four limit states only, ActiveState is set below.
                nonExclusive.SetLimitState(m_context, state);
            }
            return Alarm.SetActiveStateAsync(
                m_context, state != LimitAlarmStates.Inactive, CancellationToken.None);
        }

        private PendingEvent CreateEvent(ConditionState condition, DateTimeUtc time, DateTimeUtc receiveTime)
        {
            if (ReferenceEquals(condition, Alarm))
            {
                // A new branch already has its own EventId.
                condition.EventId!.Value = Uuid.NewUuid().ToByteString();
            }
            condition.Time!.Value = time;
            condition.ReceiveTime!.Value = receiveTime;
            var snapshot = new InstanceStateSnapshot();
            snapshot.Initialize(m_context, condition);

            // The next transition can make this state a branch before the event is delivered.
            condition.RegisterCapturedEvent(snapshot);
            return new PendingEvent(condition, snapshot);
        }

        /// <summary>
        /// Delivers the queued events in order, outside the gate. An event that fails stays in the queue.
        /// </summary>
        /// <param name="wait">
        /// Whether to wait for a delivery that is running: it can end before the events of the caller or fail.
        /// </param>
        /// <param name="cancellationToken">Cancels the delivery.</param>
        private async ValueTask ReportPendingEventsAsync(bool wait, CancellationToken cancellationToken)
        {
            do
            {
                if (!await m_delivery.WaitAsync(wait ? Timeout.Infinite : 0, cancellationToken)
                    .ConfigureAwait(false))
                {
                    return;
                }
                try
                {
                    while (TryGetPendingEvent(out PendingEvent pending))
                    {
                        await pending.Condition.ReportEventAsync(m_context, pending.Snapshot, cancellationToken)
                            .ConfigureAwait(false);
                        lock (m_pendingEventsLock)
                        {
                            m_pendingEvents.RemoveFirst();
                        }
                    }
                }
                finally
                {
                    m_delivery.Release();
                }
                // Another call can have left its event to this one after the queue was empty.
            }
            while (HasPendingEvents);
        }

        /// <summary>
        /// An event waiting for its delivery.
        /// </summary>
        /// <param name="Condition">The alarm or the branch that reports the event.</param>
        /// <param name="Snapshot">The state to report.</param>
        private readonly record struct PendingEvent(ConditionState Condition, InstanceStateSnapshot Snapshot);

        private readonly ISystemContext m_context;
        private readonly AlarmReporterOptions m_options;

        /// <summary>Serializes transitions, including their awaited state-change sinks.</summary>
        private readonly SemaphoreSlim m_gate = new(1, 1);

        /// <summary>Serializes the delivery of the events.</summary>
        private readonly SemaphoreSlim m_delivery = new(1, 1);

        /// <summary>
        /// The largest number of waiting events, apart from those of existing branches.
        /// </summary>
        private const int kMaxPendingEvents = 100;

        /// <summary>The events to deliver. Only their delivery, one at a time, removes the first one.</summary>
        private readonly LinkedList<PendingEvent> m_pendingEvents = new();
        private readonly Lock m_pendingEventsLock = new();
        private bool m_updatePending;
        private bool m_evaluated;
        private LimitAlarmStates m_state;
        private StatusCode m_quality;
        private EventSeverity m_severity;

        /// <summary>The branch of the transition in progress; kept while a failed transition is repeated.</summary>
        private ConditionState? m_newBranch;

        private readonly Lock m_lifetimeLock = new();
        private TaskCompletionSource<bool>? m_disposed;
        private int m_running;
    }
}
