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
    /// Runs the ConditionRefresh and ConditionRefresh2 requests of all subscriptions, one
    /// after the other, on a dedicated worker.
    /// </summary>
    /// <remarks>
    /// Locking: <c>m_lock</c> guards the queue, the running refresh and the stop flag. It is
    /// a leaf: nothing is called under it, and a refresh runs without it.
    /// </remarks>
    internal sealed class ConditionRefreshWorker : IDisposable
    {
        /// <summary>
        /// Creates the worker. It accepts requests at once and runs them after
        /// <see cref="Start"/>.
        /// </summary>
        /// <param name="logger">The logger.</param>
        public ConditionRefreshWorker(ILogger logger)
        {
            m_logger = logger;
        }

        /// <summary>
        /// Starts the worker.
        /// </summary>
        public void Start()
        {
            lock (m_lock)
            {
                m_stopRequested = false;
                m_signal.Reset();
            }

            m_task = Task.Factory.StartNew(
                    static state => ((ConditionRefreshWorker)state!).RunAsync(),
                    this,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                    TaskScheduler.Default)
                .Unwrap();
        }

        /// <summary>
        /// Asks the worker to exit after the refresh it is running.
        /// </summary>
        public void RequestStop()
        {
            lock (m_lock)
            {
                m_stopRequested = true;
                m_signal.Set();
            }
        }

        /// <summary>
        /// Waits until the worker has exited. Call <see cref="RequestStop"/> first.
        /// </summary>
        public async Task WaitStoppedAsync()
        {
            Task? task = m_task;
            if (task == null)
            {
                return;
            }

            try
            {
                await task.ConfigureAwait(false);
            }
            finally
            {
                m_task = null;
            }
        }

        /// <summary>
        /// Queues a refresh of all the event monitored items of a subscription, or of one of
        /// them.
        /// </summary>
        /// <param name="subscription">The subscription to refresh.</param>
        /// <param name="monitoredItemId">The monitored item to refresh, or 0 for all.</param>
        /// <exception cref="ServiceResultException"><see cref="StatusCodes.BadRefreshInProgress"/>
        /// when a refresh of the subscription is queued or running.</exception>
        public void Enqueue(ISubscriptionPublishPipeline subscription, uint monitoredItemId)
        {
            lock (m_lock)
            {
                // a refresh taken off the queue is still in progress until it completes,
                // including the window before the subscription queues its RefreshStartEvent.
                if (IsRefreshInProgressNoLock(subscription.Id))
                {
                    throw new ServiceResultException(StatusCodes.BadRefreshInProgress);
                }

                m_queue.Enqueue(new RefreshRequest(subscription, monitoredItemId));
                m_signal.Set();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_signal.Dispose();
        }

        /// <summary>
        /// Returns whether a ConditionRefresh or ConditionRefresh2 of the subscription is
        /// queued or running. The subscription allows one refresh at a time whatever the
        /// monitored item (Part 9 5.5.7/5.5.8 Bad_RefreshInProgress), so the check is keyed
        /// by the subscription only.
        /// </summary>
        private bool IsRefreshInProgressNoLock(uint subscriptionId)
        {
            if (m_running?.Subscription.Id == subscriptionId)
            {
                return true;
            }

            foreach (RefreshRequest queued in m_queue)
            {
                if (queued.Subscription.Id == subscriptionId)
                {
                    return true;
                }
            }
            return false;
        }

        private async Task RunAsync()
        {
            try
            {
                m_logger.SubscriptionConditionRefreshTaskTaskIdX8Started(Task.CurrentId);

                while (true)
                {
                    RefreshRequest? request = null;

                    lock (m_lock)
                    {
                        if (m_queue.Count > 0)
                        {
                            request = m_queue.Dequeue();
                            m_running = request;
                        }
                        else if (!m_stopRequested)
                        {
                            m_signal.Reset();
                        }
                    }

                    if (request != null)
                    {
                        try
                        {
                            await RefreshAsync(request).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (m_lock)
                            {
                                m_running = null;
                            }
                        }
                    }
                    else
                    {
                        // stays set once a stop was requested.
                        m_signal.WaitOne();
                    }

                    // a stop leaves the requests that are still queued.
                    if (m_stopRequested)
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

        private async ValueTask RefreshAsync(RefreshRequest request)
        {
            ISubscriptionPublishPipeline subscription = request.Subscription;
            if (request.MonitoredItemId == 0)
            {
                try
                {
                    m_logger.SubscriptionConditionRefreshStartedIdSubscriptionId(
                        subscription.Id,
                        subscription.SessionId);
                    await subscription.ConditionRefreshAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    m_logger.SubscriptionDoConditionRefreshExitedUnexpectedly(e);
                }
                return;
            }

            try
            {
                m_logger.SubscriptionConditionRefresh2StartedIdSubscriptionId(
                    subscription.Id,
                    subscription.SessionId,
                    request.MonitoredItemId);
                await subscription.ConditionRefresh2Async(request.MonitoredItemId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                m_logger.SubscriptionDoConditionRefresh2ExitedUnexpectedly(e);
            }
        }

        private sealed record RefreshRequest(ISubscriptionPublishPipeline Subscription, uint MonitoredItemId);

        private readonly ILogger m_logger;
        private readonly Lock m_lock = new();
        private readonly Queue<RefreshRequest> m_queue = new();
        private readonly ManualResetEvent m_signal = new(false);
        private RefreshRequest? m_running;
        private Task? m_task;

        /// <summary>
        /// written under m_lock, read without it by the worker.
        /// </summary>
        private volatile bool m_stopRequested = true;
    }
}
