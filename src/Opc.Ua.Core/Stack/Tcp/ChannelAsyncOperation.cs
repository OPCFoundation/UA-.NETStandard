// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Stores the results of an asynchronous operation.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public class ChannelAsyncOperation<T> : IAsyncResult, IDisposable, IValueTaskSource, IDeferredWaitCompletion
    {
        /// <summary>
        /// Initializes the object with a callback
        /// </summary>
        public ChannelAsyncOperation(int timeout, AsyncCallback? callback, object? asyncState, ILogger logger)
            : this(timeout, callback, asyncState, logger, null)
        {
        }

        /// <summary>
        /// Initializes the object with a callback using the supplied
        /// <see cref="TimeProvider"/> for timeout scheduling.
        /// </summary>
        public ChannelAsyncOperation(
            int timeout,
            AsyncCallback? callback,
            object? asyncState,
            ILogger logger,
            TimeProvider? timeProvider)
            : this(callback, asyncState, logger, timeProvider, long.MaxValue)
        {
            if (timeout is > 0 and not int.MaxValue)
            {
                m_timer = m_timeProvider.CreateTimer(
                    s_onTimeout,
                    this,
                    TimeSpan.FromMilliseconds(timeout),
                    Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>
        /// Initializes the object without a timer of its own: the owner times
        /// the operation out with <see cref="TimeOutIfExpired"/> once
        /// <paramref name="timeoutDeadline"/> has passed.
        /// </summary>
        /// <param name="callback">Called when the operation completes.</param>
        /// <param name="asyncState">The state passed to the callback.</param>
        /// <param name="logger">Logs errors of the callback.</param>
        /// <param name="timeProvider">The clock of the deadline.</param>
        /// <param name="timeoutDeadline">
        /// The <see cref="TimeProvider.GetTimestamp"/> at which the operation
        /// times out, or <see cref="long.MaxValue"/> for none.
        /// </param>
        private protected ChannelAsyncOperation(
            AsyncCallback? callback,
            object? asyncState,
            ILogger logger,
            TimeProvider? timeProvider,
            long timeoutDeadline)
        {
            m_callback = callback;
            m_asyncState = asyncState;
            m_synchronous = false;
            m_completed = false;
            m_logger = logger;
            m_timeProvider = timeProvider ?? TimeProvider.System;
            TimeoutDeadline = timeoutDeadline;
            m_waitCore.RunContinuationsAsynchronously = true;
        }

        /// <summary>
        /// The timestamp at which the owner times the operation out, or
        /// <see cref="long.MaxValue"/> when the operation has a timer of its
        /// own or no timeout.
        /// </summary>
        internal long TimeoutDeadline { get; private set; }

        /// <summary>
        /// Identifies the current use of an operation that is reused, such as the
        /// request it serves; 0 while it serves none.
        /// </summary>
        /// <remarks>
        /// An operation that is not reused sets it once, before it is shared. A reused
        /// operation changes it only through <see cref="TryRenewUse"/> and
        /// <see cref="EndUse"/>, and the completions that name a use
        /// (<see cref="TryFaultUse"/>, <see cref="TryCompleteUse{TArg}"/> and
        /// <see cref="TimeOutUseIfExpired"/>) check it under the operation's lock, so a
        /// completion meant for an earlier use never completes a later one.
        /// </remarks>
        private protected uint UseId
        {
            get => Volatile.Read(ref m_useId);
            set => Volatile.Write(ref m_useId, value);
        }

        /// <summary>
        /// Resets a finished operation for another use.
        /// </summary>
        /// <param name="useId">The new <see cref="UseId"/>, not 0.</param>
        /// <param name="timeoutDeadline">The new <see cref="TimeoutDeadline"/>.</param>
        /// <returns><see langword="false"/> when the operation cannot be reused: it has a
        /// callback or a timer, or a wait other than <see cref="WaitForCompletionAsync"/>
        /// or additional state was used, or its wait has not ended.</returns>
        /// <remarks>
        /// The caller must have ended the previous use with <see cref="EndUse"/> and
        /// awaited its wait.
        /// </remarks>
        private protected bool TryRenewUse(uint useId, long timeoutDeadline)
        {
            lock (m_lock)
            {
                if (m_callback != null ||
                    m_asyncState != null ||
                    m_timer != null ||
                    m_event != null ||
                    m_tcs != null ||
                    m_properties != null ||
                    m_waiting)
                {
                    return false;
                }
                m_completed = false;
                m_response = default;
                m_error = null;
                m_waitRegistration = default;
                m_waitResultSet = 0;
                m_waitCore.Reset();
                m_waitCore.RunContinuationsAsynchronously = true;
                TimeoutDeadline = timeoutDeadline;
                m_useId = useId;
                return true;
            }
        }

        /// <summary>
        /// Ends the current use: a completion that names it does nothing from here on.
        /// </summary>
        private protected void EndUse()
        {
            lock (m_lock)
            {
                m_useId = 0;
            }
        }

        /// <summary>
        /// Faults the operation if it still serves <paramref name="useId"/>.
        /// </summary>
        /// <remarks>
        /// Runs the completion under the operation's lock, so a reused operation must
        /// have no callback.
        /// </remarks>
        private protected bool TryFaultUse(uint useId, bool doNotBlock, ServiceResult error)
        {
            lock (m_lock)
            {
                return m_useId == useId && Fault(doNotBlock, error);
            }
        }

        /// <summary>
        /// Completes the operation with <paramref name="response"/> if it still serves
        /// <paramref name="useId"/> and is not completed yet.
        /// </summary>
        /// <typeparam name="TArg">The type of <paramref name="argument"/>.</typeparam>
        /// <param name="useId">The use the completion is meant for.</param>
        /// <param name="response">The response to complete with.</param>
        /// <param name="argument">The argument of <paramref name="onCompleting"/>.</param>
        /// <param name="onCompleting">Stores state of a derived operation that belongs
        /// to the completion, under the operation's lock, just before it completes.</param>
        private protected bool TryCompleteUse<TArg>(
            uint useId,
            T response,
            TArg argument,
            Action<ChannelAsyncOperation<T>, TArg> onCompleting)
        {
            lock (m_lock)
            {
                if (m_useId != useId || m_completed)
                {
                    return false;
                }
                onCompleting(this, argument);
                return Complete(true, response);
            }
        }

        /// <summary>
        /// Times the operation out like <see cref="TimeOutIfExpired(long)"/> if it still
        /// serves <paramref name="useId"/>.
        /// </summary>
        /// <returns><see langword="true"/> if the deadline has passed or the operation
        /// no longer serves <paramref name="useId"/>.</returns>
        private protected bool TimeOutUseIfExpired(uint useId, long now)
        {
            lock (m_lock)
            {
                return m_useId != useId || TimeOutIfExpired(now);
            }
        }

        /// <summary>
        /// Completes the operation with BadRequestTimeout if
        /// <see cref="TimeoutDeadline"/> is at or before <paramref name="now"/>.
        /// </summary>
        /// <returns><see langword="true"/> if the deadline has passed.</returns>
        internal bool TimeOutIfExpired(long now)
        {
            if (now < TimeoutDeadline)
            {
                return false;
            }
            InternalComplete(false, new ServiceResult(StatusCodes.BadRequestTimeout));
            return true;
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
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (m_lock)
                {
                    m_timer?.Dispose();
                    m_timer = null;

                    if (m_event != null)
                    {
                        m_event.Set();
                        m_event.Dispose();
                        m_event = null;
                    }

                    if (m_tcs != null)
                    {
                        if (!m_tcs.Task.IsCompleted)
                        {
                            m_tcs.TrySetCanceled();
                        }
                        m_tcs = null;
                    }

                    // like the cancelled task above: the wait is interrupted.
                    if (m_waiting)
                    {
                        TrySetWaitResult(false);
                    }
                }
            }
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        public bool Complete(T response)
        {
            return InternalComplete(true, Box(response));
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        public bool Complete(bool doNotBlock, T response)
        {
            return InternalComplete(doNotBlock, Box(response));
        }

        /// <summary>
        /// Boxes a response for <see cref="InternalComplete"/>. The default value of a
        /// value type, the usual response of a write, shares one immutable box.
        /// </summary>
        private static object? Box(T response)
        {
            if (typeof(T).IsValueType &&
                EqualityComparer<T>.Default.Equals(response, default!))
            {
                return s_boxedDefault;
            }
            return response;
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        public bool Fault(ServiceResult error)
        {
            return InternalComplete(true, error);
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        public bool Fault(bool doNotBlock, ServiceResult error)
        {
            return InternalComplete(doNotBlock, error);
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        public bool Fault(StatusCode code, string format, params object[] args)
        {
            return InternalComplete(true, ServiceResult.Create(code, format, args));
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        public bool Fault(bool doNotBlock, StatusCode code, string format, params object[] args)
        {
            return InternalComplete(doNotBlock, ServiceResult.Create(code, format, args));
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        public bool Fault(Exception e, StatusCode defaultCode, string format, params object[] args)
        {
            return InternalComplete(true, ServiceResult.Create(e, defaultCode, format, args));
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        public bool Fault(
            bool doNotBlock,
            Exception e,
            StatusCode defaultCode,
            string format,
            params object[] args)
        {
            return InternalComplete(doNotBlock, ServiceResult.Create(e, defaultCode, format, args));
        }

        /// <summary>
        /// The response returned from the server.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public T End(int timeout, bool throwOnError = true)
        {
            // check if the request has already completed.
            bool mustWait;
            lock (m_lock)
            {
                mustWait = !m_completed;

                if (mustWait)
                {
                    m_event = new ManualResetEvent(false);
                }
            }

            // wait for completion.
            if (mustWait)
            {
                try
                {
                    if (!m_event!.WaitOne(timeout) && throwOnError)
                    {
                        throw new ServiceResultException(StatusCodes.BadRequestInterrupted);
                    }
                }
                finally
                {
                    lock (m_lock)
                    {
                        // Dispose the event
                        m_event?.Dispose();
                        m_event = null;
                    }
                }
            }

            // return the response.
            lock (m_lock)
            {
                if (m_error != null && throwOnError)
                {
                    throw new ServiceResultException(m_error);
                }

                return m_response!;
            }
        }

        /// <summary>
        /// The awaitable response returned from the server.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public async Task<T> EndAsync(
            int timeout,
            bool throwOnError = true,
            CancellationToken ct = default)
        {
            // check if the request has already completed.
            bool mustWait;
            lock (m_lock)
            {
                mustWait = !m_completed;

                if (mustWait)
                {
                    m_tcs = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            // wait for completion.
            if (mustWait)
            {
                bool badRequestInterrupted = false;
                CancellationTokenRegistration cancellation = default;
                try
                {
                    Task<bool> awaitableTask = m_tcs!.Task;
                    if (timeout != int.MaxValue)
                    {
                        awaitableTask = m_tcs.Task
                            .WaitAsync(TimeSpan.FromMilliseconds(timeout), m_timeProvider, ct);
                    }
                    else if (ct.CanBeCanceled)
                    {
                        // Cancellation ends the wait like WaitAsync(ct) would, without
                        // allocating a second task: the source completes with false,
                        // which reports BadRequestInterrupted below. A response that
                        // arrives later finds no source to complete.
                        cancellation = ct.Register(
                            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false),
                            m_tcs);
                    }
                    if (!await awaitableTask.ConfigureAwait(false))
                    {
                        badRequestInterrupted = true;
                    }
                }
                catch (TimeoutException)
                {
                    badRequestInterrupted = true;
                }
                catch (TaskCanceledException)
                {
                    badRequestInterrupted = true;
                }
                finally
                {
                    cancellation.Dispose();
                    lock (m_lock)
                    {
                        m_tcs = null;
                    }
                }

                if (badRequestInterrupted && throwOnError)
                {
                    throw new ServiceResultException(StatusCodes.BadRequestInterrupted);
                }
            }

            // return the response.
            lock (m_lock)
            {
                if (m_error != null && throwOnError)
                {
                    throw new ServiceResultException(m_error);
                }

                return m_response!;
            }
        }

        /// <summary>
        /// Waits for the operation like <see cref="EndAsync"/> without a timeout and
        /// throwing on error, but without allocating tasks for the wait.
        /// </summary>
        /// <remarks>
        /// The operation is waited for at most once: it is the source of the returned
        /// value task, so a wait allocates nothing. The continuation runs on the thread
        /// pool, never on the thread that completes the operation.
        /// </remarks>
        /// <param name="ct">Ends the wait with BadRequestInterrupted.</param>
        /// <exception cref="ServiceResultException">
        /// BadRequestInterrupted when <paramref name="ct"/> is cancelled or the
        /// operation is disposed while waiting, or the error the operation failed
        /// with.
        /// </exception>
        internal ValueTask WaitForCompletionAsync(CancellationToken ct)
        {
            lock (m_lock)
            {
                if (m_completed)
                {
                    return m_error == null
                        ? default
                        : new ValueTask(Task.FromException(new ServiceResultException(m_error)));
                }
                m_waiting = true;
            }

            if (ct.CanBeCanceled)
            {
                // Runs the callback inline if the token is already cancelled.
                m_waitRegistration = ct.Register(
                    static state => ((ChannelAsyncOperation<T>)state!).TrySetWaitResult(false),
                    this);
            }
            return new ValueTask(this, m_waitCore.Version);
        }

        /// <summary>
        /// Ends the wait of <see cref="WaitForCompletionAsync"/> once: with
        /// <see langword="true"/> when the operation completed, with
        /// <see langword="false"/> when the wait was interrupted. Later calls
        /// are ignored.
        /// </summary>
        private void TrySetWaitResult(bool completed)
        {
            if (Interlocked.Exchange(ref m_waitResultSet, 1) == 0 &&
                !(completed && ResponseContinuationDeferral.TryDefer(this)))
            {
                m_waitCore.SetResult(completed);
            }
        }

        /// <inheritdoc/>
        void IDeferredWaitCompletion.CompleteDeferredWait(bool inline)
        {
            // the receive loop that deferred the completion holds no lock now and no
            // longer depends on its thread (see ResponseContinuationDeferral)
            m_waitCore.RunContinuationsAsynchronously = !inline;
            m_waitCore.SetResult(true);
        }

        /// <inheritdoc/>
        void IValueTaskSource.GetResult(short token)
        {
            bool completed;
            try
            {
                completed = m_waitCore.GetResult(token);
            }
            finally
            {
                m_waitRegistration.Dispose();
                lock (m_lock)
                {
                    m_waiting = false;
                }
            }

            if (!completed)
            {
                throw new ServiceResultException(StatusCodes.BadRequestInterrupted);
            }

            lock (m_lock)
            {
                if (m_error != null)
                {
                    throw new ServiceResultException(m_error);
                }
            }
        }

        /// <inheritdoc/>
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token)
        {
            return m_waitCore.GetStatus(token);
        }

        /// <inheritdoc/>
        void IValueTaskSource.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            m_waitCore.OnCompleted(continuation, state, token, flags);
        }

        /// <summary>
        /// Stores additional state information associated with the operation.
        /// </summary>
        public IDictionary<string, object> Properties
        {
            get
            {
                lock (m_lock)
                {
                    m_properties ??= [];

                    return m_properties;
                }
            }
        }

        /// <summary>
        /// Return the result of the operation.
        /// </summary>
        public ServiceResult Error => m_error ?? ServiceResult.Good;

        /// <inheritdoc/>
        public object? AsyncState
        {
            get
            {
                lock (m_lock)
                {
                    return m_asyncState;
                }
            }
        }

        /// <inheritdoc/>
        public WaitHandle AsyncWaitHandle
        {
            get
            {
                lock (m_lock)
                {
                    m_event ??= new ManualResetEvent(m_completed);

                    return m_event;
                }
            }
        }

        /// <inheritdoc/>
        public bool CompletedSynchronously
        {
            get
            {
                lock (m_lock)
                {
                    return m_synchronous;
                }
            }
        }

        /// <inheritdoc/>
        public bool IsCompleted
        {
            get
            {
                lock (m_lock)
                {
                    return m_completed;
                }
            }
        }

        /// <summary>
        /// Called when the operation times out.
        /// </summary>
        private void OnTimeout(object? state)
        {
            if (m_timer != null)
            {
                InternalComplete(false, new ServiceResult(StatusCodes.BadRequestTimeout));
            }
        }

        /// <summary>
        /// Called when an asynchronous operation completes.
        /// </summary>
        protected virtual bool InternalComplete(bool doNotBlock, object? result)
        {
            lock (m_lock)
            {
                // ignore multiple calls (i.e. a timeout after a response or vise versa).
                if (m_completed)
                {
                    return false;
                }

                if (result is T typed)
                {
                    m_response = typed;
                }
                else
                {
                    m_error = result as ServiceResult;
                }

                m_completed = true;

                m_timer?.Dispose();
                m_timer = null;

                m_event?.Set();

                m_tcs?.TrySetResult(true);

                if (m_waiting)
                {
                    TrySetWaitResult(true);
                }
            }

            AsyncCallback? callback = m_callback;
            if (callback != null)
            {
                if (doNotBlock)
                {
                    // Queued rather than run inline because the completing frame
                    // may hold a channel's gate, which is not re-entrant: a
                    // callback that entered it from this stack would deadlock.
                    // UnsafeQueueUserWorkItem also avoids capturing and
                    // restoring the execution context, which this callback does
                    // not need.
                    ThreadPool.UnsafeQueueUserWorkItem(
                        static state =>
                        {
                            var operation = (ChannelAsyncOperation<T>)state!;
                            AsyncCallback? cb = operation.m_callback;

                            if (cb == null)
                            {
                                return;
                            }

                            // Same contract as the inline branch below: the
                            // callback is user code and may throw. Without this
                            // the exception reaches the thread pool and takes the
                            // process down.
                            try
                            {
                                cb(operation);
                            }
                            catch (Exception e)
                            {
                                operation.m_logger.ChannelAsyncOperationLogMessage0(e);
                            }
                        },
                        this);
                }
                else
                {
                    try
                    {
                        callback(this);
                    }
                    catch (Exception e)
                    {
                        m_logger.ChannelAsyncOperationLogMessage0(e);
                    }
                }
            }

            return true;
        }

        private static readonly TimerCallback s_onTimeout =
            static state => ((ChannelAsyncOperation<T>)state!).OnTimeout(null);

        private static readonly object? s_boxedDefault = default(T);
        private readonly Lock m_lock = new();
        private uint m_useId;
        private readonly AsyncCallback? m_callback;
        private readonly object? m_asyncState;
        private readonly bool m_synchronous;
        private readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;
        private bool m_completed;
        private ManualResetEvent? m_event;
        private TaskCompletionSource<bool>? m_tcs;
        private T? m_response;
        private ServiceResult? m_error;
        private ITimer? m_timer;
        private Dictionary<string, object>? m_properties;
        private bool m_waiting;
        private ManualResetValueTaskSourceCore<bool> m_waitCore;
        private CancellationTokenRegistration m_waitRegistration;
        private int m_waitResultSet;
    }

    /// <summary>
    /// Source-generated log messages for ChannelAsyncOperation.
    /// </summary>
    internal static partial class ChannelAsyncOperationLog
    {
        [LoggerMessage(EventId = CoreEventIds.ChannelAsyncOperation + 0, Level = LogLevel.Error,
            Message = "ClientChannel: Unexpected error invoking AsyncCallback.")]
        public static partial void ChannelAsyncOperationLogMessage0(
            this ILogger logger,
            global::System.Exception? exception);
    }
}
