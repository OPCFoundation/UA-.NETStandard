// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Types;

namespace Opc.Ua
{
    public abstract partial class BaseVariableState
    {
        /// <summary>
        /// Adds an observer of the published values of this variable.
        /// </summary>
        internal void AddValueObserver(IPublishedValueObserver observer)
        {
            ValueObservers observers = Volatile.Read(ref m_valueObservers) ?? CreateObservers();
            observers.Update(current => [.. current, observer]);
        }

        /// <summary>
        /// Removes an observer. It still gets the end of the publications in progress.
        /// </summary>
        internal void RemoveValueObserver(IPublishedValueObserver observer)
        {
            Volatile.Read(ref m_valueObservers)?.Update(
                current => Array.FindAll(current, other => !ReferenceEquals(other, observer)));
        }

        /// <summary>
        /// Reads the value for an observer, as for a monitored item but without the access check of a client: the
        /// server evaluates values that only some users may read, too.
        /// </summary>
        /// <param name="context">The context of the read.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>The value and its order, see <see cref="IPublishedValueObserver.OnValuePublishing"/>.</returns>
        internal async ValueTask<(DataValue Value, long Order)> ReadObservedValueAsync(
            ISystemContext context, CancellationToken cancellationToken)
        {
            long order = Volatile.Read(ref m_valueObservers)?.GetNextOrder() ?? 0;
            DataValue read = await ReadForItemsAsync(context, cancellationToken).ConfigureAwait(false);
            (DataValue observed, _) = await RemoveAccessCheckAsync(context, read, cancellationToken)
                .ConfigureAwait(false);
            return (observed, order);
        }

        /// <inheritdoc/>
        private protected override bool HasValueObservers => Volatile.Read(ref m_valueObservers)?.Items.Length > 0;

