// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The subscriptions of a server: the live ones, the abandoned ones that no session owns,
    /// the publish queue of each session, and the transfers that move a subscription between
    /// two sessions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Locking: reads are lock-free. A request that changes more than one of the sets, or
    /// that must see them agree, holds the gate (<see cref="EnterAsync"/>, <see cref="Exit"/>)
    /// for that bookkeeping only and never across an await; startup and shutdown hold it
    /// across the restore and the store while the publish sweep is not running. The sweep
    /// never takes the gate: it reads the sets lock-free and removes an exact abandoned entry
    /// it has claimed.
    /// </para>
    /// <para>
    /// The gate is the outermost lock of the subscription code. The lock order is
    /// gate -> SessionPublishQueue.m_lock -> Subscription.m_lock, and
    /// gate -> SessionStatusMessageQueues.m_lock -> Subscription.m_lock. A publish queue lock
    /// and the status message lock are never held together, and neither is taken under
    /// Subscription.m_lock. The lock of <see cref="ConditionRefreshWorker"/> is a leaf that
    /// startup and disposal take under the gate: gate -> ConditionRefreshWorker.m_lock. The
    /// lock of <see cref="MonitoredItemQuota"/> is not taken under the gate; the item counts
    /// are read under it: MonitoredItemQuota.m_lock -> Subscription.m_lock.
    /// </para>
    /// <para>Invariants:</para>
    /// <list type="bullet">
    /// <item>A subscription is never both expired and transferred: the expiry claim
    /// (TryClaimExpiration) and the transfer reservation (TryBeginTransfer) exclude each other
    /// under Subscription.m_lock; the expiry claim of a queued subscription is taken under the
    /// queue lock together with the removal of its exact entry, like a transfer claim.</item>
    /// <item>A subscription is never transferred twice concurrently: the reservation rejects a
    /// second one, and a second TransferSubscriptions of the same id waits in
    /// <see cref="EnterAfterTransfersAsync"/> until the first has ended.</item>
    /// <item>A failed transfer leaves the original owner intact: the source entry is only
    /// claimed, not dropped, until the commit, and closing either session or deleting the
    /// subscription waits for the transfer, so the source queue and the abandoned set still
    /// exist when the claim is restored.</item>
    /// <item>The observers of a committed transfer hear of it before other requests change the
    /// subscription or its sessions. What an observer itself calls does not wait for the transfer,
    /// which would wait for the observer (<see cref="EnterNotification"/>).</item>
    /// </list>
    /// </remarks>
    internal sealed class SubscriptionRegistry : IDisposable
    {
        /// <summary>
        /// The number of live subscriptions.
        /// </summary>
        public int Count => m_subscriptions.Count;

        /// <summary>
        /// A snapshot of the live subscriptions.
        /// </summary>
        public ICollection<ISubscriptionPublishPipeline> Subscriptions => m_subscriptions.Values;

        /// <summary>
        /// A snapshot of the publish queues of all sessions.
        /// </summary>
        public ICollection<SessionPublishQueue> PublishQueues => m_publishQueues.Values;

        /// <summary>
        /// A snapshot of the abandoned subscriptions.
        /// </summary>
        public ICollection<ISubscriptionPublishPipeline> AbandonedSubscriptions
            => m_abandonedSubscriptions.Values;

        /// <summary>
        /// Takes the gate.
        /// </summary>
        public void Enter()
        {
            m_gate.Wait();
        }

        /// <summary>
        /// Takes the gate.
        /// </summary>
        public Task EnterAsync(CancellationToken cancellationToken)
        {
            return m_gate.WaitAsync(cancellationToken);
        }

        /// <summary>
        /// Takes the gate once no transfer in flight matches <paramref name="conflicts"/>
        /// (all of them when it is <c>null</c>).
        /// </summary>
        /// <remarks>
        /// The gate is released while waiting, so the transfer can take it to commit or roll
        /// back. On return the caller holds the gate. A transfer that tells its observers does not
        /// hold up what these observers do: it waits for them. Neither does it hold up what the
        /// observers of another transfer do, because each of the two could wait for the other. Such an
        /// observer waits for a transfer only until that one tells its observers too.
        /// </remarks>
        public async ValueTask EnterAfterTransfersAsync(
            Func<uint, Transfer, bool>? conflicts,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                Task? pending = null;
                bool isObserver = IsObserver();
                foreach (KeyValuePair<Transfer, bool> entry in m_transfers)
                {
                    Transfer transfer = entry.Key;
                    if ((conflicts == null || conflicts(transfer.SubscriptionId, transfer)) &&
                        !(isObserver && transfer.IsNotifying))
                    {
                        pending = isObserver ? transfer.Notifying : transfer.Completion;
                        break;
                    }
                }

                if (pending == null)
                {
                    return;
                }

                m_gate.Release();
                if (cancellationToken.CanBeCanceled)
                {
                    var cancelled = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    using (cancellationToken.Register(
                        static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                        cancelled))
                    {
                        await Task.WhenAny(pending, cancelled.Task).ConfigureAwait(false);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                else
                {
                    await pending.ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Releases the gate.
        /// </summary>
        public void Exit()
        {
            m_gate.Release();
        }

        /// <summary>
        /// Registers a transfer that has reserved its subscription. The caller holds the gate.
        /// </summary>
        public Transfer BeginTransfer(uint subscriptionId, NodeId sourceSessionId, NodeId destinationSessionId)
        {
            var transfer = new Transfer(subscriptionId, sourceSessionId, destinationSessionId);
            m_transfers[transfer] = true;
            return transfer;
        }

        /// <summary>
        /// Begins to tell the observers that a transfer is committed. Until the result is disposed,
        /// what they call does not wait for the transfer, while other requests still do.
        /// </summary>
        public Notification EnterNotification(Transfer transfer)
        {
            Notification? outer = m_notification.Value;
            var notification = new Notification(this, transfer, outer);
            transfer.SetNotifying();
            m_notification.Value = notification;
            return notification;
        }

        /// <summary>
        /// Whether an observer of a transfer that still tells its observers makes the current call. It does
        /// not wait for a transfer, the same one or another, that tells its observers too. Both are
        /// committed, so the call finds the owner the subscription has, and no circle of observers waits
        /// for each other.
        /// </summary>
        private bool IsObserver()
        {
            for (Notification? entry = m_notification.Value; entry != null; entry = entry.Outer)
            {
                // work that an observer left behind waits like any other request.
                if (!entry.Transfer.Completion.IsCompleted)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Ends a transfer that committed or rolled back and wakes the requests that wait for
        /// it. The gate is not needed.
        /// </summary>
        public void EndTransfer(Transfer transfer)
        {
            m_transfers.TryRemove(transfer, out _);
            transfer.SetCompleted();
        }

        /// <summary>
        /// Finds a live subscription.
        /// </summary>
        public bool TryGet(uint id, [NotNullWhen(true)] out ISubscriptionPublishPipeline? subscription)
        {
            return m_subscriptions.TryGetValue(id, out subscription);
        }

        /// <summary>
        /// Whether this exact subscription is live.
        /// </summary>
        public bool Contains(ISubscription subscription)
        {
            return m_subscriptions.TryGetValue(subscription.Id, out ISubscriptionPublishPipeline? current) &&
                ReferenceEquals(current, subscription);
        }

        /// <summary>
        /// Adds a live subscription.
        /// </summary>
        public bool TryAdd(ISubscriptionPublishPipeline subscription)
        {
            return m_subscriptions.TryAdd(subscription.Id, subscription);
        }

        /// <summary>
        /// Removes a live subscription.
        /// </summary>
        public bool TryRemove(uint id)
        {
            return m_subscriptions.TryRemove(id, out _);
        }

        /// <summary>
        /// Removes all live subscriptions.
        /// </summary>
        public void Clear()
        {
            m_subscriptions.Clear();
        }

        /// <summary>
        /// Counts the distinct publishing intervals in use.
        /// </summary>
        public uint CountPublishingIntervals()
        {
            var publishingIntervals = new HashSet<double>();
            foreach (KeyValuePair<uint, ISubscriptionPublishPipeline> entry in m_subscriptions)
            {
                publishingIntervals.Add(entry.Value.PublishingInterval);
            }
            return (uint)publishingIntervals.Count;
        }

        /// <summary>
        /// Counts the monitored items of all live subscriptions.
        /// </summary>
        public long CountMonitoredItems()
        {
            long count = 0;
            foreach (KeyValuePair<uint, ISubscriptionPublishPipeline> entry in m_subscriptions)
            {
                count += entry.Value.MonitoredItemCount;
            }
            return count;
        }

        /// <summary>
        /// Adds an abandoned subscription, replacing an entry left from before a restart.
        /// </summary>
        public void SetAbandoned(ISubscriptionPublishPipeline subscription)
        {
            m_abandonedSubscriptions[subscription.Id] = subscription;
        }

        /// <summary>
        /// Adds an abandoned subscription unless there is one with its id.
        /// </summary>
        public bool TryAddAbandoned(ISubscriptionPublishPipeline subscription)
        {
            return m_abandonedSubscriptions.TryAdd(subscription.Id, subscription);
        }

        /// <summary>
        /// Whether there is an abandoned subscription with the id.
        /// </summary>
        public bool ContainsAbandoned(uint id)
        {
            return m_abandonedSubscriptions.ContainsKey(id);
        }

        /// <summary>
        /// Whether this exact subscription is abandoned.
        /// </summary>
        public bool ContainsAbandoned(ISubscription subscription)
        {
            return m_abandonedSubscriptions.TryGetValue(
                    subscription.Id,
                    out ISubscriptionPublishPipeline? current) &&
                ReferenceEquals(current, subscription);
        }

        /// <summary>
        /// Removes an abandoned subscription by its id.
        /// </summary>
        public bool TryRemoveAbandoned(uint id)
        {
            return m_abandonedSubscriptions.TryRemove(id, out _);
        }

        /// <summary>
        /// Removes this exact abandoned subscription.
        /// </summary>
        public bool TryRemoveAbandoned(ISubscriptionPublishPipeline subscription)
        {
            return RemoveExact(m_abandonedSubscriptions, subscription.Id, subscription);
        }

        /// <summary>
        /// Finds the publish queue of a session.
        /// </summary>
        public bool TryGetPublishQueue(NodeId sessionId, [NotNullWhen(true)] out SessionPublishQueue? queue)
        {
            return m_publishQueues.TryGetValue(sessionId, out queue);
        }

        /// <summary>
        /// Whether this exact queue is the publish queue of a session.
        /// </summary>
        public bool ContainsPublishQueue(NodeId sessionId, SessionPublishQueue queue)
        {
            return m_publishQueues.TryGetValue(sessionId, out SessionPublishQueue? current) &&
                ReferenceEquals(current, queue);
        }

        /// <summary>
        /// Gets the publish queue of a session and creates it if it does not exist. The
        /// caller holds the gate.
        /// </summary>
        public SessionPublishQueue GetOrAddPublishQueue(
            ISession session,
            Func<ISession, SessionPublishQueue> create)
        {
            if (!m_publishQueues.TryGetValue(session.Id, out SessionPublishQueue? queue))
            {
                queue = create(session);
                m_publishQueues[session.Id] = queue;
            }
            return queue;
        }

        /// <summary>
        /// Removes the publish queue of a session. The caller holds the gate.
        /// </summary>
        public bool TryRemovePublishQueue(NodeId sessionId, [NotNullWhen(true)] out SessionPublishQueue? queue)
        {
            return m_publishQueues.TryRemove(sessionId, out queue);
        }

        /// <summary>
        /// Removes the publish queues of all sessions. The caller holds the gate.
        /// </summary>
        public void ClearPublishQueues()
        {
            m_publishQueues.Clear();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_gate.Dispose();
        }

        private static bool RemoveExact<T>(ConcurrentDictionary<uint, T> dictionary, uint id, T value)
        {
            return ((ICollection<KeyValuePair<uint, T>>)dictionary)
                .Remove(new KeyValuePair<uint, T>(id, value));
        }

        /// <summary>
        /// A transfer that has reserved its subscription and not yet rolled back, or
        /// committed and told its observers.
        /// </summary>
        internal sealed class Transfer
        {
            public Transfer(uint subscriptionId, NodeId sourceSessionId, NodeId destinationSessionId)
            {
                SubscriptionId = subscriptionId;
                m_sourceSessionId = sourceSessionId;
                m_destinationSessionId = destinationSessionId;
            }

            /// <summary>
            /// The subscription that is transferred.
            /// </summary>
            public uint SubscriptionId { get; }

            /// <summary>
            /// Completes when the transfer has ended.
            /// </summary>
            public Task Completion => m_completed.Task;

            /// <summary>
            /// Completes when the transfer is committed and tells its observers, or has ended without that.
            /// </summary>
            public Task Notifying => m_notifying.Task;

            /// <summary>
            /// Whether the transfer is committed and tells its observers.
            /// </summary>
            public bool IsNotifying => m_isNotifying;

            /// <summary>
            /// Whether the transfer moves the subscription out of or into the session.
            /// </summary>
            public bool Touches(NodeId sessionId)
            {
                return !sessionId.IsNull &&
                    (sessionId == m_sourceSessionId || sessionId == m_destinationSessionId);
            }

            /// <summary>
            /// Sets <see cref="IsNotifying"/> and completes <see cref="Notifying"/>.
            /// </summary>
            public void SetNotifying()
            {
                m_isNotifying = true;
                m_notifying.TrySetResult(true);
            }

            /// <summary>
            /// Completes <see cref="Completion"/>.
            /// </summary>
            public void SetCompleted()
            {
                m_notifying.TrySetResult(true);
                m_completed.TrySetResult(true);
            }

            private readonly NodeId m_sourceSessionId;
            private readonly NodeId m_destinationSessionId;
            private volatile bool m_isNotifying;
            private readonly TaskCompletionSource<bool> m_notifying =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> m_completed =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// The time in which a transfer tells its observers, in the flow that calls them.
        /// </summary>
        /// <remarks>
        /// Work that an observer leaves behind keeps this object for as long as it runs, but not the
        /// registry with all of its subscriptions.
        /// </remarks>
        internal sealed class Notification(
            SubscriptionRegistry registry,
            Transfer transfer,
            Notification? outer) : IDisposable
        {
            /// <summary>
            /// The transfer the observers are told about.
            /// </summary>
            public Transfer Transfer { get; } = transfer;

            /// <summary>
            /// The transfer whose observer made this one, if any.
            /// </summary>
            public Notification? Outer { get; } = outer;

            /// <inheritdoc/>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_registry, null) is { } registry)
                {
                    registry.m_notification.Value = Outer;
                }
            }

            private SubscriptionRegistry? m_registry = registry;
        }

        private readonly SemaphoreSlim m_gate = new(1, 1);
        private readonly ConcurrentDictionary<uint, ISubscriptionPublishPipeline> m_subscriptions = new();
        private readonly ConcurrentDictionary<uint, ISubscriptionPublishPipeline> m_abandonedSubscriptions = new();
        private readonly NodeIdDictionary<SessionPublishQueue> m_publishQueues = [];

        // Transfers between the reservation and the end of the commit or rollback. Added
        // under the gate; removed without it, then completed. An observer of a transfer can
        // transfer the same subscription again.
        private readonly ConcurrentDictionary<Transfer, bool> m_transfers = new();
        private readonly AsyncLocal<Notification?> m_notification = new();
    }
}
