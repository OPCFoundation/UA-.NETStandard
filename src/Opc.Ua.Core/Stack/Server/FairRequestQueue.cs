// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Bounded admission with weighted owner FIFOs or one global FIFO. The provider owns
    /// admission and non-borrowable partitions; this queue owns ordering and lease lifetimes.
    /// </summary>
    /// <remarks>
    /// The provider's RequestQueue capacity must not exceed the physical bound. A provider that
    /// reports its capacity raises the bound from maxQueuedRequests to that capacity, because the
    /// default plan adds protected floors on top of the configured queue size. Every queued entry
    /// holds a provider lease, so matching capacity envelopes preserve protected slots even when
    /// the shared partition is full.
    /// Admission takes no lock and dispatch no queue-wide lock. Each owner has a FIFO that
    /// admissions append to lock-free; a selection unlinks its head under the owner's gate,
    /// held for a few pointer writes. The weighted
    /// round robin runs over a lock-free ready queue of turn tokens: an owner holds one token per
    /// queued request, up to its weight per turn, and queues for its next turn behind the other
    /// owners when the last token of a turn is taken. The weighting holds over time, not for every
    /// window: a worker preempted between taking an owner's last token and publishing its next
    /// turn leaves that owner without a queued token for the length of the stall, the
    /// work-conserving dispatch serves the other owners meanwhile, and the lost share is not made
    /// up afterwards. A request is claimed exactly once, by
    /// selection, cancellation or stop. The count bound is reserved atomically.
    /// Entries are pooled per queue: an entry returns to the pool once its request is disposed
    /// and no owner FIFO and no parked dispatch refers to it any more (see
    /// <see cref="Entry.AddReference"/>).
    /// </remarks>
    internal sealed class FairRequestQueue : IDisposable
    {
        /// <summary>
        /// Creates a bounded queue sharing admission accounting with its provider.
        /// The provider's scheduling flag selects weighted owner order or strict global FIFO.
        /// </summary>
        public FairRequestQueue(
            IServerResourceIsolationProvider provider,
            int maxQueuedRequests,
            long requestCost,
            bool decoupleHeldPublishRequests,
            Action<IEndpointIncomingRequest, StatusCode> complete,
            Func<long>? enqueueTimestamp = null)
        {
            m_provider = provider ?? throw new ArgumentNullException(nameof(provider));
            m_reservations = provider as IResourceIsolationReservations;
            if (maxQueuedRequests <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxQueuedRequests));
            }
            if (requestCost <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(requestCost));
            }
            m_maxQueuedRequests = provider is IResourceIsolationCapacitySource capacitySource
                ? (int)Math.Min(int.MaxValue, Math.Max(
                    maxQueuedRequests, capacitySource.GetStageCapacity(ResourceIsolationStage.RequestQueue)))
                : maxQueuedRequests;
            m_requestCost = requestCost;
            m_useFairScheduling = provider.UseFairScheduling;
            m_decoupleHeldPublishRequests = decoupleHeldPublishRequests;
            m_complete = complete ?? throw new ArgumentNullException(nameof(complete));
            m_enqueueTimestamp = enqueueTimestamp;
            m_hot.SpinScore = kMaxSpinScore;
            m_entries = new ObjectPool<Entry>(NewEntry, m_maxQueuedRequests);
            m_provider.CapacityAvailable += OnCapacityAvailable;
        }

        /// <summary>
        /// Gets the number of requests still waiting for execution admission.
        /// </summary>
        /// <remarks>
        /// The count is changed atomically and callers use it as a snapshot (worker growth
        /// heuristics, diagnostics).
        /// </remarks>
        internal int Count => Volatile.Read(ref m_hot.Count);

        /// <summary>
        /// Gets the number of entries the queue allocated, because its pool had none to reuse.
        /// </summary>
        internal int AllocatedEntries => Volatile.Read(ref m_allocatedEntries);

        /// <summary>
        /// Gets the number of scheduling FIFOs with queued requests: one per owner in weighted
        /// mode, or one shared FIFO regardless of owner in global FIFO mode.
        /// </summary>
        internal int OwnerCount
        {
            get
            {
                // Diagnostic snapshot: an owner FIFO is retired as soon as it empties.
                return m_owners.Count;
            }
        }

        /// <summary>
        /// Gets the number of turn tokens in the ready queue, including stale tokens of retired
        /// owner FIFOs that the next dequeue pass discards.
        /// </summary>
        internal int ReadyTokenCount => Volatile.Read(ref m_hot.ReadyCount);

        /// <summary>
        /// Gets the number of reader wake signals issued, excluding coalesced duplicate signals.
        /// </summary>
        internal long WakeSignalCount => Interlocked.Read(ref m_hot.WakeSignals);

        /// <summary>
        /// Admits a decoded request without waiting. Every request is charged one maximum
        /// encoded-message footprint, retained through execution and parking until completion,
        /// except by a request that parks without its decoded payload (a held Publish, see
        /// <see cref="RequestParkSink.ReleasesPayload"/>). This is a conservative admission
        /// cost, not an estimate of managed heap bytes.
        /// </summary>
        public bool TryEnqueue(
            IEndpointIncomingRequest request,
            CancellationToken cancellationToken,
            out StatusCode error)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (cancellationToken.IsCancellationRequested)
            {
                error = StatusCodes.BadRequestCancelledByClient;
                return false;
            }
            // Fail fast without the gate; both conditions are re-checked under the
            // gate before the entry is published.
            if (Volatile.Read(ref m_stopped) != 0)
            {
                error = StatusCodes.BadServerHalted;
                return false;
            }
            if (Volatile.Read(ref m_hot.Count) >= m_maxQueuedRequests)
            {
                error = StatusCodes.BadServerTooBusy;
                return false;
            }

            ResourceIsolationOwner owner = Classify(request, out ResourceIsolationAdmissionEvidence? evidence);

            // The admission owns the entry until it is published: a rejected or interrupted
            // admission disposes it in the finally block, which returns the stages it holds,
            // a published one leaves it to the queue.
            Entry entry = m_entries.Get();
            entry.Initialize(request, owner, cancellationToken);
            Entry? pending = entry;
            bool pinned = false;
            try
            {
                if (!TryAcquire(ResourceIsolationStage.RequestQueue, owner, 1, ref entry.SlotHold) ||
                    !TryAcquire(ResourceIsolationStage.RequestQueueBytes, owner, m_requestCost, ref entry.CostHold))
                {
                    error = StatusCodes.BadServerTooBusy;
                    return false;
                }
                if (m_decoupleHeldPublishRequests &&
                    request is IParkableIncomingRequest { ParkSink: RequestParkSink parkSink })
                {
                    // held by the sink, so that the entries of other requests do not grow
                    if (!TryAcquire(ResourceIsolationStage.ParkedRequest, owner, 1, ref parkSink.ParkedHold))
                    {
                        error = StatusCodes.BadServerTooBusy;
                        return false;
                    }
                    // what the request keeps once it parks without its payload
                    parkSink.RetainedCost = parkSink.EstimateRetainedBytes();
                }

                entry.AdmissionEvidence = evidence;
                entry.RegisterCancellation();

                if (IsStopped())
                {
                    error = StatusCodes.BadServerHalted;
                    return false;
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    error = StatusCodes.BadRequestCancelledByClient;
                    return false;
                }
                entry.EnqueueTimestamp = m_enqueueTimestamp?.Invoke() ?? 0;
                // Reserve the queue slot before linking: the count never exceeds the bound,
                // also while admissions of different owners run concurrently.
                if (Interlocked.Increment(ref m_hot.Count) > m_maxQueuedRequests)
                {
                    Interlocked.Decrement(ref m_hot.Count);
                    error = StatusCodes.BadServerTooBusy;
                    return false;
                }
                // Once linked, a stop can complete the request and its entry can go back to the
                // pool: the admission keeps the entry until it has checked for the stop.
                entry.AddReference();
                pinned = true;
                error = Link(entry, version: null, out OwnerQueue? fifo);
                if (StatusCode.IsBad(error))
                {
                    Interlocked.Decrement(ref m_hot.Count);
                    return false;
                }
                if (IsStopped())
                {
                    // Stopped after linking: either this admission takes the entry back,
                    // or the stop already completed it and the queue owned it.
                    bool takenBack = TryUnlink(entry);
                    DrainStopped(fifo!);
                    if (takenBack)
                    {
                        error = StatusCodes.BadServerHalted;
                        return false;
                    }
                }
                pending = null;
                Changed();
                Pulse();
                error = StatusCodes.Good;
                return true;
            }
            finally
            {
                if (pinned)
                {
                    entry.ReleaseReference();
                }
                pending?.Dispose();
            }
        }

        /// <summary>
        /// Makes at most one attempt per currently eligible scheduling FIFO per capacity version.
        /// A blocked global FIFO head cannot be overtaken by another owner.
        /// Provider calls and completions are deliberately outside the owner gates.
        /// </summary>
        /// <remarks>
        /// The selected head is unlinked under its owner's gate, so a dispatch that is admitted
        /// needs no second gate entry, and in weighted mode several workers select at once. A head
        /// whose execution admission fails returns to the front of its owner's FIFO. In global
        /// FIFO mode one worker selects at a time, so the blocked head keeps its place.
        /// </remarks>
        public bool TryDequeue([NotNullWhen(true)] out Entry? result)
        {
            int attempts = -1;
            while (TrySelect(ref attempts, out Entry? candidate, out long version))
            {
                StatusCode error = StatusCodes.Good;
                bool acquired = false;
                // acquired while the entry still holds its queue slot, which it replaces
                StageHold execution = default;
                try
                {
                    if (candidate.CancellationToken.IsCancellationRequested)
                    {
                        error = StatusCodes.BadRequestCancelledByClient;
                    }
                    else if (RequestQueueBudget.HasExpired(candidate.Request))
                    {
                        // the client gave up while the request was queued
                        error = StatusCodes.BadTimeout;
                    }
                    else
                    {
                        error = GetRevalidationStatus(candidate);
                        if (!StatusCode.IsBad(error))
                        {
                            acquired = TryAcquire(
                                ResourceIsolationStage.RequestExecution,
                                candidate.Owner,
                                1,
                                ref execution);
                        }
                    }
                }
                catch
                {
                    EndSelection();
                    Pulse();
                    DisposeAndComplete(candidate, StatusCodes.BadInternalError);
                    throw;
                }

                if (acquired)
                {
                    // the entry holds the execution stage from here on
                    candidate.ReplaceQueueSlot(ref execution);
                    EndSelection();
                    Pulse();
                    if (Volatile.Read(ref m_stopped) != 0)
                    {
                        // stopped while selecting: the request was no longer linked for Dispose
                        DisposeAndComplete(candidate, StatusCodes.BadServerHalted);
                        break;
                    }
                    if (candidate.CancellationToken.IsCancellationRequested)
                    {
                        // cancelled while selecting: the callback found the request unlinked
                        DisposeAndComplete(candidate, StatusCodes.BadRequestCancelledByClient);
                        continue;
                    }
                    result = candidate;
                    return true;
                }

                if (StatusCode.IsBad(error))
                {
                    EndSelection();
                    Pulse();
                    DisposeAndComplete(candidate, error);
                    continue;
                }

                // Execution capacity is exhausted: the head returns to the front of its FIFO and
                // the owner is not retried before capacity or membership changes.
                StatusCode terminal = Relink(candidate, version);
                // global FIFO: the next selection starts only once the head is back in place
                EndFifoSelection();
                if (StatusCode.IsBad(terminal))
                {
                    DisposeAndComplete(candidate, terminal);
                }
                if (Volatile.Read(ref m_hot.Version) != version)
                {
                    Pulse();
                }
            }
            result = null;
            return false;
        }

        /// <summary>
        /// Creates the reusable wait of one worker.
        /// </summary>
        public WorkerWakeSignal.Waiter CreateWaiter()
        {
            return new WorkerWakeSignal.Waiter(m_wake);
        }

        /// <summary>
        /// Waits for a request, waking at most one parked reader per coalesced signal.
        /// </summary>
        public ValueTask<Entry> DequeueAsync(CancellationToken cancellationToken)
        {
            return DequeueAsync(CreateWaiter(), cancellationToken);
        }

        /// <summary>
        /// Waits for a request with the reusable wait of a worker. A reader that finds nothing
        /// looks again for a short while before it parks, while few other readers do so.
        /// </summary>
        /// <remarks>
        /// Admissions and releases do not wake a parked reader while another reader is still
        /// looking: that reader sees the change. It takes the next request itself and wakes a
        /// parked reader only if more are queued.
        /// </remarks>
