// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Limits how many threads work in the background can lose to a provider that blocks its caller. A call
    /// counts until the provider returns its task: a read that the provider only awaits holds no thread, so any
    /// number of those can be outstanding. A call that has to wait for its turn holds no thread either.
    /// </summary>
    /// <param name="maxCalls">How many calls can block at a time.</param>
    internal sealed class ProviderCallLimit(int maxCalls) : IDisposable
    {
        /// <summary>
        /// The limit for the calls of the current work, or null when they are not limited.
        /// </summary>
        public static ProviderCallLimit? Current => NodeManagerAmbientScope<Scope>.GetValue(s_current).Limit;

        /// <summary>
        /// Limits the calls of the current asynchronous method, and of what it calls, until the result is
        /// disposed. Work that is started meanwhile and goes on after that is not limited any more.
        /// </summary>
        public IDisposable Apply()
        {
            return new NodeManagerAmbientScope<Scope>(s_current, new Scope(this));
        }

        /// <summary>
        /// Calls a provider that returns a result.
        /// </summary>
        /// <typeparam name="TState">The type of the arguments.</typeparam>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="state">The arguments of the call.</param>
        /// <param name="call">Calls the provider.</param>
        /// <param name="cancellationToken">Cancels the wait for the turn.</param>
        public async ValueTask<TResult> CallAsync<TState, TResult>(
            TState state,
            Func<TState, ValueTask<TResult>> call,
            CancellationToken cancellationToken)
        {
            ValueTask<TResult> result;
            await m_permits.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // ends with this method. The provider can call the server, which must not wait for a turn here.
                s_current.Value = null;
                result = call(state);
            }
            finally
            {
                m_permits.Release();
            }
            return await result.ConfigureAwait(false);
        }

        /// <summary>
        /// Calls a provider that returns no result.
        /// </summary>
        /// <typeparam name="TState">The type of the arguments.</typeparam>
        /// <param name="state">The arguments of the call.</param>
        /// <param name="call">Calls the provider.</param>
        /// <param name="cancellationToken">Cancels the wait for the turn.</param>
        public async ValueTask CallAsync<TState>(
            TState state,
            Func<TState, ValueTask> call,
            CancellationToken cancellationToken)
        {
            ValueTask result;
            await m_permits.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // ends with this method. The provider can call the server, which must not wait for a turn here.
                s_current.Value = null;
                result = call(state);
            }
            finally
            {
                m_permits.Release();
            }
            await result.ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_permits.Dispose();
        }

        private readonly record struct Scope(ProviderCallLimit? Limit);

        private static readonly AsyncLocal<NodeManagerAmbientScope<Scope>?> s_current = new();
        private readonly SemaphoreSlim m_permits = new(maxCalls);
    }
}
