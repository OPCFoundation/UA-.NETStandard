// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Evaluates the published values of a variable for a condition.
    /// </summary>
    /// <remarks>
    /// Each published value of a variable is captured before its monitored items get it, and evaluated after they
    /// have it: a client never gets an event before the value that caused it, and a later write does not hide
    /// the captured one. It is the same value, also if the variable has a value source or read middleware. A value
    /// that a synchronous change handler replaces before that is not evaluated, because no
    /// client gets it. Later publications and expired timers wait for the notification of the earlier
    /// publications, so the samples are evaluated in their order. A timer
    /// evaluates the last published values, not one that a writer set but did not publish yet. A value whose
    /// publication failed is not evaluated, because the clients may not have it: it and the later samples that
    /// contain it are discarded once the variable was published again. One thread at a time evaluates.
    /// </remarks>
    internal abstract class SampleMonitor : IAsyncDisposable, IPublishedValueObserver
    {
        /// <summary>
        /// Creates the monitor.
        /// </summary>
        /// <param name="context">The context to read the variables with.</param>
        /// <param name="condition">The condition that depends on the variables.</param>
        /// <param name="input">The variable to evaluate.</param>
        /// <param name="reference">The variable the input is compared with, or null.</param>
        /// <param name="samplingInterval">
        /// How often the input is sampled, or null to evaluate every publication.
        /// </param>
        /// <param name="timeProvider">The clock.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="onRemoved">Is called when the condition is removed from the address space.</param>
        protected SampleMonitor(
            ISystemContext context,
            ConditionState condition,
            BaseVariableState input,
            BaseVariableState? reference,
            TimeSpan? samplingInterval,
            TimeProvider timeProvider,
            ILogger logger,
            Action<ConditionState> onRemoved)
        {
            Context = context;
            m_condition = condition;
            m_input = input;
            m_reference = reference;
            m_samplingInterval = samplingInterval;
            TimeProvider = timeProvider;
            Logger = logger;
            m_onRemoved = onRemoved;
        }

        /// <inheritdoc/>
        public ISystemContext Context { get; }

        /// <summary>The clock.</summary>
        protected TimeProvider TimeProvider { get; }

        /// <summary>The logger.</summary>
        protected ILogger Logger { get; }

        /// <summary>Protects the state of the monitor. Nothing is evaluated or reported while it is held.</summary>
        protected Lock SyncRoot { get; } = new();

        /// <summary>Whether the monitor is disposed. The caller holds the lock.</summary>
        protected bool IsDisposed { get; private set; }

        /// <summary>
        /// Whether changes of the condition are being reported; the disposal waits for them. The caller holds the
        /// lock.
        /// </summary>
        protected abstract bool IsReporting { get; }

        /// <summary>
        /// Evaluates a sample.
        /// </summary>
        protected abstract void Evaluate(Sample sample);

        /// <summary>
        /// Evaluates the current values and starts to follow their changes. It does not wait for an asynchronous
        /// value source.
        /// </summary>
        public virtual void Start()
        {
            lock (SyncRoot)
            {
                // Values that are published during the read of the current ones wait for it.
                m_start = new Sample(default, default, TimeProvider.GetTimestamp());
                m_captured.AddLast(m_start);
            }
            if (m_samplingInterval is { } interval)
            {
                m_samplingTimer = TimeProvider.CreateTimer(
                    static state => ((SampleMonitor)state!).Post(SampleKind.Input), this, interval, interval);
            }
            m_input.AddValueObserver(this);
            if (!ReferenceEquals(m_reference, m_input))
            {
                m_reference?.AddValueObserver(this);
            }
            m_condition.StateChanged += OnConditionChanged;

            // Handles its own errors.
            _ = ReadCurrentValuesAsync();
        }

        /// <inheritdoc/>
        public virtual async ValueTask DisposeAsync()
        {
            m_input.RemoveValueObserver(this);
            m_reference?.RemoveValueObserver(this);
            m_condition.StateChanged -= OnConditionChanged;
            Task idle = Task.CompletedTask;
            lock (SyncRoot)
            {
                IsDisposed = true;
                m_captured.Clear();
                m_samples.Clear();
                OnDisposing();
                if (m_evaluating || IsReporting)
                {
                    m_idle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    idle = m_idle.Task;
                }
            }
            await idle.ConfigureAwait(false);
            m_samplingTimer?.Dispose();
        }

        /// <summary>
        /// Drops what was not reported yet. The caller holds the lock.
        /// </summary>
        protected virtual void OnDisposing()
        {
        }

        /// <summary>
        /// Called after samples were evaluated, without a lock.
        /// </summary>
        protected virtual void OnEvaluated()
        {
        }

        /// <summary>
        /// Tells the disposal that nothing runs any more. The caller holds the lock.
        /// </summary>
        protected void CompleteDisposal()
        {
            if (!m_evaluating && !IsReporting)
            {
                m_idle?.TrySetResult(true);
            }
        }

        /// <summary>
        /// Evaluates the published values, for example because a timer expired. Values that are published at the
        /// moment are notified first.
        /// </summary>
        protected void Post(SampleKind kind)
        {
            Sample? sample;
            bool dropped;
            lock (SyncRoot)
            {
                if (m_start != null)
                {
                    // The values are evaluated once they are read.
                    return;
                }
                sample = Capture(kind, null, out dropped);
            }
            WarnIf(dropped);
            if (sample != null)
            {
                SetState(sample, SampleState.Completed);
            }
        }

        /// <summary>
        /// Logs the begin of an overload.
        /// </summary>
        protected void WarnIf(bool overloaded)
        {
            if (overloaded && Interlocked.Exchange(ref m_overloaded, 1) == 0)
            {
                Logger.AlarmOverloaded(m_condition.NodeId);
            }
        }

        /// <summary>
        /// Logs the next overload again.
        /// </summary>
        protected void EndOverload()
        {
            Volatile.Write(ref m_overloaded, 0);
        }

        /// <inheritdoc/>
        object? IPublishedValueObserver.OnValuePublishing(BaseVariableState variable, DataValue value, long order)
        {
            Sample? sample;
            bool dropped;
            lock (SyncRoot)
            {
                bool isInput = ReferenceEquals(variable, m_input);
                if (order < (isInput ? m_inputOrder : m_referenceOrder))
                {
                    // The value of a publication that began later is evaluated already.
                    return null;
                }
                if (isInput)
                {
                    (m_publishedInput, m_inputOrder) = (value, order);
                }
                if (ReferenceEquals(variable, m_reference))
                {
                    (m_publishedReference, m_referenceOrder) = (value, order);
                }
                sample = Capture(
                    !isInput ? SampleKind.Reference
                    : m_samplingTimer != null ? SampleKind.Publication
                    : SampleKind.Input,
                    variable,
                    out dropped);
            }
            WarnIf(dropped);
            return sample;
        }

        /// <inheritdoc/>
        void IPublishedValueObserver.OnValuePublished(object publication, bool failed)
        {
            SetState((Sample)publication, failed ? SampleState.Failed : SampleState.Completed);
        }

        /// <summary>
        /// Reads the values at the start and evaluates them. A value that is published in the meantime replaces
        /// the one that was read; it is evaluated once the monitored items have it, like any other.
        /// </summary>
        private async Task ReadCurrentValuesAsync()
        {
            var input = DataValue.FromStatusCode(StatusCodes.BadWaitingForInitialData);
            DataValue reference = m_reference == null ? default : input;
            try
            {
                input = await ReadAsync(m_input).ConfigureAwait(false);
                if (m_reference != null)
                {
                    // One read if they are the same: another one could return a different value.
                    reference = ReferenceEquals(m_reference, m_input)
                        ? input
                        : await ReadAsync(m_reference).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.AlarmEvaluationFailed(ex, m_condition.NodeId);
            }

            Sample start;
            lock (SyncRoot)
            {
                m_publishedInput ??= input;
                m_publishedReference ??= reference;
                foreach (Sample sample in m_captured)
                {
                    sample.CapturedInput ??= input;
                    sample.CapturedReference ??= reference;
                }
                start = m_start!;
                m_start = null;
            }
            try
            {
                SetState(start, SampleState.Completed);
                Post(SampleKind.Input);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.AlarmEvaluationFailed(ex, m_condition.NodeId);
            }

            async ValueTask<DataValue> ReadAsync(BaseVariableState variable)
            {
                (DataValue value, _) = await variable.ReadObservedValueAsync(Context, CancellationToken.None)
                    .ConfigureAwait(false);
                return value;
            }
        }

        /// <summary>
        /// Ends the evaluation when the condition is removed from the address space.
        /// </summary>
        private void OnConditionChanged(ISystemContext context, NodeState node, NodeStateChangeMasks changes)
        {
            if ((changes & NodeStateChangeMasks.Deleted) != 0)
            {
                // An event sink may remove the condition, so this does not wait for the event sinks.
                _ = EndAsync();
                m_onRemoved(m_condition);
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
                Logger.AlarmEvaluationFailed(ex, m_condition.NodeId);
            }
        }

        /// <summary>
        /// Captures the published values. The sample is evaluated once it and all earlier ones are completed. The
        /// caller holds the lock.
        /// </summary>
        /// <param name="kind">What causes the evaluation.</param>
        /// <param name="published">The variable that publishes its value now, or null.</param>
        /// <param name="dropped">Whether another sample was replaced.</param>
        /// <returns>The sample, or null if the monitor is disposed.</returns>
        private Sample? Capture(SampleKind kind, BaseVariableState? published, out bool dropped)
        {
            dropped = false;
            if (IsDisposed)
            {
                return null;
            }
            var sample = new Sample(m_publishedInput, m_publishedReference, TimeProvider.GetTimestamp())
            {
                Kind = kind,
                Published = published
            };
            dropped = Add(m_captured, sample, waits: true);
            return sample;
        }

        /// <summary>
        /// Ends the notification of a sample and evaluates the samples that do not wait for another one.
        /// </summary>
        private void SetState(Sample sample, SampleState state)
        {
            bool dropped = false;
            int ready = 0;
            lock (SyncRoot)
            {
                sample.State = state;

                // The samples before the first that still notifies and before a failed one whose variable was not
                // published again: the monitored items do not have its value, which the later samples have too.
                int count = 0;
                bool inputFailed = false;
                bool referenceFailed = false;
                SampleKind discarded = SampleKind.Publication;
                foreach (Sample captured in m_captured)
                {
                    if (captured.State == SampleState.Notifying)
                    {
                        break;
                    }
                    count++;
                    if (captured.Published != null)
                    {
                        bool failed = captured.State == SampleState.Failed;
                        if (ReferenceEquals(captured.Published, m_input))
                        {
                            inputFailed = failed;
                        }
                        else
                        {
                            referenceFailed = failed;
                        }
                    }
                    captured.IsDiscarded |= inputFailed || referenceFailed;
                    if (captured.IsDiscarded)
                    {
                        discarded = captured.Kind > discarded ? captured.Kind : discarded;
                        continue;
                    }
                    ready = count;
                    if (captured.Kind != SampleKind.Publication && captured.Kind < discarded)
                    {
                        // The rule has not seen the last values of the discarded samples or the end of its delay.
                        captured.Kind = discarded;
                    }
                }
                for (int i = 0; i < ready; i++)
                {
                    Sample next = m_captured.First!.Value;
                    m_captured.RemoveFirst();
                    if (next.Kind != SampleKind.Publication && !next.IsDiscarded)
                    {
                        dropped |= Add(m_samples, next, waits: false);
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
        /// Adds a sample. It replaces the newest waiting one if there are too many: the older changes and the last
        /// values are always evaluated. The evaluation does not wait for event sinks, so this only happens when a
        /// function of the application or a value notification hangs or fails.
        /// </summary>
        /// <param name="samples">The samples to add it to.</param>
        /// <param name="sample">The new sample.</param>
        /// <param name="waits">
        /// Whether the samples wait for notifications. Then one that is being published stays, and only a later
        /// publication of the same variable replaces an earlier one: it decides whether the later samples wait.
        /// </param>
        /// <returns>Whether a sample was replaced.</returns>
        private static bool Add(LinkedList<Sample> samples, Sample sample, bool waits)
        {
            LinkedListNode<Sample>? newest = samples.Count < kMaxPending ? null : samples.Last;
            while (waits && newest is { Value: var waiting } &&
                (waiting.State == SampleState.Notifying ||
                    (waiting.Published != null && !ReferenceEquals(waiting.Published, sample.Published))))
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
            if (newest.Value.State == SampleState.Failed)
            {
                // The samples that contain its value stay behind the failure.
                for (LinkedListNode<Sample>? dependent = newest.Next;
                    dependent != null && !ReferenceEquals(dependent.Value.Published, newest.Value.Published);
                    dependent = dependent.Next)
                {
                    dependent.Value.IsDiscarded = true;
                }
            }
            samples.Remove(newest);
            return true;
        }

        /// <summary>
        /// Evaluates the samples, unless another thread already does.
        /// </summary>
        private void Process()
        {
            bool evaluate;
            lock (SyncRoot)
            {
                evaluate = !m_evaluating && m_samples.Count > 0;
                m_evaluating |= evaluate;
            }
            if (evaluate)
            {
                EvaluateSamples();
            }
            OnEvaluated();
        }

        private void EvaluateSamples()
        {
            while (true)
            {
                Sample sample;
                lock (SyncRoot)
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
                    Evaluate(sample);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Logger.AlarmEvaluationFailed(ex, m_condition.NodeId);
                }
            }
        }

        /// <summary>
        /// What caused an evaluation. A greater kind includes what a smaller one does.
        /// </summary>
        protected enum SampleKind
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
        protected enum SampleState
        {
            /// <summary>The value is being published.</summary>
            Notifying,

            /// <summary>The monitored items have the value, or it is the sample of a timer.</summary>
            Completed,

            /// <summary>
            /// A sink failed. The later samples wait until the variable is published again, which discards them.
            /// </summary>
            Failed
        }

        /// <summary>
        /// The values of the variables at one time.
        /// </summary>
        /// <param name="input">The input, or null while the values are read at the start.</param>
        /// <param name="reference">The reference, or null while the values are read at the start.</param>
        /// <param name="timestamp">The time.</param>
        protected sealed class Sample(DataValue? input, DataValue? reference, long timestamp)
        {
            /// <summary>The value of the input.</summary>
            public DataValue Input => CapturedInput.GetValueOrDefault();

            /// <summary>The value of the reference, if there is one.</summary>
            public DataValue Reference => CapturedReference.GetValueOrDefault();

            /// <summary>The time when the values were captured.</summary>
            public long Timestamp { get; } = timestamp;

            /// <summary>Is set before the sample is evaluated. Protected by the lock of the monitor.</summary>
            public DataValue? CapturedInput { get; set; } = input;

            /// <summary>Is set before the sample is evaluated. Protected by the lock of the monitor.</summary>
            public DataValue? CapturedReference { get; set; } = reference;

            /// <summary>What caused the evaluation. Protected by the lock of the monitor while the sample waits.</summary>
            public SampleKind Kind { get; set; }

            /// <summary>The variable that published its value, or null for the sample of a timer.</summary>
            public NodeState? Published { get; init; }

            /// <summary>Protected by the lock of the monitor.</summary>
            public SampleState State { get; set; }

            /// <summary>
            /// Whether it has a value whose publication failed. Protected by the lock of the monitor.
            /// </summary>
            public bool IsDiscarded { get; set; }
        }

        /// <summary>
        /// The largest number of captured samples, apart from the values being published, of samples to evaluate
        /// and of transitions to report.
        /// </summary>
        protected const int kMaxPending = 100;

        private readonly ConditionState m_condition;
        private readonly BaseVariableState m_input;
        private readonly BaseVariableState? m_reference;
        private readonly TimeSpan? m_samplingInterval;
        private readonly Action<ConditionState> m_onRemoved;
        private ITimer? m_samplingTimer;

        /// <summary>The last published values, or those at the start; null until they were read.</summary>
        private DataValue? m_publishedInput;
        private DataValue? m_publishedReference;

        /// <summary>The order of the last publications.</summary>
        private long m_inputOrder;
        private long m_referenceOrder;

        /// <summary>The samples that wait for the end of a notification.</summary>
        private readonly LinkedList<Sample> m_captured = new();

        /// <summary>The first captured sample while the values are read at the start; it is not evaluated.</summary>
        private Sample? m_start;

        /// <summary>The samples to evaluate.</summary>
        private readonly LinkedList<Sample> m_samples = new();
        private TaskCompletionSource<bool>? m_idle;
        private bool m_evaluating;
        private int m_overloaded;
    }
}
