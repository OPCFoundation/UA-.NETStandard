// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// An object that manages all events raised within the server.
    /// </summary>
    public partial class EventManager
    {
        /// <summary>
        /// Gets whether the built-in publication pipeline can supply the optional
        /// server-wide admission guarantee. A subscription manager that does not derive
        /// from <see cref="SubscriptionManager"/> bypasses that pipeline and is not
        /// supported. A derived manager keeps it: the publish, republish and acknowledge
        /// paths are not virtual, and every subscription it registers is a
        /// <see cref="Subscription"/>.
        /// </summary>
        public bool SupportsEventIdentityAdmission =>
            SubscriptionManager.Resolve(m_server.TryGetSubscriptionManager()) is not null &&
            m_server.TryGetSubscriptionStore() is not ISubscriptionRetransmissionStore;

        /// <summary>
        /// Gets the continuity status of native evidence recorded since server startup.
        /// Legacy native publication remains compatible until preparation or a reservation requests
        /// the guarantee. Earlier unidentifiable or conflicting native output makes
        /// that guarantee unavailable, rather than silently starting a new domain.
        /// </summary>
        public StatusCode EventIdentityAdmissionStatus
        {
            get
            {
                lock (m_identityLock)
                {
                    return m_identityContinuityStatus;
                }
            }
        }

        /// <summary>
        /// Requires strict native occurrence admission before a projection is published,
        /// without reserving an EventId or consuming identity capacity. Once required,
        /// admission remains strict for the server lifetime, including after the
        /// preparing generation is aborted or removed.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The server pipeline or its earlier native output cannot support continuous admission.
        /// </exception>
        /// <exception cref="ObjectDisposedException">The event manager is disposed.</exception>
        public void RequireEventIdentityAdmission()
        {
            lock (m_identityLock)
            {
                ThrowIfIdentityDisposed();
                if (!SupportsEventIdentityAdmission)
                {
                    throw new ServiceResultException(StatusCodes.BadNotSupported,
                        "The server publication pipeline cannot support server-wide EventId admission.");
                }
                RequireEventIdentityAdmissionCore();
            }
        }

        /// <summary>
        /// Reserves an EventId before publication. The reservation belongs to the
        /// producing generation, not to an action route or a subscription activation.
        /// Attach every published or retained representation before releasing it to
        /// native reporting. Disposing a reservation does not release queued snapshots.
        /// </summary>
        /// <param name="eventId">The event ID.</param>
        /// <param name="source">The event identity source.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="source"/> is <see langword="null"/>.
        /// </exception>
        public EventIdentityReservation ReserveEventIdentity(ByteString eventId, IEventIdentitySource source)
        {
            if (source is null)
            {
                throw new ArgumentNullException(nameof(source));
            }
            if (eventId.IsEmpty)
            {
                throw new ServiceResultException(StatusCodes.BadEventIdUnknown);
            }
            lock (m_identityLock)
            {
                RequireEventIdentityAdmissionCore();
                IdentityClaim claim = ReserveIdentityCore(
                    eventId, source, projected: false, out SharedIdentityEntry? entry);
                return new EventIdentityReservation(this, claim, share: null, entry);
            }
        }

        /// <summary>
        /// Reserves an EventId for a source that is limited to a share of the identities.
        /// </summary>
        /// <remarks>
        /// The identity uses the share only when the reservation is attached to an event, so a
        /// reservation that is given up changes neither this share nor the others. When the share is
        /// used up, the oldest identity of the same source is then no longer listed.
        /// Its occurrence stays admitted and can still be delivered and refreshed, but the EventId
        /// is not compared with the events of other sources any more.
        /// </remarks>
        /// <param name="eventId">The event ID.</param>
        /// <param name="source">The event identity source.</param>
        /// <param name="share">The share of the source.</param>
        internal EventIdentityReservation ReserveEventIdentity(
            ByteString eventId, IEventIdentitySource source, EventIdentityShare share)
        {
            if (eventId.IsEmpty)
            {
                throw new ServiceResultException(StatusCodes.BadEventIdUnknown);
            }
            lock (m_identityLock)
            {
                RequireEventIdentityAdmissionCore();
                if (share.Disposed)
                {
                    throw new ObjectDisposedException(nameof(EventIdentityShare));
                }
                IdentityClaim claim = ReserveIdentityCore(
                    eventId, source, projected: true, out SharedIdentityEntry? entry);
                return new EventIdentityReservation(this, claim, share, entry);
            }
        }

        /// <summary>
        /// Creates the share of one source of projected events. The shares that were used have the
        /// same size and divide <see cref="EventIdentityAdmissionOptions.MaxProjectedEventIdentities"/>,
        /// so a source can use neither the identities of another source nor those of native events.
        /// A share does not count until its source commits its first event.
        /// </summary>
        /// <returns>The share. Dispose it to release all identities of the source.</returns>
        internal EventIdentityShare CreateEventIdentityShare()
        {
            ThrowIfIdentityDisposed();
            return new EventIdentityShare(this);
        }

        /// <summary>
        /// Admits a native event before fanout or queueing. Native publishers retain
        /// their original ids, including exact retransmission and retained Condition
        /// refresh; ReceiveTime and non-state properties do not create new occurrences.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="occurrence">The filter target.</param>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="context"/> is <see langword="null"/>;
        /// <paramref name="occurrence"/> is <see langword="null"/>.
        /// </exception>
        public void AdmitEvent(ISystemContext context, IFilterTarget occurrence)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (occurrence is null)
            {
                throw new ArgumentNullException(nameof(occurrence));
            }
            AdmitEventCore(context, occurrence);
        }

        /// <summary>
        /// Admits a native event and returns the identity stamp it was admitted with, or
        /// <c>null</c> when admission is not required and the occurrence has no identity.
        /// </summary>
        /// <remarks>
        /// A sealed snapshot was admitted when the publication pipeline took it and is never
        /// changed afterwards, so its stamp is returned without taking the identity lock or
        /// reading the occurrence again, although every item it is queued to admits it.
        /// </remarks>
        private IdentityStamp? AdmitEventCore(ISystemContext context, IFilterTarget occurrence)
        {
            if (Volatile.Read(ref m_identityUntracked))
            {
                ThrowIfIdentityDisposed();
                return null;
            }
            if (TryGetSealedStamp(occurrence, out IdentityStamp? sealedStamp))
            {
                ThrowIfIdentityDisposed();
                return sealedStamp;
            }
            IdentitySnapshot snapshot;
            try
            {
                // read outside the lock: the snapshot only depends on the occurrence.
                snapshot = CaptureIdentity(context, occurrence);
            }
            catch (ServiceResultException exception)
            {
                lock (m_identityLock)
                {
                    ThrowIfIdentityDisposed();
                    if (m_identityRequired)
                    {
                        throw;
                    }
                    MarkIdentityContinuityLost(exception.StatusCode);
                    return null;
                }
            }
            lock (m_identityLock)
            {
                ThrowIfIdentityDisposed();
                if (m_identityUntracked)
                {
                    return null;
                }
                try
                {
                    if (TryGetIdentityStamp(occurrence, snapshot, out IdentityStamp? stamp))
                    {
                        SetIdentityStamp(occurrence, stamp);
                        return stamp;
                    }
                    IdentityClaim claim = ReserveIdentityCore(
                        snapshot.EventId, new NativeIdentitySource(snapshot), projected: false, out _);
                    stamp = new IdentityStamp(claim, snapshot);
                    SetIdentityStamp(occurrence, stamp);
                    return stamp;
                }
                catch (ServiceResultException exception) when (!m_identityRequired)
                {
                    MarkIdentityContinuityLost(exception.StatusCode);
                    return null;
                }
            }
        }

        /// <summary>
        /// Copies the identity stamp of an event occurrence to its snapshot and seals the
        /// snapshot, so the items it is queued to find it admitted without reading it again.
        /// </summary>
        /// <remarks>
        /// The caller owns the snapshot and must not change it afterwards. A snapshot that no
        /// longer matches the admitted occurrence (the occurrence changed before it was copied)
        /// is not stamped, so the items admit it themselves.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="original">The filter target.</param>
        /// <param name="snapshot">The filter target.</param>
        internal void TransferEventIdentity(ISystemContext context, IFilterTarget original, IFilterTarget snapshot)
        {
            if (!Volatile.Read(ref m_eventIdentityTargets).TryGetValue(original, out IdentityStamp? stamp))
            {
                return;
            }
            IdentitySnapshot copied;
            try
            {
                copied = CaptureIdentity(context, snapshot);
            }
            catch (ServiceResultException)
            {
                return;
            }
            if (!copied.Equals(stamp.Snapshot))
            {
                return;
            }
            lock (m_identityLock)
            {
                if (!m_identityDisposed && !m_identityUntracked)
                {
                    SetIdentityStamp(snapshot, stamp with { Sealed = true });
                }
            }
        }

        /// <summary>
        /// Admits a RefreshStartEvent or RefreshEndEvent without using capacity.
        /// </summary>
        /// <remarks>
        /// The server creates these events for one subscription, reports them once and never
        /// again. They are not listed: clients cause them, and an event that stays queued would
        /// keep its entry from the events of all other sources. Their EventId comes from
        /// <see cref="CreateRefreshEventId"/>, which no other occurrence is admitted with. The
        /// caller must not change the event afterwards.
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="occurrence">The representation of the event that is queued to the items.</param>
        /// <param name="e">The event, which items of other types receive.</param>
        internal void AdmitRefreshEvent(ISystemContext context, IFilterTarget occurrence, BaseEventState e)
        {
            if (Volatile.Read(ref m_identityUntracked))
            {
                ThrowIfIdentityDisposed();
                return;
            }
            IdentitySnapshot captured = CaptureIdentity(context, e);
            ByteString eventId = captured.EventId;
            lock (m_identityLock)
            {
                ThrowIfIdentityDisposed();
                if (!m_identityUntracked)
                {
                    var snapshot = new IdentitySnapshot(eventId, []);
                    var claim = new IdentityClaim(eventId, new NativeIdentitySource(snapshot));
                    SetIdentityStamp(occurrence, new IdentityStamp(claim, snapshot) { Sealed = true });
                    SetIdentityStamp(e, new IdentityStamp(claim, captured) { Sealed = true });
                }
            }
        }

        /// <summary>
        /// Creates the EventId of a RefreshStartEvent or RefreshEndEvent: random bytes followed
        /// by their authentication code. Admission recognizes such an EventId without a list of
        /// the refresh events that are still queued, and other sources cannot create one.
        /// </summary>
        internal ByteString CreateRefreshEventId()
        {
            byte[] eventId = new byte[kRefreshEventIdLength];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(eventId, 0, kRefreshNonceLength);
            }
            WriteRefreshCode(eventId);
            return ByteString.From(eventId);
        }

        /// <summary>
        /// Whether <see cref="CreateRefreshEventId"/> created the EventId.
        /// </summary>
        private bool IsRefreshEventId(ByteString eventId)
        {
            // most EventIds have another length and cost nothing more.
            if (eventId.Length != kRefreshEventIdLength)
            {
                return false;
            }
            byte[] expected = new byte[kRefreshEventIdLength];
            eventId.Span[..kRefreshNonceLength].CopyTo(expected);
            WriteRefreshCode(expected);
            return eventId.Span.SequenceEqual(expected);
        }

        private void WriteRefreshCode(byte[] eventId)
        {
            using var hmac = new HMACSHA256(m_refreshEventIdKey);
            hmac.ComputeHash(eventId, 0, kRefreshNonceLength)
                .AsSpan(0, kRefreshEventIdLength - kRefreshNonceLength)
                .CopyTo(eventId.AsSpan(kRefreshNonceLength));
        }

        private static byte[] CreateRefreshEventIdKey()
        {
            byte[] key = new byte[32];
            using var random = RandomNumberGenerator.Create();
            random.GetBytes(key);
            return key;
        }

        /// <summary>
        /// Verifies that queued event fields originate from an admitted occurrence.
        /// </summary>
        /// <param name="fields">The queued event.</param>
        internal void AdmitEventFields(in QueuedEvent fields)
        {
            ThrowIfIdentityDisposed();
            if (fields.AdmissionStamp is EventFieldsStamp stamp && ReferenceEquals(stamp.Owner, this))
            {
                if (stamp.Fields.Span != fields.EventFields.Span &&
                    !stamp.Fields.Equals(fields.EventFields))
                {
                    throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed,
                        "Queued event fields changed after occurrence admission.");
                }
                return;
            }
            if (Volatile.Read(ref m_identityUntracked))
            {
                return;
            }
            lock (m_identityLock)
            {
                ThrowIfIdentityDisposed();
                if (m_identityRequired)
                {
                    throw new ServiceResultException(StatusCodes.BadNotSupported,
                        "Preselected event fields must originate from admitted MonitoredItem event selection.");
                }
                MarkIdentityContinuityLost(StatusCodes.BadNotSupported);
            }
        }

        /// <summary>
        /// Associates event fields with the identity of their admitted occurrence.
        /// </summary>
        /// <remarks>
        /// The association is kept in the queued event (<see cref="QueuedEvent"/>): it is made
        /// once per notification by the producers and verified by Publish, so a shared table
        /// would make all of them meet in its lock. When the fields are copied into a
        /// notification message the stamp moves to the message, which keeps it until its last
        /// owner releases it.
        /// </remarks>
        /// <param name="fields">The event field values.</param>
        /// <param name="occurrence">The filter target.</param>
        /// <returns>The admission stamp to queue with the fields, or <c>null</c>.</returns>
        internal object? RegisterEventFields(ArrayOf<Variant> fields, IFilterTarget occurrence)
        {
            IdentityStamp? stamp = AdmitEventCore(m_server.DefaultSystemContext, occurrence);
            return stamp != null ? new EventFieldsStamp(this, stamp, fields) : null;
        }

        /// <summary>
        /// Associates event fields with a stamp created once for the event and the group of
        /// items that share the field values (see <see cref="CreateSharedEventFieldsStamp"/>).
        /// Falls back to <see cref="RegisterEventFields(ArrayOf{Variant}, IFilterTarget)"/> when
        /// there is no shared stamp or it does not belong to these fields.
        /// </summary>
        /// <param name="fields">The event field values.</param>
        /// <param name="occurrence">The filter target.</param>
        /// <param name="sharedStamp">The stamp shared by the group, or <c>null</c>.</param>
        /// <returns>The admission stamp to queue with the fields, or <c>null</c>.</returns>
        internal object? RegisterEventFields(ArrayOf<Variant> fields, IFilterTarget occurrence, object? sharedStamp)
        {
            if (sharedStamp is EventFieldsStamp stamp &&
                ReferenceEquals(stamp.Owner, this) &&
                stamp.Fields.Span == fields.Span)
            {
                ThrowIfIdentityDisposed();
                return stamp;
            }
            return RegisterEventFields(fields, occurrence);
        }

        /// <summary>
        /// Creates the stamp of event fields that every item of a group shares, or returns
        /// <c>null</c> when the occurrence is not a sealed snapshot.
        /// </summary>
        /// <remarks>
        /// A sealed snapshot was admitted once by the publication pipeline and is never
        /// changed, so admitting it again per item returns the same identity stamp; the
        /// stamp of the fields therefore depends only on the event and the shared field
        /// values and can be created once for all items of the group.
        /// </remarks>
        /// <param name="occurrence">The filter target.</param>
        /// <param name="fields">The field values shared by the group.</param>
        internal object? CreateSharedEventFieldsStamp(IFilterTarget occurrence, Variant[] fields)
        {
            if (!TryGetSealedStamp(occurrence, out IdentityStamp? stamp))
            {
                return null;
            }
            ThrowIfIdentityDisposed();
            return new EventFieldsStamp(this, stamp, fields);
        }

        /// <summary>
        /// Gets the stamp of a sealed snapshot without taking the identity lock.
        /// </summary>
        private bool TryGetSealedStamp(IFilterTarget occurrence, [NotNullWhen(true)] out IdentityStamp? stamp)
        {
            if (Volatile.Read(ref m_eventIdentityTargets).TryGetValue(occurrence, out stamp) && stamp.Sealed)
            {
                return true;
            }
            stamp = null;
            return false;
        }

        private void RequireEventIdentityAdmissionCore()
        {
            ThrowIfIdentityDisposed();
            if (StatusCode.IsBad(m_identityContinuityStatus))
            {
                throw new ServiceResultException(m_identityContinuityStatus,
                    "Earlier native publication cannot support server-wide EventId admission.");
            }
            m_identityRequired = true;
        }

        private void AttachIdentity(
            EventIdentityReservation reservation, IdentityClaim claim, ISystemContext context,
            IFilterTarget occurrence)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (occurrence is null)
            {
                throw new ArgumentNullException(nameof(occurrence));
            }
            lock (m_identityLock)
            {
                ThrowIfIdentityDisposed();
                IdentitySnapshot snapshot = CaptureIdentity(context, occurrence);
                if (snapshot.EventId != claim.EventId)
                {
                    throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed,
                        "The published EventId differs from its reserved occurrence.");
                }
                if (reservation.Share is { } share)
                {
                    ListSharedIdentity(claim, share);
                    EndPendingReservation(reservation);
                }
                claim.Attached = true;
                SetIdentityStamp(occurrence, new IdentityStamp(claim, snapshot));
            }
        }

        private void ReleaseIdentity(EventIdentityReservation reservation, IdentityClaim claim)
        {
            lock (m_identityLock)
            {
                claim.Reservations--;
                EndPendingReservation(reservation);
                if (claim.Reservations == 0 &&
                    !claim.Attached &&
                    m_eventIdentities.TryGetValue(claim.EventId, out IdentityEntry? entry) &&
                    entry is NativeIdentityEntry &&
                    entry.TryGetClaim(out IdentityClaim? current) &&
                    ReferenceEquals(current, claim))
                {
                    m_eventIdentities.Remove(claim.EventId);
                }
            }
        }

        /// <summary>
        /// Ends the time in which a reservation keeps an identity that no share lists.
        /// </summary>
        private void EndPendingReservation(EventIdentityReservation reservation)
        {
            if (reservation.PendingEntry is { } entry)
            {
                reservation.PendingEntry = null;
                entry.Pending--;
                RemoveUnusedIdentity(entry);
            }
        }

        /// <summary>
        /// Lists the identity of a committed event in the share of its source. This also lists an
        /// identity again that its source used after it was no longer listed.
        /// </summary>
        private void ListSharedIdentity(IdentityClaim claim, EventIdentityShare share)
        {
            if (m_eventIdentities.TryGetValue(claim.EventId, out IdentityEntry? entry) &&
                entry.TryGetClaim(out IdentityClaim? current))
            {
                if (!ReferenceEquals(current, claim))
                {
                    ThrowIfDifferentOccurrence(current, claim.Source);
                }
                if (entry is not SharedIdentityEntry listed || listed.Contains(share))
                {
                    return;
                }
            }
            if (share.Disposed)
            {
                return;
            }
            if (!m_identityShares.Contains(share))
            {
                ActivateIdentityShare(share);
            }
            int size = GetIdentityShareSize(m_identityShares.Count);
            if (size == 0)
            {
                return;
            }
            TrimIdentityShare(share, size - 1);
            // the trimming can have removed the entry, or a native one was collected.
            if (!m_eventIdentities.TryGetValue(claim.EventId, out entry) || entry is not SharedIdentityEntry shared)
            {
                shared = AddSharedIdentity(claim);
            }
            shared.Add(share);
            share.Append(new IdentityListing(shared));
        }

        /// <summary>
        /// Counts a share, which makes the other shares smaller.
        /// </summary>
        private void ActivateIdentityShare(EventIdentityShare share)
        {
            int previous = m_identityShares.Count == 0
                ? m_maxProjectedEventIdentities : GetIdentityShareSize(m_identityShares.Count);
            m_identityShares.Add(share);
            int size = GetIdentityShareSize(m_identityShares.Count);
            if (size < previous)
            {
                foreach (EventIdentityShare other in m_identityShares)
                {
                    TrimIdentityShare(other, size);
                }
            }
        }

        private SharedIdentityEntry AddSharedIdentity(IdentityClaim claim)
        {
            m_eventIdentities.Remove(claim.EventId);
            var entry = new SharedIdentityEntry(claim);
            m_eventIdentities.Add(claim.EventId, entry);
            m_sharedIdentityCount++;
            return entry;
        }

        private int GetIdentityShareSize(int shares)
        {
            return m_maxProjectedEventIdentities / shares;
        }

        private void TrimIdentityShare(EventIdentityShare share, int count)
        {
            while (share.Count > count && share.Oldest is { } oldest)
            {
                share.Remove(oldest);
                oldest.Entry.Remove(share);
                RemoveUnusedIdentity(oldest.Entry);
            }
        }

        /// <summary>
        /// Removes an identity that no share lists and that no source is about to commit.
        /// </summary>
        private void RemoveUnusedIdentity(SharedIdentityEntry entry)
        {
            if (entry.Pending == 0 &&
                !entry.IsListed &&
                m_eventIdentities.TryGetValue(entry.Claim.EventId, out IdentityEntry? current) &&
                ReferenceEquals(current, entry))
            {
                m_eventIdentities.Remove(entry.Claim.EventId);
                m_sharedIdentityCount--;
            }
        }

        private void ReleaseIdentityShare(EventIdentityShare share)
        {
            lock (m_identityLock)
            {
                share.Disposed = true;
                if (m_identityShares.Remove(share))
                {
                    TrimIdentityShare(share, 0);
                }
            }
        }

        private static void ThrowIfDifferentOccurrence(IdentityClaim existing, IEventIdentitySource source)
        {
            if (!existing.Source.IsSameOccurrence(source) || !source.IsSameOccurrence(existing.Source))
            {
                throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed,
                    "The EventId is already owned by a different server occurrence or source role.");
            }
        }

        private bool TryGetIdentityStamp(
            IFilterTarget occurrence, IdentitySnapshot snapshot, [NotNullWhen(true)] out IdentityStamp? stamp)
        {
            if (m_eventIdentityTargets.TryGetValue(occurrence, out stamp) && stamp.Snapshot.Equals(snapshot))
            {
                return true;
            }
            if (occurrence is InstanceStateSnapshot { Handle: IFilterTarget owner } &&
                m_eventIdentityTargets.TryGetValue(owner, out stamp) &&
                stamp.Snapshot.Equals(snapshot))
            {
                return true;
            }
            stamp = null;
            return false;
        }

        private void SetIdentityStamp(IFilterTarget occurrence, IdentityStamp stamp)
        {
            m_eventIdentityTargets.Remove(occurrence);
            m_eventIdentityTargets.Add(occurrence, stamp);
        }

        private IdentityClaim ReserveIdentityCore(
            ByteString eventId, IEventIdentitySource source, bool projected, out SharedIdentityEntry? shared)
        {
            shared = null;
            if (m_eventIdentities.TryGetValue(eventId, out IdentityEntry? entry))
            {
                if (entry.TryGetClaim(out IdentityClaim? existing))
                {
                    ThrowIfDifferentOccurrence(existing, source);
                    shared = entry as SharedIdentityEntry;
                    return existing;
                }
                m_eventIdentities.Remove(eventId);
            }
            if (IsRefreshEventId(eventId))
            {
                throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed,
                    "The EventId is already owned by a refresh event of the server.");
            }
            if (projected)
            {
                shared = AddSharedIdentity(new IdentityClaim(eventId, source));
                return shared.Claim;
            }
            if (m_eventIdentities.Count - m_sharedIdentityCount >= m_maxEventIdentities)
            {
                ReclaimIdentities();
                if (m_eventIdentities.Count - m_sharedIdentityCount >= m_maxEventIdentities)
                {
                    throw new ServiceResultException(StatusCodes.BadTooManyOperations,
                        "The server's owned event identity budget is exhausted; live evidence cannot be evicted.");
                }
            }
            var claim = new IdentityClaim(eventId, source);
            m_eventIdentities.Add(eventId, new NativeIdentityEntry(claim));
            return claim;
        }

        /// <summary>
        /// Removes the entries whose occurrence was collected. All entries are searched, so
        /// this is only repeated after a garbage collection, which alone can drain entries, or
        /// after a second, because a background collection drains them after it was counted.
        /// </summary>
        private void ReclaimIdentities()
        {
            int collections = GC.CollectionCount(0);
            int now = Environment.TickCount;
            if (collections == m_reclaimCollections && unchecked(now - m_reclaimTicks) is >= 0 and < 1000)
            {
                return;
            }
            m_reclaimCollections = collections;
            m_reclaimTicks = now;

            ByteString[] drained = m_eventIdentities
                .Where(static pair => !pair.Value.TryGetClaim(out _))
                .Select(static pair => pair.Key).ToArray();
            foreach (ByteString key in drained)
            {
                m_eventIdentities.Remove(key);
            }
        }

        private static IdentitySnapshot CaptureIdentity(ISystemContext context, IFilterTarget occurrence)
        {
            var filter = new FilterContext(
                context.NamespaceUris, context.TypeTable, context.PreferredLocales, context.Telemetry);
            Variant id = ReadIdentityField(occurrence, filter, s_eventIdPath);
            Variant time = ReadIdentityField(occurrence, filter, s_timePath);
            if (!id.TryGetValue(out ByteString eventId) ||
                eventId.IsEmpty ||
                !time.TryGetValue(out DateTimeUtc occurrenceTime) ||
                occurrenceTime.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "A native occurrence must expose its original EventId and Time for identity admission.");
            }
            // the facts are sized exactly, so the snapshot keeps the array they are read into.
            bool isCondition = occurrence.IsTypeOf(filter, Ua.ObjectTypeIds.ConditionType);
            var facts = new Variant[s_identityFields.Count +
                (isCondition ? 1 + s_conditionIdentityFields.Count : 0)];
            int count = 0;
            foreach (ArrayOf<QualifiedName> path in s_identityFields)
            {
                Variant value = ReadIdentityField(occurrence, filter, path);
                if (value.TryGetValue(out NodeId nodeId))
                {
                    if (nodeId.NamespaceIndex >= context.NamespaceUris.Count)
                    {
                        throw new ServiceResultException(StatusCodes.BadNodeIdInvalid);
                    }
                    value = NodeId.ToExpandedNodeId(nodeId, context.NamespaceUris);
                }
                facts[count++] = value;
            }
            if (isCondition)
            {
                Variant conditionId = occurrence.GetAttributeValue(
                    filter, NodeId.Null, [], Attributes.NodeId, default);
                if (conditionId.TryGetValue(out NodeId nodeId))
                {
                    conditionId = NodeId.ToExpandedNodeId(nodeId, context.NamespaceUris);
                }
                facts[count++] = conditionId;
                foreach (ArrayOf<QualifiedName> path in s_conditionIdentityFields)
                {
                    Variant value = occurrence.GetAttributeValue(
                        filter, NodeId.Null, path, Attributes.Value, default);
                    if (value.TryGetValue(out NodeId branchId))
                    {
                        value = NodeId.ToExpandedNodeId(branchId, context.NamespaceUris);
                    }
                    facts[count++] = value;
                }
            }
            return new IdentitySnapshot(eventId, facts);
        }

        private static Variant ReadIdentityField(
            IFilterTarget occurrence, IFilterContext context, ArrayOf<QualifiedName> path)
        {
            return occurrence.GetAttributeValue(context, NodeId.Null, path, Attributes.Value, default);
        }

        /// <summary>
        /// Records that optional admission lost its evidence. Admission can never be required
        /// after that, so nothing needs to be tracked any more. Never called once admission is
        /// required.
        /// </summary>
        private void MarkIdentityContinuityLost(StatusCode reason)
        {
            if (StatusCode.IsGood(m_identityContinuityStatus))
            {
                m_identityContinuityStatus = StatusCodes.BadNotSupported;
                Volatile.Write(ref m_identityUntracked, true);
                m_eventIdentities.Clear();
                Volatile.Write(ref m_eventIdentityTargets, new());
                m_server.Telemetry.CreateLogger<EventManager>().EventIdentityContinuityUnavailable(reason);
            }
        }

        private void ThrowIfIdentityDisposed()
        {
            if (Volatile.Read(ref m_identityDisposed))
            {
                throw new ObjectDisposedException(nameof(EventManager));
            }
        }

        private void DisposeIdentityAdmission()
        {
            lock (m_identityLock)
            {
                m_identityDisposed = true;
                m_eventIdentities.Clear();
                m_identityShares.Clear();
                m_sharedIdentityCount = 0;
                Volatile.Write(ref m_eventIdentityTargets, new());
            }
        }

        /// <summary>
        /// A producing generation's reference to an admitted occurrence. Notification
        /// targets hold independent references through normal event and Publish queues.
        /// </summary>
        public sealed class EventIdentityReservation : IDisposable
        {
            /// <summary>
            /// Initializes a new <c>EventIdentityReservation</c> instance.
            /// </summary>
            /// <param name="manager">The manager used to initialize the instance.</param>
            /// <param name="claim">The claim used to initialize the instance.</param>
            /// <param name="share">The share the claim is listed in, or <c>null</c>.</param>
            /// <param name="entry">The entry of a projected event to keep, or <c>null</c>.</param>
            internal EventIdentityReservation(
                EventManager manager, IdentityClaim claim, EventIdentityShare? share, SharedIdentityEntry? entry)
            {
                m_manager = manager;
                m_claim = claim;
                Share = share;
                PendingEntry = entry;
                claim.Reservations++;
                if (entry is not null)
                {
                    entry.Pending++;
                }
            }

            /// <summary>
            /// Gets the share the identity is listed in when an event is attached, or <c>null</c>.
            /// </summary>
            internal EventIdentityShare? Share { get; }

            /// <summary>
            /// Gets or sets the entry that the reservation keeps until an event is attached. The
            /// identity lock protects it.
            /// </summary>
            internal SharedIdentityEntry? PendingEntry { get; set; }

            /// <summary>
            /// Attaches the reserved identity to an output or retained representation.
            /// Native reporting can then distinguish redistribution from a new native
            /// publisher claiming the same bytes.
            /// </summary>
            /// <param name="context">The system context.</param>
            /// <param name="occurrence">The filter target.</param>
            public void Attach(ISystemContext context, IFilterTarget occurrence)
            {
                IdentityClaim claim = Volatile.Read(ref m_claim) ??
                    throw new ObjectDisposedException(nameof(EventIdentityReservation));
                m_manager.AttachIdentity(this, claim, context, occurrence);
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                IdentityClaim? claim = Interlocked.Exchange(ref m_claim, null);
                if (claim is not null)
                {
                    m_manager.ReleaseIdentity(this, claim);
                }
            }

            private readonly EventManager m_manager;
            private IdentityClaim? m_claim;
        }

        /// <summary>
        /// The identities listed for one source of projected events, from the oldest to the
        /// newest. The members are protected by the identity lock of the event manager.
        /// </summary>
        internal sealed class EventIdentityShare(EventManager manager) : IDisposable
        {
            /// <summary>
            /// Gets the number of listed identities.
            /// </summary>
            internal int Count { get; private set; }

            /// <summary>
            /// Gets or sets whether the source was removed.
            /// </summary>
            internal bool Disposed { get; set; }

            /// <summary>
            /// Gets the oldest listed identity.
            /// </summary>
            internal IdentityListing? Oldest { get; private set; }

            /// <inheritdoc/>
            public void Dispose()
            {
                manager.ReleaseIdentityShare(this);
            }

            /// <summary>
            /// Adds an identity as the newest one.
            /// </summary>
            /// <param name="entry">The entry to add.</param>
            internal void Append(IdentityListing entry)
            {
                entry.Previous = m_newest;
                if (m_newest is null)
                {
                    Oldest = entry;
                }
                else
                {
                    m_newest.Next = entry;
                }
                m_newest = entry;
                Count++;
            }

            /// <summary>
            /// Removes an identity.
            /// </summary>
            /// <param name="entry">The entry to remove.</param>
            internal void Remove(IdentityListing entry)
            {
                if (entry.Previous is null)
                {
                    Oldest = entry.Next;
                }
                else
                {
                    entry.Previous.Next = entry.Next;
                }
                if (entry.Next is null)
                {
                    m_newest = entry.Previous;
                }
                else
                {
                    entry.Next.Previous = entry.Previous;
                }
                entry.Previous = null;
                entry.Next = null;
                Count--;
            }

            private IdentityListing? m_newest;
        }

        /// <summary>
        /// Carries the identity claim data.
        /// </summary>
        /// <param name="EventId">The event ID.</param>
        /// <param name="Source">The event identity source.</param>
        internal sealed record IdentityClaim(ByteString EventId, IEventIdentitySource Source)
        {
            /// <summary>
            /// Gets or sets the reservations for <c>IdentityClaim</c>.
            /// </summary>
            public int Reservations { get; set; }

            /// <summary>
            /// Gets or sets the attached for <c>IdentityClaim</c>.
            /// </summary>
            public bool Attached { get; set; }
        }

        internal abstract class IdentityEntry
        {
            /// <summary>
            /// Gets the claim, unless it is no longer used.
            /// </summary>
            /// <param name="claim">The claim.</param>
            public abstract bool TryGetClaim([NotNullWhen(true)] out IdentityClaim? claim);
        }

        /// <summary>
        /// The identity of a native event, which lives as long as something uses the event.
        /// </summary>
        private sealed class NativeIdentityEntry(IdentityClaim claim) : IdentityEntry
        {
            /// <inheritdoc/>
            public override bool TryGetClaim([NotNullWhen(true)] out IdentityClaim? claim)
            {
                return m_claim.TryGetTarget(out claim);
            }

            private readonly WeakReference<IdentityClaim> m_claim = new(claim);
        }

        /// <summary>
        /// The identity of a projected event. There is one for each EventId, which owns the claim as
        /// long as the share of a source lists it or a source is about to commit the event.
        /// </summary>
        internal sealed class SharedIdentityEntry(IdentityClaim claim) : IdentityEntry
        {
            /// <summary>
            /// Gets the claim of the occurrence.
            /// </summary>
            public IdentityClaim Claim { get; } = claim;

            /// <summary>
            /// Gets or sets the number of reservations without an event yet.
            /// </summary>
            public int Pending { get; set; }

            /// <summary>
            /// Gets whether a share lists the identity.
            /// </summary>
            public bool IsListed => m_share is not null || m_listings is { Count: > 0 };

            /// <inheritdoc/>
            public override bool TryGetClaim([NotNullWhen(true)] out IdentityClaim? claim)
            {
                claim = Claim;
                return true;
            }

            /// <summary>
            /// Determines whether a share lists the identity.
            /// </summary>
            /// <param name="share">The share.</param>
            public bool Contains(EventIdentityShare share)
            {
                return ReferenceEquals(m_share, share) || m_listings?.Contains(share) == true;
            }

            /// <summary>
            /// Records that a share lists the identity.
            /// </summary>
            /// <param name="share">The share.</param>
            public void Add(EventIdentityShare share)
            {
                if (m_share is null)
                {
                    m_share = share;
                }
                else
                {
                    (m_listings ??= []).Add(share);
                }
            }

            /// <summary>
            /// Records that a share no longer lists the identity.
            /// </summary>
            /// <param name="share">The share.</param>
            public void Remove(EventIdentityShare share)
            {
                if (ReferenceEquals(m_share, share))
                {
                    m_share = null;
                }
                else
                {
                    m_listings?.Remove(share);
                }
            }

            private EventIdentityShare? m_share;

            /// <summary>
            /// The further shares, if several sources report the occurrence.
            /// </summary>
            private HashSet<EventIdentityShare>? m_listings;
        }

        /// <summary>
        /// The place of an identity in a share.
        /// </summary>
        internal sealed class IdentityListing(SharedIdentityEntry entry)
        {
            /// <summary>
            /// Gets the listed identity.
            /// </summary>
            public SharedIdentityEntry Entry { get; } = entry;

            /// <summary>
            /// Gets or sets the next older identity of the share.
            /// </summary>
            public IdentityListing? Previous { get; set; }

            /// <summary>
            /// Gets or sets the next newer identity of the share.
            /// </summary>
            public IdentityListing? Next { get; set; }
        }

        private sealed record IdentitySnapshot(ByteString EventId, ArrayOf<Variant> Facts);

        private sealed record IdentityStamp(IdentityClaim Claim, IdentitySnapshot Snapshot)
        {
            /// <summary>
            /// Whether the stamp belongs to a snapshot owned by the publication pipeline,
            /// which is admitted once and never changes.
            /// </summary>
            public bool Sealed { get; init; }
        }

        private sealed record EventFieldsStamp(EventManager Owner, IdentityStamp Identity, ArrayOf<Variant> Fields);

        private sealed class NativeIdentitySource(IdentitySnapshot snapshot) : IEventIdentitySource
        {
            private IdentitySnapshot Snapshot { get; } = snapshot;

            /// <summary>
            /// Determines whether the other source describes the same event occurrence.
            /// </summary>
            /// <param name="other">The event identity source.</param>
            public bool IsSameOccurrence(IEventIdentitySource other)
            {
                return other is NativeIdentitySource native && Snapshot.Equals(native.Snapshot);
            }
        }

        private const int kRefreshNonceLength = 16;
        private const int kRefreshEventIdLength = 32;
        private readonly byte[] m_refreshEventIdKey = CreateRefreshEventIdKey();
        private readonly int m_maxEventIdentities;
        private readonly int m_maxProjectedEventIdentities;
        private readonly Lock m_identityLock = new();
        private readonly Dictionary<ByteString, IdentityEntry> m_eventIdentities = [];
        private readonly HashSet<EventIdentityShare> m_identityShares = [];
        private int m_sharedIdentityCount;
        private ConditionalWeakTable<IFilterTarget, IdentityStamp> m_eventIdentityTargets = new();
        private StatusCode m_identityContinuityStatus = StatusCodes.Good;
        private bool m_identityRequired;
        private bool m_identityUntracked;
        private int m_reclaimCollections = -1;
        private int m_reclaimTicks;
        private bool m_identityDisposed;
        private static readonly ArrayOf<QualifiedName> s_eventIdPath = [QualifiedName.From(Ua.BrowseNames.EventId)];
        private static readonly ArrayOf<QualifiedName> s_timePath = [QualifiedName.From(Ua.BrowseNames.Time)];

        private static readonly ArrayOf<ArrayOf<QualifiedName>> s_identityFields =
        [
            [QualifiedName.From(Ua.BrowseNames.EventType)],
            [QualifiedName.From(Ua.BrowseNames.SourceNode)],
            [QualifiedName.From(Ua.BrowseNames.SourceName)],
            s_timePath,
            [QualifiedName.From(Ua.BrowseNames.Message)],
            [QualifiedName.From(Ua.BrowseNames.Severity)]
        ];

        private static readonly ArrayOf<ArrayOf<QualifiedName>> s_conditionIdentityFields =
        [
            [QualifiedName.From(Ua.BrowseNames.BranchId)],
            [QualifiedName.From(Ua.BrowseNames.Retain)],
            [QualifiedName.From(Ua.BrowseNames.ConditionClassId)],
            [QualifiedName.From(Ua.BrowseNames.ConditionClassName)],
            [QualifiedName.From(Ua.BrowseNames.ConditionName)],
            [QualifiedName.From(Ua.BrowseNames.EnabledState), QualifiedName.From(Ua.BrowseNames.Id)],
            [QualifiedName.From(Ua.BrowseNames.Quality)],
            [QualifiedName.From(Ua.BrowseNames.LastSeverity)],
            [QualifiedName.From(Ua.BrowseNames.Comment)],
            [QualifiedName.From(Ua.BrowseNames.ClientUserId)],
            [QualifiedName.From(Ua.BrowseNames.AckedState), QualifiedName.From(Ua.BrowseNames.Id)],
            [QualifiedName.From(Ua.BrowseNames.ConfirmedState), QualifiedName.From(Ua.BrowseNames.Id)],
            [QualifiedName.From(Ua.BrowseNames.ActiveState), QualifiedName.From(Ua.BrowseNames.Id)],
            [QualifiedName.From(Ua.BrowseNames.SuppressedState), QualifiedName.From(Ua.BrowseNames.Id)],
            [QualifiedName.From(Ua.BrowseNames.SuppressedOrShelved)],
            [QualifiedName.From(Ua.BrowseNames.AudibleEnabled)]
        ];
    }

    /// <summary>
    /// Source-generated event admission diagnostics.
    /// </summary>
    internal static partial class EventManagerLog
    {
        /// <summary>
        /// Writes the log event: <c>Native event identity continuity is unavailable ({Reason}); server-wide occurrence
        /// admission cannot be enabled for this server lifetime.</c>.
        /// </summary>
        /// <param name="reason">The status code.</param>
        /// <param name="logger">The logger receiving this event.</param>
        [LoggerMessage(EventId = ServerEventIds.EventManager, Level = LogLevel.Warning,
            Message = "Native event identity continuity is unavailable ({Reason}); " +
                "server-wide occurrence admission cannot be enabled for this server lifetime.")]
        public static partial void EventIdentityContinuityUnavailable(this ILogger logger, StatusCode reason);
    }
}
