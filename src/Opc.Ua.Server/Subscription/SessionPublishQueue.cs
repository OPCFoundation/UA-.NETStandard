// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Manages the publish queues for a session.
    /// </summary>
    internal sealed class SessionPublishQueue : IDisposable
    {
        /// <summary>
        /// Creates a new queue.
        /// </summary>
        public SessionPublishQueue(IServerInternal server, ISession session, int maxPublishRequests)
            : this(server, session, maxPublishRequests, timeProvider: null)
        {
        }

        /// <summary>
        /// Creates a new queue.
        /// </summary>
        public SessionPublishQueue(
            IServerInternal server,
            ISession session,
            int maxPublishRequests,
            TimeProvider? timeProvider)
            : this(server, session, maxPublishRequests, timeProvider, owner: null)
        {
        }

        /// <summary>
        /// Creates a new queue for a subscription manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="session">The session the queue belongs to.</param>
        /// <param name="maxPublishRequests">The most publish requests the queue holds.</param>
        /// <param name="timeProvider">The time provider, or <c>null</c> for the server's.</param>
        /// <param name="owner">
        /// The subscription manager that owns the queue and claims and cleans up the
        /// subscriptions that expire in it, or <c>null</c> for the server's.
        /// </param>
        internal SessionPublishQueue(
            IServerInternal server,
            ISession session,
            int maxPublishRequests,
            TimeProvider? timeProvider,
            SubscriptionManager? owner)
        {
            m_owner = owner;
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_logger = server.Telemetry.CreateLogger<SessionPublishQueue>();
            m_session = session ?? throw new ArgumentNullException(nameof(session));
            m_queuedRequests = new LinkedList<QueuedPublishRequest>();
            m_queuedSubscriptions = new ConcurrentDictionary<uint, QueuedSubscription>();
            m_transferClaims = [];
            m_maxRequestCount = maxPublishRequests;
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the queued requests and clears the queue state.
        /// </summary>
        private void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (m_lock)
                {
                    while (m_queuedRequests.Count > 0)
                    {
                        QueuedPublishRequest request = m_queuedRequests.First!.Value;
                        m_queuedRequests.RemoveFirst();

                        try
                        {
                            request.TrySetException(new ServiceResultException(StatusCodes.BadServerHalted));
                            request.Dispose();
                        }
                        catch
                        {
                            // ignore errors.
                        }
                    }

                    m_queuedSubscriptions.Clear();
                    m_transferClaims.Clear();
                }
            }
        }

        /// <summary>
        /// Waits for a subscription to be ready to publish. When the request parks (is
        /// queued to wait for the next notification), the supplied park sink is notified
        /// so the request-processing worker can be released for the duration of the wait.
        /// </summary>
        public Task<ISubscriptionPublishPipeline> PublishAsync(string secureChannelId,
                                                DateTime operationTimeout,
                                                bool requeue,
                                                IRequestParkSink? parkSink,
                                                CancellationToken cancellationToken)
        {
            QueuedSubscription? subscriptionToPublish;
            lock (m_lock)
            {
                // A subscription claimed for a transfer that has not completed yet still
                // belongs to this session and may be restored (OPC 10000-4, 5.14.5).
                if (m_queuedSubscriptions.IsEmpty && m_transferClaims.Count == 0)
                {
                    return Task.FromException<ISubscriptionPublishPipeline>(
                        new ServiceResultException(StatusCodes.BadNoSubscription));
                }

                // find the waiting subscription with the highest priority.
                subscriptionToPublish = GetSubscriptionToPublish();

                if (subscriptionToPublish != null)
                {
                    return Task.FromResult(subscriptionToPublish.Subscription);
                }

                RemoveCompletedRequests();

                // A requeued request is the one currently being processed, not a new
                // Publish request, so it skips the admission check and never evicts a
                // queued request; the pending count may briefly exceed the limit by the
                // requeued requests. For a new request that exceeds the limit the oldest
                // queued request is failed instead (OPC 10000-4, 5.14.5.1). Completion
                // retires admission before exposing the completed task.
                if (!requeue &&
                    m_queuedRequests.Count > 0 &&
                    Volatile.Read(ref m_pendingRequestCount) >= GetMaxRequestCount())
                {
                    FailOldestRequest();
                }

                // add to queue.
                Interlocked.Increment(ref m_pendingRequestCount);
                var request = new QueuedPublishRequest(
                    secureChannelId, operationTimeout, m_timeProvider, RequestCompleted, cancellationToken);
                if (request.Tcs.Task.IsCompleted)
                {
                    request.Dispose();
                    return request.Tcs.Task;
                }

                if (requeue)
                {
                    m_queuedRequests.AddFirst(request);
                }
                else
                {
                    m_queuedRequests.AddLast(request);
                }

                // The request is now parked waiting for a notification: release the
                // processing worker so it does not remain blocked for the whole wait.
                parkSink?.NotifyParked();

                return request.Tcs.Task;
            }
        }

        /// <summary>
        /// Clears the queues because the session is closing.
        /// </summary>
        /// <returns>The list of subscriptions in the queue.</returns>
        public IList<ISubscriptionPublishPipeline> Close()
        {
            var queuedSubscriptions = new List<ISubscriptionPublishPipeline>();
            var subscriptions = new List<ISubscriptionPublishPipeline>();

            lock (m_lock)
            {
                // TraceState("SESSION CLOSED");

                // set any waiting publish requests to Status BadSessionClosed.
                while (m_queuedRequests.Count > 0)
                {
                    QueuedPublishRequest request = m_queuedRequests.First!.Value;
                    m_queuedRequests.RemoveFirst();
                    request.TrySetException(new ServiceResultException(StatusCodes.BadSessionClosed));
                    request.Dispose();
                }

                // tell the subscriptions that the session is closed.
                foreach (KeyValuePair<uint, QueuedSubscription> entry in m_queuedSubscriptions)
                {
                    queuedSubscriptions.Add(entry.Value.Subscription);
                }

                // clear the queue.
                m_queuedSubscriptions.Clear();
                m_transferClaims.Clear();
            }

            foreach (ISubscriptionPublishPipeline subscription in queuedSubscriptions)
            {
                if (subscription.SessionClosed(m_session))
                {
                    subscriptions.Add(subscription);
                }
            }

            return subscriptions;
        }

        /// <summary>
        /// Adds a subscription from the publish queue.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="subscription"/> is <c>null</c>.</exception>
        public void Add(ISubscriptionPublishPipeline subscription)
        {
            if (subscription == null)
            {
                throw new ArgumentNullException(nameof(subscription));
            }

            m_queuedSubscriptions[subscription.Id] = new QueuedSubscription(subscription);

            // TraceState("SUBSCRIPTION QUEUED");
        }

        /// <summary>
        /// Removes a subscription from the publish queue.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="subscription"/> is <c>null</c>.</exception>
        public void Remove(ISubscriptionPublishPipeline subscription, bool removeQueuedRequests)
        {
            if (subscription == null)
            {
                throw new ArgumentNullException(nameof(subscription));
            }

            // remove the subscription from the queue.
            m_queuedSubscriptions.TryRemove(subscription.Id, out _);

            if (removeQueuedRequests)
            {
                RemoveQueuedRequests();
            }

            // TraceState("SUBSCRIPTION REMOVED");

        }

        /// <summary>
        /// Checks whether the exact subscription is still in this queue.
        /// </summary>
        internal bool ContainsSubscription(ISubscriptionPublishPipeline subscription)
        {
            return m_queuedSubscriptions.TryGetValue(
                    subscription.Id,
                    out QueuedSubscription? queuedSubscription) &&
                ReferenceEquals(queuedSubscription.Subscription, subscription);
        }

        /// <summary>
        /// Claims and removes the exact subscription entry before transfer callbacks run.
        /// </summary>
        internal bool TryClaimForTransfer(
            ISubscriptionPublishPipeline subscription,
            ISession sourceSession,
            out SubscriptionTransferClaim? claim)
        {
            lock (m_lock)
            {
                claim = null;
                if (!m_queuedSubscriptions.TryGetValue(
                        subscription.Id,
                        out QueuedSubscription? queuedSubscription) ||
                    !ReferenceEquals(queuedSubscription.Subscription, subscription) ||
                    m_transferClaims.ContainsKey(subscription.Id))
                {
                    return false;
                }

                if (!subscription.TryBeginTransfer(sourceSession))
                {
                    return false;
                }
                if (!TryRemoveExact(queuedSubscription))
                {
                    subscription.AbortTransfer(sourceSession);
                    return false;
                }

                claim = new SubscriptionTransferClaim(queuedSubscription);
                m_transferClaims.Add(subscription.Id, claim);
                return true;
            }
        }

        /// <summary>
        /// Restores a previously claimed subscription entry when transfer preparation fails before ownership changes.
        /// </summary>
        /// <param name="claim">The queue entry claim to return to active publishing.</param>
        /// <returns><c>true</c> when the claim was current and the entry was restored.</returns>
        internal bool RestoreTransferClaim(SubscriptionTransferClaim claim)
        {
            lock (m_lock)
            {
                uint subscriptionId = claim.Entry.Subscription.Id;
                if (!m_transferClaims.TryGetValue(
                        subscriptionId,
                        out SubscriptionTransferClaim? currentClaim) ||
                    !ReferenceEquals(currentClaim, claim))
                {
                    return false;
                }

                m_transferClaims.Remove(subscriptionId);
                if (!m_queuedSubscriptions.TryAdd(subscriptionId, claim.Entry))
                {
                    return false;
                }

                // A Publish that completed with more notifications while the claim was
                // held left the entry flagged as ready; hand it to the parked requests
                // because the publish timer skips entries that are already ready.
                if (claim.Entry.ReadyToPublish && !claim.Entry.Publishing)
                {
                    AssignSubscriptionsToRequests();
                }
                return true;
            }
        }

        /// <summary>
        /// Removes a transfer claim after the destination session has accepted the subscription.
        /// </summary>
        /// <param name="claim">The queue entry claim that completed.</param>
        internal void CompleteTransferClaim(SubscriptionTransferClaim claim)
        {
            lock (m_lock)
            {
                uint subscriptionId = claim.Entry.Subscription.Id;
                if (m_transferClaims.TryGetValue(
                        subscriptionId,
                        out SubscriptionTransferClaim? currentClaim) &&
                    ReferenceEquals(currentClaim, claim))
                {
                    m_transferClaims.Remove(subscriptionId);
                }
            }
        }

        internal bool TryRemoveForTransfer(ISubscriptionPublishPipeline subscription)
        {
            lock (m_lock)
            {
                return m_queuedSubscriptions.TryGetValue(
                        subscription.Id,
                        out QueuedSubscription? queuedSubscription) &&
                    ReferenceEquals(queuedSubscription.Subscription, subscription) &&
                    TryRemoveExact(queuedSubscription);
            }
        }

        /// <summary>
        /// Removes outstanding requests if no subscriptions exist for the Session.
        /// </summary>
        public void RemoveQueuedRequests()
        {
            if (!m_queuedSubscriptions.IsEmpty)
            {
                return;
            }

            lock (m_lock)
            {
                // the session still owns subscriptions that are claimed for a pending
                // transfer, or a subscription was added concurrently.
                if (!m_queuedSubscriptions.IsEmpty || m_transferClaims.Count > 0)
                {
                    return;
                }

                // remove any outstanding publishes.
                while (m_queuedRequests.Count > 0)
                {
                    QueuedPublishRequest request = m_queuedRequests.First!.Value;
                    m_queuedRequests.RemoveFirst();
                    request.TrySetException(new ServiceResultException(StatusCodes.BadNoSubscription));
                    request.Dispose();
                }
            }
        }

        /// <summary>
        /// Try to publish a custom status message
        /// using a queued publish request.
        /// Returns true if a queued request was found and processed.
        /// Returns the found publish request immediately to the caller.
        /// If status code is good, the caller is expected to publish any queued status messages.
        /// If status code is bad a ServiceResultException is thrown to the caller.
        /// </summary>
        public bool TryPublishCustomStatus(StatusCode statusCode)
        {
            lock (m_lock)
            {
                while (m_queuedRequests.Count > 0)
                {
                    QueuedPublishRequest request = m_queuedRequests.Last!.Value;
                    m_queuedRequests.RemoveLast();
                    if (request.Tcs.Task.IsCompleted)
                    {
                        request.Dispose();
                        continue;
                    }

                    // for good status codes return to caller (SubscriptionManager) with null subscription
                    // to publish queued StatusMessages from there
                    bool completed;
                    if (ServiceResult.IsGood(statusCode))
                    {
                        completed = request.TrySetResult(null!);
                    }
                    // throw a ServiceResultException for bad status codes
                    else
                    {
                        completed = request.TrySetException(new ServiceResultException(statusCode));
                    }
                    request.Dispose();
                    if (completed)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Processes acknowledgements for previously published messages.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        public void Acknowledge(
            OperationContext context,
            ArrayOf<SubscriptionAcknowledgement> subscriptionAcknowledgements,
            out ArrayOf<StatusCode> acknowledgeResults,
            out ArrayOf<DiagnosticInfo> acknowledgeDiagnosticInfos)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            bool diagnosticsExist = false;
            var acknowledgeResultList = new List<StatusCode>(subscriptionAcknowledgements.Count);
            var acknowledgeDiagnosticInfoList = new List<DiagnosticInfo>(subscriptionAcknowledgements.Count);

            for (int ii = 0; ii < subscriptionAcknowledgements.Count; ii++)
            {
                SubscriptionAcknowledgement acknowledgement = subscriptionAcknowledgements[ii];

                if (m_queuedSubscriptions.TryGetValue(acknowledgement.SubscriptionId, out QueuedSubscription? subscription))
                {
                    ServiceResult? result;
                    try
                    {
                        result = subscription.Subscription.Acknowledge(
                            context,
                            acknowledgement.SequenceNumber);
                    }
                    catch (ServiceResultException e)
                    {
                        // The subscription was deleted or transferred concurrently; that is
                        // an operation-level result for this acknowledgement only (Part 4
                        // 5.14.5), not a failure of the whole Publish.
                        result = e.Result;
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        acknowledgeResultList.Add(StatusCodes.Good);

                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            acknowledgeDiagnosticInfoList.Add(null!);
                        }
                    }
                    else
                    {
                        acknowledgeResultList.Add(result!.Code);

                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                m_server,
                                context,
                                result,
                                m_logger);
                            acknowledgeDiagnosticInfoList.Add(diagnosticInfo!);
                            diagnosticsExist = true;
                        }
                    }
                }
                else
                {
                    var result = new ServiceResult(StatusCodes.BadSubscriptionIdInvalid);
                    acknowledgeResultList.Add(result.Code);

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                            m_server,
                            context,
                            result,
                            m_logger);
                        acknowledgeDiagnosticInfoList.Add(diagnosticInfo!);
                        diagnosticsExist = true;
                    }
                }
            }

            if (!diagnosticsExist)
            {
                acknowledgeDiagnosticInfoList.Clear();
            }
            acknowledgeResults = acknowledgeResultList;
            acknowledgeDiagnosticInfos = acknowledgeDiagnosticInfoList;
        }

        /// <summary>
        /// Adds a subscription back into the queue because it has more notifications to publish.
        /// </summary>
        public void PublishCompleted(ISubscriptionPublishPipeline subscription, bool moreNotifications)
        {
            if (!m_queuedSubscriptions.TryGetValue(
                    subscription.Id,
                    out QueuedSubscription? queuedSubscription))
            {
                lock (m_lock)
                {
                    PublishCompletedTransferClaimNoLock(subscription, moreNotifications);
                }
                return;
            }

            lock (m_lock)
            {
                if (m_queuedSubscriptions.TryGetValue(
                        subscription.Id,
                        out QueuedSubscription? currentSubscription) &&
                    ReferenceEquals(currentSubscription, queuedSubscription))
                {
                    // Flag the subscription as available and let the selection policy decide
                    // which of the available subscriptions is handed to a waiting request.
                    queuedSubscription.Publishing = false;
                    queuedSubscription.ReadyToPublish = moreNotifications;
                    queuedSubscription.Timestamp = DateTime.UtcNow;

                    if (moreNotifications)
                    {
                        AssignSubscriptionsToRequests();
                    }
                    return;
                }

                PublishCompletedTransferClaimNoLock(subscription, moreNotifications);
            }
        }

        /// <summary>
        /// Puts a subscription back in the queue to be published.
        /// </summary>
        public void Requeue(ISubscriptionPublishPipeline subscription)
        {
            if (!m_queuedSubscriptions.TryGetValue(
                    subscription.Id,
                    out QueuedSubscription? queuedSubscription))
            {
                lock (m_lock)
                {
                    RequeueTransferClaimNoLock(subscription);
                }
                return;
            }

            lock (m_lock)
            {
                if (m_queuedSubscriptions.TryGetValue(
                        subscription.Id,
                        out QueuedSubscription? currentSubscription) &&
                    ReferenceEquals(currentSubscription, queuedSubscription))
                {
                    queuedSubscription.Publishing = false;
                    queuedSubscription.ReadyToPublish = true;

                    // Serve the requests already parked for this session: the publish
                    // timer skips entries that are already flagged as ready, so nothing
                    // else would wake them (OPC 10000-4, 5.14.1.2).
                    AssignSubscriptionsToRequests();
                    return;
                }

                RequeueTransferClaimNoLock(subscription);
            }
        }

        /// <summary>
        /// Returns whether a Publish request of the session is queued and still waiting.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private bool HasQueuedRequestNoLock()
        {
            foreach (QueuedPublishRequest request in m_queuedRequests)
            {
                if (!request.Tcs.Task.IsCompleted)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Checks the state of the subscriptions.
        /// </summary>
        public void PublishTimerExpired()
        {
            PublishTimerExpired(CapturePublishTimerSnapshot());
        }

        /// <summary>
        /// Captures the exact queue entries processed by one publish timer pass.
        /// </summary>
        internal IReadOnlyList<QueuedSubscription> CapturePublishTimerSnapshot()
        {
            var subscriptions = new List<QueuedSubscription>(m_queuedSubscriptions.Count);
            foreach (KeyValuePair<uint, QueuedSubscription> entry in m_queuedSubscriptions)
            {
                subscriptions.Add(entry.Value);
            }
            return subscriptions;
        }

        /// <summary>
        /// Checks the state of an exact publish timer snapshot.
        /// </summary>
        internal void PublishTimerExpired(IReadOnlyList<QueuedSubscription> queuedSubscriptions)
        {
            var subscriptionsToDelete = new List<ISubscriptionPublishPipeline>();
            List<QueuedSubscription>? notifyingSubscriptions = null;

            // PublishingReqQueued (OPC 10000-4 §5.14.1.3) holds the subscriptions' lifetime
            // counters at their reset value for this pass.
            bool publishRequestQueued;
            lock (m_lock)
            {
                publishRequestQueued = HasQueuedRequestNoLock();
            }

            // check each available subscription.
            for (int ii = 0; ii < queuedSubscriptions.Count; ii++)
            {
                QueuedSubscription subscription = queuedSubscriptions[ii];
                if (!IsCurrentSubscription(subscription))
                {
                    continue;
                }

                PublishingState state = subscription.Subscription.PublishTimerExpired(
                    publishRequestQueued);

                // check for expired subscription.
                if (state == PublishingState.Expired)
                {
                    SubscriptionManager subscriptionManager = Owner;
                    if (!subscriptionManager.TryClaimSubscriptionExpiration(
                            this,
                            m_session,
                            subscription))
                    {
                        continue;
                    }

                    subscriptionsToDelete.Add(subscription.Subscription);
                    subscriptionManager.SubscriptionExpired(subscription.Subscription);
                    continue;
                }

                // check if idle.
                if (state == PublishingState.Idle)
                {
                    lock (m_lock)
                    {
                        if (IsCurrentSubscriptionNoLock(subscription))
                        {
                            subscription.ReadyToPublish = false;
                        }
                    }
                    continue;
                }

                // do nothing if subscription has already been flagged as available.
                if (subscription.ReadyToPublish)
                {
                    continue;
                }

                // collect the subscription, it is assigned to a request further below.
                if (!subscription.Publishing)
                {
                    (notifyingSubscriptions ??= []).Add(subscription);
                }
            }

            if (notifyingSubscriptions != null)
            {
                lock (m_lock)
                {
                    // Flag every notifying subscription as available before any request is
                    // served. Assigning them one by one while iterating would hand the
                    // waiting requests out in the (unordered) iteration order of the
                    // subscription dictionary and bypass the priority and timestamp based
                    // selection policy applied by PublishAsync.
                    foreach (QueuedSubscription subscription in notifyingSubscriptions)
                    {
                        if (!IsCurrentSubscriptionNoLock(subscription) ||
                            subscription.Publishing ||
                            subscription.ReadyToPublish)
                        {
                            continue;
                        }

                        subscription.ReadyToPublish = true;
                        subscription.Timestamp = DateTime.UtcNow;
                    }

                    AssignSubscriptionsToRequests();
                }
            }

            // schedule cleanup on a background thread owned by the manager, so a
            // closing session cannot cancel the deletion of a claimed expiry.
            if (subscriptionsToDelete.Count > 0)
            {
                Owner.CleanupSubscriptions(subscriptionsToDelete);
            }
        }

        /// <summary>
        /// The subscription manager that claims and cleans up the subscriptions that
        /// expire in this queue: the one that created the queue, else the server's.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadInternalError"/> when the queue was created outside a
        /// subscription manager and the server's subscription manager is only a view.
        /// </exception>
        private SubscriptionManager Owner
            => m_owner ?? SubscriptionManager.Require(m_server.SubscriptionManager);

        /// <summary>
        /// Removes the exact queue entry captured by a publish timer pass.
        /// </summary>
        internal bool TryRemoveForExpiration(QueuedSubscription queuedSubscription)
        {
            lock (m_lock)
            {
                return TryRemoveExact(queuedSubscription);
            }
        }

        /// <summary>
        /// Claims the expiry of the exact queue entry captured by a publish timer pass
        /// and removes it, without the subscription manager semaphore.
        /// </summary>
        /// <remarks>
        /// Lock order is queue lock, then subscription lock, the same as
        /// <see cref="TryClaimForTransfer"/>. The entry is only claimed while it is
        /// still queued here, so a closed queue or a transfer claim of the entry
        /// rejects the expiry, and the subscription's own claim rejects a transfer
        /// that has not reserved it yet.
        /// </remarks>
        internal bool TryClaimForExpiration(
            QueuedSubscription queuedSubscription,
            ISession ownerSession)
        {
            ISubscriptionPublishPipeline subscription = queuedSubscription.Subscription;
            lock (m_lock)
            {
                if (!IsCurrentSubscriptionNoLock(queuedSubscription) ||
                    m_transferClaims.ContainsKey(subscription.Id) ||
                    !subscription.TryClaimExpiration(ownerSession))
                {
                    return false;
                }

                if (TryRemoveExact(queuedSubscription))
                {
                    return true;
                }

                subscription.ReleaseExpirationClaim();
                return false;
            }
        }

        private bool IsCurrentSubscription(QueuedSubscription queuedSubscription)
        {
            return IsCurrentSubscriptionNoLock(queuedSubscription);
        }

        private void PublishCompletedTransferClaimNoLock(
            ISubscriptionPublishPipeline subscription,
            bool moreNotifications)
        {
            if (m_transferClaims.TryGetValue(
                    subscription.Id,
                    out SubscriptionTransferClaim? transferClaim) &&
                ReferenceEquals(transferClaim.Entry.Subscription, subscription))
            {
                transferClaim.Entry.Publishing = false;
                transferClaim.Entry.ReadyToPublish = moreNotifications;
            }
        }

        private void RequeueTransferClaimNoLock(ISubscriptionPublishPipeline subscription)
        {
            if (m_transferClaims.TryGetValue(
                    subscription.Id,
                    out SubscriptionTransferClaim? transferClaim) &&
                ReferenceEquals(transferClaim.Entry.Subscription, subscription))
            {
                transferClaim.Entry.Publishing = false;
                transferClaim.Entry.ReadyToPublish = true;
            }
        }

        private bool IsCurrentSubscriptionNoLock(QueuedSubscription queuedSubscription)
        {
            return m_queuedSubscriptions.TryGetValue(
                    queuedSubscription.Subscription.Id,
                    out QueuedSubscription? currentSubscription) &&
                ReferenceEquals(currentSubscription, queuedSubscription);
        }

        private bool TryRemoveExact(QueuedSubscription queuedSubscription)
        {
            var entry = new KeyValuePair<uint, QueuedSubscription>(
                queuedSubscription.Subscription.Id,
                queuedSubscription);
            return ((ICollection<KeyValuePair<uint, QueuedSubscription>>)m_queuedSubscriptions)
                .Remove(entry);
        }

        /// <summary>
        /// Hands the subscriptions that are ready to publish to the waiting publish
        /// requests. The subscriptions are selected with the same priority and timestamp
        /// based policy as <see cref="PublishAsync"/>, so the order in which subscriptions
        /// became ready does not determine which one is published first.
        /// </summary>
        private void AssignSubscriptionsToRequests()
        {
            while (m_queuedRequests.Count > 0)
            {
                QueuedSubscription? subscriptionToPublish = GetSubscriptionToPublish();

                if (subscriptionToPublish == null)
                {
                    break;
                }

                if (!TryAssignSubscriptionToRequest(subscriptionToPublish))
                {
                    // no usable request left, keep the subscription available.
                    subscriptionToPublish.Publishing = false;
                    break;
                }
            }
        }

        /// <summary>
        /// Completes the next usable publish request with the subscription. Returns false
        /// if no usable request is queued, in which case the subscription stays available.
        /// </summary>
        private bool TryAssignSubscriptionToRequest(QueuedSubscription subscription)
        {
            // find a request.
            while (m_queuedRequests.Count > 0)
            {
                QueuedPublishRequest request = m_queuedRequests.First!.Value;
                m_queuedRequests.RemoveFirst();

                if (request.Tcs.Task.IsCompleted)
                {
                    request.Dispose();
                    continue;
                }

                // check secure channel.
                // A session the server did not create has no secure channel binding, so its
                // publish requests are abandoned.
                if (Session.Resolve(m_session)?.IsSecureChannelValid(request.SecureChannelId) != true)
                {
                    m_logger.PublishAbandonedBecauseTheSecureChannelChanged(
                        m_session.Id,
                        subscription.Subscription.Id);
                    request.TrySetException(new ServiceResultException(StatusCodes.BadSecureChannelIdInvalid));
                    request.Dispose();
                    continue;
                }

                subscription.Publishing = true;

                if (!request.TrySetResult(subscription.Subscription))
                {
                    // the request was cancelled or timed out in the meantime.
                    subscription.Publishing = false;
                    request.Dispose();
                    continue;
                }

                m_logger.PUBLISHIdAssignedToSubscriptionSubscriptionId(
                    request.SecureChannelId,
                    subscription.Subscription.Id,
                    m_session.Id);

                request.Dispose();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Selects a subscription to publish based on priority and timestamp.
        /// </summary>
        private QueuedSubscription? GetSubscriptionToPublish()
        {
            // find the available subscription with the highest priority that has been waiting
            // the longest, in one pass so that no list is allocated per Publish.
            byte maxPriority = 0;
            DateTime earliestTimestamp = DateTime.MaxValue;
            QueuedSubscription? subscriptionToPublish = null;

            foreach (KeyValuePair<uint, QueuedSubscription> entry in m_queuedSubscriptions)
            {
                QueuedSubscription subscription = entry.Value;
                if (!subscription.ReadyToPublish || subscription.Publishing)
                {
                    continue;
                }

                byte priority = subscription.Subscription.Priority;

                if (priority > maxPriority)
                {
                    maxPriority = priority;
                    earliestTimestamp = DateTime.MaxValue;
                }

                if (priority >= maxPriority && earliestTimestamp > subscription.Timestamp)
                {
                    earliestTimestamp = subscription.Timestamp;
                    subscriptionToPublish = subscription;
                }
            }

            subscriptionToPublish?.Publishing = true;
            return subscriptionToPublish;
        }

        /// <summary>
        /// Returns the number of Publish requests the session may queue. A Server shall
        /// accept more queued Publish requests than created Subscriptions
        /// (OPC 10000-4, 5.14.5.1), so the configured limit is raised when the session
        /// owns at least as many Subscriptions.
        /// </summary>
        private int GetMaxRequestCount()
        {
            return Math.Max(m_maxRequestCount, m_queuedSubscriptions.Count + 1);
        }

        /// <summary>
        /// De-queues the oldest Publish request and fails it with
        /// Bad_TooManyPublishRequests to make room for a new request.
        /// </summary>
        private void FailOldestRequest()
        {
            QueuedPublishRequest request = m_queuedRequests.First!.Value;
            m_queuedRequests.RemoveFirst();

            // If the request completed concurrently (cancelled or timed out) it already
            // released its admission slot, so the new request still fits the limit.
            request.TrySetException(new ServiceResultException(StatusCodes.BadTooManyPublishRequests));
            request.Dispose();
        }

        /// <summary>
        /// Releases a pending-request admission slot without acquiring the publish queue lock.
        /// </summary>
        private void RequestCompleted()
        {
            // Cancellation registrations can be disposed while holding m_lock.
            // Their callbacks must never acquire that lock.
            Interlocked.Decrement(ref m_pendingRequestCount);
        }

        /// <summary>
        /// Removes completed request entries and disposes their cancellation registrations.
        /// </summary>
        private void RemoveCompletedRequests()
        {
            LinkedListNode<QueuedPublishRequest>? node = m_queuedRequests.First;
            while (node != null)
            {
                LinkedListNode<QueuedPublishRequest>? next = node.Next;
                if (node.Value.Tcs.Task.IsCompleted)
                {
                    m_queuedRequests.Remove(node);
                    node.Value.Dispose();
                }
                node = next;
            }
        }

        /// <summary>
        /// A request queued while waiting for a subscription to be ready to publish.
        /// </summary>
        private sealed class QueuedPublishRequest : IDisposable
        {
            /// <summary>
            /// Creates a channel-bound publish wait with cancellation, timeout and one-time completion accounting.
            /// </summary>
            public QueuedPublishRequest(
                string secureChannelId,
                DateTime operationTimeout,
                TimeProvider timeProvider,
                Action onCompleted,
                CancellationToken cancellationToken)
            {
                SecureChannelId = secureChannelId;
                OperationTimeout = operationTimeout;
                m_onCompleted = onCompleted;
                Tcs = new TaskCompletionSource<ISubscriptionPublishPipeline>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    m_cancellationTokenRegistration = cancellationToken.Register(
                        () => TrySetCanceled());
                    // Cancel publish request if it times out
                    TimeSpan timeOut = operationTimeout < DateTime.MaxValue
                        ? operationTimeout.AddMilliseconds(500) - timeProvider.GetUtcNow().UtcDateTime
                        : TimeSpan.Zero;
                    if (operationTimeout < DateTime.MaxValue && timeOut.TotalMilliseconds > 0)
                    {
                        // Any UInt32 TimeoutHint is valid (OPC 10000-4, 7.33), but a timer
                        // delay above Int32.MaxValue ms is rejected on .NET Framework (and
                        // above UInt32.MaxValue - 1 ms on .NET). Arm at most the largest
                        // supported delay and re-arm for the remainder when it expires, so
                        // the request never times out before its deadline.
                        m_timeProvider = timeProvider;
                        m_timeoutDeadline = operationTimeout.AddMilliseconds(500);
                        m_timeoutTimer = timeProvider.CreateTimer(
                            static state => ((QueuedPublishRequest)state!).OnTimeoutTimer(),
                            this,
                            timeOut > s_maxTimeOut ? s_maxTimeOut : timeOut,
                            Timeout.InfiniteTimeSpan);
                    }
                }
                catch
                {
                    TrySetCanceled();
                    Dispose();
                    throw;
                }
            }

            /// <summary>
            /// Attempts to complete the request with a ready subscription after claiming its completion once.
            /// </summary>
            public bool TrySetResult(ISubscriptionPublishPipeline subscription)
            {
                return TryRetire() && Tcs.TrySetResult(subscription);
            }

            /// <summary>
            /// Attempts to fail the request after claiming its completion once.
            /// </summary>
            public bool TrySetException(Exception exception)
            {
                return TryRetire() && Tcs.TrySetException(exception);
            }

            /// <summary>
            /// Releases request cancellation registrations and any owned timeout source.
            /// </summary>
            public void Dispose()
            {
                m_cancellationTokenRegistration.Dispose();
                m_timeoutTimer?.Dispose();
            }

            /// <summary>
            /// Fails the request with Bad_Timeout once its deadline passed, otherwise re-arms
            /// the timer for the remainder of a delay longer than one timer period supports.
            /// </summary>
            private void OnTimeoutTimer()
            {
                TimeSpan remaining = m_timeoutDeadline - m_timeProvider!.GetUtcNow().UtcDateTime;
                if (remaining > TimeSpan.Zero && m_timeoutTimer != null)
                {
                    try
                    {
                        m_timeoutTimer.Change(
                            remaining > s_maxTimeOut ? s_maxTimeOut : remaining,
                            Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                        // the request completed meanwhile.
                    }
                    return;
                }

                TrySetException(new ServiceResultException(StatusCodes.BadTimeout));
            }

            private bool TrySetCanceled()
            {
                return TryRetire() && Tcs.TrySetCanceled();
            }

            private bool TryRetire()
            {
                if (Interlocked.CompareExchange(ref m_completed, 1, 0) != 0)
                {
                    return false;
                }

                m_onCompleted();
                return true;
            }

            /// <summary>
            /// Identifies the secure channel on which the Publish request was admitted.
            /// </summary>
            public readonly string SecureChannelId;

            /// <summary>
            /// Specifies the request's absolute operation deadline.
            /// </summary>
            public readonly DateTime OperationTimeout;

            /// <summary>
            /// Completes with the ready subscription or the request's terminal failure.
            /// </summary>
            public readonly TaskCompletionSource<ISubscriptionPublishPipeline> Tcs;

            /// <summary>
            /// The largest timer delay every supported platform accepts.
            /// </summary>
            private static readonly TimeSpan s_maxTimeOut = TimeSpan.FromMilliseconds(int.MaxValue);
            private readonly CancellationTokenRegistration m_cancellationTokenRegistration;
            private readonly TimeProvider? m_timeProvider;
            private readonly DateTime m_timeoutDeadline;
            private readonly ITimer? m_timeoutTimer;
            private readonly Action m_onCompleted;
            private int m_completed;
        }

        /// <summary>
        /// Stores a subscription that belongs to this Session Publish Queue.
        /// </summary>
        internal sealed class QueuedSubscription
        {
            /// <summary>
            /// Initializes the queue entry for a subscription owned by this session.
            /// </summary>
            /// <param name="subscription">The subscription tracked by the publish queue.</param>
            public QueuedSubscription(ISubscriptionPublishPipeline subscription)
            {
                Subscription = subscription;
                ReadyToPublish = false;
                Timestamp = DateTime.UtcNow;
            }

            /// <summary>
            /// Gets the subscription associated with the queue entry.
            /// </summary>
            public ISubscriptionPublishPipeline Subscription { get; }

            /// <summary>
            /// Gets or sets the UTC timestamp used for publish scheduling and timeout decisions.
            /// </summary>
            public DateTime Timestamp { get; set; }

            /// <summary>
            /// Gets or sets whether the subscription has notifications ready for a publish response.
            /// </summary>
            public bool ReadyToPublish { get; set; }

            /// <summary>
            /// Gets or sets whether the queue entry is currently assigned to an outstanding publish request.
            /// </summary>
            public bool Publishing { get; set; }
        }

        /// <summary>
        /// Holds the exact queue entry removed while a subscription is being transferred to another session.
        /// </summary>
        internal sealed class SubscriptionTransferClaim
        {
            /// <summary>
            /// Initializes a transfer claim for the removed queue entry.
            /// </summary>
            /// <param name="entry">The queue entry held outside active publishing during transfer.</param>
            public SubscriptionTransferClaim(QueuedSubscription entry)
            {
                Entry = entry;
            }

            /// <summary>
            /// Gets the queue entry that must be restored or completed exactly once.
            /// </summary>
            public QueuedSubscription Entry { get; }
        }

        /// <summary>
        /// Dumps the current state of the session queue.
        /// </summary>
        internal void TraceState(string context, params object[] args)
        {
            // Pseudocode:
            // 1. Fast exit if trace not enabled.
            // 2. Format context with args (InvariantCulture).
            // 3. Under lock gather:
            //    - sessionId
            //    - subscriptionCount
            //    - requestCount
            //    - readyToPublishCount
            //    - expiredCount
            // 4. Emit single structured LogTrace with constant template.
            if (!m_logger.IsEnabled(LogLevel.Trace))
            {
                return;
            }

            int subscriptionCount;
            int requestCount;
            int readyToPublishCount = 0;
            int expiredCount = 0;

            NodeId? sessionId;
            lock (m_lock)
            {
                sessionId = m_session?.Id;
                subscriptionCount = m_queuedSubscriptions.Count;
                requestCount = Volatile.Read(ref m_pendingRequestCount);

                foreach (KeyValuePair<uint, QueuedSubscription> entry in m_queuedSubscriptions)
                {
                    if (entry.Value.ReadyToPublish)
                    {
                        readyToPublishCount++;
                    }
                }

                foreach (QueuedPublishRequest request in m_queuedRequests)
                {
                    if (request.OperationTimeout < DateTime.UtcNow)
                    {
                        expiredCount++;
                    }
                }
            }

            m_logger.PublishQueueContextSessionIdSessionIdSubscriptionCount(
                Utils.Format(context, args),
                sessionId,
                subscriptionCount,
                requestCount,
                readyToPublishCount,
                expiredCount);
        }

        private readonly Lock m_lock = new();
        private readonly ILogger m_logger;
        private readonly IServerInternal m_server;
        private readonly SubscriptionManager? m_owner;
        private readonly ISession m_session;
        private readonly LinkedList<QueuedPublishRequest> m_queuedRequests;
        private readonly ConcurrentDictionary<uint, QueuedSubscription> m_queuedSubscriptions;
        private readonly Dictionary<uint, SubscriptionTransferClaim> m_transferClaims;
        private readonly int m_maxRequestCount;
        private readonly TimeProvider m_timeProvider;

        /// <summary>
        /// Counts admitted Publish requests that have not yet completed.
        /// </summary>
        private int m_pendingRequestCount;
    }

    /// <summary>
    /// Source-generated log messages for SessionPublishQueue.
    /// </summary>
    internal static partial class SessionPublishQueueLog
    {
        /// <summary>
        /// Logs that a publish request was abandoned because its secure channel no longer matches the queued request.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SessionPublishQueue + 0, Level = LogLevel.Warning,
            Message = "Publish abandoned because the secure channel changed. " +
                "SessionId={SessionId}, SubscriptionId={SubscriptionId}")]
        public static partial void PublishAbandonedBecauseTheSecureChannelChanged(
            this ILogger logger,
            NodeId? sessionId,
            uint subscriptionId);

        /// <summary>
        /// Logs the trace-level assignment of a queued publish request to a subscription.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SessionPublishQueue + 1, Level = LogLevel.Trace,
            Message = "PUBLISH: #{Id} Assigned To Subscription({SubscriptionId}). SessionId={SessionId}")]
        public static partial void PUBLISHIdAssignedToSubscriptionSubscriptionId(
            this ILogger logger,
            string id,
            uint subscriptionId,
            NodeId? sessionId);

        /// <summary>
        /// Logs a trace-level snapshot of the publish queue counters for diagnostics.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SessionPublishQueue + 2, Level = LogLevel.Trace,
            Message = "PublishQueue {Context}, SessionId={SessionId}, SubscriptionCount={SubscriptionCount}, " +
                "RequestCount={RequestCount}, ReadyToPublishCount={ReadyToPublishCount}, " +
                "ExpiredCount={ExpiredCount}")]
        public static partial void PublishQueueContextSessionIdSessionIdSubscriptionCount(
            this ILogger logger,
            string? context,
            NodeId? sessionId,
            int subscriptionCount,
            int requestCount,
            int readyToPublishCount,
            int expiredCount);
    }

}
