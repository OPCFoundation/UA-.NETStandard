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
        /// Reads the value for an observer: as a client reads it, but without the access check of a client: the
        /// server evaluates values that only some users may read, too.
        /// </summary>
        /// <param name="context">The context of the read.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>The value and its order, see <see cref="IPublishedValueObserver.OnValuePublishing"/>.</returns>
        internal async ValueTask<(DataValue Value, long Order)> ReadObservedValueAsync(
            ISystemContext context, CancellationToken cancellationToken)
        {
            long order = Volatile.Read(ref m_valueObservers)?.GetNextOrder() ?? 0;
            return (await ReadWithoutAccessCheckAsync(context, cancellationToken).ConfigureAwait(false), order);
        }

        /// <inheritdoc/>
        private protected override bool HasValueObservers => Volatile.Read(ref m_valueObservers)?.Items.Length > 0;

        /// <inheritdoc/>
        private protected override async ValueTask<IPublishedValueObserver[]?> CaptureValueAsync(
            ISystemContext context, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref m_valueObservers) is not { Items: { Length: > 0 } observers } state)
            {
                return null;
            }
            long order = state.GetNextOrder();
            DataValue value = await ReadWithoutAccessCheckAsync(context, cancellationToken).ConfigureAwait(false);
            Capture(observers, value, order);
            return observers;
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
            if (observers.Length > 0)
            {
                // The monitored items run it for their clients.
                DataValue observed = value;
                ApplyReadMiddleware(observers[0].Context, Attributes.Value, ref observed);
                Capture(observers, observed, order);
            }
            try
            {
                await notify().ConfigureAwait(false);
            }
            finally
            {
                ReportCapturedValue(observers);
            }
        }

        private void Capture(IPublishedValueObserver[] observers, DataValue value, long order)
        {
            foreach (IPublishedValueObserver observer in observers)
            {
                observer.OnValuePublishing(this, value, order);
            }
        }

        /// <summary>
        /// Reads the value, and reads it again without the access check if that rejected the read.
        /// </summary>
        private async ValueTask<DataValue> ReadWithoutAccessCheckAsync(
            ISystemContext context, CancellationToken cancellationToken)
        {
            (_, DataValue read) = await ReadAttributeAsync(
                context, Attributes.Value, default, QualifiedName.Null, CreateSeed(), cancellationToken)
                .ConfigureAwait(false);
            if (read.StatusCode != StatusCodes.BadNotReadable && read.StatusCode != StatusCodes.BadUserAccessDenied)
            {
                return read;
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
                return FailRead(ReadError(ex), CreateSeed()).Value;
            }
            (_, DataValue value) = CompleteValueRead(context, request, result, CreateSeed());
            ApplyReadMiddleware(context, Attributes.Value, ref value);
            return value;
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
}
