// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Client.Subscriptions
{
    /// <summary>
    /// Processes messages inside a subscription, it is the base class for all
    /// subscription objects but basis to support better testing in isolation.
    /// </summary>
    internal abstract class MessageProcessor : IMessageProcessor, IAsyncDisposable
    {
        /// <summary>
        /// Create subscription
        /// </summary>
        /// <param name="services"></param>
        /// <param name="completion"></param>
        /// <param name="telemetry"></param>
        /// <param name="timeProvider">Optional <see cref="TimeProvider"/>
        /// for elapsed-time and timestamp calculations. Defaults to
        /// <see cref="TimeProvider.System"/> when <c>null</c>.</param>
        /// <param name="delivery">The session's optional notification delivery policy.</param>
        protected MessageProcessor(
            ISubscriptionServiceSetClientMethods services,
            IMessageAckQueue completion,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider = null,
            INotificationDelivery? delivery = null)
        {
            TimeProvider = timeProvider ?? TimeProvider.System;
            Observability = telemetry;
            AvailableInRetransmissionQueue = [];
            Logger = Observability.LoggerFactory.CreateLogger<Subscription>();
            m_services = services;
            m_delivery = delivery is { RequiresMaterializedNotifications: true } ? delivery : null;
            AckQueue = completion;
            m_messages = new SingleReaderPriorityQueue<IncomingMessage>(
                IncomingMessage.Compare);
            m_messageCapacity = new SemaphoreSlim(kIncomingMessageCapacity);
            m_messageWorkerTask = ProcessReceivedMessagesAsync(m_cts.Token);
        }

        /// <inheritdoc/>
        public uint Id
        {
            get => m_id;
            internal set
            {
                m_id = value;
                if (value != 0)
                {
                    // Save non-zero server id for completion
                    m_lastServerId = value;
                }
            }
        }

        /// <inheritdoc/>
        public long MessageGeneration => Volatile.Read(ref m_generation);

        /// <summary>
        /// Number of notification messages detected as missing during
        /// gap-walking of the SequenceNumber on this subscription.
        /// </summary>
        public long MissingMessageCount => Volatile.Read(ref m_missingCount);

        /// <summary>
        /// Number of republish requests issued for this subscription
        /// (counts every attempt regardless of outcome).
        /// </summary>
        public long RepublishMessageCount => Volatile.Read(ref m_republishCount);

        /// <summary>
        /// Observability context
        /// </summary>
        protected ITelemetryContext Observability { get; }

        /// <summary>
        /// Whether the message processor should release pooled notification
        /// payload instances back to their activator pools after the handler
        /// dispatch completes. Reflects the current
        /// <see cref="IMessageAckQueue.PoolNotifications"/> setting on the
        /// subscription manager; toggling the manager-level setting takes
        /// effect on the next dispatch. A materialized message is owned and may
        /// escape through the failure callback, so its payloads are not recycled.
        /// </summary>
        protected bool PoolNotifications => AckQueue.PoolNotifications && m_delivery == null;

        /// <summary>
        /// Whether the processor has opted into complete-message delivery.
        /// </summary>
        protected virtual bool HandlesNotificationMessages => false;

        /// <summary>
        /// Whether the owner has begun shutting down. A derived class that cancels its
        /// callbacks before it disposes the processor reports that here, so no further
        /// message reaches the application in between.
        /// </summary>
        protected virtual bool IsShuttingDown => false;

        protected TimeProvider TimeProvider { get; }

        /// <summary>
        /// Exposes the ack queue / completion sink supplied to the
        /// processor so derived classes can interact with it without
        /// reaching for a private field — used today by the recovery
        /// path to drop stale acknowledgements before recreating a
        /// subscription that the server has invalidated under us.
        /// </summary>
        protected IMessageAckQueue AckQueue { get; }

        /// <summary>
        /// Whether the current asynchronous flow is dispatching one of this
        /// processor's notification callbacks.
        /// </summary>
        protected bool IsDispatchingNotification
        {
            get
            {
                DispatchScope? scope = s_dispatchScope.Value;
                return scope != null &&
                    ReferenceEquals(scope.Processor, this) &&
                    Volatile.Read(ref scope.Active) != 0;
            }
        }

        /// <summary>
        /// Number of received messages that were not admitted because the ingress
        /// queue was full and the publish worker could not wait for room. They were
        /// not acknowledged, so the server keeps them for Republish.
        /// </summary>
        internal long NotAdmittedMessageCount => Interlocked.Read(ref m_notAdmittedCount);

        /// <summary>
        /// The sequence numbers the server last listed as available. Reading returns
        /// a copy. The numbers are kept in a reused array, so a long-lived subscription
        /// does not reference a new array per response: each such write is a dirty card
        /// every following gen0 collection has to walk.
        /// </summary>
        internal IReadOnlyList<uint> AvailableInRetransmissionQueue
        {
            get
            {
                lock (m_availableLock)
                {
                    return m_available.AsSpan(0, m_availableCount).ToArray();
                }
            }
            set
            {
                int count = value?.Count ?? 0;
                lock (m_availableLock)
                {
                    if (m_available.Length < count)
                    {
                        m_available = new uint[Math.Max(count * 2, 16)];
                    }
                    for (int i = 0; i < count; i++)
                    {
                        m_available[i] = value![i];
                    }
                    m_availableCount = count;
                }
            }
        }

        private bool RecoveryPending =>
            RetirementBlocksDelivery || m_retryTransfer != null || Volatile.Read(ref m_transfer) != null;

        private bool RetirementBlocksDelivery =>
            m_retiredSequence != 0 && m_gapTail?.SuspendedSequence != m_retiredSequence;

        /// <summary>
        /// The gap buffer reached its limit in messages or in retained bytes, so the
        /// gap is skipped instead of waiting for its recovery timeout.
        /// </summary>
        private bool IsPendingBufferFull =>
            m_pendingMessages.Count >= kMaxPendingMessages || m_pendingBytes >= kMaxPendingBytes;

        /// <summary>
        /// Buffered data is waiting behind a gap whose reorder grace has not
        /// ended in a recovery attempt yet.
        /// </summary>
        private bool IsReorderGraceRunning => m_pendingMessages.Count != 0 && !m_gapRecoveryAttempted;

        /// <summary>
        /// A gap is open while data is buffered behind it or a keep-alive
        /// proved messages missing that the server can still republish.
        /// </summary>
        private bool HasUnresolvedGap => m_pendingMessages.Count != 0 || m_keepAliveGapEnd != 0;

        /// <inheritdoc/>
        public AcknowledgementScope GetAcknowledgementScope(long generation)
        {
            return generation == MessageGeneration
                ? AcknowledgementScope.GetOrCreate(ref m_acknowledgementScope, this, generation, Id)
                : new AcknowledgementScope(this, generation, Id);
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            if (IsDispatchingNotification)
            {
                throw new InvalidOperationException(
                    "A subscription cannot be disposed from one of its " +
                    "notification callbacks. Schedule disposal after the " +
                    "callback returns.");
            }
            GC.SuppressFinalize(this);
            return DisposeAsync(true);
        }

        /// <inheritdoc/>
        public virtual async ValueTask<bool> OnPublishReceivedAsync(
            NotificationMessage message,
            IReadOnlyList<uint>? availableSequenceNumbers,
            IReadOnlyList<string> stringTable,
            IIngressWaitPolicy? waitPolicy = null)
        {
            CancellationToken shutdownToken = AckQueue.ShutdownToken;
            shutdownToken.ThrowIfCancellationRequested();
            long generation = Volatile.Read(ref m_generation);
            int recoveryEpoch = Volatile.Read(ref m_recoveryEpoch);
            uint[] availableSequenceNumberSnapshot = availableSequenceNumbers is null
                ? []
                : [.. availableSequenceNumbers];
            if (availableSequenceNumbers != null)
            {
                AvailableInRetransmissionQueue = availableSequenceNumberSnapshot;
            }
            OnPublishReceived();
            int size = EstimateRetainedSize(message, availableSequenceNumberSnapshot.Length, stringTable);
            bool waiting = false;
            try
            {
                if (!await m_messageCapacity.WaitAsync(0, m_cts.Token).ConfigureAwait(false))
                {
                    if (waitPolicy != null && !waitPolicy.TryEnterWait())
                    {
                        OnMessageNotAdmitted(message);
                        return false;
                    }
                    waiting = waitPolicy != null;

                    // Link shutdown only while backpressured, not on the normal admission path.
                    using CancellationTokenSource? admission = shutdownToken.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(m_cts.Token, shutdownToken)
                        : null;
                    await m_messageCapacity.WaitAsync(admission?.Token ?? m_cts.Token).ConfigureAwait(false);
                }
                if (!TryReserveQueuedBytes(size))
                {
                    if (!waiting && waitPolicy != null)
                    {
                        if (!waitPolicy.TryEnterWait())
                        {
                            m_messageCapacity.Release();
                            OnMessageNotAdmitted(message);
                            return false;
                        }
                        waiting = true;
                    }
                    try
                    {
                        using CancellationTokenSource? admission = shutdownToken.CanBeCanceled
                            ? CancellationTokenSource.CreateLinkedTokenSource(m_cts.Token, shutdownToken)
                            : null;
                        await ReserveQueuedBytesAsync(size, admission?.Token ?? m_cts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        m_messageCapacity.Release();
                        throw;
                    }
                }
            }
            finally
            {
                if (waiting)
                {
                    waitPolicy!.ExitWait();
                }
            }
            if (!m_messages.TryWrite(new IncomingMessage(message, stringTable,
                availableSequenceNumberSnapshot,
                TimeProvider.GetUtcNow(),
                generation,
                size,
                recoveryEpoch)))
            {
                ReleaseQueuedBytes(size);
                m_messageCapacity.Release();
                ReleaseDeferredBodies(message);
                throw new ChannelClosedException();
            }
            return true;
        }

        /// <summary>
        /// A message is left on the server: it is neither queued nor acknowledged.
        /// The gap it leaves is recovered with Republish once the queue has room.
        /// </summary>
        private void OnMessageNotAdmitted(NotificationMessage message)
        {
            ReleaseDeferredBodies(message);
            if (message.NotificationData.Count != 0)
            {
                Interlocked.Increment(ref m_notAdmittedCount);
                Logger.SubscriptionMessageLeftOnServer(Id, message.SequenceNumber);
            }
        }

        /// <summary>
        /// Estimates the memory a queued message retains. A body kept as bytes, to be
        /// decoded on first use or because its type is unknown, counts with its
        /// encoded length; a decoded body with a fixed amount per notification. The
        /// available sequence numbers and the string table that are queued with the
        /// message count as well: a server can send small messages with maximal lists.
        /// </summary>
        internal static int EstimateRetainedSize(
            NotificationMessage message,
            int availableSequenceNumberCount = 0,
            IReadOnlyList<string>? stringTable = null)
        {
            long size = kMessageOverhead;
            if (availableSequenceNumberCount > 0)
            {
                size += kArrayOverhead + ((long)availableSequenceNumberCount * sizeof(uint));
            }
            if (stringTable != null && stringTable.Count != 0)
            {
                size += kArrayOverhead + ((long)stringTable.Count * IntPtr.Size);
                for (int i = 0; i < stringTable.Count; i++)
                {
                    string? entry = stringTable[i];
                    if (entry != null)
                    {
                        size += kStringOverhead + ((long)entry.Length * sizeof(char));
                    }
                }
            }
            ArrayOf<ExtensionObject> notificationData = message.NotificationData;
            for (int i = 0; i < notificationData.Count; i++)
            {
                ExtensionObject body = notificationData[i];
                int deferred = body.DeferredBodyLength;
                if (deferred >= 0)
                {
                    size += deferred;
                }
                else if (body.TryGetAsBinary(out ByteString binary))
                {
                    // A body of a type the decoder does not know stays encoded.
                    size += binary.Length;
                }
                else if (body.TryGetAsJson(out string? json))
                {
                    size += (long)json.Length * sizeof(char);
                }
                else if (body.TryGetValue(out DataChangeNotification? dataChange))
                {
                    size += (long)dataChange.MonitoredItems.Count * kDecodedNotificationSize;
                }
                else if (body.TryGetValue(out EventNotificationList? events))
                {
                    size += (long)events.Events.Count * kDecodedEventSize;
                }
                else
                {
                    size += kDecodedNotificationSize;
                }
            }
            return (int)Math.Min(size, int.MaxValue);
        }

        /// <summary>
        /// Reserves room for a message in the byte budget of the ingress queue. A
        /// message is always admitted into an empty queue, so a message larger than
        /// the budget cannot block the subscription. A rejected reservation leaves
        /// the count unchanged, so concurrent attempts never see each other's
        /// rejected sizes and miss the release that empties the queue.
        /// </summary>
        private bool TryReserveQueuedBytes(int size)
        {
            long queued = Interlocked.Read(ref m_queuedBytes);
            while (true)
            {
                long reserved = queued + size;
                if (reserved > kMaxQueuedBytes && queued != 0)
                {
                    return false;
                }
                long seen = Interlocked.CompareExchange(ref m_queuedBytes, reserved, queued);
                if (seen == queued)
                {
                    return true;
                }
                queued = seen;
            }
        }

        /// <summary>
        /// Waits until the byte budget of the ingress queue has room for a message.
        /// </summary>
        private async Task ReserveQueuedBytesAsync(int size, CancellationToken ct)
        {
            while (true)
            {
                // Announce the wait before checking again, so a release between the
                // check and the wait signals this waiter.
                Interlocked.Increment(ref m_queuedBytesWaiters);
                try
                {
                    if (TryReserveQueuedBytes(size))
                    {
                        return;
                    }
                    await m_queuedBytesReleased.WaitAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref m_queuedBytesWaiters);
                }
            }
        }

        /// <summary>
        /// Returns the room of a message that left the ingress queue.
        /// </summary>
        private void ReleaseQueuedBytes(int size)
        {
            Interlocked.Add(ref m_queuedBytes, -size);
            if (Volatile.Read(ref m_queuedBytesWaiters) != 0)
            {
                m_queuedBytesReleased.Release();
            }
        }

        /// <summary>
        /// Records a publish receipt before admitting the message for dispatch.
        /// </summary>
        protected virtual void OnPublishReceived()
        {
            LastNotificationTimestamp = TimeProvider.GetTimestamp();
        }

        /// <summary>
        /// Dispose subscription
        /// </summary>
        /// <param name="disposing"></param>
        protected virtual async ValueTask DisposeAsync(bool disposing)
        {
            if (disposing && !Disposed)
            {
                try
                {
                    m_messages.TryComplete();
                    await m_cts.CancelAsync().ConfigureAwait(false);
                    await m_messageWorkerTask.ConfigureAwait(false);
                }
                finally
                {
                    m_messageDispatchGate.Dispose();
                    m_cts.Dispose();
                    m_messageCapacity.Dispose();
                    m_queuedBytesReleased.Dispose();
                    while (m_messages.TryRead(out IncomingMessage queued))
                    {
                        ReleaseDeferredBodies(queued.Message);
                    }
                    m_transfer = null;
                    m_retryTransfer = null;
                    m_messages.Dispose();
                    ClearPendingMessages();
                    Disposed = true;
                }
            }
        }

        /// <summary>
        /// Process status change notification
        /// </summary>
        /// <param name="sequenceNumber"></param>
        /// <param name="publishTime"></param>
        /// <param name="notification"></param>
        /// <param name="publishStateMask"></param>
        /// <param name="stringTable"></param>
        /// <returns></returns>
        protected abstract ValueTask OnStatusChangeNotificationAsync(
            uint sequenceNumber,
            DateTime publishTime,
            StatusChangeNotification notification,
            PublishState publishStateMask,
            IReadOnlyList<string> stringTable);

        /// <summary>
        /// Process keep alive notification
        /// </summary>
        /// <param name="sequenceNumber"></param>
        /// <param name="publishTime"></param>
        /// <param name="publishStateMask"></param>
        /// <returns></returns>
        protected abstract ValueTask OnKeepAliveNotificationAsync(
            uint sequenceNumber,
            DateTime publishTime,
            PublishState publishStateMask);

        /// <summary>
        /// Process data change notification
        /// </summary>
        /// <param name="sequenceNumber"></param>
        /// <param name="publishTime"></param>
        /// <param name="notification"></param>
        /// <param name="publishStateMask"></param>
        /// <param name="stringTable"></param>
        /// <returns></returns>
        protected abstract ValueTask OnDataChangeNotificationAsync(
            uint sequenceNumber,
            DateTime publishTime,
            DataChangeNotification notification,
            PublishState publishStateMask,
            IReadOnlyList<string> stringTable);

        /// <summary>
        /// Process event notification
        /// </summary>
        /// <param name="sequenceNumber"></param>
        /// <param name="publishTime"></param>
        /// <param name="notification"></param>
        /// <param name="publishStateMask"></param>
        /// <param name="stringTable"></param>
        /// <returns></returns>
        protected abstract ValueTask OnEventDataNotificationAsync(
            uint sequenceNumber,
            DateTime publishTime,
            EventNotificationList notification,
            PublishState publishStateMask,
            IReadOnlyList<string> stringTable);

        /// <summary>
        /// Delivers a complete message when <see cref="HandlesNotificationMessages"/> is true.
        /// </summary>
        protected virtual ValueTask OnNotificationMessageAsync(
            NotificationMessage message, PublishState publishStateMask,
            IReadOnlyList<string> stringTable, CancellationToken ct)
        {
            throw new NotSupportedException("Complete-message delivery is not enabled.");
        }

        /// <summary>
        /// On publish state changed
        /// </summary>
        /// <param name="stateMask"></param>
        /// <returns></returns>
        protected virtual void OnPublishStateChanged(PublishState stateMask)
        {
            if ((stateMask & PublishState.Stopped) == PublishState.Stopped)
            {
                Logger.SubscriptionSTOPPED(Id);
            }
            if ((stateMask & PublishState.Recovered) == PublishState.Recovered)
            {
                Logger.SubscriptionRECOVERED(Id);
            }
            if ((stateMask & PublishState.Completed) == PublishState.Completed)
            {
                Logger.SubscriptionCLOSED(Id);
            }
        }

        /// <summary>
        /// Processes all incoming messages and dispatch them.
        /// </summary>
        /// <param name="ct"></param>
        private async Task ProcessReceivedMessagesAsync(CancellationToken ct)
        {
            try
            {
                //
                // This can be optimized to peek when missing sequence number
                // and not in available sequence number als to support batching.
                // TODO This also needs to guard against overruns using some
                // form of semaphore to block the publisher.
                // Unless we get https://github.com/dotnet/runtime/issues/101292
                //
                // At most one read wait is outstanding. A wait that lost the
                // race against the gap timer is reused rather than abandoned,
                // because the queue has a single reader and the wait owns the
                // next wake-up.
                Task<bool>? waitForMessage = null;
                while (true)
                {
                    TransferRecovery? resumed = null;
                    IncomingMessage incoming = default;
                    if (m_gapTail is { } tail && m_unavailableGap == 0 && !RecoveryPending)
                    {
                        resumed = tail;
                        m_gapTail = null;
                        incoming = IncomingMessage.TransferMarker();
                    }
                    if (resumed != null || m_messages.TryRead(out incoming))
                    {
                        TransferRecovery? transfer = incoming.IsTransfer
                            ? resumed ?? Interlocked.Exchange(ref m_transfer, null)
                            : m_retryTransfer is { WaitForActivation: false } retry ? retry : null;
                        if (!incoming.IsTransfer)
                        {
                            // A retry must see this original too, not republish it and then acknowledge it twice.
                            try
                            {
                                await ProcessMessageAsync(incoming, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                ReleaseQueuedBytes(incoming.Size);
                                m_messageCapacity.Release();
                            }
                        }
                        if (transfer != null)
                        {
                            try
                            {
                                await RecoverTransferredMessagesCoreAsync(transfer, ct).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (
                                !ct.IsCancellationRequested && ex is not OutOfMemoryException)
                            {
                                // Match inline transfer recovery: a failed walk does not stop Publish.
                                Logger.SubscriptionFailedToRecoverTransferredMessages(ex, Id);
                            }
                        }
                        if (incoming.IsTransfer)
                        {
                            continue;
                        }
                        // Check the deadline after every response so a steady
                        // backlog of keep-alives or duplicates cannot hold
                        // buffered data past the gap recovery timeout.
                        if (!RecoveryPending &&
                            (IsPendingBufferFull || IsGapDeadlineDue()))
                        {
                            await HandleGapDeadlineAsync(ct).ConfigureAwait(false);
                        }
                        continue;
                    }

                    if (IsGapDeadlineDue())
                    {
                        await HandleGapDeadlineAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    if (RecoveryPending || !HasUnresolvedGap)
                    {
                        // Common path: await the queue's reusable waiter
                        // directly; only the gap race below needs a Task.
                        bool readable = waitForMessage != null
                            ? await waitForMessage.ConfigureAwait(false)
                            : await m_messages.WaitToReadAsync(ct).ConfigureAwait(false);
                        waitForMessage = null;
                        if (!readable)
                        {
                            break;
                        }
                        continue;
                    }

                    waitForMessage ??= m_messages.WaitToReadAsync(ct).AsTask();
                    TimeSpan remaining = (IsReorderGraceRunning ? kReorderGrace : kGapRecoveryTimeout) -
                        TimeProvider.GetElapsedTime(m_gapStartedTimestamp);
                    var gapTimeout = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    using (TimeProvider.CreateTimer(
                        static state =>
                        {
                            ((TaskCompletionSource<bool>)state!).TrySetResult(true);
                        },
                        gapTimeout,
                        remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
                        Timeout.InfiniteTimeSpan))
                    {
                        if (IsGapDeadlineDue())
                        {
                            await HandleGapDeadlineAsync(ct).ConfigureAwait(false);
                            continue;
                        }
                        Task completed = await Task.WhenAny(waitForMessage, gapTimeout.Task)
                            .ConfigureAwait(false);
                        if (completed == gapTimeout.Task)
                        {
                            ct.ThrowIfCancellationRequested();
                            await HandleGapDeadlineAsync(ct).ConfigureAwait(false);
                            continue;
                        }
                    }
                    bool hasMessages = await waitForMessage.ConfigureAwait(false);
                    waitForMessage = null;
                    if (!hasMessages)
                    {
                        await SkipExpiredGapAsync(ct, force: true).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.SubscriptionErrorProcessingMessagesProcessorExiting(
                    ex,
                    Id);

                // Do not call complete here as we do not want the subscription
                // to be removed
                throw;
            }
            await AckQueue.CompleteAsync(this, m_lastServerId, default).ConfigureAwait(false);
            OnPublishStateChanged(PublishState.Completed);
        }

        /// <summary>
        /// Notify the owning manager/queue that the subscription's
        /// state has changed (e.g. it has just been created on the
        /// server). The manager uses this signal to re-evaluate the
        /// publish worker pool.
        /// </summary>
        /// <param name="createdAt">The server time of the CreateSubscription
        /// response, or null if unknown.</param>
        protected void NotifyManagerOfCreation(DateTimeUtc createdAt = default)
        {
            AckQueue.OnSubscriptionCreated(this, Id, createdAt);
            AckQueue.Update();
        }

        /// <summary>
        /// Process message. The logic checks whether any message was missed
        /// and try to republish. Any new messages received that already were
        /// handled are discarded. The message is then dispatched to the appropriate
        /// callbacks that must be overridden by the derived class.
        /// </summary>
        /// <remarks>
        /// Sequence numbers are circular per OPC UA Part 4 §7.30.5 — they
        /// wrap from <see cref="uint.MaxValue"/> to 1 (skipping 0). The
        /// implementation uses unsigned-difference arithmetic to detect
        /// "older vs newer" across a wraparound, and walks the
        /// missing-message range explicitly wrapping past
        /// <see cref="uint.MaxValue"/> to 1.
        /// </remarks>
        /// <param name="incoming"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        private async Task ProcessMessageAsync(IncomingMessage incoming, CancellationToken ct)
        {
            await m_messageDispatchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                BeginRecovery();
                if (AckQueue.ShutdownToken.IsCancellationRequested ||
                    incoming.Generation != Volatile.Read(ref m_generation))
                {
                    ReleaseDeferredBodies(incoming.Message);
                    return;
                }
                await ProcessMessageCoreAsync(incoming, ct).ConfigureAwait(false);
            }
            catch (DeliveryRetiredException)
            {
                // A preceding Republish may have been interrupted before we reached this original.
                ReleaseDeferredBodies(incoming.Message);
            }
            finally
            {
                m_messageDispatchGate.Release();
            }
        }

        private async Task ProcessMessageCoreAsync(
            IncomingMessage incoming, CancellationToken ct)
        {
            uint curSeqNum = incoming.Message.SequenceNumber;
            uint retired = m_retiredSequence;
            if (RetirementBlocksDelivery &&
                m_retryTransfer == null &&
                Volatile.Read(ref m_transfer) == null &&
                m_delivery?.NotificationRecoveryInProgress != true &&
                incoming.AvailableSequenceNumbers.Contains(retired))
            {
                bool recovered = await TryRepublishAsync(retired, retired, ct).ConfigureAwait(false);
                if (!recovered && m_lastRepublishFailure == RepublishFailure.Transient)
                {
                    // The next Publish must resume this sequence's budget, not start another one.
                    m_notDispatched.Remove(retired);
                    m_retryTransfer = new TransferRecovery([retired], MessageGeneration, IsRetry: true);
                }
                else if (recovered || m_lastRepublishFailure != RepublishFailure.None)
                {
                    if (!recovered)
                    {
                        SettleRetiredSequence(retired);
                    }
                    AdvanceRecoveredSequence(retired);
                    if (recovered && retired == curSeqNum && incoming.Message.NotificationData.Count != 0)
                    {
                        // Republish already owns this sequence's acknowledgement.
                        ReleaseDeferredBodies(incoming.Message);
                        return;
                    }
                    await DrainPendingMessagesAsync(ct, advanced: true).ConfigureAwait(false);
                }
            }
            bool isKeepAlive = incoming.Message.NotificationData.Count == 0;
            const uint kBackwardThreshold = 1u << 31;

            if (RecoveryPending && !isKeepAlive)
            {
                BufferUntilRecovery(incoming);
                return;
            }
            if (isKeepAlive)
            {
                // Per OPC UA Part 4 §7.30, a keep-alive NotificationMessage
                // carries the SequenceNumber of the next NotificationMessage
                // to be sent.  Multiple consecutive keep-alives therefore
                // reuse the same SequenceNumber, and the next real data
                // message reuses it too (the slot is consumed only when data
                // is emitted).  Bypass the duplicate-message filter, surface
                // the keep-alive, and DO NOT advance the data-dedup gate
                // (LastDataSequenceNumberProcessed) — otherwise the next real
                // data message would be silently dropped as a duplicate.
                //
                // Because the keep-alive names the next sequence number, a
                // keep-alive more than one ahead of the last data message
                // proves the messages in between were sent but never
                // received (Part 4 §5.14.1.1). Recover them now rather than
                // waiting for the next data message, which on a quiet
                // subscription may never come before the server drops them.
                await RecoverMissingBeforeKeepAliveAsync(
                    curSeqNum,
                    incoming.AvailableSequenceNumbers,
                    ct)
                    .ConfigureAwait(false);
                LastSequenceNumberProcessed = curSeqNum;
                await OnNotificationReceivedAsync(
                    incoming.Message,
                    PublishState.KeepAlive,
                    incoming.StringTable ?? [],
                    ct).ConfigureAwait(false);
                return;
            }

            // Data / event message — apply the dedup / gap-walk logic
            // against the highest-consumed data SequenceNumber.
            uint prevDataSeq = LastDataSequenceNumberProcessed;
            if (prevDataSeq != 0)
            {
                uint delta = unchecked(curSeqNum - prevDataSeq);
                if (delta is 0 or >= kBackwardThreshold)
                {
                    if (curSeqNum == prevDataSeq)
                    {
                        Logger.SubscriptionReceivedDuplicateMessageSequenceNumber(
                            Id,
                            curSeqNum);
                    }
                    else
                    {
                        Logger.SubscriptionReceivedOlderMessageSequenceNumber(
                            Id,
                            curSeqNum,
                            prevDataSeq);
                    }
                    ReleaseDeferredBodies(incoming.Message);
                    bool firstReceipt = m_notDispatched.Remove(curSeqNum);
                    m_retryFailures?.Remove(curSeqNum);
                    firstReceipt |= TryConsumeSkippedSequenceNumber(curSeqNum);
                    if (firstReceipt)
                    {
                        // The gate moved past this message without delivering
                        // it. Admit its acknowledgement lifetime now so a
                        // tracking acknowledgement queue does not drop the
                        // acknowledgement and leave it on the server.
                        AckQueue.TrackAcknowledgement(this, MessageGeneration, curSeqNum);
                    }
                    await QueueAcknowledgementAsync(curSeqNum, ct).ConfigureAwait(false);
                    return;
                }

                uint gap = delta - 1;
                if (gap != 0 && curSeqNum < prevDataSeq)
                {
                    // The skipped range crosses the wrap point. Sequence
                    // numbers roll over from uint.MaxValue straight to 1
                    // (Part 4 §5.14.5.1), so zero is in the arithmetic range
                    // but was never sent and is not a missing message.
                    gap--;
                }
                if (gap != 0)
                {
                    AccountMissingMessages(prevDataSeq, curSeqNum);
                    if (!m_gapRecoveryAttempted)
                    {
                        // The missing message is usually still on its way
                        // through another publish worker. Give it the reorder
                        // grace before asking the server for a copy.
                        BufferDataMessage(incoming);
                        return;
                    }

                    // The grace of this gap is over. Only try consecutive
                    // messages from the Publish response that supplied this
                    // notification. If a sequence is not in this response or
                    // Republish fails, retain the current message and wait
                    // for its original.
                    await RepublishConsecutiveAsync(curSeqNum, incoming.AvailableSequenceNumbers, ct)
                        .ConfigureAwait(false);
                    if (RecoveryPending ||
                        GetNextSequenceNumber(LastDataSequenceNumberProcessed) != curSeqNum)
                    {
                        BufferDataMessage(incoming);
                        return;
                    }
                }
            }
            else
            {
                // First data message after subscription create / recreate /
                // transfer. We don't know what came before, but the
                // server may still hold older retransmissible messages
                // (e.g. on a transferred subscription where the first
                // received SequenceNumber is greater than 1). An older
                // message can also still be on its way through another
                // publish worker, so buffer this one and let the reorder
                // grace decide; RecoverBeforeFirstMessageAsync then walks only
                // the published AvailableInRetransmissionQueue so the
                // cost is bounded by the server's queue size, not the
                // raw gap. Mirrors the V1 fix in PR #3565. What earlier
                // responses advertised counts too, so a response that
                // advertises less cannot end the wait for an older message.
                if (HasOlderSequenceNumber(curSeqNum, incoming.AvailableSequenceNumbers) ||
                    HasOlderSequenceNumber(curSeqNum, m_gapAvailableSequenceNumbers) ||
                    HasOlderSequenceNumber(curSeqNum, m_pendingMessages.Keys))
                {
                    BufferDataMessage(incoming);
                    return;
                }
            }
            await DispatchDataMessageAsync(incoming, ct).ConfigureAwait(false);
            await DrainPendingMessagesAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Republish the messages that directly follow the data gate, up to
        /// <paramref name="curSeqNum"/>, delivering buffered originals on the
        /// way. Stops at the first message that is neither buffered nor
        /// recoverable.
        /// </summary>
        private async ValueTask RepublishConsecutiveAsync(
            uint curSeqNum,
            IReadOnlyList<uint> available,
            CancellationToken ct)
        {
            uint prevDataSeq = LastDataSequenceNumberProcessed;
            uint delta = unchecked(curSeqNum - prevDataSeq);
            var candidates = new HashSet<uint>();
            for (int i = 0; i < available.Count; i++)
            {
                uint seq = available[i];
                uint offset = unchecked(seq - prevDataSeq);
                if (offset != 0 && offset < delta)
                {
                    candidates.Add(seq);
                }
            }
            foreach (uint seq in m_pendingMessages.Keys)
            {
                uint offset = unchecked(seq - prevDataSeq);
                if (offset != 0 && offset < delta)
                {
                    candidates.Add(seq);
                }
            }
            foreach (uint seq in SortAscendingWrapAware(candidates.ToArray()))
            {
                if (RecoveryPending ||
                    seq != GetNextSequenceNumber(LastDataSequenceNumberProcessed))
                {
                    break;
                }
                if (TryTakePending(seq, out IncomingMessage pending))
                {
                    await DispatchDataMessageAsync(pending, ct).ConfigureAwait(false);
                }
                else if (!await TryRepublishGapAsync(seq, curSeqNum, ct).ConfigureAwait(false))
                {
                    break;
                }
                AdvanceRecoveredSequence(seq);
            }
        }

        /// <summary>
        /// Recover what the server still holds before the oldest buffered
        /// message when no data message was delivered yet, and deliver the
        /// buffered messages. A failed republish does not hold back the
        /// messages behind it because nothing delivered precedes them.
        /// </summary>
        private async ValueTask RecoverBeforeFirstMessageAsync(CancellationToken ct)
        {
            uint oldest = GetOldestPendingSequenceNumber();
            uint[] available = GetKnownAvailableSequenceNumbers();
            foreach (uint seq in SortAscendingWrapAware(available))
            {
                if (RecoveryPending)
                {
                    return;
                }
                if (IsNewerSequenceNumber(oldest, seq) &&
                    await TryRepublishAsync(seq, oldest, ct).ConfigureAwait(false))
                {
                    AdvanceRecoveredSequence(seq);
                }
            }
            if (!RecoveryPending && TryTakePending(oldest, out IncomingMessage pending))
            {
                await DispatchDataMessageAsync(pending, ct).ConfigureAwait(false);
            }
            await DrainPendingMessagesAsync(ct, advanced: true).ConfigureAwait(false);
        }

        /// <summary>
        /// The sequence numbers advertised while the gap was open together
        /// with the latest advertised retransmission queue.
        /// </summary>
        private uint[] GetKnownAvailableSequenceNumbers()
        {
            var available = new HashSet<uint>(m_gapAvailableSequenceNumbers);
            IReadOnlyList<uint> latestAvailable = AvailableInRetransmissionQueue;
            for (int i = 0; i < latestAvailable.Count; i++)
            {
                available.Add(latestAvailable[i]);
            }
            return [.. available];
        }

        private static bool HasOlderSequenceNumber(uint sequenceNumber, IEnumerable<uint> others)
        {
            foreach (uint other in others)
            {
                if (IsNewerSequenceNumber(sequenceNumber, other))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Gives up the deferred bodies of a message that was dispatched or never will be:
        /// their buffers go back to the pool. Never for a message that still awaits delivery.
        /// </summary>
        private static void ReleaseDeferredBodies(NotificationMessage message)
        {
            for (int i = 0; i < message.NotificationData.Count; i++)
            {
                message.NotificationData[i].ReleaseDeferredBody();
            }
        }

        /// <summary>
        /// Like <see cref="ReleaseDeferredBodies(NotificationMessage)"/>; with
        /// <paramref name="recycle"/> the arrays of structures the bodies rented while
        /// they were decoded, such as the monitored item notifications, go back to their
        /// pool. Only once the handlers of the message returned.
        /// </summary>
        private static void ReleaseDeferredBodies(NotificationMessage message, bool recycle)
        {
            for (int i = 0; i < message.NotificationData.Count; i++)
            {
                message.NotificationData[i].ReleaseDeferredBody(recycle);
            }
        }

        private void ClearPendingMessages()
        {
            foreach (IncomingMessage pending in m_pendingMessages.Values)
            {
                ReleaseDeferredBodies(pending.Message);
            }
            m_pendingMessages.Clear();
            m_pendingBytes = 0;
        }

        /// <summary>
        /// Removes a buffered message. Called with the dispatch gate held.
        /// </summary>
        private bool TryTakePending(uint sequenceNumber, out IncomingMessage pending)
        {
            if (m_pendingMessages.Remove(sequenceNumber, out pending))
            {
                m_pendingBytes -= pending.Size;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Drops a buffered copy of a message, unless it is the one about to be delivered.
        /// </summary>
        private void RemovePendingMessage(uint sequenceNumber, NotificationMessage? delivered)
        {
            if (TryTakePending(sequenceNumber, out IncomingMessage pending) &&
                !ReferenceEquals(pending.Message, delivered))
            {
                ReleaseDeferredBodies(pending.Message);
            }
        }

        private void BufferDataMessage(IncomingMessage incoming)
        {
            uint sequenceNumber = incoming.Message.SequenceNumber;
            RememberGapAvailability(
                incoming.AvailableSequenceNumbers,
                LastDataSequenceNumberProcessed,
                sequenceNumber);
            if (!m_pendingMessages.TryAdd(sequenceNumber, incoming))
            {
                Logger.SubscriptionReceivedDuplicateMessageSequenceNumber(
                    Id,
                    sequenceNumber);
                ReleaseDeferredBodies(incoming.Message);
                return;
            }
            m_pendingBytes += incoming.Size;
            if (m_pendingMessages.Count == 1 && m_keepAliveGapEnd == 0)
            {
                m_gapStartedTimestamp = TimeProvider.GetTimestamp();
                m_gapRecoveryAttempted = false;
            }
        }

        /// <summary>
        /// Dispatch a notification and advance the processed sequence numbers.
        /// </summary>
        private async ValueTask DispatchDataMessageAsync(
            IncomingMessage incoming,
            CancellationToken ct,
            OriginalRecovery recovery = OriginalRecovery.None,
            Func<uint, ValueTask>? beforeDispatch = null)
        {
            uint sequenceNumber = incoming.Message.SequenceNumber;
            if (beforeDispatch == null)
            {
                LastDataSequenceNumberProcessed = sequenceNumber;
                LastSequenceNumberProcessed = sequenceNumber;
            }
            m_notDispatched.Remove(sequenceNumber);
            RemovePendingMessage(sequenceNumber, incoming.Message);
            if (recovery == OriginalRecovery.None && incoming.RecoveryEpoch != m_recoveryEpoch)
            {
                // The marker can overtake ingress (even a writer waiting for capacity).
                // Transfer has already walked its entire list. Reactivation has no list.
                recovery = m_reactivated ? OriginalRecovery.Reactivated : OriginalRecovery.Unavailable;
            }
            await OnNotificationReceivedAsync(
                incoming.Message,
                incoming.State,
                incoming.StringTable ?? [],
                ct, recovery, beforeDispatch).ConfigureAwait(false);
            if (beforeDispatch != null && !HasRetiredPredecessor(sequenceNumber))
            {
                // Earlier originals may have arrived while this transfer slot was being converted.
                AdvanceRecoveredSequence(sequenceNumber);
            }
        }

        /// <summary>
        /// Dispatch buffered notifications that immediately follow the data gate.
        /// </summary>
        private async ValueTask DrainPendingMessagesAsync(CancellationToken ct, bool advanced = false)
        {
            RemoveStalePendingMessages();
            while (LastDataSequenceNumberProcessed != 0 &&
                !RecoveryPending &&
                (m_gapTail == null ||
                    (m_unavailableGap != 0 &&
                        IsNewerSequenceNumber(m_unavailableGap, LastDataSequenceNumberProcessed))) &&
                TryTakePending(
                    GetNextSequenceNumber(LastDataSequenceNumberProcessed),
                    out IncomingMessage pending))
            {
                await DispatchDataMessageAsync(pending, ct).ConfigureAwait(false);
                advanced = true;
            }
            UpdateGapTimer(advanced);
        }

        /// <summary>
        /// Run the gap deadlines that are due. The reorder grace runs first,
        /// so a message that became recoverable is not skipped.
        /// </summary>
        private async Task HandleGapDeadlineAsync(CancellationToken ct)
        {
            if (RecoveryPending || (m_gapTail != null && m_unavailableGap == 0))
            {
                return;
            }
            if (IsReorderGraceExpired())
            {
                await RecoverAfterReorderGraceAsync(ct).ConfigureAwait(false);
            }
            if (!RecoveryPending && (IsPendingBufferFull || IsGapRecoveryExpired()))
            {
                await SkipExpiredGapAsync(ct).ConfigureAwait(false);

                // A skip delivers the oldest buffered message and those that follow
                // it. Buffered messages behind further holes can keep the buffer at
                // its limit, so skip on before the next message is admitted.
                int pending = m_pendingMessages.Count;
                while (IsPendingBufferFull && HasUnresolvedGap && m_gapTail == null)
                {
                    await SkipExpiredGapAsync(ct).ConfigureAwait(false);
                    int remaining = m_pendingMessages.Count;
                    if (remaining >= pending)
                    {
                        break;
                    }
                    pending = remaining;
                }
            }
        }

        /// <summary>
        /// The missing message did not arrive within the reorder grace, so
        /// it is treated as lost and recovered from the server.
        /// </summary>
        private async Task RecoverAfterReorderGraceAsync(CancellationToken ct)
        {
            await m_messageDispatchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                BeginRecovery();
                CancellationToken shutdownToken = AckQueue.ShutdownToken;
                if (shutdownToken.IsCancellationRequested)
                {
                    ClearPendingMessages();
                    m_gapAvailableSequenceNumbers.Clear();
                    m_gapStartedTimestamp = 0;
                    m_gapRecoveryAttempted = false;
                    m_keepAliveGapEnd = 0;
                    shutdownToken.ThrowIfCancellationRequested();
                }

                RemoveStalePendingMessages();
                if (!IsReorderGraceExpired())
                {
                    return;
                }
                m_gapRecoveryAttempted = true;
                uint previous = LastDataSequenceNumberProcessed;
                if (previous == 0)
                {
                    await RecoverBeforeFirstMessageAsync(ct).ConfigureAwait(false);
                    return;
                }
                uint oldest = GetOldestPendingSequenceNumber();
                await RepublishConsecutiveAsync(oldest, GetKnownAvailableSequenceNumbers(), ct)
                    .ConfigureAwait(false);
                await DrainPendingMessagesAsync(
                    ct, advanced: LastDataSequenceNumberProcessed != previous).ConfigureAwait(false);
            }
            catch (DeliveryRetiredException)
            {
                // Reset cleared this generation's gap state while conversion was in progress.
            }
            finally
            {
                m_messageDispatchGate.Release();
            }
        }

        private async Task SkipExpiredGapAsync(CancellationToken ct, bool force = false)
        {
            await m_messageDispatchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                BeginRecovery();
                CancellationToken shutdownToken = AckQueue.ShutdownToken;
                if (shutdownToken.IsCancellationRequested)
                {
                    ClearPendingMessages();
                    m_gapAvailableSequenceNumbers.Clear();
                    m_gapStartedTimestamp = 0;
                    m_gapRecoveryAttempted = false;
                    m_keepAliveGapEnd = 0;
                    shutdownToken.ThrowIfCancellationRequested();
                }

                RemoveStalePendingMessages();
                if (!HasUnresolvedGap ||
                    (!force && !IsPendingBufferFull && !IsGapRecoveryExpired()))
                {
                    return;
                }

                if (LastDataSequenceNumberProcessed == 0)
                {
                    // Capacity or completion ended the grace of a first
                    // message. There is no gate to skip from.
                    m_gapRecoveryAttempted = true;
                    await RecoverBeforeFirstMessageAsync(ct).ConfigureAwait(false);
                    return;
                }

                // Ordered conversion gives each hole its own deadline. Ordinary dispatch
                // retains its existing keep-alive high-water mark.
                uint gapEnd = m_keepAliveGapEnd;
                if (m_pendingMessages.Count != 0)
                {
                    uint firstPending = GetOldestPendingSequenceNumber();
                    if (m_delivery != null || gapEnd == 0 || IsNewerSequenceNumber(firstPending, gapEnd))
                    {
                        gapEnd = firstPending;
                    }
                }
                uint firstMissing = GetNextSequenceNumber(LastDataSequenceNumberProcessed);
                if (m_gapTail != null && m_unavailableGap != 0)
                {
                    // Only expire the blocking gap. The retained walk owns all its successors,
                    // including buffered originals, and must run before any later data is released.
                    gapEnd = GetNextSequenceNumber(m_unavailableGap);
                }
                Logger.SubscriptionGapRecoveryTimedOut(
                    Id,
                    firstMissing,
                    gapEnd);
                await RecoverAvailableBeforeAsync(gapEnd, ct).ConfigureAwait(false);
                await DrainPendingMessagesAsync(ct).ConfigureAwait(false);

                // A hole left behind the skipped range is a new gap and gets
                // its own recovery window.
                UpdateGapTimer(advanced: true);
            }
            catch (DeliveryRetiredException)
            {
                // Do not advance the replacement generation's cursors.
            }
            finally
            {
                m_messageDispatchGate.Release();
            }
        }

        /// <summary>
        /// Move the data gate up to the message before
        /// <paramref name="gapEnd"/>. Buffered originals are delivered and
        /// messages the server still lists as available are republished in
        /// order; the holes between them are skipped and remembered so a
        /// late original is still acknowledged.
        /// </summary>
        private async ValueTask RecoverAvailableBeforeAsync(
            uint gapEnd,
            CancellationToken ct)
        {
            uint lastData = LastDataSequenceNumberProcessed;
            uint span = unchecked(gapEnd - lastData);
            uint[] available = GetKnownAvailableSequenceNumbers();
            var candidates = new HashSet<uint>();
            for (int i = 0; i < available.Length; i++)
            {
                uint offset = unchecked(available[i] - lastData);
                if (offset != 0 && offset < span)
                {
                    candidates.Add(available[i]);
                }
            }
            foreach (uint seq in m_pendingMessages.Keys)
            {
                uint offset = unchecked(seq - lastData);
                if (offset != 0 && offset < span)
                {
                    candidates.Add(seq);
                }
            }
            foreach (uint seq in SortAscendingWrapAware(candidates.ToArray()))
            {
                if (RecoveryPending)
                {
                    return;
                }
                uint next = GetNextSequenceNumber(LastDataSequenceNumberProcessed);
                if (seq != next)
                {
                    RecordSkippedSequenceNumbers(next, seq);
                }
                if (TryTakePending(seq, out IncomingMessage pending))
                {
                    await DispatchDataMessageAsync(pending, ct).ConfigureAwait(false);
                    continue;
                }
                if (!await TryRepublishAsync(seq, gapEnd, ct)
                    .ConfigureAwait(false))
                {
                    if (RecoveryPending)
                    {
                        return;
                    }
                    RecordSkippedSequenceNumbers(seq, GetNextSequenceNumber(seq));
                }
                LastDataSequenceNumberProcessed = seq;
            }
            if (RecoveryPending)
            {
                return;
            }
            uint firstSkipped = GetNextSequenceNumber(LastDataSequenceNumberProcessed);
            if (firstSkipped != gapEnd)
            {
                RecordSkippedSequenceNumbers(firstSkipped, gapEnd);
            }
            LastDataSequenceNumberProcessed = gapEnd == 1
                ? uint.MaxValue
                : gapEnd - 1;
        }

        /// <summary>
        /// Get the oldest pending sequence number relative to the data gate.
        /// </summary>
        private uint GetOldestPendingSequenceNumber()
        {
            if (LastDataSequenceNumberProcessed == 0)
            {
                return SortAscendingWrapAware(m_pendingMessages.Keys.ToArray())[0];
            }
            uint oldest = 0;
            uint oldestOffset = uint.MaxValue;
            foreach (uint sequenceNumber in m_pendingMessages.Keys)
            {
                uint offset = unchecked(sequenceNumber - LastDataSequenceNumberProcessed);
                if (offset < oldestOffset)
                {
                    oldest = sequenceNumber;
                    oldestOffset = offset;
                }
            }
            return oldest;
        }

        private bool IsReorderGraceExpired()
        {
            return IsReorderGraceRunning &&
                TimeProvider.GetElapsedTime(m_gapStartedTimestamp) >= kReorderGrace;
        }

        private bool IsGapDeadlineDue()
        {
            return !RecoveryPending && (IsReorderGraceExpired() || IsGapRecoveryExpired());
        }

        private bool IsGapRecoveryExpired()
        {
            return HasUnresolvedGap &&
                TimeProvider.GetElapsedTime(m_gapStartedTimestamp) >= kGapRecoveryTimeout;
        }

        /// <summary>
        /// Close a keep-alive gap the data gate has reached and keep the gap
        /// timer running only while a gap is open. A gap that just started,
        /// or that moved because the gate <paramref name="advanced"/>, gets
        /// a fresh recovery window.
        /// </summary>
        private void UpdateGapTimer(bool advanced)
        {
            if (m_unavailableGap != 0 && !IsNewerSequenceNumber(m_unavailableGap, LastDataSequenceNumberProcessed))
            {
                m_unavailableGap = 0;
            }
            if (m_gapAvailableSequenceNumbers.Count != 0)
            {
                m_gapAvailableSequenceNumbers.RemoveWhere(
                    sequenceNumber => !IsNewerSequenceNumber(sequenceNumber, LastDataSequenceNumberProcessed));
            }
            if (m_keepAliveGapEnd != 0 &&
                (LastDataSequenceNumberProcessed == 0 ||
                    !IsNewerSequenceNumber(
                        m_keepAliveGapEnd,
                        GetNextSequenceNumber(LastDataSequenceNumberProcessed))))
            {
                m_keepAliveGapEnd = 0;
            }
            if (!HasUnresolvedGap)
            {
                m_gapStartedTimestamp = 0;
                m_gapRecoveryAttempted = false;
                m_gapAvailableSequenceNumbers.Clear();
            }
            else if (advanced || m_gapStartedTimestamp == 0)
            {
                m_gapStartedTimestamp = TimeProvider.GetTimestamp();
                m_gapRecoveryAttempted = false;
            }
        }

        /// <summary>
        /// Drop buffered copies the data gate has already passed. A message
        /// can be buffered and then delivered by another route (a newer
        /// copy, Republish or transfer recovery); the stale copy must not be
        /// delivered again when the gap timeout skips ahead.
        /// </summary>
        private void RemoveStalePendingMessages()
        {
            uint lastData = LastDataSequenceNumberProcessed;
            if (lastData == 0 || m_pendingMessages.Count == 0)
            {
                return;
            }
            List<uint>? stale = null;
            foreach (uint sequenceNumber in m_pendingMessages.Keys)
            {
                if (!IsNewerSequenceNumber(sequenceNumber, lastData))
                {
                    (stale ??= []).Add(sequenceNumber);
                }
            }
            if (stale == null)
            {
                return;
            }
            foreach (uint sequenceNumber in stale)
            {
                RemovePendingMessage(sequenceNumber, null);
            }
            UpdateGapTimer(advanced: false);
        }

        /// <summary>
        /// Retain available sequence numbers in the range of an open gap.
        /// </summary>
        private void RememberGapAvailability(
            IReadOnlyList<uint> availableSequenceNumbers,
            uint previousSequenceNumber,
            uint endSequenceNumber)
        {
            uint span = unchecked(endSequenceNumber - previousSequenceNumber);
            for (int i = 0; i < availableSequenceNumbers.Count; i++)
            {
                if (m_gapAvailableSequenceNumbers.Count >= kMaxGapAvailableSequenceNumbers)
                {
                    // Recovery republishes in sequence order, so the numbers seen
                    // first are the ones it needs first. The latest response's
                    // availability is still consulted when the gap times out.
                    return;
                }

                uint sequenceNumber = availableSequenceNumbers[i];
                uint offset = unchecked(sequenceNumber - previousSequenceNumber);
                if (previousSequenceNumber == 0
                    ? IsNewerSequenceNumber(endSequenceNumber, sequenceNumber)
                    : offset != 0 && offset < span)
                {
                    m_gapAvailableSequenceNumbers.Add(sequenceNumber);
                }
            }
        }

        /// <summary>
        /// Count the messages missing between <paramref name="previous"/> and
        /// <paramref name="next"/> exactly once, even when buffering or a
        /// keep-alive already counted part of the range.
        /// </summary>
        /// <param name="previous">The last data message processed.</param>
        /// <param name="next">The upper bound of the range.</param>
        /// <param name="nextReceived"><c>true</c> if <paramref name="next"/>
        /// is a received data message. A keep-alive only names the next
        /// sequence number; it does not consume it, so that message can
        /// still go missing and must be counted later.</param>
        private void AccountMissingMessages(uint previous, uint next, bool nextReceived = true)
        {
            uint start = previous;
            if (m_missingAccountedThrough != 0 &&
                IsNewerSequenceNumber(m_missingAccountedThrough, start))
            {
                start = m_missingAccountedThrough;
            }
            if (!IsNewerSequenceNumber(next, start))
            {
                return;
            }
            uint gap = unchecked(next - start) - 1;
            if (gap != 0 && next < start)
            {
                // Zero is skipped at the wrap point (Part 4 §5.14.5.1).
                gap--;
            }
            if (gap != 0)
            {
                Interlocked.Add(ref m_missingCount, gap);
            }
            m_missingAccountedThrough = nextReceived
                ? next
                : next == 1 ? uint.MaxValue : next - 1;
        }

        private void SettleRetiredSequence(uint sequenceNumber)
        {
            m_notDispatched.Remove(sequenceNumber);
            m_retryFailures?.Remove(sequenceNumber);
            // A gap timeout may have recorded this sequence as replayable before the transfer.
            _ = TryConsumeSkippedSequenceNumber(sequenceNumber);
            RecordSkippedSequenceNumbers(sequenceNumber, GetNextSequenceNumber(sequenceNumber), terminal: true);
            if (m_retiredSequence == sequenceNumber)
            {
                m_retiredSequence = 0;
            }
        }

        /// <summary>
        /// Remember the sequence numbers the gap timeout moved the data gate
        /// past without delivering them. Their acknowledgement lifetime was
        /// never admitted, so a late original must be tracked before it is
        /// acknowledged.
        /// </summary>
        private void RecordSkippedSequenceNumbers(uint firstMissing, uint firstPending, bool terminal = false)
        {
            if (terminal)
            {
                m_terminalSkips ??= new bool[kMaxSkippedSequenceNumbers];
            }
            uint sequenceNumber = firstMissing;
            for (int i = 0; i < kMaxSkippedSequenceNumbers && sequenceNumber != firstPending; i++)
            {
                m_skippedSequenceNumbers[m_skippedSequenceNumberIndex] = sequenceNumber;
                if (m_terminalSkips != null)
                {
                    m_terminalSkips[m_skippedSequenceNumberIndex] = terminal;
                }
                m_skippedSequenceNumberIndex =
                    (m_skippedSequenceNumberIndex + 1) % kMaxSkippedSequenceNumbers;
                sequenceNumber = GetNextSequenceNumber(sequenceNumber);
            }
        }

        private bool TryConsumeSkippedSequenceNumber(uint sequenceNumber)
        {
            if (sequenceNumber == 0)
            {
                return false;
            }
            for (int i = 0; i < m_skippedSequenceNumbers.Length; i++)
            {
                if (m_skippedSequenceNumbers[i] == sequenceNumber)
                {
                    m_skippedSequenceNumbers[i] = 0;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Only gap skips remain eligible for retransmission. Exhausted retries can still be acknowledged.
        /// </summary>
        private bool WasSkipped(uint sequenceNumber, bool terminal)
        {
            if (sequenceNumber == 0)
            {
                return false;
            }
            for (int i = 0; i < m_skippedSequenceNumbers.Length; i++)
            {
                if (m_skippedSequenceNumbers[i] == sequenceNumber)
                {
                    return (m_terminalSkips?[i] == true) == terminal;
                }
            }
            return false;
        }

        private static uint GetNextSequenceNumber(uint sequenceNumber)
        {
            return sequenceNumber == uint.MaxValue ? 1 : sequenceNumber + 1;
        }

        /// <summary>
        /// Queue an acknowledgement for a processed notification.
        /// </summary>
        private ValueTask QueueAcknowledgementAsync(
            uint sequenceNumber,
            CancellationToken ct)
        {
            return AckQueue.QueueAsync(
                this,
                MessageGeneration,
                new SubscriptionAcknowledgement
                {
                    SequenceNumber = sequenceNumber,
                    SubscriptionId = Id
                },
                ct);
        }

        /// <summary>
        /// Republish the data messages a keep-alive proves are missing. The
        /// keep-alive carries the sequence number of the next message to be
        /// sent, so every sequence number between the last processed data
        /// message and the keep-alive was sent and is missing.
        /// </summary>
        /// <param name="keepAliveSeqNum">The sequence number of the
        /// keep-alive.</param>
        /// <param name="availableSequenceNumbers">The availability snapshot
        /// from the Publish response containing this keep-alive.</param>
        /// <param name="ct">Cancellation token.</param>
        private async ValueTask RecoverMissingBeforeKeepAliveAsync(
            uint keepAliveSeqNum,
            IReadOnlyList<uint> availableSequenceNumbers,
            CancellationToken ct)
        {
            const uint kBackwardThreshold = 1u << 31;
            uint prevDataSeq = LastDataSequenceNumberProcessed;
            if (prevDataSeq == 0)
            {
                // Nothing to compare against yet (first message after create).
                return;
            }
            uint delta = unchecked(keepAliveSeqNum - prevDataSeq);
            if (delta is 0 or 1 or >= kBackwardThreshold)
            {
                // No gap, or a stale keep-alive.
                return;
            }
            uint gap = delta - 1;
            if (keepAliveSeqNum < prevDataSeq)
            {
                // Zero is skipped at the wrap point (Part 4 §5.14.5.1).
                gap--;
            }
            if (gap == 0)
            {
                return;
            }
            IReadOnlyList<uint> available = availableSequenceNumbers;
            var candidates = new HashSet<uint>();
            for (int i = 0; i < available.Count; i++)
            {
                uint seq = available[i];
                uint offset = unchecked(seq - prevDataSeq);
                if (offset != 0 && offset < delta)
                {
                    candidates.Add(seq);
                }
            }
            foreach (uint seq in m_pendingMessages.Keys)
            {
                uint offset = unchecked(seq - prevDataSeq);
                if (offset != 0 && offset < delta)
                {
                    candidates.Add(seq);
                }
            }
            RememberGapAvailability(
                availableSequenceNumbers,
                prevDataSeq,
                keepAliveSeqNum);
            if (candidates.Count == 0)
            {
                // Nothing the server holds can be recovered now. Leave the
                // data gate where it is: a missing message may still be in
                // flight on another publish worker, and advancing the gate
                // would discard it as a duplicate when it arrives. The next
                // data message accounts for the gap.
                await DrainPendingMessagesAsync(ct).ConfigureAwait(false);
                return;
            }
            AccountMissingMessages(prevDataSeq, keepAliveSeqNum, nextReceived: false);

            // Recover strictly in sequence order and advance the data gate
            // only over what was actually delivered. Stop at the first hole:
            // a missing message may still arrive on another publish worker,
            // and the gap timeout skips it if it never does.
            uint[] ordered = SortAscendingWrapAware(candidates.ToArray());
            foreach (uint seq in ordered)
            {
                if (RecoveryPending ||
                    seq != GetNextSequenceNumber(LastDataSequenceNumberProcessed))
                {
                    break;
                }
                if (TryTakePending(seq, out IncomingMessage pending))
                {
                    await DispatchDataMessageAsync(pending, ct).ConfigureAwait(false);
                    continue;
                }
                if (!await TryRepublishGapAsync(
                    seq,
                    keepAliveSeqNum,
                    ct)
                    .ConfigureAwait(false))
                {
                    break;
                }
                LastDataSequenceNumberProcessed = seq;
            }

            // The walk stopped in front of messages the server can still
            // republish. Without buffered data nothing else would expire
            // this gap, so track it until the gap timeout skips the hole.
            if (IsNewerSequenceNumber(ordered[ordered.Length - 1], LastDataSequenceNumberProcessed) &&
                (m_keepAliveGapEnd == 0 ||
                    IsNewerSequenceNumber(keepAliveSeqNum, m_keepAliveGapEnd)))
            {
                m_keepAliveGapEnd = keepAliveSeqNum;
            }

            UpdateGapTimer(advanced: LastDataSequenceNumberProcessed != prevDataSeq);
            await DrainPendingMessagesAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Retires the current server-side generation while message delivery is
        /// quiesced, resets generation-specific cursors, and initializes the
        /// replacement before queued messages can resume.
        /// </summary>
        /// <param name="retireAsync">Retires the current generation.</param>
        /// <param name="initializeAsync">Initializes the replacement generation.</param>
        /// <param name="ct">Cancellation token.</param>
        protected async ValueTask ResetMessageGenerationAsync(
            Func<CancellationToken, ValueTask> retireAsync,
            Func<CancellationToken, ValueTask> initializeAsync,
            CancellationToken ct)
        {
            if (!m_messageDispatchGate.Wait(0, CancellationToken.None))
            {
                // A notification callback is running. Callers hold the
                // owner's state lock here, so give the owner a chance to
                // release anything that callback may be awaiting which in
                // turn needs that lock - otherwise neither side progresses.
                OnDispatchGateContended();
                try
                {
                    await m_messageDispatchGate.WaitAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    // The reset gave up before it got the gate. Withdraw the
                    // release request so later callbacks are not treated as
                    // blocking a reset that no longer waits.
                    OnDispatchGateWaitAbandoned();
                    throw;
                }
            }
            try
            {
                OnDispatchGateAcquired();
                await retireAsync(ct).ConfigureAwait(false);
                Interlocked.Increment(ref m_generation);
                if (m_cancelDelivery != null)
                {
                    await m_cancelDelivery().ConfigureAwait(false);
                }
                LastSequenceNumberProcessed = 0;
                LastDataSequenceNumberProcessed = 0;
                LastNotificationTimestamp = 0;
                AvailableInRetransmissionQueue = [];
                ClearPendingMessages();
                m_gapStartedTimestamp = 0;
                m_gapRecoveryAttempted = false;
                m_keepAliveGapEnd = 0;
                m_gapAvailableSequenceNumbers.Clear();
                m_missingAccountedThrough = 0;
                Array.Clear(m_skippedSequenceNumbers, 0, m_skippedSequenceNumbers.Length);
                m_skippedSequenceNumberIndex = 0;
                m_notDispatched.Clear();
                m_retiredSequence = 0;
                m_unavailableGap = 0;
                m_gapTail = null;
                m_retryFailures?.Clear();
                m_retryTransfer = null;
                await initializeAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                m_messageDispatchGate.Release();
            }
        }

        /// <summary>
        /// Called by <see cref="ResetMessageGenerationAsync"/> when it has to
        /// wait for a notification callback to return before it can retire
        /// the current generation.
        /// </summary>
        protected virtual void OnDispatchGateContended()
        {
        }

        /// <summary>
        /// Called by <see cref="ResetMessageGenerationAsync"/> once it holds
        /// the dispatch gate, i.e. while no notification callback runs.
        /// </summary>
        protected virtual void OnDispatchGateAcquired()
        {
        }

        /// <summary>
        /// Called by <see cref="ResetMessageGenerationAsync"/> when its wait
        /// for the dispatch gate, announced through
        /// <see cref="OnDispatchGateContended"/>, ends without acquiring the
        /// gate (for example because it was cancelled).
        /// </summary>
        protected virtual void OnDispatchGateWaitAbandoned()
        {
        }

        /// <summary>
        /// Recover the notification messages the server still holds in its
        /// retransmission queue after a subscription was transferred to this
        /// session.
        /// </summary>
        /// <remarks>
        /// The gap-walking republish in <see cref="ProcessMessageCoreAsync"/>
        /// only runs when a data message arrives, so a subscription that stays
        /// quiet after the transfer - or that only emits keep-alives - would
        /// never recover the messages the previous session left behind. Those
        /// sequence numbers are known to be available the moment
        /// <c>TransferSubscriptions</c> returns, so republish them right away.
        /// The messages are recovered in ascending sequence order (wrap-aware
        /// per Part 4 §7.30.5) and the dedup gate is advanced past them so the
        /// first publish that follows is not mistaken for a gap.
        /// </remarks>
        /// <param name="availableSequenceNumbers">The sequence numbers the
        /// server reported as available in its retransmission queue.</param>
        /// <param name="ct">Cancellation token.</param>
        protected async ValueTask RecoverTransferredMessagesAsync(
            IReadOnlyList<uint> availableSequenceNumbers,
            CancellationToken ct)
        {
            if (availableSequenceNumbers.Count == 0 && m_delivery == null)
            {
                return;
            }
            if (m_delivery != null)
            {
                // Transfer may own the session's recovery writer. Let the partition's sole
                // reader perform the walk after transfer returns, ahead of new Publish data.
                // One reserved wake-up and the latest availability snapshot suffice even
                // when a second recovery happens while discovery is still pending.
                ct.ThrowIfCancellationRequested();
                var transfer = new TransferRecovery([.. availableSequenceNumbers], MessageGeneration)
                {
                    IsTransferSnapshot = true
                };
                if (Interlocked.Exchange(ref m_transfer, transfer) == null &&
                    !m_messages.TryWrite(IncomingMessage.TransferMarker()))
                {
                    Interlocked.Exchange(ref m_transfer, null);
                    throw new ChannelClosedException();
                }
                return;
            }
            await RecoverTransferredMessagesCoreAsync(
                new TransferRecovery(availableSequenceNumbers, MessageGeneration), ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Order sequence numbers from oldest to newest, tolerating the
        /// wraparound from <see cref="uint.MaxValue"/> to 1.
        /// </summary>
        /// <param name="sequenceNumbers">The unordered set of sequence numbers
        /// the server reported as available in its retransmission queue.</param>
        private static uint[] SortAscendingWrapAware(IReadOnlyList<uint> sequenceNumbers)
        {
            if (sequenceNumbers.Count == 0)
            {
                return [];
            }
            const uint kBackwardThreshold = 1u << 31;

            // A retransmission queue always spans far less than half of the
            // sequence-number space. Keep the oldest candidate, replacing it
            // whenever the candidate is forward from the next entry.
            uint anchor = sequenceNumbers[0];
            for (int i = 1; i < sequenceNumbers.Count; i++)
            {
                if (unchecked(anchor - sequenceNumbers[i]) < kBackwardThreshold)
                {
                    anchor = sequenceNumbers[i];
                }
            }
            uint[] ordered = [.. sequenceNumbers];
            uint[] keys = new uint[ordered.Length];
            for (int i = 0; i < ordered.Length; i++)
            {
                keys[i] = unchecked(ordered[i] - anchor);
            }
            Array.Sort(keys, ordered);
            return ordered;
        }

        private static bool IsNewerSequenceNumber(uint sequenceNumber, uint currentSequenceNumber)
        {
            const uint kBackwardThreshold = 1u << 31;

            return currentSequenceNumber == 0 ||
                unchecked(sequenceNumber - currentSequenceNumber) is not 0 and < kBackwardThreshold;
        }

        /// <summary>
        /// Starts the Republish budget of a recovery. Called once the dispatch gate
        /// is held, so each hold of the gate sends a bounded number of requests.
        /// </summary>
        private void BeginRecovery()
        {
            m_recoveryRepublishCount = 0;
            m_recoveryRepublishFailures = 0;
            m_recoveryNotDispatchedPruned = false;
        }

        /// <summary>
        /// Keeps an ordinary gap on its original deadline, even when a retry finds the server's copy gone.
        /// </summary>
        private async ValueTask<bool> TryRepublishGapAsync(uint missing, uint current, CancellationToken ct)
        {
            if (m_delivery?.NotificationRecoveryInProgress == true)
            {
                DeferGap();
                return false;
            }
            bool recovered = await TryRepublishAsync(missing, current, ct).ConfigureAwait(false);
            if (!recovered && m_delivery != null)
            {
                if (m_lastRepublishFailure == RepublishFailure.Transient)
                {
                    DeferGap();
                }
                else if (m_lastRepublishFailure == RepublishFailure.Unavailable)
                {
                    // Keep the gap open for an in-flight original, not another request for a missing copy.
                    m_unavailableGap = missing;
                }
            }
            return recovered;

            void DeferGap()
            {
                m_retryTransfer = new TransferRecovery([missing], MessageGeneration, IsRetry: true)
                {
                    GapSequence = missing
                };
            }
        }

        private int RetryFailures(uint sequenceNumber)
        {
            return m_retryFailures != null && m_retryFailures.TryGetValue(sequenceNumber, out int count)
                ? count : 0;
        }

        /// <summary>
        /// Republish a message the server lists as available, within the budget of
        /// the current recovery. Callers pass only sequence numbers taken from the
        /// server's availability lists. Past the budget the message is not requested
        /// and counts as not recovered.
        /// </summary>
        /// <returns><c>true</c> if the message was dispatched.</returns>
        private async ValueTask<bool> TryRepublishAsync(
            uint missing,
            uint curSeqNum,
            CancellationToken ct,
            Func<uint, ValueTask>? beforeDispatch = null)
        {
            m_lastRepublishFailure = RepublishFailure.None;
            if ((m_unavailableGap != 0 && missing == m_unavailableGap) ||
                (m_terminalSkips != null && WasSkipped(missing, terminal: true)))
            {
                m_lastRepublishFailure = RepublishFailure.Unavailable;
                return false;
            }
            if (RetryFailures(missing) >= kMaxConsecutiveRepublishFailures)
            {
                // One exhausted sequence does not exhaust the budget for the rest of the walk.
                m_lastRepublishFailure = RepublishFailure.Limit;
                RememberNotDispatched(missing);
                return false;
            }
            if (m_recoveryRepublishCount >= kMaxRepublishPerRecovery ||
                m_recoveryRepublishFailures >= kMaxConsecutiveRepublishFailures)
            {
                if (m_recoveryRepublishCount != int.MaxValue)
                {
                    // Log once per recovery.
                    Logger.SubscriptionRecoveryLimitReached(
                        Id,
                        m_recoveryRepublishCount,
                        m_recoveryRepublishFailures,
                        missing);
                    m_recoveryRepublishCount = int.MaxValue;
                }
                m_lastRepublishFailure = RepublishFailure.Limit;
                RememberNotDispatched(missing);
                return false;
            }
            m_recoveryRepublishCount++;
            Interlocked.Increment(ref m_republishCount);
            bool recovered = await RepublishAvailableAsync(missing, curSeqNum, beforeDispatch, ct)
                .ConfigureAwait(false);
            if (m_delivery != null && !recovered && m_lastRepublishFailure == RepublishFailure.Transient)
            {
                // Attempts belong to the subscription sequence, not a particular transfer snapshot.
                // A readiness signal or an interrupted predecessor can replace the entire pending tail.
                m_retryFailures ??= [];
                if (m_retryFailures.Count < kMaxNotDispatched || m_retryFailures.ContainsKey(missing))
                {
                    m_retryFailures[missing] = RetryFailures(missing) + 1;
                }
                else
                {
                    m_lastRepublishFailure = RepublishFailure.Limit;
                }
            }
            return recovered;
        }

        /// <summary>
        /// Republish a message the server lists as available and dispatch
        /// it. A message that cannot be recovered is remembered as never
        /// dispatched, so a later transfer recovery republishes it instead
        /// of acknowledging it as already processed.
        /// </summary>
        /// <returns><c>true</c> if the message was dispatched.</returns>
        private async ValueTask<bool> RepublishAvailableAsync(
            uint missing,
            uint curSeqNum,
            Func<uint, ValueTask>? beforeDispatch,
            CancellationToken ct)
        {
            try
            {
                Logger.SubscriptionRepublishingMissingMessageSequenceNumber(
                    Id,
                    missing,
                    curSeqNum);
                RepublishResponse republish = await m_services.RepublishAsync(
                    null,
                    Id,
                    missing,
                    ct).ConfigureAwait(false);

                if (ServiceResult.IsGood(republish.ResponseHeader.ServiceResult))
                {
                    m_recoveryRepublishFailures = 0;
                    m_notDispatched.Remove(missing);
                    RemovePendingMessage(missing, null);

                    // Delivery opens the acknowledgement lifetime. A late
                    // original must not open a second one.
                    _ = TryConsumeSkippedSequenceNumber(missing);
                    await OnNotificationReceivedAsync(
                        republish.NotificationMessage,
                        PublishState.Republish,
                        republish.ResponseHeader.StringTable.ToArray() ?? [],
                        ct, beforeDispatch: beforeDispatch).ConfigureAwait(false);
                    return m_retiredSequence != missing;
                }
                Logger.SubscriptionRepublishingMessageSequenceNumberSeqNumber(
                    Id,
                    missing);
                CountRepublishFailure(republish.ResponseHeader.ServiceResult);
            }
            catch (DeliveryRetiredException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RememberNotDispatched(missing);
                throw;
            }
            catch (Exception ex)
            {
                Logger.SubscriptionErrorRepublishingMessageSequenceNumber(
                    ex,
                    Id,
                    missing);
                CountRepublishFailure(ex is ServiceResultException sre
                    ? sre.StatusCode
                    : StatusCodes.BadUnexpectedError);
            }
            RememberNotDispatched(missing);
            return false;
        }

        /// <summary>
        /// Counts a failed Republish towards the recovery's limit. A server that no
        /// longer holds the message answers at once, so that does not count.
        /// </summary>
        private void CountRepublishFailure(StatusCode status)
        {
            if (status == StatusCodes.BadMessageNotAvailable)
            {
                m_lastRepublishFailure = RepublishFailure.Unavailable;
                return;
            }
            m_lastRepublishFailure = RepublishFailure.Transient;
            m_recoveryRepublishFailures++;
        }

        /// <summary>
        /// Remember a sequence number whose republish failed. Called with the
        /// dispatch gate held. The set is bounded: numbers the server no
        /// longer lists cannot be recovered any more and are dropped first.
        /// </summary>
        private void RememberNotDispatched(uint sequenceNumber)
        {
            if (m_notDispatched.Count >= kMaxNotDispatched)
            {
                // Pruning walks the whole availability list, so a recovery that
                // fails many requests prunes once rather than per request.
                if (!m_recoveryNotDispatchedPruned)
                {
                    m_recoveryNotDispatchedPruned = true;
                    var available = new HashSet<uint>(AvailableInRetransmissionQueue);
                    m_notDispatched.RemoveWhere(sequence =>
                    {
                        if (available.Contains(sequence))
                        {
                            return false;
                        }
                        m_retryFailures?.Remove(sequence);
                        return true;
                    });
                }
                if (m_notDispatched.Count >= kMaxNotDispatched)
                {
                    return;
                }
            }
            m_notDispatched.Add(sequenceNumber);
        }

        /// <summary>
        /// Dispatch notification message
        /// </summary>
        /// <param name="message"></param>
        /// <param name="publishStateMask"></param>
        /// <param name="stringTable">The string table of the publish or
        /// republish response the notification arrived in.</param>
        /// <param name="ct"></param>
        /// <param name="recovery">Whether a stale original can be recovered on the replacement session.</param>
        /// <param name="beforeDispatch">Reconciles transfer ingress after conversion and before callbacks.</param>
        /// <returns></returns>
        private async ValueTask OnNotificationReceivedAsync(
            NotificationMessage message,
            PublishState publishStateMask,
            IReadOnlyList<string> stringTable,
            CancellationToken ct,
            OriginalRecovery recovery = OriginalRecovery.None,
            Func<uint, ValueTask>? beforeDispatch = null)
        {
            // Once the subscription or its manager shuts down, nothing more reaches the
            // application. The drain of the reorder buffer and the recovery loops dispatch
            // several messages in a row, and a cancelled handler only throws out of its own
            // call, so each message checks here. Without a delivery there is nothing to
            // acknowledge either: the server keeps the message for a transfer to pick up.
            // Only the owners' lifetimes count: transfer recovery passes its caller's token,
            // and cancelling that operation alone must not drop a message whose sequence
            // number recovery has already moved past.
            if (m_cts.IsCancellationRequested ||
                AckQueue.ShutdownToken.IsCancellationRequested ||
                IsShuttingDown)
            {
                ReleaseDeferredBodies(message);
                return;
            }

            // read once: the handlers of this message saw the same setting.
            bool recycle = PoolNotifications;
            bool shouldAcknowledge = message.NotificationData.Count != 0;
            bool waitForTransfer = false;
            uint sequenceNumber = message.SequenceNumber;
            ServiceResult? error = null;
            if (shouldAcknowledge && m_delivery != null)
            {
                message.StringTable = [.. stringTable];
                NotificationMessage received = message;
                (message, error) = await PrepareDeliveryAsync(m_delivery, message).ConfigureAwait(false);
                if (beforeDispatch != null)
                {
                    try
                    {
                        await beforeDispatch(sequenceNumber).ConfigureAwait(false);
                        if (HasRetiredPredecessor(sequenceNumber))
                        {
                            // A second activation interrupted an earlier original. The next walk must
                            // apply its own decoder to this receipt before acknowledging either slot.
                            BufferUntilRecovery(new IncomingMessage(received, stringTable, [], TimeProvider.GetUtcNow(),
                                MessageGeneration, EstimateRetainedSize(received, 0, stringTable), m_recoveryEpoch,
                                State: publishStateMask));
                            return;
                        }
                    }
                    catch
                    {
                        ReleaseDeferredBodies(message);
                        throw;
                    }
                }
                if (m_cts.IsCancellationRequested || AckQueue.ShutdownToken.IsCancellationRequested || IsShuttingDown)
                {
                    return;
                }
                if (error != null &&
                    (error is NotificationConversionError { GenerationRetired: true } ||
                        error.StatusCode == StatusCodes.BadInvalidState ||
                        error.StatusCode == StatusCodes.BadSessionIdInvalid))
                {
                    TransferRecovery? pending = Volatile.Read(ref m_transfer);
                    bool advertised = pending != null &&
                        pending.Generation == MessageGeneration &&
                        pending.Available?.Contains(sequenceNumber) == true;
                    // Only the active recovery walk may republish inline. A pending marker
                    // must run first, before the gap buffer advances beyond this sequence.
                    bool retired = error is NotificationConversionError { GenerationRetired: true };
                    if (recovery == OriginalRecovery.None &&
                        error is NotificationConversionError { CanRepublishNow: true })
                    {
                        // A response may reach ingress after its decoder's activation marker. Never
                        // recursively republish a replacement which itself failed conversion.
                        recovery = publishStateMask == PublishState.Republish
                            ? OriginalRecovery.Unavailable
                            : OriginalRecovery.Reactivated;
                    }
                    bool republish = recovery == OriginalRecovery.Republish ||
                        (recovery == OriginalRecovery.Reactivated && retired);
                    if (republish && pending == null && !m_delivery.NotificationRecoveryInProgress)
                    {
                        if (await TryRepublishAsync(sequenceNumber, sequenceNumber, ct, beforeDispatch)
                            .ConfigureAwait(false))
                        {
                            return;
                        }
                        if (recovery == OriginalRecovery.Reactivated && m_lastRepublishFailure != RepublishFailure.None)
                        {
                            m_notDispatched.Remove(sequenceNumber);
                            republish = m_lastRepublishFailure == RepublishFailure.Transient;
                            if (republish)
                            {
                                m_retryTransfer = new TransferRecovery(
                                    [sequenceNumber], MessageGeneration, IsRetry: true);
                            }
                        }
                    }
                    // Discovery can be cancelled by retirement before transfer posts its marker.
                    // Leave the sequence eligible for retransmission instead of acknowledging it.
                    waitForTransfer = advertised ||
                        republish ||
                        (retired &&
                            (recovery == OriginalRecovery.None ||
                            pending != null ||
                                m_delivery.NotificationRecoveryInProgress));
                    if (waitForTransfer)
                    {
                        // Ordered delivery stops here, so at most one retired sequence can be outstanding.
                        m_retiredSequence = sequenceNumber;
                    }
                }
            }
            try
            {
                if (!shouldAcknowledge)
                {
                    publishStateMask |= PublishState.KeepAlive;
                    await DispatchCallbackAsync(
                        () => OnKeepAliveNotificationAsync(
                            message.SequenceNumber,
                            (DateTime)message.PublishTime,
                            publishStateMask)).ConfigureAwait(false);
                }
                else
                {
                    if (!waitForTransfer)
                    {
                        m_retryFailures?.Remove(sequenceNumber);
                        if (m_retiredSequence == sequenceNumber)
                        {
                            m_retiredSequence = 0;
                        }
                        AckQueue.TrackAcknowledgement(this, MessageGeneration, message.SequenceNumber);
                    }
                    if (error != null)
                    {
                        AcknowledgementHandle handle = waitForTransfer ? default : new AcknowledgementHandle(
                            GetAcknowledgementScope(MessageGeneration), message.SequenceNumber);
                        await DispatchCallbackAsync(() =>
                        {
                            m_delivery!.ReportDeliveryFailure(
                                Id, NotificationDelivery.ForFailureObserver(message), error, handle);
                            return default;
                        }).ConfigureAwait(false);
                        // Status changes still drive timeout and transfer recovery. Never
                        // project data, events or a partial whole-message on this path.
                        for (int i = 0; i < message.NotificationData.Count; i++)
                        {
                            ExtensionObject payload = message.NotificationData[i];
                            if (payload.TryGetValue(out StatusChangeNotification? _))
                            {
                                await DispatchAsync(message, publishStateMask, payload, stringTable)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                    else if (HandlesNotificationMessages)
                    {
                        await DispatchCallbackAsync(() => OnNotificationMessageAsync(
                            message, publishStateMask, stringTable, ct)).ConfigureAwait(false);
                    }
                    else
                    {
                        for (int i = 0; i < message.NotificationData.Count; i++)
                        {
                            await DispatchAsync(
                                message,
                                publishStateMask,
                                message.NotificationData[i],
                                stringTable).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.SubscriptionErrorDispatchingNotificationData(
                    ex,
                    Id);
            }

            // A message that waited in the queue is in an older generation by now: left
            // alone, it would keep what was just decoded alive until that generation is
            // collected, although nothing can reach the message any more. With pooling
            // the handlers are done with the notifications: the arrays their decode
            // rented go back to the pool and the message to its activator.
            ReleaseDeferredBodies(message, recycle);
            if (recycle)
            {
                // the generated reset does not know the handwritten properties
                // the session set on the message: a message rented next, such as
                // by a new PublishResponse, starts without them.
                message.MoreNotifications = false;
                message.StringTable = default;
                message.Reuse();
            }

            // Acknowledge even when a handler threw. The acknowledgement only
            // tells the server it may drop the message from its retransmission
            // queue (Part 4 §5.14.5.2); it is not a claim that the client
            // processed it. Withholding it does not redeliver anything - the
            // dedup gate has already advanced, so the message would only be
            // reachable via an explicit Republish and discarded as a duplicate
            // - it just pins the entry until the queue overflows.
            if (shouldAcknowledge && !waitForTransfer)
            {
                try
                {
                    await AckQueue.QueueAsync(this, MessageGeneration, new SubscriptionAcknowledgement
                    {
                        SequenceNumber = sequenceNumber,
                        SubscriptionId = Id
                    }, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.SubscriptionErrorDispatchingNotificationData(
                        ex,
                        Id);
                }
            }
        }

        /// <summary>
        /// Dispatch notification
        /// </summary>
        /// <param name="message"></param>
        /// <param name="publishStateMask"></param>
        /// <param name="notificationData"></param>
        /// <param name="stringTable">The string table of the publish or
        /// republish response the notification arrived in.</param>
        /// <returns></returns>
        private async ValueTask DispatchAsync(NotificationMessage message,
            PublishState publishStateMask, ExtensionObject? notificationData,
            IReadOnlyList<string> stringTable)
        {
            if (notificationData == null)
            {
                return;
            }
            if (notificationData.Value.TryGetValue(
                out DataChangeNotification? datachange))
            {
                await DispatchCallbackAsync(
                    () => OnDataChangeNotificationAsync(
                        message.SequenceNumber,
                        (DateTime)message.PublishTime,
                        datachange,
                        publishStateMask,
                        stringTable)).ConfigureAwait(false);
            }
            else if (notificationData.Value.TryGetValue(
                out EventNotificationList? events))
            {
                await DispatchCallbackAsync(
                    () => OnEventDataNotificationAsync(
                        message.SequenceNumber,
                        (DateTime)message.PublishTime,
                        events,
                        publishStateMask,
                        stringTable)).ConfigureAwait(false);
            }
            else if (notificationData.Value.TryGetValue(
                out StatusChangeNotification? statusChanged))
            {
                PublishState mask = publishStateMask;
                if (statusChanged.Status == StatusCodes.GoodSubscriptionTransferred)
                {
                    // Only happens if we did not initiate the transfer.
                    // TODO: Complete this subscription.
                    mask |= PublishState.Transferred;
                }
                else if (statusChanged.Status == StatusCodes.BadTimeout)
                {
                    // Timeout on the server.
                    // TODO: Also complete this subscription
                    mask |= PublishState.Timeout;
                }
                await DispatchCallbackAsync(
                    () => OnStatusChangeNotificationAsync(
                        message.SequenceNumber,
                        (DateTime)message.PublishTime,
                        statusChanged,
                        mask,
                        stringTable)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Serializes recovery snapshots with real notification dispatch.
        /// </summary>
        protected async ValueTask DispatchValueSnapshotsAsync(Func<ValueTask> callback, CancellationToken ct)
        {
            await m_messageDispatchGate.WaitAsync(ct).ConfigureAwait(false);
            while (m_cancelDelivery != null)
            {
                Task pending = (m_deliveryCompleted ??=
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                m_messageDispatchGate.Release();
                await pending.WaitAsync(ct).ConfigureAwait(false);
                await m_messageDispatchGate.WaitAsync(ct).ConfigureAwait(false);
            }
            try
            {
                await DispatchCallbackAsync(callback).ConfigureAwait(false);
            }
            finally
            {
                m_messageDispatchGate.Release();
            }
        }

        /// <summary>
        /// Schedules recovery on the partition reader even when the session resumes without transfer.
        /// An existing transfer marker already carries the server's authoritative availability list.
        /// </summary>
        internal void RecoverAfterReactivation()
        {
            if (m_delivery == null)
            {
                return;
            }
            var recovery = new TransferRecovery(null, MessageGeneration);
            if (Interlocked.CompareExchange(ref m_transfer, recovery, null) == null &&
                !m_messages.TryWrite(IncomingMessage.TransferMarker()))
            {
                Interlocked.CompareExchange(ref m_transfer, null, recovery);
            }
        }

        private void BufferUntilRecovery(IncomingMessage incoming)
        {
            if (!IsNewerSequenceNumber(incoming.Message.SequenceNumber, LastDataSequenceNumberProcessed))
            {
                ReleaseDeferredBodies(incoming.Message);
            }
            else if (IsPendingBufferFull)
            {
                OnMessageNotAdmitted(incoming.Message);
            }
            else
            {
                BufferDataMessage(incoming);
            }
        }

        private bool HasRetiredPredecessor(uint successor)
        {
            return m_retiredSequence != 0 && IsNewerSequenceNumber(successor, m_retiredSequence);
        }

        private async ValueTask RecoverTransferredMessagesCoreAsync(TransferRecovery transfer, CancellationToken ct)
        {
            (IReadOnlyList<uint>? availableSequenceNumbers, long generation, bool isRetry) = transfer;
            bool reactivated = availableSequenceNumbers == null;
            Dictionary<uint, IncomingMessage>? originals = null;
            await m_messageDispatchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (m_delivery != null && generation != MessageGeneration)
                {
                    return;
                }
                // Transfer considers the entire buffered interval, including data buffered before
                // the first delivery. Ordinary expiry still stops at the oldest buffered successor.
                uint ordinaryGapEnd = m_keepAliveGapEnd;
                foreach (uint buffered in m_pendingMessages.Keys)
                {
                    if (IsNewerSequenceNumber(buffered, LastDataSequenceNumberProcessed) &&
                        IsNewerSequenceNumber(buffered, ordinaryGapEnd))
                    {
                        ordinaryGapEnd = buffered;
                    }
                }
                if (availableSequenceNumbers != null && m_retryTransfer is { GapSequence: not 0 } gap)
                {
                    transfer = transfer with { GapSequence = gap.GapSequence };
                    if (!availableSequenceNumbers.Contains(gap.GapSequence))
                    {
                        m_unavailableGap = gap.GapSequence;
                    }
                }
                if (transfer.IsTransferSnapshot)
                {
                    // A real transfer supersedes a previously held list. Readiness supplies no list.
                    m_gapTail = null;
                    uint firstMissing = GetNextSequenceNumber(LastDataSequenceNumberProcessed);
                    if (LastDataSequenceNumberProcessed != 0 &&
                        ordinaryGapEnd != 0 &&
                        IsNewerSequenceNumber(ordinaryGapEnd, firstMissing))
                    {
                        // The proven interval includes later holes even when its first slot is advertised.
                        transfer = transfer with { GapSequence = firstMissing };
                        if (m_retiredSequence != firstMissing && !availableSequenceNumbers!.Contains(firstMissing))
                        {
                            m_unavailableGap = firstMissing;
                        }
                    }
                    if (m_unavailableGap != 0)
                    {
                        transfer = transfer with { GapSequence = m_unavailableGap };
                    }
                }
                if (Volatile.Read(ref m_transfer) is TransferRecovery next)
                {
                    // A ready signal posted between dequeue and gate acquisition has no list of its own.
                    if (next.Available == null && availableSequenceNumbers != null)
                    {
                        m_retryTransfer = transfer;
                    }
                    return;
                }
                if (m_delivery?.NotificationRecoveryInProgress == true)
                {
                    // A marker can precede the managed owner's Connected transition. Do not
                    // spend any of the retry budget on Publish responses queued before it.
                    if (transfer.Available != null || m_retryTransfer == null)
                    {
                        m_retryTransfer = transfer;
                    }
                    else if (m_retryTransfer.WaitForActivation)
                    {
                        // The activation arrived before recovery ownership was released. Keep
                        // its tail and attempt count, but let the next ready Publish resume it.
                        m_retryTransfer = m_retryTransfer with { WaitForActivation = false };
                    }
                    return;
                }
                if (availableSequenceNumbers == null && m_retryTransfer is { Available: not null } deferred)
                {
                    availableSequenceNumbers = deferred.Available;
                    isRetry = deferred.IsRetry;
                    transfer = deferred;
                }
                m_retryTransfer = null;
                if (m_delivery != null && (reactivated || !isRetry))
                {
                    m_reactivated = reactivated && !transfer.IsTransferSnapshot;
                    Interlocked.Increment(ref m_recoveryEpoch);
                }
                BeginRecovery();
                availableSequenceNumbers ??= m_retiredSequence == 0 ? [] : [m_retiredSequence];
                if (availableSequenceNumbers.Count == 0 && m_retiredSequence == 0)
                {
                    await DrainPendingMessagesAsync(ct).ConfigureAwait(false);
                    return;
                }
                uint previousDataSequenceNumber = LastDataSequenceNumberProcessed;
                uint retiredAtStart = m_retiredSequence;
                // Merge local originals through the last advertised or interrupted sequence
                // before advancing the gate, even when the server no longer holds a copy.
                RemoveStalePendingMessages();
                if (isRetry &&
                    transfer.GapSequence != 0 &&
                    m_keepAliveGapEnd != 0 &&
                    IsNewerSequenceNumber(transfer.GapSequence, LastDataSequenceNumberProcessed))
                {
                    // Include consecutive keep-alive candidates in this walk. Each one gets the
                    // same ingress reconciliation and readiness handling as the interrupted gap.
                    var consecutive = new HashSet<uint>(availableSequenceNumbers);
                    uint nextGap = GetNextSequenceNumber(transfer.GapSequence);
                    while (IsNewerSequenceNumber(m_keepAliveGapEnd, nextGap) &&
                        (m_gapAvailableSequenceNumbers.Contains(nextGap) || m_pendingMessages.ContainsKey(nextGap)))
                    {
                        if (m_gapAvailableSequenceNumbers.Contains(nextGap))
                        {
                            consecutive.Add(nextGap);
                        }
                        nextGap = GetNextSequenceNumber(nextGap);
                    }
                    availableSequenceNumbers = [.. consecutive];
                }
                uint[] advertised = SortAscendingWrapAware(availableSequenceNumbers);
                var sequenceNumbers = new HashSet<uint>(advertised);
                uint newest = advertised.Length == 0 ? m_retiredSequence : advertised[advertised.Length - 1];
                if (m_retiredSequence != 0)
                {
                    sequenceNumbers.Add(m_retiredSequence);
                    if (IsNewerSequenceNumber(m_retiredSequence, newest))
                    {
                        newest = m_retiredSequence;
                    }
                }
                CollectOriginals(newest);
                if (originals != null)
                {
                    sequenceNumbers.UnionWith(originals.Keys);
                }
                foreach (uint sequenceNumber in m_pendingMessages.Keys)
                {
                    if (!IsNewerSequenceNumber(sequenceNumber, newest))
                    {
                        sequenceNumbers.Add(sequenceNumber);
                    }
                }
                uint[] ordered = sequenceNumbers.Count == advertised.Length && sequenceNumbers.SetEquals(advertised)
                    ? advertised
                    : SortAscendingWrapAware(sequenceNumbers.ToArray());
                Logger.SubscriptionRecoveringTransferredMessages(Id, ordered.Length);

                // Advance the dedup gate after each completed attempt so
                // cancellation preserves progress already made and the
                // next message is not treated as the first after create.
                int advertisedIndex = 0;
                Func<uint, ValueTask>? reconcile = null;
                if (m_delivery != null)
                {
                    reconcile = DispatchPredecessorsAsync;
                }
                foreach (uint sequenceNumber in ordered)
                {
                    while (advertisedIndex < advertised.Length &&
                        IsNewerSequenceNumber(sequenceNumber, advertised[advertisedIndex]))
                    {
                        advertisedIndex++;
                    }
                    if (RecoveryInterrupted())
                    {
                        break;
                    }
                    if (LastDataSequenceNumberProcessed != 0 &&
                        !IsNewerSequenceNumber(
                            sequenceNumber,
                            LastDataSequenceNumberProcessed) &&
                        !m_notDispatched.Contains(sequenceNumber) &&
                        m_retiredSequence != sequenceNumber &&
                        !WasSkipped(sequenceNumber, terminal: false))
                    {
                        // The subscription survived the transfer with its
                        // dedup gate intact (reconnect onto the same
                        // object), and this message was already dispatched
                        // - it is only still listed because its
                        // acknowledgement had not reached the server yet
                        // (Part 4 §5.14.7.2). Do not republish or
                        // re-dispatch it; just acknowledge it so the server
                        // can drop it from its retransmission queue.
                        // Messages whose republish failed earlier were
                        // never dispatched and are recovered below.
                        if (TryConsumeSkippedSequenceNumber(sequenceNumber))
                        {
                            AckQueue.TrackAcknowledgement(this, MessageGeneration, sequenceNumber);
                        }
                        await AckQueue.QueueAsync(this, MessageGeneration, new SubscriptionAcknowledgement
                        {
                            SequenceNumber = sequenceNumber,
                            SubscriptionId = Id
                        }, ct).ConfigureAwait(false);
                        continue;
                    }
                    // Ingress continues while a preceding callback or metadata lookup is pending.
                    await CollectThroughAsync(sequenceNumber).ConfigureAwait(false);
                    if (RecoveryInterrupted())
                    {
                        break;
                    }
                    if (HoldForPredecessor(sequenceNumber))
                    {
                        break;
                    }
                    if (HasMissingPredecessor(sequenceNumber))
                    {
                        // More than one consecutive original can be absent from the replacement list.
                        m_unavailableGap = GetNextSequenceNumber(LastDataSequenceNumberProcessed);
                        HoldGapTail(advertisedIndex);
                        break;
                    }
                    // A buffered original may retire without making a Republish attempt of its own.
                    m_lastRepublishFailure = RepublishFailure.None;
                    OriginalRecovery recovery = m_reactivated ||
                        (advertisedIndex < advertised.Length && advertised[advertisedIndex] == sequenceNumber)
                        ? OriginalRecovery.Republish
                        : OriginalRecovery.Unavailable;
                    if (TryTakePending(sequenceNumber, out IncomingMessage pending))
                    {
                        // The original already arrived and was buffered
                        // behind a gap. Deliver that copy instead of
                        // republishing it, so the gap timeout does not
                        // deliver it a second time.
                        await DispatchDataMessageAsync(pending, ct, recovery, reconcile).ConfigureAwait(false);
                    }
                    else if (originals != null && originals.Remove(sequenceNumber, out IncomingMessage queued))
                    {
                        await DispatchQueuedAsync(queued, recovery).ConfigureAwait(false);
                    }
                    else if (recovery == OriginalRecovery.Unavailable)
                    {
                        // Only settle an omitted retry after looking for an admitted original. A new
                        // transfer marker can overtake the Publish that arrived during Republish.
                        SettleRetiredSequence(sequenceNumber);
                    }
                    else if (!await TryRepublishAsync(sequenceNumber, sequenceNumber, ct, reconcile)
                        .ConfigureAwait(false))
                    {
                        bool terminal = m_delivery != null &&
                            m_lastRepublishFailure != RepublishFailure.None &&
                            (m_lastRepublishFailure != RepublishFailure.Transient ||
                                RetryFailures(sequenceNumber) >= kMaxConsecutiveRepublishFailures);
                        if (terminal)
                        {
                            RepublishFailure disposition = m_lastRepublishFailure;
                            await CollectThroughAsync(sequenceNumber).ConfigureAwait(false);
                            if (HoldForPredecessor(sequenceNumber))
                            {
                                if (disposition == RepublishFailure.Unavailable)
                                {
                                    if (IsOrdinaryGap(sequenceNumber))
                                    {
                                        m_unavailableGap = sequenceNumber;
                                    }
                                    else
                                    {
                                        SettleRetiredSequence(sequenceNumber);
                                    }
                                }
                                break;
                            }
                            m_lastRepublishFailure = disposition;
                        }
                        if (terminal && originals != null && originals.Remove(sequenceNumber, out IncomingMessage late))
                        {
                            // A Publish admitted during Republish is still usable even when the server
                            // no longer has a copy. Do not spend another attempt on the same sequence.
                            m_lastRepublishFailure = RepublishFailure.None;
                            await DispatchQueuedAsync(late, OriginalRecovery.Unavailable).ConfigureAwait(false);
                        }
                        else if (IsOrdinaryGap(sequenceNumber) &&
                            m_lastRepublishFailure == RepublishFailure.Unavailable)
                        {
                            // The retry ended, but another Publish worker may still carry the original.
                            m_unavailableGap = sequenceNumber;
                            m_retiredSequence = 0;
                            HoldGapTail(advertisedIndex + 1);
                            break;
                        }
                        else if (m_delivery != null &&
                            (m_lastRepublishFailure == RepublishFailure.Unavailable ||
                                RetryFailures(sequenceNumber) >= kMaxConsecutiveRepublishFailures))
                        {
                            // The last attempt may have been interrupted by a retired predecessor.
                            // Its limit still closes this slot, even when the predecessor owned the marker.
                            SettleRetiredSequence(sequenceNumber);
                        }
                        else if (IsOrdinaryGap(sequenceNumber) &&
                            m_lastRepublishFailure == RepublishFailure.Transient)
                        {
                            // A gap has no retired decoder. An empty transfer must not close its deadline.
                            PreserveTail(waitForActivation: false);
                            break;
                        }
                        else if (m_delivery != null && m_lastRepublishFailure == RepublishFailure.Transient)
                        {
                            // Advertised-only predecessors have the same ordering requirement as originals.
                            m_retiredSequence = sequenceNumber;
                        }
                        else if (m_retiredSequence != sequenceNumber && !m_notDispatched.Contains(sequenceNumber))
                        {
                            // Advancing past an unremembered failure could acknowledge it as delivered.
                            break;
                        }
                    }
                    if (HoldForPredecessor(sequenceNumber))
                    {
                        break;
                    }
                    if (m_retiredSequence == sequenceNumber)
                    {
                        if (m_lastRepublishFailure == RepublishFailure.None)
                        {
                            PreserveTail(waitForActivation: true);
                            break;
                        }
                        // Charge the completed attempt before considering a readiness-only signal.
                        if (m_lastRepublishFailure == RepublishFailure.Transient &&
                            RetryFailures(sequenceNumber) < kMaxConsecutiveRepublishFailures)
                        {
                            // Retry on the next Publish (including a keep-alive), never in the receive loop.
                            // Retain only the server's unprocessed tail; originals go back to their own queues.
                            m_notDispatched.Remove(sequenceNumber);
                            PreserveTail(waitForActivation: false);
                            break;
                        }
                        // Unavailable or out of retries: the failure has already been reported.
                        // Do not replay it behind a newer callback on a later advertisement.
                        SettleRetiredSequence(sequenceNumber);
                    }
                    AdvanceRecoveredSequence(sequenceNumber);
                    ct.ThrowIfCancellationRequested();
                }
                await DrainPendingMessagesAsync(
                    ct, advanced: LastDataSequenceNumberProcessed != previousDataSequenceNumber).ConfigureAwait(false);

                bool IsOrdinaryGap(uint number)
                {
                    if (previousDataSequenceNumber == 0 &&
                        LastDataSequenceNumberProcessed != 0 &&
                        ordinaryGapEnd != 0 &&
                        IsNewerSequenceNumber(ordinaryGapEnd, number))
                    {
                        // The walk itself can establish the first cursor from an admitted original.
                        return true;
                    }
                    return transfer.GapSequence == number ||
                        (transfer.GapSequence != 0 &&
                        ordinaryGapEnd != 0 &&
                            IsNewerSequenceNumber(number, transfer.GapSequence) &&
                            IsNewerSequenceNumber(ordinaryGapEnd, number));
                }

                bool HasMissingPredecessor(uint successor)
                {
                    uint previous = LastDataSequenceNumberProcessed;
                    uint expected = GetNextSequenceNumber(previous);
                    return previous != 0 &&
                        IsNewerSequenceNumber(successor, expected) &&
                        (m_unavailableGap == expected || IsOrdinaryGap(expected));
                }

                void HoldGapTail(int start)
                {
                    uint suspended = m_retiredSequence != 0 &&
                        IsNewerSequenceNumber(m_retiredSequence, m_unavailableGap)
                        ? m_retiredSequence : 0;
                    if (start < advertised.Length || suspended != 0)
                    {
                        m_gapTail = new TransferRecovery(advertised.AsSpan(start).ToArray(), generation, IsRetry: true)
                        {
                            GapSequence = m_unavailableGap,
                            SuspendedSequence = suspended
                        };
                    }
                }

                void CollectOriginals(uint through)
                {
                    uint previous = LastDataSequenceNumberProcessed;
                    if (m_delivery == null || m_messages.Count == 0 || !IsNewerSequenceNumber(through, previous))
                    {
                        return;
                    }
                    // Keep reservations until dispatch. The outer finally returns undispatched entries.
                    originals ??= [];
                    m_messages.RemoveWhere(item => !item.IsTransfer &&
                        item.Generation == generation &&
                        item.Message.NotificationData.Count != 0 &&
                        IsNewerSequenceNumber(item.Message.SequenceNumber, previous) &&
                        !IsNewerSequenceNumber(item.Message.SequenceNumber, through) &&
                        !m_pendingMessages.ContainsKey(item.Message.SequenceNumber) &&
                        originals.TryAdd(item.Message.SequenceNumber, item));
                }

                ValueTask DispatchPredecessorsAsync(uint successor)
                {
                    // The worker already has the successor. Do not extract a duplicate of that copy.
                    return CollectThroughAsync(successor, includeSuccessor: false);
                }

                async ValueTask CollectThroughAsync(uint successor, bool includeSuccessor = true)
                {
                    if (m_delivery == null || m_messages.Count == 0)
                    {
                        return;
                    }
                    uint through = includeSuccessor ? successor : successor == 1 ? uint.MaxValue : successor - 1;
                    while (IsNewerSequenceNumber(successor, LastDataSequenceNumberProcessed))
                    {
                        // Each awaited conversion can admit another original. Select only the
                        // earliest predecessor, then merge ingress again before moving the gate.
                        CollectOriginals(through);
                        uint previous = LastDataSequenceNumberProcessed;
                        if (originals == null ||
                            originals.Count == 0 ||
                            (previous != 0 && GetNextSequenceNumber(previous) == successor))
                        {
                            return;
                        }
                        uint next = successor;
                        foreach (uint number in originals.Keys)
                        {
                            if (IsNewerSequenceNumber(number, previous) && IsNewerSequenceNumber(next, number))
                            {
                                next = number;
                            }
                        }
                        if (next == successor ||
                            HasMissingPredecessor(next) ||
                            !originals.Remove(next, out IncomingMessage queued))
                        {
                            return;
                        }
                        await DispatchQueuedAsync(queued, OriginalRecovery.Unavailable).ConfigureAwait(false);
                        if (HasRetiredPredecessor(successor))
                        {
                            return;
                        }
                    }
                }

                async ValueTask DispatchQueuedAsync(IncomingMessage queued, OriginalRecovery recovery)
                {
                    try
                    {
                        await DispatchDataMessageAsync(queued, ct, recovery, reconcile).ConfigureAwait(false);
                    }
                    finally
                    {
                        ReleaseQueuedBytes(queued.Size);
                        m_messageCapacity.Release();
                    }
                }

                bool HoldForPredecessor(uint successor)
                {
                    if (!HasRetiredPredecessor(successor))
                    {
                        return false;
                    }
                    PreserveTail(waitForActivation: Volatile.Read(ref m_transfer) == null);
                    return true;
                }

                bool RecoveryInterrupted()
                {
                    TransferRecovery? next = Volatile.Read(ref m_transfer);
                    if (next == null)
                    {
                        return false;
                    }
                    if (next.Available == null)
                    {
                        PreserveTail(waitForActivation: false);
                    }
                    return true;
                }

                void PreserveTail(bool waitForActivation)
                {
                    // A reactivation does not supply a new list. Include a retired original that
                    // arrived after the server advertised the tail, without duplicating its first slot.
                    ReadOnlySpan<uint> tail = advertised.AsSpan(advertisedIndex);
                    bool omitted = transfer.IsTransferSnapshot &&
                        retiredAtStart != 0 &&
                        m_retiredSequence == retiredAtStart &&
                        !advertised.Contains(retiredAtStart);
                    bool prepend = !omitted &&
                        m_retiredSequence != 0 &&
                        (tail.IsEmpty || HasRetiredPredecessor(tail[0]));
                    if (omitted || prepend || !tail.IsEmpty)
                    {
                        m_retryTransfer = new TransferRecovery(
                            prepend ? [m_retiredSequence, .. tail] : tail.ToArray(), generation,
                            IsRetry: !waitForActivation && !prepend && !tail.IsEmpty && RetryFailures(tail[0]) != 0)
                        {
                            IsTransferSnapshot = omitted,
                            GapSequence = !tail.IsEmpty && IsOrdinaryGap(tail[0]) ? tail[0] : transfer.GapSequence,
                            WaitForActivation = waitForActivation
                        };
                    }
                }
            }
            catch (DeliveryRetiredException)
            {
                // The replacement subscription owns a different retransmission queue.
            }
            finally
            {
                if (originals != null)
                {
                    foreach (IncomingMessage queued in originals.Values)
                    {
                        if (!m_messages.TryWrite(queued))
                        {
                            ReleaseDeferredBodies(queued.Message);
                            ReleaseQueuedBytes(queued.Size);
                            m_messageCapacity.Release();
                        }
                    }
                }
                m_messageDispatchGate.Release();
            }
        }

        private void AdvanceRecoveredSequence(uint sequenceNumber)
        {
            if (IsNewerSequenceNumber(sequenceNumber, LastDataSequenceNumberProcessed))
            {
                LastDataSequenceNumberProcessed = sequenceNumber;
            }
            if (IsNewerSequenceNumber(sequenceNumber, LastSequenceNumberProcessed))
            {
                LastSequenceNumberProcessed = sequenceNumber;
            }
        }

        private async ValueTask<(NotificationMessage Message, ServiceResult? Error)> PrepareDeliveryAsync(
            INotificationDelivery delivery, NotificationMessage message)
        {
            // Only the partition reader walks sequence numbers. While it waits the reset
            // path can retire this lifetime; no callback or snapshot may pass this point.
            long generation = MessageGeneration;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                m_cts.Token, AckQueue.ShutdownToken);
            m_cancelDelivery = cancellation.CancelAsync;
            m_messageDispatchGate.Release();
            (NotificationMessage Message, ServiceResult? Error) result;
            try
            {
                result = await NotificationDelivery.PrepareAsync(delivery, message, cancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                result = (message, StatusCodes.BadRequestCancelledByClient);
            }
            finally
            {
                await m_messageDispatchGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                m_cancelDelivery = null;
                m_deliveryCompleted?.TrySetResult(true);
                m_deliveryCompleted = null;
            }
            if (generation != MessageGeneration)
            {
                throw new DeliveryRetiredException();
            }
            return result;
        }

        private async ValueTask DispatchCallbackAsync(Func<ValueTask> callback)
        {
            DispatchScope? previous = s_dispatchScope.Value;
            var scope = new DispatchScope(this);
            s_dispatchScope.Value = scope;
            try
            {
                await callback().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref scope.Active, 0);
                s_dispatchScope.Value = previous;
            }
        }

        private sealed class DispatchScope(MessageProcessor processor)
        {
            public MessageProcessor Processor { get; } = processor;

            public int Active = 1;
        }

        private sealed class DeliveryRetiredException : OperationCanceledException
        {
        }

        private enum OriginalRecovery
        {
            None,
            Republish,
            Reactivated,
            Unavailable
        }

        private enum RepublishFailure
        {
            None,
            Unavailable,
            Transient,
            Limit
        }

        private sealed record TransferRecovery(IReadOnlyList<uint>? Available, long Generation, bool IsRetry = false)
        {
            /// <summary>
            /// The server supplied this authoritative list, even if a later readiness marker wakes the worker.
            /// </summary>
            public bool IsTransferSnapshot { get; init; }

            /// <summary>
            /// An ordinary gap keeps its original deadline when a retry reports the copy unavailable.
            /// </summary>
            public uint GapSequence { get; init; }

            /// <summary>
            /// The later retired slot that must wait for this gap. A newly retired predecessor still blocks.
            /// </summary>
            public uint SuspendedSequence { get; init; }

            /// <summary>
            /// A retired decoder needs a new activation, not a retry triggered by old ingress.
            /// </summary>
            public bool WaitForActivation { get; init; }
        }

        /// <summary>
        /// A message received from the server cached until is processed or discarded.
        /// </summary>
        /// <param name="Message"></param>
        /// <param name="StringTable"></param>
        /// <param name="AvailableSequenceNumbers"></param>
        /// <param name="Enqueued"></param>
        /// <param name="Generation"></param>
        /// <param name="Size">The estimated bytes the message retains.</param>
        /// <param name="RecoveryEpoch">Recovery completed before this message started admission.</param>
        /// <param name="IsTransfer">A reserved wake-up for coalesced transfer recovery.</param>
        /// <param name="State">Retains Republish provenance when an earlier sequence suspends dispatch.</param>
        private readonly record struct IncomingMessage(
            NotificationMessage Message,
            IReadOnlyList<string> StringTable,
            IReadOnlyList<uint> AvailableSequenceNumbers,
            DateTimeOffset Enqueued,
            long Generation,
            int Size,
            int RecoveryEpoch,
            bool IsTransfer = false,
            PublishState State = PublishState.None)
        {
            /// <summary>
            /// Wakes the partition reader without consuming an incoming message reservation.
            /// </summary>
            public static IncomingMessage TransferMarker()
            {
                return new IncomingMessage(new NotificationMessage(), [], [], default, 0, 0, 0, IsTransfer: true);
            }

            public static int Compare(IncomingMessage message, IncomingMessage other)
            {
                if (message.IsTransfer || other.IsTransfer)
                {
                    return other.IsTransfer.CompareTo(message.IsTransfer);
                }
                // Greater than zero � message follows the
                // other message in sort order.
                return
                    (int)message.Message.SequenceNumber -
                    (int)other.Message.SequenceNumber;
            }
        }

        internal bool Disposed;
        internal long LastNotificationTimestamp;
        internal uint LastSequenceNumberProcessed;
        internal uint LastDataSequenceNumberProcessed;
        private uint m_id;
        private uint m_lastServerId;
        internal long m_missingCount;
        internal long m_republishCount;

        internal readonly ILogger Logger;

        /// <summary>
        /// The most bytes the messages waiting in the ingress queue may retain.
        /// </summary>
        internal const long kMaxQueuedBytes = 64L * 1024 * 1024;

        /// <summary>
        /// The most bytes the messages buffered behind a sequence gap may retain.
        /// </summary>
        internal const long kMaxPendingBytes = 64L * 1024 * 1024;

        /// <summary>
        /// The most sequence numbers remembered as available while a gap is open.
        /// </summary>
        internal const int kMaxGapAvailableSequenceNumbers = 1024;

        /// <summary>
        /// The most Republish requests one recovery sends while it holds the
        /// dispatch gate. Later messages of the walk are skipped.
        /// </summary>
        internal const int kMaxRepublishPerRecovery = 1024;

        /// <summary>
        /// One recovery gives up after this many Republish requests in a row failed
        /// for another reason than the server no longer holding the message.
        /// </summary>
        internal const int kMaxConsecutiveRepublishFailures = 3;

        private static readonly AsyncLocal<DispatchScope?> s_dispatchScope = new();
        private readonly ISubscriptionServiceSetClientMethods m_services;
        private readonly INotificationDelivery? m_delivery;
        private TransferRecovery? m_transfer;
        private TransferRecovery? m_retryTransfer;
        private TransferRecovery? m_gapTail;
        private int m_recoveryEpoch;
        private bool m_reactivated;
        private uint m_retiredSequence;
        private uint m_unavailableGap;
        private Dictionary<uint, int>? m_retryFailures;
        private Func<Task>? m_cancelDelivery;
        private TaskCompletionSource<bool>? m_deliveryCompleted;
        // CA2213: fields are disposed in DisposeAsync(bool) — suppressed
        // because the analyzer does not track IAsyncDisposable disposal paths.
#pragma warning disable CA2213
        private readonly SemaphoreSlim m_messageDispatchGate = new(1, 1);
        private readonly CancellationTokenSource m_cts = new();
        private readonly SemaphoreSlim m_messageCapacity;
        private readonly SingleReaderPriorityQueue<IncomingMessage> m_messages;
#pragma warning restore CA2213
        private long m_generation;
        private AcknowledgementScope? m_acknowledgementScope;
        private readonly Task m_messageWorkerTask;
        private const int kIncomingMessageCapacity = 1024;
        private const int kMaxPendingMessages = kIncomingMessageCapacity;
        private const int kMaxNotDispatched = 1024;

        private const int kMessageOverhead = 256;
        private const int kArrayOverhead = 24;
        private const int kStringOverhead = 24;
        private const int kDecodedNotificationSize = 128;
        private const int kDecodedEventSize = 512;
        private long m_queuedBytes;
        private long m_notAdmittedCount;
        private int m_queuedBytesWaiters;
#pragma warning disable CA2213 // disposed in DisposeAsync(bool)
        private readonly SemaphoreSlim m_queuedBytesReleased = new(0);
#pragma warning restore CA2213
        private long m_pendingBytes;
        private int m_recoveryRepublishCount;
        private int m_recoveryRepublishFailures;
        private RepublishFailure m_lastRepublishFailure;
        private bool m_recoveryNotDispatchedPruned;
        private static readonly TimeSpan kGapRecoveryTimeout = TimeSpan.FromMilliseconds(2500);

        /// <summary>
        /// How long a message waits behind a gap before the missing message
        /// is republished. Publish workers complete independently, so a
        /// response can overtake an earlier one; under load the earlier one
        /// arrives within this time. Republishing it instead costs a service
        /// call and delivers it without its Publish metadata.
        /// </summary>
        private static readonly TimeSpan kReorderGrace = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// Sequence numbers of the current generation whose republish failed,
        /// so they were never dispatched although the data gate may have
        /// moved past them. Only accessed with the dispatch gate held.
        /// </summary>
        private readonly HashSet<uint> m_notDispatched = [];
        private readonly Dictionary<uint, IncomingMessage> m_pendingMessages = [];
        /// <summary>
        /// Sequence numbers advertised as available while a gap was open.
        /// </summary>
        private readonly HashSet<uint> m_gapAvailableSequenceNumbers = [];
        private readonly Lock m_availableLock = new();
        private uint[] m_available = [];
        private int m_availableCount;
        private long m_gapStartedTimestamp;

        /// <summary>
        /// The reorder grace of the open gap has ended in a recovery attempt,
        /// so newer messages may republish right away.
        /// </summary>
        private bool m_gapRecoveryAttempted;

        /// <summary>
        /// The sequence number of a keep-alive that proved messages missing
        /// which the server can still republish; zero if there is none. The
        /// gap timeout skips the hole up to this message.
        /// </summary>
        private uint m_keepAliveGapEnd;
        /// <summary>
        /// The newest sequence number already counted as the end of a gap,
        /// so the same missing messages are not counted twice.
        /// </summary>
        private uint m_missingAccountedThrough;

        /// <summary>
        /// Ring of sequence numbers the gap timeout skipped without
        /// delivering them; zero marks an empty slot. Only accessed with the
        /// dispatch gate held.
        /// </summary>
        private readonly uint[] m_skippedSequenceNumbers = new uint[kMaxSkippedSequenceNumbers];
        /// <summary>Parallel ring allocated only after a transfer gives up on a sequence.</summary>
        private bool[]? m_terminalSkips;
        private int m_skippedSequenceNumberIndex;
        private const int kMaxSkippedSequenceNumbers = 1024;
    }

    /// <summary>
    /// Source-generated log messages for <see cref="MessageProcessor"/>.
    /// </summary>
    internal static partial class MessageProcessorLog
    {
        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 0, Level = LogLevel.Information,
            Message = "{SubscriptionId} STOPPED!")]
        public static partial void SubscriptionSTOPPED(this ILogger logger, uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 1, Level = LogLevel.Information,
            Message = "{SubscriptionId} RECOVERED!")]
        public static partial void SubscriptionRECOVERED(this ILogger logger, uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 2, Level = LogLevel.Information,
            Message = "{SubscriptionId} CLOSED!")]
        public static partial void SubscriptionCLOSED(this ILogger logger, uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 3, Level = LogLevel.Critical,
            Message = "{SubscriptionId}: Error processing messages. Processor is exiting!!!")]
        public static partial void SubscriptionErrorProcessingMessagesProcessorExiting(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 4, Level = LogLevel.Debug,
            Message = "{SubscriptionId}: Received duplicate message with sequence number #{SeqNumber}.")]
        public static partial void SubscriptionReceivedDuplicateMessageSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint seqNumber);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 5, Level = LogLevel.Debug,
            Message = "{SubscriptionId}: Received older message with sequence number #{SeqNumber} but already" +
                " processed message with sequence number #{Old}.")]
        public static partial void SubscriptionReceivedOlderMessageSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint seqNumber,
            uint old);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 6, Level = LogLevel.Warning,
            Message = "{SubscriptionId}: Message with sequence number #{SeqNumber} is not in server retransmission" +
                " queue and was dropped.")]
        public static partial void SubscriptionMessageSequenceNumberSeqNumberNot(
            this ILogger logger,
            uint subscriptionId,
            uint seqNumber);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 7, Level = LogLevel.Information,
            Message = "{SubscriptionId}: Republishing missing message with sequence number #{Missing} " +
                "to catch up to message with sequence number #{SeqNumber}...")]
        public static partial void SubscriptionRepublishingMissingMessageSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint missing,
            uint seqNumber);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 8, Level = LogLevel.Warning,
            Message = "{SubscriptionId}: Republishing message with sequence number #{SeqNumber} failed.")]
        public static partial void SubscriptionRepublishingMessageSequenceNumberSeqNumber(
            this ILogger logger,
            uint subscriptionId,
            uint seqNumber);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 9, Level = LogLevel.Error,
            Message = "{SubscriptionId}: Error republishing message with sequence number #{SeqNumber}.")]
        public static partial void SubscriptionErrorRepublishingMessageSequenceNumber(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId,
            uint seqNumber);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 10, Level = LogLevel.Error,
            Message = "{SubscriptionId}: Error dispatching notification data.")]
        public static partial void SubscriptionErrorDispatchingNotificationData(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 11, Level = LogLevel.Information,
            Message = "{SubscriptionId}: Recovering {Count} transferred message(s) from the server " +
                "retransmission queue.")]
        public static partial void SubscriptionRecoveringTransferredMessages(
            this ILogger logger,
            uint subscriptionId,
            int count);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 12, Level = LogLevel.Warning,
            Message = "{SubscriptionId}: Gap recovery timed out at sequence number #{Missing}; " +
                "resuming with sequence number #{Next}.")]
        public static partial void SubscriptionGapRecoveryTimedOut(
            this ILogger logger,
            uint subscriptionId,
            uint missing,
            uint next);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 13, Level = LogLevel.Warning,
            Message = "{SubscriptionId}: Message recovery stopped after {Count} Republish request(s), " +
                "{Failures} of the last failed; sequence number #{Missing} and the rest of this " +
                "recovery are skipped.")]
        public static partial void SubscriptionRecoveryLimitReached(
            this ILogger logger,
            uint subscriptionId,
            int count,
            int failures,
            uint missing);

        [LoggerMessage(EventId = ClientEventIds.MessageProcessor + 14, Level = LogLevel.Debug,
            Message = "{SubscriptionId}: Ingress queue full; message with sequence number #{SeqNumber} " +
                "is left on the server for Republish.")]
        public static partial void SubscriptionMessageLeftOnServer(
            this ILogger logger,
            uint subscriptionId,
            uint seqNumber);
    }
}
