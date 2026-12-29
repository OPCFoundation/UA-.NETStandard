// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Follows each published value of a variable: it gets the value the monitored items get, before them, and
    /// learns when all of them have it.
    /// </summary>
    internal interface IPublishedValueObserver
    {
        /// <summary>
        /// The context to read the variable with.
        /// </summary>
        ISystemContext Context { get; }

        /// <summary>
        /// Called after the synchronous change handlers, which can change the value again, and before the
        /// asynchronous ones, to which the monitored items belong. It must not throw.
        /// </summary>
        /// <param name="variable">The variable.</param>
        /// <param name="value">The value the monitored items get, without the access check of a client.</param>
        /// <param name="order">
        /// Increases with each publication. A smaller one than before means that a later publication overtook this
        /// one: its value is not newer.
        /// </param>
        /// <returns>The publication for <see cref="OnValuePublished"/>, or null to skip that call.</returns>
        object? OnValuePublishing(BaseVariableState variable, DataValue value, long order);

        /// <summary>
        /// Called after all handlers, once the monitored items have the value. It must not throw. It can run on
        /// another thread, and then the call that published the value does not wait for it.
        /// </summary>
        /// <param name="publication">The result of <see cref="OnValuePublishing"/>.</param>
        /// <param name="failed">Whether a handler failed, so the value has to be published again.</param>
        void OnValuePublished(object publication, bool failed);
    }

    /// <summary>
    /// Waits until the monitored items of a variable have the values that are published while it observes them.
    /// </summary>
    /// <param name="context">The context to read the variable with.</param>
    internal sealed class ValueDelivery(ISystemContext context) : IPublishedValueObserver
    {
        /// <inheritdoc/>
        public ISystemContext Context { get; } = context;

        /// <summary>
        /// Waits for the values published so far. It does not fail if a handler did.
        /// </summary>
        public Task WaitAsync()
        {
            lock (m_lock)
            {
                return m_publications.Count == 0 ? Task.CompletedTask : Task.WhenAll(m_publications);
            }
        }

        /// <inheritdoc/>
        public object? OnValuePublishing(BaseVariableState variable, DataValue value, long order)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (m_lock)
            {
                m_publications.Add(completion.Task);
            }
            return completion;
        }

        /// <inheritdoc/>
        public void OnValuePublished(object publication, bool failed)
        {
            ((TaskCompletionSource<bool>)publication).TrySetResult(true);
        }

        private readonly Lock m_lock = new();
        private readonly List<Task> m_publications = [];
    }
}
