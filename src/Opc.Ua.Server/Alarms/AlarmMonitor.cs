// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Evaluates an alarm when its input changes and reports the changes of its state.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each publication of a variable is captured before anybody is notified of it, and evaluated after its
    /// monitored items were: a client never gets an event before the value that caused it, and a later write
    /// does not hide the captured one. Later publications and expired timers wait for the notification of the
    /// earlier publications, so the samples are evaluated in their order. A publication whose notification
    /// failed is evaluated with the next sample. One thread at a time evaluates the samples and one reports the
    /// resulting transitions. So neither waits for the event sinks, and an event sink may write to the input.
    /// </para>
    /// <para>
    /// The alarm keeps up to <see cref="kMaxPending"/> transitions for a sink that is slower than the input.
    /// Then the newest one is replaced: the state the alarm has in the end and the older transitions are always
    /// reported, but not each change in between.
    /// </para>
    /// </remarks>
    internal sealed class AlarmMonitor : IAsyncDisposable, INodeStateChangeFailureObserver
    {
        public AlarmMonitor(
            ISystemContext context,
            AlarmConditionState alarm,
            BaseVariableState input,
            IAlarmRule rule,
            AlarmEvaluationOptions options,
            TimeProvider timeProvider,
            ILogger logger,
            Action<AlarmConditionState> onRemoved)
        {
            m_alarm = alarm;
            m_onRemoved = onRemoved;
            m_input = input;
            m_rule = rule;
            m_timeProvider = timeProvider;
            m_logger = logger;
            m_onDelay = options.OnDelay;
            m_offDelay = options.OffDelay;
            m_severity = options.Severity;
            m_severitySelector = options.SeveritySelector;
            m_normalSeverity = options.NormalSeverity;
            m_message = options.Message;
            m_reporter = new AlarmConditionReporter(context, alarm, new AlarmReporterOptions
            {
                RequireAcknowledgement = options.RequireAcknowledgement,
                BranchPolicy = options.BranchPolicy,
                MaxBranches = options.MaxBranches,
                TimeProvider = timeProvider
            });
        }

        /// <summary>
        /// Evaluates the current values and starts to follow their changes.
        /// </summary>
        public void Start()
        {
            m_delayTimer = m_timeProvider.CreateTimer(
                static state => ((AlarmMonitor)state!).Post(SampleKind.Delay),
                this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (m_rule.SamplingInterval is { } interval)
            {
                m_samplingTimer = m_timeProvider.CreateTimer(
                    static state => ((AlarmMonitor)state!).Post(SampleKind.Input),
                    this, interval, interval);
            }

            // The synchronous handlers run before the one of the monitored items and the asynchronous ones after it.
            m_input.StateChanged += OnInputChanged;
            m_input.StateChangedAsync += OnInputChangedAsync;
            m_rule.Reference?.StateChanged += OnReferenceChanged;
            m_rule.Reference?.StateChangedAsync += OnReferenceChangedAsync;
            m_alarm.StateChanged += OnAlarmChanged;
            Post(SampleKind.Input);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            m_input.StateChanged -= OnInputChanged;
            m_input.StateChangedAsync -= OnInputChangedAsync;
            m_rule.Reference?.StateChanged -= OnReferenceChanged;
            m_rule.Reference?.StateChangedAsync -= OnReferenceChangedAsync;
            m_alarm.StateChanged -= OnAlarmChanged;
            Task idle = Task.CompletedTask;
            lock (m_lock)
            {
                m_disposed = true;
                m_captured.Clear();
                m_samples.Clear();
                m_transitions.Clear();
                if (m_evaluating || m_reporting)
                {
                    m_idle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    idle = m_idle.Task;
                }
            }
            // A running evaluation still sets the delay timer.
            await idle.ConfigureAwait(false);
            m_samplingTimer?.Dispose();
            m_delayTimer?.Dispose();
            await m_reporter.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Ends the evaluation when the alarm is removed from the address space.
        /// </summary>
        private void OnAlarmChanged(ISystemContext context, NodeState node, NodeStateChangeMasks changes)
        {
            if ((changes & NodeStateChangeMasks.Deleted) != 0)
            {
                // An event sink may remove the alarm, so this does not wait for the event sinks.
                _ = EndAsync();
                m_onRemoved(m_alarm);
            }
        }

        private async Task EndAsync()
        {
            try
            {
                await DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.AlarmEvaluationFailed(ex, m_alarm.NodeId);
            }
        }

        /// <summary>
        /// What a publication of the input is: a sample, unless a timer samples the input.
        /// </summary>
        private SampleKind InputKind => m_samplingTimer == null ? SampleKind.Input : SampleKind.Publication;

        private void OnInputChanged(ISystemContext context, NodeState node, NodeStateChangeMasks changes)
        {
            if ((changes & NodeStateChangeMasks.Value) != 0)
            {
                Publish(m_publishedInput, InputKind);
            }
        }

        private ValueTask OnInputChangedAsync(
            ISystemContext context, NodeState node, NodeStateChangeMasks changes, CancellationToken cancellationToken)
        {
            if ((changes & NodeStateChangeMasks.Value) != 0)
            {
                Complete(GetPublication(m_publishedInput), InputKind);
            }
            return default;
        }

        private void OnReferenceChanged(ISystemContext context, NodeState node, NodeStateChangeMasks changes)
        {
            if ((changes & NodeStateChangeMasks.Value) != 0)
            {
                Publish(m_publishedReference, SampleKind.Reference);
            }
        }

        private ValueTask OnReferenceChangedAsync(
            ISystemContext context, NodeState node, NodeStateChangeMasks changes, CancellationToken cancellationToken)
        {
            if ((changes & NodeStateChangeMasks.Value) != 0)
            {
                Complete(GetPublication(m_publishedReference), SampleKind.Reference);
            }
            return default;
        }

        /// <inheritdoc/>
        void INodeStateChangeFailureObserver.OnStateChangeFailed(NodeState node, NodeStateChangeMasks changes)
        {
            if ((changes & NodeStateChangeMasks.Value) == 0)
            {
                return;
            }
            if (GetPublication(ReferenceEquals(node, m_input) ? m_publishedInput : m_publishedReference) is { } sample)
            {
                SetState(sample, SampleState.Failed);
            }
        }

        /// <summary>
        /// Captures the sample of a publication and remembers it for the handler that runs after the notification.
        /// </summary>
        private void Publish(AsyncLocal<Sample?> publication, SampleKind kind)
        {
            // A handler can publish another value during the notification of this one.
            Sample? outer = GetPublication(publication);
            if (Capture(kind) is { } sample)
            {
                sample.Outer = outer;
                publication.Value = sample;
            }
        }

        /// <summary>
        /// Gets the innermost publication of this execution context that still notifies. The context can also have
        /// a publication that ended: a handler cannot reset the value in the context of its caller.
        /// </summary>
        private Sample? GetPublication(AsyncLocal<Sample?> publication)
        {
            Sample? sample = publication.Value;
            lock (m_lock)
            {
                while (sample != null && sample.State != SampleState.Notifying)
                {
                    sample = sample.Outer;
                }
            }
            return sample;
        }

        private void Complete(Sample? sample, SampleKind kind)
        {
            // The first publication can have started before the synchronous handler was added.
            if ((sample ?? Capture(kind)) is { } completed)
            {
                SetState(completed, SampleState.Completed);
            }
        }

        /// <summary>
        /// Reads the variables. The sample is evaluated once it and all earlier ones are completed.
        /// </summary>
        /// <returns>The sample, or null if the monitor is disposed.</returns>
        private Sample? Capture(SampleKind kind)
        {
            Sample sample;
            bool dropped;
            lock (m_lock)
            {
                if (m_disposed)
                {
                    return null;
                }
                sample = CreateSample(kind);
                dropped = Add(m_captured, sample);
            }
            WarnIf(dropped);
            return sample;
        }

        /// <summary>
        /// Ends the notification of a sample and evaluates the samples that do not wait for another one.
        /// </summary>
        private void SetState(Sample sample, SampleState state)
        {
            bool dropped = false;
            int ready = 0;
            lock (m_lock)
            {
                sample.State = state;

                // The samples up to the last completed one before the first that still notifies. A failed one
                // waits for the next completed one.
                int count = 0;
                foreach (Sample captured in m_captured)
                {
                    if (captured.State == SampleState.Notifying)
                    {
                        break;
                    }
                    count++;
                    if (captured.State == SampleState.Completed)
                    {
                        ready = count;
                    }
                }
                for (int i = 0; i < ready; i++)
                {
                    Sample next = m_captured.First!.Value;
                    m_captured.RemoveFirst();
                    if (next.Kind != SampleKind.Publication)
                    {
                        dropped |= Add(m_samples, next);
                    }
                }
            }
            WarnIf(dropped);
            if (ready > 0)
            {
                Process();
            }
        }

        /// <summary>
        /// Evaluates the current values, for example because a timer expired. Values that are published at the
        /// moment are notified first.
        /// </summary>
        private void Post(SampleKind kind)
        {
            Complete(null, kind);
        }

        /// <summary>
        /// Reads the variables. The caller holds the lock.
        /// </summary>
        private Sample CreateSample(SampleKind kind)
        {
            return new Sample(
                Read(m_input),
                m_rule.Reference is { } reference ? Read(reference) : default,
                m_timeProvider.GetTimestamp())
            {
                Kind = kind
            };
        }

        /// <summary>
        /// Adds a sample. It replaces the newest waiting one if there are too many: the older changes and the last
        /// values are always evaluated. A value that is being published stays, because the later samples wait for
        /// its notification. The evaluation does not wait for event sinks, so this only happens when a function of
        /// the application or a value notification hangs.
        /// </summary>
        /// <returns>Whether a sample was replaced.</returns>
        private static bool Add(LinkedList<Sample> samples, Sample sample)
        {
            LinkedListNode<Sample>? newest = samples.Count < kMaxPending ? null : samples.Last;
            while (newest?.Value.State == SampleState.Notifying)
            {
                newest = newest.Previous;
            }
            samples.AddLast(sample);
            if (newest == null)
            {
                return false;
            }
            if (sample.Kind < newest.Value.Kind)
            {
                // The rule has not seen the values of the replaced sample or the end of its delay.
                sample.Kind = newest.Value.Kind;
            }
            samples.Remove(newest);
            return true;
        }

        /// <summary>
        /// Logs the begin of an overload.
        /// </summary>
        private void WarnIf(bool overloaded)
        {
            if (overloaded && Interlocked.Exchange(ref m_overloaded, 1) == 0)
            {
                m_logger.AlarmOverloaded(m_alarm.NodeId);
            }
        }

        private static DataValue Read(BaseVariableState variable)
        {
            // Reads the three attributes in one step: a write between them would mix two samples.
            ValueReadRequest value = variable.CreateValueReadRequest(default, default);
            return new DataValue(value.CachedValue, value.CachedStatusCode, value.CachedTimestamp);
        }

        /// <summary>
        /// Evaluates the samples and reports the transitions, unless other threads already do.
        /// </summary>
        private void Process()
        {
            bool evaluate;
            lock (m_lock)
            {
                evaluate = !m_evaluating && m_samples.Count > 0;
                m_evaluating |= evaluate;
            }
            if (evaluate)
            {
                EvaluateSamples();
            }

            // Handles its own errors. It runs to its end here unless a sink of the alarm is asynchronous.
            _ = ReportTransitionsAsync();
        }

        private void EvaluateSamples()
        {
            while (true)
            {
                Sample sample;
                lock (m_lock)
                {
                    if (m_samples.Count == 0)
                    {
                        m_evaluating = false;
                        CompleteDisposal();
                        return;
                    }
                    sample = m_samples.First!.Value;
                    m_samples.RemoveFirst();
                }
                try
                {
                    if (Evaluate(sample) is { } transition)
                    {
                        WarnIf(Enqueue(transition));
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    m_logger.AlarmEvaluationFailed(ex, m_alarm.NodeId);
                }
            }
        }

        /// <summary>
        /// Adds a transition for the reporter, which ignores one that changes nothing.
        /// </summary>
        /// <returns>Whether it replaced another one because there are too many.</returns>
        private bool Enqueue(in AlarmTransition transition)
        {
            lock (m_lock)
            {
                if (m_disposed || IsLast(transition))
                {
                    return false;
                }
                bool full = m_transitions.Count >= kMaxPending;
                if (full)
                {
                    m_transitions.RemoveLast();
                    if (IsLast(transition))
                    {
                        return true;
                    }
                }
                m_transitions.AddLast(transition);
                return full;
            }

            bool IsLast(in AlarmTransition next)
            {
                return m_transitions.Last is { Value: var last } &&
                    last.State == next.State &&
                    last.Quality == next.Quality &&
                    last.Severity == next.Severity;
            }
        }

        private async Task ReportTransitionsAsync()
        {
            lock (m_lock)
            {
                if (m_reporting)
                {
                    return;
                }
                m_reporting = true;
            }
            while (true)
            {
                AlarmTransition transition;
                lock (m_lock)
                {
                    if (m_transitions.First is not { } first)
                    {
                        m_reporting = false;
                        Volatile.Write(ref m_overloaded, 0);
                        CompleteDisposal();
                        return;
                    }
                    transition = first.Value;
                    m_transitions.RemoveFirst();
                }
                try
                {
                    await m_reporter.ApplyAsync(transition).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The reporter keeps the event and delivers it with the next transition.
                    m_logger.AlarmEvaluationFailed(ex, m_alarm.NodeId);
                }
            }
        }

        /// <summary>
        /// Tells the disposal that nothing runs any more. The caller holds the lock.
        /// </summary>
        private void CompleteDisposal()
        {
            if (!m_evaluating && !m_reporting)
            {
                m_idle?.TrySetResult(true);
            }
        }

        private AlarmTransition? Evaluate(Sample sample)
        {
            if (sample.Kind != SampleKind.Delay)
            {
                TimeSpan elapsed = m_lastSample is { } last
                    ? m_timeProvider.GetElapsedTime(last, sample.Timestamp)
                    : TimeSpan.Zero;
                m_lastSample = sample.Timestamp;

                // Only a new target gives the input time to follow, not one that is published again.
                if (!StatusCode.IsBad(sample.Reference.StatusCode) &&
                    (m_targetTime == null || sample.Reference.WrappedValue != m_target))
                {
                    m_target = sample.Reference.WrappedValue;
                    m_targetTime = sample.Timestamp;
                }
                if (m_rule.Evaluate(sample.Input, sample.Reference, elapsed, m_state) is not { } evaluation)
                {
                    return null;
                }
                m_evaluation = evaluation;
            }
            return GetTransition(m_evaluation, sample);
        }

        /// <summary>
        /// Returns the transition of an evaluation, which has its quality only while a delay keeps the state.
        /// </summary>
        private AlarmTransition GetTransition(AlarmEvaluation evaluation, Sample sample)
        {
            bool active = evaluation.State != LimitAlarmStates.Inactive;
            TimeSpan pending = TimeSpan.Zero;
            TimeSpan remaining = TimeSpan.Zero;
            if (active != (m_state != LimitAlarmStates.Inactive))
            {
                m_delayStart ??= sample.Timestamp;
                pending = m_timeProvider.GetElapsedTime(m_delayStart.Value, sample.Timestamp);
                remaining = GetRemainingDelay(active, pending, sample.Timestamp);
            }

            if (remaining > TimeSpan.Zero)
            {
                // A part of the delay is over if the sample waited for a notification. Timers have a resolution
                // of 1 ms and a longest time; an early one is started again.
                TimeSpan due = remaining - m_timeProvider.GetElapsedTime(sample.Timestamp);
                double milliseconds = Math.Min(
                    Math.Max(Math.Ceiling(due.TotalMilliseconds), 0), MaxTimerDueTime);
                m_delayTimer!.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
                evaluation = evaluation with { State = m_state };
            }
            else
            {
                if (pending > TimeSpan.Zero)
                {
                    // The transition happens now, not when the input changed.
                    evaluation = evaluation with { Time = DateTimeUtc.MinValue };
                }
                m_delayStart = null;
                m_delayTimer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            m_state = evaluation.State;
            return new AlarmTransition
            {
                State = evaluation.State,
                Quality = evaluation.Quality,
                Severity = GetSeverity(evaluation),
                Message = m_message?.Invoke(evaluation) ?? CreateMessage(evaluation),
                Time = evaluation.Time
            };
        }

        /// <summary>
        /// Returns the time until the alarm may change its state.
        /// </summary>
        /// <param name="active">Whether it becomes active.</param>
        /// <param name="pending">How long the input asks for the change.</param>
        /// <param name="now">The time of the sample.</param>
        private TimeSpan GetRemainingDelay(bool active, TimeSpan pending, long now)
        {
            if (active && m_rule.ExpectedTime is { } expectedTime)
            {
                // The input has this time to follow a new target; the delay starts when it is over.
                TimeSpan overdue = m_timeProvider.GetElapsedTime(m_targetTime!.Value, now) - expectedTime;
                pending = overdue < pending ? overdue : pending;
            }
            return (active ? m_onDelay : m_offDelay) - pending;
        }

        private EventSeverity GetSeverity(in AlarmEvaluation evaluation)
        {
            if (evaluation.State == LimitAlarmStates.Inactive)
            {
                return m_normalSeverity;
            }
            PropertyState<ushort>? severity = m_alarm is not LimitAlarmState limits ? null : evaluation.State switch
            {
                LimitAlarmStates.HighHigh => limits.SeverityHighHigh,
                LimitAlarmStates.High => limits.SeverityHigh,
                LimitAlarmStates.Low => limits.SeverityLow,
                _ => limits.SeverityLowLow
            };
            return severity != null
                ? (EventSeverity)severity.Value
                : m_severitySelector?.Invoke(evaluation) ?? m_severity;
        }

        private LocalizedText CreateMessage(in AlarmEvaluation evaluation)
        {
            string state = evaluation.State == LimitAlarmStates.Inactive
                ? "normal"
                : m_alarm is LimitAlarmState ? evaluation.State.ToString() : "active";
            return new LocalizedText(StatusCode.IsBad(evaluation.Quality)
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} is {1}, its input is {2}.", m_alarm.BrowseName.Name, state, evaluation.Quality)
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} is {1} at {2}.", m_alarm.BrowseName.Name, state, evaluation.Value));
        }

        /// <summary>
        /// What caused an evaluation. A greater kind includes what a smaller one does.
        /// </summary>
        private enum SampleKind
        {
            /// <summary>
            /// The input changed but is sampled by a timer. The sample only makes the timer wait for the notification.
            /// </summary>
            Publication,

            /// <summary>A delay ended.</summary>
            Delay,

            /// <summary>The setpoint, normal value or target changed.</summary>
            Reference,

            /// <summary>The input changed or was sampled.</summary>
            Input
        }

        /// <summary>
        /// How far the notification of a sample is.
        /// </summary>
        private enum SampleState
        {
            /// <summary>The value is being published.</summary>
            Notifying,

            /// <summary>The monitored items got the value, or it is the sample of a timer.</summary>
            Completed,

            /// <summary>A sink failed. The variable publishes its value again with the next change.</summary>
            Failed
        }

        /// <summary>
        /// The values of the variables at one time.
        /// </summary>
        private sealed record class Sample(DataValue Input, DataValue Reference, long Timestamp)
        {
            /// <summary>What caused the evaluation. Protected by the lock of the monitor while the sample waits.</summary>
            public SampleKind Kind { get; set; }

            /// <summary>Protected by the lock of the monitor.</summary>
            public SampleState State { get; set; }

            /// <summary>The publication whose notification published this one, or null.</summary>
            public Sample? Outer { get; set; }
        }

        /// <summary>
        /// The longest due time of a timer in milliseconds.
        /// </summary>
        internal const double MaxTimerDueTime = 4294967294.0;

        /// <summary>
        /// The largest number of captured samples, apart from the values being published, of samples to evaluate
        /// and of transitions to report.
        /// </summary>
        private const int kMaxPending = 100;

        private readonly Action<AlarmConditionState> m_onRemoved;
        private readonly AlarmConditionState m_alarm;
        private readonly BaseVariableState m_input;
        private readonly IAlarmRule m_rule;
        private readonly TimeProvider m_timeProvider;
        private readonly ILogger m_logger;
        private readonly AlarmConditionReporter m_reporter;
        private readonly TimeSpan m_onDelay;
        private readonly TimeSpan m_offDelay;
        private readonly EventSeverity m_severity;
        private readonly Func<AlarmEvaluation, EventSeverity>? m_severitySelector;
        private readonly EventSeverity m_normalSeverity;
        private readonly Func<AlarmEvaluation, LocalizedText>? m_message;
        private ITimer? m_samplingTimer;
        private ITimer? m_delayTimer;

        private readonly Lock m_lock = new();

        /// <summary>The samples that wait for the end of a notification.</summary>
        private readonly LinkedList<Sample> m_captured = new();

        /// <summary>The samples to evaluate.</summary>
        private readonly LinkedList<Sample> m_samples = new();
        private readonly LinkedList<AlarmTransition> m_transitions = new();
        private TaskCompletionSource<bool>? m_idle;
        private bool m_evaluating;
        private bool m_reporting;
        private bool m_disposed;
        private int m_overloaded;

        // Ambient (keep): leads from the synchronous to the asynchronous change handler of the same
        // publication; the public NodeState handlers carry no publication token.
        private readonly AsyncLocal<Sample?> m_publishedInput = new();

        // Ambient (keep): the same for the reference variable.
        private readonly AsyncLocal<Sample?> m_publishedReference = new();

        // Used by the evaluation only.
        private LimitAlarmStates m_state;
        private AlarmEvaluation m_evaluation;
        private long? m_lastSample;
        private long? m_delayStart;
        private Variant m_target;
        private long? m_targetTime;
    }

    /// <summary>
    /// Log messages of <see cref="AlarmMonitor"/>.
    /// </summary>
    internal static partial class AlarmMonitorLog
    {
        [LoggerMessage(EventId = ServerEventIds.AlarmMonitor + 0, Level = LogLevel.Error,
            Message = "The evaluation of alarm {NodeId} failed.")]
        public static partial void AlarmEvaluationFailed(this ILogger logger, Exception exception, NodeId nodeId);

        [LoggerMessage(EventId = ServerEventIds.AlarmMonitor + 1, Level = LogLevel.Warning,
            Message = "Alarm {NodeId} cannot keep up with its input. Some changes of its state are not reported.")]
        public static partial void AlarmOverloaded(this ILogger logger, NodeId nodeId);
    }
}
