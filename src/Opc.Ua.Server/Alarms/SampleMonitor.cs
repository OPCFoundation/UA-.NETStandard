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
    /// Each published value of a variable is captured in the order of the publications, so a later write does not
    /// hide it, and evaluated when the notification of the monitored items returns, whether it failed or not. The
    /// evaluation does not wait until a client has the value. A value that a synchronous change handler replaces
    /// is not evaluated. A timer evaluates the last published values, not one that a writer set but did not
    /// publish yet. One thread at a time evaluates.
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
        /// Evaluates the last published values, for example because a timer expired.
        /// </summary>
        protected void Post(SampleKind kind)
        {
            bool full;
            lock (SyncRoot)
            {
                if (!m_started)
                {
                    // The values are evaluated once they are read.
                    return;
                }
                full = Capture(kind);
            }
            WarnIf(full);
            Process();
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
        void IPublishedValueObserver.OnValuePublishing(BaseVariableState variable, DataValue value, long order)
        {
            bool full = false;
            lock (SyncRoot)
            {
                bool isInput = ReferenceEquals(variable, m_input);
                if (order < (isInput ? m_inputOrder : m_referenceOrder))
                {
                    // The value of a publication that began later is captured already.
                    return;
                }
                if (isInput)
                {
                    (m_publishedInput, m_inputOrder) = (value, order);
                }
                if (ReferenceEquals(variable, m_reference))
                {
                    (m_publishedReference, m_referenceOrder) = (value, order);
                }
                if (!isInput)
                {
                    full = Capture(SampleKind.Reference);
                }
                else if (m_samplingTimer == null)
                {
                    full = Capture(SampleKind.Input);
                }
            }
            WarnIf(full);
        }

        /// <inheritdoc/>
        void IPublishedValueObserver.OnValuePublished()
        {
            Process();
        }

        /// <summary>
        /// Reads the values at the start and evaluates them. A value that is published in the meantime replaces
        /// the one that was read and is evaluated after it.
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

            lock (SyncRoot)
            {
                m_publishedInput ??= input;
                m_publishedReference ??= reference;
                foreach (Sample sample in m_samples)
                {
                    sample.CapturedInput ??= input;
                    sample.CapturedReference ??= reference;
                }
                m_started = true;
            }
            Post(SampleKind.Input);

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
        /// Captures the published values. Too many samples replace the newest waiting one: the older changes and
        /// the last values are always evaluated. The evaluation does not wait for event sinks, so this only
        /// happens when a function of the application or a value notification hangs. The caller holds the lock.
        /// </summary>
        /// <param name="kind">What causes the evaluation.</param>
        /// <returns>Whether another sample was replaced.</returns>
        private bool Capture(SampleKind kind)
        {
            if (IsDisposed)
            {
                return false;
            }
            bool full = m_samples.Count >= kMaxPending;
            if (full)
            {
                // The rule has not seen the values of the replaced sample or the end of its delay.
                SampleKind replaced = m_samples.Last!.Value.Kind;
                kind = replaced > kind ? replaced : kind;
                m_samples.RemoveLast();
            }
            m_samples.AddLast(new Sample(m_publishedInput, m_publishedReference, TimeProvider.GetTimestamp())
            {
                Kind = kind
            });
            return full;
        }

        /// <summary>
        /// Evaluates the samples, unless another thread already does.
        /// </summary>
        private void Process()
        {
            bool evaluate;
            lock (SyncRoot)
            {
                evaluate = m_started && !m_evaluating && m_samples.Count > 0;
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
            /// <summary>A delay ended.</summary>
            Delay,

            /// <summary>The setpoint, normal value or target changed.</summary>
            Reference,

            /// <summary>The input changed or was sampled.</summary>
            Input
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

            /// <summary>What caused the evaluation.</summary>
            public SampleKind Kind { get; init; }
        }

        /// <summary>
        /// The largest number of samples to evaluate and of transitions to report.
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

        /// <summary>Whether the values at the start were read. Nothing is evaluated before.</summary>
        private bool m_started;

        /// <summary>The samples to evaluate.</summary>
        private readonly LinkedList<Sample> m_samples = new();
        private TaskCompletionSource<bool>? m_idle;
        private bool m_evaluating;
        private int m_overloaded;
    }
}
