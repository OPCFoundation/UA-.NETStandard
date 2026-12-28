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
    /// One thread at a time evaluates the samples and one reports the resulting transitions. So neither waits for
    /// the event sinks, and an event sink may write to the input. The alarm keeps up to
    /// <see cref="SampleMonitor.kMaxPending"/> transitions for a sink that is slower than the input. Then the
    /// newest one is replaced: the state the alarm has in the end and the older transitions are always reported,
    /// but not each change in between.
    /// </remarks>
    internal sealed class AlarmMonitor : SampleMonitor
    {
        public AlarmMonitor(
            ISystemContext context,
            AlarmConditionState alarm,
            BaseVariableState input,
            IAlarmRule rule,
            AlarmEvaluationOptions options,
            TimeProvider timeProvider,
            ILogger logger,
            Action<ConditionState> onRemoved)
            : base(alarm, input, rule.Reference, rule.SamplingInterval, timeProvider, logger, onRemoved)
        {
            m_alarm = alarm;
            m_rule = rule;
            m_state = AlarmConditionReporter.GetState(alarm);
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

        /// <inheritdoc/>
        protected override bool IsReporting => m_reporting;

        /// <inheritdoc/>
        public override void Start()
        {
            m_delayTimer = TimeProvider.CreateTimer(
                static state => ((AlarmMonitor)state!).Post(SampleKind.Delay),
                this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            base.Start();
        }

        /// <inheritdoc/>
        public override async ValueTask DisposeAsync()
        {
            // A running evaluation still sets the delay timer.
            await base.DisposeAsync().ConfigureAwait(false);
            m_delayTimer?.Dispose();
            await m_reporter.DisposeAsync().ConfigureAwait(false);
        }

        /// <inheritdoc/>
        protected override void OnDisposing()
        {
            m_transitions.Clear();
        }

        /// <inheritdoc/>
        protected override void Evaluate(Sample sample)
        {
            if (GetTransition(sample) is { } transition)
            {
                WarnIf(Enqueue(transition));
            }
        }

        /// <inheritdoc/>
        protected override void OnEvaluated()
        {
            // Handles its own errors. It runs to its end here unless a sink of the alarm is asynchronous.
            _ = ReportTransitionsAsync();
        }

        /// <summary>
        /// Adds a transition for the reporter, which ignores one that changes nothing.
        /// </summary>
        /// <returns>Whether it replaced another one because there are too many.</returns>
        private bool Enqueue(in AlarmTransition transition)
        {
            lock (SyncRoot)
            {
                if (IsDisposed || IsLast(transition))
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
            lock (SyncRoot)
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
                lock (SyncRoot)
                {
                    if (m_transitions.First is not { } first)
                    {
                        m_reporting = false;
                        EndOverload();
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
                    Logger.AlarmEvaluationFailed(ex, m_alarm.NodeId);
                }
            }
        }

        private AlarmTransition? GetTransition(Sample sample)
        {
            if (sample.Kind != SampleKind.Delay)
            {
                TimeSpan elapsed = m_lastSample is { } last
                    ? TimeProvider.GetElapsedTime(last, sample.Timestamp)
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
                if (sample.Kind == SampleKind.Reference)
                {
                    // The change of the setpoint, normal value or target caused the event.
                    evaluation = evaluation with { Time = sample.Reference.SourceTimestamp };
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
                pending = TimeProvider.GetElapsedTime(m_delayStart.Value, sample.Timestamp);
                remaining = GetRemainingDelay(active, pending, sample.Timestamp);
            }

            if (remaining > TimeSpan.Zero)
            {
                // A part of the delay is over if the sample waited for a notification. Timers have a resolution
                // of 1 ms and a longest time; an early one is started again.
                TimeSpan due = remaining - TimeProvider.GetElapsedTime(sample.Timestamp);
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
                TimeSpan overdue = TimeProvider.GetElapsedTime(m_targetTime!.Value, now) - expectedTime;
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
            // The same order as that of the effective state of a non-exclusive alarm with several states.
            var limits = m_alarm as LimitAlarmState;
            PropertyState<ushort>? severity =
                (evaluation.State & LimitAlarmStates.HighHigh) != 0 ? limits?.SeverityHighHigh
                : (evaluation.State & LimitAlarmStates.LowLow) != 0 ? limits?.SeverityLowLow
                : (evaluation.State & LimitAlarmStates.High) != 0 ? limits?.SeverityHigh
                : limits?.SeverityLow;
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
        /// The longest due time of a timer in milliseconds.
        /// </summary>
        internal const double MaxTimerDueTime = 4294967294.0;

        private readonly AlarmConditionState m_alarm;
        private readonly IAlarmRule m_rule;
        private readonly AlarmConditionReporter m_reporter;
        private readonly TimeSpan m_onDelay;
        private readonly TimeSpan m_offDelay;
        private readonly EventSeverity m_severity;
        private readonly Func<AlarmEvaluation, EventSeverity>? m_severitySelector;
        private readonly EventSeverity m_normalSeverity;
        private readonly Func<AlarmEvaluation, LocalizedText>? m_message;
        private ITimer? m_delayTimer;
        private readonly LinkedList<AlarmTransition> m_transitions = new();
        private bool m_reporting;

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