        /// <inheritdoc/>
        private protected override async ValueTask<ValuePublication?> BeginValuePublicationAsync(
            ISystemContext context, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref m_valueObservers) is not { Items: { Length: > 0 } observers } state)
            {
                return null;
            }
            long order = state.GetNextOrder();
            DataValue read = await ReadForItemsAsync(context, cancellationToken).ConfigureAwait(false);
            (DataValue observed, DataValue? source) = await RemoveAccessCheckAsync(context, read, cancellationToken)
                .ConfigureAwait(false);
            return new ValuePublication(
                this, context, read, source, observers, Capture(observers, observed, order));
        }

        /// <summary>
        /// Publishes a value the source reported to the observers and to the monitored items.
        /// </summary>
        /// <param name="value">The reported value, which is stored already.</param>
        /// <param name="order">The order of the report.</param>
        /// <param name="notify">Notifies the monitored items.</param>
        internal async ValueTask PublishReportedValueAsync(DataValue value, long order, Func<ValueTask> notify)
        {
            IPublishedValueObserver[] observers = Volatile.Read(ref m_valueObservers)?.Items ?? [];
            ValuePublication? publication = null;
            if (observers.Length > 0)
            {
                // The middleware runs once for the observers and what the server reports to the monitored items.
                ApplyReadMiddleware(observers[0].Context, Attributes.Value, ref value);
                publication = new ValuePublication(
                    this, null, value, null, observers, Capture(observers, value, order));

                // Is restored when this method returns.
                ValuePublication.Current = publication;
            }
            try
            {
                await notify().ConfigureAwait(false);
            }
            catch
            {
                publication?.End(failed: true);
                throw;
            }
            publication?.End(failed: false);
        }

        private object?[] Capture(IPublishedValueObserver[] observers, DataValue value, long order)
        {
            object?[] publications = new object?[observers.Length];
            for (int i = 0; i < observers.Length; i++)
            {
                publications[i] = observers[i].OnValuePublishing(this, value, order);
            }
            return publications;
        }

        private async ValueTask<DataValue> ReadForItemsAsync(
            ISystemContext context, CancellationToken cancellationToken)
        {
            (_, DataValue value) = await ReadAttributeAsync(
                context, Attributes.Value, default, QualifiedName.Null, CreateSeed(), cancellationToken)
                .ConfigureAwait(false);
            return value;
        }

        /// <summary>
        /// Reads the value again without the access check if that rejected the read.
        /// </summary>
        /// <returns>
        /// The value and, if it was read again, what the source returned before the middleware ran.
        /// </returns>
        private async ValueTask<(DataValue Value, DataValue? Source)> RemoveAccessCheckAsync(
            ISystemContext context, DataValue read, CancellationToken cancellationToken)
        {
            if (read.StatusCode != StatusCodes.BadNotReadable && read.StatusCode != StatusCodes.BadUserAccessDenied)
            {
                return (read, null);
            }
            ValueReadRequest request = CreateValueReadRequest(default, default);
            var result = new ValueReadResult(request.CachedValue);
            try
            {
                if (Volatile.Read(ref m_valueSource) is { HasReader: true } source)
                {
                    result = await source.ReadAsync(
                        new NodeCallbackContext(context, cancellationToken), this, request).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DataValue failure = FailRead(ReadError(ex), CreateSeed()).Value;
                return (failure, failure);
            }
            (_, DataValue value) = CompleteValueRead(context, request, result, CreateSeed());
            DataValue unprocessed = value;
            ApplyReadMiddleware(context, Attributes.Value, ref value);
            return (value, unprocessed);
        }

        private static DataValue CreateSeed()
        {
            return new DataValue(default, StatusCodes.Good, DateTimeUtc.MinValue, DateTimeUtc.Now);
        }

        private ValueObservers CreateObservers()
        {
            var created = new ValueObservers();
            return Interlocked.CompareExchange(ref m_valueObservers, created, null) ?? created;
        }

        /// <summary>
        /// The observers of a variable and the order of its publications.
        /// </summary>
        private sealed class ValueObservers
        {
            public IPublishedValueObserver[] Items => Volatile.Read(ref m_items);

            public void Update(Func<IPublishedValueObserver[], IPublishedValueObserver[]> update)
            {
                IPublishedValueObserver[] current;
                do
                {
                    current = Items;
                }
                while (Interlocked.CompareExchange(ref m_items, update(current), current) != current);
            }

            public long GetNextOrder()
            {
                return Interlocked.Increment(ref m_order);
            }

            private IPublishedValueObserver[] m_items = [];
            private long m_order;
        }

        /// <summary>Created with the first observer.</summary>
        private ValueObservers? m_valueObservers;
    }

    /// <summary>
    /// A published value: the monitored items get the value the observers got instead of reading another one.
    /// </summary>
    /// <remarks>
    /// A handler that only queues the value for the monitored items holds the publication until they have it.
    /// </remarks>
    /// <param name="variable">The variable.</param>
    /// <param name="context">The context the value was read with, or null if its source reported it.</param>
    /// <param name="value">The value for the monitored items.</param>
    /// <param name="source">
    /// What the source returned for the observers, before the middleware ran, if the publishing context may not read
    /// the variable; otherwise null.
    /// </param>
    /// <param name="observers">The observers.</param>
    /// <param name="publications">What each observer captured.</param>
    internal sealed class ValuePublication(
        BaseVariableState variable,
        ISystemContext? context,
        DataValue value,
        DataValue? source,
        IPublishedValueObserver[] observers,
        object?[] publications)
    {
        /// <summary>
        /// The publication whose handlers run, or null. Work a handler started can outlive it.
        /// </summary>
        public static ValuePublication? Current
        {
            get => s_current.Value;
            set => s_current.Value = value;
        }

        /// <summary>
        /// Gets the value a handler has to use if it reads the variable for the monitored items.
        /// </summary>
        /// <param name="node">The variable.</param>
        /// <param name="context">The context of the read, or null for a value its source reported.</param>
        /// <param name="value">The value.</param>
        public static bool TryGetValue(NodeState node, ISystemContext? context, out DataValue value)
        {
            if (Current is { } current && current.IsFor(node, context))
            {
                value = current.m_value;
                return true;
            }
            value = default;
            return false;
        }

        /// <summary>
        /// Gets what the source returned for the observers, for a client that may read the variable although the
        /// publishing context may not. The caller checks the access of the client and runs the middleware for it:
        /// the middleware can deny the value to one client and not to another.
        /// </summary>
        /// <param name="node">The variable.</param>
        /// <param name="context">The context of the publication.</param>
        /// <param name="value">The value.</param>
        /// <returns>
        /// <c>false</c> without a publication, or if the source itself denied the value: then each client has to
        /// read it.
        /// </returns>
        public static bool TryGetSourceValue(NodeState node, ISystemContext context, out DataValue value)
        {
            if (Current is { m_source: { } read } current &&
                current.IsFor(node, context) &&
                read.StatusCode != StatusCodes.BadUserAccessDenied)
            {
                value = read;
                return true;
            }
            value = default;
            return false;
        }

        /// <summary>
        /// Keeps the publication whose handlers run from completing until its monitored items have the value.
        /// </summary>
        /// <param name="node">The node whose handler runs.</param>
        /// <returns>The publication to <see cref="Release"/> once, or null.</returns>
        public static ValuePublication? Hold(NodeState node)
        {
            if (Current is not { } current || !ReferenceEquals(current.Variable, node))
            {
                return null;
            }
            int holds = Volatile.Read(ref current.m_holds);
            while (holds > 0)
            {
                int found = Interlocked.CompareExchange(ref current.m_holds, holds + 1, holds);
                if (found == holds)
                {
                    return current;
                }
                holds = found;
            }
            return null;
        }

        /// <summary>
        /// Ends a <see cref="Hold"/>. The observers run on another thread: they may write the variable, which can
        /// wait for the queue of the caller.
        /// </summary>
        public void Release()
        {
            if (Interlocked.Decrement(ref m_holds) == 0)
            {
                // Without the execution context of the caller, which belongs to some earlier notification.
                ThreadPool.UnsafeQueueUserWorkItem(static state => ((ValuePublication)state!).Complete(), this);
            }
        }

        /// <summary>
        /// Called after the handlers were notified or one failed. The observers learn it once nobody holds the
        /// publication any more.
        /// </summary>
        public void End(bool failed)
        {
            m_failed = failed;
            Volatile.Write(ref m_ended, true);
            if (Interlocked.Decrement(ref m_holds) == 0)
            {
                Complete();
            }
        }

        private void Complete()
        {
            for (int i = 0; i < observers.Length; i++)
            {
                if (publications[i] is { } publication)
                {
                    observers[i].OnValuePublished(publication, m_failed);
                }
            }
        }

        private BaseVariableState Variable => variable;

        private bool IsFor(NodeState node, ISystemContext? readContext)
        {
            return ReferenceEquals(node, variable) &&
                ReferenceEquals(readContext, context) &&
                !Volatile.Read(ref m_ended);
        }

        private static readonly AsyncLocal<ValuePublication?> s_current = new();
        private readonly DataValue m_value = value;
        private readonly DataValue? m_source = source;
        private bool m_ended;
        private bool m_failed;

        /// <summary>The running handlers count as one.</summary>
        private int m_holds = 1;
    }
}
