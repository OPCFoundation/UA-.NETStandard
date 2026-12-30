// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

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
        /// The number of the last event, or 0. The caller is in a transition, which queues the events.
        /// </summary>
        public long LastEvent
        {
            get
            {
                lock (m_lock)
                {
                    return m_lastEvent;
                }
            }
        }

        /// <summary>
        /// Whether a new event replaces another one.
        /// </summary>
        public bool IsFull
        {
            get
            {
                lock (m_lock)
                {
                    return m_events.Count >= kMaxEvents;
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
        public void Enqueue(ISystemContext context, ConditionState condition, InstanceStateSnapshot snapshot)
        {
            lock (m_lock)
            {
                long first = ++m_lastEvent;
                if (m_events.Count >= kMaxEvents)
                {
                    first = MakeRoom(ReferenceEquals(condition, m_condition)) ?? first;
                }
                m_events.AddLast(new PendingEvent(context, condition, snapshot) { First = first });
                m_eventIds.Add(snapshot.ConditionEventId);
            }
        }

        /// <summary>
        /// Whether the observers are being notified of a transition.
        /// </summary>
        public bool IsNotifying
        {
            get
            {
                lock (m_lock)
                {
                    return m_notifications.Count > 0;
                }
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
                SignalProgress();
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
                HasFailed(pending))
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
        /// Delivers the events unless another call does. An event that a sink rejects stays in the queue.
        /// </summary>
        public void Deliver()
        {
            if (!TryBegin())
            {
                return;
            }
            while (TryGetNext() is { } pending)
            {
                try
                {
                    using ConditionState.CallbackScope callback = m_condition.BeginCallback();
                    pending.Condition.ReportEvent(pending.Context, pending.Snapshot);
                }
                catch
                {
                    End();
                    throw;
                }
                RemoveFirst();
            }
        }

        /// <summary>
        /// Delivers the events. An event that a sink rejects or whose delivery is canceled stays in the queue.
        /// </summary>
        /// <param name="waitFor">
        /// The number of the event to wait for, or 0. The call waits for a delivery that is running and for the
        /// notifications the event waits for, but not for later events. If a later event replaced it, that one is
        /// waited for. An event whose notification failed waits for the next transition, so nobody waits for it here.
        /// </param>
        /// <param name="cancellationToken">Cancels the delivery.</param>
        /// <returns>
        /// The delivery of later events that goes on after the event to wait for, or null. It does not fail.
        /// </returns>
        public async ValueTask<Task?> DeliverAsync(long waitFor, CancellationToken cancellationToken)
        {
            while (true)
            {
                if (TryBegin(waitFor, out Task? progress))
                {
                    if (await DeliverUntilAsync(waitFor, cancellationToken).ConfigureAwait(false))
                    {
                        return Task.Run(DeliverRestAsync, CancellationToken.None);
                    }
                    if (waitFor == 0)
                    {
                        return null;
                    }
                }
                else if (waitFor == 0 || progress == null)
                {
                    return null;
                }
                else
                {
                    await progress.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Delivers the events that are ready.
        /// </summary>
        /// <param name="waitFor">The last event to deliver, or 0 for all.</param>
        /// <param name="cancellationToken">Cancels the delivery.</param>
        /// <returns>Whether the delivery has to go on with later events; otherwise it ended.</returns>
        private async ValueTask<bool> DeliverUntilAsync(long waitFor, CancellationToken cancellationToken)
        {
            while (TryGetNext() is { } pending)
            {
                if (waitFor != 0 && IsDelivered(waitFor))
                {
                    return true;
                }
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using ConditionState.CallbackScope callback = m_condition.BeginCallback();
                    await pending.Condition.ReportEventAsync(pending.Context, pending.Snapshot, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    End();
                    throw;
                }
                RemoveFirst();
            }
            return false;
        }

        /// <summary>
        /// Goes on with a delivery whose caller got its event. The callers of the later events left them to it.
        /// </summary>
        private async Task DeliverRestAsync()
        {
            try
            {
                await DeliverUntilAsync(0, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ISystemContext? context;
                lock (m_lock)
                {
                    context = m_events.First?.Value.Context;
                }
                context?.Telemetry?.CreateLogger<ConditionState>().EventDeliveryFailed(ex, m_condition.NodeId);
            }
        }

        /// <summary>
        /// Whether an event left the queue, and also the one that replaced it.
        /// </summary>
        private bool IsDelivered(long number)
        {
            lock (m_lock)
            {
                foreach (PendingEvent pending in m_events)
                {
                    if (pending.First <= number)
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        /// <summary>
        /// Begins a delivery if the first event is ready and none is running.
        /// </summary>
        private bool TryBegin()
        {
            lock (m_lock)
            {
                if (m_delivering || !IsReady(m_events.First))
                {
                    return false;
                }
                m_delivering = true;
                return true;
            }
        }

        /// <summary>
        /// Begins a delivery if the first event is ready and none is running.
        /// </summary>
        /// <param name="waitFor">The event the caller waits for, or 0.</param>
        /// <param name="progress">
        /// Completes when an event was delivered, or the running delivery or a notification ends; null if there is
        /// nothing to wait for.
        /// </param>
        private bool TryBegin(long waitFor, out Task? progress)
        {
            lock (m_lock)
            {
                progress = null;
                if (!m_delivering)
                {
                    LinkedListNode<PendingEvent>? first = m_events.First;
                    m_delivering = IsReady(first);
                    if (m_delivering || first == null || HasFailed(first.Value))
                    {
                        return m_delivering;
                    }
                }
                if (waitFor == 0 || IsDelivered(waitFor))
                {
                    return false;
                }
                m_progress ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                progress = m_progress.Task;
                return false;
            }
        }

        /// <summary>
        /// Whether an event waits for a transition that repeats a failed notification. The caller holds the lock.
        /// </summary>
        private bool HasFailed(PendingEvent pending)
        {
            return pending.Notification != kInTransition && m_failed != 0 && m_failed <= pending.WaitsFor;
        }

        /// <summary>
        /// Lets the waiting calls look again. The caller holds the lock.
        /// </summary>
        private void SignalProgress()
        {
            m_progress?.TrySetResult(true);
            m_progress = null;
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
                SignalProgress();
            }
        }

        private void End()
        {
            lock (m_lock)
            {
                m_delivering = false;
                SignalProgress();
            }
        }

        /// <summary>
        /// Drops the superseded events of branches and, for a new event of the condition, its newest waiting one.
        /// The first event stays because its delivery may be running. The caller holds the lock.
        /// </summary>
        /// <returns>The first event the new one replaces, or null.</returns>
        private long? MakeRoom(bool replaceNewest)
        {
            // Clients have to see the end of a branch, unless they do not take any events for long.
            bool keepLast = m_events.Count < 2 * kMaxEvents;
            long? replaced = null;
            var later = new Dictionary<ConditionState, PendingEvent>();
            LinkedListNode<PendingEvent>? node = m_events.Last;
            while (node != m_events.First)
            {
                LinkedListNode<PendingEvent> current = node!;
                node = current.Previous;
                PendingEvent pending = current.Value;
                ConditionState condition = pending.Condition;
                bool isLast = !later.TryGetValue(condition, out PendingEvent? next);
                if (isLast)
                {
                    later.Add(condition, pending);
                }
                if (ReferenceEquals(condition, m_condition))
                {
                    if (isLast && replaceNewest)
                    {
                        replaced = pending.First;
                        Remove(current);
                    }
                }
                else if (!isLast)
                {
                    // Who waits for this event waits for the later one of the branch.
                    next!.First = Math.Min(next.First, pending.First);
                    Remove(current);
                }
                else if (!keepLast && !m_condition.HasBranch(condition))
                {
                    Remove(current);
                }
            }
            return replaced;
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
        private sealed record class PendingEvent(
            ISystemContext Context, ConditionState Condition, InstanceStateSnapshot Snapshot)
        {
            /// <summary>The notification of its state.</summary>
            public long Notification { get; set; } = kInTransition;

            /// <summary>The event waits for the notifications up to this one.</summary>
            public long WaitsFor { get; set; } = kInTransition;

            /// <summary>The number of the event or of the first one it replaced.</summary>
            public long First { get; set; }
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
        private long m_lastEvent;

        /// <summary>The first failed notification that no other one repeats yet, or 0.</summary>
        private long m_failed;
        private readonly List<ConditionState> m_failedConditions = [];
        private bool m_delivering;

        /// <summary>Completes when a delivery or a notification ends; created for the first call that waits.</summary>
        private TaskCompletionSource<bool>? m_progress;
    }
}
