// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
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
                IdentityClaim claim = ReserveIdentityCore(eventId, source);
                claim.Reservations++;
                return new EventIdentityReservation(this, claim);
            }
        }

        /// <summary>
        /// Reserves an EventId for a source that is limited to a share of the identities.
        /// </summary>
        /// <remarks>
        /// When the share is used up, the oldest identity of the same source is no longer listed.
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
                if (!m_identityShares.Contains(share))
                {
                    throw new ObjectDisposedException(nameof(EventIdentityShare));
                }
                IdentityClaim claim = ReserveIdentityCore(eventId, source, share);
                claim.Reservations++;
                return new EventIdentityReservation(this, claim, share);
            }
        }

        /// <summary>
        /// Creates the share of one source of projected events. All shares have the same size and
        /// divide <see cref="EventIdentityAdmissionOptions.MaxProjectedEventIdentities"/>, so a
        /// source can use neither the identities of another source nor those of native events.
        /// </summary>
        /// <returns>The share. Dispose it to release all identities of the source.</returns>
        internal EventIdentityShare CreateEventIdentityShare()
        {
            lock (m_identityLock)
            {
                ThrowIfIdentityDisposed();
                var share = new EventIdentityShare(this);
                m_identityShares.Add(share);
                // the other shares become smaller.
                foreach (EventIdentityShare other in m_identityShares)
                {
                    TrimIdentityShare(other, GetIdentityShareSize());
                }
                return share;
            }
        }

        /// <summary>
        /// Admits a native event before fanout or queueing. Native publishers retain
        /// their original ids, including exact retransmission and retained Condition
        /// refresh; ReceiveTime and non-state properties do not create new occurrences.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="occurrence">The filter target.</param>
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
                try
                {
                    if (TryGetIdentityStamp(occurrence, snapshot, out IdentityStamp? stamp))
                    {
                        SetIdentityStamp(occurrence, stamp);
                        return stamp;
                    }
                    IdentityClaim claim = ReserveIdentityCore(
                        snapshot.EventId, new NativeIdentitySource(snapshot));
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
                if (!m_identityDisposed)
                {
                    SetIdentityStamp(snapshot, stamp with { Sealed = true });
                }
            }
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
            if (sharedStamp is EventFieldsStamp stamp && ReferenceEquals(stamp.Owner, this) &&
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
            IdentityClaim claim, EventIdentityShare? share, ISystemContext context, IFilterTarget occurrence)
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
                if (share is not null)
                {
                    ListSharedIdentity(claim, share);
                }
                claim.Attached = true;
                SetIdentityStamp(occurrence, new IdentityStamp(claim, snapshot));
            }
        }

        private void ReleaseIdentity(IdentityClaim claim)
        {
            lock (m_identityLock)
            {
                claim.Reservations--;
                if (claim.Reservations == 0 && !claim.Attached &&
                    m_eventIdentities.TryGetValue(claim.EventId, out IdentityEntry? entry) &&
                    entry.Claim.TryGetTarget(out IdentityClaim? current) && ReferenceEquals(current, claim))
                {
                    RemoveIdentity(claim.EventId, entry);
                }
            }
        }

        /// <summary>
        /// Lists an identity again that its source used after it was no longer listed.
        /// </summary>
        private void ListSharedIdentity(IdentityClaim claim, EventIdentityShare share)
        {
            if (m_eventIdentities.TryGetValue(claim.EventId, out IdentityEntry? entry))
            {
                if (entry.Claim.TryGetTarget(out IdentityClaim? current))
                {
                    if (!ReferenceEquals(current, claim))
                    {
                        ThrowIfDifferentOccurrence(current, claim.Source);
                    }
                    return;
                }
                RemoveIdentity(claim.EventId, entry);
            }
            if (m_identityShares.Contains(share))
            {
                AddSharedIdentity(claim, share);
            }
        }

        private void AddSharedIdentity(IdentityClaim claim, EventIdentityShare share)
        {
            TrimIdentityShare(share, GetIdentityShareSize() - 1);
            var entry = new SharedIdentityEntry(claim);
            share.Append(entry);
            m_eventIdentities.Add(claim.EventId, entry);
            m_sharedIdentityCount++;
        }

        private int GetIdentityShareSize()
        {
            return Math.Max(1, m_maxProjectedEventIdentities / m_identityShares.Count);
        }

        private void TrimIdentityShare(EventIdentityShare share, int count)
        {
            while (share.Count > count && share.Oldest is { } oldest)
            {
                RemoveIdentity(oldest.EventId, oldest);
            }
        }

        private void RemoveIdentity(ByteString eventId, IdentityEntry entry)
        {
            m_eventIdentities.Remove(eventId);
            if (entry is SharedIdentityEntry { Share: { } share } shared)
            {
                share.Remove(shared);
                m_sharedIdentityCount--;
            }
        }

        private void ReleaseIdentityShare(EventIdentityShare share)
        {
            lock (m_identityLock)
            {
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
                m_eventIdentityTargets.TryGetValue(owner, out stamp) && stamp.Snapshot.Equals(snapshot))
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
            ByteString eventId, IEventIdentitySource source, EventIdentityShare? share = null)
        {
            if (m_eventIdentities.TryGetValue(eventId, out IdentityEntry? entry))
            {
                if (entry.Claim.TryGetTarget(out IdentityClaim? existing))
                {
                    ThrowIfDifferentOccurrence(existing, source);
                    if (share is not null && entry is SharedIdentityEntry { Share: { } owner } &&
                        !ReferenceEquals(owner, share))
                    {
                        // the latest source keeps the identity when the earlier one is removed.
                        RemoveIdentity(eventId, entry);
                        AddSharedIdentity(existing, share);
                    }
                    return existing;
                }
                RemoveIdentity(eventId, entry);
            }
            if (share is not null)
            {
                var projected = new IdentityClaim(eventId, source);
                AddSharedIdentity(projected, share);
                return projected;
            }
            if (m_eventIdentities.Count - m_sharedIdentityCount >= m_maxEventIdentities)
            {
                ByteString[] drained = m_eventIdentities
                    .Where(static pair => pair.Value is not SharedIdentityEntry &&
                        !pair.Value.Claim.TryGetTarget(out _))
                    .Select(static pair => pair.Key).ToArray();
                foreach (ByteString key in drained)
                {
                    m_eventIdentities.Remove(key);
                }
                if (m_eventIdentities.Count - m_sharedIdentityCount >= m_maxEventIdentities)
                {
                    throw new ServiceResultException(StatusCodes.BadTooManyOperations,
                        "The server's owned event identity budget is exhausted; live evidence cannot be evicted.");
                }
            }
            var claim = new IdentityClaim(eventId, source);
            m_eventIdentities.Add(eventId, new IdentityEntry(claim));
            return claim;
        }

        private static IdentitySnapshot CaptureIdentity(ISystemContext context, IFilterTarget occurrence)
        {
            var filter = new FilterContext(
                context.NamespaceUris, context.TypeTable, context.PreferredLocales, context.Telemetry);
            Variant id = ReadIdentityField(occurrence, filter, s_eventIdPath);
            Variant time = ReadIdentityField(occurrence, filter, s_timePath);
            if (!id.TryGetValue(out ByteString eventId) || eventId.IsEmpty ||
                !time.TryGetValue(out DateTimeUtc occurrenceTime) || occurrenceTime.IsNull)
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

        private void MarkIdentityContinuityLost(StatusCode reason)
        {
            if (StatusCode.IsGood(m_identityContinuityStatus))
            {
                m_identityContinuityStatus = StatusCodes.BadNotSupported;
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
            internal EventIdentityReservation(
                EventManager manager, IdentityClaim claim, EventIdentityShare? share = null)
            {
                m_manager = manager;
                m_claim = claim;
                m_share = share;
            }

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
                m_manager.AttachIdentity(claim, m_share, context, occurrence);
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                IdentityClaim? claim = Interlocked.Exchange(ref m_claim, null);
                if (claim is not null)
                {
                    m_manager.ReleaseIdentity(claim);
                }
            }

            private readonly EventManager m_manager;
            private readonly EventIdentityShare? m_share;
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
            /// Gets the oldest listed identity.
            /// </summary>
            internal SharedIdentityEntry? Oldest { get; private set; }

            /// <inheritdoc/>
            public void Dispose()
            {
                manager.ReleaseIdentityShare(this);
            }

            /// <summary>
            /// Adds an identity as the newest one.
            /// </summary>
            /// <param name="entry">The entry to add.</param>
            internal void Append(SharedIdentityEntry entry)
            {
                entry.Share = this;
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
            internal void Remove(SharedIdentityEntry entry)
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
                entry.Share = null;
                entry.Previous = null;
                entry.Next = null;
                Count--;
            }

            private SharedIdentityEntry? m_newest;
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

        internal class IdentityEntry(IdentityClaim claim)
        {
            /// <summary>
            /// Gets the claim for <c>IdentityEntry</c>.
            /// </summary>
            public WeakReference<IdentityClaim> Claim { get; } = new(claim);
        }

        /// <summary>
        /// An identity in the share of a source of projected events.
        /// </summary>
        internal sealed class SharedIdentityEntry(IdentityClaim claim) : IdentityEntry(claim)
        {
            /// <summary>
            /// Gets the event ID, which is needed after the claim was collected.
            /// </summary>
            public ByteString EventId { get; } = claim.EventId;

            /// <summary>
            /// Gets or sets the share that lists the identity.
            /// </summary>
            public EventIdentityShare? Share { get; set; }

            /// <summary>
            /// Gets or sets the next older identity of the share.
            /// </summary>
            public SharedIdentityEntry? Previous { get; set; }

            /// <summary>
            /// Gets or sets the next newer identity of the share.
            /// </summary>
            public SharedIdentityEntry? Next { get; set; }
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

        private readonly int m_maxEventIdentities;
        private readonly int m_maxProjectedEventIdentities;
        private readonly Lock m_identityLock = new();
        private readonly Dictionary<ByteString, IdentityEntry> m_eventIdentities = [];
        private readonly HashSet<EventIdentityShare> m_identityShares = [];
        private int m_sharedIdentityCount;
        private ConditionalWeakTable<IFilterTarget, IdentityStamp> m_eventIdentityTargets = new();
        private StatusCode m_identityContinuityStatus = StatusCodes.Good;
        private bool m_identityRequired;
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
