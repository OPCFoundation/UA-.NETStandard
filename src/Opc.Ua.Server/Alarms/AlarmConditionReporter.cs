// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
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
    /// The state of a disabled alarm is updated but not reported. Transitions are serialized: a condition method
    /// and the end of a shelving see the alarm before or after one. Their events are delivered in the same
    /// order. A call that finds a delivery running leaves its events to it, unless
    /// <see cref="AlarmReporterOptions.WaitForDelivery"/> is set. If the delivery of an event fails, the
    /// exception is passed to the caller that delivers it and the next event or evaluation delivers the same
    /// event again. An event is delivered after the state-change sinks got its state; if one fails, the event waits
    /// until the next change or evaluation notifies them again.
    /// </para>
    /// <para>
    /// The alarm keeps up to 100 events for a sink that is slower than the transitions or fails. Then a new event
    /// of the alarm replaces its newest waiting one, and all but the last events of branches that ended are
    /// dropped: the last state of the alarm and of each branch is always delivered. A caller that waits for the
    /// delivery then waits for the event that replaced its own.
    /// </para>
    /// <para>
    /// Event and state-change sinks of the alarm must not wait for another transition or for the disposal of
    /// its reporter. A transition they or a method handler cause never waits for its delivery.
    /// </para>
    /// </remarks>
    public sealed class AlarmConditionReporter : IAsyncDisposable
    {
        /// <summary>
        /// Creates a reporter for an initialized alarm. An alarm has at most one reporter, which also creates its
        /// branches.
        /// </summary>
        /// <param name="context">The system context of the owning node manager.</param>
        /// <param name="alarm">The alarm to drive.</param>
        /// <param name="options">The options, or null for the defaults.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="context"/> or <paramref name="alarm"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="ArgumentException">
        /// The options contradict each other or <paramref name="alarm"/> is a branch.
        /// </exception>
        public AlarmConditionReporter(
            ISystemContext context,
            AlarmConditionState alarm,
            AlarmReporterOptions? options = null)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            Alarm = alarm ?? throw new ArgumentNullException(nameof(alarm));
            if (alarm.BranchId is { Value.IsNull: false })
            {
                throw new ArgumentException("A branch keeps the state it was created with.", nameof(alarm));
            }
            m_options = options ?? new AlarmReporterOptions();
            if (m_options.BranchPolicy != AlarmBranchPolicy.None && !m_options.RequireAcknowledgement)
            {
                throw new ArgumentException("Branches need states that require acknowledgement.", nameof(options));
            }
            if (m_options.MaxBranches < 0)
            {
                throw new ArgumentException("The number of branches must not be negative.", nameof(options));
            }

            // The events of the methods and timers of the alarm have the same clock.
            alarm.UseTimeProvider(m_options.TimeProvider);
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
        /// <exception cref="ArgumentOutOfRangeException">
        /// The severity of the transition is not between 1 and 1000. The alarm is unchanged.
        /// </exception>
        /// <exception cref="ObjectDisposedException">The reporter is disposed.</exception>
        public ValueTask ApplyAsync(AlarmTransition transition, CancellationToken cancellationToken = default)
        {
            return EvaluateAsync(_ => transition, cancellationToken);
        }

        /// <summary>
        /// Derives the next state of the alarm from its current state and reports the change.
        /// </summary>
        /// <param name="evaluate">
        /// Returns the new state for the current one. It runs while no other evaluation does, so the last of
        /// several concurrent evaluations sees the latest input. It runs again if the state of the alarm changed in
        /// the meantime.
        /// </param>
        /// <param name="cancellationToken">
        /// Cancels before the evaluation, or the delivery of the event, which the next call repeats. A caller
        /// that already committed the input passes <see cref="CancellationToken.None"/>, or the alarm would
        /// miss it.
        /// </param>
        /// <exception cref="OperationCanceledException">The call was canceled.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="evaluate"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// The severity of the transition is not between 1 and 1000. The alarm is unchanged.
        /// </exception>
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
            BeginCall();
            Task? laterEvents = null;
            try
            {
                long caused = await EvaluateCoreAsync(evaluate, null, cancellationToken).ConfigureAwait(false);
                if (caused != 0 || Alarm.HasQueuedEvents)
                {
                    laterEvents = await Alarm.DeliverEventsAsync(
                        m_options.WaitForDelivery ? caused : 0, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (laterEvents == null)
                {
                    EndCall();
                }
                else
                {
                    // The disposal waits for the events that other calls left to this one.
                    _ = laterEvents.ContinueWith(
                        static (_, state) => ((AlarmConditionReporter)state!).EndCall(),
                        this,
                        CancellationToken.None,
                        TaskContinuationOptions.None,
                        TaskScheduler.Default);
                }
            }
        }

        /// <summary>
        /// Moves the alarm to a state and leaves the delivery of its event to
        /// <see cref="ConditionState.DeliverEventsAsync"/>.
        /// </summary>
        /// <param name="transition">The new state.</param>
        /// <param name="applied">Is called when the alarm has the state, before its sinks are notified.</param>
        internal async ValueTask UpdateAsync(AlarmTransition transition, Action applied)
        {
            BeginCall();
            try
            {
                await EvaluateCoreAsync(_ => transition, applied, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                EndCall();
            }
        }

        /// <summary>
        /// Whether something else changed the state of the alarm since the last transition.
        /// </summary>
        /// <param name="state">The state the alarm shows now.</param>
        internal bool HasChangedState(out LimitAlarmStates state)
        {
            lock (Alarm.TransitionLock)
            {
                state = GetState(Alarm);
                return state != m_shownState && !m_updatePending;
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

        private void BeginCall()
        {
            lock (m_lifetimeLock)
            {
                if (m_disposed != null)
                {
                    throw new ObjectDisposedException(nameof(AlarmConditionReporter));
                }
                m_running++;
            }
        }

        private void EndCall()
        {
            lock (m_lifetimeLock)
            {
                m_running--;
                CompleteDisposal();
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
                m_disposed.TrySetResult(true);
            }
        }

        /// <summary>
        /// Evaluates and updates the alarm and notifies its state-change sinks.
        /// </summary>
        /// <param name="evaluate">Returns the new state for the current one.</param>
        /// <param name="onApplied">Is called when the alarm has the new state, or null.</param>
        /// <param name="cancellationToken">Cancels before the evaluation.</param>
        /// <returns>The number of the last event that was queued, or 0.</returns>
        private async ValueTask<long> EvaluateCoreAsync(
            Func<LimitAlarmStates, AlarmTransition> evaluate,
            Action? onApplied,
            CancellationToken cancellationToken)
        {
            long caused = 0;
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!m_updatePending)
                {
                    lock (Alarm.TransitionLock)
                    {
                        ReadState();
                    }
                }
                bool applied;
                do
                {
                    AlarmTransition transition = evaluate(m_state);
                    if (transition.Severity is < EventSeverity.Min or > EventSeverity.Max)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(evaluate),
                            transition.Severity,
                            "The severity of an alarm must be between 1 and 1000.");
                    }
                    transition = transition with { State = Normalize(transition.State) };
                    ConditionState.StateNotification notification = Apply(transition, out applied, out caused);
                    if (applied)
                    {
                        onApplied?.Invoke();
                    }
                    await notification.NotifyAsync(m_context).ConfigureAwait(false);
                }
                while (!applied);
            }
            finally
            {
                m_gate.Release();
            }
            return caused;
        }

        /// <summary>
        /// Acknowledges a new alarm if nobody has to: it never was active. A restored one, which has the EventId of
        /// its last event, can wait for its acknowledgement. The caller holds the transition lock.
        /// </summary>
        private void AcknowledgeNewAlarm()
        {
            if (!m_evaluated &&
                !m_options.RequireAcknowledgement &&
                m_state == LimitAlarmStates.Inactive &&
                Alarm.EventId!.Value.IsEmpty &&
                (!Alarm.AckedState!.Id!.Value || (Alarm.SupportsConfirm() && !Alarm.ConfirmedState!.Id!.Value)))
            {
                SetAcknowledgement(true);
                Alarm.NotifyStateChange(m_context);
            }
        }

        /// <summary>
        /// Reads what a transition is compared with: the alarm can be restored, or the application can have changed
        /// it since the last evaluation. The caller holds the transition lock.
        /// </summary>
        private void ReadState()
        {
            m_quality = Alarm.Quality!.Value;
            m_severity = (EventSeverity)Alarm.Severity!.Value;

            // Not every alarm type shows the state it was set to: one without limit states is only active or not.
            LimitAlarmStates shown = GetState(Alarm);
            if (shown != m_shownState)
            {
                m_shownState = shown;
                m_state = shown;
            }
        }

        /// <summary>
        /// Drops the limits a further one includes: beyond the HighHighLimit a value is beyond the HighLimit too.
        /// </summary>
        private static LimitAlarmStates Normalize(LimitAlarmStates state)
        {
            if ((state & LimitAlarmStates.HighHigh) != 0)
            {
                state &= ~LimitAlarmStates.High;
            }
            if ((state & LimitAlarmStates.LowLow) != 0)
            {
                state &= ~LimitAlarmStates.Low;
            }
            return state;
        }

        /// <summary>
        /// Gets the state an alarm shows.
        /// </summary>
        internal static LimitAlarmStates GetState(AlarmConditionState alarm)
        {
            if (alarm.ActiveState?.Id?.Value != true)
            {
                return LimitAlarmStates.Inactive;
            }
            return alarm switch
            {
                ExclusiveLimitAlarmState exclusive =>
                    GetState(exclusive.LimitState?.CurrentState?.Id?.Value ?? default),
                NonExclusiveLimitAlarmState nonExclusive => GetStates(nonExclusive),
                _ => LimitAlarmStates.High
            };

            static LimitAlarmStates GetStates(NonExclusiveLimitAlarmState alarm)
            {
                LimitAlarmStates state =
                    (alarm.HighHighState?.Id?.Value == true ? LimitAlarmStates.HighHigh : default) |
                    (alarm.HighState?.Id?.Value == true ? LimitAlarmStates.High : default) |
                    (alarm.LowState?.Id?.Value == true ? LimitAlarmStates.Low : default) |
                    (alarm.LowLowState?.Id?.Value == true ? LimitAlarmStates.LowLow : default);
                return state == LimitAlarmStates.Inactive ? LimitAlarmStates.High : Normalize(state);
            }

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
        /// Applies one transition and queues its events. Methods and timers see and report the alarm before or
        /// after it, but never a part of it. The caller holds the gate and notifies the state-change sinks.
        /// </summary>
        /// <param name="transition">The new state.</param>
        /// <param name="applied">
        /// Whether the alarm still had the state the transition was evaluated for. Otherwise it is unchanged.
        /// </param>
        /// <param name="caused">The number of the last event that was queued, or 0.</param>
        /// <returns>The notification of the state-change sinks; the events wait for it.</returns>
        private ConditionState.StateNotification Apply(
            in AlarmTransition transition, out bool applied, out long caused)
        {
            applied = true;
            caused = 0;
            Alarm.EnterTransition(m_context);
            try
            {
                if (!m_updatePending)
                {
                    LimitAlarmStates evaluated = m_state;
                    ReadState();
                    applied = m_state == evaluated;
                }
                if (applied)
                {
                    AcknowledgeNewAlarm();
                    if (m_updatePending || HasChanged(transition))
                    {
                        // An application callback that failed leaves a partly updated alarm: the next evaluation
                        // completes it.
                        bool repeated = m_updatePending;
                        m_updatePending = true;
                        caused = UpdateAlarm(transition, repeated) ? Alarm.LastQueuedEvent : 0;
                        m_updatePending = false;
                        Alarm.NotifyStateChange(m_context);
                    }
                    else if (Alarm.HasFailedNotification)
                    {
                        // A state-change sink failed: the nodes kept the changes it did not get.
                        Alarm.NotifyStateChange(m_context);
                    }
                    m_evaluated = true;
                }
            }
            catch
            {
                Alarm.LeaveTransition(out _).Fail();
                throw;
            }
            return Alarm.LeaveTransition(out _);
        }

        private bool UpdateAlarm(in AlarmTransition transition, bool repeated)
        {
            // A restored alarm has an EventId that clients got from the server before.
            Alarm.RecordEventId();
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
                Alarm.SetSeverity(m_context, transition.Severity);
            }
            if (stateChanged && active && m_options.RequireAcknowledgement)
            {
                if (m_newBranch == null)
                {
                    // Without a branch only the events of the new state can be acknowledged.
                    Alarm.ReplaceReportedState();
                }
                SetAcknowledgement(false);
            }
            else if (m_newBranch != null)
            {
                // The branch is what has to be acknowledged now.
                SetAcknowledgement(true);
            }
            if (stateChanged || repeated || (!m_evaluated && !active))
            {
                SetState(transition.State);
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

            bool initial = !m_evaluated &&
                !stateChanged &&
                !active &&
                !m_options.ReportInitialState &&
                StatusCode.IsGood(transition.Quality);
            bool report = !initial && Alarm.EnabledState!.Id!.Value;
            if (report)
            {
                DateTimeUtc now = Alarm.TimeProvider.GetUtcNow();
                // Another event, for example of a method call, can be newer than the cause of this one: the Time
                // of the events of a condition never goes back.
                DateTimeUtc last = Alarm.Time!.Value;
                DateTimeUtc time = transition.Time != DateTimeUtc.MinValue && transition.Time >= last
                    ? transition.Time
                    : now >= last ? now : last;
                Alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
                QueueEvent(Alarm, time, now);
                if (m_newBranch != null)
                {
                    // It already has its own EventId.
                    QueueEvent(m_newBranch, time, now);
                }
            }

            m_state = transition.State;
            m_shownState = GetState(Alarm);
            m_newBranch = null;
            return report;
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

        private void SetAcknowledgement(bool acknowledged)
        {
            Alarm.SetAcknowledgedState(m_context, acknowledged);
            if (Alarm.SupportsConfirm())
            {
                Alarm.SetConfirmedState(m_context, acknowledged);
            }
        }

        private void SetState(LimitAlarmStates state)
        {
            if (Alarm is ExclusiveLimitAlarmState exclusive)
            {
                exclusive.SetLimitState(m_context, state);
                return;
            }
            if (Alarm is NonExclusiveLimitAlarmState nonExclusive)
            {
                // Sets the four limit states only, ActiveState is set below.
                nonExclusive.SetLimitState(m_context, state);
            }
            Alarm.SetActiveState(m_context, state != LimitAlarmStates.Inactive);
        }

        private void QueueEvent(ConditionState condition, DateTimeUtc time, DateTimeUtc receiveTime)
        {
            condition.Time!.Value = time;
            condition.ReceiveTime!.Value = receiveTime;
            condition.QueueEvent(m_context);
        }

        private readonly ISystemContext m_context;
        private readonly AlarmReporterOptions m_options;

        /// <summary>Serializes transitions, including their awaited state-change sinks.</summary>
        private readonly SemaphoreSlim m_gate = new(1, 1);

        private bool m_updatePending;
        private bool m_evaluated;
        private LimitAlarmStates m_state;

        /// <summary>The state the alarm showed when <see cref="m_state"/> was read or set.</summary>
        private LimitAlarmStates m_shownState;

        private StatusCode m_quality;
        private EventSeverity m_severity;

        /// <summary>The branch of the transition in progress; kept while a failed transition is repeated.</summary>
        private ConditionState? m_newBranch;

        private readonly Lock m_lifetimeLock = new();
        private TaskCompletionSource<bool>? m_disposed;
        private int m_running;
    }
}
