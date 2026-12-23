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
    /// Each change of a variable is captured where it happens and evaluated in order by one worker, which runs on
    /// the thread of the first change and ends when no samples are left. So the writer of the input is not
    /// blocked by another evaluation, and an event sink may write to the input.
    /// </remarks>
    internal sealed class AlarmMonitor : IAsyncDisposable
    {
        public AlarmMonitor(
            ISystemContext context,
            AlarmConditionState alarm,
            BaseVariableState input,
            IAlarmRule rule,
            AlarmEvaluationOptions options,
            TimeProvider timeProvider,
            ILogger logger)
        {
            m_alarm = alarm;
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
            else
            {
                // The asynchronous handlers run after the one of the monitored items, so a client never gets an
                // event before the value that caused it.
                m_input.StateChangedAsync += OnInputChangedAsync;
                m_rule.Reference?.StateChangedAsync += OnReferenceChangedAsync;
            }
            Post(SampleKind.Input);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            m_input.StateChangedAsync -= OnInputChangedAsync;
            m_rule.Reference?.StateChangedAsync -= OnReferenceChangedAsync;
            Task idle = Task.CompletedTask;
            lock (m_lock)
            {
                m_disposed = true;
                m_samples.Clear();
                if (m_working)
                {
                    m_idle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    idle = m_idle.Task;
                }
            }
            // The worker still sets the delay timer.
            await idle.ConfigureAwait(false);
            m_samplingTimer?.Dispose();
            m_delayTimer?.Dispose();
            await m_reporter.DisposeAsync().ConfigureAwait(false);
        }

        private ValueTask OnInputChangedAsync(
            ISystemContext context, NodeState node, NodeStateChangeMasks changes, CancellationToken cancellationToken)
        {
            if ((changes & NodeStateChangeMasks.Value) != 0)
            {
                Post(SampleKind.Input);
            }
            return default;
        }

        private ValueTask OnReferenceChangedAsync(
            ISystemContext context, NodeState node, NodeStateChangeMasks changes, CancellationToken cancellationToken)
        {
            if ((changes & NodeStateChangeMasks.Value) != 0)
            {
                Post(SampleKind.Reference);
            }
            return default;
        }

        /// <summary>
        /// Captures a sample and evaluates it unless another thread is already evaluating.
        /// </summary>
        private void Post(SampleKind kind)
        {
            lock (m_lock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_samples.Enqueue(new Sample(
                    kind,
                    Read(m_input),
                    m_rule.Reference is { } reference ? Read(reference) : default,
                    m_timeProvider.GetTimestamp()));
                if (m_working)
                {
                    return;
                }
                m_working = true;
            }

            // Handles its own errors. It runs to its end here unless a sink of the alarm is asynchronous.
            _ = ProcessSamplesAsync();
        }

        private static DataValue Read(BaseVariableState variable)
        {
            // Reads the three attributes in one step: a write between them would mix two samples.
            ValueReadRequest value = variable.CreateValueReadRequest(default, default);
            return new DataValue(value.CachedValue, value.CachedStatusCode, value.CachedTimestamp);
        }

        private async Task ProcessSamplesAsync()
        {
            while (true)
            {
                Sample sample;
                lock (m_lock)
                {
                    if (m_samples.Count == 0)
                    {
                        m_working = false;
                        m_idle?.TrySetResult(true);
                        return;
                    }
                    sample = m_samples.Dequeue();
                }
                try
                {
                    await ProcessAsync(sample).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The reporter keeps the event and delivers it with the next evaluation.
                    m_logger.AlarmEvaluationFailed(ex, m_alarm.NodeId);
                }
            }
        }

        private ValueTask ProcessAsync(Sample sample)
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
                    return default;
                }
                m_evaluation = evaluation;
            }
            return ApplyAsync(m_evaluation, sample);
        }

        /// <summary>
        /// Reports an evaluation, or its quality only while a delay keeps the state.
        /// </summary>
        private ValueTask ApplyAsync(AlarmEvaluation evaluation, Sample sample)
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
                // Timers have a resolution of 1 ms and a longest time; an early one is started again.
                double milliseconds = Math.Min(Math.Ceiling(remaining.TotalMilliseconds), kMaxTimerDueTime);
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
            return m_reporter.ApplyAsync(new AlarmTransition
            {
                State = evaluation.State,
                Quality = evaluation.Quality,
                Severity = GetSeverity(evaluation),
                Message = m_message?.Invoke(evaluation) ?? CreateMessage(evaluation),
                Time = evaluation.Time
            });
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
        /// What caused an evaluation.
        /// </summary>
        private enum SampleKind
        {
            /// <summary>The input changed or was sampled.</summary>
            Input,

            /// <summary>The setpoint, normal value or target changed.</summary>
            Reference,

            /// <summary>A delay ended.</summary>
            Delay
        }

        /// <summary>
        /// The values of the variables at one time.
        /// </summary>
        private readonly record struct Sample(
            SampleKind Kind, DataValue Input, DataValue Reference, long Timestamp);

        /// <summary>
        /// The longest due time of a timer in milliseconds.
        /// </summary>
        private const double kMaxTimerDueTime = 4294967294.0;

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
        private readonly Queue<Sample> m_samples = new();
        private TaskCompletionSource<bool>? m_idle;
        private bool m_working;
        private bool m_disposed;

        // Used by the worker only.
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
    }
}
