// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server.Alarms
{
    /// <summary>
    /// Changes a condition in the order of the evaluated samples and delivers its events.
    /// </summary>
    /// <remarks>
    /// One thread at a time changes the condition and notifies its state-change sinks. The events are delivered
    /// afterwards: the state of the condition never waits for an event sink, and an event sink may write to the
    /// input. Up to <see cref="SampleMonitor.kMaxPending"/> changes wait for a state-change sink that is slower than
    /// the input. Then the newest one is replaced: the last change and the older ones are always made, but not each
    /// one in between. The condition limits the events that wait for a slow event sink in the same way.
    /// </remarks>
    /// <typeparam name="T">What changes the condition.</typeparam>
    internal abstract class ReportingMonitor<T> : SampleMonitor
        where T : struct
    {
        protected ReportingMonitor(
            ISystemContext context,
            ConditionState condition,
            BaseVariableState input,
            BaseVariableState? reference,
            TimeSpan? samplingInterval,
            TimeProvider timeProvider,
            ILogger logger,
            Action<ConditionState> onRemoved)
            : base(context, condition, input, reference, samplingInterval, timeProvider, logger, onRemoved)
        {
            m_condition = condition;
        }

        /// <inheritdoc/>
        protected override bool IsReporting => m_reports > 0;

        /// <summary>
        /// Changes the condition, notifies its state-change sinks and leaves the event to the monitor.
        /// </summary>
        protected abstract ValueTask UpdateAsync(T change);

        /// <summary>
        /// Whether the condition does not have all changes yet.
        /// </summary>
        protected bool HasUnappliedChanges
        {
            get
            {
                lock (SyncRoot)
                {
                    return m_applying || m_changes.Count > 0;
                }
            }
        }

        /// <summary>
        /// Can be called by <see cref="UpdateAsync"/> when the condition has the change, before the sinks are
        /// notified.
        /// </summary>
        protected void OnApplied()
        {
            lock (SyncRoot)
            {
                m_applying = false;
            }
        }

        /// <summary>
        /// Whether a change does the same as the last waiting one.
        /// </summary>
        protected virtual bool IsRepeated(in T last, in T next)
        {
            return false;
        }

        /// <inheritdoc/>
        protected override void OnDisposing()
        {
            m_changes.Clear();
        }

        /// <inheritdoc/>
        protected override void OnEvaluated()
        {
            // Handles its own errors. It runs to its end here unless a sink of the condition is asynchronous.
            _ = ReportAsync();
        }

        /// <summary>
        /// Adds a change of the condition.
        /// </summary>
        protected void Enqueue(in T change)
        {
            bool full;
            lock (SyncRoot)
            {
                if (IsDisposed || IsLast(change))
                {
                    return;
                }
                full = m_changes.Count >= kMaxPending;
                if (full)
                {
                    m_changes.RemoveLast();
                }
                if (!IsLast(change))
                {
                    m_changes.AddLast(change);
                }
            }
            WarnIf(full);

            bool IsLast(in T next)
            {
                return m_changes.Last is { Value: var last } && IsRepeated(last, next);
            }
        }

        private async Task ReportAsync()
        {
            lock (SyncRoot)
            {
                if (IsDisposed || m_updating)
                {
                    // The disposal waits for the running report only, and nothing may run after it.
                    return;
                }
                m_updating = true;
                m_reports++;
            }
            try
            {
                await UpdateConditionAsync().ConfigureAwait(false);

                // Another call may change the condition from here on. A running delivery takes these events, too.
                if (m_condition.HasQueuedEvents)
                {
                    await m_condition.DeliverEventsAsync(waitFor: 0, default).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The condition keeps the event and delivers it with the next one.
                Logger.AlarmEvaluationFailed(ex, m_condition.NodeId);
            }
            finally
            {
                lock (SyncRoot)
                {
                    m_reports--;
                    if (m_reports == 0 && !m_condition.HasQueuedEvents)
                    {
                        EndOverload();
                    }
                    CompleteDisposal();
                }
            }
        }

        /// <summary>
        /// Makes the waiting changes.
        /// </summary>
        private async ValueTask UpdateConditionAsync()
        {
            while (true)
            {
                T change;
                lock (SyncRoot)
                {
                    if (m_changes.First is not { } first)
                    {
                        m_updating = false;
                        return;
                    }
                    change = first.Value;
                    m_changes.RemoveFirst();
                    m_applying = true;
                }
                try
                {
                    await UpdateAsync(change).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The sinks are notified again with the next change, and the event waits for that.
                    Logger.AlarmEvaluationFailed(ex, m_condition.NodeId);
                }
                OnApplied();
                WarnIf(m_condition.HasFullEventQueue);
            }
        }

        private readonly ConditionState m_condition;
        private readonly LinkedList<T> m_changes = new();

        /// <summary>Whether a thread changes the condition.</summary>
        private bool m_updating;

        /// <summary>Whether that thread took a change the condition does not have yet.</summary>
        private bool m_applying;

        /// <summary>The calls that change the condition or deliver its events.</summary>
        private int m_reports;
    }
}
