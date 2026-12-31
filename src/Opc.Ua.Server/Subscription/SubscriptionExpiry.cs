// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Ends subscriptions whose lifetime has run out: decides which pass may expire a
    /// subscription, queues the Bad_Timeout status message and deletes the subscription in
    /// the background.
    /// </summary>
    /// <remarks>
    /// Locking: owns no lock. It runs on the publish sweep, possibly inside
    /// <c>Parallel.For</c>, so it never takes the gate of the <see cref="SubscriptionRegistry"/>:
    /// a claim is decided by the subscription's own expiry flag, under
    /// <c>Subscription.m_lock</c>, and by the exact registry or queue entry.
    /// </remarks>
    internal sealed class SubscriptionExpiry : IDisposable
    {
        public SubscriptionExpiry(
            IServerInternal server,
            SubscriptionRegistry registry,
            SessionStatusMessageQueues statusMessages,
            ILogger logger)
        {
            m_server = server;
            m_registry = registry;
            m_statusMessages = statusMessages;
            m_logger = logger;
            m_cleanupWork = CreateCleanupScope();
        }

        /// <summary>
        /// Accepts deletions again after <see cref="StopAsync"/>.
        /// </summary>
        public void Start()
        {
            // StopAsync drains and disposes the cleanup scope. A disposed scope refuses new
            // work, so a restarted manager needs a fresh one or expired subscriptions would
            // never be deleted.
            if (m_stopped)
            {
                m_cleanupWork = CreateCleanupScope();
                m_stopped = false;
            }
        }

        /// <summary>
        /// Waits for the deletions that are scheduled and refuses new ones.
        /// </summary>
        public ValueTask StopAsync()
        {
            m_stopped = true;
            return m_cleanupWork.DisposeAsync();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_cleanupWork.Dispose();
        }

        /// <summary>
        /// Claims the expiration of the exact current entry of a session publish queue and
        /// queues its status message.
        /// </summary>
        public bool TryExpire(
            SessionPublishQueue sourceQueue,
            ISession sourceSession,
            SessionPublishQueue.QueuedSubscription queuedSubscription)
        {
            ISubscriptionPublishPipeline subscription = queuedSubscription.Subscription;

            // Lock-free pre-checks; the queue entry claim is what makes the expiry exclusive.
            if (!m_registry.Contains(subscription) ||
                !m_registry.ContainsPublishQueue(sourceSession.Id, sourceQueue) ||
                !sourceQueue.TryClaimForExpiration(queuedSubscription, sourceSession))
            {
                return false;
            }

            m_statusMessages.QueueExpired(subscription);
            return true;
        }

        /// <summary>
        /// Captures the abandoned subscriptions processed by one publish timer pass.
        /// </summary>
        public IReadOnlyList<ISubscriptionPublishPipeline> CaptureAbandonedPublishTimerSnapshot()
        {
            return [.. m_registry.AbandonedSubscriptions];
        }

        /// <summary>
        /// Checks the publish timer for an exact abandoned subscription snapshot.
        /// </summary>
        public void ProcessAbandonedPublishTimers(
            IReadOnlyList<ISubscriptionPublishPipeline> abandonedSubscriptions)
        {
            if (abandonedSubscriptions.Count == 0)
            {
                return;
            }

            var subscriptionsToDelete = new List<ISubscriptionPublishPipeline>();
            for (int ii = 0; ii < abandonedSubscriptions.Count; ii++)
            {
                ISubscriptionPublishPipeline subscription = abandonedSubscriptions[ii];
                if (!m_registry.ContainsAbandoned(subscription) ||
                    subscription.PublishTimerExpired() != PublishingState.Expired ||
                    !TryClaimAbandoned(subscription))
                {
                    continue;
                }

                subscriptionsToDelete.Add(subscription);
                m_statusMessages.QueueExpired(subscription);
                m_logger.SubscriptionAbandonedSubscriptionIdSubscriptionId(subscription.Id);
            }

            ScheduleDeletion(subscriptionsToDelete);
        }

        /// <summary>
        /// Schedules the deletion of subscriptions whose expiration was claimed.
        /// </summary>
        /// <remarks>
        /// The deletion runs on the manager's scope, not on the scope of the session
        /// publish queue that detected the expiry: a claimed subscription is no longer
        /// in any publish queue or in the abandoned set, so a cleanup cancelled by a
        /// closing session would leak it until restart.
        /// </remarks>
        /// <param name="subscriptionsToDelete">The subscriptions to delete.</param>
        public void ScheduleDeletion(List<ISubscriptionPublishPipeline> subscriptionsToDelete)
        {
            if (subscriptionsToDelete.Count > 0)
            {
                m_logger.ServerCountSubscriptionsScheduledForDelete(subscriptionsToDelete.Count);
                m_cleanupWork.Run(
                    nameof(DeleteExpiredAsync),
                    async _ => await DeleteExpiredAsync(subscriptionsToDelete).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Claims the expiration of an exact abandoned subscription.
        /// </summary>
        private bool TryClaimAbandoned(ISubscriptionPublishPipeline subscription)
        {
            if (!m_registry.Contains(subscription) || !subscription.TryClaimExpiration(null))
            {
                return false;
            }

            // A transfer of an abandoned subscription reserves it (TryBeginTransfer)
            // before it removes it from the abandoned set, so with the claim held
            // only a delete or a restore rollback can take the entry away first.
            if (m_registry.TryRemoveAbandoned(subscription))
            {
                return true;
            }

            subscription.ReleaseExpirationClaim();
            return false;
        }

        /// <summary>
        /// Deletes any expired subscriptions.
        /// </summary>
        /// <remarks>
        /// Each deletion runs without a cancellation token and in its own try block:
        /// the expiry is already claimed, so nothing else would delete the subscription.
        /// </remarks>
        private async ValueTask DeleteExpiredAsync(List<ISubscriptionPublishPipeline> subscriptionsToDelete)
        {
            m_logger.ServerCleanupSubscriptionsTaskStarted();

            foreach (ISubscriptionPublishPipeline subscription in subscriptionsToDelete)
            {
                try
                {
                    await m_server.DeleteSubscriptionAsync(subscription.Id, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    m_logger.ServerCleanupSubscriptionsTaskHaltedUnexpectedly(e);
                }
            }

            m_logger.ServerCleanupSubscriptionsTaskCompleted();
        }

        private BackgroundTaskScope CreateCleanupScope()
        {
            return new BackgroundTaskScope(nameof(SubscriptionManager), m_server.Telemetry);
        }

        private readonly IServerInternal m_server;
        private readonly SubscriptionRegistry m_registry;
        private readonly SessionStatusMessageQueues m_statusMessages;
        private readonly ILogger m_logger;

        /// <summary>
        /// Replaced by Start and stopped by StopAsync, which the manager never runs at the
        /// same time; the publish sweep, which schedules on it, runs only in between.
        /// </summary>
        private BackgroundTaskScope m_cleanupWork;
        private bool m_stopped;
    }
}
