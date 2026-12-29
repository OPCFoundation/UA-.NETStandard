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
    /// Each publication of a variable is captured when its monitored items read it, and evaluated after they were
    /// notified: a client never gets an event before the value that caused it, and a later write does not hide the
    /// captured one. A value that a synchronous change handler replaces before that is not evaluated, because no
    /// client gets it. Later publications and expired timers wait for the notification of the earlier
    /// publications, so the samples are evaluated in their order. A timer
    /// evaluates the last published values, not one that a writer set but did not publish yet. A value whose
    /// publication failed is not evaluated, because the clients may not have it: it and the later samples that
    /// contain it are discarded once the variable was published again. One thread at a time evaluates.
    /// </remarks>
    internal abstract class SampleMonitor : IAsyncDisposable, INodeStateChangeObserver
    {
        /// <summary>
        /// Creates the monitor.
        /// </summary>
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
            ConditionState condition,
            BaseVariableState input,
            BaseVariableState? reference,
            TimeSpan? samplingInterval,
            TimeProvider timeProvider,
            ILogger logger,
            Action<ConditionState> onRemoved)
        {
            m_condition = condition;
            m_input = input;
            m_reference = reference;
            m_samplingInterval = samplingInterval;
            TimeProvider = timeProvider;
            Logger = logger;
            m_onRemoved = onRemoved;
        }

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
        /// Evaluates the current values and starts to follow their changes.
        /// </summary>
        public virtual void Start()
        {
            if (m_samplingInterval is { } interval)
            {
                m_samplingTimer = TimeProvider.CreateTimer(
                    static state => ((SampleMonitor)state!).Post(SampleKind.Input), this, interval, interval);
            }
            m_input.AddStateChangeObserver(this);
            if (!ReferenceEquals(m_reference, m_input))
            {
                m_reference?.AddStateChangeObserver(this);
            }
            m_condition.StateChanged += OnConditionChanged;
            lock (SyncRoot)
            {
                m_publishedInput ??= Read(m_input);
                if (m_reference != null)
                {
                    m_publishedReference ??= Read(m_reference);
                }
            }
            Post(SampleKind.Input);
        }

        /// <inheritdoc/>
        public virtual async ValueTask DisposeAsync()
        {
            m_input.RemoveStateChangeObserver(this);
            m_reference?.RemoveStateChangeObserver(this);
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
            if (Capture(kind, null) is { } sample)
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
        object? INodeStateChangeObserver.OnStateChanging(NodeState node, NodeStateChangeMasks changes)
        {
            if ((changes & NodeStateChangeMasks.Value) == 0)
            {
                return null;
            }
            return Capture(
                !ReferenceEquals(node, m_input) ? SampleKind.Reference
                : m_samplingTimer != null ? SampleKind.Publication
                : SampleKind.Input,
                node);
        }

        /// <inheritdoc/>
        void INodeStateChangeObserver.OnStatePublishing(object change)
        {
            var sample = (Sample)change;
            lock (SyncRoot)
            {
                // The later samples up to the next publication of the variable have its value, too.
                var variable = (BaseVariableState)sample.Published!; // set for a published change
                DataValue value = Read(variable);
                bool isInput = ReferenceEquals(variable, m_input);
                bool isReference = ReferenceEquals(variable, m_reference);
                bool found = false;
                foreach (Sample captured in m_captured)
                {
                    if (ReferenceEquals(captured, sample))
                    {
                        found = true;
                    }
                    else if (!found)
                    {
                        continue;
                    }
                    else if (ReferenceEquals(captured.Published, variable))
                    {
                        return;
                    }
                    captured.Input = isInput ? value : captured.Input;
                    captured.Reference = isReference ? value : captured.Reference;
                }
                m_publishedInput = isInput ? value : m_publishedInput;
                m_publishedReference = isReference ? value : m_publishedReference;
            }
        }

        /// <inheritdoc/>
        void INodeStateChangeObserver.OnStateChanged(object change, bool failed)
        {
            SetState((Sample)change, failed ? SampleState.Failed : SampleState.Completed);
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
        /// Captures the published values. The sample is evaluated once it and all earlier ones are completed.
        /// </summary>
        /// <param name="kind">What causes the evaluation.</param>
        /// <param name="published">The variable that publishes its value now, or null.</param>
        /// <returns>The sample, or null if the monitor is disposed.</returns>
        private Sample? Capture(SampleKind kind, NodeState? published)
        {
            Sample sample;
            bool dropped;
            lock (SyncRoot)
            {
                if (IsDisposed)
                {
                    return null;
                }
                if (ReferenceEquals(published, m_input) || m_publishedInput == null)
                {
                    m_publishedInput = Read(m_input);
                }
                if (m_reference != null &&
                    (ReferenceEquals(published, m_reference) || m_publishedReference == null))
                {
                    m_publishedReference = Read(m_reference);
                }
                sample = new Sample(
                    m_publishedInput.Value, m_publishedReference.GetValueOrDefault(), TimeProvider.GetTimestamp())
                {
                    Kind = kind,
                    Published = published
                };
                dropped = Add(m_captured, sample, waits: true);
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

        private static DataValue Read(BaseVariableState variable)
        {
            // Reads the three attributes in one step: a write between them would mix two samples.
            ValueReadRequest value = variable.CreateValueReadRequest(default, default);
            return new DataValue(value.CachedValue, value.CachedStatusCode, value.CachedTimestamp);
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

            /// <summary>The monitored items got the value, or it is the sample of a timer.</summary>
            Completed,

            /// <summary>
            /// A sink failed. The later samples wait until the variable is published again, which discards them.
            /// </summary>
            Failed
        }

        /// <summary>
        /// The values of the variables at one time.
        /// </summary>
        protected sealed record class Sample(DataValue Input, DataValue Reference, long Timestamp)
        {
            /// <summary>The input. Protected by the lock of the monitor while the sample waits.</summary>
            public DataValue Input { get; set; } = Input;

            /// <summary>The reference. Protected by the lock of the monitor while the sample waits.</summary>
            public DataValue Reference { get; set; } = Reference;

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

        /// <summary>The last published values, or those at the start.</summary>
        private DataValue? m_publishedInput;
        private DataValue? m_publishedReference;

        /// <summary>The samples that wait for the end of a notification.</summary>
        private readonly LinkedList<Sample> m_captured = new();

        /// <summary>The samples to evaluate.</summary>
        private readonly LinkedList<Sample> m_samples = new();
        private TaskCompletionSource<bool>? m_idle;
        private bool m_evaluating;
        private int m_overloaded;
    }
}
