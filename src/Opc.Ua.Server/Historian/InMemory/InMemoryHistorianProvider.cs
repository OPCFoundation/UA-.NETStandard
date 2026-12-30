// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Historian.InMemory
{
    /// <summary>
    /// Reference-quality, in-memory implementation of the
    /// <see cref="IHistorianProvider"/> capability bundle. Intended for
    /// tests, samples and demonstration servers. <strong>Not</strong>
    /// suitable for production use: storage is non-persistent and
    /// per-process.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The provider stores per-NodeId archives in
    /// <see cref="SortedDictionary{TKey,TValue}"/> structures keyed by the
    /// composite <see cref="HistoricalValueKey"/> (Part 11 §5.2.4). Ordinary
    /// raw variables use an empty uniqueness key so the composite key
    /// degenerates to <c>SourceTimestamp</c>; variables registered for
    /// StructuredHistoryData through
    /// <see cref="RegisterStructured(NodeId, IHistorianStructuredDataKeySelector, HistorianNodeCapabilities?)"/>
    /// use the canonical uniqueness key of their
    /// <see cref="IHistorianStructuredDataKeySelector"/> and can therefore
    /// keep several entries at the same source timestamp. Each
    /// explicit update is also logged into a bounded per-NodeId modification list so
    /// <see cref="IHistorianModifiedProvider.ReadModifiedAsync"/> returns
    /// the audit trail.
    /// </para>
    /// <para>
    /// Annotations live in a separate per-NodeId archive keyed by the annotated
    /// value's source timestamp and <see cref="Annotation.AnnotationTime"/> (Part 11 §5.2.7).
    /// </para>
    /// <para>
    /// Operations on one node are serialized while an update or page snapshot is
    /// created. Operations on different nodes take different locks and do not wait
    /// on each other, and node lookups, capability and historizing checks take no lock.
    /// Continuations do not retain resources between requests.
    /// </para>
    /// <para>
    /// Capabilities: every registered node advertises
    /// <see cref="InMemoryHistorianOptions.DefaultCapabilities"/> unless
    /// the caller supplied an override via
    /// <see cref="SetCapabilities(NodeId, HistorianNodeCapabilities)"/>.
    /// The provider-wide rollup returned for <see cref="NodeId.Null"/>
    /// is a conservative union of only the capabilities actually
    /// advertised by registered nodes — it does not assume
    /// <see cref="InMemoryHistorianOptions.DefaultCapabilities"/> applies
    /// to nodes that were never registered.
    /// </para>
    /// </remarks>
    public sealed class InMemoryHistorianProvider :
        HistorianProviderBase,
        IHistorianDataProvider,
        IHistorianModifiedProvider,
        IHistorianAnnotationProvider,
        IHistorianTimestampedAnnotationProvider,
        IHistorianTransactionalProvider,
        IHistorianBulkInsertProvider,
        IHistorianEventProvider,
        IHistorianStructuredDataProvider,
        IDisposable
    {
        /// <summary>
        /// Creates a provider with default options.
        /// </summary>
        public InMemoryHistorianProvider()
            : this(new InMemoryHistorianOptions())
        {
        }

        /// <summary>
        /// Creates a provider with the supplied options.
        /// </summary>
        /// <param name="options">The archive retention and capability options.</param>
        public InMemoryHistorianProvider(InMemoryHistorianOptions options)
            : this(options, TimeProvider.System)
        {
        }

        /// <summary>
        /// Creates a provider with a clock for wall-clock raw-history retention.
        /// </summary>
        /// <param name="options">The archive retention and capability options.</param>
        /// <param name="timeProvider">The clock used to determine the oldest retained source timestamp.</param>
        public InMemoryHistorianProvider(InMemoryHistorianOptions options, TimeProvider timeProvider)
        {
            m_options = options ?? throw new ArgumentNullException(nameof(options));
            m_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            if (m_options.RawDataRetentionPeriod < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    m_options.RawDataRetentionPeriod,
                    "Raw data retention period must be non-negative.");
            }
        }

        /// <summary>
        /// Disposes the provider, clearing all archived data.
        /// </summary>
        public void Dispose()
        {
            lock (m_lock)
            {
                foreach (NodeId nodeId in m_archives.Keys)
                {
                    _ = RemoveArchive(nodeId);
                }
                m_capabilities.Clear();
                m_events.Clear();
                m_keySelectors.Clear();
            }
        }

        /// <summary>
        /// Pre-registers a variable. Equivalent to setting the default
        /// capability set; the archive is also created so the provider
        /// reports <c>true</c> from <see cref="IsHistorizingAsync"/> for
        /// the node before any value is inserted.
        /// </summary>
        /// <exception cref="ArgumentException"></exception>
        public void Register(NodeId nodeId, HistorianNodeCapabilities? capabilities = null)
        {
            if (nodeId.IsNull)
            {
                throw new ArgumentException("NodeId must not be null.", nameof(nodeId));
            }

            lock (m_lock)
            {
                // Capabilities first: a lock-free reader that already sees the archive
                // then also sees the registered capabilities.
                AssignCapabilities(nodeId, capabilities ?? m_options.DefaultCapabilities);
                _ = GetOrCreateArchive(nodeId);
            }
        }

        /// <summary>
        /// Prepares what <see cref="Register"/> does for the time the returned function runs. It
        /// keeps the capabilities that were set in the meantime, also to the ones the node had,
        /// because those are newer, and returns the capabilities the node then has.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="nodeId"/> is null.</exception>
        internal Func<HistorianNodeCapabilities> PrepareRegistration(
            NodeId nodeId, HistorianNodeCapabilities? capabilities)
        {
            if (nodeId.IsNull)
            {
                throw new ArgumentException("NodeId must not be null.", nameof(nodeId));
            }
            _ = m_capabilities.TryGetValue(nodeId, out CapabilityAssignment before);
            return () =>
            {
                lock (m_lock)
                {
                    if (!m_capabilities.TryGetValue(nodeId, out CapabilityAssignment current) ||
                        current.Revision == before.Revision)
                    {
                        Register(nodeId, capabilities);
                        current = m_capabilities[nodeId];
                    }
                    else
                    {
                        _ = GetOrCreateArchive(nodeId);
                    }
                    return current.Capabilities;
                }
            };
        }

        /// <summary>
        /// The capabilities of a node that is registered without any of its own.
        /// </summary>
        internal HistorianNodeCapabilities DefaultCapabilities => m_options.DefaultCapabilities;

        /// <summary>
        /// Provisions an unregistered node without replacing existing capabilities or archives.
        /// The check and registration are performed together under the provider's synchronization.
        /// </summary>
        /// <param name="nodeId">The node to provision.</param>
        /// <param name="capabilities">The initial capabilities, or the configured default.</param>
        /// <returns>Whether the node was newly provisioned.</returns>
        /// <exception cref="ArgumentException"><paramref name="nodeId"/> is null.</exception>
        public bool TryRegister(NodeId nodeId, HistorianNodeCapabilities? capabilities = null)
        {
            if (nodeId.IsNull)
            {
                throw new ArgumentException("NodeId must not be null.", nameof(nodeId));
            }
            lock (m_lock)
            {
                if (m_capabilities.ContainsKey(nodeId) || m_archives.ContainsKey(nodeId))
                {
                    return false;
                }
                AssignCapabilities(nodeId, capabilities ?? m_options.DefaultCapabilities);
                _ = GetOrCreateArchive(nodeId);
                return true;
            }
        }

        /// <summary>
        /// Pre-registers a variable that stores StructuredHistoryData
        /// (Part 11 §6.8.3). Entries of the node are identified by the
        /// composite <see cref="HistoricalValueKey"/> built from the source
        /// timestamp and the canonical uniqueness key of
        /// <paramref name="keySelector"/>, so the node can hold several
        /// entries at the same source timestamp.
        /// </summary>
        /// <param name="nodeId">The historizing variable.</param>
        /// <param name="keySelector">
        /// The selector that defines entry uniqueness for the structure
        /// stored on the node.
        /// </param>
        /// <param name="capabilities">
        /// Optional capability override. Defaults to
        /// <see cref="HistorianNodeCapabilities.StructuredReadWrite"/>, which
        /// advertises the structured read and update capabilities.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="keySelector"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        public void RegisterStructured(
            NodeId nodeId,
            IHistorianStructuredDataKeySelector keySelector,
            HistorianNodeCapabilities? capabilities = null)
        {
            if (keySelector == null)
            {
                throw new ArgumentNullException(nameof(keySelector));
            }
            if (nodeId.IsNull)
            {
                throw new ArgumentException("NodeId must not be null.", nameof(nodeId));
            }

            lock (m_lock)
            {
                m_keySelectors[nodeId] = keySelector;
                AssignCapabilities(nodeId, capabilities ?? HistorianNodeCapabilities.StructuredReadWrite);
                NodeArchive archive = GetOrCreateArchive(nodeId);
                lock (archive.Sync)
                {
                    archive.KeySelector = keySelector;
                }
            }
        }

        /// <summary>
        /// Overrides the capability set advertised for a node. Subsequent
        /// reads of <see cref="GetCapabilitiesAsync"/> return this set.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="capabilities"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        public void SetCapabilities(NodeId nodeId, HistorianNodeCapabilities capabilities)
        {
            if (capabilities == null)
            {
                throw new ArgumentNullException(nameof(capabilities));
            }
            if (nodeId.IsNull)
            {
                throw new ArgumentException("NodeId must not be null.", nameof(nodeId));
            }

            lock (m_lock)
            {
                AssignCapabilities(nodeId, capabilities);
            }
        }

        /// <summary>
        /// Removes a node's archive (raw + modified + annotations) along
        /// with any capability override.
        /// </summary>
        public bool Forget(NodeId nodeId)
        {
            lock (m_lock)
            {
                m_capabilities.Remove(nodeId);
                m_keySelectors.Remove(nodeId);
                return RemoveArchive(nodeId);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The node maps are concurrent dictionaries, so the lookup takes no lock and
        /// concurrent history reads do not serialize here.
        /// </remarks>
        public override ValueTask<bool> IsHistorizingAsync(NodeId nodeId, CancellationToken ct)
        {
            return new ValueTask<bool>(m_archives.ContainsKey(nodeId) || m_capabilities.ContainsKey(nodeId));
        }

        /// <inheritdoc/>
        public override ValueTask<HistorianNodeCapabilities> GetCapabilitiesAsync(NodeId nodeId, CancellationToken ct)
        {
            if (nodeId.IsNull)
            {
                lock (m_lock)
                {
                    return new ValueTask<HistorianNodeCapabilities>(GetAggregateCapabilities());
                }
            }

            // Lock-free lookup: a per-node capability set is replaced as a whole.
            HistorianNodeCapabilities caps = m_capabilities.TryGetValue(
                nodeId, out CapabilityAssignment assignment)
                ? assignment.Capabilities
                : m_options.DefaultCapabilities;
            return new ValueTask<HistorianNodeCapabilities>(caps);
        }

        /// <summary>
        /// Sets the capabilities of a node. Must be called while holding <see cref="m_lock"/>.
        /// </summary>
        private void AssignCapabilities(NodeId nodeId, HistorianNodeCapabilities capabilities)
        {
            m_capabilities[nodeId] = new CapabilityAssignment(capabilities, ++m_capabilityRevision);
        }

        /// <summary>
        /// The capabilities of a node and which assignment set them: the same capabilities can be set
        /// again.
        /// </summary>
        private readonly record struct CapabilityAssignment(HistorianNodeCapabilities Capabilities, long Revision);

        /// <summary>
        /// Builds the provider-wide capability rollup returned for
        /// <see cref="NodeId.Null"/>: a conservative union of only the
        /// capability flags actually advertised by explicitly registered
        /// nodes (<see cref="Register"/> / <see cref="RegisterStructured"/> /
        /// <see cref="SetCapabilities"/>).
        /// </summary>
        /// <remarks>
        /// This is deliberately <em>not</em>
        /// <see cref="InMemoryHistorianOptions.DefaultCapabilities"/>: that
        /// option only describes the template handed to the
        /// <em>next</em> node registered without an explicit override, it
        /// does not describe what is actually registered today. Blindly
        /// returning it here — as this method previously did — let a
        /// provider with zero (or read-only) registered nodes still
        /// advertise <see cref="HistorianNodeCapabilities.ReadWrite"/> to
        /// the server-wide <c>HistoryServerCapabilities</c> rollup in
        /// <c>ServerNodeManager</c>, over-advertising capabilities
        /// nothing in the address space actually backs. Must be called
        /// while holding <see cref="m_lock"/>.
        /// </remarks>
        private HistorianNodeCapabilities GetAggregateCapabilities()
        {
            bool readRawData = false;
            bool readModifiedData = false;
            bool readAtTime = false;
            bool readProcessedData = false;
            bool insertData = false;
            bool replaceData = false;
            bool updateData = false;
            bool deleteRaw = false;
            bool deleteAtTime = false;
            bool insertAnnotation = false;
            bool readEventHistory = false;
            bool insertEvent = false;
            bool replaceEvent = false;
            bool updateEvent = false;
            bool deleteEvent = false;
            bool readStructuredData = false;
            bool readModifiedStructuredData = false;
            bool readAtTimeStructuredData = false;
            bool insertStructuredData = false;
            bool replaceStructuredData = false;
            bool updateStructuredData = false;
            bool deleteStructuredData = false;
            bool serverTimestampSupported = false;
            bool portableResumeTokens = false;

            foreach (CapabilityAssignment assignment in m_capabilities.Values)
            {
                HistorianNodeCapabilities caps = assignment.Capabilities;
                readRawData |= caps.ReadRawData;
                readModifiedData |= caps.ReadModifiedData;
                readAtTime |= caps.ReadAtTime;
                readProcessedData |= caps.ReadProcessedData;
                insertData |= caps.InsertData;
                replaceData |= caps.ReplaceData;
                updateData |= caps.UpdateData;
                deleteRaw |= caps.DeleteRaw;
                deleteAtTime |= caps.DeleteAtTime;
                insertAnnotation |= caps.InsertAnnotation;
                readEventHistory |= caps.ReadEventHistory;
                insertEvent |= caps.InsertEvent;
                replaceEvent |= caps.ReplaceEvent;
                updateEvent |= caps.UpdateEvent;
                deleteEvent |= caps.DeleteEvent;
                readStructuredData |= caps.ReadStructuredData;
                readModifiedStructuredData |= caps.ReadModifiedStructuredData;
                readAtTimeStructuredData |= caps.ReadAtTimeStructuredData;
                insertStructuredData |= caps.InsertStructuredData;
                replaceStructuredData |= caps.ReplaceStructuredData;
                updateStructuredData |= caps.UpdateStructuredData;
                deleteStructuredData |= caps.DeleteStructuredData;
                serverTimestampSupported |= caps.ServerTimestampSupported;
                portableResumeTokens |= caps.PortableResumeTokens;
            }

            return HistorianNodeCapabilities.None with
            {
                ReadRawData = readRawData,
                ReadModifiedData = readModifiedData,
                ReadAtTime = readAtTime,
                ReadProcessedData = readProcessedData,
                InsertData = insertData,
                ReplaceData = replaceData,
                UpdateData = updateData,
                DeleteRaw = deleteRaw,
                DeleteAtTime = deleteAtTime,
                InsertAnnotation = insertAnnotation,
                ReadEventHistory = readEventHistory,
                InsertEvent = insertEvent,
                ReplaceEvent = replaceEvent,
                UpdateEvent = updateEvent,
                DeleteEvent = deleteEvent,
                ReadStructuredData = readStructuredData,
                ReadModifiedStructuredData = readModifiedStructuredData,
                ReadAtTimeStructuredData = readAtTimeStructuredData,
                InsertStructuredData = insertStructuredData,
                ReplaceStructuredData = replaceStructuredData,
                UpdateStructuredData = updateStructuredData,
                DeleteStructuredData = deleteStructuredData,
                ServerTimestampSupported = serverTimestampSupported,
                PortableResumeTokens = portableResumeTokens
            };
        }

        /// <inheritdoc/>
        public ValueTask<HistorianPage<HistoricalDataValue>> ReadRawAsync(
            HistorianOperationContext context,
            HistorianRawReadRequest request,
            HistorianResumeToken resumeToken,
            CancellationToken ct)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (!m_archives.TryGetValue(request.NodeId, out NodeArchive? archive))
            {
                return new ValueTask<HistorianPage<HistoricalDataValue>>(HistorianPage<HistoricalDataValue>.Empty);
            }
            lock (archive.Sync)
            {
                if (archive.IsRemoved)
                {
                    return new ValueTask<HistorianPage<HistoricalDataValue>>(HistorianPage<HistoricalDataValue>.Empty);
                }

                EvictExpiredRaw(archive, GetRawRetentionCutoff());
                bool hasResume = TryDecodeCursor(
                    resumeToken,
                    out HistoricalValueKey resumeKey,
                    out uint remainingValues);
                bool isOpenEnded = request.MaxValues > 0 &&
                    (request.StartTime == DateTimeUtc.MinValue || request.EndTime == DateTimeUtc.MaxValue);
                if (isOpenEnded && hasResume && (remainingValues == 0 || remainingValues > request.MaxValues))
                {
                    throw new ServiceResultException(StatusCodes.BadContinuationPointInvalid);
                }
                remainingValues = isOpenEnded ? hasResume ? remainingValues : request.MaxValues : 0;
                return new ValueTask<HistorianPage<HistoricalDataValue>>(
                    ReadRawPage(archive, request, hasResume, resumeKey, remainingValues));
            }
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> InsertAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyUpdate(context, nodeId, values, HistoryUpdateType.Insert));
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Bulk path used by the framework's auto-capture pipeline: takes the
        /// lock of each node's archive once for that node's entry rather than
        /// once per <see cref="InsertAsync"/> call, so a batch does not block
        /// reads of other nodes. Status semantics match the per-node
        /// <see cref="InsertAsync"/> contract.
        /// </remarks>
        public ValueTask<ArrayOf<HistorianUpdateOutcome<DataValue>>> InsertBatchAsync(
            HistorianOperationContext context,
            ArrayOf<HistorianDataBatch> batch,
            CancellationToken ct)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (batch.IsNull)
            {
                throw new ArgumentNullException(nameof(batch));
            }

            var result = new HistorianUpdateOutcome<DataValue>[batch.Count];
            for (int batchIndex = 0; batchIndex < batch.Count; batchIndex++)
            {
                HistorianDataBatch entry = batch[batchIndex];
                if (entry.Values.IsNull)
                {
                    result[batchIndex] = CreateOutcome<DataValue>([]);
                    continue;
                }
                while (true)
                {
                    NodeArchive archive = GetOrCreateArchive(entry.NodeId);
                    lock (archive.Sync)
                    {
                        if (archive.IsRemoved)
                        {
                            continue;
                        }
                        // The retention window is read under the lock, so an entry that
                        // waited for the lock is checked against the current cutoff.
                        result[batchIndex] = InsertBatchEntry(
                            archive, archive.KeySelector, entry.Values, GetRawRetentionCutoff());
                        break;
                    }
                }
            }
            return new ValueTask<ArrayOf<HistorianUpdateOutcome<DataValue>>>(
                result);
        }

        /// <summary>
        /// Inserts one node's values of a bulk insert. Callers hold the archive lock.
        /// </summary>
        private HistorianUpdateOutcome<DataValue> InsertBatchEntry(
            NodeArchive archive,
            IHistorianStructuredDataKeySelector selector,
            ArrayOf<DataValue> values,
            DateTime cutoff)
        {
            EvictExpiredRaw(archive, cutoff);
            var statuses = new StatusCode[values.Count];
            for (int i = 0; i < values.Count; i++)
            {
                DataValue value = values[i];
                if (value.IsNull)
                {
                    statuses[i] = StatusCodes.BadInvalidArgument;
                    continue;
                }

                if (!TryCreateKey(selector, in value, out HistoricalValueKey key))
                {
                    statuses[i] = StatusCodes.BadTypeMismatch;
                    continue;
                }
                if (archive.Raw.ContainsKey(key))
                {
                    statuses[i] = StatusCodes.BadEntryExists;
                    continue;
                }
                if (!CanStoreRaw(archive, key, cutoff))
                {
                    statuses[i] = StatusCodes.BadOutOfRange;
                    continue;
                }
                archive.Raw[key] = CloneValue(value);
                statuses[i] = StatusCodes.GoodEntryInserted;
                EvictRawIfNeeded(archive, key.SourceTimestamp.ToDateTime(), cutoff);
            }
            return CreateOutcome<DataValue>(statuses);
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> ReplaceAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyUpdate(context, nodeId, values, HistoryUpdateType.Replace));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> UpdateAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyUpdate(context, nodeId, values, HistoryUpdateType.Update));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> InsertAtomicAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyTransactionalUpdate(context, nodeId, values, HistoryUpdateType.Insert));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> ReplaceAtomicAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyTransactionalUpdate(context, nodeId, values, HistoryUpdateType.Replace));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> UpdateAtomicAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyTransactionalUpdate(context, nodeId, values, HistoryUpdateType.Update));
        }

        /// <inheritdoc/>
        public ValueTask<IHistorianStructuredDataKeySelector> GetKeySelectorAsync(
            NodeId nodeId,
            CancellationToken ct)
        {
            return new ValueTask<IHistorianStructuredDataKeySelector>(GetKeySelector(nodeId));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> InsertStructuredDataAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyStructuredUpdate(context, nodeId, values, HistoryUpdateType.Insert));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> ReplaceStructuredDataAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyStructuredUpdate(context, nodeId, values, HistoryUpdateType.Replace));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> UpdateStructuredDataAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyStructuredUpdate(context, nodeId, values, HistoryUpdateType.Update));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> RemoveStructuredDataAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                ApplyStructuredUpdate(context, nodeId, values, HistoryUpdateType.Delete));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> DeleteRawAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            DateTimeUtc startTime,
            DateTimeUtc endTime,
            bool isDeleteModified,
            CancellationToken ct)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            if (!m_archives.TryGetValue(nodeId, out NodeArchive? archive))
            {
                return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                    CreateOutcome<DataValue>([StatusCodes.BadNoData]));
            }
            lock (archive.Sync)
            {
                if (archive.IsRemoved)
                {
                    return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                        CreateOutcome<DataValue>([StatusCodes.BadNoData]));
                }

                var start = startTime.ToDateTime();
                var end = endTime.ToDateTime();
                if (start > end)
                {
                    (start, end) = (end, start);
                }

                int removed = 0;
                var oldValues = new List<DataValue>();
                if (isDeleteModified)
                {
                    LinkedListNode<ModificationEntry>? current = archive.ModifiedLog.Last;
                    while (current != null)
                    {
                        LinkedListNode<ModificationEntry>? previous = current.Previous;
                        ModificationEntry entry = current.Value;
                        var timestamp = entry.Value.SourceTimestamp.ToDateTime();
                        if (timestamp >= start && timestamp < end)
                        {
                            oldValues.Add(CloneValue(entry.Value));
                            RemoveModification(archive, current);
                            removed++;
                        }
                        current = previous;
                    }
                }
                else
                {
                    foreach (HistoricalValueKey key in (List<HistoricalValueKey>)
                        [.. archive.Raw.Keys.Where(k => IsInRange(k, start, end))])
                    {
                        DataValue prior = archive.Raw[key];
                        archive.Raw.Remove(key);
                        oldValues.Add(CloneValue(prior));
                        LogModification(archive, key, prior, HistoryUpdateType.Delete, context.DefaultModificationInfo);
                        removed++;
                    }
                    if (removed > 0)
                    {
                        RefreshLatestRawTimestamp(archive);
                    }
                }

                return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                    CreateOutcome(
                        [removed > 0 ? StatusCodes.Good : StatusCodes.BadNoData],
                        oldValues));
            }
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<DataValue>> DeleteAtTimeAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DateTimeUtc> timestamps,
            CancellationToken ct)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (timestamps.IsNull)
            {
                throw new ArgumentNullException(nameof(timestamps));
            }

            var statuses = new StatusCode[timestamps.Count];
            var oldValues = new List<DataValue>();
            if (!m_archives.TryGetValue(nodeId, out NodeArchive? archive))
            {
                FillStatuses(statuses, StatusCodes.BadNoEntryExists);
                return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                    CreateOutcome<DataValue>(statuses));
            }
            lock (archive.Sync)
            {
                if (archive.IsRemoved)
                {
                    FillStatuses(statuses, StatusCodes.BadNoEntryExists);
                    return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                        CreateOutcome<DataValue>(statuses));
                }

                for (int i = 0; i < timestamps.Count; i++)
                {
                    // A structured node may hold several entries at one
                    // timestamp; DeleteAtTime removes the complete set.
                    List<HistoricalValueKey> keys = GetKeysAt(archive, timestamps[i].ToDateTime());
                    if (keys.Count == 0)
                    {
                        statuses[i] = StatusCodes.BadNoEntryExists;
                        continue;
                    }

                    foreach (HistoricalValueKey key in keys)
                    {
                        DataValue prior = archive.Raw[key];
                        archive.Raw.Remove(key);
                        oldValues.Add(CloneValue(prior));
                        LogModification(archive, key, prior, HistoryUpdateType.Delete, context.DefaultModificationInfo);
                    }
                    statuses[i] = StatusCodes.Good;
                }
                if (statuses.Any(StatusCode.IsGood))
                {
                    RefreshLatestRawTimestamp(archive);
                }
            }
            return new ValueTask<HistorianUpdateOutcome<DataValue>>(
                CreateOutcome(statuses, oldValues));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianPage<ModifiedDataValue>> ReadModifiedAsync(
            HistorianOperationContext context,
            HistorianModifiedReadRequest request,
            HistorianResumeToken resumeToken,
            CancellationToken ct)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (!m_archives.TryGetValue(request.NodeId, out NodeArchive? archive))
            {
                return new ValueTask<HistorianPage<ModifiedDataValue>>(HistorianPage<ModifiedDataValue>.Empty);
            }
            lock (archive.Sync)
            {
                if (archive.IsRemoved)
                {
                    return new ValueTask<HistorianPage<ModifiedDataValue>>(HistorianPage<ModifiedDataValue>.Empty);
                }

                bool hasResume = TryDecodeModifiedCursor(
                    archive,
                    resumeToken,
                    out ModifiedResumePosition resumePosition);
                return new ValueTask<HistorianPage<ModifiedDataValue>>(
                    ReadModifiedPage(
                        archive,
                        request,
                        hasResume,
                        resumePosition));
            }
        }

        /// <inheritdoc/>
        public ValueTask<HistorianPage<Annotation>> ReadAnnotationsAsync(
            HistorianOperationContext context,
            HistorianAnnotationReadRequest request,
            HistorianResumeToken resumeToken,
            CancellationToken ct)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (!m_archives.TryGetValue(request.NodeId, out NodeArchive? archive))
            {
                return new ValueTask<HistorianPage<Annotation>>(HistorianPage<Annotation>.Empty);
            }
            lock (archive.Sync)
            {
                if (archive.IsRemoved)
                {
                    return new ValueTask<HistorianPage<Annotation>>(HistorianPage<Annotation>.Empty);
                }

                HistorianPage<HistorianAnnotation> page = ReadAnnotationsPage(
                    archive, request, resumeToken, useSourceTimestamp: false);
                var values = new List<Annotation>(page.Values.Count);
                foreach (HistorianAnnotation value in page.Values)
                {
                    values.Add(value.Annotation);
                }
                return new ValueTask<HistorianPage<Annotation>>(new HistorianPage<Annotation>(
                    values, page.NextToken));
            }
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<Annotation>> InsertAnnotationsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<Annotation> annotations,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<Annotation>>(
                ApplyAnnotation(nodeId, annotations, HistoryUpdateType.Insert));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<Annotation>> ReplaceAnnotationsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<Annotation> annotations,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<Annotation>>(
                ApplyAnnotation(nodeId, annotations, HistoryUpdateType.Replace));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<Annotation>> UpdateAnnotationsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<Annotation> annotations,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<Annotation>>(
                ApplyAnnotation(nodeId, annotations, HistoryUpdateType.Update));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<Annotation>> DeleteAnnotationsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DateTimeUtc> annotationTimes,
            CancellationToken ct)
        {
            if (annotationTimes.IsNull)
            {
                throw new ArgumentNullException(nameof(annotationTimes));
            }

            var statuses = new StatusCode[annotationTimes.Count];
            var oldValues = new List<Annotation>();
            if (!m_archives.TryGetValue(nodeId, out NodeArchive? archive))
            {
                FillStatuses(statuses, StatusCodes.BadNoEntryExists);
                return new ValueTask<HistorianUpdateOutcome<Annotation>>(
                    CreateOutcome<Annotation>(statuses));
            }
            lock (archive.Sync)
            {
                if (archive.IsRemoved)
                {
                    FillStatuses(statuses, StatusCodes.BadNoEntryExists);
                    return new ValueTask<HistorianUpdateOutcome<Annotation>>(
                        CreateOutcome<Annotation>(statuses));
                }

                for (int i = 0; i < annotationTimes.Count; i++)
                {
                    var key = new AnnotationKey(
                        annotationTimes[i].ToDateTime(),
                        annotationTimes[i].ToDateTime());
                    if (archive.Annotations.TryGetValue(key, out HistorianAnnotation annotation))
                    {
                        oldValues.Add(CloneAnnotation(annotation.Annotation));
                        RemoveAnnotation(archive, key);
                        statuses[i] = StatusCodes.Good;
                    }
                    else
                    {
                        statuses[i] = StatusCodes.BadNoEntryExists;
                    }
                }
            }
            return new ValueTask<HistorianUpdateOutcome<Annotation>>(
                CreateOutcome(statuses, oldValues));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianPage<HistorianEventRecord>> ReadEventsAsync(
            HistorianOperationContext context,
            HistorianEventReadRequest request,
            HistorianResumeToken resumeToken,
            CancellationToken ct)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            // Snapshot the event list under the lock — record instances are
            // immutable so the pointer copy is sufficient to detach from
            // concurrent mutation. Filtering and paging then happen outside
            // the lock so unrelated nodes are not blocked for the duration
            // of a large iteration.
            EventEntry[] snapshot;
            lock (m_lock)
            {
                if (!m_events.TryGetValue(request.NodeId, out List<EventEntry>? list))
                {
                    return new ValueTask<HistorianPage<HistorianEventRecord>>(
                        HistorianPage<HistorianEventRecord>.Empty);
                }
                snapshot = [.. list];
            }

            var start = request.StartTime.ToDateTime();
            var end = request.EndTime.ToDateTime();
            DateTime lo = start <= end ? start : end;
            DateTime hi = start <= end ? end : start;

            uint cap = request.MaxValues > 0
                ? Math.Min(request.MaxValues, kMaxValuesPerPage)
                : kMaxValuesPerPage;
            HistorianResumeCursor cursor = resumeToken.TryGetCursor(
                out HistorianResumeCursor decoded)
                ? decoded
                : default;
            IEnumerable<EventEntry> ordered = request.IsForward
                ? snapshot
                    .OrderBy(entry => entry.Record.SourceTimestamp)
                    .ThenBy(entry => entry.Sequence)
                : snapshot
                    .OrderByDescending(entry => entry.Record.SourceTimestamp)
                    .ThenByDescending(entry => entry.Sequence);
            var candidates = new List<EventEntry>();
            foreach (EventEntry entry in ordered)
            {
                var timestamp = entry.Record.SourceTimestamp.ToDateTime();
                bool exactInstant = lo == hi;
                if (exactInstant
                    ? timestamp != lo
                    : request.IsForward
                        ? timestamp < lo || timestamp >= hi
                        : timestamp <= lo || timestamp > hi)
                {
                    continue;
                }
                if (cursor.Sequence != 0)
                {
                    int timestampComparison = entry.Record.SourceTimestamp.CompareTo(
                        cursor.Timestamp);
                    if (request.IsForward &&
                        (timestampComparison < 0 ||
                            (timestampComparison == 0 &&
                                entry.Sequence <= cursor.Sequence)))
                    {
                        continue;
                    }
                    if (!request.IsForward &&
                        (timestampComparison > 0 ||
                            (timestampComparison == 0 &&
                                entry.Sequence >= cursor.Sequence)))
                    {
                        continue;
                    }
                }
                candidates.Add(entry);
            }

            int count = Math.Min(candidates.Count, (int)cap);
            var page = new List<HistorianEventRecord>(count);
            for (int i = 0; i < count; i++)
            {
                page.Add(candidates[i].Record);
            }
            if (candidates.Count > count)
            {
                EventEntry last = candidates[count - 1];
                return new ValueTask<HistorianPage<HistorianEventRecord>>(
                    new HistorianPage<HistorianEventRecord>(
                        page,
                        HistorianResumeToken.FromCursor(
                            new HistorianResumeCursor(
                                last.Record.SourceTimestamp,
                                last.Record.EventId,
                                last.Sequence))));
            }
            return new ValueTask<HistorianPage<HistorianEventRecord>>(
                new HistorianPage<HistorianEventRecord>(page));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<HistorianEventRecord>> InsertEventsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<HistorianEventRecord> events,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<HistorianEventRecord>>(
                ApplyEventUpdate(nodeId, events, HistoryUpdateType.Insert));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<HistorianEventRecord>> ReplaceEventsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<HistorianEventRecord> events,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<HistorianEventRecord>>(
                ApplyEventUpdate(nodeId, events, HistoryUpdateType.Replace));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<HistorianEventRecord>> UpdateEventsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<HistorianEventRecord> events,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<HistorianEventRecord>>(
                ApplyEventUpdate(nodeId, events, HistoryUpdateType.Update));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<HistorianEventRecord>> DeleteEventsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<ByteString> eventIds,
            CancellationToken ct)
        {
            if (eventIds.IsNull)
            {
                throw new ArgumentNullException(nameof(eventIds));
            }
            var statuses = new StatusCode[eventIds.Count];
            var oldValues = new List<HistorianEventRecord>();
            lock (m_lock)
            {
                if (!m_events.TryGetValue(nodeId, out List<EventEntry>? list))
                {
                    for (int i = 0; i < statuses.Length; i++)
                    {
                        statuses[i] = StatusCodes.BadNoEntryExists;
                    }
                    return new ValueTask<HistorianUpdateOutcome<HistorianEventRecord>>(
                        CreateOutcome<HistorianEventRecord>(statuses));
                }
                for (int i = 0; i < eventIds.Count; i++)
                {
                    ByteString id = eventIds[i];
                    int idx = list.FindIndex(entry => entry.Record.EventId == id);
                    if (idx >= 0)
                    {
                        oldValues.Add(list[idx].Record);
                        list.RemoveAt(idx);
                        statuses[i] = StatusCodes.Good;
                    }
                    else
                    {
                        statuses[i] = StatusCodes.BadNoEntryExists;
                    }
                }
            }
            return new ValueTask<HistorianUpdateOutcome<HistorianEventRecord>>(
                CreateOutcome(statuses, oldValues));
        }

        private HistorianUpdateOutcome<HistorianEventRecord> ApplyEventUpdate(
            NodeId nodeId,
            ArrayOf<HistorianEventRecord> events,
            HistoryUpdateType updateType)
        {
            if (events.IsNull)
            {
                throw new ArgumentNullException(nameof(events));
            }
            var statuses = new StatusCode[events.Count];
            var oldValues = new List<HistorianEventRecord>();

            lock (m_lock)
            {
                if (!m_events.TryGetValue(nodeId, out List<EventEntry>? list))
                {
                    list = [];
                    m_events[nodeId] = list;
                }

                for (int i = 0; i < events.Count; i++)
                {
                    HistorianEventRecord rec = events[i];
                    if (rec == null)
                    {
                        statuses[i] = StatusCodes.BadInvalidArgument;
                        continue;
                    }
                    int idx = !rec.EventId.IsEmpty
                        ? list.FindIndex(entry => entry.Record.EventId == rec.EventId)
                        : -1;
                    switch (updateType)
                    {
                        case HistoryUpdateType.Insert:
                            if (idx >= 0)
                            {
                                statuses[i] = StatusCodes.BadEntryExists;
                            }
                            else
                            {
                                list.Add(new EventEntry(rec, ++m_eventSequence));
                                statuses[i] = StatusCodes.GoodEntryInserted;
                            }
                            break;
                        case HistoryUpdateType.Replace:
                            if (idx < 0)
                            {
                                statuses[i] = StatusCodes.BadNoEntryExists;
                            }
                            else if (!TryMergeEventRecord(
                                list[idx].Record,
                                rec,
                                out HistorianEventRecord merged,
                                out StatusCode mergeStatus))
                            {
                                statuses[i] = mergeStatus;
                            }
                            else
                            {
                                HistorianEventRecord prior = list[idx].Record;
                                oldValues.Add(prior);
                                list[idx] = list[idx] with
                                {
                                    Record = merged
                                };
                                statuses[i] = StatusCodes.GoodEntryReplaced;
                            }
                            break;
                        case HistoryUpdateType.Update:
                            if (idx >= 0)
                            {
                                HistorianEventRecord prior = list[idx].Record;
                                if (!TryMergeEventRecord(
                                    prior,
                                    rec,
                                    out HistorianEventRecord merged,
                                    out StatusCode mergeStatus))
                                {
                                    statuses[i] = mergeStatus;
                                }
                                else
                                {
                                    oldValues.Add(prior);
                                    list[idx] = list[idx] with
                                    {
                                        Record = merged
                                    };
                                    statuses[i] = StatusCodes.GoodEntryReplaced;
                                }
                            }
                            else
                            {
                                list.Add(new EventEntry(rec, ++m_eventSequence));
                                statuses[i] = StatusCodes.GoodEntryInserted;
                            }
                            break;
                        default:
                            statuses[i] = StatusCodes.BadInvalidArgument;
                            break;
                    }
                }
            }
            return CreateOutcome(statuses, oldValues);
        }

        private static bool TryMergeEventRecord(
            HistorianEventRecord prior,
            HistorianEventRecord update,
            out HistorianEventRecord merged,
            out StatusCode statusCode)
        {
            // .NET Framework has no Dictionary(IEnumerable<KeyValuePair<,>>)
            // constructor, so the prior fields are copied explicitly.
            var fields = new Dictionary<string, Variant>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Variant> field in prior.Fields)
            {
                fields[field.Key] = field.Value;
            }
            var qualifiedFields = new Dictionary<HistorianEventFieldKey, Variant>();
            foreach (KeyValuePair<HistorianEventFieldKey, Variant> field in
                prior.QualifiedFields)
            {
                qualifiedFields[field.Key] = field.Value;
            }
            foreach (KeyValuePair<string, Variant> field in update.Fields)
            {
                if (!string.Equals(
                    field.Key,
                    BrowseNames.EventId,
                    StringComparison.Ordinal) &&
                    !HasQualifiedFieldPath(
                        update.QualifiedFields,
                        field.Key))
                {
                    fields[field.Key] = field.Value;
                }
            }
            foreach (KeyValuePair<HistorianEventFieldKey, Variant> field in
                update.QualifiedFields)
            {
                if (IsEventIdField(field.Key))
                {
                    continue;
                }
                string path = HistorianEventFieldKey.BuildPath(
                    field.Key.BrowsePath);
                if (string.IsNullOrEmpty(field.Key.IndexRange))
                {
                    qualifiedFields[field.Key] = field.Value;
                    fields[path] = field.Value;
                    continue;
                }

                ServiceResult validation = NumericRange.Validate(
                    field.Key.IndexRange,
                    out NumericRange range);
                if (ServiceResult.IsBad(validation))
                {
                    merged = prior;
                    statusCode = StatusCodes.BadIndexRangeInvalid;
                    return false;
                }
                HistorianEventFieldKey targetKey = field.Key with
                {
                    IndexRange = null
                };
                if (!qualifiedFields.TryGetValue(
                        targetKey,
                        out Variant target))
                {
                    merged = prior;
                    statusCode = StatusCodes.BadIndexRangeNoData;
                    return false;
                }
                StatusCode updateStatus = range.UpdateRange(
                    ref target,
                    field.Value);
                if (StatusCode.IsBad(updateStatus))
                {
                    merged = prior;
                    statusCode = updateStatus;
                    return false;
                }
                qualifiedFields[targetKey] = target;
                fields[path] = target;
            }
            fields[BrowseNames.EventId] = new Variant(prior.EventId);
            merged = new HistorianEventRecord(
                prior.EventId,
                update.EventType.IsNull ? prior.EventType : update.EventType,
                update.SourceTimestamp == DateTimeUtc.MinValue
                    ? prior.SourceTimestamp
                    : update.SourceTimestamp,
                fields.ToArrayOf())
            {
                QualifiedFields = qualifiedFields.ToArrayOf()
            };
            statusCode = StatusCodes.Good;
            return true;
        }

        private static bool HasQualifiedFieldPath(
            ArrayOf<KeyValuePair<HistorianEventFieldKey, Variant>> fields,
            string path)
        {
            foreach (KeyValuePair<HistorianEventFieldKey, Variant> field in
                fields)
            {
                if (string.Equals(
                    HistorianEventFieldKey.BuildPath(
                        field.Key.BrowsePath),
                    path,
                    StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsEventIdField(
            HistorianEventFieldKey key)
        {
            return key.AttributeId == Attributes.Value &&
                key.BrowsePath.Count == 1 &&
                key.BrowsePath[0].NamespaceIndex == 0 &&
                string.Equals(
                    key.BrowsePath[0].Name,
                    BrowseNames.EventId,
                    StringComparison.Ordinal);
        }

        private HistorianUpdateOutcome<DataValue> ApplyUpdate(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            HistoryUpdateType updateType)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (values.IsNull)
            {
                throw new ArgumentNullException(nameof(values));
            }

            var buffer = new DataValue[values.Count];
            for (int i = 0; i < values.Count; i++)
            {
                buffer[i] = values[i];
            }
            return ApplyUpdateLocked(context, nodeId, buffer, updateType);
        }

        private HistorianUpdateOutcome<DataValue> ApplyStructuredUpdate(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            HistoryUpdateType updateType)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (values.IsNull)
            {
                throw new ArgumentNullException(nameof(values));
            }

            return ApplyUpdateLocked(context, nodeId, values.Span, updateType);
        }

        /// <summary>
        /// Applies an update under the lock of the node's archive, looking the archive up
        /// again when it was removed between the lookup and the lock.
        /// </summary>
        private HistorianUpdateOutcome<DataValue> ApplyUpdateLocked(
            HistorianOperationContext context,
            NodeId nodeId,
            ReadOnlySpan<DataValue> values,
            HistoryUpdateType updateType)
        {
            while (true)
            {
                NodeArchive archive = GetOrCreateArchive(nodeId);
                lock (archive.Sync)
                {
                    if (!archive.IsRemoved)
                    {
                        return ApplyUpdateCore(
                            context, archive, archive.KeySelector, values, updateType);
                    }
                }
            }
        }

        private HistorianUpdateOutcome<DataValue> ApplyUpdateCore(
            HistorianOperationContext context,
            NodeArchive archive,
            IHistorianStructuredDataKeySelector selector,
            ReadOnlySpan<DataValue> values,
            HistoryUpdateType updateType)
        {
            var statuses = new StatusCode[values.Length];
            var oldValues = new List<DataValue>();
            DateTime cutoff = GetRawRetentionCutoff();
            EvictExpiredRaw(archive, cutoff);

            for (int i = 0; i < values.Length; i++)
            {
                DataValue value = values[i];
                if (value.IsNull)
                {
                    statuses[i] = StatusCodes.BadInvalidArgument;
                    continue;
                }
                if (!TryCreateKey(selector, in value, out HistoricalValueKey key))
                {
                    statuses[i] = StatusCodes.BadTypeMismatch;
                    continue;
                }

                bool exists = archive.Raw.TryGetValue(key, out DataValue prior);

                switch (updateType)
                {
                    case HistoryUpdateType.Insert:
                        if (exists)
                        {
                            statuses[i] = StatusCodes.BadEntryExists;
                        }
                        else
                        {
                            if (!CanStoreRaw(archive, key, cutoff))
                            {
                                statuses[i] = StatusCodes.BadOutOfRange;
                                break;
                            }
                            archive.Raw[key] = CloneValue(value);
                            EvictRawIfNeeded(archive, key.SourceTimestamp.ToDateTime(), cutoff);
                            LogModification(
                                archive, key, value, HistoryUpdateType.Insert, context.DefaultModificationInfo);
                            statuses[i] = StatusCodes.GoodEntryInserted;
                        }
                        break;
                    case HistoryUpdateType.Replace:
                        if (!exists)
                        {
                            // The entry identity changed (a uniqueness field
                            // was edited) or it was never stored: the client
                            // has to remove and insert instead.
                            statuses[i] = StatusCodes.BadNoEntryExists;
                        }
                        else
                        {
                            oldValues.Add(CloneValue(prior));
                            LogModification(
                                archive, key, prior, HistoryUpdateType.Replace, context.DefaultModificationInfo);
                            archive.Raw[key] = CloneValue(value);
                            statuses[i] = StatusCodes.GoodEntryReplaced;
                        }
                        break;
                    case HistoryUpdateType.Update:
                        if (exists)
                        {
                            oldValues.Add(CloneValue(prior));
                            LogModification(
                                archive, key, prior, HistoryUpdateType.Update, context.DefaultModificationInfo);
                            archive.Raw[key] = CloneValue(value);
                            statuses[i] = StatusCodes.GoodEntryReplaced;
                        }
                        else
                        {
                            if (!CanStoreRaw(archive, key, cutoff))
                            {
                                statuses[i] = StatusCodes.BadOutOfRange;
                                break;
                            }
                            archive.Raw[key] = CloneValue(value);
                            EvictRawIfNeeded(archive, key.SourceTimestamp.ToDateTime(), cutoff);
                            LogModification(
                                archive, key, value, HistoryUpdateType.Insert, context.DefaultModificationInfo);
                            statuses[i] = StatusCodes.GoodEntryInserted;
                        }
                        break;
                    case HistoryUpdateType.Delete:
                        if (exists)
                        {
                            oldValues.Add(CloneValue(prior));
                            archive.Raw.Remove(key);
                            LogModification(
                                archive, key, prior, HistoryUpdateType.Delete, context.DefaultModificationInfo);
                            RefreshLatestRawTimestamp(archive);
                            statuses[i] = StatusCodes.Good;
                        }
                        else
                        {
                            statuses[i] = StatusCodes.BadNoEntryExists;
                        }
                        break;
                    default:
                        statuses[i] = StatusCodes.BadInvalidArgument;
                        break;
                }
            }
            return CreateOutcome(statuses, oldValues);
        }

        private HistorianUpdateOutcome<DataValue> ApplyTransactionalUpdate(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DataValue> values,
            HistoryUpdateType updateType)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (values.IsNull)
            {
                throw new ArgumentNullException(nameof(values));
            }

            while (true)
            {
                NodeArchive archive = GetOrCreateArchive(nodeId);
                lock (archive.Sync)
                {
                    if (!archive.IsRemoved)
                    {
                        return ApplyTransactionalUpdateCore(
                            context, archive, archive.KeySelector, values, updateType);
                    }
                }
            }
        }

        private HistorianUpdateOutcome<DataValue> ApplyTransactionalUpdateCore(
            HistorianOperationContext context,
            NodeArchive archive,
            IHistorianStructuredDataKeySelector selector,
            ArrayOf<DataValue> values,
            HistoryUpdateType updateType)
        {
            var statuses = new StatusCode[values.Count];
            var virtualValues = new Dictionary<HistoricalValueKey, DataValue>(
                HistoricalValueKeyComparer.Instance);

            // Per the IHistorianTransactionalProvider contract: pre-flight
            // every value and only commit if every value would succeed.
            // Callers hold the archive lock for the entire pre-flight + commit pair so
            // concurrent writers cannot squeeze in.
            DateTime cutoff = GetRawRetentionCutoff();
            EvictExpiredRaw(archive, cutoff);
            // Merge only the archive's evicted prefix with keys added by this batch.
            int projectedCount = archive.Raw.Count;
            SortedSet<HistoricalValueKey>? addedKeys = m_options.MaxSamplesPerNode > 0
                ? new SortedSet<HistoricalValueKey>(HistoricalValueKeyComparer.Instance)
                : null;
            using IEnumerator<HistoricalValueKey>? archivedKeys =
                addedKeys != null ? archive.Raw.Keys.GetEnumerator() : null;
            bool hasArchivedKey = archivedKeys != null && archivedKeys.MoveNext();
            HistoricalValueKey retainedBound = cutoff > DateTime.MinValue && archive.Raw.Count > 0
                ? archive.Raw.FirstKey
                : default;
            bool hasRetainedBound = cutoff > DateTime.MinValue &&
                archive.Raw.Count > 0 &&
                retainedBound.SourceTimestamp.ToDateTime() < cutoff;

            // Pre-flight pass
            for (int i = 0; i < values.Count; i++)
            {
                DataValue value = values[i];
                if (value.IsNull)
                {
                    FillStatuses(statuses, StatusCodes.BadTransactionFailed);
                    statuses[i] = StatusCodes.BadInvalidArgument;
                    return CreateOutcome<DataValue>(
                        statuses,
                        transactionRolledBack: true);
                }

                if (!TryCreateKey(selector, in value, out HistoricalValueKey key))
                {
                    FillStatuses(statuses, StatusCodes.BadTransactionFailed);
                    statuses[i] = StatusCodes.BadTypeMismatch;
                    return CreateOutcome<DataValue>(
                        statuses,
                        transactionRolledBack: true);
                }

                bool exists;
                if (virtualValues.TryGetValue(key, out DataValue staged))
                {
                    exists = !staged.IsNull;
                }
                else
                {
                    exists = archive.Raw.TryGetValue(key, out _);
                }

                StatusCode preflightResult = updateType switch
                {
                    HistoryUpdateType.Insert => exists
                        ? StatusCodes.BadEntryExists
                        : StatusCodes.GoodEntryInserted,
                    HistoryUpdateType.Replace => exists
                        ? StatusCodes.GoodEntryReplaced
                        : StatusCodes.BadNoEntryExists,
                    HistoryUpdateType.Update => exists
                        ? StatusCodes.GoodEntryReplaced
                        : StatusCodes.GoodEntryInserted,
                    _ => StatusCodes.BadInvalidArgument
                };
                HistoricalValueKey oldest = default;
                bool oldestIsArchived = false;
                if (!exists && addedKeys != null && projectedCount >= m_options.MaxSamplesPerNode)
                {
                    oldestIsArchived = hasArchivedKey &&
                        (addedKeys.Count == 0 || archivedKeys!.Current <= addedKeys.Min);
                    oldest = oldestIsArchived ? archivedKeys!.Current : addedKeys.Min;
                }
                if (!exists &&
                    (updateType == HistoryUpdateType.Insert ||
                        updateType == HistoryUpdateType.Update) &&
                    !CanStoreRaw(key, cutoff, projectedCount, oldest))
                {
                    preflightResult = StatusCodes.BadOutOfRange;
                }

                if (StatusCode.IsBad(preflightResult))
                {
                    FillStatuses(statuses, StatusCodes.BadTransactionFailed);
                    statuses[i] = preflightResult;
                    return CreateOutcome<DataValue>(
                        statuses,
                        transactionRolledBack: true);
                }
                statuses[i] = preflightResult;
                virtualValues[key] = value;
                if (!exists)
                {
                    projectedCount++;
                    addedKeys?.Add(key);
                    if (hasRetainedBound && key.SourceTimestamp.ToDateTime() == cutoff)
                    {
                        virtualValues[retainedBound] = DataValue.Null;
                        projectedCount--;
                        hasRetainedBound = false;
                        if (addedKeys != null)
                        {
                            hasArchivedKey = archivedKeys!.MoveNext();
                        }
                    }
                    if (addedKeys != null && projectedCount > m_options.MaxSamplesPerNode)
                    {
                        if (oldestIsArchived)
                        {
                            hasArchivedKey = archivedKeys!.MoveNext();
                        }
                        else
                        {
                            addedKeys.Remove(oldest);
                        }
                        virtualValues[oldest] = DataValue.Null;
                        projectedCount--;
                        if (hasRetainedBound && oldest == retainedBound)
                        {
                            hasRetainedBound = false;
                        }
                    }
                }
            }

            // Commit pass: at this point we know every value will succeed.
            var oldValues = new List<DataValue>();
            for (int i = 0; i < values.Count; i++)
            {
                DataValue value = values[i];
                if (!TryCreateKey(selector, in value, out HistoricalValueKey key))
                {
                    continue;
                }
                var timestamp = key.SourceTimestamp.ToDateTime();
                if (archive.Raw.TryGetValue(key, out DataValue prior))
                {
                    oldValues.Add(CloneValue(prior));
                    LogModification(
                        archive,
                        key,
                        prior,
                        updateType,
                        context.DefaultModificationInfo);
                }
                archive.Raw[key] = CloneValue(value);
                if (statuses[i].Code == StatusCodes.GoodEntryInserted.Code)
                {
                    EvictRawIfNeeded(archive, timestamp, cutoff);
                    LogModification(
                        archive,
                        key,
                        value,
                        HistoryUpdateType.Insert,
                        context.DefaultModificationInfo);
                }
            }
            return CreateOutcome(statuses, oldValues);
        }

        private static void FillStatuses(StatusCode[] statuses, StatusCode code)
        {
            for (int j = 0; j < statuses.Length; j++)
            {
                statuses[j] = code;
            }
        }

        private HistorianUpdateOutcome<Annotation> ApplyAnnotation(
            NodeId nodeId,
            ArrayOf<Annotation> annotations,
            HistoryUpdateType updateType)
        {
            if (annotations.IsNull)
            {
                throw new ArgumentNullException(nameof(annotations));
            }

            var timestamped = new HistorianAnnotation[annotations.Count];
            for (int i = 0; i < annotations.Count; i++)
            {
                Annotation annotation = annotations[i];
                if (annotation != null)
                {
                    timestamped[i] = new HistorianAnnotation(annotation.AnnotationTime, annotation);
                }
            }
            HistorianUpdateOutcome<HistorianAnnotation> outcome = ApplyTimestamped(
                nodeId, timestamped, updateType);
            var oldValues = new List<Annotation>(outcome.OldValues.Count);
            foreach (HistorianAnnotation value in outcome.OldValues)
            {
                oldValues.Add(value.Annotation);
            }
            return new HistorianUpdateOutcome<Annotation>(
                outcome.OperationResults, oldValues.ToArrayOf());
        }

        private static HistorianPage<HistoricalDataValue> ReadRawPage(
            NodeArchive archive,
            HistorianRawReadRequest request,
            bool hasResume,
            HistoricalValueKey resumeKey,
            uint remainingValues)
        {
            var start = request.StartTime.ToDateTime();
            var end = request.EndTime.ToDateTime();
            DateTime lo = request.IsForward ? start : end;
            DateTime hi = request.IsForward ? end : start;
            if (lo > hi)
            {
                (lo, hi) = (hi, lo);
            }
            DateTime windowMin = lo;
            DateTime windowMax = hi;

            uint cap = GetPageLimit(request.MaxValues, request.PageLimit);
            if (remainingValues > 0)
            {
                cap = Math.Min(cap, remainingValues);
            }
            // A page holds at most the archive's values plus the two bounds, so a short
            // archive does not allocate the full page limit.
            var output = new RawPageBuffer(
                (int)Math.Min(Math.Min(cap, kMaxValuesPerPage), (uint)archive.Raw.Count + 2));
            HistoricalValueKey lastEmitted = default;

            if (windowMin == windowMax)
            {
                // Read at an exact instant. A structured node can hold more
                // than one entry there, so the complete set is returned and
                // paged with the composite cursor.
                List<HistoricalValueKey> exact = GetKeysAt(archive, windowMin);
                if (exact.Count > 0)
                {
                    foreach (HistoricalValueKey key in exact)
                    {
                        if (hasResume && key <= resumeKey)
                        {
                            continue;
                        }
                        if (output.Count >= cap)
                        {
                            return CreateRawPage(output, lastEmitted, remainingValues);
                        }
                        output.Add(new HistoricalDataValue(
                            CloneRawValue(archive, key, archive.Raw[key]),
                            request.ReturnBounds));
                        lastEmitted = key;
                    }

                    if (!request.ReturnBounds || request.MaxValues == 1)
                    {
                        return new HistorianPage<HistoricalDataValue>(output);
                    }

                    foreach (KeyValuePair<HistoricalValueKey, DataValue> entry in archive.Raw.From(windowMax))
                    {
                        if (entry.Key.SourceTimestamp.ToDateTime() > windowMax)
                        {
                            if (output.Count >= cap)
                            {
                                return CreateRawPage(output, lastEmitted, remainingValues);
                            }
                            output.Add(new HistoricalDataValue(
                                CloneRawValue(archive, entry.Key, entry.Value), IsBound: true));
                            break;
                        }
                    }
                    return new HistorianPage<HistoricalDataValue>(output);
                }

                if (!request.ReturnBounds)
                {
                    return new HistorianPage<HistoricalDataValue>(output);
                }
            }

            // seek to the window (or the resume key) instead of walking the archive from one end;
            // the loop below still skips what lies before them.
            RawArchive.Range source = request.IsForward
                ? hasResume && resumeKey.SourceTimestamp.ToDateTime() >= windowMin
                    ? archive.Raw.From(resumeKey)
                    : archive.Raw.From(windowMin)
                : hasResume && resumeKey.SourceTimestamp.ToDateTime() <= windowMax
                    ? archive.Raw.DownFrom(resumeKey.SourceTimestamp.ToDateTime(), inclusive: true)
                    : archive.Raw.DownFrom(windowMax, inclusive: true);

            bool leadingBoundarySpecified = request.IsForward
                ? request.StartTime != DateTimeUtc.MinValue
                : request.EndTime != DateTimeUtc.MaxValue;
            bool trailingBoundarySpecified = request.IsForward
                ? request.EndTime != DateTimeUtc.MaxValue
                : request.StartTime != DateTimeUtc.MinValue;
            bool isOpenEnded = request.MaxValues > 0 &&
                (request.StartTime == DateTimeUtc.MinValue || request.EndTime == DateTimeUtc.MaxValue);

            if (request.ReturnBounds && leadingBoundarySpecified && !hasResume)
            {
                DateTime leadingBoundary = request.IsForward ? windowMin : windowMax;
                if (!ContainsTimestamp(archive, leadingBoundary))
                {
                    if (TryComputeLeadingBound(
                        archive,
                        request.IsForward,
                        windowMin,
                        windowMax,
                        out HistoricalDataValue bound,
                        out HistoricalValueKey boundKey))
                    {
                        output.Add(bound);
                        lastEmitted = boundKey;
                    }
                    else
                    {
                        output.Add(CreateMissingBound(leadingBoundary));
                        lastEmitted = HistoricalValueKey.FromTimestamp(leadingBoundary);
                    }
                }
            }

            bool capReached = output.Count >= cap;
            foreach (KeyValuePair<HistoricalValueKey, DataValue> entry in source)
            {
                var timestamp = entry.Key.SourceTimestamp.ToDateTime();
                if (request.IsForward)
                {
                    if (timestamp < windowMin || (hasResume && entry.Key <= resumeKey))
                    {
                        continue;
                    }
                    if (timestamp >= windowMax)
                    {
                        if (request.ReturnBounds && trailingBoundarySpecified)
                        {
                            if (capReached)
                            {
                                return CreateRawPage(output, lastEmitted, remainingValues);
                            }
                            output.Add(new HistoricalDataValue(
                                CloneRawValue(archive, entry.Key, entry.Value), IsBound: true));
                        }
                        return new HistorianPage<HistoricalDataValue>(output);
                    }
                }
                else
                {
                    if (timestamp > windowMax || (hasResume && entry.Key >= resumeKey))
                    {
                        continue;
                    }
                    if (timestamp <= windowMin)
                    {
                        if (request.ReturnBounds && trailingBoundarySpecified)
                        {
                            if (capReached)
                            {
                                return CreateRawPage(output, lastEmitted, remainingValues);
                            }
                            output.Add(new HistoricalDataValue(
                                CloneRawValue(archive, entry.Key, entry.Value), IsBound: true));
                        }
                        return new HistorianPage<HistoricalDataValue>(output);
                    }
                }

                // The page is already full and here is another qualifying in-window value:
                // this is the proof that more data remains, so page now with a resume token.
                // Deferring the token until the next value is seen avoids emitting a spurious
                // ContinuationPoint on the final page (OPC UA Part 11; CTT HA Read Raw 008/009).
                if (capReached)
                {
                    return CreateRawPage(output, lastEmitted, remainingValues);
                }

                DataValue value = CloneRawValue(archive, entry.Key, entry.Value);
                output.Add(new HistoricalDataValue(value));
                lastEmitted = entry.Key;
                capReached = output.Count >= cap;
            }

            if (request.ReturnBounds && trailingBoundarySpecified)
            {
                if (capReached)
                {
                    return CreateRawPage(output, lastEmitted, remainingValues);
                }
                output.Add(CreateMissingBound(request.IsForward ? windowMax : windowMin));
            }
            else if (request.ReturnBounds && isOpenEnded && output.Count > 0 && output.Count < cap)
            {
                var previousTimestamp = output.Last.Value.SourceTimestamp.ToDateTime();
                output.Add(CreateMissingBound(previousTimestamp.AddSeconds(request.IsForward ? 1 : -1)));
            }

            return new HistorianPage<HistoricalDataValue>(output);
        }

        private static uint GetPageLimit(uint maxValues, uint pageLimit)
        {
            uint cap = kMaxValuesPerPage;
            if (maxValues > 0)
            {
                cap = Math.Min(cap, maxValues);
            }
            if (pageLimit > 0)
            {
                cap = Math.Min(cap, pageLimit);
            }
            return cap;
        }

        private static HistorianPage<HistoricalDataValue> CreateRawPage(
            RawPageBuffer output,
            HistoricalValueKey lastEmitted,
            uint remainingValues)
        {
            if (remainingValues > 0 && output.Count >= remainingValues)
            {
                return new HistorianPage<HistoricalDataValue>(output);
            }
            return new HistorianPage<HistoricalDataValue>(
                output,
                EncodeCursor(lastEmitted, remainingValues > 0 ? remainingValues - (uint)output.Count : 0));
        }

        private static bool TryComputeLeadingBound(
            NodeArchive archive,
            bool isForward,
            DateTime windowMin,
            DateTime windowMax,
            out HistoricalDataValue bound,
            out HistoricalValueKey boundKey)
        {
            if (isForward)
            {
                // the newest entry before the window
                foreach (KeyValuePair<HistoricalValueKey, DataValue> entry in
                    archive.Raw.DownFrom(windowMin, inclusive: false))
                {
                    if (entry.Value.IsNull)
                    {
                        break;
                    }
                    bound = new HistoricalDataValue(CloneRawValue(archive, entry.Key, entry.Value), IsBound: true);
                    boundKey = entry.Key;
                    return true;
                }
            }
            else
            {
                foreach (KeyValuePair<HistoricalValueKey, DataValue> entry in archive.Raw.From(windowMax))
                {
                    if (entry.Key.SourceTimestamp.ToDateTime() > windowMax)
                    {
                        bound = new HistoricalDataValue(CloneRawValue(archive, entry.Key, entry.Value), IsBound: true);
                        boundKey = entry.Key;
                        return true;
                    }
                }
            }

            bound = default;
            boundKey = default;
            return false;
        }

        private static HistoricalDataValue CreateMissingBound(DateTime timestamp)
        {
            return new HistoricalDataValue(
                new DataValue(
                    Variant.Null,
                    StatusCodes.BadBoundNotFound,
                    sourceTimestamp: timestamp,
                    serverTimestamp: DateTimeUtc.MinValue),
                IsBound: true);
        }

        private static HistorianPage<ModifiedDataValue> ReadModifiedPage(
            NodeArchive archive,
            HistorianModifiedReadRequest request,
            bool hasResume,
            ModifiedResumePosition resumePosition)
        {
            bool isForward = request.IsForward;
            DateTimeUtc lo = request.StartTime <= request.EndTime ? request.StartTime : request.EndTime;
            DateTimeUtc hi = request.StartTime <= request.EndTime ? request.EndTime : request.StartTime;

            uint cap = request.MaxValues > 0 ? request.MaxValues : kMaxValuesPerPage;
            if (request.PageLimit > 0)
            {
                cap = Math.Min(cap, request.PageLimit);
            }
            var output = new List<ModifiedDataValue>((int)Math.Min(cap, kMaxValuesPerPage));

            // seek to the start of the page, so a page costs its own values and not the
            // whole log. A legacy cursor has no modification time: it seeks to its
            // timestamp and the entries before its sequence are skipped below.
            ModifiedResumePosition position = hasResume && !resumePosition.UseLegacySequenceOnly
                ? resumePosition
                : EdgeOfTimestamp(hasResume ? resumePosition.SourceTimestamp : isForward ? lo : hi, isForward);
            ModificationEntry? lastEmitted = null;

            foreach (ModificationEntry entry in isForward
                ? archive.ModifiedIndex.After(position)
                : archive.ModifiedIndex.Before(position))
            {
                DateTimeUtc timestamp = entry.Value.SourceTimestamp;
                if (isForward ? timestamp < lo : timestamp > hi)
                {
                    continue;
                }
                // the end of the range is exclusive, unless the range is a single timestamp
                if (lo == hi
                    ? timestamp != lo
                    : isForward ? timestamp >= hi : timestamp <= lo)
                {
                    break;
                }
                if (hasResume &&
                    resumePosition.UseLegacySequenceOnly &&
                    timestamp == resumePosition.SourceTimestamp &&
                    (isForward
                        ? entry.Sequence >= resumePosition.Sequence
                        : entry.Sequence <= resumePosition.Sequence))
                {
                    continue;
                }

                if (output.Count >= cap)
                {
                    return new HistorianPage<ModifiedDataValue>(
                        output,
                        EncodeModifiedCursor(lastEmitted!));
                }
                output.Add(new ModifiedDataValue(CloneValue(entry.Value), CloneInfo(entry.Info)));
                lastEmitted = entry;
            }

            return new HistorianPage<ModifiedDataValue>(output);
        }

        /// <summary>
        /// The position before the first (or after the last) modification of a timestamp.
        /// </summary>
        private static ModifiedResumePosition EdgeOfTimestamp(DateTimeUtc timestamp, bool first)
        {
            // the modifications of a timestamp are ordered newest first
            return first
                ? new ModifiedResumePosition(
                    timestamp, DateTimeUtc.MaxValue, long.MaxValue, UseLegacySequenceOnly: false)
                : new ModifiedResumePosition(
                    timestamp, DateTimeUtc.MinValue, long.MinValue, UseLegacySequenceOnly: false);
        }

        private static int CompareModifiedPosition(
            ModificationEntry entry,
            ModifiedResumePosition position)
        {
            int comparison = entry.Value.SourceTimestamp.CompareTo(
                position.SourceTimestamp);
            if (comparison != 0)
            {
                return comparison;
            }
            comparison = position.ModificationTime.CompareTo(
                entry.Info.ModificationTime);
            return comparison != 0
                ? comparison
                : position.Sequence.CompareTo(entry.Sequence);
        }

        private static HistorianResumeToken EncodeModifiedCursor(
            ModificationEntry entry)
        {
            byte[] key = new byte[kModifiedCursorKeyLength];
            Span<byte> span = key;
            BinaryPrimitives.WriteInt32LittleEndian(
                span,
                kModifiedCursorKeyMagic);
            BinaryPrimitives.WriteInt32LittleEndian(
                span[sizeof(int)..],
                kModifiedCursorKeyVersion);
            BinaryPrimitives.WriteInt64LittleEndian(
                span[(2 * sizeof(int))..],
                entry.Info.ModificationTime.ToDateTime().ToBinary());
            return HistorianResumeToken.FromCursor(
                new HistorianResumeCursor(
                    entry.Value.SourceTimestamp,
                    ByteString.From(key),
                    entry.Sequence));
        }

        private static bool TryDecodeModifiedCursor(
            NodeArchive archive,
            HistorianResumeToken token,
            out ModifiedResumePosition position)
        {
            if (token.IsEmpty)
            {
                position = default;
                return false;
            }
            if (!token.TryGetCursor(out HistorianResumeCursor cursor) ||
                cursor.Sequence <= 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadContinuationPointInvalid);
            }
            if (cursor.Key.IsEmpty)
            {
                ModificationEntry? boundary = archive.ModifiedLog.FirstOrDefault(
                    entry =>
                        entry.Value.SourceTimestamp == cursor.Timestamp &&
                        entry.Sequence == cursor.Sequence);
                position = boundary == null
                    ? new ModifiedResumePosition(
                        cursor.Timestamp,
                        default,
                        cursor.Sequence,
                        UseLegacySequenceOnly: true)
                    : new ModifiedResumePosition(
                        cursor.Timestamp,
                        boundary.Info.ModificationTime,
                        cursor.Sequence,
                        UseLegacySequenceOnly: false);
                return true;
            }

            ReadOnlySpan<byte> key = cursor.Key.Span;
            if (key.Length != kModifiedCursorKeyLength ||
                BinaryPrimitives.ReadInt32LittleEndian(key) !=
                    kModifiedCursorKeyMagic ||
                BinaryPrimitives.ReadInt32LittleEndian(key[sizeof(int)..]) !=
                    kModifiedCursorKeyVersion)
            {
                throw new ServiceResultException(
                    StatusCodes.BadContinuationPointInvalid);
            }
            try
            {
                position = new ModifiedResumePosition(
                    cursor.Timestamp,
                    new DateTimeUtc(DateTime.FromBinary(
                        BinaryPrimitives.ReadInt64LittleEndian(
                            key[(2 * sizeof(int))..]))),
                    cursor.Sequence,
                    UseLegacySequenceOnly: false);
                return true;
            }
            catch (ArgumentException exception)
            {
                throw new ServiceResultException(
                    StatusCodes.BadContinuationPointInvalid,
                    exception.Message,
                    exception);
            }
        }

        private static HistorianPage<HistorianAnnotation> ReadAnnotationsPage(
            NodeArchive archive,
            HistorianAnnotationReadRequest request,
            HistorianResumeToken resumeToken,
            bool useSourceTimestamp)
        {
            var start = request.StartTime.ToDateTime();
            var end = request.EndTime.ToDateTime();
            DateTime lo = start <= end ? start : end;
            DateTime hi = start <= end ? end : start;

            bool isOpenEnded = request.MaxValues > 0 &&
                (request.StartTime == DateTimeUtc.MinValue || request.EndTime == DateTimeUtc.MaxValue);
            bool hasResume = TryDecodeAnnotationCursor(resumeToken, out AnnotationKey resumeAt, out uint remaining);
            if (isOpenEnded && hasResume && (remaining == 0 || remaining > request.MaxValues))
            {
                throw new ServiceResultException(StatusCodes.BadContinuationPointInvalid);
            }
            remaining = isOpenEnded ? hasResume ? remaining : request.MaxValues : 0;
            uint cap = GetPageLimit(request.MaxValues, request.PageLimit);
            if (remaining > 0)
            {
                cap = Math.Min(cap, remaining);
            }
            var output = new List<HistorianAnnotation>((int)cap);
            IEnumerable<KeyValuePair<AnnotationKey, HistorianAnnotation>> source = useSourceTimestamp
                ? archive.Annotations
                : archive.Annotations.OrderBy(entry => entry.Key.AnnotationTime)
                    .ThenBy(entry => entry.Key.SourceTimestamp);
            if (!request.IsForward)
            {
                source = source.Reverse();
            }
            AnnotationKey lastEmittedKey = default;
            foreach (KeyValuePair<AnnotationKey, HistorianAnnotation> entry in source)
            {
                AnnotationKey position = useSourceTimestamp
                    ? entry.Key
                    : new AnnotationKey(entry.Key.AnnotationTime, entry.Key.SourceTimestamp);
                DateTime timestamp = position.SourceTimestamp;
                bool exactInstant = lo == hi;
                bool outside = exactInstant
                    ? timestamp != lo
                    : request.IsForward
                        ? timestamp < lo || timestamp >= hi
                        : timestamp <= lo || timestamp > hi;
                if (outside)
                {
                    continue;
                }
                if (hasResume)
                {
                    int comparison = position.CompareTo(resumeAt);
                    if (request.IsForward ? comparison <= 0 : comparison >= 0)
                    {
                        continue;
                    }
                }

                if (output.Count >= cap)
                {
                    if (remaining > 0 && output.Count >= remaining)
                    {
                        return new HistorianPage<HistorianAnnotation>(output);
                    }
                    return new HistorianPage<HistorianAnnotation>(
                        output,
                        EncodeAnnotationCursor(lastEmittedKey, remaining > 0 ? remaining - (uint)output.Count : 0));
                }
                output.Add(new HistorianAnnotation(
                    entry.Value.SourceTimestamp, CloneAnnotation(entry.Value.Annotation)));
                lastEmittedKey = position;
            }

            return new HistorianPage<HistorianAnnotation>(output);
        }

        /// <summary>
        /// Returns the archive of the node, creating it under <see cref="m_lock"/> when it
        /// does not exist yet. The lookup itself takes no lock. Callers must not hold the
        /// archive lock of any node, because the provider lock is taken before an archive lock.
        /// A caller that then locks the archive must check <see cref="NodeArchive.IsRemoved"/>
        /// and look the archive up again when <see cref="Forget"/> removed it in between.
        /// </summary>
        private NodeArchive GetOrCreateArchive(NodeId nodeId)
        {
            if (m_archives.TryGetValue(nodeId, out NodeArchive? archive))
            {
                return archive;
            }
            lock (m_lock)
            {
                if (!m_archives.TryGetValue(nodeId, out archive))
                {
                    archive = new NodeArchive(GetKeySelector(nodeId));
                    m_archives[nodeId] = archive;
                }
                return archive;
            }
        }

        /// <summary>
        /// Removes the archive of the node and marks it removed under its own lock, so a
        /// writer that looked it up before the removal retries against the new archive
        /// instead of writing into the detached one. Callers hold <see cref="m_lock"/>.
        /// </summary>
        private bool RemoveArchive(NodeId nodeId)
        {
            if (!m_archives.TryRemove(nodeId, out NodeArchive? archive))
            {
                return false;
            }
            lock (archive.Sync)
            {
                archive.IsRemoved = true;
            }
            return true;
        }

        /// <summary>
        /// Returns the uniqueness-key selector registered for the node, or
        /// the timestamp-only default used by ordinary raw history.
        /// The lookup takes no lock.
        /// </summary>
        private IHistorianStructuredDataKeySelector GetKeySelector(NodeId nodeId)
        {
            return m_keySelectors.TryGetValue(
                nodeId,
                out IHistorianStructuredDataKeySelector? selector)
                ? selector
                : TimestampStructuredDataKeySelector.Instance;
        }

        private static bool TryCreateKey(
            IHistorianStructuredDataKeySelector selector,
            in DataValue value,
            out HistoricalValueKey key)
        {
            if (!selector.TryGetUniquenessKey(in value, out ByteString uniquenessKey))
            {
                key = default;
                return false;
            }
            key = new HistoricalValueKey(value.SourceTimestamp, uniquenessKey);
            return true;
        }

        private static bool IsInRange(HistoricalValueKey key, DateTime start, DateTime end)
        {
            var timestamp = key.SourceTimestamp.ToDateTime();
            return timestamp >= start && timestamp < end;
        }

        /// <summary>
        /// Returns every key stored at the timestamp, in archive order.
        /// Structured nodes can hold more than one.
        /// </summary>
        private static List<HistoricalValueKey> GetKeysAt(NodeArchive archive, DateTime timestamp)
        {
            var keys = new List<HistoricalValueKey>();
            foreach (KeyValuePair<HistoricalValueKey, DataValue> entry in archive.Raw.From(timestamp))
            {
                if (entry.Key.SourceTimestamp.ToDateTime() != timestamp)
                {
                    break;
                }
                keys.Add(entry.Key);
            }
            return keys;
        }

        private static bool ContainsTimestamp(NodeArchive archive, DateTime timestamp)
        {
            foreach (KeyValuePair<HistoricalValueKey, DataValue> entry in archive.Raw.From(timestamp))
            {
                return entry.Key.SourceTimestamp.ToDateTime() == timestamp;
            }
            return false;
        }

        private DateTime GetRawRetentionCutoff()
        {
            if (m_options.RawDataRetentionPeriod == TimeSpan.Zero)
            {
                return DateTime.MinValue;
            }
            long now = m_timeProvider.GetUtcNow().UtcDateTime.Ticks;
            return new DateTime(Math.Max(0, now - m_options.RawDataRetentionPeriod.Ticks), DateTimeKind.Utc);
        }

        private static void EvictExpiredRaw(NodeArchive archive, DateTime cutoff)
        {
            if (cutoff == DateTime.MinValue)
            {
                return;
            }

            while (archive.Raw.Count > 1)
            {
                HistoricalValueKey oldest = archive.Raw.FirstKey;
                if (oldest.SourceTimestamp.ToDateTime() >= cutoff ||
                    !archive.Raw.TryGetSecondKey(out HistoricalValueKey second) ||
                    second.SourceTimestamp.ToDateTime() > cutoff)
                {
                    break;
                }

                // Keep the newest value at or before the cutoff as the retained window's start bound.
                archive.Raw.Remove(oldest);
            }
            if (archive.Raw.Count == 0)
            {
                archive.LatestRawTimestamp = DateTime.MinValue;
            }
        }

        private void EvictRawIfNeeded(NodeArchive archive, DateTime newestInsertedTimestamp, DateTime cutoff)
        {
            if (newestInsertedTimestamp > archive.LatestRawTimestamp)
            {
                archive.LatestRawTimestamp = newestInsertedTimestamp;
            }
            EvictExpiredRaw(archive, cutoff);

            if (m_options.MaxSamplesPerNode > 0)
            {
                while (archive.Raw.Count > m_options.MaxSamplesPerNode)
                {
                    archive.Raw.Remove(archive.Raw.FirstKey);
                }
            }
        }

        private bool CanStoreRaw(NodeArchive archive, HistoricalValueKey key, DateTime cutoff)
        {
            HistoricalValueKey oldest = m_options.MaxSamplesPerNode > 0 &&
                archive.Raw.Count >= m_options.MaxSamplesPerNode ? archive.Raw.FirstKey : default;
            return CanStoreRaw(key, cutoff, archive.Raw.Count, oldest);
        }

        private bool CanStoreRaw(HistoricalValueKey key, DateTime cutoff, int count, HistoricalValueKey oldest)
        {
            return key.SourceTimestamp.ToDateTime() >= cutoff &&
                (m_options.MaxSamplesPerNode == 0 || count < m_options.MaxSamplesPerNode || key > oldest);
        }

        private static DataValue CloneRawValue(NodeArchive archive, HistoricalValueKey key, in DataValue value)
        {
            if (archive.PriorValueCounts.ContainsKey(key) ||
                archive.AnnotationCounts.ContainsKey(key.SourceTimestamp.ToDateTime()))
            {
                return value.WithStatus(value.StatusCode.WithAggregateBits(
                    value.StatusCode.AggregateBits | AggregateBits.ExtraData));
            }
            return value;
        }

        private static void RefreshLatestRawTimestamp(NodeArchive archive)
        {
            archive.LatestRawTimestamp = archive.Raw.Count > 0
                ? archive.Raw.LastKey.SourceTimestamp.ToDateTime()
                : DateTime.MinValue;
        }

        private void EvictAnnotationsIfNeeded(NodeArchive archive)
        {
            if (m_options.MaxAnnotationsPerNode == 0 || archive.Annotations.Count <= m_options.MaxAnnotationsPerNode)
            {
                return;
            }

            while (archive.Annotations.Count > m_options.MaxAnnotationsPerNode)
            {
                AnnotationKey oldest = archive.Annotations.Keys.First();
                RemoveAnnotation(archive, oldest);
            }
        }

        private static void RemoveAnnotation(NodeArchive archive, AnnotationKey key)
        {
            if (archive.Annotations.Remove(key) &&
                archive.AnnotationCounts.TryGetValue(key.SourceTimestamp, out int count))
            {
                if (count == 1)
                {
                    archive.AnnotationCounts.Remove(key.SourceTimestamp);
                }
                else
                {
                    archive.AnnotationCounts[key.SourceTimestamp] = count - 1;
                }
            }
        }

        private void LogModification(
            NodeArchive archive,
            HistoricalValueKey key,
            in DataValue prior,
            HistoryUpdateType updateType,
            ModificationInfo defaultInfo)
        {
            var info = new ModificationInfo
            {
                ModificationTime = defaultInfo.ModificationTime,
                UpdateType = updateType,
                UserName = defaultInfo.UserName
            };
            var entry = new ModificationEntry(key, CloneValue(prior), info, ++archive.SequenceCounter);
            archive.ModifiedLog.AddLast(entry);
            archive.ModifiedIndex.Add(entry);
            if (updateType != HistoryUpdateType.Insert)
            {
                archive.PriorValueCounts.TryGetValue(key, out int count);
                archive.PriorValueCounts[key] = count + 1;
            }

            if (m_options.MaxModifiedEntriesPerNode > 0 &&
                archive.ModifiedLog.Count > m_options.MaxModifiedEntriesPerNode)
            {
                RemoveModification(archive, archive.ModifiedLog.First!);
            }
        }

        private static void RemoveModification(NodeArchive archive, LinkedListNode<ModificationEntry> node)
        {
            ModificationEntry entry = node.Value;
            if (entry.Info.UpdateType != HistoryUpdateType.Insert &&
                archive.PriorValueCounts.TryGetValue(entry.Key, out int count))
            {
                if (count == 1)
                {
                    archive.PriorValueCounts.Remove(entry.Key);
                }
                else
                {
                    archive.PriorValueCounts[entry.Key] = count - 1;
                }
            }
            archive.ModifiedLog.Remove(node);
            archive.ModifiedIndex.Remove(entry);
        }

        /// <inheritdoc/>
        public ValueTask<HistorianPage<HistorianAnnotation>> ReadAnnotationsWithTimestampsAsync(
            HistorianOperationContext context,
            HistorianAnnotationReadRequest request,
            HistorianResumeToken resumeToken,
            CancellationToken ct)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            ct.ThrowIfCancellationRequested();
            if (!m_archives.TryGetValue(request.NodeId, out NodeArchive? archive))
            {
                return new ValueTask<HistorianPage<HistorianAnnotation>>(HistorianPage<HistorianAnnotation>.Empty);
            }
            lock (archive.Sync)
            {
                if (archive.IsRemoved)
                {
                    return new ValueTask<HistorianPage<HistorianAnnotation>>(HistorianPage<HistorianAnnotation>.Empty);
                }
                return new ValueTask<HistorianPage<HistorianAnnotation>>(
                    ReadAnnotationsPage(archive, request, resumeToken, useSourceTimestamp: true));
            }
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<HistorianAnnotation>> InsertAnnotationsWithTimestampsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<HistorianAnnotation> annotations,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<HistorianAnnotation>>(
                ApplyTimestamped(nodeId, annotations, HistoryUpdateType.Insert));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<HistorianAnnotation>> ReplaceAnnotationsWithTimestampsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<HistorianAnnotation> annotations,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<HistorianAnnotation>>(
                ApplyTimestamped(nodeId, annotations, HistoryUpdateType.Replace));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<HistorianAnnotation>> UpdateAnnotationsWithTimestampsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<HistorianAnnotation> annotations,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<HistorianAnnotation>>(
                ApplyTimestamped(nodeId, annotations, HistoryUpdateType.Update));
        }

        /// <inheritdoc/>
        public ValueTask<HistorianUpdateOutcome<HistorianAnnotation>> DeleteAnnotationsWithTimestampsAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<HistorianAnnotation> annotations,
            CancellationToken ct)
        {
            return new ValueTask<HistorianUpdateOutcome<HistorianAnnotation>>(
                ApplyTimestamped(nodeId, annotations, HistoryUpdateType.Delete));
        }

        private HistorianUpdateOutcome<HistorianAnnotation> ApplyTimestamped(
            NodeId nodeId,
            ArrayOf<HistorianAnnotation> annotations,
            HistoryUpdateType type)
        {
            if (annotations.IsNull)
            {
                throw new ArgumentNullException(nameof(annotations));
            }
            while (true)
            {
                NodeArchive archive = GetOrCreateArchive(nodeId);
                lock (archive.Sync)
                {
                    if (!archive.IsRemoved)
                    {
                        return ApplyTimestampedCore(archive, annotations, type);
                    }
                }
            }
        }

        /// <summary>
        /// Applies an annotation update. Callers hold the archive lock.
        /// </summary>
        private HistorianUpdateOutcome<HistorianAnnotation> ApplyTimestampedCore(
            NodeArchive archive,
            ArrayOf<HistorianAnnotation> annotations,
            HistoryUpdateType type)
        {
            var statuses = new StatusCode[annotations.Count];
            var oldValues = new List<HistorianAnnotation>();
            for (int i = 0; i < annotations.Count; i++)
            {
                HistorianAnnotation item = annotations[i];
                if (item.Annotation == null)
                {
                    statuses[i] = StatusCodes.BadInvalidArgument;
                    continue;
                }
                var key = new AnnotationKey(
                    item.SourceTimestamp.ToDateTime(),
                    item.Annotation.AnnotationTime.ToDateTime());
                bool exists = archive.Annotations.TryGetValue(key, out HistorianAnnotation prior);
                if (type == HistoryUpdateType.Delete)
                {
                    if (!exists)
                    {
                        statuses[i] = StatusCodes.BadNoEntryExists;
                    }
                    else
                    {
                        RemoveAnnotation(archive, key);
                        oldValues.Add(new HistorianAnnotation(
                            prior.SourceTimestamp,
                            CloneAnnotation(prior.Annotation)));
                        statuses[i] = StatusCodes.Good;
                    }
                }
                else if ((type == HistoryUpdateType.Insert && exists) ||
                    (type == HistoryUpdateType.Replace && !exists))
                {
                    statuses[i] = exists ? StatusCodes.BadEntryExists : StatusCodes.BadNoEntryExists;
                }
                else
                {
                    if (exists)
                    {
                        oldValues.Add(new HistorianAnnotation(
                            prior.SourceTimestamp,
                            CloneAnnotation(prior.Annotation)));
                    }
                    archive.Annotations[key] = new HistorianAnnotation(
                        item.SourceTimestamp,
                        CloneAnnotation(item.Annotation));
                    statuses[i] = exists ? StatusCodes.GoodEntryReplaced : StatusCodes.GoodEntryInserted;
                    if (!exists)
                    {
                        archive.AnnotationCounts.TryGetValue(key.SourceTimestamp, out int count);
                        archive.AnnotationCounts[key.SourceTimestamp] = count + 1;
                        EvictAnnotationsIfNeeded(archive);
                    }
                }
            }
            return CreateOutcome(statuses, oldValues);
        }

        private static DataValue CloneValue(in DataValue source)
        {
            // DataValue is a readonly struct; copy is by value.
            return source;
        }

        private static Annotation CloneAnnotation(Annotation source)
        {
            return new Annotation
            {
                Message = source.Message,
                UserName = source.UserName,
                AnnotationTime = source.AnnotationTime
            };
        }

        private static ModificationInfo CloneInfo(ModificationInfo source)
        {
            return new ModificationInfo
            {
                ModificationTime = source.ModificationTime,
                UpdateType = source.UpdateType,
                UserName = source.UserName
            };
        }

        private static HistorianUpdateOutcome<T> CreateOutcome<T>(
            StatusCode[] statuses,
            List<T>? oldValues = null,
            bool transactionRolledBack = false)
        {
            return new HistorianUpdateOutcome<T>(
                statuses.ToArrayOf(),
                oldValues == null ? [] : oldValues.ToArrayOf(),
                transactionRolledBack: transactionRolledBack);
        }

        private static HistorianResumeToken EncodeAnnotationCursor(AnnotationKey key, uint remainingValues)
        {
            byte[] buffer = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, key.AnnotationTime.ToBinary());
            return HistorianResumeToken.FromCursor(new HistorianResumeCursor(
                key.SourceTimestamp, ByteString.From(buffer), remainingValues));
        }

        private static bool TryDecodeAnnotationCursor(
            HistorianResumeToken token,
            out AnnotationKey key,
            out uint remainingValues)
        {
            key = default;
            remainingValues = 0;
            if (token.IsEmpty)
            {
                return false;
            }
            if (!token.TryGetCursor(out HistorianResumeCursor cursor) ||
                cursor.Key.Length != sizeof(long) ||
                cursor.Sequence > uint.MaxValue)
            {
                throw new ServiceResultException(StatusCodes.BadContinuationPointInvalid);
            }
            try
            {
                key = new AnnotationKey(
                    cursor.Timestamp.ToDateTime(),
                    DateTime.FromBinary(BinaryPrimitives.ReadInt64LittleEndian(cursor.Key.Span)));
                remainingValues = (uint)cursor.Sequence;
                return true;
            }
            catch (ArgumentException exception)
            {
                throw new ServiceResultException(StatusCodes.BadContinuationPointInvalid, exception.Message, exception);
            }
        }

        /// <summary>
        /// Encodes an exclusive composite cursor. Paging resumes strictly
        /// after this key, so entries that share a source timestamp are
        /// neither lost nor repeated across a page boundary.
        /// </summary>
        private static HistorianResumeToken EncodeCursor(HistoricalValueKey key, uint remainingValues)
        {
            return HistorianResumeToken.FromCursor(
                new HistorianResumeCursor(key.SourceTimestamp, key.UniquenessKey, remainingValues));
        }

        private static bool TryDecodeCursor(
            HistorianResumeToken token,
            out HistoricalValueKey key,
            out uint remainingValues)
        {
            remainingValues = 0;
            if (token.IsEmpty)
            {
                key = default;
                return false;
            }
            if (!token.TryGetCursor(out HistorianResumeCursor cursor) || cursor.Sequence > uint.MaxValue)
            {
                throw new ServiceResultException(StatusCodes.BadContinuationPointInvalid);
            }
            key = new HistoricalValueKey(cursor.Timestamp, cursor.Key);
            remainingValues = (uint)cursor.Sequence;
            return true;
        }

        private const int kMaxValuesPerPage = 1000;
        private const int kModifiedCursorKeyMagic = 0x4D434D31;
        private const int kModifiedCursorKeyVersion = 1;

        private const int kModifiedCursorKeyLength =
            (2 * sizeof(int)) + sizeof(long);

        /// <summary>
        /// Serializes changes to the node maps (registration, capabilities, archive creation
        /// and removal) and guards the event lists. The maps are concurrent dictionaries, so
        /// lookups take no lock; the contents of an archive are guarded by its own
        /// <see cref="NodeArchive.Sync"/>.
        /// </summary>
        private readonly Lock m_lock = new();
        private readonly InMemoryHistorianOptions m_options;
        private readonly TimeProvider m_timeProvider;
        private readonly NodeIdDictionary<NodeArchive> m_archives = [];
        private readonly NodeIdDictionary<CapabilityAssignment> m_capabilities = [];
        private readonly NodeIdDictionary<List<EventEntry>> m_events = [];
        private readonly NodeIdDictionary<IHistorianStructuredDataKeySelector> m_keySelectors = [];
        private long m_eventSequence;
        private long m_capabilityRevision;

        /// <summary>
        /// The raw values of one node in key order, kept in sorted chunks: a timestamp is found by
        /// binary search over the chunks and then within one chunk, and a read walks the archive
        /// from there with a struct cursor in either direction. A read (an at-time read in
        /// particular, which reads around every requested time) therefore no longer walks the
        /// archive from its oldest value under the provider lock, and allocates nothing to seek.
        /// Appending and evicting the oldest values touch only the last and the first chunk.
        /// </summary>
        private sealed class RawArchive : IEnumerable<KeyValuePair<HistoricalValueKey, DataValue>>
        {
            /// <summary>
            /// The number of entries in one chunk: an insert out of order moves at most this many.
            /// </summary>
            private const int kChunkSize = 128;

            public int Count => m_count;

            /// <summary>
            /// The keys in archive order.
            /// </summary>
            public IEnumerable<HistoricalValueKey> Keys
            {
                get
                {
                    for (int cc = 0; cc < m_chunks.Count; cc++)
                    {
                        Chunk chunk = m_chunks[cc];
                        for (int ii = 0; ii < chunk.Count; ii++)
                        {
                            yield return chunk.Keys[ii];
                        }
                    }
                }
            }

            /// <summary>
            /// The oldest key; the archive must not be empty.
            /// </summary>
            public HistoricalValueKey FirstKey => m_chunks[0].Keys[0];

            /// <summary>
            /// The second oldest key, if the archive holds two entries.
            /// </summary>
            public bool TryGetSecondKey(out HistoricalValueKey key)
            {
                if (m_count < 2)
                {
                    key = default;
                    return false;
                }
                Chunk first = m_chunks[0];
                key = first.Count > 1 ? first.Keys[1] : m_chunks[1].Keys[0];
                return true;
            }

            /// <summary>
            /// The newest key; the archive must not be empty.
            /// </summary>
            public HistoricalValueKey LastKey
            {
                get
                {
                    Chunk last = m_chunks[^1];
                    return last.Keys[last.Count - 1];
                }
            }

            public DataValue this[HistoricalValueKey key]
            {
                get
                {
                    if (!TryGetValue(key, out DataValue value))
                    {
                        throw new KeyNotFoundException();
                    }
                    return value;
                }
                set => Set(key, value);
            }

            public bool ContainsKey(HistoricalValueKey key)
            {
                return TryFind(key, out _, out _);
            }

            public bool TryGetValue(HistoricalValueKey key, out DataValue value)
            {
                if (TryFind(key, out int chunk, out int index))
                {
                    value = m_chunks[chunk].Values[index];
                    return true;
                }
                value = default;
                return false;
            }

            public bool Remove(HistoricalValueKey key)
            {
                if (!TryFind(key, out int chunkIndex, out int index))
                {
                    return false;
                }
                Chunk chunk = m_chunks[chunkIndex];
                int tail = chunk.Count - index - 1;
                if (tail > 0)
                {
                    Array.Copy(chunk.Keys, index + 1, chunk.Keys, index, tail);
                    Array.Copy(chunk.Values, index + 1, chunk.Values, index, tail);
                }
                chunk.Count--;
                chunk.Keys[chunk.Count] = default;
                chunk.Values[chunk.Count] = default;
                if (chunk.Count == 0)
                {
                    m_chunks.RemoveAt(chunkIndex);
                }
                m_count--;
                return true;
            }

            /// <summary>
            /// The entries at or after <paramref name="timestamp"/>, oldest first.
            /// </summary>
            public Range From(DateTime timestamp)
            {
                return From(LowerKey(timestamp));
            }

            /// <summary>
            /// The entries at or after <paramref name="key"/>, oldest first.
            /// </summary>
            public Range From(HistoricalValueKey key)
            {
                LowerBound(key, out int chunk, out int index);
                return new Range(this, chunk, index, forward: true);
            }

            /// <summary>
            /// The entries before <paramref name="timestamp"/> (or, when
            /// <paramref name="inclusive"/>, at or before it), newest first.
            /// </summary>
            public Range DownFrom(DateTime timestamp, bool inclusive)
            {
                int chunk;
                int index;
                // keys clamp to the OPC UA maximum: from there on the next tick is the same key,
                // so an inclusive range at or past it is everything
                if (inclusive && timestamp.Ticks >= s_maxKeyTicks)
                {
                    chunk = m_chunks.Count;
                    index = 0;
                }
                else
                {
                    // every key of the timestamp sorts before the empty uniqueness key of the next tick
                    LowerBound(LowerKey(inclusive ? timestamp.AddTicks(1) : timestamp), out chunk, out index);
                }
                // the entry before the first one outside the range
                if (index > 0)
                {
                    index--;
                }
                else if (chunk > 0)
                {
                    chunk--;
                    index = m_chunks[chunk].Count - 1;
                }
                else
                {
                    chunk = -1;
                }
                return new Range(this, chunk, index, forward: false);
            }

            public Enumerator GetEnumerator()
            {
                return new Enumerator(this, 0, 0, forward: true);
            }

            IEnumerator<KeyValuePair<HistoricalValueKey, DataValue>>
                IEnumerable<KeyValuePair<HistoricalValueKey, DataValue>>.GetEnumerator()
            {
                return GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }

            private void Set(HistoricalValueKey key, DataValue value)
            {
                if (m_chunks.Count == 0)
                {
                    var chunk = new Chunk();
                    chunk.Keys[0] = key;
                    chunk.Values[0] = value;
                    chunk.Count = 1;
                    m_chunks.Add(chunk);
                    m_count = 1;
                    return;
                }
                LowerBound(key, out int chunkIndex, out int index);
                if (chunkIndex == m_chunks.Count)
                {
                    // after the newest entry: append
                    chunkIndex--;
                    index = m_chunks[chunkIndex].Count;
                }
                else if (m_chunks[chunkIndex].Keys[index].CompareTo(key) == 0)
                {
                    m_chunks[chunkIndex].Values[index] = value;
                    return;
                }
                Chunk target = m_chunks[chunkIndex];
                if (target.Count == kChunkSize)
                {
                    if (chunkIndex == m_chunks.Count - 1 && index == kChunkSize)
                    {
                        // appending in order: start a new chunk and keep the full ones full
                        target = new Chunk();
                        m_chunks.Add(target);
                        chunkIndex++;
                        index = 0;
                    }
                    else
                    {
                        // split the chunk in half and insert into the half that holds the position
                        var upper = new Chunk { Count = kChunkSize / 2 };
                        Array.Copy(target.Keys, kChunkSize / 2, upper.Keys, 0, kChunkSize / 2);
                        Array.Copy(target.Values, kChunkSize / 2, upper.Values, 0, kChunkSize / 2);
                        Array.Clear(target.Keys, kChunkSize / 2, kChunkSize / 2);
                        Array.Clear(target.Values, kChunkSize / 2, kChunkSize / 2);
                        target.Count = kChunkSize / 2;
                        m_chunks.Insert(chunkIndex + 1, upper);
                        if (index > kChunkSize / 2)
                        {
                            target = upper;
                            index -= kChunkSize / 2;
                        }
                    }
                }
                int tail = target.Count - index;
                if (tail > 0)
                {
                    Array.Copy(target.Keys, index, target.Keys, index + 1, tail);
                    Array.Copy(target.Values, index, target.Values, index + 1, tail);
                }
                target.Keys[index] = key;
                target.Values[index] = value;
                target.Count++;
                m_count++;
            }

            private bool TryFind(HistoricalValueKey key, out int chunk, out int index)
            {
                LowerBound(key, out chunk, out index);
                return chunk < m_chunks.Count && m_chunks[chunk].Keys[index].CompareTo(key) == 0;
            }

            /// <summary>
            /// The position of the first entry at or after <paramref name="key"/>, or
            /// (<see cref="List{T}.Count"/> of the chunks, 0) when every entry is before it.
            /// </summary>
            private void LowerBound(HistoricalValueKey key, out int chunk, out int index)
            {
                // the first chunk whose newest key is at or after the key
                int lo = 0;
                int hi = m_chunks.Count;
                while (lo < hi)
                {
                    int mid = (lo + hi) >>> 1;
                    Chunk candidate = m_chunks[mid];
                    if (candidate.Keys[candidate.Count - 1].CompareTo(key) < 0)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }
                chunk = lo;
                if (chunk == m_chunks.Count)
                {
                    index = 0;
                    return;
                }
                HistoricalValueKey[] keys = m_chunks[chunk].Keys;
                lo = 0;
                hi = m_chunks[chunk].Count - 1;
                while (lo < hi)
                {
                    int mid = (lo + hi) >>> 1;
                    if (keys[mid].CompareTo(key) < 0)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }
                index = lo;
            }

            private static HistoricalValueKey LowerKey(DateTime timestamp)
            {
                return HistoricalValueKey.FromTimestamp(
                    new DateTimeUtc(new DateTime(timestamp.Ticks, DateTimeKind.Utc)));
            }

            private static readonly long s_maxKeyTicks = DateTimeUtc.MaxValue.ToDateTime().Ticks;
            private readonly ChunkList m_chunks = new();
            private int m_count;

            private sealed class Chunk
            {
                public readonly HistoricalValueKey[] Keys = new HistoricalValueKey[kChunkSize];
                public readonly DataValue[] Values = new DataValue[kChunkSize];
                public int Count;
            }

            /// <summary>
            /// The chunks in key order. Removing the first chunk (retention evicting the oldest
            /// values, or a delete of the oldest range) only advances a head index instead of
            /// shifting every other chunk, so removing a long prefix costs one step per chunk;
            /// the free slots in front are reclaimed when the list grows.
            /// </summary>
            private sealed class ChunkList
            {
                public int Count => m_count;

                public Chunk this[int index] => m_items[m_head + index]!;

                public void Add(Chunk chunk)
                {
                    EnsureTail();
                    m_items[m_head + m_count++] = chunk;
                }

                public void Insert(int index, Chunk chunk)
                {
                    EnsureTail();
                    int position = m_head + index;
                    Array.Copy(m_items, position, m_items, position + 1, m_count - index);
                    m_items[position] = chunk;
                    m_count++;
                }

                public void RemoveAt(int index)
                {
                    if (index == 0)
                    {
                        m_items[m_head] = null;
                        m_head++;
                        m_count--;
                        if (m_count == 0)
                        {
                            m_head = 0;
                        }
                        return;
                    }
                    int position = m_head + index;
                    Array.Copy(m_items, position + 1, m_items, position, m_count - index - 1);
                    m_count--;
                    m_items[m_head + m_count] = null;
                }

                /// <summary>
                /// Makes room for one more chunk at the end: first by moving the chunks over the
                /// free slots in front when they are at least half the array, else by growing.
                /// </summary>
                private void EnsureTail()
                {
                    if (m_head + m_count < m_items.Length)
                    {
                        return;
                    }
                    if (m_head >= m_items.Length / 2)
                    {
                        Array.Copy(m_items, m_head, m_items, 0, m_count);
                        Array.Clear(m_items, m_count, m_head);
                    }
                    else
                    {
                        var items = new Chunk?[Math.Max(4, m_items.Length * 2)];
                        Array.Copy(m_items, m_head, items, 0, m_count);
                        m_items = items;
                    }
                    m_head = 0;
                }

                private Chunk?[] m_items = new Chunk?[4];
                private int m_head;
                private int m_count;
            }

            /// <summary>
            /// The entries from a position, in one direction. The archive must not change while
            /// a range is enumerated.
            /// </summary>
            public readonly struct Range : IEnumerable<KeyValuePair<HistoricalValueKey, DataValue>>
            {
                internal Range(RawArchive archive, int chunk, int index, bool forward)
                {
                    m_archive = archive;
                    m_chunk = chunk;
                    m_index = index;
                    m_forward = forward;
                }

                public Enumerator GetEnumerator()
                {
                    return new Enumerator(m_archive, m_chunk, m_index, m_forward);
                }

                IEnumerator<KeyValuePair<HistoricalValueKey, DataValue>>
                    IEnumerable<KeyValuePair<HistoricalValueKey, DataValue>>.GetEnumerator()
                {
                    return GetEnumerator();
                }

                IEnumerator IEnumerable.GetEnumerator()
                {
                    return GetEnumerator();
                }

                private readonly RawArchive m_archive;
                private readonly int m_chunk;
                private readonly int m_index;
                private readonly bool m_forward;
            }

            /// <summary>
            /// Walks the archive from a position, oldest first or newest first.
            /// </summary>
            public struct Enumerator : IEnumerator<KeyValuePair<HistoricalValueKey, DataValue>>
            {
                internal Enumerator(RawArchive archive, int chunk, int index, bool forward)
                {
                    m_chunks = archive.m_chunks;
                    m_chunk = chunk;
                    m_index = index;
                    m_forward = forward;
                    m_started = false;
                }

                public readonly KeyValuePair<HistoricalValueKey, DataValue> Current
                {
                    get
                    {
                        Chunk chunk = m_chunks[m_chunk];
                        return new KeyValuePair<HistoricalValueKey, DataValue>(
                            chunk.Keys[m_index], chunk.Values[m_index]);
                    }
                }

                readonly object IEnumerator.Current => Current;

                public bool MoveNext()
                {
                    if (m_chunk < 0 || m_chunk >= m_chunks.Count)
                    {
                        return false;
                    }
                    if (!m_started)
                    {
                        m_started = true;
                    }
                    else if (m_forward)
                    {
                        if (++m_index >= m_chunks[m_chunk].Count)
                        {
                            m_chunk++;
                            m_index = 0;
                        }
                    }
                    else if (--m_index < 0)
                    {
                        if (--m_chunk >= 0)
                        {
                            m_index = m_chunks[m_chunk].Count - 1;
                        }
                    }
                    return m_chunk >= 0 && m_chunk < m_chunks.Count &&
                        m_index >= 0 && m_index < m_chunks[m_chunk].Count;
                }

                public void Reset()
                {
                    throw new NotSupportedException();
                }

                public readonly void Dispose()
                {
                }

                private readonly ChunkList m_chunks;
                private int m_chunk;
                private int m_index;
                private readonly bool m_forward;
                private bool m_started;
            }
        }

        /// <summary>
        /// Collects the values of a raw page in an array that the page then wraps, so the
        /// values are not copied again into the page (a list would be copied by the
        /// conversion to <see cref="ArrayOf{T}"/>).
        /// </summary>
        private sealed class RawPageBuffer
        {
            public RawPageBuffer(int capacity)
            {
                m_values = capacity > 0 ? new HistoricalDataValue[capacity] : [];
            }

            public int Count { get; private set; }

            public HistoricalDataValue Last => m_values[Count - 1];

            public void Add(HistoricalDataValue value)
            {
                if (Count == m_values.Length)
                {
                    Array.Resize(ref m_values, Math.Max(4, m_values.Length * 2));
                }
                m_values[Count++] = value;
            }

            /// <summary>
            /// Hands a full buffer to the page without a copy. A partly filled buffer is
            /// copied to an array of its length, so the page does not keep the unused
            /// capacity alive.
            /// </summary>
            public static implicit operator ArrayOf<HistoricalDataValue>(RawPageBuffer buffer)
            {
                if (buffer.Count == 0)
                {
                    return [];
                }
                if (buffer.Count == buffer.m_values.Length)
                {
                    return new ArrayOf<HistoricalDataValue>(
                        new ReadOnlyMemory<HistoricalDataValue>(buffer.m_values));
                }
                return new ArrayOf<HistoricalDataValue>(
                    new ReadOnlyMemory<HistoricalDataValue>(buffer.m_values.AsSpan(0, buffer.Count).ToArray()));
            }

            private HistoricalDataValue[] m_values;
        }

        /// <summary>
        /// The modifications of one node ordered by source timestamp and, within a timestamp,
        /// newest first. Kept in sorted chunks, so a read seeks to its position by binary
        /// search and an insert or a removal moves the entries of one chunk only.
        /// </summary>
        private sealed class ModificationIndex
        {
            private const int kChunkSize = 128;

            public void Add(ModificationEntry entry)
            {
                if (m_chunks.Count == 0)
                {
                    m_chunks.Add([entry]);
                    return;
                }
                FindFirst(PositionOf(entry), inclusive: true, out int chunkIndex, out int index);
                if (chunkIndex == m_chunks.Count)
                {
                    // after the last entry: append
                    chunkIndex--;
                    index = m_chunks[chunkIndex].Count;
                }
                List<ModificationEntry> chunk = m_chunks[chunkIndex];
                if (chunk.Count == kChunkSize)
                {
                    if (chunkIndex == m_chunks.Count - 1 && index == kChunkSize)
                    {
                        // appending in order: start a new chunk and keep the full ones full
                        m_chunks.Add([entry]);
                        return;
                    }
                    const int half = kChunkSize / 2;
                    List<ModificationEntry> upper = chunk.GetRange(half, half);
                    chunk.RemoveRange(half, half);
                    m_chunks.Insert(chunkIndex + 1, upper);
                    if (index > half)
                    {
                        chunk = upper;
                        index -= half;
                    }
                }
                chunk.Insert(index, entry);
            }

            public void Remove(ModificationEntry entry)
            {
                FindFirst(PositionOf(entry), inclusive: true, out int chunkIndex, out int index);
                if (chunkIndex == m_chunks.Count ||
                    m_chunks[chunkIndex][index].Sequence != entry.Sequence)
                {
                    return;
                }
                m_chunks[chunkIndex].RemoveAt(index);
                if (m_chunks[chunkIndex].Count == 0)
                {
                    m_chunks.RemoveAt(chunkIndex);
                }
            }

            /// <summary>
            /// The entries after <paramref name="position"/>, in order.
            /// </summary>
            public IEnumerable<ModificationEntry> After(ModifiedResumePosition position)
            {
                FindFirst(position, inclusive: false, out int chunkIndex, out int index);
                for (; chunkIndex < m_chunks.Count; chunkIndex++, index = 0)
                {
                    List<ModificationEntry> chunk = m_chunks[chunkIndex];
                    for (; index < chunk.Count; index++)
                    {
                        yield return chunk[index];
                    }
                }
            }

            /// <summary>
            /// The entries before <paramref name="position"/>, in reverse order.
            /// </summary>
            public IEnumerable<ModificationEntry> Before(ModifiedResumePosition position)
            {
                FindFirst(position, inclusive: true, out int chunkIndex, out int index);
                while (true)
                {
                    while (--index >= 0)
                    {
                        yield return m_chunks[chunkIndex][index];
                    }
                    if (--chunkIndex < 0)
                    {
                        yield break;
                    }
                    index = m_chunks[chunkIndex].Count;
                }
            }

            private static ModifiedResumePosition PositionOf(ModificationEntry entry)
            {
                return new ModifiedResumePosition(
                    entry.Value.SourceTimestamp,
                    entry.Info.ModificationTime,
                    entry.Sequence,
                    UseLegacySequenceOnly: false);
            }

            /// <summary>
            /// Finds the first entry after <paramref name="position"/>, or at it when
            /// <paramref name="inclusive"/>. The result is (count of the chunks, 0) when
            /// there is none.
            /// </summary>
            private void FindFirst(
                in ModifiedResumePosition position,
                bool inclusive,
                out int chunkIndex,
                out int index)
            {
                int lo = 0;
                int hi = m_chunks.Count;
                while (lo < hi)
                {
                    int mid = (lo + hi) >>> 1;
                    List<ModificationEntry> candidate = m_chunks[mid];
                    if (IsBefore(candidate[^1], position, inclusive))
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }
                chunkIndex = lo;
                index = 0;
                if (chunkIndex == m_chunks.Count)
                {
                    return;
                }
                List<ModificationEntry> chunk = m_chunks[chunkIndex];
                hi = chunk.Count - 1;
                while (index < hi)
                {
                    int mid = (index + hi) >>> 1;
                    if (IsBefore(chunk[mid], position, inclusive))
                    {
                        index = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }
            }

            private static bool IsBefore(
                ModificationEntry entry,
                in ModifiedResumePosition position,
                bool inclusive)
            {
                int comparison = CompareModifiedPosition(entry, position);
                return inclusive ? comparison < 0 : comparison <= 0;
            }

            private readonly List<List<ModificationEntry>> m_chunks = [];
        }

        /// <summary>
        /// The history of one node. Every access to its contents holds <see cref="Sync"/>,
        /// so operations on different nodes do not wait on each other.
        /// </summary>
        private sealed class NodeArchive
        {
            /// <summary>
            /// Guards the archive's contents. Taken after <see cref="m_lock"/>, never before it.
            /// </summary>
            public Lock Sync { get; } = new();

            /// <summary>
            /// Set under <see cref="Sync"/> once the archive was removed from the provider.
            /// Readers treat a removed archive as missing and writers look the node up again.
            /// </summary>
            public bool IsRemoved { get; set; }

            /// <summary>
            /// The uniqueness-key selector of the node, bound to this archive. Set when the
            /// archive is created and by <see cref="RegisterStructured"/>, both under
            /// <see cref="m_lock"/> and <see cref="Sync"/>; writers read it under
            /// <see cref="Sync"/>, so a write that races <see cref="Forget"/> never applies a
            /// removed selector to a recreated archive.
            /// </summary>
            public IHistorianStructuredDataKeySelector KeySelector { get; set; }

            public NodeArchive(IHistorianStructuredDataKeySelector keySelector)
            {
                KeySelector = keySelector;
            }

            public RawArchive Raw { get; } = new();

            /// <summary>
            /// The modifications in the order they were made; the oldest is evicted first.
            /// </summary>
            public LinkedList<ModificationEntry> ModifiedLog { get; } = [];

            /// <summary>
            /// The entries of <see cref="ModifiedLog"/> in the order they are read.
            /// </summary>
            public ModificationIndex ModifiedIndex { get; } = new();

            public Dictionary<HistoricalValueKey, int> PriorValueCounts { get; } =
                new(HistoricalValueKeyComparer.Instance);

            public SortedDictionary<AnnotationKey, HistorianAnnotation> Annotations { get; } = [];
            public Dictionary<DateTime, int> AnnotationCounts { get; } = [];
            public DateTime LatestRawTimestamp { get; set; } = DateTime.MinValue;
            public int SequenceCounter;
        }

        private sealed record ModificationEntry(
            HistoricalValueKey Key,
            DataValue Value,
            ModificationInfo Info,
            int Sequence);

        private readonly record struct AnnotationKey(
            DateTime SourceTimestamp,
            DateTime AnnotationTime) : IComparable<AnnotationKey>
        {
            public int CompareTo(AnnotationKey other)
            {
                int comparison = SourceTimestamp.CompareTo(other.SourceTimestamp);
                return comparison != 0 ? comparison : AnnotationTime.CompareTo(other.AnnotationTime);
            }
        }

        private readonly record struct ModifiedResumePosition(
            DateTimeUtc SourceTimestamp,
            DateTimeUtc ModificationTime,
            long Sequence,
            bool UseLegacySequenceOnly);

        private sealed record EventEntry(HistorianEventRecord Record, long Sequence);
    }
}
