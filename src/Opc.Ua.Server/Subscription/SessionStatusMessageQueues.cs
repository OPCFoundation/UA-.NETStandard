// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The status change notifications (Bad_Timeout, Good_SubscriptionTransferred) that wait
    /// for a Publish of a session, for subscriptions the session no longer owns.
    /// </summary>
    /// <remarks>
    /// Locking: <c>m_lock</c> guards all queues. It may be taken under the registry gate, and
    /// <c>Subscription.m_lock</c> is taken under it, because the subscription creates the
    /// message while it is queued. It is never held together with a
    /// <c>SessionPublishQueue.m_lock</c> and never taken under <c>Subscription.m_lock</c>.
    /// </remarks>
    internal sealed class SessionStatusMessageQueues
    {
        /// <summary>
        /// The fewest status messages a session keeps.
        /// </summary>
        internal const int kMinStatusMessagesPerSession = 16;

        /// <summary>
        /// The most status messages a session keeps.
        /// </summary>
        internal const int kMaxStatusMessagesPerSession = 1000;

        /// <summary>
        /// Creates the queues.
        /// </summary>
        /// <param name="maxSubscriptionCount">
        /// The subscription limit of the server, which bounds the messages of a session.
        /// </param>
        public SessionStatusMessageQueues(int maxSubscriptionCount)
        {
            m_maxStatusMessagesPerSession = Math.Min(
                Math.Max(maxSubscriptionCount, kMinStatusMessagesPerSession),
                kMaxStatusMessagesPerSession);
        }

        /// <summary>
        /// Creates the queue of a session unless it exists.
        /// </summary>
        public void EnsureSession(NodeId sessionId)
        {
            lock (m_lock)
            {
                if (!m_statusMessages.ContainsKey(sessionId))
                {
                    m_statusMessages[sessionId] = new Queue<StatusMessage>();
                }
            }
        }

        /// <summary>
        /// Removes the queue of a session with the messages it holds.
        /// </summary>
        public void RemoveSession(NodeId sessionId)
        {
            lock (m_lock)
            {
                m_statusMessages.TryRemove(sessionId, out _);
            }
        }

        /// <summary>
        /// Creates the queue of a session that takes over a subscription unless it exists,
        /// and drops the messages the session still has for that subscription.
        /// </summary>
        public void AdoptSubscription(NodeId sessionId, uint subscriptionId)
        {
            lock (m_lock)
            {
                var processedQueue = new Queue<StatusMessage>();
                if (m_statusMessages.TryGetValue(sessionId, out Queue<StatusMessage>? messagesQueue))
                {
                    foreach (StatusMessage statusMessage in messagesQueue)
                    {
                        if (statusMessage.SubscriptionId != subscriptionId)
                        {
                            processedQueue.Enqueue(statusMessage);
                        }
                    }
                }
                m_statusMessages[sessionId] = processedQueue;
            }
        }

        /// <summary>
        /// Ends an expired subscription with Bad_Timeout and queues the message for the
        /// session that owns it, if any.
        /// </summary>
        public void QueueExpired(ISubscriptionPublishPipeline subscription)
        {
            lock (m_lock)
            {
                var message = new StatusMessage(subscription.Id, subscription.PublishTimeout());

                if (!subscription.SessionId.IsNull &&
                    m_statusMessages.TryGetValue(subscription.SessionId, out Queue<StatusMessage>? queue))
                {
                    EnqueueNoLock(queue, message);
                }
            }
        }

        /// <summary>
        /// Queues Good_SubscriptionTransferred for the session that lost a subscription.
        /// </summary>
        /// <returns><c>false</c> when the session has no queue anymore.</returns>
        public bool TryQueueTransferred(NodeId sessionId, ISubscriptionPublishPipeline subscription)
        {
            lock (m_lock)
            {
                if (sessionId.IsNull ||
                    !m_statusMessages.TryGetValue(sessionId, out Queue<StatusMessage>? queue))
                {
                    return false;
                }

                EnqueueNoLock(
                    queue,
                    new StatusMessage(subscription.Id, subscription.SubscriptionTransferred()));
                return true;
            }
        }

        /// <summary>
        /// Takes the oldest status message of a session.
        /// </summary>
        public bool TryDequeue(
            NodeId sessionId,
            [NotNullWhen(true)] out NotificationMessage? message,
            out uint subscriptionId)
        {
            lock (m_lock)
            {
                if (m_statusMessages.TryGetValue(sessionId, out Queue<StatusMessage>? queue) &&
                    queue.Count > 0)
                {
                    StatusMessage status = queue.Dequeue();
                    subscriptionId = status.SubscriptionId;
                    message = status.Message;
                    return true;
                }
            }

            message = null;
            subscriptionId = 0;
            return false;
        }

        /// <summary>
        /// Queues a status message for a session and drops the oldest ones beyond the
        /// per-session bound.
        /// </summary>
        /// <remarks>
        /// Only a Publish of the session dequeues these messages, and they are queued for
        /// subscriptions the session no longer owns (transferred away or expired), which no
        /// subscription quota counts. A session that does not publish would otherwise
        /// collect them without bound.
        /// </remarks>
        private void EnqueueNoLock(Queue<StatusMessage> queue, StatusMessage message)
        {
            while (queue.Count >= m_maxStatusMessagesPerSession)
            {
                queue.Dequeue();
            }
            queue.Enqueue(message);
        }

        private readonly record struct StatusMessage(uint SubscriptionId, NotificationMessage Message);

        private readonly Lock m_lock = new();
        private readonly NodeIdDictionary<Queue<StatusMessage>> m_statusMessages = [];
        private readonly int m_maxStatusMessagesPerSession;
    }
}
