// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// A local xRegistry checkpoint authority. The last complete, validated journal frame is the
    /// selected checkpoint; the same journal retains decision receipts and optionally stages new payloads.
    /// This provider does not delete blobs, compact history or provide distributed fencing.
    /// </summary>
    public sealed class FileXRegistryStateStore : IXRegistryPayloadStateStore, IDisposable
    {
        /// <summary>
        /// Opens an exclusively owned local journal and its preexisting immutable payload directory.
        /// The caller owns their file/directory initialization and must exclude external writers.
        /// The required semantic validator checks manifest, Model provenance and allocation evidence
        /// together, throwing if it cannot establish them. It must not reenter this store.
        /// </summary>
        public FileXRegistryStateStore(
            XRegistryEntityKey registry,
            string journalPath,
            string payloadDirectory,
            Action<XRegistryStateCheckpoint> validateCheckpoint)
            : this(registry, journalPath, payloadDirectory, validateCheckpoint, null)
        {
        }

        /// <summary>
        /// Creates a store with an optional fault probe for the local journal tests.
        /// </summary>
        internal FileXRegistryStateStore(
            XRegistryEntityKey registry,
            string journalPath,
            string payloadDirectory,
            Action<XRegistryStateCheckpoint> validateCheckpoint,
            Action<AppendPhase>? fault)
        {
            if (registry is null || registry.Role != XRegistryEntityRole.Registry)
            {
                throw new ArgumentException("A Registry root key is required.", nameof(registry));
            }
            m_validateCheckpoint = validateCheckpoint ?? throw new ArgumentNullException(nameof(validateCheckpoint));
            m_registry = registry;
            m_journalPath = Path.GetFullPath(journalPath);
            m_payloadOwner = new DirectoryInfo(payloadDirectory).FullName;
            m_files = new FileSystemResourceStore(m_payloadOwner);
            PayloadStore = new ImmutablePayloadReader(this);
            m_fault = fault;
        }

        /// <summary>
        /// Gets the read-only resource store for payloads referenced by committed checkpoints, including
        /// historical ones. Read it outside publication callbacks. External files must not be overwritten
        /// or removed while the journal exists.
        /// </summary>
        public IXRegistryResourceStore PayloadStore { get; }

        /// <summary>
        /// Explicitly seeds a new file. Never call this as a recovery fallback. The caller must ensure
        /// the containing directory and the preexisting immutable payloads are durable before use.
        /// A failed bootstrap may leave an invalid file that recovery will refuse.
        /// </summary>
        public async ValueTask InitializeAsync(
            XRegistryStateCheckpoint initial,
            CancellationToken cancellationToken = default)
        {
            if (initial is null)
            {
                throw new ArgumentNullException(nameof(initial));
            }
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ValidateAsync(initial, cancellationToken).ConfigureAwait(false);
                byte[] body = XRegistryCheckpointCodec.Encode(initial, m_payloadOwner);
                using FileStream file = OpenFile(FileMode.CreateNew);
                await WriteFrameAsync(file, body, cancellationToken).ConfigureAwait(false);
                await FlushAsync(file, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <inheritdoc/>
        public async ValueTask<IXRegistryStateRevisionLease> CaptureAsync(
            XRegistryEntityKey registry,
            CancellationToken cancellationToken = default)
        {
            if (registry != m_registry)
            {
                throw new ArgumentException("The requested Registry is not owned by this journal.", nameof(registry));
            }
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using FileStream file = OpenFile(FileMode.Open);
                JournalState selected = await ReadJournalAsync(file, null, cancellationToken).ConfigureAwait(false);
                await ValidateAsync(selected.Head, cancellationToken, selected.Blobs).ConfigureAwait(false);
                await FlushAsync(file, cancellationToken).ConfigureAwait(false);
                return new RetainedCheckpoint(selected.Head);
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <inheritdoc/>
        public ValueTask<XRegistryStateDecision> PublishAsync(
            XRegistryStatePublication publication,
            Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>> preflightAsync,
            CancellationToken cancellationToken = default)
        {
            return PublishCoreAsync(publication, preflightAsync, null, cancellationToken);
        }

        /// <summary>
        /// Stages one new immutable payload in the journal before publishing the candidate checkpoint.
        /// The candidate must name the unused exact Version and an unused blob key and supply the
        /// byte length and SHA-256. An empty payload is valid; null is not. The complete frame must
        /// fit the journal's 16 MiB limit. The caller supplies fenced preflight; this method grants no access.
        /// On an uncertain result, look up the exact decision instead of retrying.
        /// </summary>
        public ValueTask<XRegistryStateDecision> PublishWithPayloadAsync(
            XRegistryStatePublication publication,
            XRegistryEntityKey version,
            ByteString payload,
            Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>> preflightAsync,
            CancellationToken cancellationToken = default)
        {
            if (version is null ||
                version.Role != XRegistryEntityRole.ExactVersion ||
                version.Registry != m_registry)
            {
                throw new ArgumentException("The staged payload requires an exact Version in this Registry.",
                    nameof(version));
            }
            if (payload.IsNull || payload.Length > XRegistryCheckpointCodec.MaxCheckpointBytes)
            {
                throw new ArgumentException("A staged payload must be present and fit the journal frame.",
                    nameof(payload));
            }
            return PublishCoreAsync(publication, preflightAsync, new StagedPayload(version, payload.Copy()),
                cancellationToken);
        }

        /// <inheritdoc/>
        public async ValueTask<XRegistryStateDecision> LookupDecisionAsync(
            XRegistryStateRevision attemptedRevision,
            CancellationToken cancellationToken = default)
        {
            if (attemptedRevision is null || attemptedRevision.Registry != m_registry)
            {
                throw new ArgumentException("The decision must belong to this Registry.", nameof(attemptedRevision));
            }
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using FileStream file = OpenFile(FileMode.Open);
                JournalState selected = await ReadJournalAsync(file, attemptedRevision, cancellationToken)
                    .ConfigureAwait(false);
                await ValidateAsync(selected.Head, cancellationToken, selected.Blobs).ConfigureAwait(false);
                if (selected.Attempt is not { } checkpoint)
                {
                    return XRegistryStateDecision.Indeterminate(attemptedRevision);
                }
                if (!ReferenceEquals(checkpoint, selected.Head))
                {
                    await ValidateAsync(checkpoint, cancellationToken, selected.Blobs).ConfigureAwait(false);
                }
                try
                {
                    await FlushAsync(file, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    return XRegistryStateDecision.DurabilityUncertain(attemptedRevision);
                }
                return XRegistryStateDecision.Durable(checkpoint);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return XRegistryStateDecision.Indeterminate(attemptedRevision);
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <summary>
        /// Releases the authority after callers stop using it.
        /// </summary>
        public void Dispose()
        {
            m_gate.Dispose();
            m_files.Dispose();
        }

        private async ValueTask<XRegistryStateDecision> PublishCoreAsync(
            XRegistryStatePublication publication,
            Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>> preflightAsync,
            StagedPayload? staged,
            CancellationToken cancellationToken)
        {
            if (publication is null)
            {
                throw new ArgumentNullException(nameof(publication));
            }
            if (preflightAsync is null)
            {
                throw new ArgumentNullException(nameof(preflightAsync));
            }
            XRegistryStateCheckpoint candidate = publication.Candidate;
            XRegistryStateDecision? outcome = null;
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using FileStream file = OpenFile(FileMode.Open);
                JournalState selected = await ReadJournalAsync(file, candidate.Revision, cancellationToken)
                    .ConfigureAwait(false);
                if (selected.DecisionIdUsed)
                {
                    // A duplicate token cannot establish that the original attempt did not publish.
                    return XRegistryStateDecision.Indeterminate(candidate.Revision);
                }
                if (selected.Head.Revision != publication.Expected.Revision)
                {
                    return XRegistryStateDecision.NotPublished(candidate.Revision);
                }
                int payloadIndex = staged is { } preparation ? FindStagedPayload(selected, candidate, preparation) : -1;
                XRegistryPayloadReference? added = payloadIndex >= 0 ? candidate.Payloads[payloadIndex] : null;
                CheckRetainedEvidence(selected.Head, candidate, added);
                await ValidateAsync(selected.Head, cancellationToken, selected.Blobs).ConfigureAwait(false);
                await ValidateAsync(candidate, cancellationToken, selected.Blobs, added).ConfigureAwait(false);
                ByteString payloadBytes = staged is { } content ? content.Bytes : default;
                byte[] body = XRegistryCheckpointCodec.Encode(
                    candidate, m_payloadOwner, payloadIndex, payloadBytes);
                await FlushAsync(file, cancellationToken).ConfigureAwait(false);

                string? key = await preflightAsync(selected.Head, cancellationToken).ConfigureAwait(false);
                if (!publication.CanPublish(selected.Head, key))
                {
                    return XRegistryStateDecision.NotPublished(candidate.Revision);
                }
                cancellationToken.ThrowIfCancellationRequested();
                outcome = await AppendAsync(file, candidate, body, staged.HasValue).ConfigureAwait(false);
                return outcome;
            }
            catch (Exception e) when (outcome is not null && (e is IOException or UnauthorizedAccessException))
            {
                return outcome.Disposition == XRegistryStateDisposition.NotPublished
                    ? outcome
                    : XRegistryStateDecision.Indeterminate(candidate.Revision);
            }
            finally
            {
                m_gate.Release();
            }
        }

        private async ValueTask<XRegistryStateDecision> AppendAsync(
            FileStream file,
            XRegistryStateCheckpoint candidate,
            byte[] body,
            bool stagePayload)
        {
            bool started = false;
            bool frameObserved = false;
            bool flushed = false;
            try
            {
                m_fault?.Invoke(AppendPhase.BeforeAppend);
                started = true;
                await WriteFrameAsync(file, body, CancellationToken.None, injectFaults: true, stagePayload)
                    .ConfigureAwait(false);
                await file.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                frameObserved = true;
                m_fault?.Invoke(AppendPhase.BeforeDurableFlush);
                file.Flush(flushToDisk: true);
                flushed = true;
                m_fault?.Invoke(AppendPhase.AfterDurableFlush);
                return XRegistryStateDecision.Durable(candidate);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                return !started ? XRegistryStateDecision.NotPublished(candidate.Revision)
                    : frameObserved && !flushed ? XRegistryStateDecision.DurabilityUncertain(candidate.Revision)
                    : XRegistryStateDecision.Indeterminate(candidate.Revision);
            }
        }

        private async ValueTask<JournalState> ReadJournalAsync(
            FileStream file,
            XRegistryStateRevision? wanted,
            CancellationToken cancellationToken)
        {
            XRegistryStateCheckpoint? head = null;
            XRegistryStateCheckpoint? attempt = null;
            var tokens = new HashSet<Guid>();
            var blobs = new Dictionary<string, RetainedBlob>(StringComparer.Ordinal);
            var versions = new HashSet<XRegistryEntityKey>();
            var header = new byte[4];
            var digest = new byte[32];
            while (file.Position < file.Length)
            {
                await ReadFullyAsync(file, header, cancellationToken).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length <= 0 || length > XRegistryCheckpointCodec.MaxCheckpointBytes)
                {
                    throw new InvalidDataException("Invalid xRegistry journal frame length.");
                }
                long bodyOffset = file.Position;
                var body = new byte[length];
                await ReadFullyAsync(file, body, cancellationToken).ConfigureAwait(false);
                await ReadFullyAsync(file, digest, cancellationToken).ConfigureAwait(false);
                if (!XRegistryCheckpointCodec.Hash(body).AsSpan().SequenceEqual(digest))
                {
                    throw new InvalidDataException("The xRegistry journal frame checksum does not match.");
                }
                XRegistryStateCheckpoint checkpoint = XRegistryCheckpointCodec.Decode(
                    body, m_registry, m_payloadOwner, out int payloadIndex, out int payloadOffset);
                XRegistryPayloadReference? added = payloadIndex >= 0 ? checkpoint.Payloads[payloadIndex] : null;
                if (!tokens.Add(checkpoint.Revision.DecisionId) ||
                    (head is not null && checkpoint.Revision.Number <= head.Revision.Number))
                {
                    throw new InvalidDataException(
                        "The journal contains a reused decision or non-increasing revision.");
                }
                if (added is not null &&
                    (head is null ||
                        blobs.ContainsKey(added.ResourceStoreKey) ||
                        versions.Contains(added.Version)))
                {
                    throw new InvalidDataException("A staged payload cannot reuse a retained blob key or Version.");
                }
                if (head is not null)
                {
                    CheckRetainedEvidence(head, checkpoint, added);
                }
                foreach (XRegistryPayloadReference payload in checkpoint.Payloads)
                {
                    versions.Add(payload.Version);
                    if (!blobs.ContainsKey(payload.ResourceStoreKey))
                    {
                        long offset = payload == added ? bodyOffset + payloadOffset : -1;
                        blobs.Add(payload.ResourceStoreKey, new RetainedBlob(offset, payload.Length));
                    }
                }
                head = checkpoint;
                if (head.Revision == wanted)
                {
                    attempt = head;
                }
            }
            return new(
                head ?? throw new InvalidDataException("The xRegistry journal has no established checkpoint."),
                attempt,
                wanted is not null && tokens.Contains(wanted.DecisionId),
                blobs,
                versions);
        }

        private async ValueTask ValidateAsync(
            XRegistryStateCheckpoint checkpoint,
            CancellationToken cancellationToken,
            Dictionary<string, RetainedBlob>? blobs = null,
            XRegistryPayloadReference? added = null)
        {
            if (checkpoint.Revision.Registry != m_registry)
            {
                throw new InvalidDataException("The checkpoint Registry does not match the authority.");
            }
            m_validateCheckpoint(checkpoint);
            for (int i = 0; i < checkpoint.Payloads.Count; i++)
            {
                XRegistryPayloadReference payload = checkpoint.Payloads[i];
                // Inline bytes were verified when scanning the journal or when preparing this attempt.
                if (payload == added ||
                    (blobs is not null &&
                        blobs.TryGetValue(payload.ResourceStoreKey, out RetainedBlob blob) &&
                        blob.Offset >= 0))
                {
                    continue;
                }
                long length = await m_files.GetLengthAsync(payload.ResourceStoreKey, cancellationToken)
                    .ConfigureAwait(false);
                if (length != payload.Length)
                {
                    throw new InvalidDataException("A retained payload is missing or has a mismatched length.");
                }
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long offset = 0;
                while (offset < length)
                {
                    int count = (int)Math.Min(length - offset, 65536);
                    ByteString bytes = await m_files
                        .ReadAsync(payload.ResourceStoreKey, offset, count, cancellationToken)
                        .ConfigureAwait(false);
                    if (bytes.IsNull || bytes.Length != count)
                    {
                        throw new InvalidDataException("A retained payload could not be read completely.");
                    }
                    hash.AppendData(bytes.Span.ToArray());
                    offset += bytes.Length;
                }
                if (!payload.Sha256.Span.SequenceEqual(hash.GetHashAndReset()))
                {
                    throw new InvalidDataException("A retained payload checksum does not match.");
                }
            }
        }

        private static int FindStagedPayload(
            JournalState selected,
            XRegistryStateCheckpoint candidate,
            StagedPayload staged)
        {
            for (int i = 0; i < candidate.Payloads.Count; i++)
            {
                XRegistryPayloadReference payload = candidate.Payloads[i];
                if (payload.Version != staged.Version)
                {
                    continue;
                }
                if (selected.Blobs.ContainsKey(payload.ResourceStoreKey) || selected.Versions.Contains(payload.Version))
                {
                    throw new InvalidDataException("A staged payload cannot reuse a retained blob key or Version.");
                }
                if (staged.Bytes.Length != payload.Length ||
                    !payload.Sha256.Span.SequenceEqual(XRegistryCheckpointCodec.Hash(staged.Bytes.Span)))
                {
                    throw new InvalidDataException("The staged payload length or checksum does not match.");
                }
                return i;
            }
            throw new InvalidDataException("The candidate checkpoint does not identify the staged exact Version.");
        }

        private static void CheckRetainedEvidence(
            XRegistryStateCheckpoint current,
            XRegistryStateCheckpoint candidate,
            XRegistryPayloadReference? added)
        {
            var collections = new Dictionary<XRegistryCollectionKey, XRegistryCollectionAssignments>();
            foreach (XRegistryCollectionAssignments table in candidate.AllocationCollections)
            {
                collections.Add(table.Collection, table);
            }
            foreach (XRegistryCollectionAssignments table in current.AllocationCollections)
            {
                if (!collections.TryGetValue(table.Collection, out XRegistryCollectionAssignments? successor))
                {
                    throw new InvalidDataException("Local journal publication cannot drop a verified collection.");
                }
                foreach (XRegistrySourceAssignment assignment in table.Assignments)
                {
                    if (!string.Equals(successor.FindIdentifier(assignment.AuthorityKey), assignment.Identifier,
                        StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Local journal publication cannot drop or remap a reservation.");
                    }
                }
            }
            var blobs = new Dictionary<string, XRegistryPayloadReference>(StringComparer.Ordinal);
            foreach (XRegistryPayloadReference payload in current.Payloads)
            {
                blobs[payload.ResourceStoreKey] = payload;
            }
            foreach (XRegistryPayloadReference payload in candidate.Payloads)
            {
                if (payload == added)
                {
                    continue;
                }
                if (!blobs.TryGetValue(payload.ResourceStoreKey, out XRegistryPayloadReference? retained) ||
                    !retained.HasSameBlob(payload))
                {
                    throw new InvalidDataException(
                        "Local journal publication cannot introduce unprepared blob evidence.");
                }
            }
        }

        private async ValueTask WriteFrameAsync(
            FileStream file,
            byte[] body,
            CancellationToken cancellationToken,
            bool injectFaults = false,
            bool stagePayload = false)
        {
            byte[] length = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
            await WriteAsync(file, length, cancellationToken).ConfigureAwait(false);
            if (injectFaults)
            {
                m_fault?.Invoke(AppendPhase.AfterFrameHeader);
            }
            await WriteAsync(file, body, cancellationToken).ConfigureAwait(false);
            if (stagePayload)
            {
                // Make the new bytes durable before writing the checksum that completes this frame.
                await FlushAsync(file, cancellationToken).ConfigureAwait(false);
                m_fault?.Invoke(AppendPhase.AfterPayloadFlush);
            }
            await WriteAsync(file, XRegistryCheckpointCodec.Hash(body), cancellationToken).ConfigureAwait(false);
        }

        private FileStream OpenFile(FileMode mode)
        {
            return new FileStream(m_journalPath, mode, FileAccess.ReadWrite, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
        }

        private static async ValueTask FlushAsync(FileStream file, CancellationToken cancellationToken)
        {
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }

        private static async ValueTask ReadFullyAsync(
            FileStream file,
            byte[] bytes,
            CancellationToken cancellationToken)
        {
            int read = 0;
            while (read < bytes.Length)
            {
#if NET
                int count = await file.ReadAsync(bytes.AsMemory(read), cancellationToken).ConfigureAwait(false);
#else
                int count = await file.ReadAsync(bytes, read, bytes.Length - read, cancellationToken)
                    .ConfigureAwait(false);
#endif
                if (count == 0)
                {
                    throw new InvalidDataException("Incomplete xRegistry journal frame.");
                }
                read += count;
            }
        }

        private static async ValueTask WriteAsync(FileStream file, byte[] bytes, CancellationToken cancellationToken)
        {
#if NET
            await file.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
#else
            await file.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
#endif
        }

        private async ValueTask<ByteString> ReadCommittedBlobAsync(
            string resourceKey,
            long offset,
            int count,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(resourceKey))
            {
                throw new ArgumentException("A resource key is required.", nameof(resourceKey));
            }
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using FileStream file = OpenFile(FileMode.Open);
                JournalState selected = await ReadJournalAsync(file, null, cancellationToken).ConfigureAwait(false);
                if (!selected.Blobs.TryGetValue(resourceKey, out RetainedBlob blob))
                {
                    return default;
                }
                await FlushAsync(file, cancellationToken).ConfigureAwait(false);
                if (blob.Offset < 0)
                {
                    return await m_files.ReadAsync(resourceKey, offset, count, cancellationToken)
                        .ConfigureAwait(false);
                }
                if (offset >= blob.Length || count == 0)
                {
                    return ByteString.From([]);
                }
                var bytes = new byte[(int)Math.Min(count, blob.Length - offset)];
                file.Position = blob.Offset + offset;
                await ReadFullyAsync(file, bytes, cancellationToken).ConfigureAwait(false);
                return ByteString.From(bytes);
            }
            finally
            {
                m_gate.Release();
            }
        }

        private async ValueTask<long> GetCommittedBlobLengthAsync(
            string resourceKey,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(resourceKey))
            {
                throw new ArgumentException("A resource key is required.", nameof(resourceKey));
            }
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using FileStream file = OpenFile(FileMode.Open);
                JournalState selected = await ReadJournalAsync(file, null, cancellationToken).ConfigureAwait(false);
                if (!selected.Blobs.TryGetValue(resourceKey, out RetainedBlob blob))
                {
                    return -1;
                }
                await FlushAsync(file, cancellationToken).ConfigureAwait(false);
                return blob.Offset >= 0
                    ? blob.Length
                    : await m_files.GetLengthAsync(resourceKey, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <summary>
        /// Injectable interruption points for an append to an established file.
        /// </summary>
        internal enum AppendPhase
        {
            /// <summary>
            /// No frame bytes have been written.
            /// </summary>
            BeforeAppend,

            /// <summary>
            /// The frame is incomplete.
            /// </summary>
            AfterFrameHeader,

            /// <summary>
            /// A complete frame has reached the stream but has not passed the barrier.
            /// </summary>
            BeforeDurableFlush,

            /// <summary>
            /// The file barrier passed, but the caller has not received the outcome.
            /// </summary>
            AfterDurableFlush,

            /// <summary>
            /// The staged bytes are durable, but the frame checksum has not been written.
            /// </summary>
            AfterPayloadFlush
        }

        private sealed record JournalState(
            XRegistryStateCheckpoint Head,
            XRegistryStateCheckpoint? Attempt,
            bool DecisionIdUsed,
            Dictionary<string, RetainedBlob> Blobs,
            HashSet<XRegistryEntityKey> Versions);

        private readonly record struct RetainedBlob(long Offset, long Length);

        private readonly record struct StagedPayload(XRegistryEntityKey Version, ByteString Bytes);

        private sealed class RetainedCheckpoint(XRegistryStateCheckpoint checkpoint) : IXRegistryStateRevisionLease
        {
            public XRegistryStateCheckpoint Checkpoint => Volatile.Read(ref m_checkpoint) ??
                throw new ObjectDisposedException(nameof(RetainedCheckpoint));

            public ValueTask DisposeAsync()
            {
                Interlocked.Exchange(ref m_checkpoint, null);
                return default;
            }

            private XRegistryStateCheckpoint? m_checkpoint = checkpoint;
        }

        private sealed class ImmutablePayloadReader(FileXRegistryStateStore owner) : IXRegistryResourceStore
        {
            public ValueTask<ByteString> ReadAsync(string resourceKey, long offset, int count, CancellationToken ct)
            {
                return owner.ReadCommittedBlobAsync(resourceKey, offset, count, ct);
            }

            public ValueTask<long> GetLengthAsync(string resourceKey, CancellationToken ct)
            {
                return owner.GetCommittedBlobLengthAsync(resourceKey, ct);
            }

            public ValueTask<bool> DeleteAsync(string resourceKey, CancellationToken ct)
            {
                throw new NotSupportedException("Retained xRegistry payloads are immutable.");
            }

            public ValueTask WriteAsync(string resourceKey, long offset, ByteString data, CancellationToken ct)
            {
                throw new NotSupportedException("Retained xRegistry payloads are immutable.");
            }
        }

        private readonly XRegistryEntityKey m_registry;
        private readonly string m_journalPath;
        private readonly string m_payloadOwner;
        private readonly Action<XRegistryStateCheckpoint> m_validateCheckpoint;
        private readonly Action<AppendPhase>? m_fault;
        private readonly FileSystemResourceStore m_files;
        private readonly SemaphoreSlim m_gate = new(1, 1);
    }
}
