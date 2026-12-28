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
        /// Delivers the events unless another call does.
        /// </summary>
        public void Deliver()
        {
            if (!TryBegin(out _))
            {
                return;
            }
            ExceptionDispatchInfo? failure = null;
            while (TryGetNext(out PendingEvent pending))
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
            while (TryGetNext(out PendingEvent pending))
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
        /// Begins a delivery if there are events and none is running.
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
                m_delivering = m_events.Count > 0;
                return m_delivering;
            }
        }

        /// <summary>
        /// Gets the first event, which stays in the queue until it is delivered. Without one the delivery ends in
        /// the same step, so no other call leaves an event to it anymore.
        /// </summary>
        private bool TryGetNext(out PendingEvent pending)
        {
            lock (m_lock)
            {
                if (m_events.First is { } first)
                {
                    pending = first.Value;
                    return true;
                }
                pending = default;
                End();
                return false;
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
        /// Drops the superseded events of ended branches and, for a new event of the condition, its newest waiting
        /// one. The first event stays because its delivery may be running. The caller holds the lock.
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
                    : !(isLast && keepLast) && !m_condition.HasBranch(condition))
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
        private readonly record struct PendingEvent(
            ISystemContext Context, ConditionState Condition, InstanceStateSnapshot Snapshot, bool IsRepeated);

        /// <summary>
        /// The largest number of waiting events, apart from those of existing branches and the last ones of ended
        /// branches.
        /// </summary>
        private const int kMaxEvents = 100;

        private readonly ConditionState m_condition;
        private readonly Lock m_lock = new();

        /// <summary>The events to deliver. Only their delivery, one at a time, removes the first one.</summary>
        private readonly LinkedList<PendingEvent> m_events = new();

        /// <summary>The EventIds of the events to deliver.</summary>
        private readonly HashSet<ByteString> m_eventIds = [];
        private bool m_delivering;
        private TaskCompletionSource<bool>? m_ended;
    }
}
