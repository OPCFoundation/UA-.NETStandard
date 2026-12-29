// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server;

namespace Opc.Ua.Redundancy.Server
{
    /// <summary>
    /// Shared key/value backed <see cref="ISubscriptionStore"/> for HotAndMirrored/Transparent subscription state
    /// synchronization.
    /// </summary>
    /// <remarks>
    /// This store supports OPC 10000-4 §6.6.2.4.4 and §6.6.2.4.5.5 by mirroring subscription definitions,
    /// retransmission state for <c>Republish</c>, and continuation-point envelopes (§6.6.2.2). Continuation
    /// mirroring is envelope-only: the opaque continuation token, owner SessionId, kind, and expiry metadata are
    /// persisted so a backup can reject, release, or correlate the token, but Browse/Query/History continuation
    /// enumerator internals owned by a local node manager remain process-local runtime state and are not resumed by
    /// this store. The retransmission mirror includes prebatched messages awaiting first Publish,
    /// but not the underlying monitored-item queues.
    /// </remarks>
    public sealed class SharedKeyValueSubscriptionStore :
        ISubscriptionStore,
        ISubscriptionRetransmissionCommitStore,
        IContinuationPointStore,
        IAsyncDisposable
    {
        /// <summary>
        /// Creates a subscription definition store over a shared key/value backend.
        /// </summary>
        /// <param name="store">The shared key/value backend.</param>
        /// <param name="context">The message context for encoding.</param>
        /// <param name="protector">
        /// Optional record protector applied to every encoded subscription entry; defaults to pass-through.
        /// </param>
        /// <param name="logger">Optional logger for asynchronous mirror failures.</param>
        public SharedKeyValueSubscriptionStore(
            ISharedKeyValueStore store,
            IServiceMessageContext context,
            IRecordProtector? protector = null,
            ILogger<SharedKeyValueSubscriptionStore>? logger = null)
        {
            m_store = store ?? throw new ArgumentNullException(nameof(store));
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            m_protector = protector ?? NullRecordProtector.Instance;
            m_logger = logger;
            m_definitionCache = s_definitionCaches.GetValue(store, static _ => new SharedDefinitionCache());
            m_channel = Channel.CreateBounded<MirrorCommand>(new BoundedChannelOptions(ChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });
            m_drainTask = Task.Run(DrainAsync);
        }

        /// <inheritdoc/>
        public async ValueTask<bool> StoreSubscriptionsAsync(
            IEnumerable<IStoredSubscription> subscriptions,
            CancellationToken cancellationToken = default)
        {
            if (subscriptions == null)
            {
                throw new ArgumentNullException(nameof(subscriptions));
            }

            var snapshot = subscriptions.Select(CloneSubscription).ToList();
            var liveIds = new HashSet<uint>();
            foreach (StoredSubscription subscription in snapshot)
            {
                if (!liveIds.Add(subscription.Id))
                {
                    throw new ArgumentException(
                        "The subscription snapshot contains duplicate subscription ids.",
                        nameof(subscriptions));
                }
                ValidateSnapshotSubscription(subscription, nameof(subscriptions));
            }

            await m_definitionCache.SnapshotCommitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var generation = Guid.NewGuid();
                foreach (StoredSubscription subscription in snapshot)
                {
                    string key = SnapshotGenerationKeyFor(generation, subscription.Id);
                    await m_store
                        .SetAsync(
                            key,
                            m_protector.Protect(
                                RecordProtectionContext.Create("subscription", key), Encode(subscription)),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                string manifestKey = SnapshotManifestKey();
                await m_store
                    .SetAsync(
                        manifestKey,
                        m_protector.Protect(
                            RecordProtectionContext.Create("subscription-manifest", manifestKey),
                            EncodeSnapshotManifest(generation, (uint)snapshot.Count)),
                        cancellationToken)
                    .ConfigureAwait(false);

                // Keep prior generations so readers that captured an older manifest can complete safely.
                // Reclamation requires reader pinning or an external retention policy.
                foreach (uint subscriptionId in m_definitionCache.ReplaceAll(snapshot, liveIds))
                {
                    DeleteRetransmissionState(subscriptionId);
                }
            }
            finally
            {
                m_definitionCache.SnapshotCommitLock.Release();
            }

            return true;
        }

        /// <inheritdoc/>
        public async ValueTask<RestoreSubscriptionResult> RestoreSubscriptionsAsync(
            CancellationToken cancellationToken = default)
        {
            string manifestKey = SnapshotManifestKey();
            (bool foundManifest, ByteString protectedManifest) = await m_store
                .TryGetAsync(manifestKey, cancellationToken)
                .ConfigureAwait(false);

            Dictionary<uint, StoredSubscription> restored;
            if (foundManifest)
            {
                if (!m_protector.TryUnprotect(
                        RecordProtectionContext.Create("subscription-manifest", manifestKey),
                        protectedManifest,
                        out ByteString manifestPayload) ||
                    manifestPayload.IsNull)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecurityChecksFailed,
                        "The persisted subscription snapshot manifest could not be authenticated.");
                }
                SnapshotManifest manifest = DecodeSnapshotManifest(manifestPayload);
                restored = await ReadSnapshotAsync(
                    SnapshotGenerationPrefixFor(manifest.Generation),
                    manifest.RecordCount,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                restored = await ReadSnapshotAsync(Prefix, null, cancellationToken).ConfigureAwait(false);
            }

            List<StoredSubscription> subscriptions = [.. restored.Values.OrderBy(static subscription => subscription.Id)];
            m_definitionCache.ReplaceAll(subscriptions);

            return new RestoreSubscriptionResult(true, subscriptions);
        }

        /// <inheritdoc/>
        IDataChangeMonitoredItemQueue ISubscriptionStore.RestoreDataChangeMonitoredItemQueue(uint monitoredItemId)
        {
            return null!;
        }

        /// <inheritdoc/>
        IEventMonitoredItemQueue ISubscriptionStore.RestoreEventMonitoredItemQueue(uint monitoredItemId)
        {
            return null!;
        }

        /// <inheritdoc/>
        ValueTask<IDataChangeMonitoredItemQueue?> ISubscriptionStore.RestoreDataChangeMonitoredItemQueueAsync(
            uint monitoredItemId,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <inheritdoc/>
        ValueTask<IEventMonitoredItemQueue?> ISubscriptionStore.RestoreEventMonitoredItemQueueAsync(
            uint monitoredItemId,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <inheritdoc/>
        public async ValueTask OnSubscriptionRestoreCompleteAsync(
            Dictionary<uint, ArrayOf<uint>> createdSubscriptions,
            CancellationToken cancellationToken = default)
        {
            if (createdSubscriptions == null)
            {
                throw new ArgumentNullException(nameof(createdSubscriptions));
            }

            List<StoredSubscription> restoredSubscriptions = m_definitionCache
                .CloneWhere([.. createdSubscriptions.Keys]);
            await StoreSubscriptionsAsync(restoredSubscriptions, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask<SubscriptionRetransmissionState?> LoadRetransmissionStateAsync(
            uint subscriptionId,
            CancellationToken cancellationToken = default)
        {
            string stateKey = RetransmissionStateKeyFor(subscriptionId);
            RetransmissionBase? initial;
            lock (m_retransmissionLock)
            {
                m_retransmissionBases.TryGetValue(subscriptionId, out initial);
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (bool found, ByteString value) = await m_store.TryGetAsync(stateKey, cancellationToken)
                    .ConfigureAwait(false);
                RetransmissionManifest? manifest = found ? DecodeRetransmissionState(stateKey, value) : null;
                if (found && manifest == null)
                {
                    return null;
                }

                if (manifest != null)
                {
                    bool complete = await ReadRetransmissionMessagesAsync(subscriptionId, manifest, cancellationToken)
                        .ConfigureAwait(false);
                    // A writer may have retired a captured version, or migrated the legacy
                    // prefix during its scan. Never return the remaining subset.
                    if (!complete || manifest.Legacy)
                    {
                        (_, ByteString current) = await m_store.TryGetAsync(stateKey, cancellationToken)
                            .ConfigureAwait(false);
                        if (current != value)
                        {
                            continue;
                        }
                        if (!complete)
                        {
                            return null;
                        }
                    }
                }

                lock (m_retransmissionLock)
                {
                    // A promoted replica must commit against the state it actually restored.
                    // Do not roll back a local commit that completed during this read.
                    m_retransmissionBases.TryGetValue(subscriptionId, out RetransmissionBase? current);
                    if (current == initial && (current == null || current.Record != value))
                    {
                        m_retransmissionBases[subscriptionId] = new RetransmissionBase(value);
                    }
                }
                return manifest?.State;
            }
        }

        private async ValueTask<bool> ReadRetransmissionMessagesAsync(
            uint subscriptionId,
            RetransmissionManifest manifest,
            CancellationToken cancellationToken)
        {
            var messages = new List<NotificationMessage>(manifest.Versions.Count);
            if (manifest.Legacy)
            {
                await foreach (KeyValuePair<string, ByteString> pair in m_store
                    .ScanAsync(RetransmissionMessagePrefixFor(subscriptionId), cancellationToken)
                    .ConfigureAwait(false))
                {
                    NotificationMessage? message = ReadMessage(pair.Key, pair.Value);
                    if (message != null &&
                        pair.Key == RetransmissionMessageKeyFor(subscriptionId, message.SequenceNumber))
                    {
                        manifest.Versions.Add(message.SequenceNumber, Guid.Empty);
                        messages.Add(message);
                    }
                }
            }
            else
            {
                foreach (KeyValuePair<uint, Guid> entry in manifest.Versions)
                {
                    string key = RetransmissionMessageKeyFor(subscriptionId, entry.Key, entry.Value);
                    (bool found, ByteString value) = await m_store.TryGetAsync(key, cancellationToken)
                        .ConfigureAwait(false);
                    NotificationMessage? message = found ? ReadMessage(key, value) : null;
                    if (message == null || message.SequenceNumber != entry.Key)
                    {
                        return false;
                    }
                    messages.Add(message);
                }
            }

            // oldest first: sequence numbers roll over (Part 4 7.38), so order them by their
            // distance below the next sequence number rather than by value.
            uint nextSequenceNumber = manifest.State.NextSequenceNumber;
            if (nextSequenceNumber != 0)
            {
                messages.Sort((left, right) =>
                    unchecked(nextSequenceNumber - right.SequenceNumber).CompareTo(
                        unchecked(nextSequenceNumber - left.SequenceNumber)));
            }
            else
            {
                messages.Sort(static (left, right) => left.SequenceNumber.CompareTo(right.SequenceNumber));
            }
            manifest.State.SentMessages = [.. messages];
            return true;

            NotificationMessage? ReadMessage(string key, ByteString record)
            {
                return m_protector.TryUnprotect(
                    RecordProtectionContext.Create("subscription-retransmission-message", key),
                    record, out ByteString payload)
                    ? DecodeNotificationMessage(payload, manifest.NamespaceUris, manifest.ServerUris)
                    : null;
            }
        }

        /// <inheritdoc/>
        public void StoreRetransmissionState(
            uint subscriptionId,
            uint nextSequenceNumber,
            ArrayOf<NotificationMessage> sentMessages)
        {
            lock (m_retransmissionLock)
            {
                RetransmissionBatch batch = GetPendingState(subscriptionId);
                batch.ReplaceAll = true;
                batch.Messages.Clear();
                batch.Deletes.Clear();
                batch.ApplyDelta(nextSequenceNumber, sentMessages, []);
            }

            SignalDrain();
        }

        /// <inheritdoc/>
        public void StoreRetransmissionStateDelta(
            uint subscriptionId,
            uint nextSequenceNumber,
            ArrayOf<NotificationMessage> addedMessages,
            ArrayOf<uint> removedSequenceNumbers)
        {
            lock (m_retransmissionLock)
            {
                GetPendingState(subscriptionId).ApplyDelta(nextSequenceNumber, addedMessages, removedSequenceNumbers);
            }

            SignalDrain();
        }

        /// <inheritdoc/>
        public void CommitRetransmissionState(
            uint subscriptionId,
            uint nextSequenceNumber,
            ArrayOf<NotificationMessage> addedMessages,
            ArrayOf<uint> removedSequenceNumbers,
            uint firstUnsentSequenceNumber,
            IReadOnlyDictionary<uint, ArrayOf<int>>? optionalNotificationIndices)
        {
            lock (m_retransmissionLock)
            {
                RetransmissionBatch batch = GetPendingState(subscriptionId);
                batch.ApplyDelta(nextSequenceNumber, addedMessages, removedSequenceNumbers);
                batch.SendState = new SendState(firstUnsentSequenceNumber, optionalNotificationIndices);
            }

            SignalDrain();
        }

        /// <inheritdoc/>
        public void StoreFirstUnsentSequenceNumber(
            uint subscriptionId,
            uint nextSequenceNumber,
            uint firstUnsentSequenceNumber)
        {
            StoreSendState(subscriptionId, nextSequenceNumber, firstUnsentSequenceNumber, null);
        }

        /// <inheritdoc/>
        public void StoreSendState(
            uint subscriptionId,
            uint nextSequenceNumber,
            uint firstUnsentSequenceNumber,
            IReadOnlyDictionary<uint, ArrayOf<int>>? optionalNotificationIndices)
        {
            CommitRetransmissionState(
                subscriptionId, nextSequenceNumber, [], [], firstUnsentSequenceNumber, optionalNotificationIndices);
        }

        /// <summary>
        /// Flushes queued retransmission mirror commands.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        internal async ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await m_channel.Writer
                .WriteAsync(new MirrorCommand(completion), cancellationToken)
                .ConfigureAwait(false);
            await completion.Task.ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            m_channel.Writer.TryComplete();
            m_drainCts.Cancel();
            try
            {
                await m_drainTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            m_drainCts.Dispose();
        }

        private RetransmissionBatch GetPendingState(uint subscriptionId)
        {
            if (!m_pendingRetransmission.TryGetValue(subscriptionId, out RetransmissionBatch? state))
            {
                state = new RetransmissionBatch(subscriptionId);
                m_pendingRetransmission[subscriptionId] = state;
            }
            return state;
        }

        /// <inheritdoc/>
        public void AcknowledgeNotification(uint subscriptionId, uint sequenceNumber)
        {
            lock (m_retransmissionLock)
            {
                RetransmissionBatch batch = GetPendingState(subscriptionId);
                batch.Messages.Remove(sequenceNumber);
                batch.Deletes.Add(sequenceNumber);
            }

            SignalDrain();
        }

        /// <inheritdoc/>
        public void StoreContinuationPoint(ContinuationPointEnvelope envelope)
        {
            if (envelope == null)
            {
                throw new ArgumentNullException(nameof(envelope));
            }

            lock (m_continuationPointLock)
            {
                string key = ContinuationPointKeyFor(envelope.OwnerSessionId, envelope.Id);
                m_pendingContinuationPointStores[key] = envelope;
                m_pendingContinuationPointDeletes.Remove(
                    key);
            }

            SignalDrain();
        }

        /// <inheritdoc/>
        public void RemoveContinuationPoint(NodeId ownerSessionId, Guid id)
        {
            if (ownerSessionId.IsNull)
            {
                return;
            }

            string key = ContinuationPointKeyFor(ownerSessionId, id);
            lock (m_continuationPointLock)
            {
                m_pendingContinuationPointStores.Remove(key);
                m_pendingContinuationPointDeletes.Add(key);
            }

            SignalDrain();
        }

        /// <inheritdoc/>
        public async ValueTask<ArrayOf<ContinuationPointEnvelope>> LoadContinuationPointsAsync(
            NodeId ownerSessionId,
            CancellationToken cancellationToken = default)
        {
            if (ownerSessionId.IsNull)
            {
                return [];
            }

            var envelopes = new List<ContinuationPointEnvelope>();
            string prefix = ContinuationPointPrefixFor(ownerSessionId);
            string legacyHistoryPrefix = prefix + "1/";
            bool legacyHistoryFound = false;
            await foreach (KeyValuePair<string, ByteString> pair in m_store
                .ScanAsync(prefix, cancellationToken)
                .ConfigureAwait(false))
            {
                if (pair.Key.StartsWith(legacyHistoryPrefix, StringComparison.Ordinal))
                {
                    // History-kind records are no longer written: history continuation points
                    // are persisted only by IHistoryContinuationPointStore. Drop old ones.
                    lock (m_continuationPointLock)
                    {
                        m_pendingContinuationPointDeletes.Add(pair.Key);
                    }
                    legacyHistoryFound = true;
                    continue;
                }
                if (m_protector.TryUnprotect(
                    RecordProtectionContext.Create("subscription-continuation", pair.Key),
                    pair.Value,
                    out ByteString payload))
                {
                    ContinuationPointEnvelope? envelope = DecodeContinuationPointEnvelope(payload);
                    if (envelope != null)
                    {
                        envelopes.Add(envelope);
                    }
                }
            }
            if (legacyHistoryFound)
            {
                SignalDrain();
            }
            return [.. envelopes];
        }

        private void SignalDrain()
        {
            if (m_channel.Writer.TryWrite(MirrorCommand.Signal))
            {
                return;
            }

            if (Interlocked.Exchange(ref m_overflowWarningWritten, 1) == 0)
            {
                m_logger?.SharedStateMirrorChannelFull();
            }
        }

        private void DeleteRetransmissionState(uint subscriptionId)
        {
            lock (m_retransmissionLock)
            {
                m_pendingRetransmission[subscriptionId] = new RetransmissionBatch(subscriptionId)
                {
                    ClearRequested = true,
                    ReplaceAll = true,
                    SendState = new SendState(0, null)
                };
            }

            SignalDrain();
        }

        private async Task DrainAsync()
        {
            try
            {
                await foreach (MirrorCommand command in m_channel.Reader
                    .ReadAllAsync(m_drainCts.Token)
                    .ConfigureAwait(false))
                {
                    try
                    {
                        await DrainPendingAsync(m_drainCts.Token).ConfigureAwait(false);
                        command.Completion?.SetResult(true);
                    }
                    catch (OperationCanceledException) when (m_drainCts.IsCancellationRequested)
                    {
                        command.Completion?.SetCanceled();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        m_logger?.FailedToMirrorSubscriptionRetransmissionState(ex);
                        command.Completion?.SetException(ex);
                    }
                }
            }
            catch (OperationCanceledException) when (m_drainCts.IsCancellationRequested)
            {
            }
        }

        private async ValueTask DrainPendingAsync(CancellationToken cancellationToken)
        {
            List<RetransmissionBatch> batches = TakePendingBatches();
            for (int ii = 0; ii < batches.Count; ii++)
            {
                try
                {
                    await CommitBatchAsync(batches[ii], cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Requeue the failed batch and every batch not yet written.
                    for (int jj = ii; jj < batches.Count; jj++)
                    {
                        Requeue(batches[jj]);
                    }
                    throw;
                }
            }

            ContinuationPointBatch continuationPointBatch = TakePendingContinuationPointBatch();
            try
            {
                foreach (ContinuationPointEnvelope envelope in continuationPointBatch.Stores)
                {
                    string key = ContinuationPointKeyFor(
                        envelope.OwnerSessionId,
                        envelope.Id);
                    await m_store.SetAsync(
                            key,
                            m_protector.Protect(
                                RecordProtectionContext.Create("subscription-continuation", key),
                                EncodeContinuationPointEnvelope(envelope)),
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                foreach (string key in continuationPointBatch.Deletes)
                {
                    await m_store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                Requeue(continuationPointBatch);
                throw;
            }
        }

        private List<RetransmissionBatch> TakePendingBatches()
        {
            lock (m_retransmissionLock)
            {
                List<RetransmissionBatch> batches = [.. m_pendingRetransmission.Values];
                m_pendingRetransmission.Clear();
                return batches;
            }
        }

        private async ValueTask CommitBatchAsync(RetransmissionBatch batch, CancellationToken cancellationToken)
        {
            uint id = batch.SubscriptionId;
            string stateKey = RetransmissionStateKeyFor(id);
            RetransmissionBase basis = await GetRetransmissionBaseAsync(id, stateKey, cancellationToken)
                .ConfigureAwait(false);
            ByteString expected = basis.Record;
            if (expected.IsNull && !batch.NextSequenceNumber.HasValue)
            {
                // An acknowledgement alone must not create a state with Next = 0.
                lock (m_retransmissionLock)
                {
                    if (m_retransmissionBases.TryGetValue(id, out RetransmissionBase? current) && current == basis)
                    {
                        m_retransmissionBases.Remove(id);
                    }
                }
                return;
            }

            RetransmissionManifest? previous = expected.IsNull ? null : DecodeRetransmissionState(stateKey, expected);
            if (!expected.IsNull && previous == null)
            {
                m_logger?.FailedToMirrorSubscriptionRetransmissionState(
                    new ServiceResultException(StatusCodes.BadDecodingError, "Invalid retransmission manifest."));
                return;
            }

            if (previous != null && (previous.Legacy || (!batch.ReplaceAll && !HasCompatibleTables(previous))))
            {
                // Rewrite legacy payloads once, or remap indices when a promoted replica
                // uses different namespace/server tables. Normal deltas read no payloads.
                if (!await ReadRetransmissionMessagesAsync(id, previous, cancellationToken).ConfigureAwait(false))
                {
                    m_logger?.FailedToMirrorSubscriptionRetransmissionState(
                        new ServiceResultException(StatusCodes.BadDecodingError, "Incomplete retransmission state."));
                    return;
                }
                if (!batch.ReplaceAll)
                {
                    foreach (NotificationMessage message in previous.State.SentMessages)
                    {
                        if (!batch.Deletes.Contains(message.SequenceNumber))
                        {
                            batch.Messages.TryAdd(message.SequenceNumber, message);
                        }
                    }
                }
            }

            var generation = Guid.NewGuid();
            Dictionary<uint, Guid> versions = previous?.Versions ?? [];
            List<string> retired = ApplyVersions(batch, generation, versions);

            // The protected state is the only commit point. Stage changes under fresh
            // keys, including replacements that reuse a retained sequence number.
            ByteString replacement = default;
            var staged = new List<string>(batch.Messages.Count);
            var operations = new List<Task>(batch.Messages.Count);
            foreach (NotificationMessage message in batch.Messages.Values)
            {
                string key = RetransmissionMessageKeyFor(id, message.SequenceNumber, generation);
                staged.Add(key);
                operations.Add(StageMessageAsync(key, message, cancellationToken));
            }
            try
            {
                await RunBatchOperationsAsync(operations).ConfigureAwait(false);
                if (!batch.ClearRequested || batch.NextSequenceNumber.HasValue)
                {
                    uint next = batch.NextSequenceNumber ?? previous!.State.NextSequenceNumber;
                    SendState send = batch.SendState ?? new SendState(
                        previous?.State.FirstUnsentSequenceNumber ?? 0, previous?.State.OptionalNotificationIndices);
                    replacement = m_protector.Protect(
                        RecordProtectionContext.Create("subscription-retransmission-state", stateKey),
                        EncodeRetransmissionState(generation, next, send, versions));
                }
            }
            catch
            {
                await DeleteVersionsAsync(staged, cancellationToken).ConfigureAwait(false);
                throw;
            }

            bool committed;
            try
            {
                committed = await m_store.CompareAndSwapAsync(stateKey, expected, replacement, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (NotSupportedException ex)
            {
                // Retrying cannot add atomic publication to an eventual-only backend.
                await DeleteVersionsAsync(staged, cancellationToken).ConfigureAwait(false);
                m_logger?.FailedToMirrorSubscriptionRetransmissionState(ex);
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // A lost reply need not mean a failed commit. Never delete versions
                // whose publication is uncertain or retry against a newer writer's state.
                (_, ByteString current) = await m_store.TryGetAsync(stateKey, cancellationToken).ConfigureAwait(false);
                if (current != replacement)
                {
                    if (current != expected)
                    {
                        m_logger?.FailedToMirrorSubscriptionRetransmissionState(ex);
                        return;
                    }
                    // Reclaim these only once a retry has won against the same base.
                    (basis.Unconfirmed ??= []).AddRange(staged);
                    throw;
                }
                committed = true;
            }
            if (!committed)
            {
                await DeleteVersionsAsync(staged, cancellationToken).ConfigureAwait(false);
                m_logger?.FailedToMirrorSubscriptionRetransmissionState(
                    new ServiceResultException(StatusCodes.BadInvalidState, "The retransmission state changed."));
                return;
            }

            lock (m_retransmissionLock)
            {
                if (replacement.IsNull)
                {
                    m_retransmissionBases.Remove(id);
                }
                else
                {
                    m_retransmissionBases[id] = new RetransmissionBase(replacement);
                }
            }
            if (basis.Unconfirmed != null)
            {
                retired.AddRange(basis.Unconfirmed);
            }
            await DeleteVersionsAsync(retired, cancellationToken).ConfigureAwait(false);
        }

        private static List<string> ApplyVersions(
            RetransmissionBatch batch,
            Guid generation,
            Dictionary<uint, Guid> versions)
        {
            var retired = new List<string>();
            if (batch.ReplaceAll)
            {
                foreach (KeyValuePair<uint, Guid> entry in versions)
                {
                    retired.Add(RetransmissionMessageKeyFor(batch.SubscriptionId, entry.Key, entry.Value));
                }
                versions.Clear();
            }
            foreach (uint sequenceNumber in batch.Deletes)
            {
                if (versions.TryGetValue(sequenceNumber, out Guid previous))
                {
                    retired.Add(RetransmissionMessageKeyFor(batch.SubscriptionId, sequenceNumber, previous));
                    versions.Remove(sequenceNumber);
                }
            }
            foreach (uint sequenceNumber in batch.Messages.Keys)
            {
                if (versions.TryGetValue(sequenceNumber, out Guid previous))
                {
                    retired.Add(RetransmissionMessageKeyFor(batch.SubscriptionId, sequenceNumber, previous));
                }
                versions[sequenceNumber] = generation;
            }
            return retired;
        }

        private async ValueTask<RetransmissionBase> GetRetransmissionBaseAsync(
            uint subscriptionId,
            string stateKey,
            CancellationToken cancellationToken)
        {
            lock (m_retransmissionLock)
            {
                if (m_retransmissionBases.TryGetValue(subscriptionId, out RetransmissionBase? expected))
                {
                    return expected;
                }
            }

            (_, ByteString value) = await m_store.TryGetAsync(stateKey, cancellationToken).ConfigureAwait(false);
            lock (m_retransmissionLock)
            {
                if (!m_retransmissionBases.TryGetValue(subscriptionId, out RetransmissionBase? expected))
                {
                    expected = new RetransmissionBase(value);
                    m_retransmissionBases.Add(subscriptionId, expected);
                }
                return expected;
            }
        }

        private async Task StageMessageAsync(
            string key,
            NotificationMessage message,
            CancellationToken cancellationToken)
        {
            await m_store.SetAsync(
                key,
                m_protector.Protect(
                    RecordProtectionContext.Create("subscription-retransmission-message", key),
                    EncodeNotificationMessage(message)),
                cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask DeleteVersionsAsync(List<string> keys, CancellationToken cancellationToken)
        {
            foreach (string key in keys)
            {
                try
                {
                    await m_store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Unreferenced keys are harmless. Never replay a committed batch on cleanup failure.
                    m_logger?.FailedToMirrorSubscriptionRetransmissionState(ex);
                }
            }
        }

        private void Requeue(RetransmissionBatch batch)
        {
            lock (m_retransmissionLock)
            {
                RetransmissionBatch newer = GetPendingState(batch.SubscriptionId);
                if (!newer.ClearRequested)
                {
                    newer.NextSequenceNumber ??= batch.NextSequenceNumber;
                    newer.SendState ??= batch.SendState;
                    newer.ClearRequested = batch.ClearRequested;
                    if (!newer.ReplaceAll)
                    {
                        newer.ReplaceAll = batch.ReplaceAll;
                        foreach (NotificationMessage message in batch.Messages.Values)
                        {
                            if (!newer.Deletes.Contains(message.SequenceNumber))
                            {
                                newer.Messages.TryAdd(message.SequenceNumber, message);
                            }
                        }
                        foreach (uint sequenceNumber in batch.Deletes)
                        {
                            if (!newer.Messages.ContainsKey(sequenceNumber))
                            {
                                newer.Deletes.Add(sequenceNumber);
                            }
                        }
                    }
                }
            }

            SignalDrain();
        }

        private ContinuationPointBatch TakePendingContinuationPointBatch()
        {
            lock (m_continuationPointLock)
            {
                var batch = new ContinuationPointBatch(
                    [.. m_pendingContinuationPointStores.Values],
                    [.. m_pendingContinuationPointDeletes]);
                m_pendingContinuationPointStores.Clear();
                m_pendingContinuationPointDeletes.Clear();
                return batch;
            }
        }

        private void Requeue(ContinuationPointBatch batch)
        {
            lock (m_continuationPointLock)
            {
                foreach (ContinuationPointEnvelope envelope in batch.Stores)
                {
                    m_pendingContinuationPointStores[
                        ContinuationPointKeyFor(envelope.OwnerSessionId, envelope.Id)] = envelope;
                }
                foreach (string key in batch.Deletes)
                {
                    m_pendingContinuationPointDeletes.Add(key);
                }
            }

            SignalDrain();
        }

        /// <summary>
        /// Computes the shared-store key for a subscription definition.
        /// </summary>
        /// <param name="subscriptionId">The subscription id.</param>
        /// <returns>The store key.</returns>
        internal static string KeyFor(uint subscriptionId)
        {
            return Prefix + subscriptionId.ToString("D", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Gets the key that atomically commits the current subscription snapshot generation.
        /// </summary>
        /// <returns>The manifest key.</returns>
        internal static string SnapshotManifestKey()
        {
            return DefinitionSnapshotManifestKey;
        }

        /// <summary>
        /// Gets the root prefix containing immutable subscription snapshot generations.
        /// </summary>
        /// <returns>The generation root prefix.</returns>
        internal static string SnapshotGenerationRootPrefix()
        {
            return DefinitionSnapshotGenerationPrefix;
        }

        /// <summary>
        /// Gets the prefix containing records for one subscription snapshot generation.
        /// </summary>
        /// <param name="generation">The snapshot generation.</param>
        /// <returns>The generation prefix.</returns>
        internal static string SnapshotGenerationPrefixFor(Guid generation)
        {
            return DefinitionSnapshotGenerationPrefix +
                generation.ToString("N", System.Globalization.CultureInfo.InvariantCulture) +
                "/";
        }

        /// <summary>
        /// Gets the key for one subscription record in an immutable snapshot generation.
        /// </summary>
        /// <param name="generation">The snapshot generation.</param>
        /// <param name="subscriptionId">The subscription id.</param>
        /// <returns>The generation record key.</returns>
        internal static string SnapshotGenerationKeyFor(Guid generation, uint subscriptionId)
        {
            return SnapshotGenerationPrefixFor(generation) +
                subscriptionId.ToString("D", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Computes the shared-store key for a subscription retransmission state record.
        /// </summary>
        /// <param name="subscriptionId">The subscription id.</param>
        /// <returns>The store key.</returns>
        internal static string RetransmissionStateKeyFor(uint subscriptionId)
        {
            return RetransmissionPrefix +
                subscriptionId.ToString("D", System.Globalization.CultureInfo.InvariantCulture) +
                "/state";
        }

        /// <summary>
        /// Computes the shared-store key for a retransmission notification message.
        /// </summary>
        /// <param name="subscriptionId">The subscription id.</param>
        /// <param name="sequenceNumber">The notification message sequence number.</param>
        /// <returns>The store key.</returns>
        internal static string RetransmissionMessageKeyFor(uint subscriptionId, uint sequenceNumber)
        {
            return RetransmissionMessagePrefixFor(subscriptionId) +
                sequenceNumber.ToString("D10", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string RetransmissionMessageKeyFor(uint subscriptionId, uint sequenceNumber, Guid generation)
        {
            // Staged keys must be outside the prefix scanned by a legacy reader.
            return generation == Guid.Empty
                ? RetransmissionMessageKeyFor(subscriptionId, sequenceNumber)
                : RetransmissionPrefix +
                    subscriptionId.ToString("D", System.Globalization.CultureInfo.InvariantCulture) +
                    "/payload/" + generation.ToString("N", System.Globalization.CultureInfo.InvariantCulture) +
                    "/" + sequenceNumber.ToString("D10", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Computes the shared-store key for a continuation-point envelope.
        /// </summary>
        /// <param name="ownerSessionId">The session id that owns the continuation point.</param>
        /// <param name="id">The continuation-point identifier.</param>
        /// <returns>The store key.</returns>
        internal static string ContinuationPointKeyFor(
            NodeId ownerSessionId,
            Guid id)
        {
            return ContinuationPointPrefixFor(ownerSessionId) +
                BrowseContinuationPointKind.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "/" +
                id.ToString("N", System.Globalization.CultureInfo.InvariantCulture);
        }

        private async ValueTask<Dictionary<uint, StoredSubscription>> ReadSnapshotAsync(
            string keyPrefix,
            uint? expectedRecordCount,
            CancellationToken cancellationToken)
        {
            var restored = new Dictionary<uint, StoredSubscription>();
            await foreach (KeyValuePair<string, ByteString> pair in m_store
                .ScanAsync(keyPrefix, cancellationToken)
                .ConfigureAwait(false))
            {
                if (!TryParseSubscriptionKey(pair.Key, keyPrefix, out uint subscriptionId))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError,
                        "The persisted subscription key is malformed.");
                }
                if (!m_protector.TryUnprotect(
                        RecordProtectionContext.Create("subscription", pair.Key), pair.Value, out ByteString payload) ||
                    payload.IsNull)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecurityChecksFailed,
                        "The persisted subscription record could not be authenticated.");
                }

                StoredSubscription subscription = Decode(payload);
                ValidatePersistedSubscription(subscriptionId, subscription);
                if (restored.ContainsKey(subscriptionId))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadDecodingError,
                        "The persisted subscription snapshot contains duplicate records.");
                }
                restored.Add(subscriptionId, subscription);
            }

            if (expectedRecordCount.HasValue && (uint)restored.Count != expectedRecordCount.Value)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "The persisted subscription snapshot is incomplete.");
            }

            return restored;
        }

        private static bool TryParseSubscriptionKey(
            string key,
            string keyPrefix,
            out uint subscriptionId)
        {
            subscriptionId = 0;
            if (!key.StartsWith(keyPrefix, StringComparison.Ordinal) || key.Length == keyPrefix.Length)
            {
                return false;
            }

            for (int ii = keyPrefix.Length; ii < key.Length; ii++)
            {
                char character = key[ii];
                if (character is < '0' or > '9')
                {
                    return false;
                }

                uint digit = (uint)(character - '0');
                if (subscriptionId > (uint.MaxValue - digit) / 10)
                {
                    return false;
                }
                subscriptionId = (subscriptionId * 10) + digit;
            }

            return string.Equals(
                key,
                keyPrefix + subscriptionId.ToString("D", System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        }

        private static void ValidateSnapshotSubscription(StoredSubscription subscription, string parameterName)
        {
            if (!HasValidMonitoredItemIdentities(subscription.Id, subscription.MonitoredItems))
            {
                throw new ArgumentException(
                    "The subscription snapshot contains invalid monitored-item identities.",
                    parameterName);
            }
        }

        private static void ValidatePersistedSubscription(uint subscriptionId, StoredSubscription subscription)
        {
            if (subscription.Id != subscriptionId)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "The persisted subscription id does not match its key.");
            }

            if (!HasValidMonitoredItemIdentities(subscriptionId, subscription.MonitoredItems))
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "The persisted subscription contains invalid monitored-item identities.");
            }
        }

        private static bool HasValidMonitoredItemIdentities(
            uint subscriptionId,
            IEnumerable<IStoredMonitoredItem> monitoredItems)
        {
            var monitoredItemIds = new HashSet<uint>();
            foreach (IStoredMonitoredItem monitoredItem in monitoredItems)
            {
                if (monitoredItem.SubscriptionId != subscriptionId ||
                    !monitoredItemIds.Add(monitoredItem.Id))
                {
                    return false;
                }
            }
            return true;
        }

        private static StoredSubscription CloneSubscription(IStoredSubscription subscription)
        {
            var state = subscription as IStoredSubscriptionState;
            return new StoredSubscription
            {
                Id = subscription.Id,
                IsDurable = subscription.IsDurable,
                PublishingEnabled = state?.PublishingEnabled ?? true,
                OwnerClientApplicationUri = state?.OwnerClientApplicationUri,
                LifetimeCounter = subscription.LifetimeCounter,
                MaxLifetimeCount = subscription.MaxLifetimeCount,
                MaxKeepaliveCount = subscription.MaxKeepaliveCount,
                MaxMessageCount = subscription.MaxMessageCount,
                MaxNotificationsPerPublish = subscription.MaxNotificationsPerPublish,
                PublishingInterval = subscription.PublishingInterval,
                Priority = subscription.Priority,
                LastSentMessage = subscription.LastSentMessage,
                SequenceNumber = subscription.SequenceNumber,
                UserIdentityToken = subscription.UserIdentityToken,
                SentMessages = subscription.SentMessages ?? [],
                MonitoredItems = subscription.MonitoredItems.Select(CloneMonitoredItem).ToList(),
                TriggeringLinks = (subscription as IStoredSubscriptionTriggering)?.TriggeringLinks
            };
        }

        private static StoredMonitoredItem CloneMonitoredItem(IStoredMonitoredItem item)
        {
            return new StoredMonitoredItem
            {
                IsRestored = item.IsRestored,
                IsDeleted = item.IsDeleted,
                IsDetached = item.IsDetached,
                IsTerminal = item is IStoredMonitoredItemInvalidation { IsTerminal: true },
                AlwaysReportUpdates = item.AlwaysReportUpdates,
                AttributeId = item.AttributeId,
                ClientHandle = item.ClientHandle,
                DiagnosticsMasks = item.DiagnosticsMasks,
                DiscardOldest = item.DiscardOldest,
                Encoding = item.Encoding,
                Id = item.Id,
                IndexRange = item.IndexRange,
                ParsedIndexRange = item.ParsedIndexRange,
                IsDurable = item.IsDurable,
                LastError = item.LastError,
                LastValue = item.LastValue,
                MonitoringMode = item.MonitoringMode,
                NodeId = item.NodeId,
                FilterToUse = item.FilterToUse,
                OriginalFilter = item.OriginalFilter,
                QueueSize = item.QueueSize,
                Range = item.Range,
                SamplingInterval = item.SamplingInterval,
                SourceSamplingInterval = item.SourceSamplingInterval,
                SubscriptionId = item.SubscriptionId,
                TimestampsToReturn = item.TimestampsToReturn,
                TypeMask = item.TypeMask,
                FilteredRetainConditionIds = item.FilteredRetainConditionIds
            };
        }

        private static async ValueTask RunBatchOperationsAsync(List<Task> operations)
        {
            if (operations.Count == 0)
            {
                return;
            }

            await Task.WhenAll(operations).ConfigureAwait(false);
        }

        private ByteString Encode(StoredSubscription subscription)
        {
            // Use the oldest capable format so unaffected subscriptions remain readable by older replicas.
            int version = subscription.TriggeringLinks is { Count: > 0 }
                ? TriggeringLinksDefinitionFormatVersion
                : OwnerStateDefinitionFormatVersion;
            if (subscription.MonitoredItems.Any(item => item is IStoredMonitoredItemInvalidation { IsTerminal: true }))
            {
                version = TerminalItemsDefinitionFormatVersion;
            }
            using var encoder = new BinaryEncoder(m_context);
            encoder.WriteInt32(null, version);
            encoder.WriteStringArray(null, m_context.NamespaceUris.ToArrayOf());
            encoder.WriteStringArray(null, m_context.ServerUris.ToArrayOf());
            EncodeSubscription(encoder, subscription, version);
            byte[]? buffer = encoder.CloseAndReturnBuffer();
            return buffer is null ? ByteString.Empty : ByteString.From(buffer);
        }

        private ByteString EncodeSnapshotManifest(Guid generation, uint recordCount)
        {
            using var encoder = new BinaryEncoder(m_context);
            encoder.WriteInt32(null, DefinitionSnapshotManifestFormatVersion);
            encoder.WriteByteString(null, ByteString.From(generation.ToByteArray()));
            encoder.WriteUInt32(null, recordCount);
            byte[]? buffer = encoder.CloseAndReturnBuffer();
            return buffer is null ? ByteString.Empty : ByteString.From(buffer);
        }

        private bool HasCompatibleTables(RetransmissionManifest manifest)
        {
            return m_context.NamespaceUris.ToArrayOf().Span.StartsWith(manifest.NamespaceUris!.ToArrayOf().Span) &&
                m_context.ServerUris.ToArrayOf().Span.StartsWith(manifest.ServerUris!.ToArrayOf().Span);
        }

        private RetransmissionManifest? DecodeRetransmissionState(string stateKey, ByteString value)
        {
            if (!m_protector.TryUnprotect(
                RecordProtectionContext.Create("subscription-retransmission-state", stateKey),
                value, out ByteString payload))
            {
                return null;
            }

            using var decoder = new BinaryDecoder(payload.ToArray(), m_context);
            int version = decoder.ReadInt32(null);
            if (version is < LegacyRetransmissionStateFormatVersion or > RetransmissionStateFormatVersion)
            {
                return null;
            }

            var manifest = new RetransmissionManifest { Legacy = version < RetransmissionStateFormatVersion };
            SubscriptionRetransmissionState state = manifest.State;
            state.NextSequenceNumber = decoder.ReadUInt32(null);
            if (version == LegacyRetransmissionStateFormatVersion)
            {
                return manifest;
            }

            manifest.NamespaceUris = CreateNamespaceTable(decoder.ReadStringArray(null));
            manifest.ServerUris = CreateStringTable(decoder.ReadStringArray(null));
            // Both trailing fields were optional in version 2.
            if (!manifest.Legacy || decoder.Position < payload.Length)
            {
                state.FirstUnsentSequenceNumber = decoder.ReadUInt32(null);
            }
            if (!manifest.Legacy || decoder.Position < payload.Length)
            {
                int count = decoder.ReadInt32(null);
                if (count < 0)
                {
                    return null;
                }
                if (count > 0)
                {
                    var indices = new Dictionary<uint, ArrayOf<int>>();
                    for (int ii = 0; ii < count; ii++)
                    {
                        indices.Add(decoder.ReadUInt32(null), decoder.ReadInt32Array(null));
                    }
                    state.OptionalNotificationIndices = indices;
                }
            }

            if (!manifest.Legacy)
            {
                _ = decoder.ReadGuid(null); // Unique commit identity, even for a send-state-only change.
                int count = decoder.ReadInt32(null);
                if (count < 0)
                {
                    return null;
                }
                for (int ii = 0; ii < count; ii++)
                {
                    uint sequenceNumber = decoder.ReadUInt32(null);
                    Guid generation = decoder.ReadGuid(null);
                    if (generation == Guid.Empty || !manifest.Versions.TryAdd(sequenceNumber, generation))
                    {
                        return null;
                    }
                }
                if (decoder.Position != payload.Length)
                {
                    return null;
                }
            }
            return manifest;
        }

        private ByteString EncodeRetransmissionState(
            Guid generation,
            uint nextSequenceNumber,
            SendState sendState,
            Dictionary<uint, Guid> versions)
        {
            using var encoder = new BinaryEncoder(m_context);
            encoder.WriteInt32(null, RetransmissionStateFormatVersion);
            encoder.WriteUInt32(null, nextSequenceNumber);
            encoder.WriteStringArray(null, m_context.NamespaceUris.ToArrayOf());
            encoder.WriteStringArray(null, m_context.ServerUris.ToArrayOf());
            encoder.WriteUInt32(null, sendState.FirstUnsentSequenceNumber);
            encoder.WriteInt32(null, sendState.OptionalNotificationIndices?.Count ?? 0);
            if (sendState.OptionalNotificationIndices is { Count: > 0 } indices)
            {
                foreach (KeyValuePair<uint, ArrayOf<int>> entry in indices)
                {
                    encoder.WriteUInt32(null, entry.Key);
                    encoder.WriteInt32Array(null, entry.Value);
                }
            }
            encoder.WriteGuid(null, generation);
            encoder.WriteInt32(null, versions.Count);
            foreach (KeyValuePair<uint, Guid> entry in versions)
            {
                encoder.WriteUInt32(null, entry.Key);
                encoder.WriteGuid(null, entry.Value);
            }
            byte[]? buffer = encoder.CloseAndReturnBuffer();
            return buffer is null ? ByteString.Empty : ByteString.From(buffer);
        }

        private ByteString EncodeNotificationMessage(NotificationMessage message)
        {
            using var encoder = new BinaryEncoder(m_context);
            encoder.WriteInt32(null, NotificationMessageFormatVersion);
            encoder.WriteEncodeable(null, message);
            byte[]? buffer = encoder.CloseAndReturnBuffer();
            return buffer is null ? ByteString.Empty : ByteString.From(buffer);
        }

        private ByteString EncodeContinuationPointEnvelope(ContinuationPointEnvelope envelope)
        {
            using var encoder = new BinaryEncoder(m_context);
            encoder.WriteInt32(null, ContinuationPointFormatVersion);
            encoder.WriteByteString(null, ByteString.From(envelope.Id.ToByteArray()));
            encoder.WriteNodeId(null, envelope.OwnerSessionId);
            encoder.WriteInt32(null, BrowseContinuationPointKind);
            encoder.WriteNodeId(null, envelope.BrowseNodeId);
            encoder.WriteBoolean(null, envelope.View != null);
            if (envelope.View != null)
            {
                encoder.WriteEncodeable(null, envelope.View);
            }
            encoder.WriteUInt32(null, envelope.MaxResultsToReturn);
            encoder.WriteEnumerated(null, envelope.BrowseDirection);
            encoder.WriteNodeId(null, envelope.ReferenceTypeId);
            encoder.WriteBoolean(null, envelope.IncludeSubtypes);
            encoder.WriteUInt32(null, envelope.NodeClassMask);
            encoder.WriteEnumerated(null, envelope.ResultMask);
            encoder.WriteInt32(null, envelope.Index);
            byte[]? buffer = encoder.CloseAndReturnBuffer();
            return buffer is null ? ByteString.Empty : ByteString.From(buffer);
        }

        private NotificationMessage DecodeNotificationMessage(
            ByteString payload,
            NamespaceTable? namespaceUris,
            StringTable? serverUris)
        {
            try
            {
                using var decoder = new BinaryDecoder(payload.ToArray(), m_context);
                int version = decoder.ReadInt32(null);
                if (version != NotificationMessageFormatVersion ||
                    namespaceUris == null ||
                    serverUris == null)
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError);
                }
                decoder.SetMappingTables(namespaceUris, serverUris);
                return decoder.ReadEncodeable<NotificationMessage>(null);
            }
            catch (Exception ex) when (ex is ServiceResultException or ArgumentException or InvalidOperationException)
            {
                using var decoder = new BinaryDecoder(payload.ToArray(), m_context);
                ArrayOf<string?> legacyNamespaceUris = decoder.ReadStringArray(null);
                ArrayOf<string?> legacyServerUris = decoder.ReadStringArray(null);
                decoder.SetMappingTables(
                    CreateNamespaceTable(legacyNamespaceUris),
                    CreateStringTable(legacyServerUris));
                return decoder.ReadEncodeable<NotificationMessage>(null);
            }
        }

        private ContinuationPointEnvelope? DecodeContinuationPointEnvelope(ByteString payload)
        {
            using var decoder = new BinaryDecoder(payload.ToArray(), m_context);
            int version = decoder.ReadInt32(null);
            if (version != ContinuationPointFormatVersion)
            {
                return null;
            }

            ByteString idBytes = decoder.ReadByteString(null);
            if (idBytes.Length != 16)
            {
                return null;
            }

            var id = new Guid(idBytes.ToArray());
            NodeId ownerSessionId = decoder.ReadNodeId(null);
            if (decoder.ReadInt32(null) != BrowseContinuationPointKind)
            {
                // A history-kind record written before history continuation points moved to
                // IHistoryContinuationPointStore. It never restored a cursor.
                return null;
            }
            return new ContinuationPointEnvelope
            {
                Id = id,
                OwnerSessionId = ownerSessionId,
                BrowseNodeId = decoder.ReadNodeId(null),
                View = decoder.ReadBoolean(null) ? decoder.ReadEncodeable<ViewDescription>(null) : null,
                MaxResultsToReturn = decoder.ReadUInt32(null),
                BrowseDirection = decoder.ReadEnumerated<BrowseDirection>(null),
                ReferenceTypeId = decoder.ReadNodeId(null),
                IncludeSubtypes = decoder.ReadBoolean(null),
                NodeClassMask = decoder.ReadUInt32(null),
                ResultMask = decoder.ReadEnumerated<BrowseResultMask>(null),
                Index = decoder.ReadInt32(null)
            };
        }

        private StoredSubscription Decode(ByteString payload)
        {
            using var decoder = new BinaryDecoder(payload.ToArray(), m_context);
            int version = decoder.ReadInt32(null);
            if (!IsSupportedDefinitionVersion(version))
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError, "Unsupported subscription record version.");
            }

            ArrayOf<string?> namespaceUris = decoder.ReadStringArray(null);
            ArrayOf<string?> serverUris = decoder.ReadStringArray(null);
            decoder.SetMappingTables(CreateNamespaceTable(namespaceUris), CreateStringTable(serverUris));
            StoredSubscription subscription = DecodeSubscription(decoder, version);
            if (decoder.Position != payload.Length)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "The persisted subscription record contains trailing data.");
            }
            return subscription;
        }

        private SnapshotManifest DecodeSnapshotManifest(ByteString payload)
        {
            using var decoder = new BinaryDecoder(payload.ToArray(), m_context);
            int version = decoder.ReadInt32(null);
            ByteString generationBytes = decoder.ReadByteString(null);
            uint recordCount = decoder.ReadUInt32(null);
            if (version != DefinitionSnapshotManifestFormatVersion ||
                generationBytes.Length != 16 ||
                decoder.Position != payload.Length)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "The persisted subscription snapshot manifest is malformed.");
            }

            return new SnapshotManifest(new Guid(generationBytes.ToArray()), recordCount);
        }

        private static void EncodeSubscription(
            BinaryEncoder encoder,
            StoredSubscription subscription,
            int version)
        {
            encoder.WriteUInt32(null, subscription.Id);
            encoder.WriteBoolean(null, subscription.IsDurable);
            encoder.WriteUInt32(null, subscription.LifetimeCounter);
            encoder.WriteUInt32(null, subscription.MaxLifetimeCount);
            encoder.WriteUInt32(null, subscription.MaxKeepaliveCount);
            encoder.WriteUInt32(null, subscription.MaxMessageCount);
            encoder.WriteUInt32(null, subscription.MaxNotificationsPerPublish);
            encoder.WriteDouble(null, subscription.PublishingInterval);
            encoder.WriteByte(null, subscription.Priority);
            encoder.WriteInt32(null, subscription.LastSentMessage);
            encoder.WriteUInt32(null, subscription.SequenceNumber);
            if (version >= OwnerStateDefinitionFormatVersion)
            {
                encoder.WriteBoolean(null, subscription.PublishingEnabled);
                encoder.WriteString(null, subscription.OwnerClientApplicationUri);
            }
            encoder.WriteExtensionObject(
                null,
                subscription.UserIdentityToken != null
                    ? new ExtensionObject(subscription.UserIdentityToken)
                    : ExtensionObject.Null);

            var items = subscription.MonitoredItems
                .Select(CloneMonitoredItem)
                .ToList();
            encoder.WriteInt32(null, items.Count);
            foreach (StoredMonitoredItem item in items)
            {
                EncodeMonitoredItem(encoder, item, version);
            }

            if (version >= TriggeringLinksDefinitionFormatVersion)
            {
                IReadOnlyDictionary<uint, IReadOnlyList<uint>>? triggeringLinks =
                    subscription.TriggeringLinks;
                encoder.WriteInt32(null, triggeringLinks?.Count ?? 0);
                if (triggeringLinks != null)
                {
                    foreach (KeyValuePair<uint, IReadOnlyList<uint>> link in triggeringLinks)
                    {
                        encoder.WriteUInt32(null, link.Key);
                        encoder.WriteUInt32Array(null, [.. link.Value ?? []]);
                    }
                }
            }
        }

        private static StoredSubscription DecodeSubscription(BinaryDecoder decoder, int version)
        {
            var subscription = new StoredSubscription
            {
                Id = decoder.ReadUInt32(null),
                IsDurable = decoder.ReadBoolean(null),
                LifetimeCounter = decoder.ReadUInt32(null),
                MaxLifetimeCount = decoder.ReadUInt32(null),
                MaxKeepaliveCount = decoder.ReadUInt32(null),
                MaxMessageCount = decoder.ReadUInt32(null),
                MaxNotificationsPerPublish = decoder.ReadUInt32(null),
                PublishingInterval = decoder.ReadDouble(null),
                Priority = decoder.ReadByte(null),
                LastSentMessage = decoder.ReadInt32(null),
                SequenceNumber = decoder.ReadUInt32(null),
                PublishingEnabled = true,
                SentMessages = []
            };
            if (version >= OwnerStateDefinitionFormatVersion)
            {
                subscription.PublishingEnabled = decoder.ReadBoolean(null);
                subscription.OwnerClientApplicationUri = decoder.ReadString(null);
            }

            ExtensionObject token = decoder.ReadExtensionObject(null);
            if (!token.IsNull &&
                token.TryGetValue(out IEncodeable? tokenBody) &&
                tokenBody is UserIdentityToken userIdentityToken)
            {
                subscription.UserIdentityToken = userIdentityToken;
            }

            int itemCount = decoder.ReadInt32(null);
            var items = new List<IStoredMonitoredItem>(itemCount);
            for (int ii = 0; ii < itemCount; ii++)
            {
                items.Add(DecodeMonitoredItem(decoder, version));
            }
            subscription.MonitoredItems = items;

            if (version >= TriggeringLinksDefinitionFormatVersion)
            {
                int linkCount = decoder.ReadInt32(null);
                if (linkCount > 0)
                {
                    var triggeringLinks = new Dictionary<uint, IReadOnlyList<uint>>(linkCount);
                    for (int ii = 0; ii < linkCount; ii++)
                    {
                        uint triggeringItemId = decoder.ReadUInt32(null);
                        ArrayOf<uint> linkedItemIds = decoder.ReadUInt32Array(null);
                        triggeringLinks[triggeringItemId] = linkedItemIds.IsNull
                            ? []
                            : linkedItemIds.Memory.ToArray();
                    }
                    subscription.TriggeringLinks = triggeringLinks;
                }
            }
            return subscription;
        }

        private static void EncodeMonitoredItem(
            BinaryEncoder encoder,
            StoredMonitoredItem item,
            int version)
        {
            encoder.WriteBoolean(null, item.IsRestored);
            encoder.WriteBoolean(null, item.AlwaysReportUpdates);
            encoder.WriteUInt32(null, item.AttributeId);
            encoder.WriteUInt32(null, item.ClientHandle);
            encoder.WriteEnumerated(null, item.DiagnosticsMasks);
            encoder.WriteBoolean(null, item.DiscardOldest);
            encoder.WriteQualifiedName(null, item.Encoding);
            encoder.WriteUInt32(null, item.Id);
            encoder.WriteString(null, item.IndexRange);
            encoder.WriteString(null, item.ParsedIndexRange.ToString());
            encoder.WriteBoolean(null, item.IsDurable);
            encoder.WriteStatusCode(null, item.LastError?.StatusCode ?? StatusCodes.Good);
            encoder.WriteDataValue(null, item.LastValue);
            encoder.WriteEnumerated(null, item.MonitoringMode);
            encoder.WriteNodeId(null, item.NodeId);
            EncodeFilter(encoder, item.FilterToUse);
            EncodeFilter(encoder, item.OriginalFilter);
            encoder.WriteUInt32(null, item.QueueSize);
            encoder.WriteDouble(null, item.Range);
            encoder.WriteDouble(null, item.SamplingInterval);
            encoder.WriteInt32(null, item.SourceSamplingInterval);
            encoder.WriteUInt32(null, item.SubscriptionId);
            encoder.WriteEnumerated(null, item.TimestampsToReturn);
            encoder.WriteInt32(null, item.TypeMask);
            if (version >= LifecycleStateDefinitionFormatVersion)
            {
                encoder.WriteBoolean(null, item.IsDeleted);
                encoder.WriteBoolean(null, item.IsDetached);
            }
            if (version >= FilteredRetainDefinitionFormatVersion)
            {
                encoder.WriteStringArray(null, item.FilteredRetainConditionIds);
            }
            if (version >= TerminalItemsDefinitionFormatVersion)
            {
                encoder.WriteBoolean(null, item.IsTerminal);
            }
        }

        private static StoredMonitoredItem DecodeMonitoredItem(BinaryDecoder decoder, int version)
        {
            var item = new StoredMonitoredItem
            {
                IsRestored = decoder.ReadBoolean(null),
                AlwaysReportUpdates = decoder.ReadBoolean(null),
                AttributeId = decoder.ReadUInt32(null),
                ClientHandle = decoder.ReadUInt32(null),
                DiagnosticsMasks = decoder.ReadEnumerated<DiagnosticsMasks>(null),
                DiscardOldest = decoder.ReadBoolean(null),
                Encoding = decoder.ReadQualifiedName(null),
                Id = decoder.ReadUInt32(null),
                IndexRange = decoder.ReadString(null) ?? string.Empty
            };

            string? rangeText = decoder.ReadString(null);
            item.ParsedIndexRange = string.IsNullOrEmpty(rangeText) ? NumericRange.Null : NumericRange.Parse(rangeText);
            item.IsDurable = decoder.ReadBoolean(null);
            StatusCode lastError = decoder.ReadStatusCode(null);
            item.LastError = lastError == StatusCodes.Good ? null! : new ServiceResult(lastError);
            item.LastValue = decoder.ReadDataValue(null);
            item.MonitoringMode = decoder.ReadEnumerated<MonitoringMode>(null);
            item.NodeId = decoder.ReadNodeId(null);

            item.FilterToUse = DecodeFilter(decoder);
            item.OriginalFilter = DecodeFilter(decoder);

            item.QueueSize = decoder.ReadUInt32(null);
            item.Range = decoder.ReadDouble(null);
            item.SamplingInterval = decoder.ReadDouble(null);
            item.SourceSamplingInterval = decoder.ReadInt32(null);
            item.SubscriptionId = decoder.ReadUInt32(null);
            item.TimestampsToReturn = decoder.ReadEnumerated<TimestampsToReturn>(null);
            item.TypeMask = decoder.ReadInt32(null);
            if (version >= LifecycleStateDefinitionFormatVersion)
            {
                item.IsDeleted = decoder.ReadBoolean(null);
                item.IsDetached = decoder.ReadBoolean(null);
            }
            if (version >= FilteredRetainDefinitionFormatVersion)
            {
                // the keys are written by the monitored item and never null.
                item.FilteredRetainConditionIds = decoder.ReadStringArray(null)!;
            }
            if (version >= TerminalItemsDefinitionFormatVersion)
            {
                item.IsTerminal = decoder.ReadBoolean(null);
            }
            return item;
        }

        private static void EncodeFilter(BinaryEncoder encoder, MonitoringFilter? filter)
        {
            switch (filter)
            {
                case null:
                    encoder.WriteInt32(null, FilterKindNone);
                    break;
                case DataChangeFilter dataChangeFilter:
                    encoder.WriteInt32(null, FilterKindDataChange);
                    encoder.WriteEncodeable(null, dataChangeFilter);
                    break;
                case EventFilter eventFilter:
                    encoder.WriteInt32(null, FilterKindEvent);
                    encoder.WriteEncodeable(null, eventFilter);
                    break;
                case AggregateFilter aggregateFilter:
                    encoder.WriteInt32(null, FilterKindAggregate);
                    encoder.WriteEncodeable(null, aggregateFilter);
                    break;
                default:
                    encoder.WriteInt32(null, FilterKindExtensionObject);
                    encoder.WriteExtensionObject(null, new ExtensionObject(filter));
                    break;
            }
        }

        private static MonitoringFilter DecodeFilter(BinaryDecoder decoder)
        {
            int kind = decoder.ReadInt32(null);
            return kind switch
            {
                FilterKindNone => null!,
                FilterKindDataChange => decoder.ReadEncodeable<DataChangeFilter>(null),
                FilterKindEvent => decoder.ReadEncodeable<EventFilter>(null),
                FilterKindAggregate => decoder.ReadEncodeable<AggregateFilter>(null),
                FilterKindExtensionObject => DecodeExtensionObjectFilter(decoder),
                _ => throw new ServiceResultException(StatusCodes.BadDecodingError, "Unsupported monitoring filter kind.")
            };
        }

        private static MonitoringFilter DecodeExtensionObjectFilter(BinaryDecoder decoder)
        {
            ExtensionObject filter = decoder.ReadExtensionObject(null);
            if (!filter.IsNull &&
                filter.TryGetValue(out IEncodeable? filterBody) &&
                filterBody is MonitoringFilter monitoringFilter)
            {
                return monitoringFilter;
            }

            return null!;
        }

        private static NamespaceTable CreateNamespaceTable(ArrayOf<string?> namespaceUris)
        {
            return new NamespaceTable([.. namespaceUris.Memory.ToArray().Where(s => s != null).Select(s => s!)]);
        }

        private static StringTable CreateStringTable(ArrayOf<string?> serverUris)
        {
            return new StringTable([.. serverUris.Memory.ToArray().Where(s => s != null).Select(s => s!)]);
        }

        private static string RetransmissionMessagePrefixFor(uint subscriptionId)
        {
            return RetransmissionPrefix +
                subscriptionId.ToString("D", System.Globalization.CultureInfo.InvariantCulture) +
                "/message/";
        }

        private static bool IsSupportedDefinitionVersion(int version)
        {
            return version is LegacyDefinitionFormatVersion or
                LifecycleStateDefinitionFormatVersion or
                FilteredRetainDefinitionFormatVersion or
                OwnerStateDefinitionFormatVersion or
                TriggeringLinksDefinitionFormatVersion or
                TerminalItemsDefinitionFormatVersion;
        }

        private static string ContinuationPointPrefixFor(NodeId ownerSessionId)
        {
            return ContinuationPointPrefix +
                Uri.EscapeDataString(ownerSessionId.ToString()) +
                "/";
        }

        private const int LegacyDefinitionFormatVersion = 1;
        private const int LifecycleStateDefinitionFormatVersion = 2;
        private const int FilteredRetainDefinitionFormatVersion = 3;
        private const int OwnerStateDefinitionFormatVersion = 5;
        private const int TriggeringLinksDefinitionFormatVersion = 6;

        /// <summary>Persists items that must not recover after terminal invalidation.</summary>
        private const int TerminalItemsDefinitionFormatVersion = 7;

        private const int DefinitionSnapshotManifestFormatVersion = 1;
        private const int ContinuationPointFormatVersion = 1;

        /// <summary>
        /// The kind slot of the record and key; history-kind records (1) are no longer written.
        /// </summary>
        private const int BrowseContinuationPointKind = 0;
        private const int LegacyRetransmissionStateFormatVersion = 1;
        private const int RetransmissionStateFormatVersion = 3;
        private const int NotificationMessageFormatVersion = 2;
        private const int FilterKindNone = 0;
        private const int FilterKindDataChange = 1;
        private const int FilterKindEvent = 2;
        private const int FilterKindAggregate = 3;
        private const int FilterKindExtensionObject = 4;
        private const int ChannelCapacity = 1024;
        private const string Prefix = "subscription/";
        private const string DefinitionSnapshotManifestKey = "subscription-snapshot/manifest";
        private const string DefinitionSnapshotGenerationPrefix = "subscription-snapshot/generation/";
        private const string RetransmissionPrefix = "subscription-retransmission/";
        private const string ContinuationPointPrefix = "continuation-point/";
        private readonly ISharedKeyValueStore m_store;
        private readonly IServiceMessageContext m_context;
        private readonly IRecordProtector m_protector;
        private readonly ILogger<SharedKeyValueSubscriptionStore>? m_logger;
        private readonly SharedDefinitionCache m_definitionCache;
        private readonly Channel<MirrorCommand> m_channel;
        private readonly CancellationTokenSource m_drainCts = new();
        private readonly Task m_drainTask;
        private readonly Lock m_retransmissionLock = new();
        private readonly Lock m_continuationPointLock = new();
        private readonly Dictionary<uint, RetransmissionBatch> m_pendingRetransmission = [];
        private readonly Dictionary<uint, RetransmissionBase> m_retransmissionBases = [];
        private readonly Dictionary<string, ContinuationPointEnvelope> m_pendingContinuationPointStores = [];
        private readonly HashSet<string> m_pendingContinuationPointDeletes = [];

        // IDE0028: keep the explicit new(); a [] collection expression is not constructible
        //   for ConditionalWeakTable on net48 (CS9174), so this must stay cross-TFM safe.
#pragma warning disable IDE0028 // Collection initialization can be simplified
        private static readonly ConditionalWeakTable<ISharedKeyValueStore, SharedDefinitionCache> s_definitionCaches =
            new();
#pragma warning restore IDE0028 // Collection initialization can be simplified

        private int m_overflowWarningWritten;

        /// <summary>
        /// The definitions cached per shared store, and the lock that guards
        /// them.
        /// </summary>
        /// <remarks>
        /// The lock is private: callers ask the cache to perform an operation
        /// rather than taking its lock and reaching into
        /// <c>Subscriptions</c> themselves. <see cref="SnapshotCommitLock"/> is
        /// deliberately separate and still handed out, because it sequences an
        /// asynchronous commit across <c>await</c> points, which a
        /// <see cref="Lock"/> cannot span.
        /// </remarks>
        private sealed class SharedDefinitionCache
        {
            public SemaphoreSlim SnapshotCommitLock { get; } = new(1, 1);

            /// <summary>
            /// Replaces every cached definition with <paramref name="subscriptions"/>,
            /// reporting the ids that were cached before and are not in the
            /// replacement.
            /// </summary>
            /// <param name="subscriptions">The definitions to cache.</param>
            /// <param name="liveIds">The ids considered still live.</param>
            public uint[] ReplaceAll(
                IEnumerable<StoredSubscription> subscriptions,
                HashSet<uint> liveIds)
            {
                lock (m_lock)
                {
                    uint[] removedIds =
                        [.. m_subscriptions.Keys.Where(id => !liveIds.Contains(id))];
                    Fill(subscriptions);
                    return removedIds;
                }
            }

            /// <summary>
            /// Replaces every cached definition with <paramref name="subscriptions"/>.
            /// </summary>
            /// <param name="subscriptions">The definitions to cache.</param>
            public void ReplaceAll(IEnumerable<StoredSubscription> subscriptions)
            {
                lock (m_lock)
                {
                    Fill(subscriptions);
                }
            }

            /// <summary>
            /// Returns a clone of every cached definition whose id is in
            /// <paramref name="liveIds"/>.
            /// </summary>
            /// <remarks>
            /// The definitions are cloned inside the critical section, so the
            /// caller never sees a cached instance and cannot observe one being
            /// replaced while it reads.
            /// </remarks>
            /// <param name="liveIds">The ids to return.</param>
            public List<StoredSubscription> CloneWhere(HashSet<uint> liveIds)
            {
                lock (m_lock)
                {
                    return
                    [
                        .. m_subscriptions
                            .Where(pair => liveIds.Contains(pair.Key))
                            .Select(static pair => CloneSubscription(pair.Value))
                    ];
                }
            }

            private void Fill(IEnumerable<StoredSubscription> subscriptions)
            {
                m_subscriptions.Clear();
                foreach (StoredSubscription subscription in subscriptions)
                {
                    m_subscriptions.Add(subscription.Id, CloneSubscription(subscription));
                }
            }

            private readonly Lock m_lock = new();
            private readonly Dictionary<uint, StoredSubscription> m_subscriptions = [];
        }

        private sealed class RetransmissionBase(ByteString record)
        {
            public ByteString Record { get; } = record;

            public List<string>? Unconfirmed { get; set; }
        }

        private sealed class RetransmissionManifest
        {
            public SubscriptionRetransmissionState State { get; } = new();

            public Dictionary<uint, Guid> Versions { get; } = [];

            public bool Legacy { get; init; }

            public NamespaceTable? NamespaceUris { get; set; }

            public StringTable? ServerUris { get; set; }
        }

        private readonly record struct SendState(
            uint FirstUnsentSequenceNumber,
            IReadOnlyDictionary<uint, ArrayOf<int>>? OptionalNotificationIndices);

        private sealed class RetransmissionBatch(uint subscriptionId)
        {
            public uint SubscriptionId { get; } = subscriptionId;

            public uint? NextSequenceNumber { get; set; }

            public SendState? SendState { get; set; }

            public bool ClearRequested { get; set; }

            public bool ReplaceAll { get; set; }

            public Dictionary<uint, NotificationMessage> Messages { get; } = [];

            public HashSet<uint> Deletes { get; } = [];

            public void ApplyDelta(
                uint nextSequenceNumber,
                ArrayOf<NotificationMessage> addedMessages,
                ArrayOf<uint> removedSequenceNumbers)
            {
                NextSequenceNumber = nextSequenceNumber;
                foreach (uint sequenceNumber in removedSequenceNumbers)
                {
                    Messages.Remove(sequenceNumber);
                    Deletes.Add(sequenceNumber);
                }
                foreach (NotificationMessage message in addedMessages)
                {
                    Messages[message.SequenceNumber] = message;
                    Deletes.Remove(message.SequenceNumber);
                }
            }
        }

        private readonly record struct ContinuationPointBatch(
            ContinuationPointEnvelope[] Stores,
            string[] Deletes);

        private readonly record struct SnapshotManifest(Guid Generation, uint RecordCount);

        /// <summary>
        /// Command enqueued to the mirror worker; carries an optional completion source used to await the mirror
        /// operation, or acts as a wake-up signal when none is supplied.
        /// </summary>
        private sealed class MirrorCommand
        {
            /// <summary>
            /// Gets a shared signal-only command used to wake the mirror worker without awaiting completion.
            /// </summary>
            public static MirrorCommand Signal { get; } = new(null);

            /// <summary>
            /// Initializes a new instance of the <see cref="MirrorCommand"/> class.
            /// </summary>
            /// <param name="completion">
            /// The completion source signalled when the command has been processed, or <c>null</c> for a
            /// signal-only command.
            /// </param>
            public MirrorCommand(TaskCompletionSource<bool>? completion)
            {
                Completion = completion;
            }

            /// <summary>
            /// Gets the completion source signalled when the command has been processed, if any.
            /// </summary>
            public TaskCompletionSource<bool>? Completion { get; }
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="SharedKeyValueSubscriptionStore"/>.
    /// </summary>
    internal static partial class SharedKeyValueSubscriptionStoreLog
    {
        /// <summary>
        /// Logs coalescing of shared-state updates when the mirror channel is full.
        /// </summary>
        [LoggerMessage(EventId = RedundancyServerEventIds.SharedKeyValueSubscriptionStore + 0,
            Level = LogLevel.Warning,
            Message = "The shared-state mirror channel is full; updates are coalesced until the drain catches up.")]
        public static partial void SharedStateMirrorChannelFull(this ILogger logger);

        /// <summary>
        /// Logs a failure to mirror subscription retransmission state.
        /// </summary>
        [LoggerMessage(EventId = RedundancyServerEventIds.SharedKeyValueSubscriptionStore + 1,
            Level = LogLevel.Warning,
            Message = "Failed to mirror subscription retransmission state.")]
        public static partial void FailedToMirrorSubscriptionRetransmissionState(
            this ILogger logger,
            Exception exception);
    }
}
