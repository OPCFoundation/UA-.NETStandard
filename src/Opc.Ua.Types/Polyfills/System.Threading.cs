// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if !NET9_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
#endif

namespace System.Threading
{
    /// <summary>
    /// Polyfills for System.Threading methods that are not available in
    /// .NET Standard 2.0 or .NET Framework.
    /// </summary>
    public static class Polyfills
    {
#if NETSTANDARD2_0_OR_GREATER || NETFRAMEWORK
        /// <summary>
        /// Communicates a request for cancellation asynchronously.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Approximates the .NET 8+ <c>CancellationTokenSource.CancelAsync</c>
        /// semantics on netstandard2.0 / .NET Framework. The real BCL
        /// implementation synchronously transitions
        /// <see cref="CancellationToken.IsCancellationRequested"/> to <c>true</c>
        /// and invokes registered cancellation callbacks *asynchronously* on
        /// the <see cref="ThreadPool"/>, so the caller is never blocked on
        /// third-party callback code (and so a callback that awaits on the
        /// caller's <see cref="SynchronizationContext"/> cannot deadlock the
        /// caller).
        /// </para>
        /// <para>
        /// <see cref="CancellationTokenSource.Cancel()"/> on these legacy
        /// targets invokes callbacks inline on the calling thread, which
        /// deadlocks when a callback awaits on the caller's synchronization
        /// context. To approximate the real semantics we hoist
        /// <see cref="CancellationTokenSource.Cancel()"/> onto the
        /// <see cref="ThreadPool"/> via <see cref="Task.Run(Action)"/>. As a
        /// consequence,
        /// <see cref="CancellationToken.IsCancellationRequested"/> is only
        /// guaranteed to be <c>true</c> once the returned <see cref="Task"/>
        /// completes — callers that need to observe the cancelled state
        /// synchronously must invoke <see cref="CancellationTokenSource.Cancel()"/>
        /// directly instead of awaiting this method, or track the request
        /// themselves.
        /// </para>
        /// </remarks>
        public static Task CancelAsync(this CancellationTokenSource source)
        {
            // like the BCL, a source that is already cancelled has nothing left to do.
            if (source.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            return Task.Run(source.Cancel);
        }
#endif
    }

#if !NET9_0_OR_GREATER
    /// <summary>
    /// A backport of .NET 9.0+'s System.Threading.Lock.
    /// </summary>
    public sealed class Lock
    {
        /// <summary>
        /// Determines whether the current thread holds this lock.
        /// </summary>
        /// <returns>
        /// true if the current thread holds this lock; otherwise, false.
        /// </returns>
#pragma warning disable CS9216
        public bool IsHeldByCurrentThread => Monitor.IsEntered(this);
#pragma warning restore CS9216

        /// <summary>
        /// <inheritdoc cref="Monitor.Enter(object)"/>
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Enter()
        {
#pragma warning disable CS9216, CA2002 // Do not lock on objects with weak identity
            Monitor.Enter(this);
#pragma warning restore CA2002 // Do not lock on objects with weak identity
#pragma warning restore CS9216
        }

        /// <summary>
        /// <inheritdoc cref="Monitor.TryEnter(object)"/>
        /// </summary>
        /// <returns>
        /// <inheritdoc cref="Monitor.TryEnter(object)"/>
        /// </returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryEnter()
        {
#pragma warning disable CS9216, CA2002 // Do not lock on objects with weak identity
            return Monitor.TryEnter(this);
#pragma warning restore CA2002 // Do not lock on objects with weak identity
#pragma warning restore CS9216
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryEnter(TimeSpan timeout)
        {
#pragma warning disable CS9216, CA2002 // Do not lock on objects with weak identity
            return Monitor.TryEnter(this, timeout);
#pragma warning restore CA2002 // Do not lock on objects with weak identity
#pragma warning restore CS9216
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryEnter(int millisecondsTimeout)
        {
#pragma warning disable CS9216, CA2002 // Do not lock on objects with weak identity
            return Monitor.TryEnter(this, millisecondsTimeout);
#pragma warning restore CA2002 // Do not lock on objects with weak identity
#pragma warning restore CS9216
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Exit()
        {
#pragma warning disable CS9216
            Monitor.Exit(this);
#pragma warning restore CS9216
        }

        /// <summary>
        /// Enters the lock and returns a <see cref="Scope"/> that may be disposed to exit the lock.
        /// Once the method returns, the calling thread would be the only thread that holds the lock.
        /// </summary>
        /// <returns>
        /// A <see cref="Scope"/> that may be disposed to exit the lock.
        /// </returns>
        /// <remarks>
        /// <para>
        /// If the lock cannot be entered immediately, the calling thread waits for the lock to be
        /// exited. If the lock is already held by the calling thread, the lock is entered again.
        /// The calling thread should exit the lock, such as by disposing the returned
        /// <see cref="Scope"/>, as many times as it had entered the lock to fully exit the lock and
        /// allow other threads to enter the lock.
        /// </para>
        /// <para>
        /// The C# <c>lock</c> statement on a <see cref="Lock"/> calls this method, as it does for the
        /// .NET 9 type. Before .NET 5 a thread abort can still arrive after this method returns and
        /// before the caller's <c>try</c>/<c>finally</c> is entered, which leaves the lock held; the
        /// method exits the lock for an abort it observes itself. .NET 5 and later have no thread
        /// aborts. This is a documented limit of the polyfill, not a deprecation.
        /// </para>
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if !NET5_0_OR_GREATER
        public Scope EnterScope()
        {
            bool lockTaken = false;
            try
            {
#pragma warning disable CS9216, CA2002 // Do not lock on objects with weak identity
                Monitor.Enter(this, ref lockTaken);
#pragma warning restore CA2002 // Do not lock on objects with weak identity
#pragma warning restore CS9216
                return new Scope(this);
            }
            catch (ThreadAbortException)
            {
                if (lockTaken)
                {
#pragma warning disable CS9216
                    Monitor.Exit(this);
#pragma warning restore CS9216
                }

                throw;
            }
        }
#else
        public Scope EnterScope()
        {
#pragma warning disable CS9216, CA2002 // Do not lock on objects with weak identity
            Monitor.Enter(this);
#pragma warning restore CA2002 // Do not lock on objects with weak identity
#pragma warning restore CS9216
            return new Scope(this);
        }
#endif

        /// <summary>
        /// A disposable structure that is returned by <see cref="EnterScope()"/>,
        /// which when disposed, exits the lock.
        /// </summary>
        public readonly ref struct Scope(Lock @lock)
        {
            /// <summary>
            /// Exits the lock.
            /// </summary>
            /// <remarks>
            /// If the calling thread holds the lock multiple times, such as recursively,
            /// the lock is exited only once. The calling thread should ensure that each
            /// enter is matched with an exit.
            /// </remarks>
            /// <exception cref="SynchronizationLockException">
            /// The calling thread does not hold the lock.
            /// </exception>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Dispose()
            {
                @lock.Exit();
            }
        }
    }
#endif
}
