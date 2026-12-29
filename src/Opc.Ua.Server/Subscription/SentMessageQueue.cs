// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Owns a subscription's sent-notification ring together with its sequence-number counter and the optional
    /// <see cref="ISubscriptionRetransmissionStore"/> that mirrors them for cross-replica republish. Keeping this
    /// bookkeeping here lets <see cref="Subscription"/> keep Publish/Acknowledge/Republish focused on orchestration
    /// while delegating the mechanical queue maintenance (sequence assignment, overflow trimming, payload recycling,
    /// retransmission mirroring) to a small, intent-revealing surface.
    /// </summary>
    /// <remarks>
    /// This type is not internally synchronized. The owning <see cref="Subscription"/> serializes every access under
    /// its subscription lock (or, for the restore path, before the subscription is published), exactly as the inlined
    /// state did before the extraction.
    /// </remarks>
    internal sealed class SentMessageQueue
    {
        /// <summary>
        /// Creates an empty queue for a new subscription (next sequence number 1, no sent messages).
        /// </summary>
        /// <param name="subscriptionIdProvider">
        /// Returns the owning subscription's id (read lazily so it is current).
        /// </param>
        /// <param name="maxMessageCount">The maximum number of sent messages retained for republish.</param>
        /// <param name="retransmissionStore">
        /// Optional store that mirrors retransmission state across a <c>RedundantServerSet</c>; <c>null</c> when the
        /// server is not distributed.
        /// </param>
        /// <param name="logger">The logger used to report queue overflow.</param>
        public SentMessageQueue(
            Func<uint> subscriptionIdProvider,
            uint maxMessageCount,
            ISubscriptionRetransmissionStore? retransmissionStore,
            ILogger logger)
            : this(subscriptionIdProvider, maxMessageCount, retransmissionStore, logger, [], 1, 0)
        {
        }

        /// <summary>
        /// Initializes sequence tracking and takes independent copies of restored notification messages.
        /// </summary>
        private SentMessageQueue(
            Func<uint> subscriptionIdProvider,
            uint maxMessageCount,
            ISubscriptionRetransmissionStore? retransmissionStore,
            ILogger logger,
            List<NotificationMessage>? sentMessages,
            uint nextSequenceNumber,
            int lastSentMessage)
        {
            m_subscriptionIdProvider = subscriptionIdProvider
                ?? throw new ArgumentNullException(nameof(subscriptionIdProvider));
            MaxMessageCount = maxMessageCount;
            m_retransmissionStore = retransmissionStore;
            m_logger = logger ?? throw new ArgumentNullException(nameof(logger));
            // Restored state comes from a pluggable store and is validated: a missing list
            // is empty, the sent index stays within the list and sequence number 0 is
            // never used (OPC 10000-4, 5.14.1.1).
            // null entries are dropped; the sent index keeps pointing at the first unsent
            // message, so only the messages in front of it are counted.
            m_sent = [];
            SentMessages = new SentMessageView(m_sent);
            int sentPrefix = 0;
            if (sentMessages != null)
            {
                for (int ii = 0; ii < sentMessages.Count; ii++)
                {
                    if (sentMessages[ii] == null)
                    {
                        continue;
                    }

                    if (ii < lastSentMessage)
                    {
                        sentPrefix++;
                    }
                    m_sent.Add(new NotificationMessageLease(CoreUtils.Clone(sentMessages[ii])!));
                }
            }
            m_sequenceNumber = ValidateNextSequenceNumber(nextSequenceNumber, m_sent);
            m_lastSentMessage = sentPrefix;
        }

        /// <summary>
        /// Creates a queue restored from persisted subscription state.
        /// </summary>
        public static SentMessageQueue CreateRestored(
            Func<uint> subscriptionIdProvider,
            uint maxMessageCount,
            ISubscriptionRetransmissionStore? retransmissionStore,
            ILogger logger,
            List<NotificationMessage>? sentMessages,
            uint nextSequenceNumber,
            int lastSentMessage,
            IReadOnlyDictionary<uint, ArrayOf<int>>? optionalNotificationIndices = null)
        {
            var queue = new SentMessageQueue(
                subscriptionIdProvider,
                maxMessageCount,
                retransmissionStore,
                logger,
                sentMessages,
                nextSequenceNumber,
                lastSentMessage);
            queue.RestoreOptionalIndices(optionalNotificationIndices);
            return queue;
        }

        /// <summary>
        /// Gets the next sequence number that will be assigned (without consuming it).
        /// </summary>
        public uint NextSequenceNumber => m_sequenceNumber;

        /// <summary>
        /// Gets the maximum number of sent messages retained for republish.
        /// </summary>
        public uint MaxMessageCount { get; }

        /// <summary>
        /// Gets the index of the next queued message that has not yet been returned to a publish request.
        /// </summary>
        public int LastSentMessage => m_lastSentMessage;

        /// <summary>
        /// Gets the number of sent messages currently retained.
        /// </summary>
        public int SentCount => m_sent.Count;

        /// <summary>
        /// Gets the retained messages (read while the subscription is quiesced). The messages are
        /// shared with Publish responses that may still be sending them and must not be modified.
        /// </summary>
        public IReadOnlyList<NotificationMessage> SentMessages { get; }

        /// <summary>
        /// Creates a detached snapshot whose payloads survive recycling of the retained messages.
        /// </summary>
        public List<NotificationMessage> CreateSnapshot()
        {
            return m_sent.ConvertAll(lease => CoreUtils.Clone(lease.Message)!);
        }

        /// <summary>
        /// Captures only the optional values still awaiting their first Publish request.
        /// Sequence numbers keep the map aligned across acknowledgements and missing mirror keys.
        /// </summary>
        internal IReadOnlyDictionary<uint, ArrayOf<int>>? CreateOptionalIndicesSnapshot()
        {
            return CreateOptionalIndicesSnapshot(m_lastSentMessage);
        }

        private Dictionary<uint, ArrayOf<int>>? CreateOptionalIndicesSnapshot(int firstUnsent)
        {
            Dictionary<uint, ArrayOf<int>>? snapshot = null;
            for (int ii = firstUnsent; ii < m_sent.Count; ii++)
            {
                NotificationMessageLease lease = m_sent[ii];
                if (lease.OptionalIndices is { Length: > 0 } indices)
                {
                    (snapshot ??= [])[lease.Message.SequenceNumber] = [.. indices];
                }
            }
            return snapshot;
        }

        /// <summary>
        /// Consumes and returns the next sequence number, advancing the counter.
        /// </summary>
        public uint AssignSequenceNumber()
        {
            uint sequenceNumber = m_sequenceNumber;
            Utils.IncrementIdentifier(ref m_sequenceNumber);
            return sequenceNumber;
        }

        /// <summary>
        /// Returns the next already-queued (but not yet published) message, or <c>null</c> when none is queued.
        /// </summary>
        /// <param name="availableSequenceNumbers">Receives the sequence numbers still available for republish.</param>
        /// <param name="hasItemsToPublish">
        /// Whether the subscription still has monitored-item notifications pending.
        /// </param>
        /// <param name="moreNotifications">Set to <c>true</c> when more messages remain to be published.</param>
        /// <remarks>
        /// The returned message is shared with the queue and is never recycled to the pools.
        /// </remarks>
        public NotificationMessage? TryDequeueQueued(
            List<uint> availableSequenceNumbers,
            bool hasItemsToPublish,
            out bool moreNotifications)
        {
            return TryDequeueQueued(
                availableSequenceNumbers,
                hasItemsToPublish,
                out moreNotifications,
                out _);
        }

        /// <summary>
        /// Returns the next already-queued (but not yet published) message, or <c>null</c> when none is queued.
        /// </summary>
        /// <param name="availableSequenceNumbers">Receives the sequence numbers still available for republish.</param>
        /// <param name="hasItemsToPublish">
        /// Whether the subscription still has monitored-item notifications pending.
        /// </param>
        /// <param name="moreNotifications">Set to <c>true</c> when more messages remain to be published.</param>
        /// <param name="lease">
        /// Receives a reference on the returned message that the caller must release once it no
        /// longer reads the message (when the Publish response was sent); <c>null</c> when no
        /// message is returned.
        /// </param>
        /// <param name="budget">The budget of the request selecting this message.</param>
        public NotificationMessage? TryDequeueQueued(
            List<uint> availableSequenceNumbers,
            bool hasItemsToPublish,
            out bool moreNotifications,
            out NotificationMessageLease? lease,
            NotificationBudget budget = default)
        {
            moreNotifications = false;
            lease = null;

            if (m_lastSentMessage < m_sent.Count)
            {
                // return the available sequence numbers.
                for (int ii = 0; ii <= m_lastSentMessage && ii < m_sent.Count; ii++)
                {
                    availableSequenceNumbers.Add(m_sent[ii].Message.SequenceNumber);
                }

                moreNotifications = (m_lastSentMessage < m_sent.Count - 1) || hasItemsToPublish;

                lease = m_sent[m_lastSentMessage];
                if (lease.FitForFirstPublish(budget, availableSequenceNumbers.Count, m_logger) &&
                    m_retransmissionStore != null)
                {
                    StoreRetransmissionState([lease.Message], [lease.Message.SequenceNumber]);
                }
                else if (m_retransmissionStore is ISubscriptionRetransmissionCommitStore commitStore)
                {
                    Commit(commitStore, [], [], m_lastSentMessage + 1);
                }
                m_lastSentMessage++;
                lease.AddReference();
                StoreSendState();
                return lease.Message;
            }

            return null;
        }

        /// <summary>
        /// Adds the sequence numbers available for republish to the supplied list: the retained
        /// messages already returned by a Publish response. Messages still queued for a Publish
        /// response (held while publishing is disabled) are not in the retransmission queue yet
        /// (OPC 10000-4 5.14.1.1); they are delivered by Publish (keep-alive replies, transfer).
        /// </summary>
        public void FillAvailableSequenceNumbers(List<uint> availableSequenceNumbers)
        {
            int sentCount = Math.Min(m_lastSentMessage, m_sent.Count);
            for (int ii = 0; ii < sentCount; ii++)
            {
                availableSequenceNumbers.Add(m_sent[ii].Message.SequenceNumber);
            }
        }

        /// <summary>
        /// Gets the sequence number a keep-alive announces: the first message still queued
        /// for a Publish response, which is sent next, or the next number to be assigned.
        /// </summary>
        public uint KeepAliveSequenceNumber
        {
            get
            {
                uint firstUnsent = GetFirstUnsentSequenceNumber();
                return firstUnsent != 0 ? firstUnsent : m_sequenceNumber;
            }
        }

        /// <summary>
        /// Appends freshly constructed messages to the queue, dropping/trimming as needed to respect the queue limit,
        /// mirrors the retransmission state, and returns the next message to publish.
        /// </summary>
        /// <param name="messages">The messages to enqueue (may be trimmed in place on overflow).</param>
        /// <param name="availableSequenceNumbers">Receives the sequence numbers still available for republish.</param>
        /// <param name="moreNotifications">Set to <c>true</c> when more messages remain to be published.</param>
        /// <param name="discardedMessageCount">
        /// The number of messages discarded before they were acknowledged (for diagnostics): new messages
        /// dropped unsent because the batch exceeds the queue limit plus older messages evicted from the
        /// retransmission queue; <c>0</c> when nothing was discarded.
        /// </param>
        /// <remarks>
        /// The returned message is shared with the queue and is never recycled to the pools.
        /// </remarks>
        public NotificationMessage Enqueue(
            List<NotificationMessage> messages,
            List<uint> availableSequenceNumbers,
            out bool moreNotifications,
            out uint discardedMessageCount)
        {
            return Enqueue(
                messages,
                availableSequenceNumbers,
                out moreNotifications,
                out discardedMessageCount,
                out _);
        }

        /// <summary>
        /// Appends freshly constructed messages to the queue, dropping/trimming as needed to respect the queue limit,
        /// mirrors the retransmission state, and returns the next message to publish.
        /// </summary>
        /// <param name="messages">The messages to enqueue (may be trimmed in place on overflow).</param>
        /// <param name="availableSequenceNumbers">Receives the sequence numbers still available for republish.</param>
        /// <param name="moreNotifications">Set to <c>true</c> when more messages remain to be published.</param>
        /// <param name="discardedMessageCount">
        /// The number of messages discarded before they were acknowledged (for diagnostics).
        /// </param>
        /// <param name="lease">
        /// Receives a reference on the returned message that the caller must release once it no
        /// longer reads the message (when the Publish response was sent).
        /// </param>
        /// <param name="rentedItemArrays">
        /// Optional, aligned with <paramref name="messages"/>: the pooled arrays whose slices
        /// hold the notifications of each
        /// message, returned to the pools with the payload. Trimmed with the messages.
        /// </param>
        /// <param name="budget">The budget of the request selecting the first message.</param>
        public NotificationMessage Enqueue(
            List<NotificationMessage> messages,
            List<uint> availableSequenceNumbers,
            out bool moreNotifications,
            out uint discardedMessageCount,
            out NotificationMessageLease lease,
            List<RentedNotificationArrays>? rentedItemArrays = null,
            NotificationBudget budget = default)
        {
            discardedMessageCount = 0;
            uint effectiveMaxMessageCount = Math.Max(1u, MaxMessageCount);

            // have to drop unsent messages if out of queue space.
            int overflowCount = (int)Math.Max(0, messages.Count - effectiveMaxMessageCount);
            if (overflowCount > 0)
            {
                // Dropped unsent messages were never acknowledged either (Part 5 DiscardedMessageCount).
                discardedMessageCount = (uint)overflowCount;
                m_logger.WARNINGQUEUEOVERFLOWDroppingCountMessagesIncrease(overflowCount, Id, MaxMessageCount);
                // never handed out, so nobody else references them.
                for (int ii = 0; ii < overflowCount; ii++)
                {
                    NotificationMessageLease.RecyclePayload(messages[ii], rentedItemArrays?[ii] ?? default);
                }
                messages.RemoveRange(0, overflowCount);
                rentedItemArrays?.RemoveRange(0, overflowCount);
            }

            ArrayOf<uint> removedSequenceNumbers = m_retransmissionStore == null ? default : [];

            // Only the excess over capacity displaces previously retained messages.
            int evictionCount = (int)Math.Max(
                0,
                (long)m_sent.Count + messages.Count - effectiveMaxMessageCount);
            if (evictionCount > 0)
            {
                discardedMessageCount += (uint)evictionCount;

                if (m_retransmissionStore != null)
                {
                    removedSequenceNumbers = GetSequenceNumbers(m_sent, evictionCount);
                }
                for (int ii = 0; ii < evictionCount; ii++)
                {
                    m_sent[ii].Release();
                }
                m_sent.RemoveRange(0, evictionCount);
            }

            // save new message
            m_lastSentMessage = m_sent.Count;
            for (int ii = 0; ii < messages.Count; ii++)
            {
                m_sent.Add(new NotificationMessageLease(messages[ii], rentedItemArrays?[ii] ?? default));
            }
            // check if there are more notifications to send.
            moreNotifications = messages.Count > 1;

            // return the available sequence numbers.
            for (int ii = 0; ii <= m_lastSentMessage && ii < m_sent.Count; ii++)
            {
                availableSequenceNumbers.Add(m_sent[ii].Message.SequenceNumber);
            }

            lease = m_sent[m_lastSentMessage];
            lease.FitForFirstPublish(budget, availableSequenceNumbers.Count, m_logger);
            StoreRetransmissionState(messages, removedSequenceNumbers);
            m_lastSentMessage++;
            lease.AddReference();
            StoreSendState();
            return lease.Message;
        }

        /// <summary>
        /// Removes an acknowledged message from the queue.
        /// </summary>
        /// <returns><c>true</c> if the message was found and acknowledged; otherwise <c>false</c>.</returns>
        public bool TryAcknowledge(uint sequenceNumber)
        {
            // only a sent message can be acknowledged: a message still queued for Publish is
            // unknown to the client (Bad_SequenceNumberUnknown) and must not be lost.
            int sentCount = Math.Min(m_lastSentMessage, m_sent.Count);
            for (int ii = 0; ii < sentCount; ii++)
            {
                if (m_sent[ii].Message.SequenceNumber == sequenceNumber)
                {
                    if (m_lastSentMessage > ii)
                    {
                        m_lastSentMessage--;
                    }

                    NotificationMessageLease removed = m_sent[ii];
                    m_sent.RemoveAt(ii);

                    // the payload is recycled once the response that carries it was sent,
                    // which may happen after the client acknowledged it.
                    removed.Release();
                    if (m_retransmissionStore is ISubscriptionRetransmissionCommitStore commitStore)
                    {
                        Commit(commitStore, [], [sequenceNumber], m_lastSentMessage);
                    }
                    else
                    {
                        m_retransmissionStore?.AcknowledgeNotification(Id, sequenceNumber);
                        StoreSendState();
                    }
                    return true;
                }
            }

            return m_retiredSequenceNumbers?.Remove(sequenceNumber) == true;
        }

        /// <summary>
        /// Finds a previously sent message for republish, or <c>null</c> when it is no longer
        /// available or was not sent yet (it is then delivered by Publish, so republishing it
        /// would deliver the sequence number twice).
        /// </summary>
        public NotificationMessage? FindForRepublish(uint retransmitSequenceNumber)
        {
            int sentCount = Math.Min(m_lastSentMessage, m_sent.Count);
            for (int ii = 0; ii < sentCount; ii++)
            {
                if (m_sent[ii].Message.SequenceNumber == retransmitSequenceNumber)
                {
                    // Republish is rare; a copy keeps the Republish response independent of
                    // the retained message (ISubscriptionManager.Republish returns a message).
                    return CoreUtils.Clone(m_sent[ii].Message)!;
                }
            }

            return null;
        }

        /// <summary>
        /// Returns the available sequence numbers for retransmission (for example used in Transfer Subscription).
        /// </summary>
        /// <remarks>
        /// Every sent message that was not acknowledged is included, as the original client may
        /// have failed while handling it. Messages not sent yet are delivered by Publish to the
        /// new session and are not offered for republish.
        /// </remarks>
        public ArrayOf<uint> AvailableSequenceNumbersForRetransmission()
        {
            var availableSequenceNumbers = new List<uint>();
            FillAvailableSequenceNumbers(availableSequenceNumbers);
            return availableSequenceNumbers;
        }

        /// <summary>
        /// Restores the retransmission state from the mirror, when one is configured and holds state.
        /// </summary>
        public async ValueTask LoadRetransmissionStateAsync(CancellationToken cancellationToken)
        {
            if (m_retransmissionStore == null)
            {
                return;
            }

            SubscriptionRetransmissionState? state = await m_retransmissionStore
                .LoadRetransmissionStateAsync(Id, cancellationToken)
                .ConfigureAwait(false);
            if (state == null)
            {
                return;
            }

            Clear();
            foreach (NotificationMessage message in state.SentMessages)
            {
                if (message != null)
                {
                    m_sent.Add(new NotificationMessageLease(CoreUtils.Clone(message)!));
                }
            }
            m_sequenceNumber = ValidateNextSequenceNumber(state.NextSequenceNumber, m_sent);

            // Messages queued for a Publish response but not yet returned are still
            // delivered by Publish, not only through Republish (OPC 10000-4, 5.14.1.1).
            // Mirrors that do not track it treat every retained message as sent.
            m_lastSentMessage = m_sent.Count;
            if (state.FirstUnsentSequenceNumber != 0)
            {
                // the first unsent message itself may be missing from the snapshot (its key
                // written after the state): the boundary is the first retained message at or
                // after it, compared by distance below the next sequence number so that a
                // rollover is handled (OPC 10000-4, 7.38).
                uint next = m_sequenceNumber;
                uint boundaryAge = unchecked(next - state.FirstUnsentSequenceNumber);
                int firstUnsent = m_sent.FindIndex(
                    lease => unchecked(next - lease.Message.SequenceNumber) <= boundaryAge);
                if (firstUnsent >= 0)
                {
                    m_lastSentMessage = firstUnsent;
                }
            }
            RestoreOptionalIndices(state.OptionalNotificationIndices);
            m_mirroredFirstUnsentSequenceNumber = GetFirstUnsentSequenceNumber();
        }

        /// <summary>
        /// Applies persisted omission eligibility only after the sent prefix has been resolved.
        /// </summary>
        private void RestoreOptionalIndices(IReadOnlyDictionary<uint, ArrayOf<int>>? snapshot)
        {
            if (snapshot == null)
            {
                return;
            }
            for (int ii = m_lastSentMessage; ii < m_sent.Count; ii++)
            {
                NotificationMessageLease lease = m_sent[ii];
                if (snapshot.TryGetValue(lease.Message.SequenceNumber, out ArrayOf<int> indices) && !indices.IsEmpty)
                {
                    lease.OptionalIndices = indices.Span.ToArray();
                }
            }
        }

        /// <summary>
        /// Returns the sequence number of the oldest retained message that was not yet returned
        /// by a Publish response, or 0 when every retained message was sent.
        /// </summary>
        private uint GetFirstUnsentSequenceNumber()
        {
            return m_lastSentMessage < m_sent.Count
                ? m_sent[m_lastSentMessage].Message.SequenceNumber
                : 0;
        }

        /// <summary>
        /// Mirrors which retained messages are still queued for a Publish response when the
        /// store tracks it and the boundary changed. Invalidation always clears the stored state.
        /// </summary>
        private void StoreSendState(bool clear = false)
        {
            if (m_retransmissionStore is not ISubscriptionRetransmissionSendStateStore sendStateStore)
            {
                return;
            }

            uint firstUnsentSequenceNumber = clear ? 0 : GetFirstUnsentSequenceNumber();
            if (!clear && firstUnsentSequenceNumber == m_mirroredFirstUnsentSequenceNumber)
            {
                return;
            }

            if (sendStateStore is ISubscriptionRetransmissionOmissionStore omissionStore)
            {
                omissionStore.StoreSendState(
                    Id, m_sequenceNumber, firstUnsentSequenceNumber, clear ? null : CreateOptionalIndicesSnapshot());
            }
            else
            {
                sendStateStore.StoreFirstUnsentSequenceNumber(Id, m_sequenceNumber, firstUnsentSequenceNumber);
            }
            m_mirroredFirstUnsentSequenceNumber = firstUnsentSequenceNumber;
        }

        /// <summary>
        /// Releases and clears all sent messages (called when the subscription is disposed). A payload
        /// still being sent is recycled when its response was sent.
        /// </summary>
        public void Clear()
        {
            for (int ii = 0; ii < m_sent.Count; ii++)
            {
                m_sent[ii].Release();
            }
            m_sent.Clear();
            m_lastSentMessage = 0;
        }

        /// <summary>
        /// Retires notifications from a previous authorization epoch locally and in the retransmission mirror.
        /// Outstanding responses retain their own lease references; sequence numbering is not restarted.
        /// </summary>
        public void InvalidateAuthorization()
        {
            uint[] removedSequenceNumbers = new uint[m_sent.Count];
            int sentCount = Math.Min(m_lastSentMessage, m_sent.Count);
            // a later identity change replaces the set, which keeps it bounded by the queue size.
            m_retiredSequenceNumbers = sentCount > 0 ? [] : null;
            for (int ii = 0; ii < m_sent.Count; ii++)
            {
                removedSequenceNumbers[ii] = m_sent[ii].Message.SequenceNumber;
                if (ii < sentCount)
                {
                    // Part 4 5.7.3.1 allows the discontinuity, but the client already received
                    // these, so its acknowledgement of them stays valid.
                    m_retiredSequenceNumbers!.Add(removedSequenceNumbers[ii]);
                }
            }
            if (m_retransmissionStore is ISubscriptionRetransmissionCommitStore commitStore)
            {
                Commit(commitStore, [], removedSequenceNumbers, m_sent.Count);
                Clear();
                return;
            }
            if (m_retransmissionStore is ISubscriptionRetransmissionDeltaStore deltaStore)
            {
                deltaStore.StoreRetransmissionStateDelta(
                    Id, m_sequenceNumber, [], removedSequenceNumbers);
            }
            else
            {
                m_retransmissionStore?.StoreRetransmissionState(Id, m_sequenceNumber, []);
            }
            StoreSendState(clear: true);
            Clear();
        }

        /// <summary>
        /// Persists copied retransmission messages as a delta when supported, otherwise as a complete snapshot.
        /// </summary>
        private void StoreRetransmissionState(
            IList<NotificationMessage> addedMessages,
            ArrayOf<uint> removedSequenceNumbers)
        {
            if (m_retransmissionStore == null)
            {
                return;
            }

            if (m_retransmissionStore is ISubscriptionRetransmissionDeltaStore deltaStore)
            {
                ArrayOf<NotificationMessage> copies = addedMessages.Select(message => CoreUtils.Clone(message)!)
                    .ToArrayOf();
                if (deltaStore is ISubscriptionRetransmissionCommitStore commitStore)
                {
                    // This message is selected but the local send point advances only after
                    // the store accepts the payload and the matching boundary together.
                    Commit(commitStore, copies, removedSequenceNumbers, m_lastSentMessage + 1);
                }
                else
                {
                    deltaStore.StoreRetransmissionStateDelta(Id, m_sequenceNumber, copies, removedSequenceNumbers);
                }
                return;
            }

            m_retransmissionStore.StoreRetransmissionState(Id, m_sequenceNumber, [.. CreateSnapshot()]);
        }

        private void Commit(
            ISubscriptionRetransmissionCommitStore store,
            ArrayOf<NotificationMessage> additions,
            ArrayOf<uint> removals,
            int firstUnsent)
        {
            uint boundary = firstUnsent < m_sent.Count ? m_sent[firstUnsent].Message.SequenceNumber : 0;
            store.CommitRetransmissionState(
                Id, m_sequenceNumber, additions, removals, boundary, CreateOptionalIndicesSnapshot(firstUnsent));
            m_mirroredFirstUnsentSequenceNumber = boundary;
        }

        /// <summary>
        /// Maps the unused sequence number 0 of restored state to the number that follows the
        /// newest retained message, or to 1 when no message is retained.
        /// </summary>
        private static uint ValidateNextSequenceNumber(
            uint nextSequenceNumber,
            List<NotificationMessageLease> sentMessages)
        {
            if (nextSequenceNumber != 0)
            {
                return nextSequenceNumber;
            }

            uint sequenceNumber = sentMessages.Count > 0
                ? sentMessages[sentMessages.Count - 1].Message.SequenceNumber
                : 0;
            Utils.IncrementIdentifier(ref sequenceNumber);
            return sequenceNumber;
        }

        private static ArrayOf<uint> GetSequenceNumbers(List<NotificationMessageLease> messages, int count)
        {
            uint[] sequenceNumbers = new uint[count];
            for (int ii = 0; ii < count; ii++)
            {
                sequenceNumbers[ii] = messages[ii].Message.SequenceNumber;
            }

            return new ArrayOf<uint>(sequenceNumbers);
        }

        private uint Id => m_subscriptionIdProvider();

        private readonly List<NotificationMessageLease> m_sent;
        private readonly Func<uint> m_subscriptionIdProvider;
        private readonly ISubscriptionRetransmissionStore? m_retransmissionStore;
        private readonly ILogger m_logger;
        private uint m_sequenceNumber;
        private int m_lastSentMessage;
        private uint m_mirroredFirstUnsentSequenceNumber;

        /// <summary>
        /// Sequence numbers of messages the client received before the last authorization epoch
        /// retired them; they can still be acknowledged but never republished.
        /// </summary>
        private HashSet<uint>? m_retiredSequenceNumbers;
    }

    /// <summary>
    /// Read-only view of the messages retained by a <see cref="SentMessageQueue"/>.
    /// </summary>
    internal sealed class SentMessageView : IReadOnlyList<NotificationMessage>
    {
        /// <summary>
        /// Creates a message view backed by retained notification-message leases.
        /// </summary>
        /// <param name="leases">The notification-message leases backing the view.</param>
        public SentMessageView(List<NotificationMessageLease> leases)
        {
            m_leases = leases;
        }

        /// <inheritdoc/>
        public NotificationMessage this[int index] => m_leases[index].Message;

        /// <inheritdoc/>
        public int Count => m_leases.Count;

        /// <inheritdoc/>
        public IEnumerator<NotificationMessage> GetEnumerator()
        {
            for (int ii = 0; ii < m_leases.Count; ii++)
            {
                yield return m_leases[ii].Message;
            }
        }

        /// <inheritdoc/>
        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        private readonly List<NotificationMessageLease> m_leases;
    }

    /// <summary>
    /// Source-generated log messages for SentMessageQueue.
    /// </summary>
    internal static partial class SentMessageQueueLog
    {
        /// <summary>
        /// Logs notification-message loss caused by the sent-message queue reaching its configured bound.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="count">The number of affected items.</param>
        /// <param name="subscriptionId">The identifier of the owning subscription.</param>
        /// <param name="maxMessageCount">The configured maximum sent-message queue size.</param>
        [LoggerMessage(EventId = ServerEventIds.SentMessageQueue + 0, Level = LogLevel.Warning,
            Message = "QUEUE OVERFLOW. Dropping {Count} Messages. Increase MaxMessageQueueSize. " +
                "SubId={SubscriptionId}, MaxMessageQueueSize={MaxMessageCount}")]
        public static partial void WARNINGQUEUEOVERFLOWDroppingCountMessagesIncrease(
            this ILogger logger,
            int count,
            uint subscriptionId,
            uint maxMessageCount);

        /// <summary>
        /// A restored eligibility map did not describe its notification message.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SentMessageQueue + 1, Level = LogLevel.Warning,
            Message = "Ignoring invalid optional data change positions for sequence {SequenceNumber}.")]
        public static partial void InvalidOptionalIndices(this ILogger logger, uint sequenceNumber);

        /// <summary>
        /// A sizing error must not prevent first delivery of later messages.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.SentMessageQueue + 2, Level = LogLevel.Warning,
            Message = "Could not size notification {SequenceNumber}; sending the original payload.")]
        public static partial void NotificationSizingFailed(
            this ILogger logger, uint sequenceNumber, Exception exception);
    }
}
