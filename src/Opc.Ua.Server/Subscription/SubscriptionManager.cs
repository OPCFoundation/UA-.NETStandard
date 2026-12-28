// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A generic session manager object for a server.
    /// </summary>
    public class SubscriptionManager : ISubscriptionManager, IDisposable
    {
        /// <summary>
        /// Initializes the manager with its configuration.
        /// </summary>
        public SubscriptionManager(IServerInternal server, ApplicationConfiguration configuration)
            : this(server, configuration, timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the manager with its configuration.
        /// </summary>
        public SubscriptionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider? timeProvider)
            : this(server, configuration, timeProvider, publishWorkerDecorator: null)
        {
        }

        /// <summary>
        /// Initializes the manager with a decorator for the real subscription-publish worker task.
        /// </summary>
        internal SubscriptionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider? timeProvider,
            Func<Task, Task>? publishWorkerDecorator)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_logger = server.Telemetry.CreateLogger<SubscriptionManager>();
            m_publishWorkerDecorator = publishWorkerDecorator;
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;

            m_minPublishingInterval = configuration.ServerConfiguration!.MinPublishingInterval;
            m_maxPublishingInterval = configuration.ServerConfiguration.MaxPublishingInterval;
            m_publishingResolution = configuration.ServerConfiguration.PublishingResolution;
            m_sequentialPublishBudget = Math.Max(1, m_publishingResolution) * m_timeProvider.TimestampFrequency /
                (1000L * kSequentialPublishBudgetDivisor);
            m_maxSubscriptionLifetime = (uint)configuration.ServerConfiguration
                .MaxSubscriptionLifetime;
            m_maxDurableSubscriptionLifetimeInHours = (uint)
                configuration.ServerConfiguration.MaxDurableSubscriptionLifetimeInHours;
            m_durableSubscriptionsEnabled = configuration.ServerConfiguration
                .DurableSubscriptionsEnabled;
            m_minSubscriptionLifetime = (uint)configuration.ServerConfiguration
                .MinSubscriptionLifetime;
            m_maxMessageCount = Math.Max(
                1u,
                (uint)configuration.ServerConfiguration.MaxMessageQueueSize);
            m_maxNotificationsPerPublish = (uint)configuration.ServerConfiguration
                .MaxNotificationsPerPublish;
            m_maxPublishRequestCount = configuration.ServerConfiguration.MaxPublishRequestCount;
            m_maxSubscriptionCount = configuration.ServerConfiguration.MaxSubscriptionCount;
            m_maxStatusMessagesPerSession = Math.Min(
                Math.Max(m_maxSubscriptionCount, kMinStatusMessagesPerSession),
                kMaxStatusMessagesPerSession);
            m_maxMonitoredItemCount = configuration.ServerConfiguration.MaxMonitoredItemCount;
            m_maxMonitoredItemsPerSubscription = configuration.ServerConfiguration
                .MaxMonitoredItemsPerSubscription;
            m_maxEventQueueMemoryPerSubscription = configuration.ServerConfiguration
                .MaxEventQueueMemoryPerSubscription;
            m_eventQueueBudget = new EventQueueBudget(configuration.ServerConfiguration.MaxEventQueueMemory);

            m_subscriptionStore = server.SubscriptionStore;

            m_subscriptions = [];
            m_abandonedSubscriptions = [];
            m_publishQueues = [];
            m_statusMessages = [];
            m_lastSubscriptionId = BitConverter.ToUInt32(
                Nonce.CreateRandomNonceData(sizeof(uint)),
                0);

            // create a event to signal shutdown.
            m_shutdownEvent = new ManualResetEvent(true);

            m_backgroundWork = new BackgroundTaskScope(
                nameof(SubscriptionManager),
                server.Telemetry);

            // create queue and event for condition refresh worker
            m_conditionRefreshEvent = new ManualResetEvent(false);
            m_conditionRefreshQueue = new Queue<ConditionRefreshTask>();
        }

        /// <summary>
        /// Whether <see cref="RestoreSubscriptionsAsync"/> continues when the
        /// durable subscriptions cannot be restored. The default is
        /// <c>false</c>: a subscription store that throws or reports a failed
        /// restore, or a stored subscription that cannot be recreated, fails
        /// the restore (and with it the startup). When <c>true</c> the failure
        /// is only logged and the subscriptions concerned are lost.
        /// </summary>
        public bool ContinueOnRestoreFailure { get; set; }

        /// <summary>
        /// Gets the cancellation token of the current subscription-publish worker.
        /// </summary>
        /// <exception cref="InvalidOperationException">The subscription worker is not running.</exception>
        internal CancellationToken PublishWorkerCancellationToken =>
            (m_workerCts ?? throw new InvalidOperationException("The subscription worker is not running.")).Token;

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                List<ISubscriptionPublishPipeline>? subscriptions = null;
                List<SessionPublishQueue>? publishQueues = null;

                m_semaphoreSlim.Wait();
                try
                {
                    SignalConditionRefreshWorkerShutdown();
                    m_workerCts?.Cancel();

                    publishQueues = [.. m_publishQueues.Values];
                    m_publishQueues.Clear();

                    subscriptions = [.. m_subscriptions.Values];
                    m_subscriptions.Clear();
                }
                finally
                {
                    m_semaphoreSlim.Release();
                }

                foreach (SessionPublishQueue publishQueue in publishQueues)
                {
                    publishQueue?.Dispose();
                }

                foreach (ISubscriptionPublishPipeline subscription in subscriptions)
                {
                    subscription?.Dispose();
                }

                m_backgroundWork.Dispose();
                m_shutdownEvent.Dispose();
                m_conditionRefreshEvent.Dispose();
                m_semaphoreSlim.Dispose();
                m_workerCts?.Dispose();
                m_workerCts = null;
            }
        }

        /// <summary>
        /// Raised after a new subscription is created.
        /// </summary>
        public event SubscriptionEventHandler SubscriptionCreated
        {
            add
            {
                lock (m_eventLock)
                {
                    m_SubscriptionCreated += value;
                }
            }
            remove
            {
                lock (m_eventLock)
                {
                    m_SubscriptionCreated -= value;
                }
            }
        }

        /// <summary>
        /// Raised before a subscription is deleted.
        /// </summary>
        public event SubscriptionEventHandler SubscriptionDeleted
        {
            add
            {
                lock (m_eventLock)
                {
                    m_SubscriptionDeleted += value;
                }
            }
            remove
            {
                lock (m_eventLock)
                {
                    m_SubscriptionDeleted -= value;
                }
            }
        }

        /// <inheritdoc/>
        public IList<ISubscription> GetSubscriptions()
        {
            return [.. m_subscriptions.Values];
        }

        /// <summary>
        /// The subscription manager that runs the publish pipeline for a subscription
        /// manager view.
        /// </summary>
        /// <remarks>
        /// The only place the server tells a <see cref="SubscriptionManager"/> from another
        /// <see cref="ISubscriptionManager"/>.
        /// </remarks>
        /// <param name="manager">The subscription manager view.</param>
        /// <returns>
        /// The subscription manager, or <c>null</c> for an <see cref="ISubscriptionManager"/>
        /// that does not derive from <see cref="SubscriptionManager"/> (a test double).
        /// </returns>
        internal static SubscriptionManager? Resolve(ISubscriptionManager? manager)
        {
            return manager as SubscriptionManager;
        }

        /// <summary>
        /// The subscription manager that runs the publish pipeline for a subscription
        /// manager view.
        /// </summary>
        /// <param name="manager">The subscription manager view the server is bound to.</param>
        /// <returns>The subscription manager.</returns>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadInternalError"/> when the view does not derive from
        /// <see cref="SubscriptionManager"/>.
        /// </exception>
        internal static SubscriptionManager Require(ISubscriptionManager? manager)
        {
            return Resolve(manager) ?? throw ServiceResultException.Create(
                StatusCodes.BadInternalError,
                "The subscription manager {0} does not derive from SubscriptionManager.",
                manager?.GetType().Name ?? "null");
        }

        /// <inheritdoc/>
        public bool TryGetSubscription(uint id, [NotNullWhen(true)] out ISubscription? subscription)
        {
            if (m_subscriptions.TryGetValue(id, out ISubscriptionPublishPipeline? found))
            {
                subscription = found;
                return true;
            }

            subscription = null;
            return false;
        }

        /// <summary>
        /// Raises an event related to a subscription.
        /// </summary>
        protected virtual void RaiseSubscriptionEvent(ISubscription subscription, bool deleted)
        {
            SubscriptionEventHandler? handler;
            lock (m_eventLock)
            {
                handler = m_SubscriptionCreated;

                if (deleted)
                {
                    handler = m_SubscriptionDeleted;
                }
            }

            if (handler != null)
            {
                try
                {
                    handler(subscription, deleted);
                }
                catch (Exception e)
                {
                    m_logger.SubscriptionEventHandlerRaisedAnException(e);
                }
            }
        }

        /// <summary>
        /// Starts up the manager makes it ready to create subscriptions.
        /// </summary>
        public virtual async ValueTask StartupAsync(CancellationToken cancellationToken = default)
        {
            await m_semaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // restore subscriptions on startup
                await RestoreSubscriptionsAsync(cancellationToken)
                    .ConfigureAwait(false);

                m_shutdownEvent.Reset();

                // ShutdownAsync drains and disposes the expiry cleanup scope. A
                // disposed scope refuses new work, so a restarted manager needs a
                // fresh one or expired subscriptions would never be deleted.
                if (m_backgroundWorkStopped)
                {
                    m_backgroundWork = new BackgroundTaskScope(
                        nameof(SubscriptionManager),
                        m_server.Telemetry);
                    m_backgroundWorkStopped = false;
                }

                // Recreated on every startup: a token source cannot be reset once
                // ShutdownAsync has cancelled it, and the manager supports restart.
                m_workerCts?.Dispose();
                m_workerCts = new CancellationTokenSource();

                Task worker = StartPublishWorker(m_workerCts.Token);
                m_publishWorkerTask = m_publishWorkerDecorator is { } decorate ? decorate(worker) : worker;
                m_conditionRefreshWorkerTask = StartConditionRefreshWorker();
            }
            finally
            {
                m_semaphoreSlim.Release();
            }
        }

        /// <summary>
        /// Closes all subscriptions and rejects any new requests.
        /// </summary>
        public virtual async ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
        {
            // Stop and drain workers before taking the manager semaphore, which
            // is then held across StoreSubscriptionsAsync.
            SignalConditionRefreshWorkerShutdown();
            var failures = new List<Exception>();
            try
            {
                m_workerCts?.Cancel();
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                failures.Add(failure);
            }

            Task? publishWorkerTask = m_publishWorkerTask;
            if (publishWorkerTask is not null)
            {
                try
                {
                    await publishWorkerTask.ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    failures.Add(failure);
                }
                m_publishWorkerTask = null;
            }

            Task? conditionRefreshWorkerTask = m_conditionRefreshWorkerTask;
            if (conditionRefreshWorkerTask is not null)
            {
                try
                {
                    await conditionRefreshWorkerTask.ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    failures.Add(failure);
                }
                m_conditionRefreshWorkerTask = null;
            }
            if (failures.Count != 0)
            {
                throw new AggregateException("Subscription workers failed during shutdown.", failures);
            }

            // Expired-subscription cleanups scheduled by the publish sweep still
            // delete subscriptions through the server and take the manager
            // semaphore without honouring cancellation (a claimed expiry must
            // not be dropped), so drain them before taking the semaphore.
            m_backgroundWorkStopped = true;
            await m_backgroundWork.DisposeAsync().ConfigureAwait(false);

            await EnterSemaphoreAfterTransfersAsync(null, cancellationToken).ConfigureAwait(false);
            try
            {
                m_workerCts?.Dispose();
                m_workerCts = null;

                // dispose of publish queues.
                foreach (SessionPublishQueue queue in m_publishQueues.Values)
                {
                    queue.Dispose();
                }

                m_publishQueues.Clear();

                // store subscriptions to be able to restore them after a restart
                await StoreSubscriptionsAsync(cancellationToken)
                    .ConfigureAwait(false);

                // dispose of subscriptions objects.
                foreach (ISubscriptionPublishPipeline subscription in m_subscriptions.Values)
                {
                    subscription.Dispose();
                }

                m_subscriptions.Clear();
            }
            finally
            {
                m_semaphoreSlim.Release();
            }
        }

        /// <summary>
        /// Stores durable subscriptions to  be able to restore them after a restart
        /// </summary>
        public virtual async ValueTask StoreSubscriptionsAsync(CancellationToken cancellationToken = default)
        {
            // only store subscriptions if durable subscriptions are enabled
            if (!m_durableSubscriptionsEnabled || m_subscriptionStore == null)
            {
                return;
            }
            var subscriptionsToStore = new List<IStoredSubscription>();

            foreach (ISubscriptionPublishPipeline subscription in m_subscriptions.Values)
            {
                // only store durable subscriptions
                if (!subscription.IsDurable)
                {
                    continue;
                }

                // an expired subscription whose cleanup did not run before the
                // shutdown is closed (Part 4 5.14.1.1) and must not be resurrected.
                if (subscription.IsExpirationClaimed)
                {
                    continue;
                }
                subscriptionsToStore.Add(subscription.ToStorableSubscription());
            }

            if (subscriptionsToStore.Count == 0)
            {
                return;
            }

            try
            {
                if (await m_subscriptionStore
                    .StoreSubscriptionsAsync(subscriptionsToStore, cancellationToken)
                    .ConfigureAwait(false))
                {
                    m_logger.CountSubscriptionsStored(subscriptionsToStore.Count);
                }
            }
            catch (Exception ex)
            {
                m_logger.FailedToStoreCountSubscriptions(ex, subscriptionsToStore.Count);
            }
        }

        /// <summary>
        /// Restore durable subscriptions after a server restart
        /// </summary>
        /// <remarks>
        /// A subscription store that throws or reports a failed restore, and a
        /// stored subscription that cannot be recreated, fail the restore
        /// unless <see cref="ContinueOnRestoreFailure"/> is set. When a stored
        /// subscription fails, the store is not told that the restore completed,
        /// so it keeps what it holds. A restore that fails or is cancelled deletes
        /// the subscriptions it already recreated, without storing them, so the
        /// manager can retry the restore. Monitored item queues that implement
        /// <see cref="IRestorableMonitoredItemQueue"/> write to their storage only
        /// once the restore completed; a queue that fails to complete its restore is
        /// logged and does not fail the restore.
        /// </remarks>
        /// <exception cref="InvalidOperationException">The server is already running.</exception>
        /// <exception cref="ServiceResultException">The subscription store failed.</exception>
        /// <exception cref="AggregateException">One or more stored subscriptions could not
        /// be restored; the inner exceptions carry the reasons.</exception>
        public virtual async ValueTask RestoreSubscriptionsAsync(CancellationToken cancellationToken = default)
        {
            if (m_server.IsRunning)
            {
                throw new InvalidOperationException(
                    "Subscription restore can only occur on startup");
            }

            // only restore subscriptions if durable subscriptions are enabeld
            if (!m_durableSubscriptionsEnabled || m_subscriptionStore == null)
            {
                return;
            }

            RestoreSubscriptionResult restoreResult;

            try
            {
                restoreResult = await m_subscriptionStore
                    .RestoreSubscriptionsAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ContinueOnRestoreFailure)
            {
                m_logger.FailedToRestoreSubscriptions(ex);
                if (ContinueOnRestoreFailure)
                {
                    return;
                }
                throw new ServiceResultException(
                    StatusCodes.BadInternalError,
                    "The durable subscriptions could not be read from the subscription store.",
                    ex);
            }

            if (restoreResult == null || !restoreResult.Success)
            {
                m_logger.SubscriptionStoreReportedRestoreFailure(ContinueOnRestoreFailure);
                if (ContinueOnRestoreFailure)
                {
                    return;
                }
                throw new ServiceResultException(
                    StatusCodes.BadInternalError,
                    "The subscription store reported that the durable subscriptions could not be restored.");
            }

            if (restoreResult.Subscriptions == null)
            {
                return;
            }

            List<IStoredSubscription> storedSubscriptions = [.. restoreResult.Subscriptions];
            if (storedSubscriptions.Count == 0)
            {
                return;
            }

            var createdSubscriptions = new Dictionary<uint, ArrayOf<uint>>();
            var restoredSubscriptions = new List<ISubscriptionPublishPipeline>();
            List<Exception>? failures = null;
            uint lastSubscriptionId = m_lastSubscriptionId;
            var storedState = StoredRestoreState.Capture(storedSubscriptions);

            // The restored monitored items stage their queues until the restore completed.
            using IDisposable staging = RestoredQueueStaging.Begin();
            try
            {
                foreach (IStoredSubscription storedSubscription in storedSubscriptions)
                {
                    Subscription subscription;

                    try
                    {
                        subscription = await RestoreSubscriptionAsync(storedSubscription, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || ContinueOnRestoreFailure)
                    {
                        m_logger.FailedToRestoreSubscritptionWithIdSubscriptionId(ex, storedSubscription.Id);
                        (failures ??= []).Add(ex);
                        continue;
                    }

                    restoredSubscriptions.Add(subscription);
                    subscription.GetMonitoredItems(out ArrayOf<uint> monitoredItemsIds, out _);
                    createdSubscriptions.Add(subscription.Id, monitoredItemsIds);
                }

                m_lastSubscriptionId = storedSubscriptions.Max(s => s.Id);

                if (failures != null)
                {
                    if (!ContinueOnRestoreFailure)
                    {
                        throw new AggregateException(
                            $"{failures.Count} of the stored durable subscriptions could not be restored.",
                            failures);
                    }
                    m_logger.DurableSubscriptionsLostOnRestore(failures.Count, failures.Count + createdSubscriptions.Count);
                }

                await m_subscriptionStore
                    .OnSubscriptionRestoreCompleteAsync(createdSubscriptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // A failed or cancelled restore leaves the manager, and the stored
                // objects the store returned, as they were, so that it can be retried;
                // the store still holds what it returned.
                m_lastSubscriptionId = lastSubscriptionId;
                await RollBackRestoredSubscriptionsAsync(restoredSubscriptions).ConfigureAwait(false);
                storedState.Revert(m_logger);
                throw;
            }

            // Only now may the restored queues change their stored contents. The store
            // was told that the restore completed, so it cannot be rolled back anymore:
            // every queue is committed, and a queue that fails to is logged.
            staging.Dispose();
            foreach (ISubscriptionPublishPipeline subscription in restoredSubscriptions)
            {
                subscription.CommitRestoredQueues();
            }
        }

        /// <summary>
        /// Deletes the subscriptions that a failed restore recreated, with their
        /// monitored items and diagnostics, without storing them. The stored
        /// contents of their monitored item queues are kept for a retry.
        /// </summary>
        private async ValueTask RollBackRestoredSubscriptionsAsync(
            List<ISubscriptionPublishPipeline> restoredSubscriptions)
        {
            foreach (ISubscriptionPublishPipeline subscription in restoredSubscriptions)
            {
                m_subscriptions.TryRemove(subscription.Id, out _);
                m_abandonedSubscriptions.TryRemove(subscription.Id, out _);

                RaiseSubscriptionEvent(subscription, true);

                try
                {
                    await subscription.ReleaseAbortedRestoreAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    m_logger.ServerCleanupSubscriptionsTaskHaltedUnexpectedly(e);
                }
                finally
                {
                    subscription.Dispose();
                }

                uint publishingIntervalCount = GetPublishingIntervalCount();

                m_server.UpdateServerDiagnostics(diagnostics =>
                {
                    diagnostics.CurrentSubscriptionCount--;
                    diagnostics.CumulatedSubscriptionCount--;
                    diagnostics.PublishingIntervalCount = publishingIntervalCount;
                });
            }
        }

        /// <summary>
        /// Restore a subscription after a restart
        /// </summary>
        /// <remarks>
        /// An override can refuse a stored subscription by throwing, or observe the
        /// restored subscription after calling the base implementation, which creates and
        /// registers it.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        protected virtual async ValueTask<Subscription> RestoreSubscriptionAsync(
            IStoredSubscription storedSubscription,
            CancellationToken cancellationToken = default)
        {
            if (m_subscriptions.Count >= m_maxSubscriptionCount)
            {
                throw new ServiceResultException(StatusCodes.BadTooManySubscriptions);
            }

            // calculate publishing interval.
            storedSubscription.PublishingInterval = LimitPublishingIntervalToLifetime(
                CalculatePublishingInterval(storedSubscription.PublishingInterval),
                storedSubscription.IsDurable);

            // calculate the keep alive count.
            storedSubscription.MaxKeepaliveCount = CalculateKeepAliveCount(
                storedSubscription.PublishingInterval,
                storedSubscription.MaxKeepaliveCount,
                storedSubscription.IsDurable);

            // calculate the lifetime count.
            storedSubscription.MaxLifetimeCount = CalculateLifetimeCount(
                storedSubscription.PublishingInterval,
                storedSubscription.MaxKeepaliveCount,
                storedSubscription.MaxLifetimeCount,
                storedSubscription.IsDurable);

            // calculate the max notification count.
            storedSubscription.MaxNotificationsPerPublish = CalculateMaxNotificationsPerPublish(
                storedSubscription.MaxNotificationsPerPublish);

            // create the subscription.
            Subscription subscription = await Subscription.RestoreAsync(
                m_server,
                storedSubscription,
                null,
                CreateEventQueueBudget(),
                cancellationToken).ConfigureAwait(false);

            uint publishingIntervalCount;

            // save subscription.
            if (!m_subscriptions.TryAdd(subscription.Id, subscription))
            {
                throw new ServiceResultException(StatusCodes.BadInternalError, "Failed to create subscription in Server");
            }

            // Restored subscriptions have no Session until transfer and must still advance their lifetime.
            m_abandonedSubscriptions[subscription.Id] = subscription;

            // get the count for the diagnostics.
            publishingIntervalCount = GetPublishingIntervalCount();

            m_server.UpdateServerDiagnostics(diagnostics =>
            {
                diagnostics.CurrentSubscriptionCount++;
                diagnostics.CumulatedSubscriptionCount++;
                diagnostics.PublishingIntervalCount = publishingIntervalCount;
            });

            // raise subscription event.
            RaiseSubscriptionEvent(subscription, false);

            return subscription;
        }

        /// <summary>
        /// Signals that a session is closing.
        /// </summary>
        public virtual async ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken)
        {
            IList<ISubscriptionPublishPipeline>? sessionSubscriptions = null;
            SessionPublishQueue? publishQueue = null;

            // close the publish queue for the session, after any transfer into or
            // out of it committed or rolled back.
            await EnterSemaphoreAfterTransfersAsync(
                (_, transfer) => transfer.Touches(sessionId),
                cancellationToken).ConfigureAwait(false);
            try
            {
                if (m_publishQueues.TryRemove(sessionId, out publishQueue))
                {
                    sessionSubscriptions = publishQueue.Close();

                    // remove the subscriptions.
                    if (deleteSubscriptions)
                    {
                        for (int ii = 0; ii < sessionSubscriptions.Count; ii++)
                        {
                            m_subscriptions.TryRemove(sessionSubscriptions[ii].Id, out _);
                        }
                    }
                    else
                    {
                        for (int ii = 0; ii < sessionSubscriptions.Count; ii++)
                        {
                            ISubscriptionPublishPipeline subscription = sessionSubscriptions[ii];
                            if (m_abandonedSubscriptions.TryAdd(
                                    subscription.Id,
                                    subscription))
                            {
                                m_logger.SubscriptionABANDONEDIdSubscriptionId(subscription.Id);
                            }
                        }
                    }
                }
            }
            finally
            {
                m_semaphoreSlim.Release();
                publishQueue?.Dispose();
            }

            // remove the expired subscription status change notifications for this session
            lock (m_statusMessagesLock)
            {
                if (m_statusMessages.TryGetValue(sessionId, out _))
                {
                    m_statusMessages.Remove(sessionId);
                }
            }

            // process all subscriptions in the queue.
            if (deleteSubscriptions && sessionSubscriptions != null)
            {
                for (int ii = 0; ii < sessionSubscriptions.Count; ii++)
                {
                    ISubscriptionPublishPipeline subscription = sessionSubscriptions[ii];

                    // raise subscription event.
                    RaiseSubscriptionEvent(subscription, true);

                    try
                    {
                        // delete subscription.
                        await subscription.DeleteAsync(context, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        // release the subscription resources even if delete threw.
                        subscription.Dispose();
                    }

                    // get the count for the diagnostics.
                    uint publishingIntervalCount = GetPublishingIntervalCount();
                    m_server.UpdateServerDiagnostics(diagnostics =>
                    {
                        diagnostics.CurrentSubscriptionCount--;
                        diagnostics.PublishingIntervalCount = publishingIntervalCount;
                    });
                }
            }
        }

        /// <summary>
        /// Refreshes the conditions for the specified subscription.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public void ConditionRefresh(OperationContext context, uint subscriptionId)
        {
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSubscriptionIdInvalid,
                    "Cannot refresh conditions for a subscription that does not exist.");
            }

            // ensure a condition refresh is allowed.
            subscription.ValidateConditionRefresh(context);

            var conditionRefreshTask = new ConditionRefreshTask(subscription, 0);

            ServiceResultException? serviceResultException = null;
            lock (m_conditionRefreshLock)
            {
                // a refresh taken off the queue is still in progress until it completes,
                // including the window before the subscription queues its RefreshStartEvent.
                if (!IsConditionRefreshInProgress(subscription.Id))
                {
                    m_conditionRefreshQueue.Enqueue(conditionRefreshTask);
                }
                else
                {
                    serviceResultException = new ServiceResultException(
                        StatusCodes.BadRefreshInProgress);
                }

                // trigger the refresh worker.
                m_conditionRefreshEvent.Set();
            }

            if (serviceResultException != null)
            {
                throw serviceResultException;
            }
        }

        /// <summary>
        /// Refreshes the conditions for the specified subscription and monitored item.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public void ConditionRefresh2(
            OperationContext context,
            uint subscriptionId,
            uint monitoredItemId)
        {
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSubscriptionIdInvalid,
                    "Cannot refresh conditions for a subscription that does not exist.");
            }

            // ensure a condition refresh is allowed.
            subscription.ValidateConditionRefresh2(context, monitoredItemId);

            var conditionRefreshTask = new ConditionRefreshTask(subscription, monitoredItemId);

            lock (m_conditionRefreshLock)
            {
                // a refresh taken off the queue is still in progress until it completes,
                // including the window before the subscription queues its RefreshStartEvent.
                if (!IsConditionRefreshInProgress(subscription.Id))
                {
                    m_conditionRefreshQueue.Enqueue(conditionRefreshTask);
                }
                else
                {
                    throw new ServiceResultException(StatusCodes.BadRefreshInProgress);
                }

                // trigger the refresh worker.
                m_conditionRefreshEvent.Set();
            }
        }

        /// <summary>
        /// Completes a refresh conditions request.
        /// </summary>
        private async ValueTask DoConditionRefreshAsync(ISubscriptionPublishPipeline subscription, CancellationToken cancellationToken = default)
        {
            try
            {
                m_logger.SubscriptionConditionRefreshStartedIdSubscriptionId(
                    subscription.Id,
                    subscription.SessionId);
                await subscription.ConditionRefreshAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                m_logger.SubscriptionDoConditionRefreshExitedUnexpectedly(e);
            }
        }

        /// <summary>
        /// Completes a refresh conditions request.
        /// </summary>
        private async ValueTask DoConditionRefresh2Async(
            ISubscriptionPublishPipeline subscription,
            uint monitoredItemId,
            CancellationToken cancellationToken = default)
        {
            try
            {
                m_logger.SubscriptionConditionRefresh2StartedIdSubscriptionId(
                    subscription.Id,
                    subscription.SessionId,
                    monitoredItemId);
                await subscription.ConditionRefresh2Async(monitoredItemId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                m_logger.SubscriptionDoConditionRefresh2ExitedUnexpectedly(e);
            }
        }

        /// <summary>
        /// Deletes the specified subscription.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public async ValueTask<StatusCode> DeleteSubscriptionAsync(OperationContext context, uint subscriptionId, CancellationToken cancellationToken = default)
        {
            ISubscriptionPublishPipeline? subscription = null;
            ISession? ownerSession = null;

            // a transfer in flight decides the owner first.
            await EnterSemaphoreAfterTransfersAsync(
                (id, _) => id == subscriptionId,
                cancellationToken).ConfigureAwait(false);
            try
            {
                // remove from publish queue.
                if (m_subscriptions.TryGetValue(subscriptionId, out subscription))
                {
                    NodeId sessionId = subscription.SessionId;

                    // The owner, not the caller, loses the subscription. The expiry
                    // cleanup deletes with a server-initiated context while the owner
                    // is still open; a null context is accepted the same way.
                    ownerSession = subscription.Session;

                    if (context != null &&
                        !context.IsServerInitiated &&
                        !ReferenceEquals(context.Session, subscription.Session))
                    {
                        throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
                    }

                    if (!sessionId.IsNull &&
                        m_publishQueues.TryGetValue(sessionId, out SessionPublishQueue? queue))
                    {
                        queue.Remove(subscription, true);
                    }
                }

                // check for abandoned subscription.
                if (m_abandonedSubscriptions.TryRemove(subscriptionId, out _))
                {
                    m_logger.SubscriptionDELETEDABANDONEDIdSubscriptionId(subscriptionId);
                }

                // remove subscription.
                m_subscriptions.TryRemove(subscriptionId, out _);
            }
            finally
            {
                m_semaphoreSlim.Release();
            }

            if (subscription != null)
            {
                int monitoredItemCount = subscription.MonitoredItemCount;

                // raise subscription event.
                RaiseSubscriptionEvent(subscription, true);

                try
                {
                    // delete subscription.
                    await subscription.DeleteAsync(context, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    // release the subscription resources even if delete threw.
                    subscription.Dispose();
                }

                // get the count for the diagnostics.
                uint publishingIntervalCount = GetPublishingIntervalCount();

                m_server.UpdateServerDiagnostics(diagnostics =>
                {
                    diagnostics.CurrentSubscriptionCount--;
                    diagnostics.PublishingIntervalCount = publishingIntervalCount;
                });

                if (ownerSession != null)
                {
                    Opc.Ua.Server.Session.Resolve(ownerSession)?.UpdateDiagnostics(diagnostics =>
                    {
                        diagnostics.CurrentSubscriptionsCount--;
                        UpdateCurrentMonitoredItemsCount(diagnostics, -monitoredItemCount);
                    });
                }

                return StatusCodes.Good;
            }

            return StatusCodes.BadSubscriptionIdInvalid;
        }

        /// <summary>
        /// Updates the current monitored item count for the session.
        /// </summary>
        private static void UpdateCurrentMonitoredItemsCount(
            SessionDiagnosticsDataType diagnostics,
            int change)
        {
            long monitoredItemsCount = diagnostics.CurrentMonitoredItemsCount;
            monitoredItemsCount += change;

            if (monitoredItemsCount > 0)
            {
                diagnostics.CurrentMonitoredItemsCount = (uint)monitoredItemsCount;
            }
            else
            {
                diagnostics.CurrentMonitoredItemsCount = 0;
            }
        }

        /// <summary>
        /// Gets the total number of publishing intervals in use.
        /// </summary>
        private uint GetPublishingIntervalCount()
        {
            var publishingDiagnostics = new Dictionary<double, uint>();

            foreach (KeyValuePair<uint, ISubscriptionPublishPipeline> kvp in m_subscriptions)
            {
                double publishingInterval = kvp.Value.PublishingInterval;

                if (!publishingDiagnostics.TryGetValue(publishingInterval, out uint total))
                {
                    total = 0;
                }

                publishingDiagnostics[publishingInterval] = total + 1;
            }

            return (uint)publishingDiagnostics.Count;
        }

        /// <summary>
        /// Creates a new subscription.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public virtual async ValueTask<CreateSubscriptionResponse> CreateSubscriptionAsync(
            OperationContext context,
            double requestedPublishingInterval,
            uint requestedLifetimeCount,
            uint requestedMaxKeepAliveCount,
            uint maxNotificationsPerPublish,
            bool publishingEnabled,
            byte priority,
            CancellationToken cancellationToken = default)
        {
            if (m_subscriptions.Count >= m_maxSubscriptionCount)
            {
                throw new ServiceResultException(StatusCodes.BadTooManySubscriptions);
            }

            uint subscriptionId;
            double revisedPublishingInterval;
            uint revisedLifetimeCount;
            uint revisedMaxKeepAliveCount;

            uint publishingIntervalCount = 0;

            // get session from context.
            ISession session = context.Session;
            if (session.IsClosing)
            {
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }

            // assign new identifier.
            subscriptionId = Utils.IncrementIdentifier(ref m_lastSubscriptionId);

            // calculate publishing interval.
            revisedPublishingInterval = LimitPublishingIntervalToLifetime(
                CalculatePublishingInterval(requestedPublishingInterval),
                isDurableSubscription: false);

            // calculate the keep alive count.
            revisedMaxKeepAliveCount = CalculateKeepAliveCount(
                revisedPublishingInterval,
                requestedMaxKeepAliveCount);

            // calculate the lifetime count.
            revisedLifetimeCount = CalculateLifetimeCount(
                revisedPublishingInterval,
                revisedMaxKeepAliveCount,
                requestedLifetimeCount);

            // calculate the max notification count.
            maxNotificationsPerPublish = CalculateMaxNotificationsPerPublish(
                maxNotificationsPerPublish);

            // create the subscription.
#pragma warning disable CA2000 // Owned by the manager once registered, else disposed by DiscardRejectedSubscriptionAsync.
            ISubscriptionPublishPipeline subscription = CreateSubscription(
                context,
                subscriptionId,
                revisedPublishingInterval,
                revisedLifetimeCount,
                revisedMaxKeepAliveCount,
                maxNotificationsPerPublish,
                priority,
                publishingEnabled);
#pragma warning restore CA2000

            StatusCode rejected;
            try
            {
                await m_semaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await DiscardRejectedSubscriptionAsync(context, subscription).ConfigureAwait(false);
                throw;
            }

            try
            {
                rejected = RegisterCreatedSubscriptionNoLock(session, subscription);
            }
            finally
            {
                m_semaphoreSlim.Release();
            }

            if (rejected != StatusCodes.Good)
            {
                await DiscardRejectedSubscriptionAsync(context, subscription).ConfigureAwait(false);
                throw new ServiceResultException(rejected);
            }

            // get the count for the diagnostics.
            publishingIntervalCount = GetPublishingIntervalCount();

            m_server.UpdateServerDiagnostics(diagnostics =>
            {
                diagnostics.CurrentSubscriptionCount++;
                diagnostics.CumulatedSubscriptionCount++;
                diagnostics.PublishingIntervalCount = publishingIntervalCount;
            });

            Opc.Ua.Server.Session.Resolve(context.Session)?.UpdateDiagnostics(
                    diagnostics => diagnostics.CurrentSubscriptionsCount++);

            // raise subscription event.
            RaiseSubscriptionEvent(subscription, false);

            return new CreateSubscriptionResponse
            {
                SubscriptionId = subscriptionId,
                RevisedPublishingInterval = revisedPublishingInterval,
                RevisedLifetimeCount = revisedLifetimeCount,
                RevisedMaxKeepAliveCount = revisedMaxKeepAliveCount
            };
        }

        /// <summary>
        /// Adds a newly created subscription to the manager, its session's publish
        /// queue and status queue. Must be called while holding the manager semaphore.
        /// </summary>
        /// <returns>Good, or the status code the creation is rejected with.</returns>
        private StatusCode RegisterCreatedSubscriptionNoLock(
            ISession session,
            ISubscriptionPublishPipeline subscription)
        {
            // Re-check under the semaphore: SessionClosingAsync removes the session's
            // publish and status queues under the same semaphore, after the session
            // was marked closing. A Create that passed the first check must not
            // re-create them for the closed session.
            if (session.IsClosing)
            {
                return StatusCodes.BadSessionClosed;
            }

            // The check at the start of the service is not atomic with the add, so
            // parallel requests could otherwise all pass it and exceed the limit.
            if (m_subscriptions.Count >= m_maxSubscriptionCount)
            {
                return StatusCodes.BadTooManySubscriptions;
            }

            // save subscription.
            if (!m_subscriptions.TryAdd(subscription.Id, subscription))
            {
                return StatusCodes.BadInternalError;
            }

            // create/update publish queue.
            m_publishQueues.AddOrUpdate(
                session.Id,
                (key) =>
                {
                    var queue = new SessionPublishQueue(
                        m_server,
                        session,
                        m_maxPublishRequestCount,
                        m_timeProvider,
                        this);

                    queue.Add(subscription);
                    return queue;
                },
                (key, queue) =>
                    {
                        queue.Add(subscription);
                        return queue;
                    }
            );

            lock (m_statusMessagesLock)
            {
                if (!m_statusMessages.ContainsKey(session.Id))
                {
                    m_statusMessages[session.Id] = new Queue<StatusMessage>();
                }
            }

            return StatusCodes.Good;
        }

        /// <summary>
        /// Releases a created subscription that was never registered with the manager.
        /// </summary>
        private async ValueTask DiscardRejectedSubscriptionAsync(
            OperationContext context,
            ISubscriptionPublishPipeline subscription)
        {
            try
            {
                await subscription.DeleteAsync(context, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                m_logger.ServerCleanupSubscriptionsTaskHaltedUnexpectedly(e);
            }
            finally
            {
                subscription.Dispose();
            }
        }

        /// <summary>
        /// Deletes group of subscriptions.
        /// </summary>
        public async ValueTask<DeleteSubscriptionsResponse> DeleteSubscriptionsAsync(
            OperationContext context,
            ArrayOf<uint> subscriptionIds,
            CancellationToken cancellationToken = default)
        {
            bool diagnosticsExist = false;
            var results = new List<StatusCode>(subscriptionIds.Count);
            var diagnosticInfos = new List<DiagnosticInfo>(subscriptionIds.Count);

            foreach (uint subscriptionId in subscriptionIds.ToList())
            {
                try
                {
                    StatusCode result = await DeleteSubscriptionAsync(context, subscriptionId, cancellationToken).ConfigureAwait(false);
                    results.Add(result);

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfos.Add(null!);
                    }
                }
                catch (Exception e)
                {
                    m_logger.ErrorOccurredInDeleteSubscriptions(e, context.SessionId, subscriptionId);

                    var result = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        string.Empty);
                    results.Add(result.Code);

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                            m_server,
                            context,
                            result,
                            m_logger);
                        diagnosticInfos.Add(diagnosticInfo!);
                        diagnosticsExist = true;
                    }
                }
            }

            if (!diagnosticsExist)
            {
                diagnosticInfos.Clear();
            }

            return new DeleteSubscriptionsResponse
            {
                Results = results,
                DiagnosticInfos = diagnosticInfos
            };
        }

        /// <summary>
        /// Called when a subscription expires.
        /// </summary>
        /// <param name="subscription">The subscription.</param>
        internal void SubscriptionExpired(ISubscriptionPublishPipeline subscription)
        {
            lock (m_statusMessagesLock)
            {
                var message = new StatusMessage
                {
                    SubscriptionId = subscription.Id,
                    Message = subscription.PublishTimeout()
                };

                if (!subscription.SessionId.IsNull &&
                    m_statusMessages.TryGetValue(
                        subscription.SessionId,
                        out Queue<StatusMessage>? queue))
                {
                    EnqueueStatusMessage(queue, message);
                }
            }
        }

        /// <summary>
        /// Claims an expiration from the exact current session queue entry.
        /// </summary>
        /// <remarks>
        /// Runs on the publish sweep, possibly inside <c>Parallel.For</c>, so it never
        /// takes <see cref="m_semaphoreSlim"/>: the claim is decided by the
        /// subscription's own expiry flag and the exact queue entry, both under the
        /// queue lock (see the lock hierarchy at <see cref="m_semaphoreSlim"/>).
        /// </remarks>
        internal bool TryClaimSubscriptionExpiration(
            SessionPublishQueue sourceQueue,
            ISession sourceSession,
            SessionPublishQueue.QueuedSubscription queuedSubscription)
        {
            ISubscriptionPublishPipeline subscription = queuedSubscription.Subscription;

            // Lock-free pre-checks against the concurrent dictionaries; the queue
            // entry claim below is what makes the expiry exclusive.
            return m_subscriptions.TryGetValue(
                    subscription.Id,
                    out ISubscriptionPublishPipeline? currentSubscription) &&
                ReferenceEquals(currentSubscription, subscription) &&
                m_publishQueues.TryGetValue(
                    sourceSession.Id,
                    out SessionPublishQueue? currentQueue) &&
                ReferenceEquals(currentQueue, sourceQueue) &&
                sourceQueue.TryClaimForExpiration(queuedSubscription, sourceSession);
        }

        /// <summary>
        /// Claims the expiration of an exact abandoned subscription.
        /// </summary>
        /// <remarks>
        /// Runs on the publish sweep without <see cref="m_semaphoreSlim"/>, like
        /// <see cref="TryClaimSubscriptionExpiration"/>.
        /// </remarks>
        private bool TryClaimAbandonedSubscriptionExpiration(ISubscriptionPublishPipeline subscription)
        {
            if (!m_subscriptions.TryGetValue(
                    subscription.Id,
                    out ISubscriptionPublishPipeline? currentSubscription) ||
                !ReferenceEquals(currentSubscription, subscription) ||
                !subscription.TryClaimExpiration(null))
            {
                return false;
            }

            // A transfer of an abandoned subscription reserves it (TryBeginTransfer)
            // before it removes it from the abandoned set, so with the claim held
            // only a delete or a restore rollback can take the entry away first.
            if (TryRemoveAbandonedSubscription(subscription))
            {
                return true;
            }

            subscription.ReleaseExpirationClaim();
            return false;
        }

        /// <summary>
        /// A transfer that has reserved its subscription and not yet committed or
        /// rolled back.
        /// </summary>
        private sealed class TransferInFlight
        {
            public TransferInFlight(NodeId sourceSessionId, NodeId destinationSessionId)
            {
                SourceSessionId = sourceSessionId;
                DestinationSessionId = destinationSessionId;
            }

            public NodeId SourceSessionId { get; }

            public NodeId DestinationSessionId { get; }

            public TaskCompletionSource<bool> Completed { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool Touches(NodeId sessionId)
            {
                return !sessionId.IsNull &&
                    (sessionId == SourceSessionId || sessionId == DestinationSessionId);
            }
        }

        /// <summary>
        /// Takes <see cref="m_semaphoreSlim"/> once no in-flight transfer matches
        /// <paramref name="conflicts"/> (all of them when it is <c>null</c>).
        /// </summary>
        /// <remarks>
        /// The semaphore is released while waiting, so the transfer can take it to
        /// commit or roll back. On return the caller holds the semaphore.
        /// </remarks>
        private async ValueTask EnterSemaphoreAfterTransfersAsync(
            Func<uint, TransferInFlight, bool>? conflicts,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                await m_semaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
                Task? pending = null;
                foreach (KeyValuePair<uint, TransferInFlight> entry in m_transfersInFlight)
                {
                    if (conflicts == null || conflicts(entry.Key, entry.Value))
                    {
                        pending = entry.Value.Completed.Task;
                        break;
                    }
                }

                if (pending == null)
                {
                    return;
                }

                m_semaphoreSlim.Release();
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
        /// Ends an in-flight transfer and wakes the requests that wait for it.
        /// </summary>
        private void CompleteTransferInFlight(uint subscriptionId, TransferInFlight? inFlight)
        {
            if (inFlight == null)
            {
                return;
            }

            ((ICollection<KeyValuePair<uint, TransferInFlight>>)m_transfersInFlight)
                .Remove(new KeyValuePair<uint, TransferInFlight>(subscriptionId, inFlight));
            inFlight.Completed.TrySetResult(true);
        }

        private bool TryRemoveAbandonedSubscription(ISubscriptionPublishPipeline subscription)
        {
            var entry = new KeyValuePair<uint, ISubscriptionPublishPipeline>(
                subscription.Id,
                subscription);
            return ((ICollection<KeyValuePair<uint, ISubscriptionPublishPipeline>>)m_abandonedSubscriptions)
                .Remove(entry);
        }

        private bool ContainsAbandonedSubscription(ISubscription subscription)
        {
            return m_abandonedSubscriptions.TryGetValue(
                    subscription.Id,
                    out ISubscriptionPublishPipeline? currentSubscription) &&
                ReferenceEquals(currentSubscription, subscription);
        }

        private void ReservePublishFraming(
            OperationContext context, ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnostics)
        {
            long remaining = context.Execution.ResponseBytesRemaining;
            if (remaining < 0)
            {
                return;
            }
            // SubscriptionId, the length of AvailableSequenceNumbers, and MoreNotifications
            // are additional to the common framing and the two acknowledgement arrays.
            // The string table can still grow while publishing notifications. Its entries
            // are measured by NotificationBudget at first delivery.
            long bytes = ResponseSizeEstimator.ResponseFramingSize + 4 + 4 + 1 + (4L * results.Count);
            if (!diagnostics.IsEmpty && bytes <= remaining)
            {
                using var counter = new ResponseByteCountingStream { Limit = remaining - bytes };
                using var encoder = new BinaryEncoder(counter, m_server.MessageContext, leaveOpen: true);
                try
                {
                    foreach (DiagnosticInfo diagnostic in diagnostics)
                    {
                        encoder.WriteDiagnosticInfo(null, diagnostic);
                    }
                    bytes += counter.Length;
                }
                catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadEncodingLimitsExceeded)
                {
                    bytes = long.MaxValue;
                }
            }
            context.Execution.TryChargeResponse(bytes);
        }

        /// <summary>
        /// Publishes a subscription. When the request parks (waits for the next
        /// notification), the supplied park sink is notified so the request-processing
        /// worker can be released for the duration of the wait.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public async Task<PublishResponse> PublishAsync(
            OperationContext context,
            ArrayOf<SubscriptionAcknowledgement> subscriptionAcknowledgements,
            IRequestParkSink? parkSink,
            CancellationToken cancellationToken = default)
        {
            // get publish queue for session.
            if (!m_publishQueues.TryGetValue(context.Session.Id, out SessionPublishQueue? queue))
            {
                throw new ServiceResultException(context.Session.IsClosing
                    ? StatusCodes.BadSessionClosed
                    : StatusCodes.BadNoSubscription);
            }

            // acknowledge previous messages.
            queue.Acknowledge(
                context,
                subscriptionAcknowledgements,
                out ArrayOf<StatusCode> acknowledgeResults,
                out ArrayOf<DiagnosticInfo> acknowledgeDiagnosticInfos);
            ReservePublishFraming(context, acknowledgeResults, acknowledgeDiagnosticInfos);

            // not kept by the state machine while the request waits below
            subscriptionAcknowledgements = default;

            // update diagnostics.
            Opc.Ua.Server.Session.Resolve(context.Session)?.UpdateDiagnostics(
                    diagnostics => diagnostics.CurrentPublishRequestsInQueue++);

            try
            {
                m_logger.PublishClientHandleReceivedFromClient(context.ClientHandle, context.SessionId);

                // check for any pending status messages that need to be sent.
                if (ReturnPendingStatusMessage(context, out NotificationMessage statusMessage, out uint statusSubscriptionId))
                {
                    return new PublishResponse
                    {
                        SubscriptionId = statusSubscriptionId,
                        MoreNotifications = false,
                        NotificationMessage = statusMessage,
                        Results = acknowledgeResults,
                        DiagnosticInfos = acknowledgeDiagnosticInfos
                    };
                }

                bool requeue = false;

                do
                {
                    // blocks until a subscription is available or timeout expires.
                    // Publish requests always carry a channel context.
                    ISubscriptionPublishPipeline subscription = await queue.PublishAsync(
                        context.ChannelContext!.SecureChannelId,
                        context.OperationDeadline,
                        requeue,
                        parkSink,
                        cancellationToken).ConfigureAwait(false);

                    // OPC 10000-4 7.40.6: the request was validated when it arrived, but it
                    // may have waited past the expiration of the session's identity token.
                    // Nothing is delivered then, neither notifications nor a status message
                    // such as GoodSubscriptionTransferred: the subscription keeps its
                    // notifications for the next request after the client has activated the
                    // session again.
                    if (Session.Resolve(context.Session) is { } session && session.HaveCredentialsExpired())
                    {
                        if (subscription != null)
                        {
                            queue.Requeue(subscription);
                        }
                        throw new ServiceResultException(
                            StatusCodes.BadIdentityTokenInvalid,
                            "The user identity token has expired. Activate the session with a new token.");
                    }

                    // check for pending status message that may have arrived while waiting.
                    if (ReturnPendingStatusMessage(context, out statusMessage, out statusSubscriptionId))
                    {
                        if (subscription != null)
                        {
                            // requeue the subscription that was ready to publish.
                            queue.Requeue(subscription);
                        }

                        return new PublishResponse
                        {
                            SubscriptionId = statusSubscriptionId,
                            MoreNotifications = false,
                            NotificationMessage = statusMessage,
                            Results = acknowledgeResults,
                            DiagnosticInfos = acknowledgeDiagnosticInfos
                        };
                    }

                    // false alarm or race condition, requeue the request.
                    if (subscription == null)
                    {
                        requeue = true;
                        continue;
                    }


                    bool moreNotifications = false;

                    // publish notifications.
                    try
                    {
                        NotificationMessage? message = subscription.Publish(
                            context,
                            out ArrayOf<uint> availableSequenceNumbers,
                            out moreNotifications,
                            out NotificationMessageLease? lease);

                        // a null message indicates a false alarm; requeue and wait for the next one.
                        if (message != null)
                        {
                            // the response owns the lease and releases it when the transport
                            // has sent it, so the retained message is never copied.
                            var response = new LeasedPublishResponse(lease)
                            {
                                SubscriptionId = subscription.Id,
                                AvailableSequenceNumbers = availableSequenceNumbers,
                                MoreNotifications = moreNotifications,
                                NotificationMessage = message,
                                Results = acknowledgeResults,
                                DiagnosticInfos = acknowledgeDiagnosticInfos
                            };
                            subscription.CompleteValuePublications(message);
                            return response;
                        }

                        requeue = true;
                        m_logger.PublishFalseAlarmRequestClientHandleRequeued(
                            context.ClientHandle,
                            context.SessionId,
                            subscription.Id);
                    }
                    finally
                    {
                        queue.PublishCompleted(subscription, moreNotifications);
                    }
                } while (requeue);

                throw new ServiceResultException(StatusCodes.BadTimeout);
            }
            finally
            {
                // update diagnostics.
                Opc.Ua.Server.Session.Resolve(context.Session)?.UpdateDiagnostics(
                        diagnostics => diagnostics.CurrentPublishRequestsInQueue--);
            }
        }

        /// <summary>
        /// Modifies an existing subscription.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public void ModifySubscription(
            OperationContext context,
            uint subscriptionId,
            double requestedPublishingInterval,
            uint requestedLifetimeCount,
            uint requestedMaxKeepAliveCount,
            uint maxNotificationsPerPublish,
            byte priority,
            out double revisedPublishingInterval,
            out uint revisedLifetimeCount,
            out uint revisedMaxKeepAliveCount)
        {
            revisedPublishingInterval = requestedPublishingInterval;
            revisedLifetimeCount = requestedLifetimeCount;
            revisedMaxKeepAliveCount = requestedMaxKeepAliveCount;

            // find subscription.

            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            _ = subscription.PublishingInterval;

            // calculate publishing interval.
            revisedPublishingInterval = LimitPublishingIntervalToLifetime(
                CalculatePublishingInterval(requestedPublishingInterval),
                subscription.IsDurable);

            // calculate the keep alive count.
            revisedMaxKeepAliveCount = CalculateKeepAliveCount(
                revisedPublishingInterval,
                requestedMaxKeepAliveCount,
                subscription.IsDurable);

            // calculate the lifetime count.
            revisedLifetimeCount = CalculateLifetimeCount(
                revisedPublishingInterval,
                revisedMaxKeepAliveCount,
                requestedLifetimeCount,
                subscription.IsDurable);

            // calculate the max notification count.
            maxNotificationsPerPublish = CalculateMaxNotificationsPerPublish(
                maxNotificationsPerPublish);

            // update the subscription.
            subscription.Modify(
                context,
                revisedPublishingInterval,
                revisedLifetimeCount,
                revisedMaxKeepAliveCount,
                maxNotificationsPerPublish,
                priority);

            // get the count for the diagnostics.
            uint publishingIntervalCount = GetPublishingIntervalCount();

            m_server.UpdateServerDiagnostics(diagnostics => diagnostics.PublishingIntervalCount = publishingIntervalCount);
        }

        /// <summary>
        /// Sets a subscription into durable mode
        /// </summary>
        /// <param name="context">the system context.</param>
        /// <param name="subscriptionId">Identifier of the Subscription.</param>
        /// <param name="lifetimeInHours">The requested lifetime in hours for the durable Subscription.</param>
        /// <param name="revisedLifetimeInHours">The revised lifetime in hours the Server applied to the durable Subscription.</param>
        /// <exception cref="ServiceResultException"></exception>
        public ServiceResult SetSubscriptionDurable(
            ISystemContext context,
            uint subscriptionId,
            uint lifetimeInHours,
            out uint revisedLifetimeInHours)
        {
            revisedLifetimeInHours = 0;

            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            NodeId curSession = (context as ISessionSystemContext)?.SessionId ?? default;
            if (subscription.SessionId != curSession)
            {
                // user tries to access subscription of different session
                return StatusCodes.BadUserAccessDenied;
            }

            if (subscription.MonitoredItemCount > 0)
            {
                // durable subscription can only be created before monitored items are created
                return StatusCodes.BadInvalidState;
            }

            revisedLifetimeInHours = lifetimeInHours;
            if (revisedLifetimeInHours == 0 ||
                revisedLifetimeInHours > m_maxDurableSubscriptionLifetimeInHours)
            {
                revisedLifetimeInHours = m_maxDurableSubscriptionLifetimeInHours;
            }

            const long millisecondsInHour = 3_600_000L;
            long lifetimeInMilliseconds = revisedLifetimeInHours * millisecondsInHour;
            ulong requestedLifetimeCount = (ulong)(lifetimeInMilliseconds /
                subscription.PublishingInterval);

            return subscription.SetSubscriptionDurable(
                (uint)Math.Min(requestedLifetimeCount, uint.MaxValue));
        }

        /// <summary>
        /// Initiates resending of all data monitored items in a subscription
        /// (the ResendData method, OPC 10000-5 §9.4).
        /// </summary>
        /// <param name="context">The operation context of the calling session.</param>
        /// <param name="subscriptionId">Identifier of the Subscription.</param>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadSubscriptionIdInvalid"/> when the subscription does not exist.
        /// </exception>
        internal void ResendData(OperationContext context, uint subscriptionId)
        {
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            subscription.ResendData(context);
        }

        /// <summary>
        /// Sets the publishing mode for a set of subscriptions.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public void SetPublishingMode(
            OperationContext context,
            bool publishingEnabled,
            ArrayOf<uint> subscriptionIds,
            out ArrayOf<StatusCode> results,
            out ArrayOf<DiagnosticInfo> diagnosticInfos)
        {
            bool diagnosticsExist = false;

            var resultList = new List<StatusCode>(subscriptionIds.Count);
            var diagnosticInfoList = new List<DiagnosticInfo>(subscriptionIds.Count);

            for (int ii = 0; ii < subscriptionIds.Count; ii++)
            {
                try
                {
                    // find subscription.

                    if (!m_subscriptions.TryGetValue(subscriptionIds[ii], out ISubscriptionPublishPipeline? subscription))
                    {
                        throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
                    }

                    // update the subscription.
                    subscription.SetPublishingMode(context, publishingEnabled);

                    // save results.
                    resultList.Add(StatusCodes.Good);

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfoList.Add(null!);
                    }
                }
                catch (Exception e)
                {
                    if (e is not ServiceResultException)
                    {
                        m_logger.ErrorOccurredInSetPublishingMode(e, context.SessionId, subscriptionIds[ii]);
                    }

                    var result = ServiceResult.Create(
                        e,
                        StatusCodes.BadUnexpectedError,
                        string.Empty);
                    resultList.Add(result.Code);

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                            m_server,
                            context,
                            result,
                            m_logger);
                        diagnosticInfoList.Add(diagnosticInfo!);
                        diagnosticsExist = true;
                    }
                }
            }
            if (!diagnosticsExist)
            {
                diagnosticInfoList.Clear();
            }
            results = resultList;
            diagnosticInfos = diagnosticInfoList;
        }

        /// <summary>
        /// Attaches a groups of subscriptions to a different session.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="AggregateException"></exception>
        public async ValueTask<TransferSubscriptionsResponse> TransferSubscriptionsAsync(
            OperationContext context,
            ArrayOf<uint> subscriptionIds,
            bool sendInitialValues,
            CancellationToken cancellationToken = default)
        {
            if (context.Session.IsClosing)
            {
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }

            var results = new List<TransferResult>();
            var diagnosticInfos = new List<DiagnosticInfo>();

            m_logger.TransferSubscriptionsToSessionIdSessionIdCount(
                context.Session.Id,
                subscriptionIds.Count,
                sendInitialValues);

            for (int ii = 0; ii < subscriptionIds.Count; ii++)
            {
                var result = new TransferResult();
                try
                {
                    // find subscription.
                    if (!m_subscriptions.TryGetValue(subscriptionIds[ii], out ISubscriptionPublishPipeline? subscription))
                    {
                        result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                        results.Add(result);
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            diagnosticInfos.Add(null!);
                        }
                        continue;
                    }

                    subscription.UpdateDiagnostics(
                        diagnostics => diagnostics.TransferRequestCount++);

                    ISession ownerSession = null!;
                    SessionPublishQueue? sourcePublishQueue = null;
                    SessionPublishQueue.SubscriptionTransferClaim? sourceQueueClaim = null;
                    bool sourceIsAbandoned = false;
                    bool sourceRemoved = false;
                    bool transferStarted = false;
                    Subscription.PreparedSessionTransfer? preparedTransfer = null;
                    SessionPublishQueue? destinationPublishQueue = null;
                    bool destinationAdded = false;
                    string? sourceApplicationUri = null;
                    TransferInFlight? inFlight = null;

                    // Phase 1, under the manager semaphore: validate and reserve the
                    // source. A transfer of the same subscription that is still in
                    // flight completes first, so this one sees its outcome.
                    uint subscriptionId = subscriptionIds[ii];
                    await EnterSemaphoreAfterTransfersAsync(
                        (id, _) => id == subscriptionId,
                        cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (!m_subscriptions.TryGetValue(
                                subscriptionIds[ii],
                                out ISubscriptionPublishPipeline? currentSubscription) ||
                            !ReferenceEquals(currentSubscription, subscription) ||
                            subscription.IsExpirationClaimed)
                        {
                            // An expiry-claimed subscription is gone for every caller,
                            // including its owner, even before cleanup removes it.
                            result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                            results.Add(result);
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos.Add(null!);
                            }
                            continue;
                        }

                        // Re-check under the semaphore: SessionClosingAsync of the
                        // destination removes its publish and status queues under the
                        // same semaphore, so a closing destination must not get them back.
                        if (context.Session.IsClosing)
                        {
                            throw new ServiceResultException(StatusCodes.BadSessionClosed);
                        }

                        // check if new and old sessions are different
                        ownerSession = subscription.Session;
                        if (ownerSession != null &&
                            !ownerSession.Id.IsNull &&
                            ownerSession.Id == context.Session.Id)
                        {
                            result.StatusCode = StatusCodes.BadNothingToDo;
                            results.Add(result);
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos.Add(null!);
                            }
                            continue;
                        }

                        // Validate that the old and new Sessions represent the same
                        // ClientUserId. Issued tokens may be refreshed while preserving
                        // the authenticated owner, so raw token equality is not sufficient.
                        bool validIdentity = subscription.IsTransferIdentityCompatible(context.Session);

                        // Test if anonymous user is using a secure session using Sign or SignAndEncrypt
                        if (validIdentity &&
                            subscription.EffectiveIdentity.TokenType == UserTokenType.Anonymous)
                        {
                            MessageSecurityMode securityMode = context!.ChannelContext!
                                .EndpointDescription!
                                .SecurityMode;
                            validIdentity = securityMode
                                is MessageSecurityMode.Sign
                                or MessageSecurityMode.SignAndEncrypt;
                        }

                        // continue if identity check failed
                        if (!validIdentity)
                        {
                            result.StatusCode = StatusCodes.BadUserAccessDenied;
                            results.Add(result);
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos.Add(null!);
                            }
                            continue;
                        }

                        // the owner is replaced by the transfer, so capture the source client now.
                        sourceApplicationUri = subscription.OwnerClientApplicationUri
                            ?? ownerSession?.ClientApplicationUri;

                        // Claim the exact current source before any fallible monitored-item
                        // callback can run. Lock order is manager semaphore, then queue lock,
                        // then subscription lock; rollback follows the same order.
                        if (ownerSession != null)
                        {
                            if (!m_publishQueues.TryGetValue(
                                    ownerSession.Id,
                                    out sourcePublishQueue) ||
                                sourcePublishQueue == null)
                            {
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }

                            if (!sourcePublishQueue.TryClaimForTransfer(
                                    subscription,
                                    ownerSession,
                                    out sourceQueueClaim))
                            {
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }
                            sourceRemoved = true;
                            transferStarted = true;
                        }
                        else if (ContainsAbandonedSubscription(subscription))
                        {
                            sourceIsAbandoned = true;
                            if (!subscription.TryBeginTransfer(null))
                            {
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }
                            transferStarted = true;
                            sourceRemoved = TryRemoveAbandonedSubscription(subscription);
                            if (!sourceRemoved)
                            {
                                subscription.AbortTransfer(null);
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }
                        }
                        else if (m_abandonedSubscriptions.ContainsKey(subscription.Id))
                        {
                            result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                            results.Add(result);
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                diagnosticInfos.Add(null!);
                            }
                            continue;
                        }
                        else
                        {
                            if (!subscription.TryBeginTransfer(null))
                            {
                                result.StatusCode = StatusCodes.BadSubscriptionIdInvalid;
                                results.Add(result);
                                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                                {
                                    diagnosticInfos.Add(null!);
                                }
                                continue;
                            }
                            transferStarted = true;
                        }

                        inFlight = new TransferInFlight(
                            ownerSession?.Id ?? NodeId.Null,
                            context.SessionId);
                        m_transfersInFlight[subscription.Id] = inFlight;
                    }
                    finally
                    {
                        m_semaphoreSlim.Release();
                    }

                    try
                    {
                        // Phase 2, without the manager semaphore: the reservation taken
                        // above keeps the subscription from expiring or being
                        // transferred again, and closing either session or deleting the
                        // subscription waits for m_transfersInFlight, so the publish
                        // sweep and unrelated requests are not stalled by a slow
                        // monitored item transfer.
                        Exception? transferError = null;
                        try
                        {
                            preparedTransfer = await subscription
                                .PrepareSessionTransferAsync(
                                    context,
                                    ownerSession,
                                    sendInitialValues,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            transferError = e;
                        }

                        // Phase 3, under the manager semaphore: commit. Not cancellable,
                        // a prepared transfer must be committed or rolled back.
                        if (transferError == null)
                        {
                            await m_semaphoreSlim.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                            try
                            {
                                preparedTransfer!.CommitOwnership();

                                // add to queue in new session, create queue if necessary
                                if (!m_publishQueues.TryGetValue(
                                        context.SessionId,
                                        out destinationPublishQueue) ||
                                    destinationPublishQueue == null)
                                {
                                    m_publishQueues[context.SessionId]
                                        = destinationPublishQueue = new SessionPublishQueue(
                                        m_server,
                                        context.Session,
                                        m_maxPublishRequestCount,
                                        m_timeProvider,
                                        this);
                                }
                                destinationPublishQueue.Add(subscription);
                                destinationAdded = true;
                                preparedTransfer.CommitMonitoredItemEffects();

                                // Create the destination status queue under the semaphore,
                                // ordered with SessionClosingAsync removing it. After the
                                // last fallible commit step, so a rolled-back transfer never
                                // loses filtered messages, and before CompleteTransfer
                                // releases the reservation: from then on the sweep may
                                // expire the subscription and queue its BadTimeout here,
                                // which this filter must not drop.
                                lock (m_statusMessagesLock)
                                {
                                    var processedQueue = new Queue<StatusMessage>();
                                    if (m_statusMessages.TryGetValue(
                                            context.SessionId,
                                            out Queue<StatusMessage>? messagesQueue) &&
                                        messagesQueue != null)
                                    {
                                        // There must not be any messages left from
                                        // the transferred subscription
                                        foreach (StatusMessage statusMessage in messagesQueue)
                                        {
                                            if (statusMessage.SubscriptionId == subscription.Id)
                                            {
                                                continue;
                                            }
                                            processedQueue.Enqueue(statusMessage);
                                        }
                                    }
                                    m_statusMessages[context.SessionId] = processedQueue;
                                }

                                subscription.CompleteTransfer(context.Session);
                                if (sourceQueueClaim != null)
                                {
                                    sourcePublishQueue!.CompleteTransferClaim(sourceQueueClaim);
                                }
                                preparedTransfer.Complete();
                            }
                            catch (Exception e)
                            {
                                transferError = e;
                                if (destinationAdded && destinationPublishQueue != null)
                                {
                                    destinationPublishQueue.TryRemoveForTransfer(subscription);
                                }
                            }
                            finally
                            {
                                m_semaphoreSlim.Release();
                            }
                        }

                        if (transferError != null)
                        {
                            var rollbackErrors = new List<Exception>();
                            if (preparedTransfer != null)
                            {
                                try
                                {
                                    await preparedTransfer.RollbackAsync(CancellationToken.None)
                                        .ConfigureAwait(false);
                                }
                                catch (Exception rollbackError)
                                {
                                    rollbackErrors.Add(rollbackError);
                                }
                            }

                            await m_semaphoreSlim.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                            try
                            {
                                if (preparedTransfer == null &&
                                    !ReferenceEquals(subscription.Session, ownerSession) &&
                                    !subscription.TryRestoreSessionAfterFailedTransfer(
                                        context.Session,
                                        ownerSession))
                                {
                                    rollbackErrors.Add(
                                        new ServiceResultException(
                                            StatusCodes.BadSubscriptionIdInvalid,
                                            "Subscription ownership could not be restored."));
                                }

                                // Release the transfer reservation before the source queue entry
                                // is restored: restoring the claim can hand the subscription to a
                                // parked Publish whose continuation would otherwise still see the
                                // transfer in progress and fault with Bad_SubscriptionIdInvalid.
                                if (transferStarted)
                                {
                                    subscription.AbortTransfer(ownerSession);
                                }

                                if (sourceQueueClaim != null &&
                                    !sourcePublishQueue!.RestoreTransferClaim(sourceQueueClaim))
                                {
                                    rollbackErrors.Add(
                                        new ServiceResultException(
                                            StatusCodes.BadSubscriptionIdInvalid,
                                            "Subscription source queue could not be restored."));
                                }
                                else if (sourceQueueClaim == null &&
                                    sourceRemoved &&
                                    sourcePublishQueue != null)
                                {
                                    sourcePublishQueue.Add(subscription);
                                }
                                else if (sourceRemoved &&
                                    sourceIsAbandoned &&
                                    !m_abandonedSubscriptions.TryAdd(
                                        subscription.Id,
                                        subscription))
                                {
                                    rollbackErrors.Add(
                                        new ServiceResultException(
                                            StatusCodes.BadSubscriptionIdInvalid,
                                            "Abandoned subscription source could not be restored."));
                                }
                            }
                            finally
                            {
                                m_semaphoreSlim.Release();
                            }

                            if (rollbackErrors.Count > 0)
                            {
                                rollbackErrors.Insert(0, transferError);
                                throw new AggregateException(rollbackErrors);
                            }
                            ExceptionDispatchInfo.Capture(transferError).Throw();
                        }
                    }
                    finally
                    {
                        CompleteTransferInFlight(subscription.Id, inFlight);
                    }

                    // the monitored items move with the subscription (Part 5 12.13).
                    int monitoredItemCount = subscription.MonitoredItemCount;
                    Opc.Ua.Server.Session.Resolve(context.Session)?.UpdateDiagnostics(
                        diagnostics =>
                        {
                            diagnostics.CurrentSubscriptionsCount++;
                            UpdateCurrentMonitoredItemsCount(diagnostics, monitoredItemCount);
                        });

                    // raise subscription event.
                    RaiseSubscriptionEvent(subscription, false);
                    result.StatusCode = StatusCodes.Good;

                    // Notify old session with Good_SubscriptionTransferred.
                    if (ownerSession != null)
                    {
                        Opc.Ua.Server.Session.Resolve(ownerSession)?.UpdateDiagnostics(
                            diagnostics =>
                            {
                                diagnostics.CurrentSubscriptionsCount--;
                                UpdateCurrentMonitoredItemsCount(diagnostics, -monitoredItemCount);
                            });

                        // queue the Good_SubscriptionTransferred message
                        bool statusQueued = false;
                        lock (m_statusMessagesLock)
                        {
                            if (!ownerSession.Id.IsNull &&
                                m_statusMessages.TryGetValue(
                                    ownerSession.Id,
                                    out Queue<StatusMessage>? queue))
                            {
                                var message = new StatusMessage
                                {
                                    SubscriptionId = subscription.Id,
                                    Message = subscription.SubscriptionTransferred()
                                };
                                EnqueueStatusMessage(queue, message);
                                statusQueued = true;
                            }
                        }

                        await m_semaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            // trigger publish response to return status immediately
                            if (m_publishQueues.TryGetValue(
                                    ownerSession.Id,
                                    out SessionPublishQueue? ownerPublishQueue) &&
                                ownerPublishQueue != null)
                            {
                                if (statusQueued)
                                {
                                    // queue the status message
                                    bool success = ownerPublishQueue.TryPublishCustomStatus(
                                        StatusCodes.GoodSubscriptionTransferred);
                                    if (!success)
                                    {
                                        m_logger.FailedToQueueGoodSubscriptionTransferredForSessionId(
                                            ownerSession.Id,
                                            subscription.Id);
                                    }
                                }

                                // check to remove queued requests if no subscriptions are active
                                ownerPublishQueue.RemoveQueuedRequests();
                            }
                        }
                        finally
                        {
                            m_semaphoreSlim.Release();
                        }
                    }

                    // Return the sequence numbers that are available for retransmission.
                    result.AvailableSequenceNumbers = subscription
                        .AvailableSequenceNumbersForRetransmission();

                    // Part 5 12.15: a transfer to a session of another client
                    // application counts as a transfer to an alternate client.
                    bool sameClient = string.Equals(
                        sourceApplicationUri,
                        context.Session!.ClientApplicationUri,
                        StringComparison.Ordinal);
                    subscription.UpdateDiagnostics(
                        diagnostics =>
                        {
                            if (sameClient)
                            {
                                diagnostics.TransferredToSameClientCount++;
                            }
                            else
                            {
                                diagnostics.TransferredToAltClientCount++;
                            }
                        });

                    // save results.
                    results.Add(result);
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfos.Add(null!);
                    }

                    m_logger.TransferredSubscriptionIdSubscriptionIdToSessionId(subscription.Id, context.Session!.Id);
                }
                catch (Exception e)
                {
                    result.StatusCode = e is ServiceResultException serviceResultException
                        ? serviceResultException.StatusCode
                        : StatusCodes.BadUnexpectedError;
                    if (results.Count == ii)
                    {
                        results.Add(result);
                    }
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0 &&
                        diagnosticInfos.Count == ii)
                    {
                        diagnosticInfos.Add(
                            new DiagnosticInfo(
                                e,
                                context.DiagnosticsMask,
                                false,
                                context.StringTable,
                                m_logger));
                    }
                }
            }
            for (int i = 0; i < results.Count; i++)
            {
                m_server.ReportAuditTransferSubscriptionEvent(
                    context.AuditEntryId,
                    context.Session,
                    results[i].StatusCode,
                    m_logger);
            }
            return new TransferSubscriptionsResponse
            {
                Results = results,
                DiagnosticInfos = diagnosticInfos
            };
        }

        /// <summary>
        /// Republishes a previously published notification message.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public NotificationMessage Republish(
            OperationContext context,
            uint subscriptionId,
            uint retransmitSequenceNumber)
        {
            // find subscription.
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            // fetch the message.
            return subscription.Republish(context, retransmitSequenceNumber);
        }

        /// <summary>
        /// Updates the triggers for the monitored item.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public void SetTriggering(
            OperationContext context,
            uint subscriptionId,
            uint triggeringItemId,
            ArrayOf<uint> linksToAdd,
            ArrayOf<uint> linksToRemove,
            out ArrayOf<StatusCode> addResults,
            out ArrayOf<DiagnosticInfo> addDiagnosticInfos,
            out ArrayOf<StatusCode> removeResults,
            out ArrayOf<DiagnosticInfo> removeDiagnosticInfos)
        {
            // find subscription.
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            // update the triggers.
            subscription.SetTriggering(
                context,
                triggeringItemId,
                linksToAdd,
                linksToRemove,
                out addResults,
                out addDiagnosticInfos,
                out removeResults,
                out removeDiagnosticInfos);
        }

        /// <summary>
        /// Adds monitored items to a subscription.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public async ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            CancellationToken cancellationToken = default)
        {
            // find subscription.
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            // reserve room for the items within the configured monitored item limits.
            var added = new MonitoredItemCountChange();
            MonitoredItemReservation? reservation = ReserveMonitoredItems(
                subscription,
                itemsToCreate.Count,
                added);
            int allowed = reservation?.Reserved ?? itemsToCreate.Count;
            CreateMonitoredItemsResponse response;
            try
            {
                // create the items.
                if (allowed >= itemsToCreate.Count)
                {
                    response = await subscription.CreateMonitoredItemsAsync(
                        context,
                        timestampsToReturn,
                        itemsToCreate,
                        added,
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    response = await CreateMonitoredItemsWithinLimitAsync(
                        context,
                        subscription,
                        timestampsToReturn,
                        itemsToCreate,
                        allowed,
                        added,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ReleaseMonitoredItems(reservation);
            }

            // count the items this request added to the subscription; sampling
            // MonitoredItemCount before and after the await also counts concurrent
            // create/delete calls, and an item can be added with a Bad create result.
            int monitoredItemCountIncrement = added.Count;

            // update diagnostics.
            Opc.Ua.Server.Session.Resolve(context.Session)?.UpdateDiagnostics(
                    diagnostics => UpdateCurrentMonitoredItemsCount(
                        diagnostics, monitoredItemCountIncrement));

            return response;
        }

        /// <summary>
        /// Creates the first <paramref name="allowed"/> items and rejects the rest with
        /// Bad_TooManyMonitoredItems (Part 4 §5.13.2.4).
        /// </summary>
        private async ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsWithinLimitAsync(
            OperationContext context,
            ISubscriptionPublishPipeline subscription,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            int allowed,
            MonitoredItemCountChange added,
            CancellationToken cancellationToken)
        {
            var itemsWithinLimit = new MonitoredItemCreateRequest[allowed];
            for (int ii = 0; ii < allowed; ii++)
            {
                itemsWithinLimit[ii] = itemsToCreate[ii];
            }

            // always call the subscription so the session ownership and lifetime are
            // handled as for any other CreateMonitoredItems request.
            CreateMonitoredItemsResponse created = await subscription.CreateMonitoredItemsAsync(
                context,
                timestampsToReturn,
                itemsWithinLimit.ToArrayOf(),
                added,
                cancellationToken).ConfigureAwait(false);

            int count = itemsToCreate.Count;
            var results = new List<MonitoredItemCreateResult>(count);
            foreach (MonitoredItemCreateResult result in created.Results)
            {
                results.Add(result);
            }

            bool returnDiagnostics = (context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0;
            var diagnosticInfos = new List<DiagnosticInfo>(count);
            bool diagnosticsExist = false;
            if (returnDiagnostics)
            {
                // the subscription returns an empty list when none of its items has a diagnostic.
                bool hasCreatedDiagnostics = created.DiagnosticInfos.Count == created.Results.Count &&
                    created.DiagnosticInfos.Count > 0;
                for (int ii = 0; ii < created.Results.Count; ii++)
                {
                    diagnosticInfos.Add(hasCreatedDiagnostics ? created.DiagnosticInfos[ii] : null!);
                }
                diagnosticsExist = hasCreatedDiagnostics;
            }

            for (int ii = allowed; ii < count; ii++)
            {
                results.Add(new MonitoredItemCreateResult
                {
                    StatusCode = StatusCodes.BadTooManyMonitoredItems
                });

                if (returnDiagnostics)
                {
                    diagnosticInfos.Add(ServerUtils.CreateDiagnosticInfo(
                        m_server,
                        context,
                        new ServiceResult(StatusCodes.BadTooManyMonitoredItems),
                        m_logger)!);
                    diagnosticsExist = true;
                }
            }

            created.Results = results;
            if (!diagnosticsExist)
            {
                diagnosticInfos.Clear();
            }
            created.DiagnosticInfos = diagnosticInfos;
            return created;
        }

        /// <summary>
        /// Reserves room for up to <paramref name="requested"/> new monitored items within
        /// the configured server-wide and per-subscription limits. Returns <c>null</c> when
        /// no limit is configured; otherwise the reservation holds how many items may be
        /// created and must be released with <see cref="ReleaseMonitoredItems"/>.
        /// </summary>
        /// <remarks>
        /// The subscription records each item it adds in <paramref name="added"/> in the
        /// same step that makes the item part of <see cref="ISubscription.MonitoredItemCount"/>,
        /// so an in-flight reservation only counts the items that are not yet added and a
        /// concurrent create does not count the same item twice.
        /// </remarks>
        private MonitoredItemReservation? ReserveMonitoredItems(
            ISubscriptionPublishPipeline subscription,
            int requested,
            MonitoredItemCountChange added)
        {
            int maxPerSubscription = m_maxMonitoredItemsPerSubscription;
            int maxTotal = m_maxMonitoredItemCount;
            if (maxPerSubscription <= 0 && maxTotal <= 0)
            {
                return null;
            }

            lock (m_monitoredItemReservationLock)
            {
                // read the outstanding reservations before the item counts: an item added
                // in between is then counted twice for a moment, never not at all.
                long outstandingForSubscription = 0;
                long outstandingTotal = 0;
                foreach (MonitoredItemReservation active in m_monitoredItemReservations)
                {
                    int outstanding = active.Outstanding;
                    outstandingTotal += outstanding;
                    if (active.SubscriptionId == subscription.Id)
                    {
                        outstandingForSubscription += outstanding;
                    }
                }

                int allowed = requested;
                if (maxPerSubscription > 0)
                {
                    long inUse = subscription.MonitoredItemCount + outstandingForSubscription;
                    allowed = (int)Math.Max(0, Math.Min(allowed, maxPerSubscription - inUse));
                }

                if (maxTotal > 0)
                {
                    long inUse = outstandingTotal;
                    foreach (ISubscriptionPublishPipeline existing in m_subscriptions.Values)
                    {
                        inUse += existing.MonitoredItemCount;
                    }

                    allowed = (int)Math.Max(0, Math.Min(allowed, maxTotal - inUse));
                }

                var reservation = new MonitoredItemReservation(subscription.Id, allowed, added);
                m_monitoredItemReservations.Add(reservation);
                return reservation;
            }
        }

        /// <summary>
        /// Releases a reservation made by <see cref="ReserveMonitoredItems"/>.
        /// </summary>
        private void ReleaseMonitoredItems(MonitoredItemReservation? reservation)
        {
            if (reservation == null)
            {
                return;
            }

            lock (m_monitoredItemReservationLock)
            {
                m_monitoredItemReservations.Remove(reservation);
            }
        }

        /// <summary>
        /// Room reserved for the monitored items of one CreateMonitoredItems call.
        /// </summary>
        private sealed class MonitoredItemReservation
        {
            public MonitoredItemReservation(
                uint subscriptionId,
                int reserved,
                MonitoredItemCountChange added)
            {
                SubscriptionId = subscriptionId;
                Reserved = reserved;
                m_added = added;
            }

            public uint SubscriptionId { get; }

            public int Reserved { get; }

            /// <summary>
            /// The reserved items that are not yet part of the subscription.
            /// </summary>
            public int Outstanding => Math.Max(0, Reserved - m_added.Count);

            private readonly MonitoredItemCountChange m_added;
        }

        /// <summary>
        /// Modifies monitored items in a subscription.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public ValueTask<ModifyMonitoredItemsResponse> ModifyMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            CancellationToken cancellationToken = default)
        {
            // find subscription.
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            // modify the items.
            return subscription.ModifyMonitoredItemsAsync(
                context,
                timestampsToReturn,
                itemsToModify,
                cancellationToken);
        }

        /// <summary>
        /// Deletes the monitored items in a subscription.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public async ValueTask<DeleteMonitoredItemsResponse> DeleteMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken = default)
        {
            // find subscription.
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            // delete the items.
            var removed = new MonitoredItemCountChange();
            DeleteMonitoredItemsResponse response = await subscription.DeleteMonitoredItemsAsync(
                context,
                monitoredItemIds,
                removed,
                cancellationToken).ConfigureAwait(false);

            // count the items this request removed from the subscription; sampling
            // MonitoredItemCount before and after the await also counts concurrent
            // create/delete calls, and the result of a removed item can still be
            // Bad_MonitoredItemIdInvalid when its NodeManager no longer tracked it.
            int monitoredItemCountIncrement = removed.Count;

            // update diagnostics.
            Opc.Ua.Server.Session.Resolve(context.Session)?.UpdateDiagnostics(
                    diagnostics => UpdateCurrentMonitoredItemsCount(
                        diagnostics, monitoredItemCountIncrement));

            return response;
        }

        /// <summary>
        /// Changes the monitoring mode for a set of items.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> SetMonitoringModeAsync(
            OperationContext context,
            uint subscriptionId,
            MonitoringMode monitoringMode,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken = default)
        {
            // find subscription.
            if (!m_subscriptions.TryGetValue(subscriptionId, out ISubscriptionPublishPipeline? subscription))
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            // create the items.
            return subscription.SetMonitoringModeAsync(
                context,
                monitoringMode,
                monitoredItemIds,
                cancellationToken);
        }

        /// <summary>
        /// Calculate a revised queue size for a monitored item based on the provided maximum allowed queue sizes.
        /// depending if an item is durable
        /// </summary>
        /// <param name="isDurable">the item to create is a part of a durable subscription</param>
        /// <param name="queueSize">the queue size to revise</param>
        /// <param name="maxQueueSize">the maximum queue size for regular subscriptions</param>
        ///  <param name="maxDurableQueueSize">the maxmimum queue size for durable subscriptions</param>
        /// <returns>the revised queue size</returns>
        public static uint CalculateRevisedQueueSize(
            bool isDurable,
            uint queueSize,
            uint maxQueueSize,
            uint maxDurableQueueSize)
        {
            //reqular limit
            if (queueSize > maxQueueSize && !isDurable)
            {
                return maxQueueSize;
            }

            //durable subscription limit
            if (queueSize > maxDurableQueueSize && isDurable)
            {
                return maxDurableQueueSize;
            }

            //no revision needed as size within limits
            return queueSize;
        }

        /// <summary>
        /// Calculates the revised sampling interval of a data change monitored item.
        /// </summary>
        /// <remarks>
        /// A requested sampling interval below zero is resolved to
        /// <paramref name="defaultSamplingInterval"/>. Nodes that declare
        /// <see cref="MinimumSamplingIntervals.Continuous"/> report by exception and are
        /// therefore not bound by the server wide minimum supported sampling interval. For
        /// every other item the revised interval is raised to the larger of the minimum
        /// sampling interval declared by the node and the minimum supported sampling interval
        /// of the server. Callers pass
        /// <see cref="MinimumSamplingIntervals.Indeterminate"/> when the node does not declare
        /// a minimum sampling interval, for example when an Attribute other than Value is
        /// monitored.
        /// </remarks>
        /// <param name="requestedSamplingInterval">The sampling interval requested by the client.</param>
        /// <param name="defaultSamplingInterval">
        /// The sampling interval to fall back to when the client requests a negative value.
        /// When a monitored item is created this is the publishing interval of the
        /// subscription; when a monitored item is modified this is the sampling interval the
        /// item currently uses.
        /// </param>
        /// <param name="nodeMinimumSamplingInterval">
        /// The minimum sampling interval declared by the monitored node.
        /// </param>
        /// <param name="minSupportedSamplingInterval">
        /// The minimum sampling interval supported by the server.
        /// </param>
        /// <returns>The revised sampling interval.</returns>
        public static double CalculateRevisedSamplingInterval(
            double requestedSamplingInterval,
            double defaultSamplingInterval,
            double nodeMinimumSamplingInterval,
            double minSupportedSamplingInterval)
        {
            double samplingInterval = requestedSamplingInterval;

            if (double.IsNaN(samplingInterval) || samplingInterval < 0)
            {
                samplingInterval = defaultSamplingInterval;
            }
            if (double.IsNaN(samplingInterval) || samplingInterval < 0)
            {
                samplingInterval = 0;
            }

            // items that report by exception are not bound by a sampling interval.
            if (nodeMinimumSamplingInterval != MinimumSamplingIntervals.Continuous)
            {
                double minimumSamplingInterval = Math.Max(
                    nodeMinimumSamplingInterval,
                    minSupportedSamplingInterval);

                if (samplingInterval < minimumSamplingInterval)
                {
                    samplingInterval = minimumSamplingInterval;
                }
            }

            return Math.Min(samplingInterval, int.MaxValue);
        }

        /// <summary>
        /// Calculates the revised sampling interval of a data change monitored item that
        /// monitors an Attribute of the specified node.
        /// </summary>
        /// <remarks>
        /// The minimum sampling interval declared by a node only applies to the Value
        /// Attribute of a Variable. For every other Attribute
        /// <see cref="MinimumSamplingIntervals.Indeterminate"/> is assumed, which leaves the
        /// server wide minimum supported sampling interval as the only lower bound.
        /// </remarks>
        /// <param name="requestedSamplingInterval">The sampling interval requested by the client.</param>
        /// <param name="defaultSamplingInterval">
        /// The sampling interval to fall back to when the client requests a negative value.
        /// When a monitored item is created this is the publishing interval of the
        /// subscription; when a monitored item is modified this is the sampling interval the
        /// item currently uses.
        /// </param>
        /// <param name="node">The monitored node.</param>
        /// <param name="attributeId">The monitored Attribute.</param>
        /// <param name="minSupportedSamplingInterval">
        /// The minimum sampling interval supported by the server.
        /// </param>
        /// <returns>The revised sampling interval.</returns>
        public static double CalculateRevisedSamplingInterval(
            double requestedSamplingInterval,
            double defaultSamplingInterval,
            NodeState? node,
            uint attributeId,
            double minSupportedSamplingInterval)
        {
            double nodeMinimumSamplingInterval = MinimumSamplingIntervals.Indeterminate;

            if (attributeId == Attributes.Value && node is BaseVariableState variable)
            {
                nodeMinimumSamplingInterval = variable.MinimumSamplingInterval;
            }

            return CalculateRevisedSamplingInterval(
                requestedSamplingInterval,
                defaultSamplingInterval,
                nodeMinimumSamplingInterval,
                minSupportedSamplingInterval);
        }

        /// <summary>
        /// Calculates the publishing interval.
        /// </summary>
        protected virtual double CalculatePublishingInterval(double publishingInterval)
        {
            if (double.IsNaN(publishingInterval) || publishingInterval < m_minPublishingInterval)
            {
                publishingInterval = m_minPublishingInterval;
            }

            if (publishingInterval > m_maxPublishingInterval)
            {
                publishingInterval = m_maxPublishingInterval;
            }

            if (publishingInterval < m_publishingResolution)
            {
                publishingInterval = m_publishingResolution;
            }

            if (publishingInterval % m_publishingResolution != 0)
            {
                publishingInterval =
                    ((((int)publishingInterval) / m_publishingResolution) + 1) *
                    m_publishingResolution;
            }

            return publishingInterval;
        }

        /// <summary>
        /// Revises the publishing interval down so that three publishing intervals fit in
        /// the maximum subscription lifetime. The lifetime is at least three keep-alive
        /// intervals (Part 4 5.14.2.2) and a keep-alive interval at least one publishing
        /// interval, so a longer publishing interval would make the revised lifetime exceed
        /// the configured maximum.
        /// </summary>
        private double LimitPublishingIntervalToLifetime(
            double publishingInterval,
            bool isDurableSubscription)
        {
            double maxPublishingInterval =
                GetMaximumLifetimeMilliseconds(isDurableSubscription) / 3.0;
            if (publishingInterval <= maxPublishingInterval)
            {
                return publishingInterval;
            }

            // round down to the resolution; a configuration that leaves no valid interval
            // keeps the smallest one the other limits allow.
            double limited = Math.Floor(maxPublishingInterval / m_publishingResolution) *
                m_publishingResolution;
            return Math.Max(limited, Math.Max(m_minPublishingInterval, m_publishingResolution));
        }

        /// <summary>
        /// Calculates the keep alive count.
        /// </summary>
        protected virtual uint CalculateKeepAliveCount(
            double publishingInterval,
            uint keepAliveCount,
            bool isDurableSubscription = false)
        {
            // set default.
            if (keepAliveCount == 0)
            {
                keepAliveCount = 3;
            }

            ulong maxSubscriptionLifetime = GetMaximumLifetimeMilliseconds(isDurableSubscription);

            double keepAliveInterval = keepAliveCount * publishingInterval;

            // The lifetime is raised to at least three keep-alive intervals (Part 4
            // 5.14.2.2), so the keep-alive interval cannot be longer than a third of
            // the max subscription lifetime or the revised lifetime would exceed it.
            ulong maxKeepAliveInterval = maxSubscriptionLifetime / 3;
            if (keepAliveInterval > maxKeepAliveInterval)
            {
                keepAliveCount = Math.Max(1u, (uint)(maxKeepAliveInterval / publishingInterval));
                keepAliveInterval = keepAliveCount * publishingInterval;
            }

            // the time between publishes cannot exceed the max publishing interval.
            if (keepAliveInterval > m_maxPublishingInterval)
            {
                keepAliveCount = (uint)(m_maxPublishingInterval / publishingInterval);

                if (keepAliveCount < uint.MaxValue &&
                    m_maxPublishingInterval % publishingInterval != 0)
                {
                    keepAliveCount++;
                }
            }

            return keepAliveCount;
        }

        /// <summary>
        /// Calculates the lifetime count.
        /// </summary>
        protected virtual uint CalculateLifetimeCount(
            double publishingInterval,
            uint keepAliveCount,
            uint lifetimeCount,
            bool isDurableSubscription = false)
        {
            ulong maxSubscriptionLifetime = GetMaximumLifetimeMilliseconds(isDurableSubscription);

            double lifetimeInterval = lifetimeCount * publishingInterval;

            // lifetime cannot be longer than the max subscription lifetime: round down
            // so that the revised lifetime does not overshoot it.
            if (lifetimeInterval > maxSubscriptionLifetime)
            {
                lifetimeCount = Math.Max(1u, (uint)(maxSubscriptionLifetime / publishingInterval));
            }

            // the lifetime must be greater than the keepalive.
            if (keepAliveCount < uint.MaxValue / 3)
            {
                if (keepAliveCount * 3 > lifetimeCount)
                {
                    lifetimeCount = keepAliveCount * 3;
                }

                lifetimeInterval = lifetimeCount * publishingInterval;
            }
            else
            {
                lifetimeCount = uint.MaxValue;
                lifetimeInterval = double.MaxValue;
            }

            // apply the minimum.
            if (m_minSubscriptionLifetime > publishingInterval &&
                m_minSubscriptionLifetime > lifetimeInterval)
            {
                lifetimeCount = (uint)(m_minSubscriptionLifetime / publishingInterval);

                if (lifetimeCount < uint.MaxValue &&
                    m_minSubscriptionLifetime % publishingInterval != 0)
                {
                    lifetimeCount++;
                }
            }

            return lifetimeCount;
        }

        /// <summary>
        /// Calculates the maximum number of notifications per publish.
        /// </summary>
        protected virtual uint CalculateMaxNotificationsPerPublish(uint maxNotificationsPerPublish)
        {
            if (maxNotificationsPerPublish == 0)
            {
                return m_maxNotificationsPerPublish;
            }

            if (m_maxNotificationsPerPublish == 0 ||
                maxNotificationsPerPublish <= m_maxNotificationsPerPublish)
            {
                return maxNotificationsPerPublish;
            }

            return m_maxNotificationsPerPublish;
        }

        /// <summary>
        /// Creates a new instance of a subscription. The parameters were revised by
        /// <see cref="CalculatePublishingInterval"/>, <see cref="CalculateKeepAliveCount"/>,
        /// <see cref="CalculateLifetimeCount"/> and
        /// <see cref="CalculateMaxNotificationsPerPublish"/>.
        /// </summary>
        private Subscription CreateSubscription(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            uint lifetimeCount,
            uint keepAliveCount,
            uint maxNotificationsPerPublish,
            byte priority,
            bool publishingEnabled)
        {
            return new Subscription(
                m_server,
                context.Session,
                subscriptionId,
                publishingInterval,
                lifetimeCount,
                keepAliveCount,
                maxNotificationsPerPublish,
                priority,
                publishingEnabled,
                m_maxMessageCount)
            {
                EventQueueBudget = CreateEventQueueBudget()
            };
        }

        /// <summary>
        /// Creates the budget for the queued events of one subscription, which draws from the
        /// budget of the server except for a small guaranteed part.
        /// </summary>
        private EventQueueBudget CreateEventQueueBudget()
        {
            return new EventQueueBudget(
                m_maxEventQueueMemoryPerSubscription,
                m_eventQueueBudget,
                kGuaranteedEventQueueMemory);
        }

        /// <summary>
        /// Checks if there is a status message to return.
        /// </summary>
        private bool ReturnPendingStatusMessage(
            OperationContext context,
            out NotificationMessage message,
            out uint subscriptionId)
        {
            message = null!;
            subscriptionId = 0;

            // check for status messages.
            lock (m_statusMessagesLock)
            {
                if (m_statusMessages.TryGetValue(
                        context.SessionId,
                        out Queue<StatusMessage>? statusQueue) &&
                    statusQueue.Count > 0)
                {
                    StatusMessage status = statusQueue.Dequeue();
                    subscriptionId = status.SubscriptionId;
                    message = status.Message!;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Periodically checks if the sessions have timed out.
        /// </summary>
        private async ValueTask PublishSubscriptionsAsync(int sleepCycle, CancellationToken cancellationToken = default)
        {
            try
            {
                m_logger.SubscriptionPublishTaskTaskIdX8Started(Task.CurrentId);

                await RunAtFixedPeriodAsync(
                    m_timeProvider,
                    sleepCycle,
                    PublishTimerPass,
                    cancellationToken).ConfigureAwait(false);

                m_logger.SubscriptionPublishTaskTaskIdX8ExitedNormally(Task.CurrentId);
            }
            catch (ObjectDisposedException)
            {
                m_logger.SubscriptionPublishTaskTaskIdX8ExitedNormally2(Task.CurrentId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                m_logger.SubscriptionPublishTaskTaskIdX8ExitedNormally2(Task.CurrentId);
            }
            catch (Exception e)
            {
                m_logger.SubscriptionPublishTaskTaskIdX8ExitedUnexpectedly(e, Task.CurrentId);
            }
        }

        /// <summary>
        /// Runs a pass every <paramref name="periodMs"/> milliseconds until it returns
        /// <c>false</c>.
        /// </summary>
        /// <remarks>
        /// The passes start on a fixed cadence: the wait after a pass is what is left of the
        /// period, so the time a pass takes does not push the following passes back. A pass
        /// that overruns the period is followed by the next pass at once, and the cadence
        /// restarts from that pass; the missed periods are not caught up with extra passes.
        /// A wait that ends a full period or more after its deadline (a GC pause, a starved
        /// thread pool) restarts the cadence from the late pass in the same way.
        /// </remarks>
        internal static async ValueTask RunAtFixedPeriodAsync(
            TimeProvider timeProvider,
            int periodMs,
            Func<bool> pass,
            CancellationToken cancellationToken)
        {
            long period = Math.Max(1, periodMs);
            long nextPass = timeProvider.GetTimestampMilliseconds();

            while (true)
            {
                long start = timeProvider.GetTimestampMilliseconds();
                if (start - nextPass >= period)
                {
                    nextPass = start;
                }

                if (!pass())
                {
                    return;
                }

                nextPass += period;
                long now = timeProvider.GetTimestampMilliseconds();
                if (nextPass > now)
                {
                    await timeProvider.Delay(TimeSpan.FromMilliseconds(nextPass - now), cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nextPass = now;
                }
            }
        }

        /// <summary>
        /// Checks the publish timer of every subscription once.
        /// </summary>
        /// <returns><c>false</c> when the manager shuts down.</returns>
        private bool PublishTimerPass()
        {
            // ConcurrentDictionary enumeration is thread-safe and provides a stable
            // snapshot for the current pass without taking the manager semaphore.
            SessionPublishQueue[] queues = [.. m_publishQueues.Values];
            IReadOnlyList<ISubscriptionPublishPipeline> abandonedSubscriptions =
                CaptureAbandonedPublishTimerSnapshot();

            // check the publish timer for each subscription.
            CheckPublishTimers(
                queues,
                static queue => queue.PublishTimerExpired(),
                m_timeProvider,
                m_sequentialPublishBudget);

            ProcessAbandonedPublishTimers(abandonedSubscriptions);

            return !m_shutdownEvent.WaitOne(0);
        }

        /// <summary>
        /// Checks the publish timer of each session publish queue, on the calling thread
        /// while the pass stays within <paramref name="sequentialBudget"/> and in parallel
        /// for the queues that are left once it is used up.
        /// </summary>
        /// <remarks>
        /// The cost of a pass follows the monitored items that have data to report, not the
        /// number of sessions. A pass with little to do completes on the calling thread
        /// without waking pool threads, which costs more CPU than it saves when the pass
        /// fits easily into the publishing resolution. A pass that takes a large part of
        /// the resolution is completed across cores, so that the publish cycle keeps up.
        /// Each queue has its own lock and subscription state, so the queues are
        /// independent.
        /// </remarks>
        /// <typeparam name="T">The queue type.</typeparam>
        /// <param name="queues">The queues to check.</param>
        /// <param name="check">Checks the publish timer of one queue.</param>
        /// <param name="timeProvider">The clock that measures the pass.</param>
        /// <param name="sequentialBudget">The time, in <see cref="TimeProvider.GetTimestamp"/>
        /// ticks, after which the remaining queues are checked in parallel.</param>
        /// <returns><c>true</c> when part of the pass ran in parallel.</returns>
        internal static bool CheckPublishTimers<T>(
            T[] queues,
            Action<T> check,
            TimeProvider timeProvider,
            long sequentialBudget)
        {
            long start = timeProvider.GetTimestamp();
            int next = 0;
            while (next < queues.Length)
            {
                check(queues[next++]);
                if (next < queues.Length &&
                    timeProvider.GetTimestamp() - start > sequentialBudget)
                {
                    Parallel.For(
                        next,
                        queues.Length,
                        s_parallelPublishOptions,
                        ii => check(queues[ii]));
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Captures the abandoned subscriptions processed by one publish timer pass.
        /// </summary>
        internal IReadOnlyList<ISubscriptionPublishPipeline> CaptureAbandonedPublishTimerSnapshot()
        {
            return [.. m_abandonedSubscriptions.Values];
        }

        /// <summary>
        /// Checks the publish timer for an exact abandoned subscription snapshot.
        /// </summary>
        internal void ProcessAbandonedPublishTimers(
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
                if (!ContainsAbandonedSubscription(subscription) ||
                    subscription.PublishTimerExpired() != PublishingState.Expired ||
                    !TryClaimAbandonedSubscriptionExpiration(subscription))
                {
                    continue;
                }

                subscriptionsToDelete.Add(subscription);
                SubscriptionExpired(subscription);
                m_logger.SubscriptionAbandonedSubscriptionIdSubscriptionId(subscription.Id);
            }

            CleanupSubscriptions(subscriptionsToDelete);
        }

        /// <summary>
        /// A single thread to execute the condition refresh.
        /// </summary>
        private async Task ConditionRefreshWorkerAsync()
        {
            try
            {
                m_logger.SubscriptionConditionRefreshTaskTaskIdX8Started(Task.CurrentId);

                while (true)
                {
                    ConditionRefreshTask? conditionRefreshTask = null;
                    bool shutdownRequested = false;

                    lock (m_conditionRefreshLock)
                    {
                        if (m_conditionRefreshQueue.Count > 0)
                        {
                            conditionRefreshTask = m_conditionRefreshQueue.Dequeue();
                            m_runningConditionRefresh = conditionRefreshTask;
                        }
                        else if (m_shutdownEvent.WaitOne(0))
                        {
                            shutdownRequested = true;
                        }
                        else
                        {
                            m_conditionRefreshEvent.Reset();
                        }
                    }

                    if (shutdownRequested)
                    {
                        m_logger.SubscriptionConditionRefreshTaskTaskIdX8Exited(Task.CurrentId);
                        break;
                    }

                    if (conditionRefreshTask == null)
                    {
                        m_conditionRefreshEvent.WaitOne();
                    }
                    else
                    {
                        try
                        {
                            if (conditionRefreshTask.MonitoredItemId == 0)
                            {
                                await DoConditionRefreshAsync(conditionRefreshTask.Subscription)
                                    .ConfigureAwait(false);
                            }
                            else
                            {
                                await DoConditionRefresh2Async(
                                    conditionRefreshTask.Subscription,
                                    conditionRefreshTask.MonitoredItemId)
                                    .ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            lock (m_conditionRefreshLock)
                            {
                                m_runningConditionRefresh = null;
                            }
                        }
                    }

                    // use shutdown event to end loop
                    if (m_shutdownEvent.WaitOne(0))
                    {
                        m_logger.SubscriptionConditionRefreshTaskTaskIdX8Exited(Task.CurrentId);
                        break;
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                m_logger.SubscriptionConditionRefreshTaskTaskIdX8Exited2(Task.CurrentId);
            }
            catch (Exception e)
            {
                m_logger.SubscriptionConditionRefreshTaskTaskIdX8Exited3(e, Task.CurrentId);
            }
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
        internal void CleanupSubscriptions(IList<ISubscriptionPublishPipeline> subscriptionsToDelete)
        {
            if (subscriptionsToDelete != null && subscriptionsToDelete.Count > 0)
            {
                m_logger.ServerCountSubscriptionsScheduledForDelete(subscriptionsToDelete.Count);

                IServerInternal server = m_server;
                ILogger logger = m_logger;
                m_backgroundWork.Run(
                    nameof(CleanupSubscriptionsCoreAsync),
                    async _ => await CleanupSubscriptionsCoreAsync(
                        server, subscriptionsToDelete, logger).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Deletes any expired subscriptions.
        /// </summary>
        /// <remarks>
        /// Each deletion runs without a cancellation token and in its own try block:
        /// the expiry is already claimed, so nothing else would delete the subscription.
        /// </remarks>
        private static async ValueTask CleanupSubscriptionsCoreAsync(
            IServerInternal server,
            IList<ISubscriptionPublishPipeline> subscriptionsToDelete,
            ILogger logger)
        {
            logger.ServerCleanupSubscriptionsTaskStarted();

            foreach (ISubscriptionPublishPipeline subscription in subscriptionsToDelete)
            {
                try
                {
                    await server.DeleteSubscriptionAsync(subscription.Id, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    logger.ServerCleanupSubscriptionsTaskHaltedUnexpectedly(e);
                }
            }

            logger.ServerCleanupSubscriptionsTaskCompleted();
        }

        /// <summary>
        /// Queues a status message for a session and drops the oldest ones beyond the
        /// per-session bound.
        /// </summary>
        /// <remarks>
        /// The caller holds <c>m_statusMessagesLock</c>. Only a Publish of the session
        /// dequeues these messages, and they are queued for subscriptions the session no
        /// longer owns (transferred away or expired), which no subscription quota counts.
        /// A session that does not publish would otherwise collect them without bound.
        /// The bound is the server's subscription limit, at least
        /// <see cref="kMinStatusMessagesPerSession"/> and at most
        /// <see cref="kMaxStatusMessagesPerSession"/>.
        /// </remarks>
        private void EnqueueStatusMessage(Queue<StatusMessage> queue, StatusMessage message)
        {
            while (queue.Count >= m_maxStatusMessagesPerSession)
            {
                queue.Dequeue();
            }
            queue.Enqueue(message);
        }

        /// <summary>
        /// The fewest status messages a session keeps.
        /// </summary>
        internal const int kMinStatusMessagesPerSession = 16;

        /// <summary>
        /// The most status messages a session keeps.
        /// </summary>
        internal const int kMaxStatusMessagesPerSession = 1000;

        private class StatusMessage
        {
            public uint SubscriptionId;
            public NotificationMessage? Message;
        }

        /// <summary>
        /// The fields of the stored subscriptions and monitored items that a restore
        /// writes, captured before the restore so that an aborted restore returns the
        /// stored objects to the store as it provided them. A store may return the
        /// same objects to the retry, and the node managers skip an item that is
        /// marked restored.
        /// </summary>
        /// <remarks>
        /// Reverting the fields keeps the store contract unchanged: the restore does
        /// not need to copy objects whose concrete types and optional interfaces only
        /// the store knows.
        /// </remarks>
        private sealed class StoredRestoreState
        {
            private StoredRestoreState(
                List<StoredSubscriptionFields> subscriptions,
                List<StoredMonitoredItemFields> monitoredItems)
            {
                m_subscriptions = subscriptions;
                m_monitoredItems = monitoredItems;
            }

            public static StoredRestoreState Capture(List<IStoredSubscription> storedSubscriptions)
            {
                var subscriptions = new List<StoredSubscriptionFields>(storedSubscriptions.Count);
                var monitoredItems = new List<StoredMonitoredItemFields>();
                foreach (IStoredSubscription storedSubscription in storedSubscriptions)
                {
                    subscriptions.Add(new StoredSubscriptionFields(storedSubscription));
                    if (storedSubscription.MonitoredItems == null)
                    {
                        continue;
                    }
                    foreach (IStoredMonitoredItem storedMonitoredItem in storedSubscription.MonitoredItems)
                    {
                        monitoredItems.Add(new StoredMonitoredItemFields(storedMonitoredItem));
                    }
                }
                return new StoredRestoreState(subscriptions, monitoredItems);
            }

            /// <summary>
            /// Restores the captured fields. Queues the aborted restore read from the
            /// store and left on the stored items are released without removing their
            /// stored contents.
            /// </summary>
            public void Revert(ILogger logger)
            {
                foreach (StoredSubscriptionFields subscription in m_subscriptions)
                {
                    subscription.Revert();
                }
                foreach (StoredMonitoredItemFields monitoredItem in m_monitoredItems)
                {
                    monitoredItem.Revert(logger);
                }
            }

            private readonly List<StoredSubscriptionFields> m_subscriptions;
            private readonly List<StoredMonitoredItemFields> m_monitoredItems;
        }

        private sealed class StoredSubscriptionFields
        {
            public StoredSubscriptionFields(IStoredSubscription storedSubscription)
            {
                m_storedSubscription = storedSubscription;
                m_publishingInterval = storedSubscription.PublishingInterval;
                m_maxKeepaliveCount = storedSubscription.MaxKeepaliveCount;
                m_maxLifetimeCount = storedSubscription.MaxLifetimeCount;
                m_maxNotificationsPerPublish = storedSubscription.MaxNotificationsPerPublish;
            }

            public void Revert()
            {
                m_storedSubscription.PublishingInterval = m_publishingInterval;
                m_storedSubscription.MaxKeepaliveCount = m_maxKeepaliveCount;
                m_storedSubscription.MaxLifetimeCount = m_maxLifetimeCount;
                m_storedSubscription.MaxNotificationsPerPublish = m_maxNotificationsPerPublish;
            }

            private readonly IStoredSubscription m_storedSubscription;
            private readonly double m_publishingInterval;
            private readonly uint m_maxKeepaliveCount;
            private readonly uint m_maxLifetimeCount;
            private readonly uint m_maxNotificationsPerPublish;
        }

        private sealed class StoredMonitoredItemFields
        {
            public StoredMonitoredItemFields(IStoredMonitoredItem storedMonitoredItem)
            {
                m_storedMonitoredItem = storedMonitoredItem;
                m_isRestored = storedMonitoredItem.IsRestored;
                m_queueSize = storedMonitoredItem.QueueSize;
                m_restoredDataChangeQueue = storedMonitoredItem.RestoredDataChangeQueue;
                m_restoredEventQueue = storedMonitoredItem.RestoredEventQueue;
            }

            public void Revert(ILogger logger)
            {
                IDataChangeMonitoredItemQueue? dataChangeQueue = m_storedMonitoredItem.RestoredDataChangeQueue;
                if (dataChangeQueue != null && !ReferenceEquals(dataChangeQueue, m_restoredDataChangeQueue))
                {
                    ReleaseQueue(dataChangeQueue, m_storedMonitoredItem.Id, logger);
                }
                IEventMonitoredItemQueue? eventQueue = m_storedMonitoredItem.RestoredEventQueue;
                if (eventQueue != null && !ReferenceEquals(eventQueue, m_restoredEventQueue))
                {
                    ReleaseQueue(eventQueue, m_storedMonitoredItem.Id, logger);
                }

                m_storedMonitoredItem.IsRestored = m_isRestored;
                m_storedMonitoredItem.QueueSize = m_queueSize;
                m_storedMonitoredItem.RestoredDataChangeQueue = m_restoredDataChangeQueue;
                m_storedMonitoredItem.RestoredEventQueue = m_restoredEventQueue;
            }

            private static void ReleaseQueue(IDisposable queue, uint monitoredItemId, ILogger logger)
            {
                try
                {
                    (queue as IRestorableMonitoredItemQueue)?.AbortRestore();
                    queue.Dispose();
                }
                catch (Exception e)
                {
                    logger.ReleasingQueueOfAbortedRestoreFailed(e, monitoredItemId);
                }
            }

            private readonly IStoredMonitoredItem m_storedMonitoredItem;
            private readonly bool m_isRestored;
            private readonly uint m_queueSize;
            private readonly IDataChangeMonitoredItemQueue? m_restoredDataChangeQueue;
            private readonly IEventMonitoredItemQueue? m_restoredEventQueue;
        }

        private ConditionRefreshTask? m_runningConditionRefresh;

        /// <summary>
        /// Returns whether a ConditionRefresh or ConditionRefresh2 of the subscription is
        /// queued or running. The subscription allows one refresh at a time whatever the
        /// monitored item (Part 9 5.5.7/5.5.8 Bad_RefreshInProgress), so the check is keyed
        /// by the subscription only. Must be called under m_conditionRefreshLock.
        /// </summary>
        private bool IsConditionRefreshInProgress(uint subscriptionId)
        {
            if (m_runningConditionRefresh?.Subscription.Id == subscriptionId)
            {
                return true;
            }

            foreach (ConditionRefreshTask queued in m_conditionRefreshQueue)
            {
                if (queued.Subscription.Id == subscriptionId)
                {
                    return true;
                }
            }
            return false;
        }

        private class ConditionRefreshTask
        {
            public ConditionRefreshTask(ISubscriptionPublishPipeline subscription, uint monitoredItemId)
            {
                Subscription = subscription;
                MonitoredItemId = monitoredItemId;
            }

            public ISubscriptionPublishPipeline Subscription { get; }

            public uint MonitoredItemId { get; }

            public override bool Equals(object? obj)
            {
                return obj is ConditionRefreshTask crt &&
                    Subscription?.Id == crt.Subscription?.Id &&
                    MonitoredItemId == crt.MonitoredItemId;
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(Subscription.Id, MonitoredItemId);
            }
        }

        /// <summary>
        /// Returns the configured ordinary or durable subscription lifetime limit in milliseconds.
        /// </summary>
        private ulong GetMaximumLifetimeMilliseconds(bool isDurableSubscription)
        {
            return isDurableSubscription
                ? (ulong)m_maxDurableSubscriptionLifetimeInHours * 3_600_000
                : m_maxSubscriptionLifetime;
        }

        /// <summary>
        /// The part of the publishing resolution a publish timer pass may take on the
        /// sweep thread before the remaining queues are checked in parallel.
        /// </summary>
        private const int kSequentialPublishBudgetDivisor = 4;

        private static readonly ParallelOptions s_parallelPublishOptions = new()
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount
        };

        // Subscription manager locking (SB-4).
        //
        // m_semaphoreSlim covers the bookkeeping of m_publishQueues, m_statusMessages
        // queue creation/removal, m_abandonedSubscriptions on session close and
        // m_transfersInFlight registration. Request paths hold it only for that
        // bookkeeping and never across an await; StartupAsync and ShutdownAsync hold
        // it across the store/restore only while the publish worker is not running.
        // The publish sweep never takes it: it reads the concurrent dictionaries
        // lock-free and claims an expiry per subscription.
        //
        // Lock order: m_semaphoreSlim -> SessionPublishQueue.m_lock ->
        // Subscription.m_lock, and m_semaphoreSlim -> m_statusMessagesLock ->
        // Subscription.m_lock (SubscriptionExpired and the transferred status call
        // PublishTimeout / SubscriptionTransferred under the status lock). The queue
        // lock and the status lock are never held together, and neither is taken
        // under Subscription.m_lock. The sweep starts at the queue lock.
        //
        // Invariants:
        // - A subscription is never both expired and transferred: the expiry claim
        //   (TryClaimExpiration) and the transfer reservation (TryBeginTransfer)
        //   exclude each other under Subscription.m_lock; the expiry claim of a
        //   queued subscription is taken under the queue lock together with the
        //   removal of its exact entry, like a transfer claim.
        // - A subscription is never transferred twice concurrently: the reservation
        //   rejects a second one, and a second TransferSubscriptions of the same id
        //   waits in phase 1 until m_transfersInFlight no longer holds it.
        // - A failed transfer leaves the original owner intact: the source entry is
        //   only claimed, not dropped, until the commit, and closing either session
        //   or deleting the subscription waits for m_transfersInFlight, so the source
        //   queue and the abandoned set still exist when the claim is restored.
        private readonly SemaphoreSlim m_semaphoreSlim = new(1, 1);

        // Transfers between phase 1 (reserved) and the end of commit or rollback.
        // Added under m_semaphoreSlim; removed without it, then completed.
        private readonly ConcurrentDictionary<uint, TransferInFlight> m_transfersInFlight = new();
        private uint m_lastSubscriptionId;
        private readonly ILogger m_logger;
        private readonly IServerInternal m_server;
        private readonly TimeProvider m_timeProvider;

        /// <summary>Decorates the real subscription-publish worker task at startup.</summary>
        private readonly Func<Task, Task>? m_publishWorkerDecorator;

        private readonly double m_minPublishingInterval;
        private readonly double m_maxPublishingInterval;
        private readonly int m_publishingResolution;
        private readonly long m_sequentialPublishBudget;
        private readonly uint m_maxSubscriptionLifetime;
        private readonly uint m_maxDurableSubscriptionLifetimeInHours;
        private readonly uint m_minSubscriptionLifetime;
        private readonly uint m_maxMessageCount;
        private readonly uint m_maxNotificationsPerPublish;
        private readonly int m_maxPublishRequestCount;
        private readonly int m_maxSubscriptionCount;
        private readonly int m_maxStatusMessagesPerSession;
        private readonly int m_maxMonitoredItemCount;
        private readonly int m_maxMonitoredItemsPerSubscription;
        private readonly long m_maxEventQueueMemoryPerSubscription;
        private readonly EventQueueBudget m_eventQueueBudget;

        /// <summary>
        /// The memory for queued events that every subscription has, even when the others use
        /// up the memory of the server.
        /// </summary>
        private const long kGuaranteedEventQueueMemory = 64 * 1024;
        private readonly Lock m_monitoredItemReservationLock = new();
        private readonly HashSet<MonitoredItemReservation> m_monitoredItemReservations = [];
        private readonly bool m_durableSubscriptionsEnabled;
        private readonly ConcurrentDictionary<uint, ISubscriptionPublishPipeline> m_subscriptions;
        private readonly ConcurrentDictionary<uint, ISubscriptionPublishPipeline> m_abandonedSubscriptions;
        private readonly NodeIdDictionary<Queue<StatusMessage>> m_statusMessages;
        private readonly NodeIdDictionary<SessionPublishQueue> m_publishQueues;
        private readonly ManualResetEvent m_shutdownEvent;
        private readonly Queue<ConditionRefreshTask> m_conditionRefreshQueue;
        private readonly ManualResetEvent m_conditionRefreshEvent;
        private readonly ISubscriptionStore m_subscriptionStore;
        private Task? m_conditionRefreshWorkerTask;
        private BackgroundTaskScope m_backgroundWork;
        private bool m_backgroundWorkStopped;
        private Task? m_publishWorkerTask;
        private CancellationTokenSource? m_workerCts;

        private readonly Lock m_statusMessagesLock = new();
        private readonly Lock m_eventLock = new();
        private readonly Lock m_conditionRefreshLock = new();
        private event SubscriptionEventHandler? m_SubscriptionCreated;
        private event SubscriptionEventHandler? m_SubscriptionDeleted;

        private Task StartConditionRefreshWorker()
        {
            m_conditionRefreshEvent.Reset();
            return Task.Factory.StartNew(
                    static state => ((SubscriptionManager)state!).ConditionRefreshWorkerAsync(),
                    this,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                    TaskScheduler.Default)
                .Unwrap();
        }

        /// <summary>
        /// Starts the publish timer loop and returns a task that completes when the
        /// loop has actually exited.
        /// </summary>
        /// <remarks>
        /// The inner <c>AsTask</c> plus <c>Unwrap</c> matter: <see cref="Task.Factory"/>
        /// hands back a task that completes as soon as the loop first yields, so
        /// awaiting the raw <see cref="Task.Factory"/> result would only await the
        /// scheduling of the loop and let shutdown race ahead of it.
        /// </remarks>
        private Task StartPublishWorker(CancellationToken cancellationToken)
        {
            return Task.Factory.StartNew(
                    static state =>
                    {
                        (SubscriptionManager manager, CancellationToken ct) =
                            ((SubscriptionManager, CancellationToken))state!;
                        return manager
                            .PublishSubscriptionsAsync(manager.m_publishingResolution, ct)
                            .AsTask();
                    },
                    (this, cancellationToken),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                    TaskScheduler.Default)
                .Unwrap();
        }

        private void SignalConditionRefreshWorkerShutdown()
        {
            lock (m_conditionRefreshLock)
            {
                m_shutdownEvent.Set();
                m_conditionRefreshEvent.Set();
            }
        }
    }

    /// <summary>
    /// Source-generated log messages for SubscriptionManager.
    /// </summary>
    internal static partial class SubscriptionManagerLog
    {
        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 0, Level = LogLevel.Error,
            Message = "Subscription event handler raised an exception.")]
        public static partial void SubscriptionEventHandlerRaisedAnException(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 1, Level = LogLevel.Information,
            Message = "{Count} Subscriptions stored")]
        public static partial void CountSubscriptionsStored(this ILogger logger, int count);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 2, Level = LogLevel.Error,
            Message = "Failed to store {Count} subscriptions")]
        public static partial void FailedToStoreCountSubscriptions(this ILogger logger, Exception ex, int count);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 3, Level = LogLevel.Error,
            Message = "Failed to restore subscriptions")]
        public static partial void FailedToRestoreSubscriptions(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 4, Level = LogLevel.Error,
            Message = "Failed to restore subscritption with id {SubscriptionId}")]
        public static partial void FailedToRestoreSubscritptionWithIdSubscriptionId(
            this ILogger logger,
            Exception ex,
            uint subscriptionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 5, Level = LogLevel.Warning,
            Message = "Subscription ABANDONED, Id={SubscriptionId}.")]
        public static partial void SubscriptionABANDONEDIdSubscriptionId(this ILogger logger, uint subscriptionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 6, Level = LogLevel.Trace,
            Message = "Subscription ConditionRefresh started, Id={SubscriptionId}, SessionId={SessionId}.")]
        public static partial void SubscriptionConditionRefreshStartedIdSubscriptionId(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 7, Level = LogLevel.Error,
            Message = "Subscription - DoConditionRefresh Exited Unexpectedly")]
        public static partial void SubscriptionDoConditionRefreshExitedUnexpectedly(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 8, Level = LogLevel.Trace,
            Message = "Subscription ConditionRefresh2 started, Id={SubscriptionId}, " +
                "SessionId={SessionId}, MonitoredItemId={MonitoredItemId}.")]
        public static partial void SubscriptionConditionRefresh2StartedIdSubscriptionId(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId,
            uint monitoredItemId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 9, Level = LogLevel.Error,
            Message = "Subscription - DoConditionRefresh2 Exited Unexpectedly")]
        public static partial void SubscriptionDoConditionRefresh2ExitedUnexpectedly(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 10, Level = LogLevel.Warning,
            Message = "Subscription DELETED(ABANDONED), Id={SubscriptionId}.")]
        public static partial void SubscriptionDELETEDABANDONEDIdSubscriptionId(
            this ILogger logger,
            uint subscriptionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 11, Level = LogLevel.Error,
            Message = "Error occurred in DeleteSubscriptions, SessionId={SessionId}, " +
                "SubscriptionId={SubscriptionId}")]
        public static partial void ErrorOccurredInDeleteSubscriptions(
            this ILogger logger,
            Exception ex,
            NodeId? sessionId,
            uint subscriptionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 12, Level = LogLevel.Trace,
            Message = "Publish #{ClientHandle} ReceivedFromClient, SessionId={SessionId}")]
        public static partial void PublishClientHandleReceivedFromClient(
            this ILogger logger,
            uint clientHandle,
            NodeId? sessionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 13, Level = LogLevel.Trace,
            Message = "Publish False Alarm - Request #{ClientHandle} Requeued, " +
                "SessionId={SessionId}, SubscriptionId={SubscriptionId}.")]
        public static partial void PublishFalseAlarmRequestClientHandleRequeued(
            this ILogger logger,
            uint clientHandle,
            NodeId? sessionId,
            uint subscriptionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 14, Level = LogLevel.Error,
            Message = "Error occurred in SetPublishingMode, SessionId={SessionId}, " +
                "SubscriptionId={SubscriptionId}")]
        public static partial void ErrorOccurredInSetPublishingMode(
            this ILogger logger,
            Exception ex,
            NodeId? sessionId,
            uint subscriptionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 15, Level = LogLevel.Information,
            Message = "TransferSubscriptions to SessionId={SessionId}, Count={Count}, " +
                "sendInitialValues={SendInitialValues}")]
        public static partial void TransferSubscriptionsToSessionIdSessionIdCount(
            this ILogger logger,
            NodeId sessionId,
            int count,
            bool sendInitialValues);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 16, Level = LogLevel.Warning,
            Message = "Failed to queue Good_SubscriptionTransferred for SessionId {SessionId}, SubscriptionId " +
                "{SubscriptionId} due to an empty request queue.")]
        public static partial void FailedToQueueGoodSubscriptionTransferredForSessionId(
            this ILogger logger,
            NodeId sessionId,
            uint subscriptionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 17, Level = LogLevel.Information,
            Message = "Transferred subscription Id {SubscriptionId} to SessionId {SessionId}")]
        public static partial void TransferredSubscriptionIdSubscriptionIdToSessionId(
            this ILogger logger,
            uint subscriptionId,
            NodeId sessionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 18, Level = LogLevel.Information,
            Message = "Subscription - Publish Task {TaskId:X8} Started.")]
        public static partial void SubscriptionPublishTaskTaskIdX8Started(this ILogger logger, int? taskId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 19, Level = LogLevel.Information,
            Message = "Subscription - Abandoned Subscription Id={SubscriptionId} Delete Scheduled.")]
        public static partial void SubscriptionAbandonedSubscriptionIdSubscriptionId(
            this ILogger logger,
            uint subscriptionId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 20, Level = LogLevel.Information,
            Message = "Subscription - Publish Task {TaskId:X8} Exited Normally.")]
        public static partial void SubscriptionPublishTaskTaskIdX8ExitedNormally(this ILogger logger, int? taskId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 21, Level = LogLevel.Information,
            Message = "Subscription - Publish Task {TaskId:X8} Exited Normally (disposed during shutdown).")]
        public static partial void SubscriptionPublishTaskTaskIdX8ExitedNormally2(this ILogger logger, int? taskId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 22, Level = LogLevel.Error,
            Message = "Subscription - Publish Task {TaskId:X8} Exited Unexpectedly.")]
        public static partial void SubscriptionPublishTaskTaskIdX8ExitedUnexpectedly(
            this ILogger logger,
            Exception ex,
            int? taskId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 23, Level = LogLevel.Information,
            Message = "Subscription - ConditionRefresh Task {TaskId:X8} Started.")]
        public static partial void SubscriptionConditionRefreshTaskTaskIdX8Started(this ILogger logger, int? taskId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 24, Level = LogLevel.Information,
            Message = "Subscription - ConditionRefresh Task {TaskId:X8} Exited Normally.")]
        public static partial void SubscriptionConditionRefreshTaskTaskIdX8Exited(this ILogger logger, int? taskId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 25, Level = LogLevel.Information,
            Message = "Subscription - ConditionRefresh Task {TaskId:X8} Exited Normally (disposed during shutdown).")]
        public static partial void SubscriptionConditionRefreshTaskTaskIdX8Exited2(this ILogger logger, int? taskId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 26, Level = LogLevel.Error,
            Message = "Subscription - ConditionRefresh Task {TaskId:X8} Exited Unexpectedly.")]
        public static partial void SubscriptionConditionRefreshTaskTaskIdX8Exited3(
            this ILogger logger,
            Exception ex,
            int? taskId);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 27, Level = LogLevel.Information,
            Message = "Server - {Count} Subscriptions scheduled for delete.")]
        public static partial void ServerCountSubscriptionsScheduledForDelete(this ILogger logger, int count);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 28, Level = LogLevel.Information,
            Message = "Server - CleanupSubscriptions Task Started")]
        public static partial void ServerCleanupSubscriptionsTaskStarted(this ILogger logger);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 29, Level = LogLevel.Information,
            Message = "Server - CleanupSubscriptions Task Completed")]
        public static partial void ServerCleanupSubscriptionsTaskCompleted(this ILogger logger);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 30, Level = LogLevel.Error,
            Message = "Server - CleanupSubscriptions Task Halted Unexpectedly")]
        public static partial void ServerCleanupSubscriptionsTaskHaltedUnexpectedly(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 31, Level = LogLevel.Error,
            Message = "The subscription store reported that the durable subscriptions could not be restored " +
                "(continue on restore failure: {ContinueOnRestoreFailure})")]
        public static partial void SubscriptionStoreReportedRestoreFailure(
            this ILogger logger,
            bool continueOnRestoreFailure);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 32, Level = LogLevel.Warning,
            Message = "{FailedCount} of {StoredCount} stored durable subscriptions could not be restored and " +
                "are lost; continuing because continue on restore failure is enabled")]
        public static partial void DurableSubscriptionsLostOnRestore(
            this ILogger logger,
            int failedCount,
            int storedCount);

        [LoggerMessage(EventId = ServerEventIds.SubscriptionManager + 33, Level = LogLevel.Warning,
            Message = "Releasing the queue of monitored item {MonitoredItemId} after an aborted restore failed")]
        public static partial void ReleasingQueueOfAbortedRestoreFailed(
            this ILogger logger,
            Exception ex,
            uint monitoredItemId);
    }
}
