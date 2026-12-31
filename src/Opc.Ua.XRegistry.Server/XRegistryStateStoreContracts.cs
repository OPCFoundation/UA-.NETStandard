// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// The single authority for durable xRegistry state, separate from its browse projection
    /// and of the resource store that serves payload bytes.
    /// </summary>
    public interface IXRegistryStateStore
    {
        /// <summary>
        /// Gets the resource-store owner that serves the immutable keys captured and retained by this
        /// authority. The binding must remain stable for the lifetime of the authority.
        /// </summary>
        IXRegistryResourceStore PayloadStore { get; }

        /// <summary>
        /// Captures and retains the selected authoritative revision and its referenced blobs.
        /// On recovery, validate the checkpoint, provenance, retained state and every payload reference
        /// before returning it. Missing or corrupt selected evidence fails explicitly; do not return an older
        /// revision or an empty registry. Cleanup must also respect outstanding leases.
        /// </summary>
        ValueTask<IXRegistryStateRevisionLease> CaptureAsync(
            XRegistryEntityKey registry,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Conditionally publishes one complete checkpoint. Within the same transaction or fence,
        /// recheck the expected revision and operation authorization, then run
        /// <see cref="XRegistryStatePublication.CanPublish"/> against those facts. The callback supplies the
        /// reauthorized view key only if its operation-specific checks also pass; otherwise it supplies null.
        /// Keep those facts valid through publication. The callback must not reenter this store.
        /// </summary>
        /// <remarks>
        /// Stage privately. Prove durability of newly referenced immutable blobs and of the complete
        /// checkpoint before conditionally publishing the authority pointer. Return a durable decision only
        /// after completing every required publication barrier. An unsupported barrier is a failure, not a
        /// best-effort success. An ambiguous failure, including cancellation after the publication boundary,
        /// must not be reported as a definite refusal. Do not publish projection, output handles or events here.
        /// </remarks>
        ValueTask<XRegistryStateDecision> PublishAsync(
            XRegistryStatePublication publication,
            Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>> preflightAsync,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Resolves an exact attempted decision, including after restart or a lost reply. Return an indeterminate
        /// result when the backend cannot prove the outcome. Never infer refusal from a newer selected revision.
        /// </summary>
        ValueTask<XRegistryStateDecision> LookupDecisionAsync(
            XRegistryStateRevision attemptedRevision,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// A state authority that can stage new immutable payload bytes in the same publication.
    /// </summary>
    public interface IXRegistryPayloadStateStore : IXRegistryStateStore
    {
        /// <summary>
        /// Publishes the complete checkpoint and a new exact payload under the same authorization fence.
        /// The checkpoint must describe the staged bytes. Uncertainty requires exact decision lookup.
        /// </summary>
        ValueTask<XRegistryStateDecision> PublishWithPayloadAsync(
            XRegistryStatePublication publication,
            XRegistryEntityKey version,
            ByteString payload,
            Func<XRegistryStateCheckpoint, CancellationToken, ValueTask<string?>> preflightAsync,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Holds the provider's validated checkpoint and preserves the immutable payload mappings and bytes for
    /// its lifetime. Reuse the backing resource-store owner; this lease does not publish or write anything.
    /// </summary>
    public interface IXRegistryStateRevisionLease : IAsyncDisposable
    {
        /// <summary>
        /// Gets the retained checkpoint; it is unavailable after disposal.
        /// This is privileged state for server-side projection, not a caller-filtered document.
        /// </summary>
        XRegistryStateCheckpoint Checkpoint { get; }
    }

    /// <summary>
    /// Identifies one state revision and its unique backend decision within a Registry. This is
    /// neither an entity epoch nor the wire transaction identifier.
    /// </summary>
    public sealed record XRegistryStateRevision
    {
        /// <summary>
        /// Creates a state stamp. The backend must not reuse a decision ID within the same Registry.
        /// </summary>
        public XRegistryStateRevision(XRegistryEntityKey registry, ulong number, Guid decisionId)
        {
            if (registry is null || registry.Role != XRegistryEntityRole.Registry)
            {
                throw new ArgumentException("A state revision requires a Registry root key.", nameof(registry));
            }
            if (decisionId == Guid.Empty)
            {
                throw new ArgumentException("A state revision requires a decision ID.", nameof(decisionId));
            }
            Registry = registry;
            Number = number;
            DecisionId = decisionId;
        }

        /// <summary>
        /// Gets the Registry scope.
        /// </summary>
        public XRegistryEntityKey Registry { get; }

        /// <summary>
        /// Gets the monotonically increasing state revision number; an initial number may be zero.
        /// </summary>
        public ulong Number { get; }

        /// <summary>
        /// Gets the persisted decision ID against which a publication can be resolved.
        /// </summary>
        public Guid DecisionId { get; }
    }

    /// <summary>
    /// Binds a committed revision to an exact authorization view key. A key identifies a view;
    /// it does not grant permission, establish Session ownership, or substitute for reauthorization.
    /// </summary>
    public sealed class XRegistryStateView
    {
        /// <summary>
        /// Captures the key issued by policy for the selected revision without normalizing it.
        /// </summary>
        public XRegistryStateView(XRegistryStateRevision revision, string authorizationViewKey)
        {
            Revision = revision ?? throw new ArgumentNullException(nameof(revision));
            if (string.IsNullOrEmpty(authorizationViewKey))
            {
                throw new ArgumentException("An authorization view key is required.", nameof(authorizationViewKey));
            }
            AuthorizationViewKey = authorizationViewKey;
        }

        /// <summary>
        /// Gets the revision bound to this view.
        /// </summary>
        public XRegistryStateRevision Revision { get; }

        /// <summary>
        /// Gets the opaque key issued for the authorized view.
        /// </summary>
        public string AuthorizationViewKey { get; }

        /// <summary>
        /// Resolves an exact payload reference from the retained revision and a freshly reauthorized view.
        /// Do not use metadata, payloads or a default from another checkpoint on refusal. The caller must verify
        /// Session and target access before supplying the reauthorized key, and read under the same lease.
        /// A later Registry commit alone does not change the retained view.
        /// </summary>
        public bool TryResolvePayload(
            IXRegistryStateRevisionLease lease,
            string? reauthorizedViewKey,
            XRegistryEntityKey exactVersion,
            [NotNullWhen(true)] out XRegistryPayloadReference? payload)
        {
            if (lease is null)
            {
                throw new ArgumentNullException(nameof(lease));
            }
            if (exactVersion is null)
            {
                throw new ArgumentNullException(nameof(exactVersion));
            }
            payload = null;
            if (!MatchesAuthorization(reauthorizedViewKey))
            {
                return false;
            }
            XRegistryStateCheckpoint checkpoint = lease.Checkpoint;
            return Revision == checkpoint.Revision &&
                checkpoint.TryGetPayload(exactVersion, out payload);
        }

        /// <summary>
        /// Checks that the trusted authority and policy evidence still describe exactly this binding.
        /// </summary>
        public bool Matches(XRegistryStateRevision revision, string? reauthorizedViewKey)
        {
            return Revision == revision && MatchesAuthorization(reauthorizedViewKey);
        }

        private bool MatchesAuthorization(string? reauthorizedViewKey)
        {
            return string.Equals(AuthorizationViewKey, reauthorizedViewKey, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Describes immutable bytes for a single exact payload Version, not the Version's entity identity.
    /// The backend must establish and retain the referenced bytes; a descriptor alone is not evidence.
    /// </summary>
    public sealed record XRegistryPayloadReference
    {
        /// <summary>
        /// Associates an exact Version key with the backing resource store's immutable blob key, length and SHA-256.
        /// </summary>
        public XRegistryPayloadReference(
            XRegistryEntityKey version,
            string resourceStoreKey,
            long length,
            ByteString sha256)
        {
            if (version is null || version.Role != XRegistryEntityRole.ExactVersion)
            {
                throw new ArgumentException("Payloads require an exact payload Version.", nameof(version));
            }
            if (string.IsNullOrEmpty(resourceStoreKey))
            {
                throw new ArgumentException("An immutable blob key is required.", nameof(resourceStoreKey));
            }
            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length));
            }
            if (sha256.Length != 32)
            {
                throw new ArgumentException("A SHA-256 digest must contain 32 bytes.", nameof(sha256));
            }
            Version = version;
            ResourceStoreKey = resourceStoreKey;
            Length = length;
            Sha256 = sha256.Copy();
        }

        /// <summary>
        /// Gets the exact payload Version addressed by this reference.
        /// </summary>
        public XRegistryEntityKey Version { get; }

        /// <summary>
        /// Gets the exact immutable key used with the existing resource store.
        /// </summary>
        public string ResourceStoreKey { get; }

        /// <summary>
        /// Gets the stored byte length, including zero for an actual empty payload.
        /// </summary>
        public long Length { get; }

        /// <summary>
        /// Gets the stored bytes' SHA-256 digest.
        /// </summary>
        public ByteString Sha256 { get; }

        /// <summary>
        /// Compares blob evidence at an already matched store key.
        /// </summary>
        internal bool HasSameBlob(XRegistryPayloadReference other)
        {
            return Length == other.Length && Sha256.Equals(other.Sha256);
        }
    }

    /// <summary>
    /// One immutable checkpoint envelope. It can be prepared privately; only the store's durable decision
    /// makes it committed. The backend owns the checkpoint encoding and validates its semantic contents.
    /// </summary>
    public sealed class XRegistryStateCheckpoint
    {
        /// <summary>
        /// Captures the registry state manifest and its exact-Version payload and allocation evidence.
        /// All parts belong to the same persisted checkpoint; none is an independent authority.
        /// </summary>
        public XRegistryStateCheckpoint(
            XRegistryStateRevision revision,
            ByteString manifest,
            ArrayOf<XRegistryPayloadReference> payloads,
            ArrayOf<XRegistryCollectionAssignments> allocationCollections = default)
        {
            Revision = revision ?? throw new ArgumentNullException(nameof(revision));
            if (manifest.IsNull)
            {
                throw new ArgumentException("A complete checkpoint manifest is required.", nameof(manifest));
            }
            Manifest = manifest.Copy();
            Payloads = new(payloads.Span.ToArray());
            m_versions = new(Payloads.Count);
            m_blobs = new(Payloads.Count, StringComparer.Ordinal);
            foreach (XRegistryPayloadReference payload in Payloads)
            {
                if (payload is null ||
                    payload.Version.Registry != revision.Registry ||
                    m_versions.ContainsKey(payload.Version))
                {
                    throw new ArgumentException("Every payload needs a unique exact Version in this Registry.",
                        nameof(payloads));
                }
                if (m_blobs.TryGetValue(payload.ResourceStoreKey, out XRegistryPayloadReference? previous) &&
                    !previous.HasSameBlob(payload))
                {
                    throw new ArgumentException("An immutable blob key cannot identify different content.",
                        nameof(payloads));
                }
                m_versions.Add(payload.Version, payload);
                m_blobs[payload.ResourceStoreKey] = payload;
            }
            m_allocationCollections = new(allocationCollections.Count);
            foreach (XRegistryCollectionAssignments allocation in allocationCollections)
            {
                if (allocation is null ||
                    allocation.Collection.Owner.Registry != revision.Registry ||
                    m_allocationCollections.ContainsKey(allocation.Collection))
                {
                    throw new ArgumentException(
                        "Allocation evidence must identify distinct collections of this Registry.",
                        nameof(allocationCollections));
                }
                m_allocationCollections.Add(allocation.Collection, allocation);
            }
        }

        /// <summary>
        /// Gets the exact revision and decision identity.
        /// </summary>
        public XRegistryStateRevision Revision { get; }

        /// <summary>
        /// Gets the owned, provider-encoded complete state, not a wire record or an authorized view.
        /// </summary>
        public ByteString Manifest { get; }

        /// <summary>
        /// Gets the exact-Version payload references. Absence differs from a blob of length zero.
        /// </summary>
        public ArrayOf<XRegistryPayloadReference> Payloads { get; }

        /// <summary>
        /// Gets the verified allocation evidence carried in this checkpoint. A collection with no entry
        /// is unverified, not empty. A provider serializes and validates these entries with the manifest.
        /// </summary>
        public ArrayOf<XRegistryCollectionAssignments> AllocationCollections
            => [.. m_allocationCollections.Values];

        /// <summary>
        /// Gets the matching reference without resolving any default or using another checkpoint.
        /// </summary>
        internal bool TryGetPayload(
            XRegistryEntityKey version,
            [NotNullWhen(true)] out XRegistryPayloadReference? payload)
        {
            return m_versions.TryGetValue(version, out payload);
        }

        /// <summary>
        /// Rejects reuse of a key in the current checkpoint for different bytes. The store also checks any
        /// live leases or other retained references not in that checkpoint.
        /// </summary>
        internal bool ConflictsWithBlobsIn(XRegistryStateCheckpoint current)
        {
            foreach (KeyValuePair<string, XRegistryPayloadReference> blob in m_blobs)
            {
                if (current.m_blobs.TryGetValue(blob.Key, out XRegistryPayloadReference? committed) &&
                    !committed.HasSameBlob(blob.Value))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Checks exact committed state and the unordered Version-to-payload associations.
        /// </summary>
        internal bool Matches(XRegistryStateCheckpoint other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }
            if (Revision != other.Revision ||
                !Manifest.Equals(other.Manifest) ||
                m_versions.Count != other.m_versions.Count ||
                m_allocationCollections.Count != other.m_allocationCollections.Count)
            {
                return false;
            }
            foreach (XRegistryPayloadReference payload in Payloads)
            {
                if (!other.TryGetPayload(payload.Version, out XRegistryPayloadReference? matched) ||
                    payload != matched)
                {
                    return false;
                }
            }
            foreach (KeyValuePair<XRegistryCollectionKey, XRegistryCollectionAssignments> allocation
                in m_allocationCollections)
            {
                if (!other.m_allocationCollections.TryGetValue(
                        allocation.Key, out XRegistryCollectionAssignments? matching) ||
                    !allocation.Value.Matches(matching))
                {
                    return false;
                }
            }
            return true;
        }

        private readonly Dictionary<XRegistryEntityKey, XRegistryPayloadReference> m_versions;
        private readonly Dictionary<string, XRegistryPayloadReference> m_blobs;
        private readonly Dictionary<XRegistryCollectionKey, XRegistryCollectionAssignments> m_allocationCollections;
    }

    /// <summary>
    /// A private candidate tied to the revision and authorization view used to prepare it.
    /// </summary>
    public sealed class XRegistryStatePublication
    {
        /// <summary>
        /// Creates a candidate publication for a newer revision in the same Registry.
        /// </summary>
        public XRegistryStatePublication(XRegistryStateView expected, XRegistryStateCheckpoint candidate)
        {
            Expected = expected ?? throw new ArgumentNullException(nameof(expected));
            Candidate = candidate ?? throw new ArgumentNullException(nameof(candidate));
            if (Candidate.Revision.Registry != Expected.Revision.Registry ||
                Candidate.Revision.Number <= Expected.Revision.Number ||
                Candidate.Revision.DecisionId == Expected.Revision.DecisionId)
            {
                throw new ArgumentException("Publication requires a newer revision and a distinct decision ID.",
                    nameof(candidate));
            }
        }

        /// <summary>
        /// Gets the view and revision against which the operation was prepared.
        /// </summary>
        public XRegistryStateView Expected { get; }

        /// <summary>
        /// Gets the immutable private candidate checkpoint.
        /// </summary>
        public XRegistryStateCheckpoint Candidate { get; }

        /// <summary>
        /// Performs the revision, view and immutable-key portion of preflight against authoritative facts
        /// inside the store transaction. False is a refusal, not a wire status or authorization diagnosis.
        /// Other operation preconditions and durable barriers are still required.
        /// </summary>
        public bool CanPublish(XRegistryStateCheckpoint current, string? reauthorizedViewKey)
        {
            if (current is null)
            {
                throw new ArgumentNullException(nameof(current));
            }
            return Expected.Matches(current.Revision, reauthorizedViewKey) && !Candidate.ConflictsWithBlobsIn(current);
        }

        /// <summary>
        /// Checks a publication or lookup result before using it. A foreign result, contradictory checkpoint,
        /// or missing response leaves this attempt indeterminate, even if the response reported a refusal.
        /// This does not authorize replacing a newer live projection with a historical revision.
        /// </summary>
        public XRegistryStateDecision ConfirmDecision(XRegistryStateDecision? decision)
        {
            if (decision is null ||
                decision.AttemptedRevision != Candidate.Revision ||
                (decision.CommittedCheckpoint is { } checkpoint && !Candidate.Matches(checkpoint)))
            {
                return XRegistryStateDecision.Indeterminate(Candidate.Revision);
            }
            return decision;
        }
    }

    /// <summary>
    /// The store's knowledge of a publication outcome, distinct from any operation or wire status.
    /// </summary>
    public enum XRegistryStateDisposition
    {
        /// <summary>
        /// The backend could not establish whether the attempt published.
        /// </summary>
        Indeterminate,

        /// <summary>
        /// The backend established that the attempt did not publish.
        /// </summary>
        NotPublished,

        /// <summary>
        /// The backend observed publication but could not prove the advertised durability guarantee.
        /// </summary>
        DurabilityUncertain,

        /// <summary>
        /// The exact checkpoint published and passed all required durability barriers.
        /// </summary>
        Durable
    }

    /// <summary>
    /// Immutable outcome for one exact attempt. An uncertain result requires lookup/recovery, not
    /// blind retry, rollback, reservation release, or a successful response.
    /// </summary>
    public sealed class XRegistryStateDecision
    {
        private XRegistryStateDecision(
            XRegistryStateDisposition disposition,
            XRegistryStateRevision attemptedRevision,
            XRegistryStateCheckpoint? committedCheckpoint = null)
        {
            Disposition = disposition;
            AttemptedRevision = attemptedRevision ?? throw new ArgumentNullException(nameof(attemptedRevision));
            CommittedCheckpoint = committedCheckpoint;
        }

        /// <summary>
        /// Gets what the backend can prove about the attempt.
        /// </summary>
        public XRegistryStateDisposition Disposition { get; }

        /// <summary>
        /// Gets the exact attempted revision and token, even when the outcome is unavailable.
        /// </summary>
        public XRegistryStateRevision AttemptedRevision { get; }

        /// <summary>
        /// Gets the exact committed checkpoint only for a proved durable decision.
        /// </summary>
        public XRegistryStateCheckpoint? CommittedCheckpoint { get; }

        /// <summary>
        /// Reports that the publication outcome has not been established.
        /// </summary>
        public static XRegistryStateDecision Indeterminate(XRegistryStateRevision attemptedRevision)
        {
            return new(XRegistryStateDisposition.Indeterminate, attemptedRevision);
        }

        /// <summary>
        /// Reports that the specific attempt was proved not to publish.
        /// </summary>
        public static XRegistryStateDecision NotPublished(XRegistryStateRevision attemptedRevision)
        {
            return new(XRegistryStateDisposition.NotPublished, attemptedRevision);
        }

        /// <summary>
        /// Reports observed publication without proof of the required durability.
        /// </summary>
        public static XRegistryStateDecision DurabilityUncertain(XRegistryStateRevision attemptedRevision)
        {
            return new(XRegistryStateDisposition.DurabilityUncertain, attemptedRevision);
        }

        /// <summary>
        /// Reports a proved durable publication from the authoritative store.
        /// </summary>
        public static XRegistryStateDecision Durable(XRegistryStateCheckpoint checkpoint)
        {
            if (checkpoint is null)
            {
                throw new ArgumentNullException(nameof(checkpoint));
            }
            return new(XRegistryStateDisposition.Durable, checkpoint.Revision, checkpoint);
        }
    }
}
