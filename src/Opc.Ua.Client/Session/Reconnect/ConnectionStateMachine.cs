// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Callback used to execute a state-machine operation.
    /// </summary>
    internal delegate Task<ServiceResult> ConnectionStateOperation(CancellationToken ct);

    /// <summary>
    /// Callback used to execute a state-machine operation with a retry budget.
    /// </summary>
    internal delegate Task<ServiceResult> ConnectionStateBudgetOperation(IRetryBudget budget, CancellationToken ct);

    /// <summary>
    /// Callback used to close the current session.
    /// </summary>
    internal delegate Task ConnectionStateCloseOperation(CancellationToken ct);

    /// <summary>
    /// Manages the connection lifecycle state machine for ManagedSession.
    /// Runs a background worker that handles connect, reconnect, and
    /// failover based on the configured reconnect policy.
    /// </summary>
    internal sealed class ConnectionStateMachine : IAsyncDisposable
    {
        private volatile ConnectionState m_state = ConnectionState.Disconnected;
        private readonly IReconnectPolicy m_reconnectPolicy;
        private readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;
        private readonly TimeSpan m_maxTotalReconnectTime;
        private readonly CancellationTokenSource m_cts = new();

        /// <summary>
        /// Cancelled by <see cref="RequestClose"/> so that the connect,
        /// reconnect or failover attempt in flight is abandoned right away.
        /// Without it a close would have to wait out the current attempt,
        /// which runs to the endpoint's operation timeout against a peer that
        /// accepts the connection but never answers.
        /// </summary>
        private readonly CancellationTokenSource m_closeRequested = new();
        private readonly AsyncAutoResetEvent m_trigger = new(false);
        private readonly AsyncManualResetEvent m_closed = new(false);

        /// <summary>
        /// Set to an active scope while the worker runs one state step and
        /// everything it calls, notably the synchronously raised
        /// <see cref="StateChanged"/> handlers. Work spawned during the step
        /// (keep-alive, publish and identity loops, timers) captures the scope
        /// with the execution context, so it is deactivated once the step ends:
        /// otherwise that long-lived work would pass as the worker for the life
        /// of the session.
        /// </summary>
        private readonly AsyncLocal<WorkerScope?> m_inWorkerFlow = new();

        /// <summary>
        /// Marks one worker step, see <see cref="m_inWorkerFlow"/>.
        /// </summary>
        private sealed class WorkerScope
        {
            public volatile bool Active = true;
        }

        /// <summary>
        /// Set once the current connect cycle has settled, i.e. the machine
        /// either reached <see cref="ConnectionState.Connected"/> or gave up
        /// (<see cref="ConnectionState.Disconnected"/> after a failed failover,
        /// or <see cref="ConnectionState.Closed"/>). Which of the two it was is
        /// read from <see cref="State"/>, so that
        /// <see cref="WaitForConnectedAsync"/> reports a terminal failure
        /// instead of waiting for a state that can no longer be reached.
        /// </summary>
        private readonly AsyncManualResetEvent m_settled = new(false);
        private readonly AsyncManualResetEvent m_servicesReady = new(false);
        private bool m_servicesAvailable;
        private readonly Lock m_lock = new();
        private ServiceResult? m_lastError;
        private IRetryBudget? m_reconnectBudget;
        private Task? m_worker;
        private int m_disposed;
        private bool m_hasConnected;
        private readonly ITimer m_recoveryTimer;
        private DateTime? m_recoveryNotBefore;
        private ConnectionStateBudgetOperation? m_requestedReconnect;
        private ConnectionStateBudgetOperation? m_requestedFailover;
        private TaskCompletionSource<ServiceResult>? m_requestedFailoverOutcome;
        private TaskCompletionSource<bool>? m_requestedReconnectSuperseded;
        private bool m_failoverInterruptedReconnect;

        /// <summary>
        /// Cancels the reconnect cycle in flight, so that a requested failover
        /// does not wait for its backoff or attempt. Null outside a cycle.
        /// </summary>
#pragma warning disable CA2213 // owned and disposed by the reconnect cycle that publishes it
        private CancellationTokenSource? m_reconnectCycle;
#pragma warning restore CA2213
        private readonly Queue<ConnectionStateChangedEventArgs> m_stateChanges = new();
        private bool m_dispatchingStateChanges;

        /// <summary>
        /// Delegate invoked to perform the actual session connect.
        /// Returns a <see cref="ServiceResult"/> indicating success or
        /// failure.
        /// </summary>
        internal ConnectionStateOperation? ConnectAsync { get; set; }

        /// <summary>
        /// Delegate invoked to perform a session reconnect (reactivate).
        /// Returns a <see cref="ServiceResult"/> indicating success or
        /// failure.
        /// </summary>
        internal ConnectionStateOperation? ReconnectAsync { get; set; }

        /// <summary>
        /// Delegate invoked to perform a session reconnect with a shared
        /// retry budget.
        /// </summary>
        internal ConnectionStateBudgetOperation? ReconnectWithBudgetAsync { get; set; }

        /// <summary>
        /// Delegate invoked to attempt failover to a redundant server.
        /// Returns a <see cref="ServiceResult"/> indicating success or
        /// failure.
        /// </summary>
        internal ConnectionStateOperation? FailoverAsync { get; set; }

        /// <summary>
        /// Delegate invoked to attempt failover with a shared retry budget.
        /// </summary>
        internal ConnectionStateBudgetOperation? FailoverWithBudgetAsync { get; set; }

        /// <summary>
        /// Restores callback-dependent state after a successful handshake has made ordinary services available.
        /// </summary>
        internal ConnectionStateOperation? CompleteRecoveryAsync { get; set; }

        /// <summary>
        /// Delegate invoked to close the session cleanly.
        /// </summary>
        internal ConnectionStateCloseOperation? CloseSessionAsync { get; set; }

        /// <summary>
        /// Initializes a new instance of the
        /// <see cref="ConnectionStateMachine"/> class.
        /// </summary>
        /// <param name="reconnectPolicy">The reconnect policy that
        /// controls backoff and retry limits.</param>
        /// <param name="logger">Logger instance.</param>
        /// <param name="maxTotalReconnectTime">Maximum total elapsed
        /// time for one reconnect cycle.</param>
        /// <param name="timeProvider">Optional <see cref="TimeProvider"/>
        /// used for reconnect delay timing. Defaults to
        /// <see cref="TimeProvider.System"/> when <c>null</c>.</param>
        public ConnectionStateMachine(
            IReconnectPolicy reconnectPolicy,
            ILogger logger,
            TimeSpan? maxTotalReconnectTime = null,
            TimeProvider? timeProvider = null)
        {
            m_reconnectPolicy = reconnectPolicy
                ?? throw new ArgumentNullException(nameof(reconnectPolicy));
            m_logger = logger
                ?? throw new ArgumentNullException(nameof(logger));
            m_timeProvider = timeProvider ?? TimeProvider.System;
            m_maxTotalReconnectTime = NormalizeMaxTotalReconnectTime(maxTotalReconnectTime);
            m_recoveryTimer = m_timeProvider.CreateTimer(
                static state => ((ConnectionStateMachine)state!).TriggerReconnect(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// Validates the reconnect budget up front so an invalid value fails at
        /// construction instead of crashing the worker on the first reconnect.
        /// Zero means unlimited, consistent with <see cref="ReconnectPolicy.MaxRetries"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        private static TimeSpan NormalizeMaxTotalReconnectTime(TimeSpan? maxTotalReconnectTime)
        {
            TimeSpan value = maxTotalReconnectTime ?? ReconnectPolicy.DefaultMaxTotalReconnectTime;
            if (value == TimeSpan.Zero)
            {
                return Timeout.InfiniteTimeSpan;
            }
            if (value < TimeSpan.Zero && value != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxTotalReconnectTime),
                    value,
                    "The maximum total reconnect time must be positive, zero or infinite.");
            }
            return value;
        }

        /// <summary>
        /// How long <see cref="DisposeAsync"/> waits for the clean session
        /// close to complete before it cancels the worker. Set to
        /// <see cref="TimeSpan.Zero"/> to tear down immediately.
        /// </summary>
        public TimeSpan CloseGracePeriod { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Current connection state.
        /// </summary>
        public ConnectionState State => m_state;

        /// <summary>
        /// Whether the session is connected.
        /// </summary>
        public bool IsConnected => m_state == ConnectionState.Connected;

        /// <summary>
        /// Whether the caller is executing from the state-machine worker.
        /// </summary>
        internal bool IsWorkerFlow => m_inWorkerFlow.Value is { Active: true };

        /// <summary>
        /// Whether the last accepted <see cref="RequestFailover"/> replaced a reconnect
        /// instead of leaving a connected session. Recorded together with the acceptance,
        /// so the failover operation does not depend on a state read before the request.
        /// </summary>
        internal bool FailoverInterruptedReconnect => Volatile.Read(ref m_failoverInterruptedReconnect);

        /// <summary>
        /// Whether service calls may proceed now, the condition
        /// <see cref="WaitForServiceAvailabilityAsync"/> waits for.
        /// </summary>
        internal bool AreServicesAvailable => Volatile.Read(ref m_servicesAvailable);

        /// <summary>
        /// Event raised when the state changes.
        /// </summary>
        public event EventHandler<ConnectionStateChangedEventArgs>?
            StateChanged;

        /// <summary>
        /// Wait until connected or cancelled. Throws when the machine gives up
        /// on the connection instead of waiting for a state that can no longer
        /// be reached.
        /// </summary>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>A task that completes when connected.</returns>
        /// <exception cref="ServiceResultException">
        /// The connection attempt terminally failed: the reconnect policy and
        /// failover are exhausted, or the session was closed while waiting. The
        /// result carries the error of the last failed attempt.
        /// </exception>
        public async ValueTask WaitForConnectedAsync(CancellationToken ct)
        {
            await m_settled.WaitAsync(ct).ConfigureAwait(false);

            if (IsConnected)
            {
                return;
            }

            // Published by the Set() on m_settled that released the wait above.
            throw new ServiceResultException(
                m_lastError ??
                new ServiceResult(
                    StatusCodes.BadNotConnected,
                    new LocalizedText("The managed session could not be connected.")));
        }

        /// <summary>
        /// Waits for an activated session, including the callback-dependent phase before recovery settles.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal async ValueTask WaitForServiceAvailabilityAsync(CancellationToken ct)
        {
            while (true)
            {
                await m_servicesReady.WaitAsync(ct).ConfigureAwait(false);
                lock (m_lock)
                {
                    if (m_servicesAvailable)
                    {
                        return;
                    }
                    if (m_state is ConnectionState.Disconnected or ConnectionState.Closing or ConnectionState.Closed)
                    {
                        throw new ServiceResultException(m_lastError ?? new ServiceResult(StatusCodes.BadNotConnected));
                    }
                }
            }
        }

        /// <summary>
        /// Wait until closed or cancelled.
        /// </summary>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>A task that completes when closed.</returns>
        public ValueTask WaitForClosedAsync(CancellationToken ct)
        {
            if (m_closed.IsSet)
            {
                return default;
            }

            return new ValueTask(m_closed.WaitAsync(ct));
        }

        /// <summary>
        /// Start the background worker loop.
        /// </summary>
        public void Start()
        {
            lock (m_lock)
            {
                if (m_worker != null)
                {
                    return;
                }

                m_worker = Task.Run(
                    () => WorkerLoopAsync(m_cts.Token));
            }
        }

        /// <summary>
        /// Trigger a state re-evaluation (e.g., keep-alive failed).
        /// Transitions to <see cref="ConnectionState.Reconnecting"/> if the
        /// session is connected or if a prior reconnect cycle was exhausted.
        /// </summary>
        public void TriggerReconnect(ChannelStateChange? underlyingChannelState = null)
        {
            RequestReconnect(underlyingChannelState: underlyingChannelState);
        }

        internal bool RequestReconnect(
            ConnectionStateBudgetOperation? operation = null,
            ChannelStateChange? underlyingChannelState = null,
            TaskCompletionSource<bool>? superseded = null)
        {
            lock (m_lock)
            {
                if (m_worker == null ||
                    m_disposed != 0 ||
                    (m_state == ConnectionState.Disconnected && !m_hasConnected))
                {
                    return false;
                }
                if (m_state is not ConnectionState.Connected and not ConnectionState.Disconnected)
                {
                    return operation == null &&
                        (m_state is ConnectionState.Reconnecting or ConnectionState.Failover);
                }

                m_recoveryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (m_state == ConnectionState.Disconnected)
                {
                    if (RecoveryDeferredLocked())
                    {
                        ScheduleRecoveryLocked();
                        return false;
                    }
                    m_recoveryNotBefore = null;
                    m_reconnectPolicy.Reset();
                }
                m_requestedReconnect = operation;
                m_requestedReconnectSuperseded = superseded;
                m_lastError = null;
                ClearReconnectBudget();
                m_settled.Reset();
                TransitionTo(
                    ConnectionState.Reconnecting,
                    error: underlyingChannelState?.Error,
                    reconnectAttempt: 0,
                    underlyingChannelState);
            }

            m_trigger.Set();
            DispatchStateChanges();
            return true;
        }

        /// <summary>
        /// Withholds services and defers the next recovery cycle until a maintenance deadline.
        /// </summary>
        internal bool SuspendRecoveryUntil(DateTime retryAfter, ServiceResult error)
        {
            lock (m_lock)
            {
                if (m_requestedFailover != null)
                {
                    // The requested failover supersedes the attempt that asks for the suspension.
                    return false;
                }
                if (m_state != ConnectionState.Connected &&
                    (!IsWorkerFlow ||
                        m_state is not (ConnectionState.Connecting or
                            ConnectionState.Reconnecting or ConnectionState.Failover)))
                {
                    return false;
                }

                m_recoveryNotBefore = retryAfter;
                m_lastError = error;
                TransitionToDisconnectedLocked(error);
            }
            DispatchStateChanges();
            return true;
        }

        /// <summary>
        /// Starts a failover of the established session that runs
        /// <paramref name="operation"/> in the <see cref="ConnectionState.Failover"/>
        /// state. With <paramref name="interruptReconnect"/> it also abandons a
        /// reconnect cycle in progress. When the operation fails the machine transitions to
        /// <see cref="ConnectionState.Reconnecting"/>, so the reconnect policy
        /// restores the session.
        /// </summary>
        /// <param name="operation">The failover operation.</param>
        /// <param name="outcome">
        /// Completed with the result of the failover including the subscription
        /// recovery that follows <paramref name="operation"/>, or cancelled when
        /// the failover does not run to completion.
        /// </param>
        /// <param name="interruptReconnect">
        /// Whether the failover may start while an established session is reconnecting.
        /// </param>
        /// <returns>
        /// <see langword="false"/> when the session is in a state that does not allow the failover.
        /// </returns>
        internal bool RequestFailover(
            ConnectionStateBudgetOperation operation,
            TaskCompletionSource<ServiceResult>? outcome = null,
            bool interruptReconnect = false)
        {
            CancellationTokenSource? reconnectCycle;
            lock (m_lock)
            {
                if (!CanFailOverLocked(interruptReconnect))
                {
                    return false;
                }

                reconnectCycle = m_reconnectCycle;
                bool interruptedReconnect = m_state == ConnectionState.Reconnecting;
                Volatile.Write(ref m_failoverInterruptedReconnect, interruptedReconnect);
                if (interruptedReconnect)
                {
                    m_requestedReconnectSuperseded?.TrySetResult(true);
                }
                m_requestedReconnectSuperseded = null;
                m_requestedReconnect = null;
                m_requestedFailover = operation;
                m_requestedFailoverOutcome = outcome;
                m_lastError = null;
                ClearReconnectBudget();
                m_settled.Reset();
                TransitionTo(
                    ConnectionState.Failover,
                    error: null,
                    reconnectAttempt: 0);
            }

            // Outside the lock: the cancelled attempt can unwind on this stack.
            CancelIgnoringDisposed(reconnectCycle);

            m_trigger.Set();
            DispatchStateChanges();
            return true;
        }

        /// <summary>
        /// Whether <see cref="RequestFailover"/> would accept a failover that may interrupt a
        /// reconnect. A session that is reconnecting because its first connect failed has
        /// nothing to fail over.
        /// </summary>
        internal bool CanInterruptForFailover
        {
            get
            {
                lock (m_lock)
                {
                    return CanFailOverLocked(interruptReconnect: true);
                }
            }
        }

        private bool CanFailOverLocked(bool interruptReconnect)
        {
            return m_worker != null &&
                m_disposed == 0 &&
                (m_state == ConnectionState.Connected ||
                    (interruptReconnect && m_hasConnected && m_state == ConnectionState.Reconnecting));
        }

        /// <summary>
        /// Request closing the session.
        /// </summary>
        public void RequestClose()
        {
            lock (m_lock)
            {
                if (m_state is not ConnectionState.Closed
                    and not ConnectionState.Closing)
                {
                    m_recoveryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    m_requestedReconnect = null;
                    m_requestedFailover = null;
                    m_requestedFailoverOutcome?.TrySetCanceled();
                    m_requestedFailoverOutcome = null;
                    TransitionTo(
                        ConnectionState.Closing,
                        error: null,
                        reconnectAttempt: 0);

                    // Closing abandons any pending connect: release the waiters so
                    // they observe the failure instead of blocking forever.
                    m_settled.Set();
                }
            }

            // Abandon the attempt in flight so the worker observes the Closing
            // state now instead of after the current operation timed out.
            CancelIgnoringDisposed(m_closeRequested);

            m_trigger.Set();
            DispatchStateChanges();
        }

        /// <summary>
        /// Request initial connection. Transitions from
        /// <see cref="ConnectionState.Disconnected"/> to
        /// <see cref="ConnectionState.Connecting"/> and wakes the
        /// worker.
        /// </summary>
        public void RequestConnect()
        {
            lock (m_lock)
            {
                if (m_state != ConnectionState.Disconnected || RecoveryDeferredLocked())
                {
                    return;
                }

                TransitionTo(
                    ConnectionState.Connecting,
                    error: null,
                    reconnectAttempt: 0);
                m_lastError = null;
                m_settled.Reset();
            }

            m_trigger.Set();
            DispatchStateChanges();
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref m_disposed, 1) != 0)
            {
                return;
            }

            RequestClose();
            m_trigger.Set();

            if (IsWorkerFlow)
            {
                // Disposed from a StateChanged handler (or work it spawned):
                // the worker is the caller, so waiting for the close or for
                // the worker would wait for this very call to return. Abort
                // the worker and return; once the handler returns it winds
                // down and its finally releases the waiters. The two token
                // sources hold no timer or wait handle, so on this path
                // they are simply left to the GC rather than disposed out from
                // under the exiting worker.
                m_recoveryTimer.Dispose();
                await m_cts.CancelAsync().ConfigureAwait(false);
                m_trigger.Set();
                GC.SuppressFinalize(this);
                return;
            }

            // Give the worker a bounded chance to run the clean close (which
            // sends CloseSession on the wire) before the token that aborts it
            // is cancelled. Without this the close is almost always torn down
            // before it ever reaches the channel.
            if (m_worker != null && CloseGracePeriod > TimeSpan.Zero)
            {
                using CancellationTokenSource grace = m_timeProvider
                    .CreateCancellationTokenSource(CloseGracePeriod);
                try
                {
                    await m_closed.WaitAsync(grace.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    m_logger.ConnectionStateMachineErrorDuringSessionClose(
                        new TimeoutException(
                            "Timed out waiting for the session close to complete."));
                }
            }

            await m_cts.CancelAsync().ConfigureAwait(false);
            m_trigger.Set();

            if (m_worker != null)
            {
                try
                {
                    await m_worker.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown.
                }
            }

            CompleteDispose();
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Final teardown once the worker can no longer touch the token
        /// sources.
        /// </summary>
        private void CompleteDispose()
        {
            m_recoveryTimer.Dispose();
            m_cts.Dispose();
            m_closeRequested.Dispose();

            // Nothing can drive the machine any more: release the waiters so a
            // close or connect wait does not outlive the machine.
            m_settled.Set();
            m_closed.Set();
        }

        /// <summary>
        /// Signals the operation in flight to stop. Best effort: the source may
        /// already be disposed because the operation or the machine ended.
        /// </summary>
        private static void CancelIgnoringDisposed(CancellationTokenSource? source)
        {
            try
            {
                source?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Nothing is in flight any more.
            }
        }

        /// <summary>
        /// Creates a token source that is cancelled when the worker shuts down
        /// or when a close is requested.
        /// </summary>
        private CancellationTokenSource CreateCloseAwareTokenSource(CancellationToken ct)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(
                ct, m_closeRequested.Token);
        }

        /// <summary>
        /// The main background worker loop that drives state
        /// transitions.
        /// </summary>
        private async Task WorkerLoopAsync(CancellationToken ct)
        {
            m_logger.ConnectionStateMachineWorkerStarted();

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await m_trigger.WaitAsync(ct).ConfigureAwait(false);

                    ConnectionState current;
                    lock (m_lock)
                    {
                        current = m_state;
                    }

                    // Flows into every StateChanged handler the step raises, so
                    // DisposeAsync can tell when it is being called by its own
                    // worker. Deactivated when the step ends, see m_inWorkerFlow.
                    var scope = new WorkerScope();
                    m_inWorkerFlow.Value = scope;
                    try
                    {
                        switch (current)
                        {
                            case ConnectionState.Connecting:
                                await HandleConnectingAsync(ct).ConfigureAwait(false);
                                break;
                            case ConnectionState.Reconnecting:
                                await HandleReconnectingAsync(ct).ConfigureAwait(false);
                                break;
                            case ConnectionState.Failover:
                                await HandleFailoverAsync(ct).ConfigureAwait(false);
                                break;
                            case ConnectionState.Closing:
                                await HandleClosingAsync(ct).ConfigureAwait(false);
                                return;
                        }
                    }
                    finally
                    {
                        scope.Active = false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
            finally
            {
                // Ensure final state is Closed if not already.
                lock (m_lock)
                {
                    if (m_state != ConnectionState.Closed)
                    {
                        TransitionTo(
                            ConnectionState.Closed,
                            error: null,
                            reconnectAttempt: 0);
                    }

                    // The worker is gone, so no other code can release the
                    // waiters: a close or connect wait must not outlive it.
                    m_settled.Set();
                    m_closed.Set();
                }

                // The final Closed notification is raised by the worker as well.
                var finalScope = new WorkerScope();
                m_inWorkerFlow.Value = finalScope;
                try
                {
                    DispatchStateChanges();
                }
                finally
                {
                    finalScope.Active = false;
                }
                m_logger.ConnectionStateMachineWorkerExiting();
            }
        }

        /// <summary>
        /// Handle the Connecting state: attempt initial connection.
        /// </summary>
        private async Task HandleConnectingAsync(CancellationToken ct)
        {
            m_logger.ConnectionStateMachineAttemptingInitialConnection();

            ServiceResult result;
            using (CancellationTokenSource closeAware = CreateCloseAwareTokenSource(ct))
            {
                try
                {
                    result = await InvokeConnectAsync(closeAware.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A close was requested while connecting: return so the
                    // worker loop handles the Closing state right away.
                    return;
                }
            }

            lock (m_lock)
            {
                if (m_state != ConnectionState.Connecting)
                {
                    return;
                }

                if (ServiceResult.IsGood(result))
                {
                    m_reconnectPolicy.Reset();
                    TransitionTo(
                        ConnectionState.Connected,
                        error: null,
                        reconnectAttempt: 0);
                    m_settled.Set();
                }
                else
                {
                    // Remember why the connect failed so a later terminal
                    // give-up reports it rather than the generic failover result.
                    m_lastError = result;
                    TransitionTo(
                        ConnectionState.Reconnecting,
                        error: result,
                        reconnectAttempt: 0);
                    m_trigger.Set();
                }
            }
            DispatchStateChanges();
        }

        /// <summary>
        /// Handle the Reconnecting state: use the reconnect policy
        /// for backoff and retry.
        /// </summary>
        private async Task HandleReconnectingAsync(CancellationToken ct)
        {
            m_settled.Reset();
            IRetryBudget budget = GetOrCreateReconnectBudget();

            // A close or a requested failover must not wait for the attempt in
            // flight: against a peer that accepts the connection but never answers
            // the attempt only ends when the endpoint's operation timeout expires.
            using CancellationTokenSource cycle = CreateCloseAwareTokenSource(ct);
            CancellationToken attemptCt = cycle.Token;

            StatusCode lastStatus;
            string? lastAdditionalInfo;
            string? lastMessage;
            lock (m_lock)
            {
                if (m_state != ConnectionState.Reconnecting)
                {
                    // Superseded before the cycle started; the worker was triggered again.
                    return;
                }
                m_reconnectCycle = cycle;
                lastStatus = m_lastError?.StatusCode ?? StatusCodes.Good;
                lastAdditionalInfo = m_lastError?.AdditionalInfo;
                lastMessage = m_lastError?.LocalizedText.Text;
            }
            try
            {
                for (int attempt = 0; !attemptCt.IsCancellationRequested; attempt++)
                {
                    TimeSpan? delay = GetAdaptiveDelay(
                        attempt, lastStatus, lastAdditionalInfo, lastMessage, attemptCt);

                    if (delay == null)
                    {
                        TransitionToFailover(attempt, budgetExhausted: false);
                        return;
                    }

                    if (!budget.TryConsume(out TimeSpan remaining))
                    {
                        TransitionToFailover(attempt, budgetExhausted: true);
                        return;
                    }

                    if (remaining < delay.Value)
                    {
                        delay = remaining;
                    }

                    m_logger.ConnectionStateMachineReconnectAttemptAttemptDelayDelayMs(
                        attempt,
                        (int)delay.Value.TotalMilliseconds);

                    await m_timeProvider.Delay(delay.Value, attemptCt)
                        .ConfigureAwait(false);

                    if (budget.IsExhausted)
                    {
                        TransitionToFailover(attempt, budgetExhausted: true);
                        return;
                    }

                    ServiceResult result = await InvokeReconnectAsync(budget, attemptCt)
                        .ConfigureAwait(false);

                    // Remember the outcome so the next backoff can react to a
                    // server-busy signal (adaptive policies back off harder) and honor
                    // a server-provided retry-after hint when present.
                    lastStatus = result.StatusCode;
                    lastAdditionalInfo = result.AdditionalInfo;
                    lastMessage = result.LocalizedText.Text;

                    if (ServiceResult.IsGood(result))
                    {
                        m_logger.ConnectionStateMachineReconnectedAttemptAttempt(attempt);

                        budget.Reset();
                        ClearReconnectBudget();
                        m_reconnectPolicy.Reset();

                        lock (m_lock)
                        {
                            if (m_state != ConnectionState.Reconnecting)
                            {
                                return;
                            }

                            TransitionTo(
                                ConnectionState.Connected,
                                error: null,
                                reconnectAttempt: 0);
                            m_settled.Set();
                        }

                        DispatchStateChanges();
                        return;
                    }

                    lock (m_lock)
                    {
                        m_lastError = result;

                        // Stay in Reconnecting but notify observers
                        // of the failed attempt.
                        if (m_state != ConnectionState.Reconnecting)
                        {
                            return;
                        }

                        m_stateChanges.Enqueue(new ConnectionStateChangedEventArgs
                        {
                            PreviousState = ConnectionState.Reconnecting,
                            NewState = ConnectionState.Reconnecting,
                            Error = result,
                            ReconnectAttempt = attempt
                        });
                    }
                    DispatchStateChanges();
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // A close or a failover was requested: abandon the attempt in
                // flight and let the worker loop handle the new state.
                m_logger.ConnectionStateMachineReconnectAbandoned(m_state);
            }
            finally
            {
                lock (m_lock)
                {
                    m_reconnectCycle = null;
                }
            }
        }

        private IRetryBudget GetOrCreateReconnectBudget()
        {
            IRetryBudget? budget = m_reconnectBudget;
            if (budget != null)
            {
                return budget;
            }

            budget = new RetryBudget(m_maxTotalReconnectTime, m_timeProvider);
            m_reconnectBudget = budget;
            return budget;
        }

        /// <summary>
        /// Computes the next backoff delay, using the policy's server-signal-aware
        /// <see cref="IReconnectPolicy.TryGetNextDelay"/> and falling back to the
        /// basic attempt-based delay when the policy reports no adaptive behavior.
        /// </summary>
        /// <param name="attempt">Zero-based attempt number.</param>
        /// <param name="lastStatus">The status code of the previous attempt.</param>
        /// <param name="lastAdditionalInfo">
        /// The previous attempt's fault <c>AdditionalInfo</c>, parsed for a
        /// server-provided retry-after hint.
        /// </param>
        /// <param name="lastMessage">
        /// The previous attempt's localized message, parsed for a server-provided
        /// retry-after hint when it is not carried in <c>AdditionalInfo</c> (e.g. a
        /// transport-level UA-TCP <c>Error</c> reason).
        /// </param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>The delay before the next attempt, or <c>null</c> to stop.</returns>
        private TimeSpan? GetAdaptiveDelay(
            int attempt,
            StatusCode lastStatus,
            string? lastAdditionalInfo,
            string? lastMessage,
            CancellationToken ct)
        {
            // A retry-after hint may arrive in the fault AdditionalInfo (diagnostics
            // path) or, for transport-level signals, in the localized message; honor
            // whichever carries it.
            TimeSpan? serverRetryAfter =
                ReconnectPolicy.ParseServerRetryAfter(lastAdditionalInfo)
                ?? ReconnectPolicy.ParseServerRetryAfter(lastMessage);
            if (m_reconnectPolicy.TryGetNextDelay(
                attempt, lastStatus, serverRetryAfter, out TimeSpan? delay, ct))
            {
                return delay;
            }

            return m_reconnectPolicy.GetNextDelay(attempt, ct);
        }

        private void ClearReconnectBudget()
        {
            m_reconnectBudget = null;
        }

        private void TransitionToFailover(
            int attempt,
            bool budgetExhausted)
        {
            // Without a failover operation the Failover state would only report
            // BadNotSupported, so a session without redundancy goes straight to
            // Disconnected.
            bool failover = FailoverWithBudgetAsync != null || FailoverAsync != null;
            if (failover && budgetExhausted)
            {
                m_logger.ConnectionStateMachineReconnectBudgetExhaustedAfterAttempt(attempt);
            }
            else if (failover)
            {
                m_logger.ConnectionStateMachineReconnectPolicyExhaustedAfterAttempt(attempt);
            }
            else if (budgetExhausted)
            {
                m_logger.ConnectionStateMachineReconnectBudgetExhaustedNoFailover(attempt);
            }
            else
            {
                m_logger.ConnectionStateMachineReconnectPolicyExhaustedNoFailover(attempt);
            }

            lock (m_lock)
            {
                // A close or failover requested while the policy ran out wins:
                // overwriting the state would lose the request.
                if (m_state == ConnectionState.Reconnecting)
                {
                    if (failover)
                    {
                        TransitionTo(
                            ConnectionState.Failover,
                            error: null,
                            reconnectAttempt: attempt);
                    }
                    else
                    {
                        TransitionToDisconnectedLocked(
                            m_lastError ?? new ServiceResult(StatusCodes.BadNotConnected));
                    }
                }
            }

            m_trigger.Set();
            DispatchStateChanges();
        }

        /// <summary>
        /// Handle the Failover state: attempt connection to a
        /// redundant server.
        /// </summary>
        private async Task HandleFailoverAsync(CancellationToken ct)
        {
            m_logger.ConnectionStateMachineAttemptingFailoverRedundantServer();

            IRetryBudget budget = GetOrCreateReconnectBudget();

            ConnectionStateBudgetOperation? requested;
            TaskCompletionSource<ServiceResult>? outcome;
            lock (m_lock)
            {
                requested = m_requestedFailover;
                outcome = m_requestedFailoverOutcome;
                m_requestedFailover = null;
                m_requestedFailoverOutcome = null;
            }

            ServiceResult result;
            using (CancellationTokenSource closeAware = CreateCloseAwareTokenSource(ct))
            {
                try
                {
                    result = await InvokeFailoverAsync(requested, budget, closeAware.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A close was requested while failing over: return so the
                    // worker loop handles the Closing state right away.
                    outcome?.TrySetCanceled(CancellationToken.None);
                    return;
                }
                catch (OperationCanceledException)
                {
                    outcome?.TrySetCanceled(ct);
                    throw;
                }
            }
            try
            {
                lock (m_lock)
                {
                    if (m_state != ConnectionState.Failover)
                    {
                        return;
                    }

                    if (ServiceResult.IsGood(result))
                    {
                        budget.Reset();
                        ClearReconnectBudget();
                        m_reconnectPolicy.Reset();
                        TransitionTo(
                            ConnectionState.Connected,
                            error: null,
                            reconnectAttempt: 0);
                        m_settled.Set();
                    }
                    else if (requested != null)
                    {
                        // A requested failover leaves a session the reconnect policy can
                        // restore; it must not wait for the recovery timer.
                        ClearReconnectBudget();
                        LogFailoverFailed(result);
                        m_lastError = result;
                        TransitionTo(
                            ConnectionState.Reconnecting,
                            error: result,
                            reconnectAttempt: 0);
                        m_trigger.Set();
                    }
                    else
                    {
                        LogFailoverFailed(result);

                        // Prefer the connect/reconnect error: failover usually just
                        // reports BadNotSupported / BadNothingToDo because no
                        // redundant server is available.
                        m_lastError ??= result;

                        TransitionToDisconnectedLocked(result);
                    }
                }
            }
            finally
            {
                // Only now: the caller may request the next failover at once, which the
                // Failover state refuses.
                outcome?.TrySetResult(result);
            }
            DispatchStateChanges();
        }

        /// <summary>
        /// Enters <see cref="ConnectionState.Disconnected"/> once reconnect and
        /// failover are exhausted. An established session retries after backoff;
        /// an initial-connect failure remains terminal.
        /// Must be called under <see cref="m_lock"/>.
        /// </summary>
        private void TransitionToDisconnectedLocked(ServiceResult error)
        {
            ClearReconnectBudget();
            TransitionTo(
                ConnectionState.Disconnected,
                error: error,
                reconnectAttempt: 0);

            if (m_hasConnected)
            {
                ScheduleRecoveryLocked();
            }

            m_settled.Set();
        }

        private void ScheduleRecoveryLocked()
        {
            TimeSpan delay = m_recoveryNotBefore is DateTime retryAfter
                ? retryAfter - m_timeProvider.GetUtcNow().UtcDateTime
                : m_reconnectPolicy is ReconnectPolicy policy
                    ? policy.MaxDelay
                    : ReconnectPolicy.DefaultMaxDelay;
            TimeSpan minimum = m_recoveryNotBefore.HasValue ? TimeSpan.Zero : ReconnectPolicy.DefaultInitialDelay;
            TimeSpan maximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
            m_recoveryTimer.Change(
                delay < minimum ? minimum : delay > maximum ? maximum : delay,
                Timeout.InfiniteTimeSpan);
        }

        private bool RecoveryDeferredLocked()
        {
            return m_recoveryNotBefore is DateTime retryAfter && retryAfter > m_timeProvider.GetUtcNow().UtcDateTime;
        }

        /// <summary>
        /// Logs a failed failover. Finding no redundant server to fail over to
        /// is an expected outcome and is not logged as an error.
        /// </summary>
        private void LogFailoverFailed(ServiceResult result)
        {
            if (result.StatusCode == StatusCodes.BadNothingToDo ||
                result.StatusCode == StatusCodes.BadNotSupported)
            {
                m_logger.ConnectionStateMachineFailoverNoRedundantServer(result);
            }
            else
            {
                m_logger.ConnectionStateMachineFailoverFailedError(result);
            }
        }

        /// <summary>
        /// Handle the Closing state: close the session and
        /// transition to Closed.
        /// </summary>
        private async Task HandleClosingAsync(CancellationToken ct)
        {
            m_logger.ConnectionStateMachineClosingSession();

            try
            {
                if (CloseSessionAsync != null)
                {
                    await CloseSessionAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
                when (ex is not OperationCanceledException)
            {
                m_logger.ConnectionStateMachineErrorDuringSessionClose(ex);
            }

            lock (m_lock)
            {
                TransitionTo(
                    ConnectionState.Closed,
                    error: null,
                    reconnectAttempt: 0);
                m_settled.Set();
                m_closed.Set();
            }
            DispatchStateChanges();
        }

        /// <summary>
        /// Safely invoke the connect delegate.
        /// </summary>
        private async Task<ServiceResult> InvokeConnectAsync(CancellationToken ct)
        {
            try
            {
                if (ConnectAsync != null)
                {
                    ServiceResult result = await ConnectAsync(ct).ConfigureAwait(false);
                    return await CompleteRecoveryAfterHandshakeAsync(result, ct).ConfigureAwait(false);
                }

                return new ServiceResult(StatusCodes.BadInvalidState);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.ConnectionStateMachineConnectFailedException(ex);
                return new ServiceResult(ex);
            }
        }

        /// <summary>
        /// Safely invoke the reconnect delegate.
        /// </summary>
        private async Task<ServiceResult> InvokeReconnectAsync(
            IRetryBudget budget,
            CancellationToken ct)
        {
            try
            {
                ConnectionStateBudgetOperation? requested;
                lock (m_lock)
                {
                    requested = m_requestedReconnect;
                    m_requestedReconnect = null;
                }
                if (requested != null)
                {
                    ServiceResult result = await requested(budget, ct).ConfigureAwait(false);
                    return await CompleteRecoveryAfterHandshakeAsync(result, ct).ConfigureAwait(false);
                }
                if (ReconnectWithBudgetAsync != null)
                {
                    ServiceResult result = await ReconnectWithBudgetAsync(budget, ct).ConfigureAwait(false);
                    return await CompleteRecoveryAfterHandshakeAsync(result, ct).ConfigureAwait(false);
                }
                if (ReconnectAsync != null)
                {
                    ServiceResult result = await ReconnectAsync(ct).ConfigureAwait(false);
                    return await CompleteRecoveryAfterHandshakeAsync(result, ct).ConfigureAwait(false);
                }

                // Fall back to connect if no reconnect delegate.
                return await InvokeConnectAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.ConnectionStateMachineReconnectFailedException(ex);
                return new ServiceResult(ex);
            }
        }

        /// <summary>
        /// Safely invoke the failover delegate.
        /// </summary>
        private async Task<ServiceResult> InvokeFailoverAsync(
            ConnectionStateBudgetOperation? requested,
            IRetryBudget budget,
            CancellationToken ct)
        {
            try
            {
                if (requested != null)
                {
                    ServiceResult result = await requested(budget, ct).ConfigureAwait(false);
                    return await CompleteRecoveryAfterHandshakeAsync(result, ct).ConfigureAwait(false);
                }
                if (FailoverWithBudgetAsync != null)
                {
                    ServiceResult result = await FailoverWithBudgetAsync(budget, ct).ConfigureAwait(false);
                    return await CompleteRecoveryAfterHandshakeAsync(result, ct).ConfigureAwait(false);
                }
                if (FailoverAsync != null)
                {
                    ServiceResult result = await FailoverAsync(ct).ConfigureAwait(false);
                    return await CompleteRecoveryAfterHandshakeAsync(result, ct).ConfigureAwait(false);
                }

                return new ServiceResult(StatusCodes.BadNotSupported);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.ConnectionStateMachineFailoverFailedException(ex);
                return new ServiceResult(ex);
            }
        }

        private async Task<ServiceResult> CompleteRecoveryAfterHandshakeAsync(
            ServiceResult result,
            CancellationToken ct)
        {
            if (!ServiceResult.IsGood(result))
            {
                return result;
            }
            lock (m_lock)
            {
                ct.ThrowIfCancellationRequested();
                if (m_state is ConnectionState.Closing or ConnectionState.Closed)
                {
                    return new ServiceResult(StatusCodes.BadSessionClosed);
                }
                if (m_requestedFailover != null)
                {
                    // Do not admit services on the Server the requested failover leaves.
                    return new ServiceResult(StatusCodes.BadRequestCancelledByClient);
                }
                m_servicesAvailable = true;
                m_servicesReady.Set();
            }
            bool succeeded = false;
            try
            {
                if (CompleteRecoveryAsync != null)
                {
                    result = await CompleteRecoveryAsync(ct).ConfigureAwait(false);
                }
                succeeded = ServiceResult.IsGood(result);
                return result;
            }
            finally
            {
                if (!succeeded)
                {
                    lock (m_lock)
                    {
                        m_servicesAvailable = false;
                        if (m_state is not ConnectionState.Closing and not ConnectionState.Closed)
                        {
                            m_servicesReady.Reset();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Transition to a new state and enqueue the <see cref="StateChanged"/> event.
        /// Must be called under <see cref="m_lock"/>.
        /// </summary>
        private void TransitionTo(
            ConnectionState newState,
            ServiceResult? error,
            int reconnectAttempt,
            ChannelStateChange? underlyingChannelState = null)
        {
            ConnectionState previous = m_state;
            if (previous == newState)
            {
                return;
            }

            m_state = newState;
            m_servicesAvailable = newState == ConnectionState.Connected;
            if (newState is ConnectionState.Connected or ConnectionState.Disconnected or
                ConnectionState.Closing or ConnectionState.Closed)
            {
                m_servicesReady.Set();
            }
            else
            {
                m_servicesReady.Reset();
            }
            if (newState == ConnectionState.Connected)
            {
                m_hasConnected = true;
            }

            m_logger.ConnectionStateMachineStateChangedOldNew(
                previous,
                newState);

            m_stateChanges.Enqueue(new ConnectionStateChangedEventArgs
            {
                PreviousState = previous,
                NewState = newState,
                Error = error,
                ReconnectAttempt = reconnectAttempt,
                UnderlyingChannelState = underlyingChannelState
            });
        }

        /// <summary>
        /// Delivers ordered notifications outside the state lock. Reentrant transitions enqueue
        /// behind the current notification rather than interrupting its remaining observers.
        /// </summary>
        private void DispatchStateChanges()
        {
            lock (m_lock)
            {
                if (m_dispatchingStateChanges)
                {
                    return;
                }
                m_dispatchingStateChanges = true;
            }
            while (true)
            {
                ConnectionStateChangedEventArgs change;
                lock (m_lock)
                {
                    if (m_stateChanges.Count == 0)
                    {
                        m_dispatchingStateChanges = false;
                        return;
                    }
                    change = m_stateChanges.Dequeue();
                }
                OnStateChanged(change);
            }
        }

        /// <summary>
        /// Raise the <see cref="StateChanged"/> event, swallowing handler exceptions.
        /// </summary>
        private void OnStateChanged(
            ConnectionStateChangedEventArgs args)
        {
            try
            {
                StateChanged?.Invoke(this, args);
            }
            catch (Exception ex)
            {
                m_logger.ConnectionStateMachineStateChangedHandlerThrewException(ex);
            }
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="ConnectionStateMachine"/>.
    /// </summary>
    internal static partial class ConnectionStateMachineLog
    {
        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 0, Level = LogLevel.Debug,
            Message = "ConnectionStateMachine: Worker started.")]
        public static partial void ConnectionStateMachineWorkerStarted(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 1, Level = LogLevel.Debug,
            Message = "ConnectionStateMachine: Worker exiting.")]
        public static partial void ConnectionStateMachineWorkerExiting(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 2, Level = LogLevel.Information,
            Message = "ConnectionStateMachine: Attempting initial connection.")]
        public static partial void ConnectionStateMachineAttemptingInitialConnection(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 3, Level = LogLevel.Information,
            Message = "ConnectionStateMachine:Reconnect attempt {Attempt}, delay {DelayMs} ms.")]
        public static partial void ConnectionStateMachineReconnectAttemptAttemptDelayDelayMs(
            this ILogger logger,
            int attempt,
            int delayMs);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 4, Level = LogLevel.Information,
            Message = "ConnectionStateMachine: Reconnected on attempt {Attempt}.")]
        public static partial void ConnectionStateMachineReconnectedAttemptAttempt(
            this ILogger logger,
            int attempt);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 5, Level = LogLevel.Warning,
            Message = "ConnectionStateMachine: Reconnect budget exhausted after {Attempt} attempts, entering" +
                " failover.")]
        public static partial void ConnectionStateMachineReconnectBudgetExhaustedAfterAttempt(
            this ILogger logger,
            int attempt);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 6, Level = LogLevel.Warning,
            Message = "ConnectionStateMachine: Reconnect policy exhausted after {Attempt} attempts, entering" +
                " failover.")]
        public static partial void ConnectionStateMachineReconnectPolicyExhaustedAfterAttempt(
            this ILogger logger,
            int attempt);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 7, Level = LogLevel.Information,
            Message = "ConnectionStateMachine: Attempting failover to redundant server.")]
        public static partial void ConnectionStateMachineAttemptingFailoverRedundantServer(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 8, Level = LogLevel.Error,
            Message = "ConnectionStateMachine: Failover failed: {Error}.")]
        public static partial void ConnectionStateMachineFailoverFailedError(this ILogger logger, ServiceResult error);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 9, Level = LogLevel.Information,
            Message = "ConnectionStateMachine: Closing session.")]
        public static partial void ConnectionStateMachineClosingSession(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 10, Level = LogLevel.Warning,
            Message = "ConnectionStateMachine: Error during session close.")]
        public static partial void ConnectionStateMachineErrorDuringSessionClose(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 11, Level = LogLevel.Error,
            Message = "ConnectionStateMachine: Connect failed with exception.")]
        public static partial void ConnectionStateMachineConnectFailedException(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 12, Level = LogLevel.Error,
            Message = "ConnectionStateMachine: Reconnect failed with exception.")]
        public static partial void ConnectionStateMachineReconnectFailedException(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 13, Level = LogLevel.Error,
            Message = "ConnectionStateMachine: Failover failed with exception.")]
        public static partial void ConnectionStateMachineFailoverFailedException(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 14, Level = LogLevel.Information,
            Message = "ConnectionStateMachine: State changed from {Old} to {New}.")]
        public static partial void ConnectionStateMachineStateChangedOldNew(
            this ILogger logger,
            ConnectionState old,
            ConnectionState @new);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 15, Level = LogLevel.Error,
            Message = "ConnectionStateMachine: StateChanged handler threw an exception.")]
        public static partial void ConnectionStateMachineStateChangedHandlerThrewException(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 16, Level = LogLevel.Information,
            Message = "ConnectionStateMachine: Reconnect attempt abandoned because {State} was requested.")]
        public static partial void ConnectionStateMachineReconnectAbandoned(
            this ILogger logger,
            ConnectionState state);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 17, Level = LogLevel.Warning,
            Message = "ConnectionStateMachine: Reconnect budget exhausted after {Attempt} attempts, no failover" +
                " is configured.")]
        public static partial void ConnectionStateMachineReconnectBudgetExhaustedNoFailover(
            this ILogger logger,
            int attempt);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 18, Level = LogLevel.Warning,
            Message = "ConnectionStateMachine: Reconnect policy exhausted after {Attempt} attempts, no failover" +
                " is configured.")]
        public static partial void ConnectionStateMachineReconnectPolicyExhaustedNoFailover(
            this ILogger logger,
            int attempt);

        [LoggerMessage(EventId = ClientEventIds.ConnectionStateMachine + 19, Level = LogLevel.Information,
            Message = "ConnectionStateMachine: No redundant server to fail over to: {Error}.")]
        public static partial void ConnectionStateMachineFailoverNoRedundantServer(
            this ILogger logger,
            ServiceResult error);
    }
}
