// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Schedules exact type discovery for one session generation. Only the worker borrows a
    /// metadata client; callers share its work, not their cancellation or application values.
    /// </summary>
    internal sealed partial class LazyTypeCache : IAsyncDisposable
    {
        /// <summary>
        /// Pins the application registrations visible at the beginning of the generation.
        /// </summary>
        internal LazyTypeCache(
            Func<CancellationToken, ValueTask<SessionRequestContext>> capture,
            IServiceMessageContext source,
            ClientComplexTypeOptions options,
            TimeProvider clock)
        {
            options.Validate();
            m_capture = capture;
            m_source = source;
            m_options = options;
            m_clock = clock;
            m_shutdown = new Lazy<Task>(() => Task.Run(ShutdownAsync));
            m_baseline = source.Factory is EncodeableFactory factory
                ? factory.CaptureSnapshot(out m_registrationSource, out m_registrationRevision)
                : throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "Lazy type discovery requires a forkable encodeable factory.");
            m_empty = new Image(source, m_baseline, [], 0);
            m_image = m_empty;
            m_meter = source.Telemetry.CreateMeter();
            m_meter.CreateObservableCounter("opc.ua.client.complextypes.hits", () => Interlocked.Read(ref m_hits));
            m_meter.CreateObservableCounter("opc.ua.client.complextypes.joins", () => Interlocked.Read(ref m_joins));
            m_meter.CreateObservableCounter("opc.ua.client.complextypes.evictions",
                () => Interlocked.Read(ref m_evictions));
            m_meter.CreateObservableCounter("opc.ua.client.complextypes.metadata.requests",
                () => Interlocked.Read(ref m_requests));
            m_meter.CreateObservableCounter("opc.ua.client.complextypes.discovery.failures",
                () => Interlocked.Read(ref m_failuresCount));
            m_meter.CreateObservableGauge("opc.ua.client.complextypes.cached", () => Volatile.Read(ref m_image).Count);
            ResolutionDuration = m_meter.CreateHistogram<double>(
                "opc.ua.client.complextypes.resolution.duration", "ms");
            if (options.TypeIdleTimeout.HasValue)
            {
                m_expiry = clock.CreateTimer(static state => ((LazyTypeCache)state!).Expire(),
                    this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>
        /// Measures discovery and decoding together for each non-empty resolution unit.
        /// </summary>
        internal Histogram<double> ResolutionDuration { get; }

        /// <summary>
        /// Checks for application codecs registered after bootstrap, for example by a companion client.
        /// </summary>
        internal bool RegistrationsCurrent => ReferenceEquals(m_source.Factory, m_registrationSource) &&
            m_registrationSource.Revision == m_registrationRevision;

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            Retire();
            try
            {
                await m_shutdown.Value.ConfigureAwait(false);
            }
            finally
            {
                if (Interlocked.Exchange(ref m_disposed, 1) == 0)
                {
                    m_expiry?.Dispose();
                    m_meter.Dispose();
                    m_stop.Dispose();
                }
            }
        }

        /// <summary>
        /// Counts actual metadata sends rather than a logical batch or a request to prefetch.
        /// </summary>
        internal void RecordMetadataRequest()
        {
            Interlocked.Increment(ref m_requests);
        }

        /// <summary>
        /// Returns a read-only image covering the requested wire ids and all their inline dependencies.
        /// </summary>
        internal async ValueTask<IServiceMessageContext> EnsureAsync(
            ArrayOf<ExpandedNodeId> ids,
            EncodingType encoding,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            long started = m_clock.GetTimestamp();
            Image initial;
            HashSet<Task<Outcome>>? waits = null;
            lock (m_gate)
            {
                initial = PrepareImage();
                HashSet<ExpandedNodeId>? missing = null;
                HashSet<Key>? overlaps = null;
                foreach (ExpandedNodeId id in ids)
                {
                    var key = new Key(Normalize(id, initial.NamespaceUris), encoding);
                    if (TryUse(key))
                    {
                        Interlocked.Increment(ref m_hits);
                        continue;
                    }
                    if (m_pending.TryGetValue(key, out Pending pending))
                    {
                        Interlocked.Increment(ref m_joins);
                        if (pending.Batch.Ids.Count == 1)
                        {
                            (waits ??= []).Add(pending.Batch.Completion.Task);
                        }
                        else
                        {
                            (overlaps ??= []).Add(key);
                        }
                        continue;
                    }
                    if (m_failures.TryGetValue(key, out Failure failure))
                    {
                        if (m_clock.GetElapsedTime(failure.Timestamp) < TimeSpan.FromSeconds(1))
                        {
                            throw new ServiceResultException(failure.Status, "Recent type discovery failed.");
                        }
                        m_failures.Remove(key);
                    }
                    (missing ??= []).Add(key.Id);
                    if (missing.Count > m_options.MaxTypesPerLoad)
                    {
                        throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                            "Too many distinct types in a discovery request.");
                    }
                    if (missing.Count > m_options.MaxPendingTypes - m_pending.Count)
                    {
                        throw new ServiceResultException(StatusCodes.BadTooManyOperations,
                            "The type discovery queue is full.");
                    }
                }
                if (overlaps != null)
                {
                    AddJoinedWaits(overlaps, started, waits ??= []);
                }
                if (missing != null)
                {
                    var batch = new Batch([.. missing], encoding, started);
                    foreach (ExpandedNodeId id in missing)
                    {
                        m_pending.Add(new Key(id, encoding), new Pending(batch));
                    }
                    if (m_variables.Count > m_options.MaxPendingTypes - m_pending.Count)
                    {
                        m_variables.Clear();
                    }
                    m_demand.Enqueue(batch);
                    (waits ??= []).Add(batch.Completion.Task);
                    StartWorker();
                }
                if (waits == null)
                {
                    ct.ThrowIfCancellationRequested();
                    CheckGeneration();
                    return initial;
                }
            }

            Outcome[] completed;
            try
            {
                completed = await Task.WhenAll(waits).WaitAsync(Remaining(started), m_clock, ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw DeadlineExceeded();
            }
            foreach (Outcome outcome in completed)
            {
                outcome.Error?.Throw();
            }
            Image result = Combine(initial, completed, ids, encoding);
            ct.ThrowIfCancellationRequested();
            lock (m_gate)
            {
                CheckGeneration();
                return result;
            }
        }

        /// <summary>
        /// Captures an already registered scalar without building a discovery batch or starting a timer.
        /// </summary>
        internal IServiceMessageContext? FindCached(ExpandedNodeId id, EncodingType encoding)
        {
            lock (m_gate)
            {
                Image image = PrepareImage();
                if (!TryUse(new Key(Normalize(id, image.NamespaceUris), encoding)))
                {
                    return null;
                }
                Interlocked.Increment(ref m_hits);
                return m_image;
            }
        }

        /// <summary>
        /// Offers variable ids without waiting for admission, service dispatch or type construction.
        /// A demand batch can displace speculative work, never the other way around.
        /// </summary>
        internal void Prefetch(ArrayOf<NodeId> variableIds)
        {
            if (m_options.Delivery != ComplexTypeDelivery.Materialized || !m_gate.TryEnter())
            {
                return;
            }
            try
            {
                if (m_retired)
                {
                    return;
                }
                foreach (NodeId variable in variableIds)
                {
                    if (m_variables.Count >= m_options.MaxPendingTypes - m_pending.Count)
                    {
                        break;
                    }
                    if (!variable.IsNull)
                    {
                        m_variables.Add(SessionRequestContext.SnapshotNodeId(variable));
                    }
                }
                if (m_variables.Count != 0)
                {
                    StartWorker();
                }
            }
            finally
            {
                m_gate.Exit();
            }
        }

        /// <summary>
        /// Invalidates all pending deliveries immediately. Cancellation callbacks and metadata
        /// disposal run outside the retiring session's locks.
        /// </summary>
        internal void Retire()
        {
            m_retired = true;
            _ = m_shutdown.Value;
        }

        private void AddJoinedWaits(HashSet<Key> overlaps, long started, HashSet<Task<Outcome>> waits)
        {
            foreach (IGrouping<Batch, Key> group in overlaps.GroupBy(key => m_pending[key].Batch))
            {
                // A caller needing the whole group must observe its failure, including closure limits.
                if (group.Count() == group.Key.Ids.Count)
                {
                    waits.Add(group.Key.Completion.Task);
                    continue;
                }
                foreach (Key key in group)
                {
                    Pending pending = m_pending[key];
                    Batch isolated = pending.Isolated ?? new Batch([key.Id], key.Encoding, started);
                    m_pending[key] = pending with { Isolated = isolated };
                    waits.Add(isolated.Completion.Task);
                }
            }
        }

        private async Task ShutdownAsync()
        {
            lock (m_gate)
            {
                var failure = new Outcome(null, ExceptionDispatchInfo.Capture(InvalidSession()));
                foreach (Pending pending in m_pending.Values)
                {
                    pending.Batch.Completion.TrySetResult(failure);
                    pending.Isolated?.Completion.TrySetResult(failure);
                }
                m_pending.Clear();
                m_demand.Clear();
                m_variables.Clear();
                m_failures.Clear();
                m_roots.Clear();
                m_recency.Clear();
                m_image = m_empty;
            }
            try
            {
                m_expiry?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                await Task.WhenAll(m_stop.CancelAsync(), m_worker).ConfigureAwait(false);
            }
            finally
            {
                if (m_borrowed != null)
                {
                    await m_borrowed.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private void StartWorker()
        {
            if (!m_running)
            {
                m_running = true;
                m_worker = Task.Run(WorkAsync);
            }
        }

        private async Task WorkAsync()
        {
            while (true)
            {
                Batch? batch = null;
                ArrayOf<NodeId> variables = default;
                lock (m_gate)
                {
                    if (m_retired || (m_demand.Count == 0 && m_variables.Count == 0))
                    {
                        m_running = false;
                        return;
                    }
                    if (m_demand.Count != 0)
                    {
                        batch = m_demand.Dequeue();
                    }
                    else
                    {
                        variables = [.. m_variables.Take(m_options.MaxTypesPerLoad)];
                    }
                }

                Outcome outcome;
                try
                {
                    TimeSpan remaining = batch == null ? m_options.ResolutionTimeout : Remaining(batch.Started);
                    using CancellationTokenSource timeout = m_clock.CreateCancellationTokenSource(remaining);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(m_stop.Token, timeout.Token);
                    Image result = await ProcessAsync(batch, variables, linked.Token).ConfigureAwait(false);
                    outcome = new Outcome(result, null);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Interlocked.Increment(ref m_failuresCount);
                    Exception error = ex is OperationCanceledException ? DeadlineExceeded() : ex;
                    outcome = new Outcome(null, ExceptionDispatchInfo.Capture(error));
                }

                lock (m_gate)
                {
                    if (batch == null)
                    {
                        foreach (NodeId variable in variables)
                        {
                            m_variables.Remove(variable);
                        }
                    }
                    else
                    {
                        foreach (ExpandedNodeId id in batch.Ids)
                        {
                            var key = new Key(id, batch.Encoding);
                            if (m_pending.TryGetValue(key, out Pending pending) && pending.Isolated is Batch isolated)
                            {
                                // Only a failed multi-key discovery can split. Reuse its queue slot and
                                // the joining caller's original deadline for one shared single-key load.
                                if (!m_retired && CanIsolate(outcome.Error))
                                {
                                    m_pending[key] = new Pending(isolated);
                                    m_demand.Enqueue(isolated);
                                    continue;
                                }
                                isolated.Completion.TrySetResult(outcome);
                            }
                            m_pending.Remove(key);
                        }
                        // A failed group does not identify which individual type failed.
                        if (!m_retired &&
                            batch.Ids.Count == 1 &&
                            outcome.Error?.SourceException is ServiceResultException or DataTypeNotSupportedException)
                        {
                            StatusCode status = outcome.Error.SourceException is ServiceResultException failure
                                ? failure.StatusCode
                                : StatusCodes.BadNotSupported;
                            if (m_failures.Count >= m_options.MaxPendingTypes)
                            {
                                m_failures.Clear();
                            }
                            if (status != StatusCodes.BadTimeout && status != StatusCodes.BadSessionIdInvalid)
                            {
                                m_failures[new Key(batch.Ids[0], batch.Encoding)] =
                                    new Failure(status, m_clock.GetTimestamp());
                            }
                        }
                        batch.Completion.TrySetResult(outcome);
                    }
                }
            }
        }

        private static bool CanIsolate(ExceptionDispatchInfo? error)
        {
            return error?.SourceException switch
            {
                null or OperationCanceledException or TimeoutException => false,
                ServiceResultException failure => failure.StatusCode != StatusCodes.BadTimeout &&
                    failure.StatusCode != StatusCodes.BadSessionIdInvalid,
                _ => true
            };
        }

        private async Task<Image> ProcessAsync(Batch? batch, ArrayOf<NodeId> variables, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            SessionRequestContext? borrowed;
            lock (m_gate)
            {
                CheckGeneration();
                borrowed = m_borrowed;
                if (borrowed != null && TablesGrew(borrowed.Session.MessageContext))
                {
                    m_borrowed = null;
                }
            }
            if (m_borrowed == null)
            {
                if (borrowed != null)
                {
                    await borrowed.DisposeAsync().ConfigureAwait(false);
                }
                borrowed = await m_capture(ct).ConfigureAwait(false);
                lock (m_gate)
                {
                    m_borrowed = borrowed;
                    CheckGeneration();
                }
            }
            ct.ThrowIfCancellationRequested();
            ISession session = m_borrowed.Session;
            ArrayOf<ExpandedNodeId> ids = batch?.Ids ??
                await ReadTypesAsync(session, variables, ct).ConfigureAwait(false);
            EncodingType encoding = batch?.Encoding ?? EncodingType.Json;
            Image initial;
            lock (m_gate)
            {
                initial = PrepareImage();
                // An earlier batch may have registered the same type under a different wire id.
                ids = ids.Filter(id => !(batch == null && initial.Factory.ContainsEnumeratedType(id)) &&
                    !TryUse(new Key(id, encoding)));
                if (ids.Count == 0)
                {
                    return initial;
                }
            }
            (Image candidate, int requestedCount) = await DiscoverAsync(
                initial, session, ids, encoding, batch == null, ct).ConfigureAwait(false);
            lock (m_gate)
            {
                CheckGeneration();
                ct.ThrowIfCancellationRequested();
                Publish(initial, candidate, ids, requestedCount, ct);
                // Keep the larger staging image only when this request itself exceeds the LRU.
                foreach (ExpandedNodeId id in batch?.Ids ?? ids)
                {
                    if (!m_image.Aliases.ContainsKey(id))
                    {
                        return candidate;
                    }
                }
                return m_image;
            }
        }

        private static async Task<ArrayOf<ExpandedNodeId>> ReadTypesAsync(
            ISession session, ArrayOf<NodeId> variables, CancellationToken ct)
        {
            ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                variables.ConvertAll(id => new ReadValueId { NodeId = id, AttributeId = Attributes.DataType }), ct)
                .ConfigureAwait(false);
            var ids = new HashSet<ExpandedNodeId>();
            foreach (DataValue result in response.Results)
            {
                if (StatusCode.IsGood(result.StatusCode) &&
                    result.WrappedValue.TryGetValue(out NodeId id) &&
                    !id.IsNull &&
                    TypeInfo.GetBuiltInType(id) == BuiltInType.Null)
                {
                    ids.Add(Normalize(id, session.NamespaceUris));
                }
            }
            return [.. ids];
        }

        private TimeSpan Remaining(long started)
        {
            TimeSpan remaining = m_options.ResolutionTimeout - m_clock.GetElapsedTime(started);
            return remaining > TimeSpan.Zero ? remaining : throw DeadlineExceeded();
        }

        private Image PrepareImage()
        {
            CheckGeneration();
            ExpireRoots();
            RefreshTables();
            return m_image;
        }

        private void CheckGeneration()
        {
            if (m_retired || m_borrowed?.Invalidated.IsCompleted == true)
            {
                throw InvalidSession();
            }
        }

        private static ServiceResultException DeadlineExceeded()
        {
            return new ServiceResultException(StatusCodes.BadTimeout, "Type discovery timed out.");
        }

        private static ServiceResultException InvalidSession()
        {
            return new ServiceResultException(StatusCodes.BadSessionIdInvalid, "Type discovery generation retired.");
        }

        private readonly record struct Key(ExpandedNodeId Id, EncodingType Encoding);
        private readonly record struct Pending(Batch Batch, Batch? Isolated = null);
        private readonly record struct Failure(StatusCode Status, long Timestamp);
        private readonly record struct Outcome(Image? Image, ExceptionDispatchInfo? Error);

        private sealed record Batch(ArrayOf<ExpandedNodeId> Ids, EncodingType Encoding, long Started)
        {
            public TaskCompletionSource<Outcome> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Func<CancellationToken, ValueTask<SessionRequestContext>> m_capture;
        private readonly IServiceMessageContext m_source;
        private readonly EncodeableFactory m_registrationSource;
        private readonly long m_registrationRevision;
        private readonly ClientComplexTypeOptions m_options;
        private readonly TimeProvider m_clock;
        private readonly Meter m_meter;
        private long m_requests;
        private long m_hits;
        private long m_joins;
        private long m_evictions;
        private long m_failuresCount;
        private readonly Lock m_gate = new();
        private readonly CancellationTokenSource m_stop = new();
        private readonly Lazy<Task> m_shutdown;
        private readonly Queue<Batch> m_demand = [];
        private readonly Dictionary<Key, Pending> m_pending = [];
        private readonly Dictionary<Key, Failure> m_failures = [];
        private readonly HashSet<NodeId> m_variables = [];
        private SessionRequestContext? m_borrowed;
        private Task m_worker = Task.CompletedTask;
        private int m_disposed;
        private volatile bool m_retired;
        private bool m_running;
    }
}
