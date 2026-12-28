// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// The captured events of a condition and its branches that wait for their delivery.
    /// </summary>
    /// <remarks>
    /// Evaluations, methods and timers queue an event in the step that changes the condition. So the events leave
    /// in the order of the states they show, whoever delivers them. One call at a time delivers; the others leave
    /// their events to it, so no event sink runs while a lock is held or while another one runs.
    /// <para>
    /// An event waits until the state observers got its state. Transitions can notify at the same time, and one can
    /// take the changes of another with it: when the notification of an event ends, the event still waits for the
    /// ones that run then. The next transition repeats a failed notification.
    /// </para>
    /// </remarks>
    internal sealed class ConditionEventQueue
    {
        /// <summary>
        /// Creates the queue of a condition.
        /// </summary>
        /// <param name="condition">The condition, not a branch.</param>
        public ConditionEventQueue(ConditionState condition)
        {
            m_condition = condition;
        }

        /// <summary>
        /// Whether events wait for their delivery.
        /// </summary>
        public bool HasEvents
        {
            get
            {
                lock (m_lock)
                {
                    return m_events.Count > 0;
                }
            }
        }

        /// <summary>
        /// Whether the event with an EventId waits for its delivery.
        /// </summary>
        public bool Contains(ByteString eventId)
        {
            lock (m_lock)
            {
                return m_eventIds.Contains(eventId);
            }
        }

        /// <summary>
        /// Queues an event. If too many wait, makes room without losing the last state of the condition or of a
        /// branch.
        /// </summary>
        /// <param name="context">The context to report the event with.</param>
        /// <param name="condition">The condition or the branch that reports the event.</param>
        /// <param name="snapshot">The state to report.</param>
        /// <param name="isRepeated">
        /// Whether an event that a sink rejected stays in the queue; otherwise it is lost.
        /// </param>
        public void Enqueue(
            ISystemContext context, ConditionState condition, InstanceStateSnapshot snapshot, bool isRepeated)
        {
            lock (m_lock)
            {
                if (m_events.Count >= kMaxEvents)
                {
                    MakeRoom(ReferenceEquals(condition, m_condition));
                }
                m_events.AddLast(new PendingEvent(context, condition, snapshot, isRepeated));
                m_eventIds.Add(snapshot.ConditionEventId);
            }
        }

        /// <summary>
        /// Whether the observers did not get a state because one failed.
        /// </summary>
        public bool HasFailedNotification
        {
            get
            {
                lock (m_lock)
                {
                    return m_failed != 0;
                }
            }
        }

        /// <summary>
        /// Begins the notification of a transition when it ends, so before another one can begin.
        /// </summary>
        /// <param name="changed">
        /// The condition and branches to notify; gets those whose notification failed before, too.
        /// </param>
        /// <returns>The number of the notification.</returns>
        public long BeginNotification(List<ConditionState> changed)
        {
            lock (m_lock)
            {
                long number = ++m_lastNotification;
                foreach (PendingEvent pending in m_events)
                {
                    if (pending.Notification == kInTransition)
                    {
                        pending.Notification = pending.WaitsFor = number;
                    }
                    else if (m_failed != 0 && m_failed <= pending.WaitsFor)
                    {
                        if (!m_notifications.Contains(pending.Notification))
                        {
                            pending.Notification = number;
                        }
                        pending.WaitsFor = number;
                    }
                }
                foreach (ConditionState condition in m_failedConditions)
                {
                    if (!changed.Contains(condition))
                    {
                        changed.Add(condition);
                    }
                }
                m_failedConditions.Clear();
                m_failed = 0;
                m_notifications.Add(number);
                return number;
            }
        }

        /// <summary>
        /// Ends a notification.
        /// </summary>
        /// <param name="number">The result of <see cref="BeginNotification"/>.</param>
        /// <param name="failed">The condition and branches to notify again if an observer failed, or null.</param>
        /// <returns>Whether the caller has to deliver events that waited for the notification.</returns>
        public bool EndNotification(long number, List<ConditionState>? failed)
        {
            lock (m_lock)
            {
                bool wasReady = IsReady(m_events.First);
                m_notifications.Remove(number);
                if (failed != null)
                {
                    m_failed = m_failed == 0 ? number : Math.Min(m_failed, number);
                    foreach (ConditionState condition in failed)
                    {
                        if (!m_failedConditions.Contains(condition))
                        {
                            m_failedConditions.Add(condition);
                        }
                    }
                    return false;
                }
                foreach (PendingEvent pending in m_events)
                {
                    if (pending.Notification == number)
                    {
                        pending.WaitsFor = m_lastNotification;
                    }
                }
                return !wasReady && IsReady(m_events.First);
            }
        }

        /// <summary>
        /// Whether the observers got the state of an event. The caller holds the lock.
        /// </summary>
        private bool IsReady(LinkedListNode<PendingEvent>? node)
        {
            if (node is not { Value: var pending } ||
                pending.Notification == kInTransition ||
                (m_failed != 0 && m_failed <= pending.WaitsFor))
            {
                return false;
            }
            foreach (long number in m_notifications)
            {
                if (number <= pending.WaitsFor)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Delivers the events unless another call does.
        /// </summary>
        public void Deliver()
        {
            if (!TryBegin(out _))
            {
                return;
            }
            ExceptionDispatchInfo? failure = null;
            while (TryGetNext() is { } pending)
            {
                try
                {
                    pending.Condition.ReportEvent(pending.Context, pending.Snapshot);
                }
                catch (Exception ex)
                {
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                    if (pending.IsRepeated)
                    {
                        End();
                        break;
                    }
                }
                RemoveFirst();
            }
            failure?.Throw();
        }

        /// <summary>
        /// Delivers the events. An event whose delivery is canceled stays in the queue.
        /// </summary>
        /// <param name="wait">
        /// Whether to wait for a delivery that is running: it can end before the events of the caller or fail.
        /// </param>
        /// <param name="cancellationToken">Cancels the delivery.</param>
        public async ValueTask DeliverAsync(bool wait, CancellationToken cancellationToken)
        {
            Task? running;
            while (!TryBegin(out running))
            {
                if (!wait || running == null)
                {
                    return;
                }
                await running.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            ExceptionDispatchInfo? failure = null;
            while (TryGetNext() is { } pending)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await pending.Condition.ReportEventAsync(pending.Context, pending.Snapshot, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                    if (pending.IsRepeated || cancellationToken.IsCancellationRequested)
                    {
                        End();
                        break;
                    }
                }
                RemoveFirst();
            }
            failure?.Throw();
        }

        /// <summary>
        /// Begins a delivery if the first event is ready and none is running.
        /// </summary>
        /// <param name="running">Completes when the running delivery ends; null if there is nothing to deliver.</param>
        private bool TryBegin(out Task? running)
        {
            lock (m_lock)
            {
                running = null;
                if (m_delivering)
                {
                    m_ended ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    running = m_ended.Task;
                    return false;
                }
                m_delivering = IsReady(m_events.First);
                return m_delivering;
            }
        }

        /// <summary>
        /// Gets the first event, which stays in the queue until it is delivered. If it is not ready or there is
        /// none, the delivery ends in the same step, so no other call leaves an event to it anymore.
        /// </summary>
        private PendingEvent? TryGetNext()
        {
            lock (m_lock)
            {
                if (IsReady(m_events.First))
                {
                    return m_events.First!.Value;
                }
                End();
                return null;
            }
        }

        private void RemoveFirst()
        {
            lock (m_lock)
            {
                Remove(m_events.First!);
            }
        }

        private void End()
        {
            lock (m_lock)
            {
                m_delivering = false;
                m_ended?.TrySetResult(true);
                m_ended = null;
            }
        }

        /// <summary>
        /// Drops the superseded events of branches and, for a new event of the condition, its newest waiting one.
        /// The first event stays because its delivery may be running. The caller holds the lock.
        /// </summary>
        private void MakeRoom(bool replaceNewest)
        {
            // Clients have to see the end of a branch, unless they do not take any events for long.
            bool keepLast = m_events.Count < 2 * kMaxEvents;
            var seen = new HashSet<ConditionState>();
            LinkedListNode<PendingEvent>? node = m_events.Last;
            while (node != m_events.First)
            {
                LinkedListNode<PendingEvent> current = node!;
                node = current.Previous;
                ConditionState condition = current.Value.Condition;
                bool isLast = seen.Add(condition);
                if (ReferenceEquals(condition, m_condition)
                    ? isLast && replaceNewest
                    : !isLast || (!keepLast && !m_condition.HasBranch(condition)))
                {
                    Remove(current);
                }
            }
        }

        private void Remove(LinkedListNode<PendingEvent> node)
        {
            m_eventIds.Remove(node.Value.Snapshot.ConditionEventId);
            m_events.Remove(node);
        }

        /// <summary>
        /// An event waiting for its delivery.
        /// </summary>
        /// <param name="Context">The context to report the event with.</param>
        /// <param name="Condition">The condition or the branch that reports the event.</param>
        /// <param name="Snapshot">The state to report.</param>
        /// <param name="IsRepeated">Whether the event stays in the queue when a sink rejects it.</param>
        private sealed record class PendingEvent(
            ISystemContext Context, ConditionState Condition, InstanceStateSnapshot Snapshot, bool IsRepeated)
        {
            /// <summary>The notification of its state.</summary>
            public long Notification { get; set; } = kInTransition;

            /// <summary>The event waits for the notifications up to this one.</summary>
            public long WaitsFor { get; set; } = kInTransition;
        }

        /// <summary>The transition that queued the event did not end yet.</summary>
        private const long kInTransition = long.MaxValue;

        /// <summary>
        /// The largest number of waiting events, apart from the last ones of branches.
        /// </summary>
        private const int kMaxEvents = 100;

        private readonly ConditionState m_condition;
        private readonly Lock m_lock = new();

        /// <summary>The events to deliver. Only their delivery, one at a time, removes the first one.</summary>
        private readonly LinkedList<PendingEvent> m_events = new();

        /// <summary>The EventIds of the events to deliver.</summary>
        private readonly HashSet<ByteString> m_eventIds = [];

        /// <summary>The running notifications.</summary>
        private readonly List<long> m_notifications = [];
        private long m_lastNotification;

        /// <summary>The first failed notification that no other one repeats yet, or 0.</summary>
        private long m_failed;
        private readonly List<ConditionState> m_failedConditions = [];
        private bool m_delivering;
        private TaskCompletionSource<bool>? m_ended;
    }
}
