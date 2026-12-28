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
    /// Checks the publish timers of all subscriptions once per publishing resolution.
    /// </summary>
    /// <remarks>
    /// Locking: owns no lock and takes none before the lock of the
    /// <see cref="SessionPublishQueue"/> it checks; in particular it never takes the gate of
    /// the <see cref="SubscriptionRegistry"/>. The manager starts and stops it, never both at
    /// the same time.
    /// </remarks>
    internal sealed class SubscriptionPublishSweep : IDisposable
    {
        /// <summary>
        /// Creates the sweep.
        /// </summary>
        /// <param name="registry">The queues and abandoned subscriptions to check.</param>
        /// <param name="expiry">Ends the abandoned subscriptions that expire.</param>
        /// <param name="publishingResolution">The period of the sweep in milliseconds.</param>
        /// <param name="timeProvider">The clock.</param>
        /// <param name="workerDecorator">Decorates the worker task at startup, if set.</param>
        /// <param name="logger">The logger.</param>
        public SubscriptionPublishSweep(
            SubscriptionRegistry registry,
            SubscriptionExpiry expiry,
            int publishingResolution,
            TimeProvider timeProvider,
            Func<Task, Task>? workerDecorator,
            ILogger logger)
        {
            m_registry = registry;
            m_expiry = expiry;
            m_publishingResolution = publishingResolution;
            m_sequentialBudget = Math.Max(1, publishingResolution) * timeProvider.TimestampFrequency /
                (1000L * kSequentialPublishBudgetDivisor);
            m_timeProvider = timeProvider;
            m_workerDecorator = workerDecorator;
            m_logger = logger;
        }

        /// <summary>
        /// Gets the cancellation token of the current worker.
        /// </summary>
        /// <exception cref="InvalidOperationException">The subscription worker is not running.</exception>
        public CancellationToken WorkerCancellationToken =>
            (m_workerCts ?? throw new InvalidOperationException("The subscription worker is not running.")).Token;

        /// <summary>
        /// Starts the worker.
        /// </summary>
        public void Start()
        {
            m_stopRequested = false;

            // Recreated on every startup: a token source cannot be reset once a stop has
            // cancelled it, and the manager supports restart.
            m_workerCts?.Dispose();
            m_workerCts = new CancellationTokenSource();

            Task worker = StartWorker(m_workerCts.Token);
            m_workerTask = m_workerDecorator is { } decorate ? decorate(worker) : worker;
        }

        /// <summary>
        /// Asks the worker to exit after the pass it is running.
        /// </summary>
        public void RequestStop()
        {
            m_stopRequested = true;
            m_workerCts?.Cancel();
        }

        /// <summary>
        /// Waits until the worker has exited. Call <see cref="RequestStop"/> first.
        /// </summary>
        public async Task WaitStoppedAsync()
        {
            Task? task = m_workerTask;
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
                m_workerTask = null;
            }
        }

        /// <summary>
        /// Releases the token source of a stopped worker. <see cref="Start"/> creates a new one.
        /// </summary>
        public void Dispose()
        {
            m_workerCts?.Dispose();
            m_workerCts = null;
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
        private Task StartWorker(CancellationToken cancellationToken)
        {
            return Task.Factory.StartNew(
                    static state =>
                    {
                        (SubscriptionPublishSweep sweep, CancellationToken ct) =
                            ((SubscriptionPublishSweep, CancellationToken))state!;
                        return sweep.RunAsync(ct).AsTask();
                    },
                    (this, cancellationToken),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                    TaskScheduler.Default)
                .Unwrap();
        }

        /// <summary>
        /// Runs a pass every publishing resolution until the worker is stopped.
        /// </summary>
        private async ValueTask RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                m_logger.SubscriptionPublishTaskTaskIdX8Started(Task.CurrentId);

                await RunAtFixedPeriodAsync(
                    m_timeProvider,
                    m_publishingResolution,
                    RunPass,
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
        private bool RunPass()
        {
            // ConcurrentDictionary enumeration is thread-safe and provides a stable
            // snapshot for the current pass without taking the registry gate.
            SessionPublishQueue[] queues = [.. m_registry.PublishQueues];
            IReadOnlyList<ISubscriptionPublishPipeline> abandonedSubscriptions =
                m_expiry.CaptureAbandonedPublishTimerSnapshot();

            // check the publish timer for each subscription.
            CheckPublishTimers(
                queues,
                static queue => queue.PublishTimerExpired(),
                m_timeProvider,
                m_sequentialBudget);

            m_expiry.ProcessAbandonedPublishTimers(abandonedSubscriptions);

            return !m_stopRequested;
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
        /// The part of the publishing resolution a publish timer pass may take on the
        /// sweep thread before the remaining queues are checked in parallel.
        /// </summary>
        private const int kSequentialPublishBudgetDivisor = 4;

        private static readonly ParallelOptions s_parallelPublishOptions = new()
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount
        };

        private readonly SubscriptionRegistry m_registry;
        private readonly SubscriptionExpiry m_expiry;
        private readonly int m_publishingResolution;
        private readonly long m_sequentialBudget;
        private readonly TimeProvider m_timeProvider;
        private readonly Func<Task, Task>? m_workerDecorator;
        private readonly ILogger m_logger;
        private CancellationTokenSource? m_workerCts;
        private Task? m_workerTask;
        private volatile bool m_stopRequested = true;
    }
}