#if NET6_0_OR_GREATER
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
        public async ValueTask<Entry> DequeueAsync(
            WorkerWakeSignal.Waiter waiter,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    // a token handed to this reader goes to another one
                    Pulse();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (Volatile.Read(ref m_stopped) != 0)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                long version = Volatile.Read(ref m_hot.Version);
                if (TryDequeue(out Entry? entry) || TrySpinDequeue(version, out entry))
                {
                    return entry;
                }
                // The wait completes at once with a token issued since the last look, and the
                // next look happens after the token is consumed, so no change is missed.
                await m_wake.WaitAsync(waiter, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Stops waiters and rejects retained requests without holding the queue gate during callbacks.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref m_stopped, 1) != 0)
            {
                return;
            }
            // An admission or relink that links after this point sees the stop and takes its
            // entry back; every entry linked before it is drained here.
            List<Entry> pending = [];
            foreach (KeyValuePair<string, OwnerQueue> item in m_owners)
            {
                OwnerQueue owner = item.Value;
                while (TryTake(owner, out Entry? entry))
                {
                    pending.Add(entry);
                }
            }
            while (m_ready.TryDequeue(out _))
            {
                Interlocked.Decrement(ref m_hot.ReadyCount);
            }
            Changed();
            m_wake.Close();
            m_provider.CapacityAvailable -= OnCapacityAvailable;
            foreach (Entry entry in pending)
            {
                DisposeAndComplete(entry, StatusCodes.BadServerHalted);
            }
        }

        /// <summary>
        /// Allocates an entry for the pool when it has none to reuse.
        /// </summary>
        private Entry NewEntry()
        {
            Interlocked.Increment(ref m_allocatedEntries);
            return new Entry(this);
        }

        /// <summary>
        /// Completes the requests still linked in an owner FIFO after the stop drained it.
        /// </summary>
        /// <remarks>
        /// An admission links its entry in two steps: it swaps the FIFO tail, then links the
        /// previous tail to it. Until the second step the entry and every entry linked behind it
        /// are out of reach, so the stop's drain can miss admissions that already succeeded. The
        /// admission that finishes its link after the stop drains the FIFO again, which reaches
        /// every entry it hid.
        /// </remarks>
        private void DrainStopped(OwnerQueue owner)
        {
            List<Entry>? pending = null;
            while (TryTake(owner, out Entry? entry))
            {
                (pending ??= []).Add(entry);
            }
            if (pending == null)
            {
                return;
            }
            Changed();
            foreach (Entry entry in pending)
            {
                DisposeAndComplete(entry, StatusCodes.BadServerHalted);
            }
        }

        /// <summary>
        /// Admits one stage into an entry's hold: by value when the provider returns
        /// reservations, otherwise as a provider lease.
        /// </summary>
        private bool TryAcquire(
            ResourceIsolationStage stage,
            ResourceIsolationOwner owner,
            long amount,
            ref StageHold hold)
        {
            if (m_reservations != null)
            {
                if (!m_reservations.TryReserve(stage, owner, amount, out ResourceIsolationReservation reservation))
                {
                    return false;
                }
                hold.Set(stage, reservation);
                return true;
            }
#pragma warning disable CA2000 // Ownership transfers to the hold, which the entry releases.
            if (!m_provider.TryAcquire(stage, owner, amount, out IDisposable? lease, out _))
            {
                return false;
            }
#pragma warning restore CA2000
            hold.Set(stage, lease);
            return true;
        }

        /// <summary>
        /// Resolves authoritative owner and service intent for admission.
        /// </summary>
        private ResourceIsolationOwner Classify(
            IEndpointIncomingRequest request,
            out ResourceIsolationAdmissionEvidence? evidence)
        {
            if (m_provider is IResourceIsolationAdmissionEvidence admission)
            {
                return admission.Classify(
                    request.SecureChannelContext,
                    request.Request.RequestHeader.AuthenticationToken,
                    IsSessionEstablishment(request.Request),
                    IsControlRequest(request.Request),
                    out evidence);
            }
            evidence = null;
            return m_provider.Classify(
                request.SecureChannelContext,
                request.Request.RequestHeader.AuthenticationToken,
                IsSessionEstablishment(request.Request),
                IsControlRequest(request.Request));
        }

        /// <summary>
        /// Revalidates admission without silently promoting stale leases.
        /// </summary>
        private StatusCode GetRevalidationStatus(Entry entry)
        {
            // The evidence the classification was derived from still holds: a full
            // revalidation would repeat the lookups only to return Good.
            if (entry.AdmissionEvidence is { } evidence &&
                ((IResourceIsolationAdmissionEvidence)m_provider).IsAdmissionCurrent(
                    evidence, entry.Request.SecureChannelContext))
            {
                return StatusCodes.Good;
            }
            if (m_provider is IResourceIsolationRevalidationProvider revalidation)
            {
                return revalidation.GetRevalidationStatus(
                    entry.Owner,
                    entry.Request.SecureChannelContext,
                    entry.Request.Request.RequestHeader.AuthenticationToken,
                    IsSessionEstablishment(entry.Request.Request),
                    IsControlRequest(entry.Request.Request));
            }
            return m_provider.IsCurrent(
                entry.Owner,
                entry.Request.SecureChannelContext,
                entry.Request.Request.RequestHeader.AuthenticationToken,
                IsSessionEstablishment(entry.Request.Request),
                IsControlRequest(entry.Request.Request)) ? StatusCodes.Good : StatusCodes.BadSessionIdInvalid;
        }

        /// <summary>
        /// Identifies services that establish session continuity.
        /// </summary>
        private static bool IsSessionEstablishment(IServiceRequest request)
        {
            return request is CreateSessionRequest or ActivateSessionRequest;
        }

        /// <summary>
        /// Identifies recovery and cancellation control services.
        /// </summary>
        private static bool IsControlRequest(IServiceRequest request)
        {
            return request is CancelRequest or CloseSessionRequest;
        }

        /// <summary>
        /// Selects and claims one eligible owner head. In global FIFO mode concurrent selection is
        /// excluded, so the head cannot be overtaken while its admission is attempted.
        /// The first call of a dequeue pass (<paramref name="attempts"/> negative) snapshots the
        /// number of turn tokens in the ready queue; each token taken consumes one attempt, so a
        /// pass visits every owner that was ready when it started at most once per token.
        /// </summary>
        /// <remarks>
        /// No lock is taken: the ready queue and the owner FIFOs are lock-free. A token of an
        /// owner that already failed admission at the current capacity version goes back to the
        /// end of the ready queue untried.
        /// </remarks>
        private bool TrySelect(ref int attempts, [NotNullWhen(true)] out Entry? entry, out long version)
        {
            version = Volatile.Read(ref m_hot.Version);
            entry = null;
            if (attempts < 0)
            {
                attempts = Volatile.Read(ref m_hot.ReadyCount);
            }
            if (attempts <= 0 || IsStopped())
            {
                return false;
            }
            if (!m_useFairScheduling && Interlocked.CompareExchange(ref m_selecting, 1, 0) != 0)
            {
                return false;
            }
            while (attempts > 0 && m_ready.TryDequeue(out OwnerQueue? owner))
            {
                attempts--;
                Interlocked.Decrement(ref m_hot.ReadyCount);
                // A token of a retired FIFO is stale: its requests were selected,
                // cancelled or moved to the owner's next FIFO.
                if (Volatile.Read(ref owner.Retired) != 0)
                {
                    continue;
                }
                if (Volatile.Read(ref owner.LastAttempt) == version)
                {
                    PushTurn(owner);
                    continue;
                }
                // The turn is accounted before the head is claimed, so the owner's next turn
                // is queued in token order.
                TakeTurnToken(owner);
                if (TryTake(owner, out entry))
                {
                    return true;
                }
                // A request being linked is counted before it is visible; keep a turn for it.
                if (Volatile.Read(ref owner.Retired) == 0 && Volatile.Read(ref owner.Queued) > 0)
                {
                    GrowTurn(owner);
                }
            }
            EndFifoSelection();
            return false;
        }

        /// <summary>
        /// Links an admitted or relinked request into its owner's FIFO in admission order and
        /// grants the owner turn tokens for it. <paramref name="version"/> is the capacity version
        /// a relinked head failed admission at, or null for a new admission.
        /// </summary>
        /// <param name="entry">The request to link.</param>
        /// <param name="version">The capacity version of a relinked head, or null.</param>
        /// <param name="fifo">The FIFO the request was linked into, or null.</param>
        /// <returns>Good, or the status that ends a request that cannot be linked.</returns>
        private StatusCode Link(Entry entry, long? version, out OwnerQueue? fifo)
        {
            fifo = null;
            string schedulingKey = m_useFairScheduling ? entry.Owner.Key : string.Empty;
            var spinner = new SpinWait();
            while (true)
            {
                if (!m_owners.TryGetValue(schedulingKey, out OwnerQueue? owner))
                {
                    owner = m_owners.GetOrAdd(
                        schedulingKey,
                        new OwnerQueue(schedulingKey, m_useFairScheduling ? entry.Owner.Weight : 1));
                }
                // Counting the request first pins the FIFO: a retired FIFO cannot be counted,
                // so this admission moves on to the owner's next FIFO.
                if (!TryCount(owner))
                {
                    spinner.SpinOnce();
                    continue;
                }
                StatusCode status = IsStopped()
                    ? StatusCodes.BadServerHalted
                    : entry.CancellationToken.IsCancellationRequested
                        ? StatusCodes.BadRequestCancelledByClient
                        : StatusCodes.Good;
                if (StatusCode.IsBad(status))
                {
                    // the cancellation callback found the request unlinked
                    ReleaseCount(owner);
                    return status;
                }
                fifo = owner;
                entry.OwnerQueue = owner;
                Volatile.Write(ref entry.State, Entry.Linked);
                if (version == null)
                {
                    entry.Sequence = Interlocked.Increment(ref m_hot.Sequence);
                    owner.Enqueue(entry);
                }
                else
                {
                    owner.Return(entry);
                    Volatile.Write(ref owner.LastAttempt, version.Value);
                }
                GrowTurn(owner);
                return StatusCodes.Good;
            }
        }

        /// <summary>
        /// Returns a head whose execution admission failed to the front of its owner's FIFO, and
        /// marks the owner as attempted at <paramref name="version"/>.
        /// </summary>
        /// <returns>Good, or the status that ends the request instead.</returns>
        private StatusCode Relink(Entry entry, long version)
        {
            Interlocked.Increment(ref m_hot.Count);
            // a stop can complete the relinked request: keep the entry until the check below
            entry.AddReference();
            try
            {
                StatusCode status = Link(entry, version, out _);
                if (StatusCode.IsBad(status))
                {
                    Interlocked.Decrement(ref m_hot.Count);
                    return status;
                }
                if (IsStopped() && TryUnlink(entry))
                {
                    return StatusCodes.BadServerHalted;
                }
                return StatusCodes.Good;
            }
            finally
            {
                entry.ReleaseReference();
            }
        }

        /// <summary>
        /// Grants a token for a request just linked: it starts a turn, or grows the current
        /// turn with the backlog up to the owner's weight.
        /// </summary>
        private void GrowTurn(OwnerQueue owner)
        {
            while (true)
            {
                long turn = Volatile.Read(ref owner.Turn);
                int tokens = TurnTokens(turn);
                int granted = TurnGranted(turn);
                long next;
                if (tokens == 0)
                {
                    next = MakeTurn(1, 1);
                }
                else if (granted < owner.Weight && tokens < Volatile.Read(ref owner.Queued))
                {
                    next = MakeTurn(tokens + 1, granted + 1);
                }
                else
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref owner.Turn, next, turn) == turn)
                {
                    PushTurn(owner);
                    return;
                }
            }
        }

        /// <summary>
        /// Accounts a token taken from the ready queue. The last token of a turn grants the
        /// next turn at once, one token per request left behind it, up to the owner's weight.
        /// </summary>
        private void TakeTurnToken(OwnerQueue owner)
        {
            while (true)
            {
                long turn = Volatile.Read(ref owner.Turn);
                int tokens = TurnTokens(turn);
                if (tokens <= 0)
                {
                    return;
                }
                int grant = 0;
                long next;
                if (tokens > 1)
                {
                    next = MakeTurn(tokens - 1, TurnGranted(turn));
                }
                else
                {
                    // a request linked concurrently either counts here or grows the turn itself
                    grant = Math.Min(owner.Weight, Math.Max(Volatile.Read(ref owner.Queued) - 1, 0));
                    next = MakeTurn(grant, grant);
                }
                if (Interlocked.CompareExchange(ref owner.Turn, next, turn) == turn)
                {
                    for (int ii = 0; ii < grant; ii++)
                    {
                        PushTurn(owner);
                    }
                    return;
                }
            }
        }

        private static long MakeTurn(int tokens, int granted)
        {
            return ((long)tokens << 32) | (uint)granted;
        }

        private static int TurnTokens(long turn)
        {
            return (int)(turn >> 32);
        }

        private static int TurnGranted(long turn)
        {
            return (int)turn;
        }

        /// <summary>
        /// Appends one turn token of an owner to the ready queue.
        /// </summary>
        private void PushTurn(OwnerQueue owner)
        {
            BeforePublishTurn?.Invoke();
            EnqueueTurn(owner);
            // The turn may have been granted just before the owner was retired or the queue
            // stopped, and their cleanup may already have run. The enqueue is a full fence, so
            // either that cleanup saw this token or this check sees the retirement or the stop.
            if (Volatile.Read(ref owner.Retired) != 0 || Volatile.Read(ref m_stopped) != 0)
            {
                DiscardStaleTurns();
            }
        }

        /// <summary>
        /// Appends one turn token to the ready queue without checking for a stale owner.
        /// </summary>
        private void EnqueueTurn(OwnerQueue owner)
        {
            Interlocked.Increment(ref m_hot.ReadyCount);
            m_ready.Enqueue(owner);
        }

        /// <summary>
        /// Test hook run before a turn token is published.
        /// </summary>
        internal Action? BeforePublishTurn { get; set; }

        /// <summary>
        /// Claims the oldest linked request of an owner: returned heads first, then the FIFO.
        /// Entries claimed elsewhere (cancelled or taken back) are dropped on the way.
        /// </summary>
        private bool TryTake(OwnerQueue owner, [NotNullWhen(true)] out Entry? entry)
        {
            if (owner.TryTakeReturned(out entry) || owner.TryTakeQueued(out entry))
            {
                Unlinked(owner);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Claims a request if it is still linked in an owner FIFO; it is removed lazily.
        /// </summary>
        /// <returns>True when this call claimed it.</returns>
        private bool TryUnlink(Entry entry)
        {
            if (!entry.TryClaim())
            {
                return false;
            }
            Unlinked(entry.OwnerQueue!);
            return true;
        }

        /// <summary>
        /// Accounts a claimed request.
        /// </summary>
        private void Unlinked(OwnerQueue owner)
        {
            Interlocked.Decrement(ref m_hot.Count);
            ReleaseCount(owner);
        }

        /// <summary>
        /// Drops one request count of an owner, retiring the FIFO when none is left.
        /// </summary>
        private void ReleaseCount(OwnerQueue owner)
        {
            if (Interlocked.Decrement(ref owner.Queued) == 0)
            {
                TryRetire(owner);
            }
        }

        /// <summary>
        /// Counts a request being linked into an owner FIFO, unless the FIFO is retired.
        /// </summary>
        private static bool TryCount(OwnerQueue owner)
        {
            while (true)
            {
                int queued = Volatile.Read(ref owner.Queued);
                if (queued < 0)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref owner.Queued, queued + 1, queued) == queued)
                {
                    return true;
                }
            }
        }

        /// <summary>
        /// Removes an owner FIFO that no request counts any more, so idle owners keep no queue
        /// state. Retirement is one atomic step from a zero count, so a FIFO is never revived:
        /// its remaining tokens are stale and a later request of the owner starts a new FIFO.
        /// A request counted concurrently keeps the FIFO alive.
        /// </summary>
        private void TryRetire(OwnerQueue owner)
        {
            if (Interlocked.CompareExchange(ref owner.Queued, OwnerQueue.RetiredCount, 0) != 0)
            {
                return;
            }
            Interlocked.Exchange(ref owner.Retired, 1);
            ((ICollection<KeyValuePair<string, OwnerQueue>>)m_owners).Remove(
                new KeyValuePair<string, OwnerQueue>(owner.Key, owner));
            // no admission can link into the FIFO any more: its entries go back to the pool
            owner.ReleaseRetired();
            if (Volatile.Read(ref m_hot.Count) == 0)
            {
                // nothing is queued: no dispatch pass will come to drop the stale tokens
                DiscardStaleTurns();
            }
        }

        /// <summary>
        /// Ends a selection that removed its head for good.
        /// </summary>
        private void EndSelection()
        {
            Changed();
            EndFifoSelection();
        }

        /// <summary>
        /// Lets the next global FIFO selection start. Weighted mode never sets the flag, and
        /// skipping the write keeps the line out of every worker's dispatch.
        /// </summary>
        private void EndFifoSelection()
        {
            if (!m_useFairScheduling)
            {
                Volatile.Write(ref m_selecting, 0);
            }
        }

        /// <summary>
        /// Whether the queue has stopped. A full fence orders it after a preceding link, so a
        /// request linked concurrently with the stop is either drained or taken back.
        /// </summary>
        /// <remarks>
        /// The fence is a barrier rather than an interlocked operation on the flag, which would
        /// take the flag's cache line exclusively on every admission and dispatch.
        /// </remarks>
        private bool IsStopped()
        {
            Interlocked.MemoryBarrier();
            return Volatile.Read(ref m_stopped) != 0;
        }

        /// <summary>
        /// Removes cancelled queued work before completing it outside the owner's gate.
        /// </summary>
        private void Cancel(Entry entry)
        {
            if (!TryUnlink(entry))
            {
                return;
            }
            Changed();
            Pulse();
            DisposeAndComplete(entry, StatusCodes.BadRequestCancelledByClient);
        }

        /// <summary>
        /// Returns the leases of a claimed entry and completes its request. The request is taken
        /// first: the disposal can return the entry to the pool.
        /// </summary>
        private void DisposeAndComplete(Entry entry, StatusCode status)
        {
            IEndpointIncomingRequest request = entry.Request;
            entry.Dispose();
            m_complete(request, status);
        }

        /// <summary>
        /// Drops the tokens of retired owners from the ready queue once no request is queued, so
        /// cancelled requests leave no scheduling state behind when no worker passes.
        /// </summary>
        private void DiscardStaleTurns()
        {
            bool stopped = Volatile.Read(ref m_stopped) != 0;
            int tokens = Volatile.Read(ref m_hot.ReadyCount);
            while (tokens-- > 0 && m_ready.TryDequeue(out OwnerQueue? owner))
            {
                Interlocked.Decrement(ref m_hot.ReadyCount);
                if (!stopped && Volatile.Read(ref owner.Retired) == 0)
                {
                    // a concurrent admission's token
                    EnqueueTurn(owner);
                }
            }
        }

        /// <summary>
        /// Coalesces execution releases without entering the queue gate on a provider callback.
        /// Other stages are fail-fast admission stages and never block a dequeue.
        /// </summary>
        private void OnCapacityAvailable(ResourceIsolationStage stage)
        {
            if (stage == ResourceIsolationStage.RequestExecution)
            {
                Changed();
                Pulse();
            }
        }

        /// <summary>
        /// Invalidates failed owner attempts, including releases concurrent with a selection.
        /// </summary>
        private void Changed()
        {
            Interlocked.Increment(ref m_hot.Version);
        }

        /// <summary>
        /// Retains at most one wake token and hands it to only one reader, never broadcasting.
        /// </summary>
        /// <remarks>
        /// Pulse runs on every admission, dispatch and capacity release. While a token is
        /// outstanding, or a reader is still looking for work, the call returns after a few
        /// reads: the looking reader sees the change, and a woken reader looks once it runs.
        /// A reader stops looking before its last look, and a change is published before its
        /// Pulse, so either the reader sees the change or the Pulse sees no reader looking.
        /// </remarks>
        private void Pulse()
        {
            if (Volatile.Read(ref m_hot.Count) > 0 && Volatile.Read(ref m_stopped) == 0 &&
                Volatile.Read(ref m_hot.Spinning) == 0 &&
                m_wake.TryIssue())
            {
                Interlocked.Increment(ref m_hot.WakeSignals);
            }
        }

        /// <summary>
        /// Looks for a request for a short while before the reader parks, as long as fewer
        /// than <see cref="MaxSpinningReaders"/> readers do so. A look is only taken when the
        /// queue changed since <paramref name="version"/>.
        /// </summary>
        /// <remarks>
        /// <see cref="SpinWait"/> yields the processor after a few iterations, so a spinning
        /// reader does not hold back threads that have work, and it reaches GC safe points.
        /// </remarks>
        private bool TrySpinDequeue(long version, [NotNullWhen(true)] out Entry? entry)
        {
            entry = null;
            long budget = SpinDuration;
            if (budget <= 0 || Volatile.Read(ref m_hot.Spinning) >= MaxSpinningReaders)
            {
                return false;
            }
            // While spins keep running out, only an occasional reader probes whether spinning
            // pays off again.
            if (Volatile.Read(ref m_hot.SpinScore) <= 0 &&
                (Interlocked.Increment(ref m_hot.SpinProbes) & (kSpinProbeInterval - 1)) != 0)
            {
                return false;
            }
            try
            {
                SpinDequeue(ref version, out entry);
            }
            catch
            {
                // A failed admission must not leave the reader counted: Pulse would wake
                // nobody for good. The failure's own Pulse was skipped while it was counted.
                Interlocked.Decrement(ref m_hot.Spinning);
                Pulse();
                throw;
            }
            // Pulses were skipped while this reader was counted: it looks once more after it
            // stopped, or wakes the next reader for what is left behind the request it took.
            Interlocked.Decrement(ref m_hot.Spinning);
            if (entry != null)
            {
                Pulse();
                return true;
            }
            return TryDequeue(out entry);
        }

        /// <summary>
        /// Counts the reader as spinning and looks for a request until the spin budget runs
        /// out; the caller ends the count.
        /// </summary>
        private void SpinDequeue(ref long version, out Entry? entry)
        {
            entry = null;
            long budget = SpinDuration;
            if (Interlocked.Increment(ref m_hot.Spinning) <= MaxSpinningReaders)
            {
                long start = Stopwatch.GetTimestamp();
                var spinner = new SpinWait();
                do
                {
#if NETCOREAPP3_0_OR_GREATER
                    spinner.SpinOnce(sleep1Threshold: -1);
#else
                    // never the Sleep(1) that SpinWait reaches after 20 iterations
                    if (spinner.NextSpinWillYield)
                    {
                        Thread.Yield();
                    }
                    else
                    {
                        spinner.SpinOnce();
                    }
#endif
                    long current = Volatile.Read(ref m_hot.Version);
                    if (current != version)
                    {
                        version = current;
                        if (Volatile.Read(ref m_stopped) != 0 || TryDequeue(out entry))
                        {
                            break;
                        }
                    }
                }
                while (Stopwatch.GetTimestamp() - start < budget);

                // A spin that found work earns more spinning than one that ran out costs, so
                // readers keep spinning while at least a third of the spins find work. The
                // score is a heuristic; a lost update between readers does not matter.
                int score = Volatile.Read(ref m_hot.SpinScore);
                Volatile.Write(
                    ref m_hot.SpinScore,
                    entry != null ? Math.Min(kMaxSpinScore, score + 2) : Math.Max(0, score - 1));
            }
        }

        /// <summary>
        /// The longest time, in <see cref="Stopwatch"/> ticks, a reader looks for a request
        /// before it parks; zero parks at once. 5 microseconds: longer spins found no more work under
        /// load and cost CPU at moderate load.
        /// </summary>
        internal long SpinDuration { get; set; } = Stopwatch.Frequency / 200_000;

        /// <summary>
        /// The number of readers that look for a request at once before they park: one per
        /// eight processors. With fewer, a spinning reader takes a processor the receive loops
        /// need, so readers park at once.
        /// </summary>
        internal int MaxSpinningReaders { get; set; } = Environment.ProcessorCount / 8;

        /// <summary>
        /// Gets how much recent spins paid off: zero while they ran out, so that readers park
        /// at once except for an occasional probe.
        /// </summary>
        internal int SpinScore => Volatile.Read(ref m_hot.SpinScore);

        /// <summary>
        /// The highest <see cref="SpinScore"/>, which a new queue starts with.
        /// </summary>
        internal const int kMaxSpinScore = 16;

        /// <summary>
        /// While <see cref="SpinScore"/> is zero, one reader in this many spins as a probe;
        /// a power of two.
        /// </summary>
        private const int kSpinProbeInterval = 16;

        /// <summary>
        /// Gets the number of parked readers, as a snapshot.
        /// </summary>
        internal int ParkedReaderCount => m_wake.ParkedCount;

        /// <summary>
        /// Owns the admission leases for one request through queueing, execution and parking.
        /// </summary>
        /// <remarks>
        /// Entries are pooled by their queue. An entry counts its references: one for the
        /// request, from admission until <see cref="Dispose"/>, one from linking into an owner
        /// FIFO until it is no longer the FIFO's sentinel or the FIFO retires (which also keeps a
        /// claimed-elsewhere entry until a selection drops it), one while it is in the
        /// returned-head list, and one taken by a dispatch that keeps using the entry after the request may have
        /// completed (<see cref="AddReference"/>). The last release returns it to the pool.
        /// The request reference is released once per admission: a second
        /// <see cref="Dispose"/> before the entry is admitted again does nothing.
        /// </remarks>
        internal sealed class Entry : QueueNode, IDisposable
        {
            /// <summary>
            /// Creates an empty pooled entry of a queue.
            /// </summary>
            internal Entry(FairRequestQueue queue)
            {
                m_queue = queue;
                Request = null!;
                Owner = null!;
                m_registrationState = (int)RegistrationState.Disposed;
            }

            /// <summary>
            /// Prepares a pooled entry for a request; the admission acquires its stages into
            /// the holds. The admission holds the request reference.
            /// </summary>
            internal void Initialize(
                IEndpointIncomingRequest request,
                ResourceIsolationOwner owner,
                CancellationToken cancellationToken)
            {
                Request = request;
                Owner = owner;
                CancellationToken = cancellationToken;
                m_references = 1;
                m_registrationState = (int)RegistrationState.None;
            }

            /// <summary>
            /// Takes a reference that keeps the entry from being reused, for a dispatch that
            /// still uses it after the request may have completed and disposed it. Released
            /// with <see cref="ReleaseReference"/>.
            /// </summary>
            internal void AddReference()
            {
                Interlocked.Increment(ref m_references);
            }

            /// <summary>
            /// Releases a reference; the last one returns the entry to its queue's pool.
            /// </summary>
            internal void ReleaseReference()
            {
                int references = Interlocked.Decrement(ref m_references);
                if (references > 0)
                {
                    return;
                }
                Debug.Assert(references == 0, "An entry reference was released twice.");
                if (references < 0)
                {
                    return;
                }
                // drop what the request referenced, so a pooled entry keeps nothing alive
                Request = null!;
                Owner = null!;
                CancellationToken = default;
                AdmissionEvidence = null;
                EnqueueTimestamp = 0;
                Sequence = 0;
                m_ownerQueue = null;
                m_registration = default;
                Next = null;
                SlotHold = default;
                CostHold = default;
                m_queue.m_entries.Return(this);
            }

            /// <summary>
            /// Gets or sets the <see cref="Stopwatch"/> time the request was admitted, or 0
            /// when it was not measured. Set before the entry is linked.
            /// </summary>
            internal long EnqueueTimestamp { get; set; }

            /// <summary>
            /// The queue slot while the request is queued, then its execution capacity,
            /// released on park or completion. A dispatch acquires the execution stage
            /// before it returns the queue slot, so both are never held once dispatched
            /// (<see cref="ReplaceQueueSlot"/>).
            /// </summary>
            /// <remarks>
            /// The parked-request slot of a parkable request is held by its
            /// <see cref="RequestParkSink"/>, like its retained cost, so that the entries of
            /// other requests do not grow.
            /// </remarks>
            internal StageHold SlotHold;

            /// <summary>
            /// Retained decoded-request cost.
            /// </summary>
            internal StageHold CostHold;

            /// <summary>
            /// Gets the admitted request.
            /// </summary>
            public IEndpointIncomingRequest Request { get; private set; }

            /// <summary>
            /// Gets the immutable classification that owns this entry's leases.
            /// </summary>
            public ResourceIsolationOwner Owner { get; private set; }

            /// <summary>
            /// Gets the caller-controlled request lifetime.
            /// </summary>
            public CancellationToken CancellationToken { get; private set; }

            /// <summary>
            /// The evidence the provider derived <see cref="Owner"/> from, or <c>null</c>
            /// when every revalidation must run in full. Set before the entry is linked.
            /// </summary>
            internal ResourceIsolationAdmissionEvidence? AdmissionEvidence { get; set; }

            /// <summary>
            /// Gets or sets the owning FIFO while linked; written under that FIFO's gate.
            /// </summary>
            internal OwnerQueue? OwnerQueue
            {
                get => Volatile.Read(ref m_ownerQueue);
                set => Volatile.Write(ref m_ownerQueue, value);
            }

            /// <summary>
            /// Gets or sets the admission order, assigned when first linked.
            /// </summary>
            internal long Sequence { get; set; }

            /// <summary>
            /// <see cref="Linked"/> while queued; claimed exactly once by selection,
            /// cancellation or stop with <see cref="TryClaim"/>.
            /// </summary>
            internal int State;

            /// <summary>
            /// The value of <see cref="State"/> while the entry is linked in an owner FIFO.
            /// </summary>
            internal const int Linked = 1;

            /// <summary>
            /// Claims a linked entry; only one claimant succeeds per link.
            /// </summary>
            internal bool TryClaim()
            {
                return Interlocked.CompareExchange(ref State, 0, Linked) == Linked;
            }

            /// <summary>
            /// Checks whether dispatch may use the existing classification.
            /// </summary>
            public bool IsCurrent()
            {
                return StatusCode.IsGood(GetRevalidationStatus());
            }

            /// <summary>
            /// Gets the dispatch validity result without renewing classification or leases.
            /// </summary>
            public StatusCode GetRevalidationStatus()
            {
                return m_queue.GetRevalidationStatus(this);
            }

            /// <summary>
            /// Returns execution capacity exactly once, including when the request parks.
            /// </summary>
            public void ReleaseExecution()
            {
                if (SlotHold.Stage == ResourceIsolationStage.RequestExecution)
                {
                    SlotHold.Release(m_queue, ResourceIsolationStage.RequestExecution, Owner, 1);
                }
            }

            /// <summary>
            /// Returns the queue slot of a dispatched request and holds its execution stage,
            /// acquired into <paramref name="execution"/>, in its place.
            /// </summary>
            /// <remarks>
            /// Called by the dispatch that claimed the entry, before the entry is handed on:
            /// nothing else releases its stages meanwhile.
            /// </remarks>
            internal void ReplaceQueueSlot(ref StageHold execution)
            {
                ReleaseQueueLease();
                SlotHold.MoveFrom(ref execution);
            }

            /// <summary>
            /// Replaces the decoded-request cost of a request that parked without its decoded
            /// payload (<see cref="RequestParkSink.ReleasesPayload"/>) with a charge for what it
            /// still retains (<see cref="RequestParkSink.RetainedCost"/>); its parked slot stays
            /// held. When that charge cannot be admitted the request keeps its full cost.
            /// </summary>
            /// <remarks>
            /// Runs on the worker after the park, while the handler may complete and dispose
            /// the entry on another thread: a charge admitted after the disposal is returned
            /// here, and every release happens at most once. The charge is held by the sink, so
            /// that the entries of other requests do not grow.
            /// </remarks>
            public void ReleaseRequestCost(RequestParkSink parkSink)
            {
                long retained = parkSink.RetainedCost;
                if (retained <= 0 || retained >= m_queue.m_requestCost)
                {
                    return;
                }
                if (!m_queue.TryAcquire(
                    ResourceIsolationStage.RequestQueueBytes, Owner, retained, ref parkSink.RetainedCostHold))
                {
                    return;
                }
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref m_registrationState) == (int)RegistrationState.Disposed)
                {
                    // the entry was disposed while the charge was admitted
                    parkSink.RetainedCostHold.Release(
                        m_queue, ResourceIsolationStage.RequestQueueBytes, Owner, retained);
                    return;
                }
                CostHold.Release(m_queue, ResourceIsolationStage.RequestQueueBytes, Owner, m_queue.m_requestCost);
            }

            /// <summary>
            /// Unregisters cancellation and returns all remaining admission leases.
            /// </summary>
            public void Dispose()
            {
                var prior = (RegistrationState)Interlocked.Exchange(
                    ref m_registrationState, (int)RegistrationState.Disposed);
                if (prior == RegistrationState.Disposed)
                {
                    return;
                }
                if (prior == RegistrationState.Registered)
                {
                    m_registration.Dispose();
                }
                // the queue slot, or the execution stage once dispatched; both count 1
                SlotHold.Release(m_queue, SlotHold.Stage, Owner, 1);
                CostHold.Release(m_queue, ResourceIsolationStage.RequestQueueBytes, Owner, m_queue.m_requestCost);
                if (Request is IParkableIncomingRequest { ParkSink: { } parkSink })
                {
                    parkSink.ParkedHold.Release(m_queue, ResourceIsolationStage.ParkedRequest, Owner, 1);
                    if (parkSink.RetainedCost > 0)
                    {
                        parkSink.RetainedCostHold.Release(
                            m_queue, ResourceIsolationStage.RequestQueueBytes, Owner, parkSink.RetainedCost);
                    }
                }
                ReleaseReference();
            }

            /// <summary>
            /// Returns the queue slot without releasing the retained-request footprint.
            /// </summary>
            private void ReleaseQueueLease()
            {
                if (SlotHold.Stage == ResourceIsolationStage.RequestQueue)
                {
                    SlotHold.Release(m_queue, ResourceIsolationStage.RequestQueue, Owner, 1);
                }
            }

            /// <summary>
            /// Registers removal safely even when cancellation runs before registration returns.
            /// </summary>
            internal void RegisterCancellation()
            {
                // a static callback with the entry as state: no delegate per request.
                CancellationTokenRegistration registration = CancellationToken.Register(
                    static state =>
                    {
                        var entry = (Entry)state!;
                        entry.m_queue.Cancel(entry);
                    },
                    this);
                m_registration = registration;

                // published unless the entry was disposed meanwhile, possibly by the
                // callback running inside Register; the registration is ours to end then.
                if (Interlocked.CompareExchange(
                    ref m_registrationState,
                    (int)RegistrationState.Registered,
                    (int)RegistrationState.None) != (int)RegistrationState.None)
                {
                    registration.Dispose();
                }
            }

            /// <summary>
            /// Queue that controls ordering and classification validity.
            /// </summary>
            private readonly FairRequestQueue m_queue;

            /// <summary>
            /// The owning FIFO while linked.
            /// </summary>
            private OwnerQueue? m_ownerQueue;

            /// <summary>
            /// Registration owned until disposal starts; published by
            /// <see cref="m_registrationState"/>.
            /// </summary>
            private CancellationTokenRegistration m_registration;

            /// <summary>
            /// A <see cref="RegistrationState"/>, stored as an <see cref="int"/> so that
            /// <see cref="Interlocked"/> can change it; an entry needs no lock object.
            /// </summary>
            private int m_registrationState;

            /// <summary>
            /// The references that keep the entry from returning to the pool.
            /// </summary>
            private int m_references;

            /// <summary>
            /// Who owns the cancellation registration of an entry.
            /// </summary>
            private enum RegistrationState
            {
                /// <summary>
                /// Not registered yet.
                /// </summary>
                None,

                /// <summary>
                /// Registered; disposal ends the registration.
                /// </summary>
                Registered,

                /// <summary>
                /// Disposal started; a registration made afterwards is ended by its maker.
                /// </summary>
                Disposed
            }
        }

        /// <summary>
        /// One admission stage held by an entry: a reservation of a provider that admits by
        /// value, or the lease of any other provider. The stage, owner and amount are the
        /// entry's. Released exactly once, also when releases race. Lives in a field of its
        /// entry (or of the request's park sink) and is never copied; a stage acquired into a
        /// local hold moves into the field with <see cref="MoveFrom"/>.
        /// </summary>
        internal struct StageHold
        {
            /// <summary>
            /// The stage last set, also once released.
            /// </summary>
            public readonly ResourceIsolationStage Stage => m_stage;

            /// <summary>
            /// Holds a reservation. The entry is not shared while a stage is set.
            /// </summary>
            public void Set(ResourceIsolationStage stage, in ResourceIsolationReservation reservation)
            {
                m_stage = stage;
                m_reserved = reservation.Reserved;
                m_accountingClass = reservation.AccountingClass;
                Volatile.Write(ref m_state, reservation.Accounting);
            }

            /// <summary>
            /// Holds a provider lease. The entry is not shared while a stage is set.
            /// </summary>
            public void Set(ResourceIsolationStage stage, IDisposable lease)
            {
                m_stage = stage;
                Volatile.Write(ref m_state, lease);
            }

            /// <summary>
            /// Takes over the stage of another hold, which is left empty; this hold must be
            /// empty. Neither hold is shared meanwhile.
            /// </summary>
            public void MoveFrom(ref StageHold other)
            {
                m_stage = other.m_stage;
                m_reserved = other.m_reserved;
                m_accountingClass = other.m_accountingClass;
                Volatile.Write(ref m_state, Interlocked.Exchange(ref other.m_state, null));
            }

            /// <summary>
            /// Returns the stage if it is still held; only the first call releases it.
            /// </summary>
            public void Release(
                FairRequestQueue queue,
                ResourceIsolationStage stage,
                ResourceIsolationOwner owner,
                long amount)
            {
                object? state = Interlocked.Exchange(ref m_state, null);
                if (state == null)
                {
                    return;
                }
                if (queue.m_reservations == null)
                {
                    ((IDisposable)state).Dispose();
                    return;
                }
                queue.m_reservations.Release(
                    stage, owner, amount, new ResourceIsolationReservation(state, m_accountingClass, m_reserved));
            }

            /// <summary>
            /// The provider's accounting state of a reservation or the lease, null once released.
            /// </summary>
            private object? m_state;
            private long m_reserved;
            private ResourceIsolationClass m_accountingClass;
            private ResourceIsolationStage m_stage;
        }

        /// <summary>
        /// A node of an owner's intrusive FIFO; queued entries are the nodes.
        /// </summary>
        internal class QueueNode
        {
            /// <summary>
            /// The next node, written by the admission that linked it; null at the end of the
            /// list and once the node left the FIFO.
            /// </summary>
            internal QueueNode? Next;
        }

        /// <summary>
        /// A scheduling FIFO and its weighted turn. Global FIFO mode shares one instance across
        /// all resource-accounting owners.
        /// </summary>
        /// <remarks>
        /// Admissions append wait-free (an intrusive multi-producer queue: exchange the tail,
        /// then link the previous tail to the entry; the entries themselves are the nodes, so
        /// queueing allocates nothing). Selections unlink the head under the FIFO's gate, the
        /// FIFO object itself, so they never race each other; an admission never waits for it.
        /// A head whose execution admission failed is older than every request still in the
        /// FIFO; it goes to a small sorted list under the same gate that is served first.
        /// Entries claimed elsewhere (cancelled or taken back on stop) stay in place and are
        /// dropped when they reach the head.
        /// <para>
        /// The last taken entry stays the FIFO's sentinel. The FIFO holds a reference to every
        /// entry it links (<see cref="Entry.AddReference"/>) and releases it once the entry is no
        /// longer the sentinel, or when the FIFO retires, so entries return to the pool. No
        /// admission compares against a node it read earlier, so a reused entry cannot be
        /// mistaken for its former self (no ABA): a compare-and-swap of the tail would install
        /// a stale successor when the node it read returned to the tail in the meantime.
        /// </para>
        /// A turn is a set of tokens in the queue's ready queue: one per queued request, up to
        /// the owner's weight. Each token taken dispatches one request, and the owner queues for
        /// its next turn when the last token of the turn is taken.
        /// <para>
        /// A FIFO is retired when its last request leaves it, so an owner whose requests do
        /// not overlap creates one for each request. It therefore allocates as little as
        /// possible: it is the first sentinel of its own list, and the returned-head list is
        /// created when a head first returns.
        /// </para>
        /// </remarks>
        internal sealed class OwnerQueue : QueueNode
        {
            /// <summary>
            /// Creates an empty FIFO for a scheduling key.
            /// </summary>
            public OwnerQueue(string key, int weight)
            {
                Key = key;
                Weight = weight;
                m_head = m_tail = this;
            }

            /// <summary>
            /// The scheduling key the FIFO is registered under.
            /// </summary>
            public string Key { get; }

            /// <summary>
            /// The owner's configured scheduling weight.
            /// </summary>
            public int Weight { get; }

            /// <summary>
            /// The current turn, changed atomically: the tokens still in the ready queue (high
            /// 32 bits) and the tokens granted in the turn, at most the weight (low 32 bits).
            /// </summary>
            public long Turn;

            /// <summary>
            /// Linked requests plus admissions about to link, changed atomically. While it is
            /// not zero the FIFO is not retired; <see cref="RetiredCount"/> once retired.
            /// </summary>
            public int Queued;

            /// <summary>
            /// The value of <see cref="Queued"/> of a retired FIFO, which no admission can count.
            /// </summary>
            public const int RetiredCount = int.MinValue / 2;

            /// <summary>
            /// The capacity version of the last unsuccessful admission.
            /// </summary>
            public long LastAttempt = -1;

            /// <summary>
            /// 1 once the FIFO is retired for good; its tokens are stale.
            /// </summary>
            public int Retired;

            /// <summary>
            /// Appends a newly admitted entry; the FIFO takes a reference to it.
            /// </summary>
            /// <remarks>
            /// Wait-free: the exchange orders the admissions, and the link to the previous tail
            /// is written afterwards. Until it is written the entry is counted but not visible,
            /// which selection already allows for. The previous tail cannot leave the FIFO, and
            /// so cannot be reused, before the link is written: a selection stops at a node
            /// without a successor, and a retirement waits for the link (see
            /// <see cref="ReleaseRetired"/>).
            /// </remarks>
            public void Enqueue(Entry entry)
            {
                entry.AddReference();
                entry.Next = null;
                QueueNode previous = Interlocked.Exchange(ref m_tail, entry);
                Volatile.Write(ref previous.Next, entry);
            }

            /// <summary>
            /// Puts a head whose admission failed back in front of the FIFO, in admission order;
            /// the FIFO takes a reference to it.
            /// </summary>
            public void Return(Entry entry)
            {
                lock (this)
                {
                    if (m_released)
                    {
                        // The FIFO retired while the head was on its way back: a cancellation
                        // claimed it and dropped the last count. Nothing serves the list any
                        // more, so it keeps no reference.
                        return;
                    }
                    entry.AddReference();
                    m_returned ??= [];
                    int index = m_returned.Count;
                    while (index > 0 && m_returned[index - 1].Sequence > entry.Sequence)
                    {
                        index--;
                    }
                    m_returned.Insert(index, entry);
                    Volatile.Write(ref m_returnedCount, m_returned.Count);
                }
            }

            /// <summary>
            /// Claims the oldest linked returned head, if any.
            /// </summary>
            public bool TryTakeReturned([NotNullWhen(true)] out Entry? entry)
            {
                entry = null;
                while (Volatile.Read(ref m_returnedCount) != 0)
                {
                    Entry? candidate = null;
                    lock (this)
                    {
                        // null once the FIFO retired
                        if (m_returned is { Count: > 0 })
                        {
                            candidate = m_returned[0];
                            m_returned.RemoveAt(0);
                        }
                        Volatile.Write(ref m_returnedCount, m_returned?.Count ?? 0);
                    }
                    if (candidate == null)
                    {
                        return false;
                    }
                    bool claimed = candidate.TryClaim();
                    // the list's reference; a claimed entry is still held by its request
                    candidate.ReleaseReference();
                    if (claimed)
                    {
                        entry = candidate;
                        return true;
                    }
                }
                return false;
            }

            /// <summary>
            /// Claims the oldest linked entry of the FIFO, if any. Entries claimed elsewhere are
            /// dropped on the way.
            /// </summary>
            /// <remarks>
            /// The claim is made under the gate, while the entry is the FIFO's sentinel and the
            /// FIFO still holds its reference: once the gate is left, a later selection or the
            /// FIFO's retirement can release that reference, and a cancelled entry would go back
            /// to the pool and could be linked again for another request before this claim.
            /// </remarks>
            public bool TryTakeQueued([NotNullWhen(true)] out Entry? entry)
            {
                entry = null;
                while (true)
                {
                    // A look without the gate that only skips it while the FIFO is empty. The
                    // head is read again, so a sentinel that left meanwhile is not mistaken for it.
                    QueueNode current = Volatile.Read(ref m_head);
                    if (Volatile.Read(ref current.Next) == null &&
                        ReferenceEquals(current, Volatile.Read(ref m_head)))
                    {
                        return false;
                    }
                    QueueNode head;
                    Entry candidate;
                    bool claimed;
                    lock (this)
                    {
                        head = m_head;
                        QueueNode? next = Volatile.Read(ref head.Next);
                        if (next == null)
                        {
                            // empty, or the next admission has not written its link yet
                            return false;
                        }
                        Volatile.Write(ref m_head, next);
                        candidate = (Entry)next;
                        claimed = candidate.TryClaim();
                    }
                    // The old sentinel left the FIFO: unlink it, so a long-lived former entry
                    // (a held Publish) does not keep every later entry of the owner reachable.
                    Volatile.Write(ref head.Next, null);
                    if (head is Entry sentinel)
                    {
                        sentinel.ReleaseReference();
                    }
                    if (claimed)
                    {
                        entry = candidate;
                        return true;
                    }
                }
            }

            /// <summary>
            /// Drops the entries still linked in a retired FIFO and its returned heads, which no
            /// admission can add to any more, and the FIFO's sentinel, so they return to the pool.
            /// </summary>
            /// <remarks>
            /// An admission whose request was cancelled can lose its count before it has written
            /// its link, so the FIFO can retire while an append is still in progress. The tail is
            /// swapped for a detached node, so a later append cannot reach the FIFO's entries,
            /// and the walk waits at each node for the link of an append that already swapped the
            /// tail: no entry goes back to the pool while an append still writes into it. A head
            /// still on its way back sees the FIFO released and is not kept.
            /// </remarks>
            public void ReleaseRetired()
            {
                QueueNode node;
                QueueNode last;
                List<Entry>? returned;
                lock (this)
                {
                    node = m_head;
                    last = Interlocked.Exchange(ref m_tail, s_retiredTail);
                    Volatile.Write(ref m_head, this);
                    returned = m_returned;
                    m_returned = null;
                    Volatile.Write(ref m_returnedCount, 0);
                    m_released = true;
                }
                var spinner = new SpinWait();
                while (!ReferenceEquals(node, last))
                {
                    QueueNode? next = Volatile.Read(ref node.Next);
                    if (next == null)
                    {
                        // an append swapped the tail but has not written this link yet
                        spinner.SpinOnce();
                        continue;
                    }
                    Release(node);
                    node = next;
                }
                Release(node);
                if (returned != null)
                {
                    foreach (Entry entry in returned)
                    {
                        entry.ReleaseReference();
                    }
                }
            }

            /// <summary>
            /// Unlinks a node of a retired FIFO and drops the FIFO's reference to an entry.
            /// </summary>
            private static void Release(QueueNode node)
            {
                Volatile.Write(ref node.Next, null);
                if (node is Entry entry)
                {
                    entry.ReleaseReference();
                }
            }

            /// <summary>
            /// The tail of every retired FIFO: an append that lost its count to a cancellation
            /// before it swapped the tail links its (already claimed) entry here, out of reach of
            /// the retired FIFO's entries. The node is never read.
            /// </summary>
            private static readonly QueueNode s_retiredTail = new();

            private QueueNode m_head;
            private QueueNode m_tail;
            private List<Entry>? m_returned;
            private int m_returnedCount;
            private bool m_released;
        }

        /// <summary>
        /// Shared admission provider borrowed for the lifetime of this queue.
        /// </summary>
        private readonly IServerResourceIsolationProvider m_provider;

        /// <summary>
        /// The provider when it admits by value, so that an entry holds its stages without
        /// one lease object each.
        /// </summary>
        private readonly IResourceIsolationReservations? m_reservations;

        /// <summary>
        /// Physical queue count envelope.
        /// </summary>
        private readonly int m_maxQueuedRequests;

        /// <summary>
        /// The entries returned by completed requests, reused by later admissions.
        /// </summary>
        private readonly ObjectPool<Entry> m_entries;

        /// <summary>
        /// The number of entries allocated when the pool had none.
        /// </summary>
        private int m_allocatedEntries;

        /// <summary>
        /// Conservative retained footprint charged for each admitted request.
        /// </summary>
        private readonly long m_requestCost;

        /// <summary>
        /// Whether requests are grouped into weighted owner FIFOs rather than one global FIFO.
        /// </summary>
        private readonly bool m_useFairScheduling;

        /// <summary>
        /// Whether parkable requests reserve an independent parked slot.
        /// </summary>
        private readonly bool m_decoupleHeldPublishRequests;

        /// <summary>
        /// Reports terminal outcomes outside queue and provider gates.
        /// </summary>
        private readonly Action<IEndpointIncomingRequest, StatusCode> m_complete;

        /// <summary>
        /// Takes the admission timestamp of an entry, or returns 0 when time in queue
        /// is not measured; null when the owner does not measure it.
        /// </summary>
        private readonly Func<long>? m_enqueueTimestamp;

        /// <summary>
        /// Scheduling FIFOs retained while nonempty, keyed by owner in weighted mode
        /// or by the empty string for global FIFO mode.
        /// </summary>
        private readonly ConcurrentDictionary<string, OwnerQueue> m_owners = new(StringComparer.Ordinal);

        /// <summary>
        /// Turn tokens in round-robin order; a token of a retired FIFO is skipped.
        /// </summary>
        private readonly ConcurrentQueue<OwnerQueue> m_ready = new();

        /// <summary>
        /// Single coalesced wake token; a successful dispatch passes it to another reader.
        /// </summary>
        private readonly WorkerWakeSignal m_wake = new();

        /// <summary>
        /// 1 while a selected head is undergoing provider admission; only global FIFO mode
        /// waits for it, weighted mode selects concurrently.
        /// </summary>
        private int m_selecting;

        /// <summary>
        /// 1 once admissions and dispatch have stopped.
        /// </summary>
        private int m_stopped;

        /// <summary>
        /// Counters changed by every admission and dispatch.
        /// </summary>
        private HotCounters m_hot;

        /// <summary>
        /// The counters that every admission and dispatch changes, each on a cache line of its
        /// own, so that changing one does not evict the others, or the queue's read-mostly
        /// fields, from the caches of the other cores.
        /// </summary>
        [StructLayout(LayoutKind.Explicit, Size = 8 * kLine)]
        private struct HotCounters
        {
            /// <summary>
            /// Number of linked requests.
            /// </summary>
            [FieldOffset(1 * kLine)]
            public int Count;

            /// <summary>
            /// Number of turn tokens in the ready queue, at least the number dequeuable.
            /// </summary>
            [FieldOffset(2 * kLine)]
            public int ReadyCount;

            /// <summary>
            /// Atomic generation shared by queue mutations and execution-capacity releases.
            /// </summary>
            [FieldOffset(3 * kLine)]
            public long Version;

            /// <summary>
            /// Admission order of the last linked request.
            /// </summary>
            [FieldOffset(4 * kLine)]
            public long Sequence;

            /// <summary>
            /// Number of readers looking for a request before they park.
            /// </summary>
            [FieldOffset(5 * kLine)]
            public int Spinning;

            /// <summary>
            /// Diagnostic count of reader wake signals issued.
            /// </summary>
            [FieldOffset(6 * kLine)]
            public long WakeSignals;

            /// <summary>
            /// How much recent spins paid off, between zero and <see cref="kMaxSpinScore"/>.
            /// </summary>
            [FieldOffset(7 * kLine)]
            public int SpinScore;

            /// <summary>
            /// Readers that considered a probe spin while <see cref="SpinScore"/> was zero.
            /// </summary>
            [FieldOffset((7 * kLine) + sizeof(int))]
            public int SpinProbes;
        }

        /// <summary>
        /// The distance that keeps two counters off a shared cache line, including the
        /// adjacent line that some processors fetch in pairs.
        /// </summary>
        private const int kLine = 128;
    }
}
