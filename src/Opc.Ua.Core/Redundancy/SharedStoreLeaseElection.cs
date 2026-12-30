// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Redundancy
{
    /// <summary>
    /// Extension beyond OPC 10000-4 §6.6: lease-based <see cref="ILeaderElection"/> over an
    /// <see cref="ISharedKeyValueStore"/>. A single lease key holds the
    /// current leader's id and an expiry; leadership is acquired and renewed
    /// atomically with <see cref="ISharedKeyValueStore.CompareAndSwapAsync"/>
    /// ("shared read, master write"). A leader that stops renewing loses the
    /// lease once it expires, allowing a standby to take over.
    /// </summary>
    public sealed class SharedStoreLeaseElection : ILeaderElection, ISharedStoreWriteFenceSource
    {
        /// <summary>
        /// Creates a process-local lease election for isolated use.
        /// </summary>
        /// <param name="store">An explicitly supplied in-memory store.</param>
        /// <param name="leaseKey">The key holding the lease.</param>
        /// <param name="nodeId">This replica's unique identity.</param>
        /// <param name="leaseDuration">
        /// How long an acquired lease remains valid without renewal.
        /// </param>
        /// <param name="renewInterval">
        /// How often the background loop renews the lease, and the timeout for best-effort release during disposal.
        /// </param>
        /// <param name="timeProvider">Time source (defaults to system).</param>
        /// <param name="logger">Optional logger.</param>
        public SharedStoreLeaseElection(
            ISharedKeyValueStore store,
            string leaseKey,
            string nodeId,
            TimeSpan leaseDuration,
            TimeSpan renewInterval,
            TimeProvider? timeProvider = null,
            ILogger? logger = null)
            : this(store, leaseKey, nodeId, leaseDuration, renewInterval, default, timeProvider, logger,
                isolated: store is InMemorySharedKeyValueStore)
        {
        }

        /// <summary>
        /// Creates a shared lease election using an independently enrolled freshness authority.
        /// </summary>
        /// <param name="store">The freshness-protected view used by all replicas.</param>
        /// <param name="leaseKey">The key holding the lease.</param>
        /// <param name="nodeId">This replica's explicitly configured identity.</param>
        /// <param name="memberIds">The same complete set of unique replica identities on every member.</param>
        /// <param name="leaseDuration">The maximum lease lifetime.</param>
        /// <param name="renewInterval">The interval between renewal attempts.</param>
        /// <param name="timeProvider">Time source (defaults to system).</param>
        /// <param name="logger">Optional logger.</param>
        /// <remarks>
        /// Replicas must use synchronized UTC clocks and agree on the maximum lease lifetime.
        /// The payload store and the freshness authority must both be reachable by every replica.
        /// </remarks>
        public SharedStoreLeaseElection(
            FreshnessProtectedKeyValueStore store,
            string leaseKey,
            string nodeId,
            ArrayOf<string> memberIds,
            TimeSpan leaseDuration,
            TimeSpan renewInterval,
            TimeProvider? timeProvider = null,
            ILogger? logger = null)
            : this(store, leaseKey, nodeId, leaseDuration, renewInterval, memberIds, timeProvider, logger,
                isolated: false)
        {
        }

        /// <summary>
        /// Creates an election with an optional isolated-store seam for deterministic tests.
        /// </summary>
        internal SharedStoreLeaseElection(
            ISharedKeyValueStore store,
            string leaseKey,
            string nodeId,
            TimeSpan leaseDuration,
            TimeSpan renewInterval,
            ArrayOf<string> memberIds,
            TimeProvider? timeProvider,
            ILogger? logger,
            bool isolated)
        {
            m_store = store ?? throw new ArgumentNullException(nameof(store));
            if (string.IsNullOrWhiteSpace(leaseKey))
            {
                throw new ArgumentException("Lease key must not be null or empty.", nameof(leaseKey));
            }
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                throw new ArgumentException("Node id must not be null or empty.", nameof(nodeId));
            }
            if (!isolated && store is not FreshnessProtectedKeyValueStore)
            {
                throw new ArgumentException(
                    "Shared lease election requires a freshness-protected store.", nameof(store));
            }
            if (leaseDuration <= TimeSpan.Zero || leaseDuration.TotalMilliseconds >= uint.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(leaseDuration));
            }
            if (renewInterval <= TimeSpan.Zero || renewInterval >= leaseDuration)
            {
                throw new ArgumentOutOfRangeException(nameof(renewInterval));
            }
            if (!isolated)
            {
                var members = new HashSet<string>(StringComparer.Ordinal);
                foreach (string member in memberIds)
                {
                    if (string.IsNullOrWhiteSpace(member) || !members.Add(member))
                    {
                        throw new ArgumentException("Lease members must have unique, nonempty ids.", nameof(memberIds));
                    }
                    _ = s_leaseEncoding.GetByteCount(member);
                }
                if (!members.Contains(nodeId))
                {
                    throw new ArgumentException("The local node id must be a configured lease member.", nameof(nodeId));
                }
                m_memberIds = members;
            }
            m_leaseKey = leaseKey;
            m_nodeId = nodeId;
            m_ownerBytes = s_leaseEncoding.GetBytes(nodeId);
            m_leaseDuration = leaseDuration;
            m_renewInterval = renewInterval;
            m_timeProvider = timeProvider ?? TimeProvider.System;
            m_logger = logger;
            m_expiryTimer = m_timeProvider.CreateTimer(
                _ => OnLeaseExpiry(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        /// <inheritdoc/>
        public bool IsLeader
        {
            get
            {
                lock (m_lock)
                {
                    return m_isLeader &&
                        GetRemainingLeaseTime(m_confirmedTimestamp, m_confirmedExpiryTicks) > TimeSpan.Zero;
                }
            }
        }

        /// <inheritdoc/>
        public event Action<bool>? LeadershipChanged;

        /// <inheritdoc/>
        public bool TryCaptureWriteFence(
            ISharedKeyValueStore store,
            out string guardKey,
            [NotNullWhen(true)] out Func<SharedStoreWriteGrant>? readBoundGrant)
        {
            if (store == null)
            {
                throw new ArgumentNullException(nameof(store));
            }
            guardKey = m_leaseKey;
            readBoundGrant = null;
            lock (m_lock)
            {
                if (!ReferenceEquals(store, m_store) || !HasCurrentFenceLocked())
                {
                    return false;
                }
                Guid generation = m_writeFenceGeneration;
                readBoundGrant = () => ReadBoundGrant(generation);
                return true;
            }
        }

        /// <inheritdoc/>
        public async ValueTask<bool> TryAcquireOrRenewAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            long attempt;
            CancellationToken lifetime;
            lock (m_lock)
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(SharedStoreLeaseElection));
                }
                ExpireLeaseIfNeeded();
                // Concurrent callers share revocation authority; store reads track confirmations separately.
                attempt = m_attempt;
                lifetime = m_cts.Token;
            }
            DispatchNotifications();

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
            CancellationToken cancellationToken = cancellation.Token;
            long confirmation = 0;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentAttempt(attempt, out confirmation))
                {
                    return false;
                }
                (bool found, ByteString current) = await m_store
                    .TryGetAsync(m_leaseKey, cancellationToken)
                    .AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!IsCurrentAttempt(attempt, out _))
                {
                    return false;
                }
                long timestamp = m_timeProvider.GetTimestamp();
                long nowTicks = m_timeProvider.GetUtcNow().UtcTicks;

                if (found &&
                    (!TryParseLease(current, nowTicks, out bool ownIncarnation, out long expiryTicks) ||
                        (!ownIncarnation && nowTicks < expiryTicks)))
                {
                    return CompleteAttempt(attempt, confirmation, false, 0, 0);
                }
                if (nowTicks > DateTimeOffset.MaxValue.UtcTicks - m_leaseDuration.Ticks)
                {
                    return CompleteAttempt(attempt, confirmation, false, 0, 0);
                }

                long newExpiryTicks = nowTicks + m_leaseDuration.Ticks;
                ByteString newLease = EncodeLease(nowTicks, newExpiryTicks);
                ByteString expected = found ? current : default;
                bool acquired = await m_store
                    .CompareAndSwapAsync(m_leaseKey, expected, newLease, cancellationToken)
                    .AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (acquired)
                {
                    return CompleteAttempt(attempt, confirmation, true, timestamp, newExpiryTicks, expected, newLease);
                }
                if (!IsCurrentAttempt(attempt, out confirmation))
                {
                    return false;
                }

                // A live record from this incarnation can only preserve an earlier acknowledged deadline.
                (found, current) = await m_store.TryGetAsync(m_leaseKey, cancellationToken)
                    .AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                nowTicks = m_timeProvider.GetUtcNow().UtcTicks;
                long confirmedExpiry = 0;
                bool stillOwned = found &&
                    TryParseLease(current, nowTicks, out bool ownRecord, out confirmedExpiry) &&
                    ownRecord &&
                    nowTicks < confirmedExpiry;
                return CompleteAttempt(attempt, confirmation, false, 0, stillOwned ? confirmedExpiry : 0);
            }
            catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadSecurityChecksFailed)
            {
                CompleteAttempt(attempt, confirmation, false, 0, 0);
                throw;
            }
            finally
            {
                DispatchNotifications();
            }
        }

        /// <inheritdoc/>
        public void Start()
        {
            lock (m_lock)
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(SharedStoreLeaseElection));
                }
                if (m_started)
                {
                    return;
                }
                m_started = true;
                CancellationToken lifetime = m_cts.Token;
                m_loop = Task.Run(() => RenewLoopAsync(lifetime));
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            lock (m_lock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                ++m_attempt;
                if (m_isLeader)
                {
                    m_pendingNotifications.Enqueue(false);
                }
                m_isLeader = false;
                m_expiryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            DispatchNotifications();

            m_cts.Cancel();
            await m_expiryTimer.DisposeAsync().ConfigureAwait(false);
            if (m_loop != null)
            {
                try
                {
                    await m_loop.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // expected on shutdown
                }
            }

            await ReleaseIfOwnedAsync().ConfigureAwait(false);
            m_cts.Dispose();
        }

        /// <summary>
        /// Renews the shared lease periodically and checks local expiry when renewal fails.
        /// </summary>
        private async Task RenewLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await TryAcquireOrRenewAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        m_logger?.SharedStoreLeaseElectionLogMessage0(ex, m_nodeId);

                        OnLeaseExpiry();
                    }

                    await m_timeProvider.Delay(m_renewInterval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // shutdown
            }
        }

        private async Task ReleaseIfOwnedAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(m_renewInterval);
                CancellationToken cancellationToken = timeout.Token;
                (bool found, ByteString current) = await m_store
                    .TryGetAsync(m_leaseKey, cancellationToken)
                    .AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                if (found &&
                    TryParseLease(current, m_timeProvider.GetUtcNow().UtcTicks, out bool ownIncarnation, out _) &&
                    ownIncarnation)
                {
                    await m_store.CompareAndSwapAsync(
                        m_leaseKey,
                        current,
                        default,
                        cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                m_logger?.SharedStoreLeaseElectionLogMessage1(ex, m_nodeId);
            }
        }

        /// <summary>
        /// Checks revocation authority and snapshots the confirmation generation for a store observation.
        /// </summary>
        private bool IsCurrentAttempt(long attempt, out long confirmation)
        {
            bool current;
            lock (m_lock)
            {
                ExpireLeaseIfNeeded();
                current = !m_disposed && attempt == m_attempt;
                confirmation = m_confirmation;
            }
            return current;
        }

        /// <summary>
        /// Confirms a current acquisition result only while its lease remains valid and schedules its expiry.
        /// </summary>
        private bool CompleteAttempt(
            long attempt,
            long confirmation,
            bool acquired,
            long timestamp,
            long expiryTicks,
            ByteString predecessor = default,
            ByteString grant = default)
        {
            bool confirmed = false;
            lock (m_lock)
            {
                ExpireLeaseIfNeeded();
                if (!m_disposed && attempt == m_attempt)
                {
                    if (!acquired && confirmation != m_confirmation)
                    {
                        // A newer confirmation supersedes this failed observation without restarting its lease.
                        return m_isLeader;
                    }
                    if (!acquired && m_isLeader && expiryTicks >= m_confirmedExpiryTicks)
                    {
                        return true;
                    }
                    if (acquired &&
                        m_isLeader &&
                        timestamp < m_confirmedTimestamp &&
                        expiryTicks < m_confirmedExpiryTicks)
                    {
                        // A delayed successful reply must not shorten a newer confirmed renewal.
                        return true;
                    }
                    // Reconfirming unchanged storage must not restart its monotonic lifetime.
                    long confirmedTimestamp = m_isLeader && expiryTicks == m_confirmedExpiryTicks
                        ? m_confirmedTimestamp
                        : timestamp;
                    TimeSpan remaining = acquired
                        ? GetRemainingLeaseTime(confirmedTimestamp, expiryTicks)
                        : TimeSpan.Zero;
                    confirmed = acquired && remaining > TimeSpan.Zero;
                    bool wasLeader = m_isLeader;
                    if (wasLeader != confirmed)
                    {
                        m_pendingNotifications.Enqueue(confirmed);
                    }
                    m_isLeader = confirmed;
                    if (confirmed)
                    {
                        // Only an acknowledged CAS from the prior grant proves acquisition continuity.
                        if (!wasLeader || predecessor != m_confirmedGrant)
                        {
                            m_writeFenceGeneration = Guid.NewGuid();
                        }
                        m_confirmedGrant = grant;
                        ++m_confirmation;
                        m_confirmedTimestamp = confirmedTimestamp;
                        m_confirmedExpiryTicks = expiryTicks;
                        m_expiryTimer.Change(remaining, Timeout.InfiniteTimeSpan);
                    }
                    else
                    {
                        // A follower has no authority to revoke, so a failed reply must not
                        // discard a concurrent attempt that may still take over the lease.
                        if (wasLeader)
                        {
                            ++m_attempt;
                        }
                        m_expiryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    }
                }
            }
            return confirmed;
        }

        private bool HasCurrentFenceLocked()
        {
            return !m_disposed &&
            m_isLeader &&
            !m_confirmedGrant.IsNull &&
            GetRemainingLeaseTime(m_confirmedTimestamp, m_confirmedExpiryTicks) > TimeSpan.Zero;
        }

        private SharedStoreWriteGrant ReadBoundGrant(Guid generation)
        {
            lock (m_lock)
            {
                return generation == m_writeFenceGeneration && HasCurrentFenceLocked()
                    ? new SharedStoreWriteGrant(
                        m_confirmedGrant, new DateTimeOffset(m_confirmedExpiryTicks, TimeSpan.Zero))
                    : default;
            }
        }

        /// <summary>
        /// Rechecks lease authority when the timer fires and publishes any resulting leadership transition.
        /// </summary>
        private void OnLeaseExpiry()
        {
            try
            {
                lock (m_lock)
                {
                    ExpireLeaseIfNeeded();
                    if (m_isLeader)
                    {
                        m_expiryTimer.Change(
                            GetRemainingLeaseTime(m_confirmedTimestamp, m_confirmedExpiryTicks),
                            Timeout.InfiniteTimeSpan);
                    }
                }
                DispatchNotifications();
            }
            catch (Exception ex)
            {
                m_logger?.SharedStoreLeaseElectionLogMessage2(ex, m_nodeId);
            }
        }

        /// <summary>
        /// Revokes expired local leadership and invalidates replies from the expired acquisition attempt.
        /// </summary>
        private void ExpireLeaseIfNeeded()
        {
            if (!m_isLeader ||
                GetRemainingLeaseTime(m_confirmedTimestamp, m_confirmedExpiryTicks) > TimeSpan.Zero)
            {
                return;
            }

            m_isLeader = false;
            m_pendingNotifications.Enqueue(false);
            // Replies belonging to the expired authority cannot establish a new lease.
            ++m_attempt;
            m_expiryTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// Returns the shorter validity interval allowed by the UTC expiry and monotonic elapsed time.
        /// </summary>
        private TimeSpan GetRemainingLeaseTime(long timestamp, long expiryTicks)
        {
            var utcRemaining = TimeSpan.FromTicks(expiryTicks - m_timeProvider.GetUtcNow().UtcTicks);
            TimeSpan elapsedRemaining = m_leaseDuration - m_timeProvider.GetElapsedTime(timestamp);
            return utcRemaining < elapsedRemaining ? utcRemaining : elapsedRemaining;
        }

        /// <summary>
        /// Delivers queued <see cref="LeadershipChanged"/> notifications in the
        /// order the transitions were made.
        /// </summary>
        /// <remarks>
        /// The renew loop and the expiry timer both make transitions, so two can
        /// race. Each is queued under the state lock as it is made, and one
        /// caller at a time drains the queue outside that lock: handlers run
        /// without holding it, and a handler that itself causes a transition
        /// queues it for after its own notification rather than being called
        /// back re-entrantly with the newer value first.
        /// </remarks>
        private void DispatchNotifications()
        {
            lock (m_lock)
            {
                if (m_notifying || m_pendingNotifications.Count == 0)
                {
                    return;
                }

                m_notifying = true;
            }

            while (true)
            {
                bool value;

                lock (m_lock)
                {
                    if (m_pendingNotifications.Count == 0)
                    {
                        m_notifying = false;
                        break;
                    }

                    value = m_pendingNotifications.Dequeue();
                }

                NotifyLeadershipChanged(value);
            }
        }

        /// <summary>
        /// Delivers a leadership transition to each subscriber without letting one failure skip the others.
        /// </summary>
        private void NotifyLeadershipChanged(bool value)
        {
            Action<bool>? handlers = LeadershipChanged;
            if (handlers == null)
            {
                return;
            }
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<bool>)handler)(value);
                }
                catch (Exception ex)
                {
                    m_logger?.SharedStoreLeaseElectionLogMessage2(ex, m_nodeId);
                }
            }
        }

        private ByteString EncodeLease(long issuedTicks, long expiryUtcTicks)
        {
            byte[] buffer = new byte[sizeof(int) + m_ownerBytes.Length + kLeaseFieldsLength];
            BinaryPrimitives.WriteInt32LittleEndian(buffer, m_ownerBytes.Length);
            m_ownerBytes.CopyTo(buffer, sizeof(int));
            int offset = sizeof(int) + m_ownerBytes.Length;
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(offset), issuedTicks);
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(offset + sizeof(long)), expiryUtcTicks);
            m_incarnation.CopyTo(buffer, offset + 2 * sizeof(long));
            Guid.NewGuid().ToByteArray().CopyTo(buffer, offset + 2 * sizeof(long) + kGuidLength);
            return new ByteString(buffer);
        }

        private bool TryParseLease(ByteString raw, long nowTicks, out bool ownIncarnation, out long expiryUtcTicks)
        {
            ownIncarnation = false;
            expiryUtcTicks = 0;
            ReadOnlySpan<byte> bytes = raw.Span;
            int ownerSize = bytes.Length - sizeof(int) - kLeaseFieldsLength;
            if (ownerSize <= 0 || BinaryPrimitives.ReadInt32LittleEndian(bytes) != ownerSize)
            {
                return false;
            }
            string owner;
            try
            {
                owner = s_leaseEncoding.GetString(bytes.Slice(sizeof(int), ownerSize).ToArray());
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(owner) || (m_memberIds != null && !m_memberIds.Contains(owner)))
            {
                return false;
            }
            ReadOnlySpan<byte> fields = bytes[(sizeof(int) + ownerSize)..];
            long issuedTicks = BinaryPrimitives.ReadInt64LittleEndian(fields);
            expiryUtcTicks = BinaryPrimitives.ReadInt64LittleEndian(fields[sizeof(long)..]);
            ownIncarnation = string.Equals(owner, m_nodeId, StringComparison.Ordinal) &&
                fields.Slice(2 * sizeof(long), kGuidLength).SequenceEqual(m_incarnation);
            return !fields.Slice(2 * sizeof(long), kGuidLength).SequenceEqual(s_emptyGuid) &&
                !fields[(2 * sizeof(long) + kGuidLength)..].SequenceEqual(s_emptyGuid) &&
                issuedTicks >= 0 &&
                (issuedTicks <= nowTicks || (ownIncarnation && issuedTicks - nowTicks <= m_leaseDuration.Ticks)) &&
                expiryUtcTicks > issuedTicks &&
                expiryUtcTicks <= DateTimeOffset.MaxValue.UtcTicks &&
                expiryUtcTicks - issuedTicks <= m_leaseDuration.Ticks;
        }

        private const int kGuidLength = 16;
        private const int kLeaseFieldsLength = 2 * sizeof(long) + 2 * kGuidLength;
        private static readonly byte[] s_emptyGuid = Guid.Empty.ToByteArray();
        private static readonly UTF8Encoding s_leaseEncoding = new(false, true);
        private readonly ISharedKeyValueStore m_store;
        private readonly string m_leaseKey;
        private readonly string m_nodeId;
        private readonly byte[] m_ownerBytes;
        private readonly byte[] m_incarnation = Guid.NewGuid().ToByteArray();
        private readonly HashSet<string>? m_memberIds;
        private readonly TimeSpan m_leaseDuration;
        private readonly TimeSpan m_renewInterval;
        private readonly TimeProvider m_timeProvider;
        private readonly ILogger? m_logger;

        /// <summary>
        /// Schedules revocation of local leadership even when a store operation is still pending.
        /// </summary>
        private readonly ITimer m_expiryTimer;
        private readonly Lock m_lock = new();
        private readonly CancellationTokenSource m_cts = new();
        private Task? m_loop;

        /// <summary>
        /// Identifies the acquisition attempt whose replies may still change local leadership.
        /// </summary>
        private long m_attempt;

        /// <summary>
        /// Fences failed observations made before a newer successful lease confirmation.
        /// </summary>
        private long m_confirmation;

        /// <summary>
        /// Stores the monotonic timestamp captured before the confirmed lease was written.
        /// </summary>
        private long m_confirmedTimestamp;

        /// <summary>
        /// Stores the UTC expiry ticks encoded in the last confirmed lease.
        /// </summary>
        private long m_confirmedExpiryTicks;
        private Guid m_writeFenceGeneration;
        private ByteString m_confirmedGrant;
        private bool m_isLeader;
        private bool m_started;
        private bool m_disposed;

        /// <summary>
        /// Leadership notifications not yet delivered, in transition order.
        /// Guarded by <see cref="m_lock"/>.
        /// </summary>
        private readonly Queue<bool> m_pendingNotifications = new();

        /// <summary>
        /// Whether a caller is draining <see cref="m_pendingNotifications"/>.
        /// Guarded by <see cref="m_lock"/>.
        /// </summary>
        private bool m_notifying;
    }

    /// <summary>
    /// Source-generated log messages for SharedStoreLeaseElection.
    /// </summary>
    internal static partial class SharedStoreLeaseElectionLog
    {
        [LoggerMessage(EventId = CoreEventIds.SharedStoreLeaseElection + 0, Level = LogLevel.Error,
            Message = "Lease election renew failed for {NodeId}.")]
        public static partial void SharedStoreLeaseElectionLogMessage0(
            this ILogger logger,
            Exception? exception,
            string nodeId);

        [LoggerMessage(EventId = CoreEventIds.SharedStoreLeaseElection + 1, Level = LogLevel.Error,
            Message = "Lease election release failed for {NodeId}.")]
        public static partial void SharedStoreLeaseElectionLogMessage1(
            this ILogger logger,
            Exception? exception,
            string nodeId);

        /// <summary>
        /// Reports a failure while processing lease expiry or notifying leadership subscribers.
        /// </summary>
        [LoggerMessage(EventId = CoreEventIds.SharedStoreLeaseElection + 2, Level = LogLevel.Error,
            Message = "Lease election notification failed for {NodeId}.")]
        public static partial void SharedStoreLeaseElectionLogMessage2(
            this ILogger logger,
            Exception? exception,
            string nodeId);
    }
}
