// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Client
{
    /// <summary>
    /// A subscription.
    /// </summary>
    public class Subscription : ISnapshotRestore<SubscriptionState>, IDisposable, ICloneable
    {
        private const int kKeepAliveTimerMargin = 1000;
        private const int kRepublishMessageExpiredTimeout = 10000;
        private const uint kMaxSequenceNumberGap = 1024;

        /// <summary>
        /// The most entries the incoming message queue keeps: a full sequence gap
        /// of placeholders plus as many received messages.
        /// </summary>
        internal const int kMaxIncomingMessages = 2 * (int)kMaxSequenceNumberGap;

        /// <summary>
        /// Orders the server id claims of all subscriptions in the process.
        /// </summary>
        private static long s_idClaims;

        /// <summary>
        /// Duration to wait before republishing missed notification
        /// </summary>
        public const int RepublishMessageTimeout = 2500;

        /// <summary>
        /// Minimum keep alive interval
        /// </summary>
        public const int MinKeepAliveTimerInterval = 1000;

        /// <summary>
        /// Creates a empty object.
        /// </summary>
        public Subscription(ITelemetryContext telemetry, SubscriptionOptions? options = null)
            : this(telemetry, options, null)
        {
        }

        /// <summary>
        /// Creates a empty object.
        /// </summary>
        public Subscription(ITelemetryContext telemetry, SubscriptionOptions? options,
            TimeProvider? timeProvider)
        {
            m_timeProvider = timeProvider ?? TimeProvider.System;
            Telemetry = telemetry ?? AmbientMessageContext.Telemetry;
            m_logger = Telemetry.CreateLogger<Subscription>();
            m_eventLogger = Telemetry.CreateLogger(ClientEventIds.LegacyCategoryName);
            State = options ?? new SubscriptionOptions();
            DefaultItem = CreateMonitoredItem();
        }

        /// <summary>
        /// Initializes the subscription from a template.
        /// </summary>
        /// <param name="template">The template.</param>
        /// <param name="copyEventHandlers">if set to <c>true</c> the event handlers are copied.</param>
        public Subscription(Subscription template, bool copyEventHandlers = false)
        {
            if (template == null)
            {
                throw new ArgumentNullException(nameof(template));
            }

            m_telemetry = template.m_telemetry;
            m_timeProvider = template.m_timeProvider;
            m_logger = template.m_logger;
            m_eventLogger = template.m_eventLogger;
            State = template.State;
            Handle = template.Handle;
            DefaultItem = CreateMonitoredItem(template.DefaultItem.State);
            m_lastSequenceNumberProcessed = template.m_lastSequenceNumberProcessed;

            RecoveryPolicy = template.RecoveryPolicy;

            if (copyEventHandlers)
            {
                m_StateChanged = template.m_StateChanged;
                m_PublishStatusChanged = template.m_PublishStatusChanged;
                NotificationMessageHandler = template.NotificationMessageHandler;
            }

            // copy the list of monitored items.
            var clonedMonitoredItems = new List<MonitoredItem>();
            foreach (MonitoredItem monitoredItem in template.MonitoredItems)
            {
                MonitoredItem clone = monitoredItem.CloneMonitoredItem(copyEventHandlers, true);
                clone.DisplayName = monitoredItem.DisplayName;
                clonedMonitoredItems.Add(clone);
            }
            if (clonedMonitoredItems.Count > 0)
            {
                AddItems(clonedMonitoredItems);
            }
        }

        /// <inheritdoc/>
        public virtual void Restore(SubscriptionState state)
        {
            CurrentPublishingInterval = state.CurrentPublishingInterval;
            CurrentKeepAliveCount = state.CurrentKeepAliveCount;
            CurrentLifetimeCount = state.CurrentLifetimeCount;

            var monitoredItems = new List<MonitoredItem>(state.MonitoredItems.Count);
            foreach (MonitoredItemState monitoredItemState in state.MonitoredItems)
            {
                MonitoredItem monitoredItem = CreateMonitoredItem(monitoredItemState);
                monitoredItem.Restore(monitoredItemState);
                monitoredItems.Add(monitoredItem);
            }

            AddItems(monitoredItems);
        }

        /// <inheritdoc/>
        public virtual void Snapshot(out SubscriptionState state)
        {
            lock (m_cache)
            {
                var monitoredItemStateCollection = new MonitoredItemStateCollection(
                    m_monitoredItems.Count);
                foreach (MonitoredItem monitoredItem in m_monitoredItems.Values)
                {
                    monitoredItem.Snapshot(out MonitoredItemState monitoredItemState);
                    monitoredItemStateCollection.Add(monitoredItemState);
                }
                state = new SubscriptionState(State)
                {
                    MonitoredItems = monitoredItemStateCollection,
                    CurrentKeepAliveCount = CurrentKeepAliveCount,
                    CurrentLifetimeCount = CurrentLifetimeCount,
                    CurrentPublishingInterval = CurrentPublishingInterval
                };
            }
        }

        /// <summary>
        /// Resets the state of the publish timer and associated message worker.
        /// </summary>
        private void ResetPublishTimerAndWorkerState()
        {
            // Do not wait for a running keep-alive callback: its
            // PublishStatusChanged handler may be the one that (through the
            // session, possibly on another flow such as the managed session's
            // state machine worker) disposes this subscription.
            ResetPublishTimerAndWorkerStateAsync(waitForTimerCallbacks: false)
                .GetAwaiter().GetResult();
        }

        /// <summary>
        /// Resets the state of the publish timer and associated message worker.
        /// </summary>
        /// <param name="waitForTimerCallbacks">Whether to wait for a keep-alive
        /// callback that is running while the publish timer is disposed.</param>
        private async Task ResetPublishTimerAndWorkerStateAsync(bool waitForTimerCallbacks = true)
        {
            Task? workerTask;
            CancellationTokenSource? workerCts;
            ITimer? publishTimer;
            lock (m_cache)
            {
                // Called under the m_cache lock
                if (m_publishTimer == null &&
                    m_messageWorkerCts == null &&
                    m_messageWorkerTask == null &&
                    m_messageWorkerEvent == null)
                {
                    return;
                }

                // stop the publish timer.
                publishTimer = m_publishTimer;
                m_publishTimer = null;

                if (m_messageWorkerTask == null)
                {
                    publishTimer?.Dispose();
                    m_messageWorkerCts?.Dispose();
                    m_messageWorkerCts = null;
                    return;
                }

                // stop the publish worker (outside of lock)
                workerTask = m_messageWorkerTask;
                workerCts = m_messageWorkerCts;
                m_messageWorkerTask = null;
                m_messageWorkerCts = null;
            }
            try
            {
                m_messageWorkerEvent.Set();
                try
                {
                    if (workerCts != null)
                    {
                        await workerCts.CancelAsync().ConfigureAwait(false);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // workerCts may already have been disposed during teardown — ignore.
                }
                await workerTask.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                m_logger.SubscriptionIdSubscriptionIdResetPublishWorkerException(
                    e,
                    Id);
            }
            finally
            {
                if (publishTimer != null)
                {
                    if (waitForTimerCallbacks)
                    {
                        await publishTimer.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        publishTimer.Dispose();
                    }
                }
                try
                {
                    workerCts?.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // already disposed.
                }
            }
        }

        /// <summary>
        /// Dispatch a <c>Good_SubscriptionTransferred</c> StatusChangeNotification
        /// (OPC UA Part 4 §5.14.7) — either to the spec-strict shutdown
        /// path (default <see cref="SubscriptionRecoveryPolicy.ReportOnly"/>)
        /// or to the in-place recreate path
        /// (<see cref="SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer"/>)
        /// when the notification looks unsolicited.
        /// <para>
        /// "Unsolicited" here is decided conservatively: the subscription
        /// is currently created on this session, and the session is not
        /// in the middle of a reconnect/transfer cycle. Anything else —
        /// e.g. the user explicitly initiating a transfer-away — runs
        /// through the spec-strict path.
        /// </para>
        /// <para>
        /// A notification that arrived while this client was transferring
        /// the subscription itself (or that predates such a transfer) only
        /// reports that transfer to the old session. It is ignored: the old
        /// session's reconnecting flag does not reveal the transfer, and
        /// stopping or recreating here would kill the subscription on the
        /// session it was just moved to.
        /// </para>
        /// </summary>
        /// <param name="savedDuringTransfer">The message was received while a
        /// transfer of this subscription was in progress.</param>
        /// <param name="transferGeneration">The transfer generation at the
        /// time the message was received.</param>
        private void HandleGoodSubscriptionTransferred(
            bool savedDuringTransfer,
            int transferGeneration)
        {
            if (savedDuringTransfer ||
                Volatile.Read(ref m_transfersInProgress) != 0 ||
                transferGeneration != Volatile.Read(ref m_transferGeneration))
            {
                m_logger.SubscriptionIdIgnoredGoodSubscriptionTransferredOwnTransfer(Id);
                return;
            }

            ISession? session = Session;
            bool unsolicited = session != null &&
                !session.Reconnecting &&
                Created;

            if ((RecoveryPolicy & SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer) ==
                    SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer &&
                unsolicited)
            {
                m_logger.SubscriptionIdSubscriptionIdUnsolicitedGoodSubscriptionTransferredReceived(Id);

                TriggerUnsolicitedTransferRecovery();
                return;
            }

            // Spec-strict default. The subscription is treated as
            // transferred away from this session and the per-subscription
            // publish loop is shut down. Applications can subscribe to
            // PublishStatusChanged with the Transferred flag to react.
            _ = ResetPublishTimerAndWorkerStateAsync(); // Do not block on ourselves but exit
        }

        /// <summary>
        /// Called by the session before it asks the server to transfer this
        /// subscription, so the <c>Good_SubscriptionTransferred</c> the server
        /// sends to the old session is not taken for an unsolicited one.
        /// Must be paired with <see cref="OnTransferFinished"/>.
        /// </summary>
        internal void OnTransferStarting()
        {
            // Serialize the start of handoff with releasing a materialized delivery slot.
            lock (m_cache)
            {
                Interlocked.Increment(ref m_transferGeneration);
                Interlocked.Increment(ref m_transfersInProgress);
            }
        }

        /// <summary>
        /// Called by the session once a transfer started with
        /// <see cref="OnTransferStarting"/> has completed or failed.
        /// </summary>
        internal void OnTransferFinished()
        {
            Interlocked.Decrement(ref m_transfersInProgress);
        }

        /// <summary>
        /// Run an in-place recreate on the same session after an
        /// unsolicited <c>Good_SubscriptionTransferred</c>. Idempotent:
        /// concurrent dispatches collapse into a single recovery using
        /// the <see cref="m_recreateAfterTransferInProgress"/> guard.
        /// Stale acknowledgements for the soon-to-be-dead
        /// <see cref="Id"/> are pruned <i>before</i> the recreate so
        /// servers that re-use subscription identifiers (e.g. Kepware
        /// always starting at <c>1</c>) cannot conflate the dead and
        /// new generations on the wire.
        /// </summary>
        private void TriggerUnsolicitedTransferRecovery()
        {
            if (Interlocked.CompareExchange(
                ref m_recreateAfterTransferInProgress, 1, 0) != 0)
            {
                // already recovering — drop duplicate notifications.
                return;
            }

            m_backgroundWork.Run(
                "RecoverAfterUnsolicitedTransfer",
                async _ => await RecoverAsync().ConfigureAwait(false));

            async Task RecoverAsync()
            {
                uint deadId = Id;
                try
                {
                    ISession? session = Session;
                    if (session == null || m_disposed)
                    {
                        return;
                    }

                    if (deadId != 0 &&
                        session is Session classicSession &&
                        classicSession.SubscriptionEngine
                            is ClassicSubscriptionEngine engine)
                    {
                        int dropped = engine.RemoveAcknowledgementsForSubscription(deadId);
                        if (dropped > 0)
                        {
                            m_logger.SubscriptionIdSubscriptionIdDroppedCountStaleAcknowledgement(
                                deadId,
                                dropped);
                        }
                    }

                    // Stop the publish worker/timer that is dispatching this
                    // recovery; we are running on a different task so this
                    // does not deadlock on ourselves.
                    await ResetPublishTimerAndWorkerStateAsync()
                        .ConfigureAwait(false);

                    if (m_disposed || Session == null)
                    {
                        return;
                    }

                    // Reset local subscription state so CreateAsync can run
                    // (it requires Id == 0). DeleteSubscription also flips
                    // every monitored item back to not-created so they get
                    // re-issued by CreateItemsAsync.
                    DeleteSubscription();

                    await CreateForRecoveryAsync(CancellationToken.None)
                        .ConfigureAwait(false);

                    m_logger.SubscriptionRecreatedSameSessionAfterUnsolicited(
                        deadId,
                        Id);
                }
                catch (Exception ex)
                {
                    m_logger.SubscriptionIdDeadIdRecoveryAfterUnsolicitedGood(
                        ex,
                        deadId);
                }
                finally
                {
                    Interlocked.Exchange(
                        ref m_recreateAfterTransferInProgress, 0);
                }
            }
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (m_dispatchContext.Value)
                {
                    // Called from one of this subscription's own notification
                    // callbacks, which run on the message worker: blocking on
                    // that worker here would deadlock. Stop the loop and let
                    // the teardown finish once the callback returns.
                    m_disposed = true;
                    ClearIncomingMessages();
                    _ = ResetPublishTimerAndWorkerStateAsync();
                    m_backgroundWork.Dispose();
                    return;
                }

                // ResetPublishTimerAndWorkerState() owns disposing m_publishTimer and
                // m_messageWorkerCts. Disposing them here first caused races where
                // ResetPublishTimerAndWorkerStateAsync would observe a disposed CTS
                // and throw ObjectDisposedException from Cancel(), which left the
                // publish worker stuck and surfaced as a test hang.
                ResetPublishTimerAndWorkerState();

                // Signal only: Dispose is synchronous, so it cannot await an
                // in-flight recreate. The token stops it at its next await.
                m_backgroundWork.Dispose();

                m_disposed = true;
                ClearIncomingMessages();
            }
        }

        /// <inheritdoc/>
        public virtual object Clone()
        {
            return MemberwiseClone();
        }

        /// <inheritdoc/>
        public new object MemberwiseClone()
        {
            return new Subscription(this);
        }

        /// <summary>
        /// Clones a subscription or a subclass with an option to copy event handlers.
        /// </summary>
        /// <returns>A cloned instance of the subscription or its subclass.</returns>
        public virtual Subscription CloneSubscription(bool copyEventHandlers)
        {
            return new Subscription(this, copyEventHandlers);
        }

        /// <summary>
        /// Create a monitored item with the provided item state
        /// </summary>
        protected virtual MonitoredItem CreateMonitoredItem(MonitoredItemOptions? options = null)
        {
            return new MonitoredItem(Telemetry!, options);
        }

        /// <summary>
        /// Subscription state/options
        /// </summary>
        public SubscriptionOptions State { get; private set; }

        /// <summary>
        /// Raised to indicate that the state of the subscription has changed.
        /// </summary>
        public event SubscriptionStateChangedEventHandler StateChanged
        {
            add => m_StateChanged += value;
            remove => m_StateChanged -= value;
        }

        /// <summary>
        /// Raised to indicate the publishing state for the subscription has stopped or resumed (see PublishingStopped property).
        /// </summary>
        public event PublishStateChangedEventHandler PublishStatusChanged
        {
            add => m_PublishStatusChanged += value;
            remove => m_PublishStatusChanged -= value;
        }

        /// <summary>
        /// A display name for the subscription.
        /// </summary>
        public string DisplayName
        {
            get => State.DisplayName;
            set => State = State with { DisplayName = value };
        }

        /// <summary>
        /// The publishing interval.
        /// </summary>
        public int PublishingInterval
        {
            get => State.PublishingInterval;
            set => State = State with { PublishingInterval = value };
        }

        /// <summary>
        /// The keep alive count.
        /// </summary>
        public uint KeepAliveCount
        {
            get => State.KeepAliveCount;
            set => State = State with { KeepAliveCount = value };
        }

        /// <summary>
        /// The life time of the subscription in counts of
        /// publish interval.
        /// LifetimeCount shall be at least 3*KeepAliveCount.
        /// </summary>
        public uint LifetimeCount
        {
            get => State.LifetimeCount;
            set => State = State with { LifetimeCount = value };
        }

        /// <summary>
        /// The maximum number of notifications per publish request.
        /// </summary>
        public uint MaxNotificationsPerPublish
        {
            get => State.MaxNotificationsPerPublish;
            set => State = State with { MaxNotificationsPerPublish = value };
        }

        /// <summary>
        /// Whether publishing is enabled.
        /// </summary>
        public bool PublishingEnabled
        {
            get => State.PublishingEnabled;
            set => State = State with { PublishingEnabled = value };
        }

        /// <summary>
        /// The priority assigned to the subscription.
        /// </summary>
        public byte Priority
        {
            get => State.Priority;
            set => State = State with { Priority = value };
        }

        /// <summary>
        /// The timestamps to return with the notification messages.
        /// </summary>
        public TimestampsToReturn TimestampsToReturn
        {
            get => State.TimestampsToReturn;
            set => State = State with { TimestampsToReturn = value };
        }

        /// <summary>
        /// The maximum number of messages to keep in the internal cache.
        /// The newest message is always kept, so a value below one keeps one
        /// message. A lowered value takes effect when the next message arrives.
        /// Cached messages stay in memory with their notifications (as encoded
        /// bytes when <see cref="Session.DeferNotificationDecoding"/> is on), so at
        /// high notification rates keep this value small, such as 1.
        /// </summary>
        /// <remarks>
        /// With deferred decoding, a message that leaves the cache returns its buffers
        /// to the pool. Not while it is still the <see cref="MonitoredItem.LastMessage"/>
        /// of a monitored item, and not once the application could hold messages of
        /// this subscription: after it read <see cref="Notifications"/>,
        /// <see cref="LastNotification"/> or <see cref="MonitoredItem.LastMessage"/>,
        /// or after a message was saved while the session had a
        /// <see cref="ISession.Notification"/> handler (also on an earlier session of
        /// this subscription); those messages keep their bytes.
        /// </remarks>
        public int MaxMessageCount
        {
            get => State.MaxMessageCount;
            set
            {
                // lock needed to synchronize with message list processing
                lock (m_cache)
                {
                    State = State with { MaxMessageCount = value };
                }
            }
        }

        /// <summary>
        /// The default monitored item.
        /// </summary>
        public MonitoredItem DefaultItem { get; set; }

        /// <summary>
        /// The minimum lifetime for subscriptions in milliseconds.
        /// </summary>
        public uint MinLifetimeInterval
        {
            get => State.MinLifetimeInterval;
            set => State = State with { MinLifetimeInterval = value };
        }

        /// <summary>
        /// Gets or sets a value indicating whether the notifications are cached within the monitored items.
        /// </summary>
        /// <value>
        /// 	<c>true</c> if monitored item cache is disabled; otherwise, <c>false</c>.
        /// </value>
        /// <remarks>
        /// Applications must process the Session.Notication event if this is set to true.
        /// This flag improves performance by eliminating the processing involved in updating the cache.
        /// </remarks>
        public bool DisableMonitoredItemCache
        {
            get => State.DisableMonitoredItemCache;
            set => State = State with { DisableMonitoredItemCache = value };
        }

        /// <summary>
        /// Gets or sets the behavior of waiting for sequential order in handling incoming messages.
        /// </summary>
        /// <value>
        /// <c>true</c> if incoming messages are handled sequentially; <c>false</c> otherwise.
        /// </value>
        /// <remarks>
        /// Setting <see cref="SequentialPublishing"/> to <c>true</c> means incoming messages are processed in
        /// a "single-threaded" manner and callbacks will not be invoked in parallel.
        /// </remarks>
        public bool SequentialPublishing
        {
            get => State.SequentialPublishing;
            set
            {
                // synchronize with message list processing
                lock (m_cache)
                {
                    State = State with { SequentialPublishing = value };
                }
            }
        }

        /// <summary>
        /// If the available sequence numbers of a subscription
        /// are republished or acknowledged after a transfer.
        /// </summary>
        /// <remarks>
        /// Default <c>false</c>, set to <c>true</c> if no data loss is important
        /// and available publish requests (sequence numbers) that were never acknowledged should be
        /// recovered with a republish. The setting is used after a subscription transfer.
        /// </remarks>
        public bool RepublishAfterTransfer
        {
            get => State.RepublishAfterTransfer;
            set => State = State with { RepublishAfterTransfer = value };
        }

        /// <summary>
        /// The unique identifier assigned by the server which can be used to transfer a session.
        /// </summary>
        public uint TransferId
        {
            get => State.TransferId;
            set => State = State with { TransferId = value };
        }

        /// <summary>
        /// Controls how the subscription reacts to an unsolicited
        /// <c>Good_SubscriptionTransferred</c> StatusChangeNotification
        /// from the server. Defaults to
        /// <see cref="SubscriptionRecoveryPolicy.ReportOnly"/> which
        /// matches the spec-strict behaviour (OPC UA Part 4 §5.14.7)
        /// and remains backwards compatible. Set to
        /// <see cref="SubscriptionRecoveryPolicy.RecreateOnUnsolicitedTransfer"/>
        /// to automatically recreate the subscription on the same
        /// session when the notification is observed without the
        /// client having initiated the transfer.
        /// </summary>
        public SubscriptionRecoveryPolicy RecoveryPolicy { get; set; }

        /// <summary>
        /// Gets or sets an asynchronous whole-message handler. It does not replace caching,
        /// keep-alives or state changes.
        /// </summary>
        public Subscriptions.ISubscriptionNotificationMessageHandler? NotificationMessageHandler { get; set; }

        /// <summary>
        /// The items to monitor.
        /// </summary>
        public IEnumerable<MonitoredItem> MonitoredItems
        {
            get
            {
                lock (m_cache)
                {
                    return [.. m_monitoredItems.Values];
                }
            }
        }

        /// <summary>
        /// Returns true if the subscription has changes that need to be applied.
        /// </summary>
        public bool ChangesPending
        {
            get
            {
                lock (m_cache)
                {
                    if (m_deletedItems.Count > 0)
                    {
                        return true;
                    }

                    foreach (MonitoredItem monitoredItem in m_monitoredItems.Values)
                    {
                        if (Created && !monitoredItem.Status.Created)
                        {
                            return true;
                        }

                        if (monitoredItem.AttributesModified)
                        {
                            return true;
                        }
                    }

                    return false;
                }
            }
        }

        /// <summary>
        /// Returns the number of monitored items.
        /// </summary>
        public uint MonitoredItemCount
        {
            get
            {
                lock (m_cache)
                {
                    return (uint)m_monitoredItems.Count;
                }
            }
        }

        /// <summary>
        /// The session that owns the subscription item.
        /// </summary>
        public ISession? Session { get; protected internal set; }

        /// <summary>
        /// Enables owners to set the telemetry context
        /// </summary>
        protected internal ITelemetryContext? Telemetry
        {
            get => m_telemetry; // Accessible from monitored item
            internal set
            {
                m_telemetry = value;
                m_logger = value.CreateLogger<MonitoredItem>();
                m_eventLogger = value.CreateLogger(ClientEventIds.LegacyCategoryName);
            }
        }

        /// <summary>
        /// A local handle assigned to the subscription
        /// </summary>
        public object? Handle { get; set; }

        /// <summary>
        /// The unique identifier assigned by the server.
        /// </summary>
        public uint Id { get; private set; }

        /// <summary>
        /// Gets the acknowledgement handle of a data change or event notification this
        /// subscription received. Handles are only recorded when the classic
        /// subscription engine tracks the acknowledgement, which it does when the session has
        /// an acknowledgement configuration (for example
        /// <see cref="AcknowledgementMode.AfterConfirmation"/>). A classic subscription served
        /// by the default V2 engine has no handles. All notifications of one message share the
        /// handle; confirm it only after all of them were processed.
        /// </summary>
        /// <param name="notification">The notification the subscription received.</param>
        /// <param name="handle">The acknowledgement of the message it arrived in.</param>
        /// <returns><c>true</c> if a handle was recorded for the notification.</returns>
        public bool TryGetAcknowledgementHandle(NotificationData notification, out AcknowledgementHandle handle)
        {
            if (notification != null &&
                m_acknowledgementHandles.TryGetValue(notification, out StrongBox<AcknowledgementHandle>? box))
            {
                handle = box.Value;
                return true;
            }
            handle = default;
            return false;
        }

        /// <summary>
        /// Gets the acknowledgement scope of the subscription's current lifetime.
        /// </summary>
        internal AcknowledgementScope GetAcknowledgementScope()
        {
            return AcknowledgementScope.GetOrCreate(
                ref m_acknowledgementScope,
                this,
                Interlocked.Read(ref m_acknowledgementGeneration),
                Id);
        }

        /// <summary>
        /// Gets the order in which the subscription claimed its current server id, or 0. A
        /// later claim of the same id by another subscription supersedes this one.
        /// </summary>
        internal long IdClaim => Interlocked.Read(ref m_idClaim);

        /// <summary>
        /// Gets a value indicating whether another subscription claimed the server id later,
        /// for example because the server reused it while this subscription was still
        /// registered.
        /// </summary>
        internal bool IsIdClaimSuperseded
        {
            get
            {
                long claim = IdClaim;
                return claim != 0 && Interlocked.Read(ref m_supersededIdClaim) == claim;
            }
        }

        /// <summary>
        /// Marks the current id claim as superseded by a later claim of the same id. The
        /// acknowledgements of the current lifetime are retired, and the mark stays after
        /// the later claimant is retired, until this subscription claims an id again.
        /// </summary>
        internal void SupersedeIdClaim()
        {
            long claim = IdClaim;
            if (claim != 0 && Interlocked.Exchange(ref m_supersededIdClaim, claim) != claim)
            {
                Interlocked.Increment(ref m_acknowledgementGeneration);
            }
        }

        /// <summary>
        /// Records that the subscription claimed its current server id.
        /// </summary>
        private void ClaimId()
        {
            Interlocked.Exchange(ref m_idClaim, Interlocked.Increment(ref s_idClaims));
        }

        /// <summary>
        /// Whether the subscription has been created on the server.
        /// </summary>
        public bool Created => Id != 0;

        /// <summary>
        /// The current publishing interval.
        /// </summary>
        public double CurrentPublishingInterval { get; set; }

        /// <summary>
        /// The current keep alive count.
        /// </summary>
        public uint CurrentKeepAliveCount { get; set; }

        /// <summary>
        /// The current lifetime count.
        /// </summary>
        public uint CurrentLifetimeCount { get; set; }

        /// <summary>
        /// Whether publishing is currently enabled.
        /// </summary>
        public bool CurrentPublishingEnabled { get; private set; }

        /// <summary>
        /// The priority assigned to subscription when it was created.
        /// </summary>
        public byte CurrentPriority { get; private set; }

        /// <summary>
        /// The time that the last notification received was published.
        /// </summary>
        public DateTimeUtc PublishTime
        {
            get
            {
                lock (m_cache)
                {
                    if (m_messageCache.Count > 0)
                    {
                        return m_messageCache.Last!.Value.PublishTime;
                    }
                }

                return DateTime.MinValue;
            }
        }

        /// <summary>
        /// The time that the last notification was received.
        /// </summary>
        public DateTime LastNotificationTime
        {
            get
            {
                long ticks = Interlocked.Read(ref m_lastNotificationTime);
                return new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        /// <summary>
        /// The sequence number assigned to the last notification message.
        /// </summary>
        public uint SequenceNumber
        {
            get
            {
                lock (m_cache)
                {
                    if (m_messageCache.Count > 0)
                    {
                        return m_messageCache.Last!.Value.SequenceNumber;
                    }
                }

                return 0;
            }
        }

        /// <summary>
        /// The number of notifications contained in the last notification message.
        /// </summary>
        public uint NotificationCount
        {
            get
            {
                lock (m_cache)
                {
                    if (m_messageCache.Count > 0)
                    {
                        return (uint)m_messageCache.Last!.Value.NotificationData.Count;
                    }
                }

                return 0;
            }
        }

        /// <summary>
        /// The last notification received from the server.
        /// </summary>
        public NotificationMessage? LastNotification
        {
            get
            {
                lock (m_cache)
                {
                    if (m_messageCache.Count > 0)
                    {
                        m_messagesHandedOut = true;
                        return m_messageCache.Last!.Value;
                    }

                    return null;
                }
            }
        }

        /// <summary>
        /// The cached notifications.
        /// </summary>
        public IEnumerable<NotificationMessage> Notifications
        {
            get
            {
                lock (m_cache)
                {
                    // make a copy to ensure the state of the last cannot change during enumeration.
                    m_messagesHandedOut = true;
                    return [.. m_messageCache];
                }
            }
        }

        /// <summary>
        /// The sequence numbers that are available for republish requests.
        /// </summary>
        public ArrayOf<uint> AvailableSequenceNumbers
        {
            get
            {
                lock (m_cache)
                {
                    return m_availableSequenceNumbers;
                }
            }
        }

        /// <summary>
        /// Sends a notification that the state of the subscription has changed.
        /// </summary>
        public void ChangesCompleted()
        {
            try
            {
                m_StateChanged?.Invoke(this, new SubscriptionStateChangedEventArgs(m_changeMask));
            }
            catch (Exception ex)
            {
                m_logger.SubscriptionStateChangeCallbackExceptionChange(
                    ex,
                    m_changeMask,
                    Id,
                    Session?.SessionId);
            }
            m_changeMask = SubscriptionChangeMask.None;
        }

        /// <summary>
        /// Returns true if the subscription is not receiving publishes.
        /// </summary>
        public bool PublishingStopped
        {
            get
            {
                TimeSpan timeSinceLastNotification = m_timeProvider
                    .GetElapsedTime(m_lastNotificationTimestamp);
                // add in double: the interval may be capped at int.MaxValue.
                return timeSinceLastNotification.TotalMilliseconds >
                    (double)m_keepAliveInterval + kKeepAliveTimerMargin;
            }
        }

        /// <summary>
        /// Creates a subscription on the server and adds all monitored items.
        /// </summary>
        public Task CreateAsync(CancellationToken ct = default)
        {
            return CreateCoreAsync(recovering: false, ct);
        }

        /// <summary>
        /// Deletes a subscription on the server.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public async Task DeleteAsync(bool silent, CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            if (!silent)
            {
                VerifySessionAndSubscriptionState(true);
            }

            // nothing to do if not created.
            if (!Created || Session == null)
            {
                return;
            }

            await ResetPublishTimerAndWorkerStateAsync().ConfigureAwait(false);

            ComplexTypeDeliveryException? deliveryError = null;
            try
            {
                // delete the subscription.
                ArrayOf<uint> subscriptionIds = [Id];

                (DeleteSubscriptionsResponse response, deliveryError) =
                    await SubscriptionServiceDelivery.ReceiveAsync(() =>
                        SubscriptionServiceDelivery.Control(Session).DeleteSubscriptionsAsync(
                            null, subscriptionIds, ct)).ConfigureAwait(false);

                // validate response.
                ClientBase.ValidateResponse(response.Results, subscriptionIds);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, subscriptionIds);

                if (StatusCode.IsBad(response.Results[0]))
                {
                    throw new ServiceResultException(
                        ClientBase.GetResult(
                            response.Results[0],
                            0,
                            response.DiagnosticInfos,
                            response.ResponseHeader));
                }
            }
            // suppress exception if silent flag is set.
            catch (Exception e)
            {
                if (!silent)
                {
                    if (e is ServiceResultException)
                    {
                        throw;
                    }
                    throw new ServiceResultException(e, StatusCodes.Bad);
                }
            }
            // always put object in disconnected state even if an error occurs.
            finally
            {
                DeleteSubscription();
            }

            ChangesCompleted();
            if (!silent && deliveryError != null)
            {
                deliveryError.Rethrow();
            }
        }

        /// <summary>
        /// Resets the client side state after the owning session was
        /// re-created in place, so the subscription can be created again on the
        /// new session.
        /// </summary>
        /// <remarks>
        /// Nothing is deleted on the wire, and not because the server discarded
        /// anything: per OPC UA Part 4 §5.7.2.1 a server that terminates a
        /// session for any reason other than CloseSession(deleteSubscriptions)
        /// keeps its subscriptions alive until their lifetime expires,
        /// precisely so they can be reassigned. This client simply cannot
        /// delete them any more - a subscription service call only counts when
        /// it is made on the session the subscription is assigned to
        /// (Part 4 §5.14.1.3), and the previous session's authentication token
        /// is gone. That is what TransferSubscriptions is for; this path only
        /// runs when transfer was not requested or did not succeed, and the
        /// orphaned server-side subscriptions then expire on their own.
        /// </remarks>
        internal async Task ResetForSessionRecreateAsync()
        {
            await ResetPublishTimerAndWorkerStateAsync().ConfigureAwait(false);
            DeleteSubscription();
            ChangesCompleted();
        }

        /// <summary>
        /// Modifies a subscription on the server.
        /// </summary>
        public async Task ModifyAsync(CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);

            // modify the subscription.
            uint revisedKeepAliveCount = KeepAliveCount;
            uint revisedLifetimeCounter = LifetimeCount;

            AdjustCounts(Session.SessionTimeout, ref revisedKeepAliveCount, ref revisedLifetimeCounter);

            (ModifySubscriptionResponse response, ComplexTypeDeliveryException? error) =
                await SubscriptionServiceDelivery.ReceiveAsync(() => Session.ModifySubscriptionAsync(
                    null, Id, PublishingInterval, revisedLifetimeCounter, revisedKeepAliveCount,
                    MaxNotificationsPerPublish, Priority, ct)).ConfigureAwait(false);

            // update current state.
            ModifySubscription(
                response.RevisedPublishingInterval,
                response.RevisedMaxKeepAliveCount,
                response.RevisedLifetimeCount);

            ChangesCompleted();
            error?.Rethrow();
        }

        /// <summary>
        /// Changes the publishing enabled state for the subscription.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public async Task SetPublishingModeAsync(bool enabled, CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);

            // modify the subscription.
            ArrayOf<uint> subscriptionIds = [Id];

            (SetPublishingModeResponse response, ComplexTypeDeliveryException? error) =
                await SubscriptionServiceDelivery.ReceiveAsync(() =>
                    Session.SetPublishingModeAsync(null, enabled, subscriptionIds, ct)).ConfigureAwait(false);

            // validate response.
            ClientBase.ValidateResponse(response.Results, subscriptionIds);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, subscriptionIds);

            if (StatusCode.IsBad(response.Results[0]))
            {
                throw new ServiceResultException(
                    ClientBase.GetResult(
                        response.Results[0],
                        0,
                        response.DiagnosticInfos,
                        response.ResponseHeader));
            }

            // update current state.
            CurrentPublishingEnabled = PublishingEnabled = enabled;
            m_changeMask |= SubscriptionChangeMask.Modified;

            ChangesCompleted();
            error?.Rethrow();
        }

        /// <summary>
        /// Republishes the specified notification message.
        /// </summary>
        public async Task<NotificationMessage> RepublishAsync(
            uint sequenceNumber,
            CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);

            RepublishResponse response = await Session
                .RepublishAsync(null, Id, sequenceNumber, ct)
                .ConfigureAwait(false);

            return response.NotificationMessage;
        }

        /// <summary>
        /// Applies any changes to the subscription items.
        /// </summary>
        public async Task ApplyChangesAsync(CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            await DeleteItemsAsync(ct).ConfigureAwait(false);
            await ModifyItemsAsync(ct).ConfigureAwait(false);
            await CreateItemsAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Resolves relative paths for items that have not started creation.
        /// </summary>
        public async Task ResolveItemNodeIdsAsync(CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);

            var items = new List<(MonitoredItem Item, MonitoredItemOptions Options, long Revision)>();
            lock (m_cache)
            {
                foreach (MonitoredItem item in m_monitoredItems.Values)
                {
                    if (item.TryPrepareResolve(out MonitoredItemOptions options, out long revision))
                    {
                        items.Add((item, options, revision));
                    }
                }
            }
            await ResolveItemNodeIdsAsync(items, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates all items on the server that have not already been created.
        /// </summary>
        public async Task<ArrayOf<MonitoredItem>> CreateItemsAsync(CancellationToken ct = default)
        {
            VerifySession();

            (ArrayOf<MonitoredItemCreateRequest> requestItems, ArrayOf<MonitoredItem> itemsToCreate) = await PrepareItemsToCreateAsync(ct)
                .ConfigureAwait(false);

            if (requestItems.Count == 0)
            {
                return itemsToCreate;
            }

            using Activity? activity = CachedActivitySource.StartActivity();
            ComplexTypeDeliveryException? deliveryError;
            try
            {
                // create monitored items.
                (CreateMonitoredItemsResponse response, deliveryError) =
                    await MonitoredItemDelivery.CreateAsync(Session, Id, TimestampsToReturn, requestItems, ct)
                    .ConfigureAwait(false);

                ArrayOf<MonitoredItemCreateResult> results = response.Results;
                ClientBase.ValidateResponse(results, itemsToCreate);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, itemsToCreate);

                // update results.
                for (int ii = 0; ii < results.Count; ii++)
                {
                    itemsToCreate[ii]
                        .SetCreateResult(
                            requestItems[ii],
                            results[ii],
                            ii,
                            response.DiagnosticInfos,
                            response.ResponseHeader);
                    itemsToCreate[ii].Status.FilterResultError = deliveryError;
                }

                // An item removed while its create request was in flight was
                // not queued for deletion (it was not created yet), but it now
                // exists on the server: queue it so it is not leaked.
                lock (m_cache)
                {
                    foreach (MonitoredItem monitoredItem in itemsToCreate)
                    {
                        if (monitoredItem.Status.Created &&
                            (!m_monitoredItems.TryGetValue(monitoredItem.ClientHandle, out MonitoredItem? current) ||
                                !ReferenceEquals(current, monitoredItem)) &&
                            !m_deletedItems.Contains(monitoredItem))
                        {
                            m_deletedItems.Add(monitoredItem);
                        }
                    }
                }
            }
            finally
            {
                foreach (MonitoredItem monitoredItem in itemsToCreate)
                {
                    monitoredItem.CompleteCreate();
                }
            }

            m_changeMask |= SubscriptionChangeMask.ItemsCreated;
            ChangesCompleted();

            // Restore triggering relationships after items are created
            await RestoreTriggeringAsync(ct).ConfigureAwait(false);

            deliveryError?.Rethrow();

            // return the list of items affected by the change.
            return itemsToCreate;
        }

        /// <summary>
        /// Modifies all items that have been changed.
        /// </summary>
        public async Task<ArrayOf<MonitoredItem>> ModifyItemsAsync(CancellationToken ct = default)
        {
            VerifySessionAndSubscriptionState(true);

            (ArrayOf<MonitoredItemModifyRequest> requestItems, ArrayOf<MonitoredItem> itemsToModify) = PrepareItemsToModify();
            if (requestItems.Count == 0)
            {
                return itemsToModify;
            }

            using Activity? activity = CachedActivitySource.StartActivity();
            // modify the subscription.
            (ModifyMonitoredItemsResponse response, ComplexTypeDeliveryException? error) =
                await MonitoredItemDelivery.ModifyAsync(Session, Id, TimestampsToReturn, requestItems, ct)
                .ConfigureAwait(false);

            ArrayOf<MonitoredItemModifyResult> results = response.Results;
            ClientBase.ValidateResponse(results, itemsToModify);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, itemsToModify);

            // update results.
            for (int ii = 0; ii < results.Count; ii++)
            {
                itemsToModify[ii]
                    .SetModifyResult(
                        requestItems[ii],
                        results[ii],
                        ii,
                        response.DiagnosticInfos,
                        response.ResponseHeader);
                itemsToModify[ii].Status.FilterResultError = error;
            }
            m_changeMask |= SubscriptionChangeMask.ItemsModified;
            ChangesCompleted();
            error?.Rethrow();

            // return the list of items affected by the change.
            return itemsToModify;
        }

        /// <summary>
        /// Deletes all items that have been marked for deletion.
        /// </summary>
        public async Task<ArrayOf<MonitoredItem>> DeleteItemsAsync(
            CancellationToken ct = default)
        {
            VerifySessionAndSubscriptionState(true);

            ArrayOf<MonitoredItem> itemsToDelete;
            lock (m_cache)
            {
                if (m_deletedItems.Count == 0)
                {
                    return [];
                }

                itemsToDelete = m_deletedItems
                    .Where(m_deletingItems.Add)
                    .ToArrayOf();
                if (itemsToDelete.Count == 0)
                {
                    return [];
                }
            }

            using Activity? activity = CachedActivitySource.StartActivity();
            ArrayOf<uint> monitoredItemIds = itemsToDelete.ConvertAll(
                monitoredItem => monitoredItem.Status.Id);

            bool succeeded = false;
            try
            {
                (DeleteMonitoredItemsResponse response, ComplexTypeDeliveryException? error) =
                    await MonitoredItemDelivery.DeleteAsync(Session, Id, monitoredItemIds, ct).ConfigureAwait(false);

                ArrayOf<StatusCode> results = response.Results;
                ClientBase.ValidateResponse(results, monitoredItemIds);
                ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, monitoredItemIds);

                // update results.
                for (int ii = 0; ii < results.Count; ii++)
                {
                    itemsToDelete[ii].SetDeleteResult(
                        results[ii],
                        ii,
                        response.DiagnosticInfos,
                        response.ResponseHeader);
                }

                succeeded = true;
                m_changeMask |= SubscriptionChangeMask.ItemsDeleted;
                ChangesCompleted();
                error?.Rethrow();

                // return the list of items affected by the change.
                return itemsToDelete;
            }
            finally
            {
                lock (m_cache)
                {
                    foreach (MonitoredItem monitoredItem in itemsToDelete)
                    {
                        m_deletingItems.Remove(monitoredItem);
                        if (succeeded && !monitoredItem.Created)
                        {
                            m_deletedItems.Remove(monitoredItem);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Restores triggering relationships for monitored items that were
        /// configured with triggers before reconnection.
        /// </summary>
        private async Task RestoreTriggeringAsync(CancellationToken ct = default)
        {
            VerifySessionAndSubscriptionState(true);

            // Build triggering groups outside of lock to avoid await in lock
            Dictionary<uint, List<uint>> triggeringGroups;
            lock (m_cache)
            {
                // Group monitored items by their triggering item
                triggeringGroups = [];
                foreach (MonitoredItem item in m_monitoredItems.Values)
                {
                    if (item.TriggeredItems.Count > 0)
                    {
                        // This item triggers other items
                        var triggeredServerIds = new List<uint>();
                        foreach (uint triggeredClientHandle in item.TriggeredItems)
                        {
                            // Find the monitored item by client handle
                            if (m_monitoredItems.TryGetValue(triggeredClientHandle, out MonitoredItem? triggeredItem) &&
                                triggeredItem.Status.Created)
                            {
                                triggeredServerIds.Add(triggeredItem.Status.Id);
                            }
                        }

                        if (triggeredServerIds.Count > 0)
                        {
                            if (!triggeringGroups.TryGetValue(item.Status.Id, out List<uint>? list))
                            {
                                list = [];
                                triggeringGroups[item.Status.Id] = list;
                            }
                            list.AddRange(triggeredServerIds);
                        }
                    }
                }
            }

            // Call SetTriggering for each triggering item
            ISession session = Session;
            foreach (KeyValuePair<uint, List<uint>> kvp in triggeringGroups)
            {
                uint triggeringItemId = kvp.Key;
                var linksToAdd = kvp.Value.ToArrayOf();

                try
                {
                    await session.SetTriggeringAsync(
                        null,
                        Id,
                        triggeringItemId,
                        linksToAdd,
                        [],
                        ct).ConfigureAwait(false);

                    m_logger.RestoredCountTriggeringLinksMonitoredItemTriggeringItemId(
                        linksToAdd.Count,
                        triggeringItemId,
                        Id,
                        session.SessionId);
                }
                catch (Exception ex)
                {
                    m_logger.FailedRestoreTriggeringLinksMonitoredItemTriggeringItemId(
                        ex,
                        triggeringItemId,
                        Id,
                        session.SessionId);
                }
            }
        }

        /// <summary>
        /// Set monitoring mode of items.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="monitoredItems"/>
        /// is <c>null</c>.</exception>
        public async Task<List<ServiceResult?>?> SetMonitoringModeAsync(
            MonitoringMode monitoringMode,
            ArrayOf<MonitoredItem> monitoredItems,
            CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);

            if (monitoredItems.Count == 0)
            {
                return null;
            }

            // get list of items to update.
            ArrayOf<uint> monitoredItemIds = monitoredItems.ConvertAll(monitoredItem => monitoredItem.Status.Id);

            (SetMonitoringModeResponse response, ComplexTypeDeliveryException? error) =
                await SubscriptionServiceDelivery.ReceiveAsync(() =>
                    Session.SetMonitoringModeAsync(null, Id, monitoringMode, monitoredItemIds, ct))
                    .ConfigureAwait(false);

            ArrayOf<StatusCode> results = response.Results;
            ClientBase.ValidateResponse(results, monitoredItemIds);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, monitoredItemIds);

            // update results.
            var errors = new List<ServiceResult?>();
            bool noErrors = UpdateMonitoringMode(
                monitoredItems,
                errors,
                results,
                response.DiagnosticInfos,
                response.ResponseHeader,
                monitoringMode);

            // raise state changed event.
            m_changeMask |= SubscriptionChangeMask.ItemsModified;
            ChangesCompleted();

            error?.Rethrow();
            // return null list if no errors occurred.
            if (noErrors)
            {
                return null;
            }

            return errors;
        }

        /// <summary>
        /// Sets the triggering relationships for a monitored item in this subscription
        /// and tracks them for automatic restoration after reconnection.
        /// </summary>
        /// <param name="triggeringItem">The monitored item that will trigger other items.</param>
        /// <param name="linksToAdd">Monitored items to be reported when the triggering item changes.</param>
        /// <param name="linksToRemove">Monitored items to stop reporting when the triggering item changes.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>The response from the server.</returns>
        /// <exception cref="ArgumentNullException">Thrown when triggeringItem is null.</exception>
        /// <exception cref="ServiceResultException">Thrown when the operation fails.</exception>
        public async Task<SetTriggeringResponse> SetTriggeringAsync(
            MonitoredItem triggeringItem,
            ArrayOf<MonitoredItem> linksToAdd,
            ArrayOf<MonitoredItem> linksToRemove,
            CancellationToken ct = default)
        {
            if (triggeringItem == null)
            {
                throw new ArgumentNullException(nameof(triggeringItem));
            }

            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);

            if (!triggeringItem.Status.Created)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState,
                    "Triggering item has not been created on the server.");
            }

            // Convert monitored items to server IDs
            var serverIdsToAdd = new List<uint>();
            var clientHandlesToAdd = new List<uint>();
            foreach (MonitoredItem item in linksToAdd)
            {
                if (!item.Status.Created)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState,
                        $"Monitored item '{item.DisplayName}' has not been created on the server.");
                }
                serverIdsToAdd.Add(item.Status.Id);
                clientHandlesToAdd.Add(item.ClientHandle);
            }

            var serverIdsToRemove = new List<uint>();
            var clientHandlesToRemove = new List<uint>();
            foreach (MonitoredItem item in linksToRemove)
            {
                if (!item.Status.Created)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState,
                        $"Monitored item '{item.DisplayName}' has not been created on the server.");
                }
                serverIdsToRemove.Add(item.Status.Id);
                clientHandlesToRemove.Add(item.ClientHandle);
            }

            // Call the Session SetTriggering method
            uint operationLimit = Session.OperationLimits?.MaxMonitoredItemsPerCall ?? 0;
            ArrayOf<uint> additions = serverIdsToAdd;
            ArrayOf<uint> removals = serverIdsToRemove;
            (SetTriggeringResponse response, ComplexTypeDeliveryException? error) =
                await SubscriptionServiceDelivery.ReceiveAsync(() => Session.SetTriggeringAsync(
                    null, Id, triggeringItem.Status.Id, additions, removals, ct)).ConfigureAwait(false);

            ClientBase.ValidateResponse(response.AddResults, additions);
            ClientBase.ValidateResponse(response.RemoveResults, removals);
            // Update the triggering relationships for automatic restoration
            lock (m_cache)
            {
                foreach (var batch in SessionClientBatched.TriggeringBatches(additions.Count, removals.Count,
                    operationLimit))
                {
                    // Part 4 5.13.5.2 applies removals before additions within each physical request.
                    for (int i = batch.RemoveStart; i < batch.RemoveEnd; i++)
                    {
                        if (StatusCode.IsNotGood(response.RemoveResults[i]))
                        {
                            continue;
                        }
                        uint clientHandle = clientHandlesToRemove[i];
                        triggeringItem.TriggeredItems = triggeringItem.TriggeredItems.RemoveItem(clientHandle);
                        if (m_monitoredItems.TryGetValue(clientHandle, out MonitoredItem? triggeredItem) &&
                            triggeredItem.TriggeringItemId == triggeringItem.Status.Id)
                        {
                            triggeredItem.TriggeringItemId = 0;
                        }
                    }

                    for (int i = batch.AddStart; i < batch.AddEnd; i++)
                    {
                        if (StatusCode.IsNotGood(response.AddResults[i]))
                        {
                            continue;
                        }
                        uint clientHandle = clientHandlesToAdd[i];
                        if (!triggeringItem.TriggeredItems.Contains(clientHandle))
                        {
                            triggeringItem.TriggeredItems = triggeringItem.TriggeredItems.AddItem(clientHandle);
                        }
                        if (m_monitoredItems.TryGetValue(clientHandle, out MonitoredItem? triggeredItem))
                        {
                            triggeredItem.TriggeringItemId = triggeringItem.Status.Id;
                        }
                    }
                }
            }

            error?.Rethrow();
            return response;
        }

        /// <summary>
        /// Tells the server to refresh all conditions being monitored by the subscription.
        /// </summary>
        public async Task<bool> ConditionRefreshAsync(CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);

            try
            {
                await CallControlAsync(ObjectTypeIds.ConditionType, MethodIds.ConditionType_ConditionRefresh, ct, Id)
                    .ConfigureAwait(false);
                return true;
            }
            catch (ServiceResultException)
            {
                return false;
            }
        }

        /// <summary>
        /// Tells the server to refresh all conditions being monitored by the subscription for a specific
        /// monitoredItem for events.
        /// </summary>
        public async Task<bool> ConditionRefresh2Async(
            uint monitoredItemId,
            CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);

            try
            {
                await CallControlAsync(ObjectTypeIds.ConditionType, MethodIds.ConditionType_ConditionRefresh2,
                    ct, Id, monitoredItemId).ConfigureAwait(false);
                return true;
            }
            catch (ServiceResultException)
            {
                return false;
            }
        }

        /// <summary>
        /// Called after the subscription was transferred.
        /// </summary>
        /// <param name="session">The session to which the subscription is transferred.</param>
        /// <param name="id">Id of the transferred subscription.</param>
        /// <param name="availableSequenceNumbers">The available sequence numbers on the server.</param>
        /// <param name="ct">The cancellation token.</param>
        public async Task<bool> TransferAsync(
            ISession session,
            uint id,
            ArrayOf<uint> availableSequenceNumbers,
            CancellationToken ct = default)
        {
            // The caller may not have transferred anything to the session
            // (e.g. ReactivateSubscriptionsAsync adopts the session's own
            // subscriptions), so a failed adoption must never delete the
            // server subscription here.
            (bool transferred, _) = await TransferCoreAsync(
                session, id, availableSequenceNumbers, deleteOnDefinitiveFailure: false,
                hasTransferResult: !availableSequenceNumbers.IsEmpty, ct).ConfigureAwait(false);
            return transferred;
        }

        /// <summary>
        /// Transfers the subscription and returns only sequence numbers not claimed for republish.
        /// </summary>
        /// <param name="session">The session to which the subscription is transferred.</param>
        /// <param name="id">Id of the transferred subscription.</param>
        /// <param name="availableSequenceNumbers">The available sequence numbers on the server.</param>
        /// <param name="deleteOnDefinitiveFailure">Set only when the caller just
        /// moved the server subscription to <paramref name="session"/> with a
        /// TransferSubscriptions call. The server subscription is then deleted
        /// when it definitively cannot be adopted, so it does not live on as
        /// an orphan. Transient failures never delete it.</param>
        /// <param name="ct">The cancellation token.</param>
        internal Task<(bool Transferred, ArrayOf<uint> Acknowledgements)> TransferWithAcknowledgementsAsync(
            ISession session,
            uint id,
            ArrayOf<uint> availableSequenceNumbers,
            bool deleteOnDefinitiveFailure,
            CancellationToken ct)
        {
            // Unlike reactivation, TransferSubscriptions supplies an authoritative list even when empty.
            return TransferCoreAsync(
                session, id, availableSequenceNumbers, deleteOnDefinitiveFailure, hasTransferResult: true, ct);
        }

        private async Task<(bool Transferred, ArrayOf<uint> Acknowledgements)> TransferCoreAsync(
            ISession session,
            uint id,
            ArrayOf<uint> availableSequenceNumbers,
            bool deleteOnDefinitiveFailure,
            bool hasTransferResult,
            CancellationToken ct)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            var previousSession = Session as Session;
            List<AcknowledgementHandover> releasedAcknowledgements = [];
            bool sourceDetached = false;
            bool acknowledgementsHandedOver = false;
            if (Created)
            {
                // handle the case when the client has the subscription template and reconnects
                if (id != Id)
                {
                    return (false, default);
                }

                // remove default subscription template which was copied in Session.Create()
                var subscriptionsToRemove = session.Subscriptions
                    .Where(s => !s.Created && s.TransferId == Id)
                    .ToList();
                await session.RemoveSubscriptionsAsync(subscriptionsToRemove, ct)
                    .ConfigureAwait(false);

                // Detach and release while the previous engine is locked, so its Publish
                // completion cannot retire or report these acknowledgements in the gap.
                bool removed = previousSession != null &&
                    !ReferenceEquals(previousSession, session)
                    ? previousSession.RemoveTransferredSubscriptionForTransfer(
                        this,
                        out releasedAcknowledgements)
                    : Session?.RemoveTransferredSubscription(this) == true;
                if (!removed)
                {
                    m_logger.SubscriptionIdSubscriptionIdFailedRemoveTransferredSubscription(
                        Id,
                        Session?.SessionId);
                    return (false, default);
                }
                sourceDetached = previousSession != null &&
                    !ReferenceEquals(previousSession, session);

                // add transferred subscription to session
                try
                {
                    if (!session.AddSubscription(this))
                    {
                        m_logger.SubscriptionIdSubscriptionIdFailedAddTransferredSubscription(
                            Id,
                            session.SessionId);
                        if (sourceDetached &&
                            previousSession!.RestoreTransferredSubscription(this, releasedAcknowledgements))
                        {
                            sourceDetached = false;
                        }
                        else if (sourceDetached)
                        {
                            previousSession!.RetireReleasedAcknowledgements(releasedAcknowledgements);
                            acknowledgementsHandedOver = true;
                        }
                        return (false, default);
                    }
                }
                catch
                {
                    if (sourceDetached)
                    {
                        previousSession!.RetireReleasedAcknowledgements(releasedAcknowledgements);
                        acknowledgementsHandedOver = true;
                    }
                    throw;
                }
            }
            else
            {
                // handle the case when the client restarts and loads the saved subscriptions from storage
                (StatusCode status, ArrayOf<uint> serverHandles, ArrayOf<uint> clientHandles) =
                    await CallGetMonitoredItemsAsync(ct).ConfigureAwait(false);

                // The server must hold every item that was created, but items
                // that were never created (e.g. failed with BadNodeIdUnknown
                // before the state was saved) do not exist on the server. A
                // clone of a live subscription has no server ids at all, so
                // the created items only give the lower bound.
                int monitoredItemsCount;
                int createdItemsCount;
                lock (m_cache)
                {
                    monitoredItemsCount = m_monitoredItems.Count;
                    createdItemsCount = m_monitoredItems.Values.Count(item => item.Status.Created);
                }

                if (StatusCode.IsNotGood(status))
                {
                    m_logger.SubscriptionIdSubscriptionIdServerFailedRespondGetMonitoredItems(
                        Id,
                        Session?.SessionId);

                    // A transient error (timeout, busy server, lost
                    // connection) leaves the subscription in place for a
                    // retry, and a rejected subscription id cannot be
                    // adopted by any mapping.
                    if (!GetMonitoredItemsFallback.IsMethodUnavailable(status))
                    {
                        return (false, default);
                    }

                    // Otherwise the server does not provide a usable
                    // GetMonitoredItems, an optional method of ServerType
                    // (OPC 10000-5, 6.3.1 and 9.1), while the transfer itself
                    // already succeeded. A transfer keeps the item ids and
                    // client handles, which is why a client is expected to
                    // store them (OPC 10000-4, 6.8): the ids this client
                    // already knows (e.g. restored from a saved state) are as
                    // good as the answer of the method.
                    if (createdItemsCount > 0 || monitoredItemsCount == 0)
                    {
                        m_logger.SubscriptionIdUsingCachedHandlesAfterTransfer(
                            id,
                            status,
                            createdItemsCount,
                            session.SessionId);
                        (serverHandles, clientHandles) = GetCachedItemHandles();
                    }
                    else if (deleteOnDefinitiveFailure)
                    {
                        // Without server ids (a clone of a live subscription)
                        // the items can never be modified or deleted, and
                        // creating them again would duplicate them on the
                        // server. Replace the transferred subscription by a
                        // fresh one with the same items and client handles.
                        m_logger.SubscriptionIdRecreatingAfterTransfer(
                            id,
                            status,
                            session.SessionId);
                        return await RecreateTransferredSubscriptionAsync(session, id, ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        // Nothing was moved to the session by the caller, so
                        // its server subscription must not be replaced.
                        return (false, default);
                    }
                }
                if (serverHandles.Count != clientHandles.Count ||
                    serverHandles.Count > monitoredItemsCount ||
                    serverHandles.Count < createdItemsCount)
                {
                    // invalid state
                    m_logger.SubscriptionIdSubscriptionIdNumberMonitoredItemsClient(
                        Id,
                        serverHandles.Count,
                        monitoredItemsCount,
                        Session?.SessionId);

                    // When the caller just moved the server subscription to
                    // this session, nothing on the client owns it (Id stays
                    // 0), so it would live on and consume publish requests:
                    // delete it.
                    if (deleteOnDefinitiveFailure)
                    {
                        await DeleteTransferredSubscriptionAsync(session, id, ct).ConfigureAwait(false);
                    }
                    return (false, default);
                }

                // sets state to 'Created'
                Id = id;
                ClaimId();
                TransferItems(serverHandles, clientHandles, out IList<MonitoredItem> itemsToModify);

                await ModifyItemsAsync(ct).ConfigureAwait(false);
            }

            // add available sequence numbers to incoming
            ArrayOf<uint> acknowledgements;
            try
            {
                acknowledgements = ProcessTransferredSequenceNumbers(
                    session, availableSequenceNumbers, hasTransferResult);
                if (sourceDetached && releasedAcknowledgements.Count != 0)
                {
                    if (session is Session targetSession)
                    {
                        targetSession.HandOverAcknowledgements(
                            previousSession,
                            this,
                            releasedAcknowledgements,
                            availableSequenceNumbers,
                            acknowledgements);
                    }
                    else if (previousSession != null)
                    {
                        previousSession.RetireReleasedAcknowledgements(releasedAcknowledgements);
                    }
                    acknowledgementsHandedOver = true;
                }
            }
            catch
            {
                if (sourceDetached &&
                    !acknowledgementsHandedOver)
                {
                    previousSession!.RetireReleasedAcknowledgements(releasedAcknowledgements);
                    acknowledgementsHandedOver = true;
                }
                throw;
            }

            m_changeMask |= SubscriptionChangeMask.Transferred;
            ChangesCompleted();

            // Restore triggering relationships after subscription transfer
            await RestoreTriggeringAsync(ct).ConfigureAwait(false);

            StartKeepAliveTimer();
            m_messageWorkerEvent.Set();

            TraceState("TRANSFERRED ASYNC");

            return (true, acknowledgements);
        }

        /// <summary>
        /// Replaces a transferred server subscription whose items cannot be
        /// mapped by a newly created one with the same items and client
        /// handles. The notifications the server still queued for the old
        /// subscription are lost.
        /// </summary>
        private async Task<(bool Transferred, ArrayOf<uint> Acknowledgements)> RecreateTransferredSubscriptionAsync(
            ISession session,
            uint id,
            CancellationToken ct)
        {
            // Creating the replacement while the old subscription lives on
            // would deliver every notification twice.
            if (!await DeleteTransferredSubscriptionAsync(session, id, ct).ConfigureAwait(false))
            {
                return (false, default);
            }

            try
            {
                // Also restores the triggering relationships on the new items.
                await CreateForRecoveryAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                m_logger.SubscriptionIdFailedRecreateAfterTransfer(ex, id, session.SessionId);
                return (false, default);
            }

            TraceState("RECREATED AFTER TRANSFER");

            return (Created, default);
        }

        /// <summary>
        /// The server and client handles of the items this client already
        /// knows to exist on the server.
        /// </summary>
        private (ArrayOf<uint> ServerHandles, ArrayOf<uint> ClientHandles) GetCachedItemHandles()
        {
            lock (m_cache)
            {
                var serverHandles = new List<uint>(m_monitoredItems.Count);
                var clientHandles = new List<uint>(m_monitoredItems.Count);
                foreach (MonitoredItem monitoredItem in m_monitoredItems.Values)
                {
                    if (monitoredItem.Status.Created)
                    {
                        serverHandles.Add(monitoredItem.Status.Id);
                        clientHandles.Add(monitoredItem.ClientHandle);
                    }
                }
                return (serverHandles.ToArrayOf(), clientHandles.ToArrayOf());
            }
        }

        /// <summary>
        /// Best effort delete of a server subscription that was transferred
        /// to <paramref name="session"/> but could not be adopted, so it does
        /// not stay alive as an orphan for the lifetime of the session.
        /// Returns whether the server confirmed the delete.
        /// </summary>
        private async Task<bool> DeleteTransferredSubscriptionAsync(
            ISession session,
            uint id,
            CancellationToken ct)
        {
            try
            {
                (DeleteSubscriptionsResponse response, ComplexTypeDeliveryException? error) =
                    await SubscriptionServiceDelivery.ReceiveAsync(() =>
                        SubscriptionServiceDelivery.Control(session).DeleteSubscriptionsAsync(null, [id], ct))
                    .ConfigureAwait(false);
                if (error != null)
                {
                    m_logger.SubscriptionServiceDeliveryFailed(error, id, error.StatusCode);
                }
                StatusCode result = response?.Results.Count == 1
                    ? response.Results[0]
                    : StatusCodes.BadUnexpectedError;
                if (StatusCode.IsGood(result))
                {
                    return true;
                }
                m_logger.SubscriptionIdFailedDeleteTransferredSubscription(
                    new ServiceResultException(result),
                    id,
                    session.SessionId);
            }
            catch (Exception ex)
            {
                m_logger.SubscriptionIdFailedDeleteTransferredSubscription(
                    ex,
                    id,
                    session.SessionId);
            }
            return false;
        }

        /// <summary>
        /// Adds the notification message to internal cache.
        /// </summary>
        public void SaveMessageInCache(
            ArrayOf<uint> availableSequenceNumbers,
            NotificationMessage message)
        {
            SaveMessageInCache(availableSequenceNumbers, message, true, null, out _, null);
        }

        /// <summary>
        /// Adds the notification message to internal cache, with the acknowledgement scope the
        /// engine tracked when the message was received.
        /// </summary>
        /// <returns>Whether the session raises <see cref="ISession.Notification"/> with
        /// the message: only when a handler was attached when it was saved.</returns>
        internal bool SaveMessageInCache(
            ArrayOf<uint> availableSequenceNumbers,
            NotificationMessage message,
            AcknowledgementScope? acknowledgementScope,
            INotificationDelivery? delivery = null)
        {
            SaveMessageInCache(
                availableSequenceNumbers, message, true, acknowledgementScope, out bool raiseNotification, delivery);
            return raiseNotification;
        }

        /// <summary>
        /// Adds a notification message received in a Republish response to
        /// the internal cache. A Republish response carries no available
        /// sequence numbers, so the ones from the last Publish response are
        /// kept: otherwise every other missing message would be given up
        /// while the server still holds it.
        /// </summary>
        /// <returns>Whether the session raises <see cref="ISession.Notification"/> with
        /// the message: only when a handler was attached when it was saved.</returns>
        internal bool SaveRepublishedMessageInCache(
            NotificationMessage message,
            AcknowledgementScope? acknowledgementScope = null,
            INotificationDelivery? delivery = null)
        {
            SaveMessageInCache(default, message, false, acknowledgementScope, out bool raiseNotification, delivery);
            return raiseNotification;
        }

        /// <summary>
        /// Adds a notification message received in a Republish response to the
        /// internal cache when the subscription is still in the lifetime the
        /// Republish was requested for. A subscription deleted or recreated
        /// meanwhile does not take a message of its former lifetime.
        /// </summary>
        /// <param name="message">The message.</param>
        /// <param name="requiredScope">The lifetime the Republish was requested for.</param>
        /// <param name="raiseNotification">Whether the session raises
        /// <see cref="ISession.Notification"/> with the message: only when a handler was
        /// attached when it was saved.</param>
        /// <param name="delivery">The receiving session's optional delivery policy.</param>
        /// <returns><c>true</c> when the message was taken.</returns>
        internal bool TrySaveRepublishedMessageInCache(
            NotificationMessage message,
            AcknowledgementScope requiredScope,
            out bool raiseNotification,
            INotificationDelivery? delivery = null)
        {
            return SaveMessageInCache(
                default, message, false, requiredScope, out raiseNotification, delivery, requiredScope);
        }

        /// <summary>
        /// Adds a received message to the cache of messages waiting for dispatch.
        /// </summary>
        /// <param name="availableSequenceNumbers">The sequence numbers the server holds.</param>
        /// <param name="message">The received message.</param>
        /// <param name="updateAvailableSequenceNumbers">Whether to replace the available
        /// sequence numbers.</param>
        /// <param name="acknowledgementScope">The scope the engine tracked the acknowledgement
        /// with, or <c>null</c> to capture the current one. Delivered notifications carry the
        /// same handle.</param>
        /// <param name="raiseNotification">Whether the session raises
        /// <see cref="ISession.Notification"/> with the message. Decided here, per
        /// message: a handler attached later must not get a message whose buffers the
        /// subscription can already have returned.</param>
        /// <param name="delivery">The receiving session's optional delivery policy.</param>
        /// <param name="requiredScope">The lifetime the subscription must still be in
        /// for the message to be taken, or <c>null</c> to take it in any lifetime.</param>
        /// <returns><c>false</c> when the subscription left the required lifetime.</returns>
        private bool SaveMessageInCache(
            ArrayOf<uint> availableSequenceNumbers,
            NotificationMessage message,
            bool updateAvailableSequenceNumbers,
            AcknowledgementScope? acknowledgementScope,
            out bool raiseNotification,
            INotificationDelivery? delivery,
            AcknowledgementScope? requiredScope = null)
        {
            PublishStateChangedEventHandler? callback = null;
            PublishStateChangedEventHandler? lostCallback = null;
            bool messagesLost = false;
            raiseNotification = false;

            lock (m_cache)
            {
                if (requiredScope != null && !requiredScope.Equals(GetAcknowledgementScope()))
                {
                    return false;
                }
                if (updateAvailableSequenceNumbers)
                {
                    m_availableSequenceNumbers = availableSequenceNumbers;
                }

                if (message == null)
                {
                    return true;
                }

                // The session raises Notification with this message after it is saved,
                // when a handler is attached now. The mark stays with the subscription,
                // also when it moves to another session.
                if (delivery == null && Session is Session { RequiresMaterializedNotifications: true } owner)
                {
                    delivery = owner.GetNotificationDelivery();
                }
                if (delivery is not { RequiresMaterializedNotifications: true } || message.NotificationData.Count == 0)
                {
                    delivery = null;
                }
                bool notifySession = Session is not Session { NotificationHandlerAttached: false };
                if (notifySession && delivery == null)
                {
                    m_messagesHandedOut = true;
                    raiseNotification = true;
                }

                // check if a publish error was previously reported.
                if (PublishingStopped)
                {
                    callback = m_PublishStatusChanged;
                    TraceState("PUBLISHING RECOVERED");
                }

                DateTime now = m_timeProvider.GetUtcNow().UtcDateTime;
                Interlocked.Exchange(ref m_lastNotificationTime, now.Ticks);

                long monotonicTimestamp = m_timeProvider.GetTimestamp();
                m_lastNotificationTimestamp = monotonicTimestamp;

                // create queue for the first time.
                m_incomingMessages ??= new LinkedList<IncomingMessage>();

                // A late copy of a message that was already processed or given
                // up (the original Publish response racing its Republish, or a
                // message arriving after its placeholder expired) has no entry
                // any more. Creating one would deliver it a second time and
                // fill placeholders for messages that were already processed.
                if (message.SequenceNumber != 0 &&
                    !m_resyncLastSequenceNumberProcessed &&
                    !IsNewerSequenceNumber(message.SequenceNumber, m_lastSequenceNumberProcessed) &&
                    FindEntry(message.SequenceNumber) == null)
                {
                    if (delivery != null)
                    {
                        ReleaseUndeliveredMessage(message);
                    }
                    m_logger.SubscriptionIdIgnoredAlreadyProcessedSequenceNumber(
                        Id,
                        message.SequenceNumber,
                        m_lastSequenceNumberProcessed,
                        Session?.SessionId);
                }
                else
                {
                    // find or create an entry for the incoming sequence number.
                    IncomingMessage newEntry = FindOrCreateEntry(now, monotonicTimestamp, message.SequenceNumber);

                    // check for keep alive, and never hand a message that was
                    // already processed to the worker again.
                    if (message.NotificationData.Count > 0 && !newEntry.Processed)
                    {
                        if (newEntry.Delivery != null &&
                            newEntry.Message != null &&
                            !ReferenceEquals(newEntry.Message, message))
                        {
                            ReleaseUndeliveredMessage(newEntry.Message);
                        }
                        newEntry.Message = message;
                        newEntry.Delivery = delivery;
                        if (delivery != null)
                        {
                            newEntry.NotifySession = notifySession;
                            newEntry.Claim = IdClaim;
                        }
                        newEntry.IsRepublishResponse = !updateAvailableSequenceNumbers;
                        newEntry.SavedDuringTransfer = Volatile.Read(ref m_transfersInProgress) != 0;
                        newEntry.TransferGeneration = Volatile.Read(ref m_transferGeneration);
                        newEntry.AcknowledgementScope =
                            acknowledgementScope != null && ReferenceEquals(acknowledgementScope.Owner, this)
                                ? acknowledgementScope
                                : null;
                    }
                    else if (delivery != null)
                    {
                        ReleaseUndeliveredMessage(message);
                    }
                }

                IncomingMessage entry;

                // fill in any gaps in the queue
                LinkedListNode<IncomingMessage>? node = m_incomingMessages.First;
                // While the last processed sequence number has not been
                // resynchronised with the server (transfer / restore from
                // storage) there is no known predecessor to fill towards: the
                // loop below would otherwise insert one placeholder per
                // sequence number from 1 up to the server's current one -
                // millions of them for a long-lived subscription.
                if (node is not null &&
                    !m_resyncLastSequenceNumberProcessed &&
                    IsNewerSequenceNumber(node.Value.SequenceNumber, m_lastSequenceNumberProcessed))
                {
                    LinkedListNode<IncomingMessage> currentNode = node;
                    uint expectedSequenceNumber = NextSequenceNumber(m_lastSequenceNumberProcessed);
                    uint gap = ForwardSequenceGap(expectedSequenceNumber, node.Value.SequenceNumber);
                    if (gap > kMaxSequenceNumberGap)
                    {
                        m_lastSequenceNumberProcessed = node.Value.SequenceNumber == 1
                            ? uint.MaxValue
                            : node.Value.SequenceNumber - 1;
                        m_logger.SubscriptionIdSubscriptionIdResyncedLastSequenceNumber(
                            Id,
                            m_lastSequenceNumberProcessed,
                            Session?.SessionId);
                    }
                    else
                    {
                        for (uint i = node.Value.SequenceNumber; i != expectedSequenceNumber;)
                        {
                            i = i == 1 ? uint.MaxValue : i - 1;
                            var placeholder = new IncomingMessage
                            {
                                SequenceNumber = i,
                                Timestamp = now,
                                MonotonicTimestamp = monotonicTimestamp
                            };
                            currentNode = m_incomingMessages.AddBefore(currentNode, placeholder);

                            m_logger.SessionSessionIdSubscriptionSubscriptionNameSubscriptionIdAdded(
                                Session?.SessionId,
                                DisplayName,
                                Id,
                                placeholder.SequenceNumber);
                        }
                    }
                }

                while (node != null)
                {
                    entry = node.Value;
                    LinkedListNode<IncomingMessage>? next = node.Next;
                    uint expectedSequenceNumber = NextSequenceNumber(entry.SequenceNumber);

                    if (next != null &&
                        next.Value.SequenceNumber != expectedSequenceNumber &&
                        IsNewerSequenceNumber(next.Value.SequenceNumber, entry.SequenceNumber))
                    {
                        uint gap = ForwardSequenceGap(expectedSequenceNumber, next.Value.SequenceNumber);
                        if (gap > kMaxSequenceNumberGap)
                        {
                            uint predecessor = next.Value.SequenceNumber == 1
                                ? uint.MaxValue
                                : next.Value.SequenceNumber - 1;
                            if (IsNewerSequenceNumber(predecessor, m_lastSequenceNumberProcessed))
                            {
                                m_lastSequenceNumberProcessed = predecessor;
                                m_logger.SubscriptionIdSubscriptionIdResyncedLastSequenceNumber(
                                    Id,
                                    m_lastSequenceNumberProcessed,
                                    Session?.SessionId);
                            }
                        }
                        else
                        {
                            var placeholder = new IncomingMessage
                            {
                                SequenceNumber = expectedSequenceNumber,
                                Timestamp = now,
                                MonotonicTimestamp = monotonicTimestamp
                            };
                            node = m_incomingMessages.AddAfter(node, placeholder);
                            continue;
                        }
                    }

                    node = next;
                }

                // clean out processed values.
                RemoveResolvedIncomingMessages();

                // Bound the queue. Entries stay queued behind the oldest one that is
                // neither processed nor given up, for example a message the server
                // keeps listing as available while its Republish fails, or messages
                // that arrive while the message worker is stopped or its callback
                // stalls. Past the limit the oldest entries are given up, as if their
                // recovery had expired, and the application is told.
                while (m_incomingMessages.Count > kMaxIncomingMessages)
                {
                    entry = m_incomingMessages.First!.Value;
                    if (!entry.Processed)
                    {
                        if (entry.Delivery != null && entry.Message != null)
                        {
                            ReleaseUndeliveredMessage(entry.Message);
                        }
                        m_logger.SubscriptionIdSubscriptionIdSkippingPublishResponseSequenceNumber(
                            Id,
                            entry.SequenceNumber,
                            Session?.SessionId);
                        messagesLost = true;
                    }
                    if (IsNewerSequenceNumber(entry.SequenceNumber, m_lastSequenceNumberProcessed))
                    {
                        m_lastSequenceNumberProcessed = entry.SequenceNumber;
                    }
                    m_incomingMessages.RemoveFirst();
                }
                if (messagesLost)
                {
                    lostCallback = m_PublishStatusChanged;
                }
            }

            // send notification that publishing received a keep alive or has to republish.
            PublishingStateChanged(callback, PublishStateChangedMask.Recovered);
            if (messagesLost)
            {
                PublishingStateChanged(lostCallback, PublishStateChangedMask.MessagesLost);
            }

            // process messages.
            m_messageWorkerEvent.Set();
            return true;
        }

        /// <summary>
        /// Removes the entries at the head of the incoming queue that are processed
        /// or whose recovery was given up. The caller holds the cache lock.
        /// </summary>
        private void RemoveResolvedIncomingMessages()
        {
            LinkedListNode<IncomingMessage>? node = m_incomingMessages?.First;

            while (node != null)
            {
                IncomingMessage entry = node.Value;
                LinkedListNode<IncomingMessage>? next = node.Next;

                // can only pull off processed or expired or missing messages.
                if (entry.Materializing ||
                    entry.RepublishInProgress ||
                    (!entry.Processed &&
                        (entry.Delivery != null ||
                            !entry.Republished ||
                            (entry.RepublishStatus == StatusCodes.Good &&
                                m_timeProvider.GetElapsedTime(entry.MonotonicTimestamp)
                                    .TotalMilliseconds <= kRepublishMessageExpiredTimeout))))
                {
                    break;
                }

                if (next != null)
                {
                    //If the message being removed is supposed to be the next message, advance it to release anything waiting on it to be processed
                    if (entry.SequenceNumber == NextSequenceNumber(m_lastSequenceNumberProcessed))
                    {
                        if (!entry.Processed)
                        {
                            m_logger.SubscriptionIdSubscriptionIdSkippingPublishResponseSequenceNumber(
                                Id,
                                entry.SequenceNumber,
                                Session?.SessionId);
                        }

                        m_lastSequenceNumberProcessed = entry.SequenceNumber;
                    }

                    m_incomingMessages!.Remove(node);
                }

                node = next;
            }
        }

        /// <summary>
        /// Whether the incoming queue can take another message, together with a
        /// full sequence gap of placeholders, without giving up an entry.
        /// </summary>
        internal bool HasIncomingRoom()
        {
            lock (m_cache)
            {
                if (m_incomingMessages == null)
                {
                    return true;
                }
                RemoveResolvedIncomingMessages();
                return m_incomingMessages.Count < kMaxIncomingMessages - (int)kMaxSequenceNumberGap;
            }
        }

        /// <summary>
        /// Waits until the incoming queue has room for another message. A message is
        /// acknowledged when it is saved, so it must not be saved into a queue that
        /// would give up older messages to take it. A subscription whose callback
        /// stalls holds back the publish worker this way, but only while
        /// <paramref name="waitPolicy"/> lets that worker wait.
        /// </summary>
        /// <param name="waitPolicy">Decides whether the caller may wait.</param>
        /// <param name="ct">Cancels the wait.</param>
        /// <returns><c>false</c> when the queue is full and the caller may not
        /// wait: the message must then be left unacknowledged on the server, which
        /// keeps it for Republish.</returns>
        internal async ValueTask<bool> WaitForIncomingRoomAsync(
            Subscriptions.IIngressWaitPolicy? waitPolicy,
            CancellationToken ct)
        {
            if (HasIncomingRoom())
            {
                return true;
            }
            if (waitPolicy != null && !waitPolicy.TryEnterWait())
            {
                return false;
            }
            try
            {
                while (!HasIncomingRoom())
                {
                    Task? worker = m_messageWorkerTask;
                    if (m_disposed || worker == null || worker.IsCompleted)
                    {
                        // Nothing drains the queue; saving bounds it.
                        return true;
                    }
                    // The message worker signals after each batch. Entries whose
                    // recovery expires leave without a signal, so check again
                    // after a while.
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(kIncomingRoomPollInterval);
                    try
                    {
                        await m_incomingRoomEvent.WaitAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                    }
                }
                // Several workers can wait; pass the signal on.
                m_incomingRoomEvent.Set();
                return true;
            }
            finally
            {
                waitPolicy?.ExitWait();
            }
        }

        /// <summary>
        /// Get the number of outstanding message workers
        /// </summary>
        public int OutstandingMessageWorkers => m_outstandingMessageWorkers;

        /// <summary>
        /// Adds an item to the subscription.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="monitoredItem"/> is <c>null</c>.</exception>
        public void AddItem(MonitoredItem monitoredItem)
        {
            if (monitoredItem == null)
            {
                throw new ArgumentNullException(nameof(monitoredItem));
            }

            lock (m_cache)
            {
                if (!m_monitoredItems.TryAdd(monitoredItem.ClientHandle, monitoredItem))
                {
                    return;
                }
                monitoredItem.Subscription = this;
            }

            m_changeMask |= SubscriptionChangeMask.ItemsAdded;
            ChangesCompleted();
        }

        /// <summary>
        /// Adds items to the subscription.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="monitoredItems"/> is <c>null</c>.</exception>
        public void AddItems(IEnumerable<MonitoredItem> monitoredItems)
        {
            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }

            bool added = false;

            lock (m_cache)
            {
                foreach (MonitoredItem monitoredItem in monitoredItems)
                {
                    if (m_monitoredItems.TryAdd(monitoredItem.ClientHandle, monitoredItem))
                    {
                        monitoredItem.Subscription = this;
                        added = true;
                    }
                }
            }

            if (added)
            {
                m_changeMask |= SubscriptionChangeMask.ItemsAdded;
                ChangesCompleted();
            }
        }

        /// <summary>
        /// Removes an item from the subscription.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="monitoredItem"/> is <c>null</c>.</exception>
        public void RemoveItem(MonitoredItem monitoredItem)
        {
            if (monitoredItem == null)
            {
                throw new ArgumentNullException(nameof(monitoredItem));
            }

            lock (m_cache)
            {
                if (!m_monitoredItems.TryRemove(monitoredItem.ClientHandle, out _))
                {
                    return;
                }

                // cleared first: a dispatch that saves a value in the item after the
                // last message is read here sees it (KeepLastMessageIfDetached).
                monitoredItem.Subscription = null;
                KeepLastMessageOfDetachedItem(monitoredItem);
                if (monitoredItem.Status.Created)
                {
                    m_deletedItems.Add(monitoredItem);
                }
            }

            m_changeMask |= SubscriptionChangeMask.ItemsRemoved;
            ChangesCompleted();
        }

        /// <summary>
        /// Removes items from the subscription.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="monitoredItems"/> is <c>null</c>.</exception>
        public void RemoveItems(IEnumerable<MonitoredItem> monitoredItems)
        {
            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }

            bool changed = false;

            lock (m_cache)
            {
                foreach (MonitoredItem monitoredItem in monitoredItems)
                {
                    if (m_monitoredItems.TryRemove(monitoredItem.ClientHandle, out _))
                    {
                        // cleared first, see RemoveItem.
                        monitoredItem.Subscription = null;
                        KeepLastMessageOfDetachedItem(monitoredItem);

                        if (monitoredItem.Status.Created)
                        {
                            m_deletedItems.Add(monitoredItem);
                        }

                        changed = true;
                    }
                }
            }

            if (changed)
            {
                m_changeMask |= SubscriptionChangeMask.ItemsRemoved;
                ChangesCompleted();
            }
        }

        /// <summary>
        /// Returns the monitored item identified by the client handle.
        /// </summary>
        public MonitoredItem? FindItemByClientHandle(uint clientHandle)
        {
            lock (m_cache)
            {
                if (m_monitoredItems.TryGetValue(clientHandle, out MonitoredItem? monitoredItem))
                {
                    return monitoredItem;
                }

                return null;
            }
        }

        /// <summary>
        /// Call the ResendData method on the server for this subscription.
        /// </summary>
        public async Task<bool> ResendDataAsync(CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(true);
            try
            {
                await CallControlAsync(ObjectIds.Server, MethodIds.Server_ResendData, ct, Id)
                    .ConfigureAwait(false);
                return true;
            }
            catch (ServiceResultException sre)
            {
                m_logger.SubscriptionIdSubscriptionIdFailedCallResendDataServer(
                    sre,
                    Id);
            }
            return false;
        }

        /// <summary>
        /// Call the GetMonitoredItems method on the server.
        /// </summary>
        public async Task<(
            bool,
            ArrayOf<uint>,
            ArrayOf<uint>
            )> GetMonitoredItemsAsync(CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            (StatusCode status, ArrayOf<uint> serverHandles, ArrayOf<uint> clientHandles) =
                await CallGetMonitoredItemsAsync(ct).ConfigureAwait(false);
            return (StatusCode.IsGood(status), serverHandles, clientHandles);
        }

        /// <summary>
        /// Calls GetMonitoredItems and keeps the status of a failed call, so
        /// a transient error can be told apart from a definitive one.
        /// </summary>
        private async Task<(
            StatusCode Status,
            ArrayOf<uint> ServerHandles,
            ArrayOf<uint> ClientHandles
            )> CallGetMonitoredItemsAsync(CancellationToken ct)
        {
            VerifySession();
            try
            {
                ArrayOf<Variant> outputArguments = await CallControlAsync(
                    ObjectIds.Server, MethodIds.Server_GetMonitoredItems, ct, TransferId).ConfigureAwait(false);
                if (outputArguments.Count == 2 &&
                    outputArguments[0].TryGetValue(out ArrayOf<uint> serverHandles) &&
                    outputArguments[1].TryGetValue(out ArrayOf<uint> clientHandles) &&
                    serverHandles.Count == clientHandles.Count)
                {
                    return (StatusCodes.Good, serverHandles, clientHandles);
                }

                // The server answered, but not with two handle arrays of the
                // same length.
                return (StatusCodes.BadTypeMismatch, default, default);
            }
            catch (ServiceResultException sre)
            {
                m_logger.SubscriptionIdSubscriptionIdFailedCallGetMonitoredItemsServer(
                    sre,
                    Id,
                    Session?.SessionId);
                return (sre.StatusCode, default, default);
            }
        }

        /// <summary>
        /// Set the subscription to durable.
        /// </summary>
        public async Task<(bool, uint)> SetSubscriptionDurableAsync(
            uint lifetimeInHours,
            CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            uint revisedLifetimeInHours = lifetimeInHours;
            VerifySession();

            try
            {
                ArrayOf<Variant> outputArguments = await CallControlAsync(
                    ObjectIds.Server, MethodIds.Server_SetSubscriptionDurable, ct, Id, lifetimeInHours)
                    .ConfigureAwait(false);

                if (outputArguments.Count == 1 && outputArguments[0].TryGetValue(out uint revised))
                {
                    return (true, revised);
                }
            }
            catch (ServiceResultException sre)
            {
                m_logger.SubscriptionIdSubscriptionIdFailedCallSetSubscriptionDurableServer(
                    sre,
                    Id,
                    Session?.SessionId);
            }

            return (false, revisedLifetimeInHours);
        }

        /// <summary>
        /// Finishes binding items and publishing before reporting local errors during recovery.
        /// </summary>
        /// <param name="ct">Cancels service operations.</param>
        internal async Task CreateForRecoveryAsync(CancellationToken ct)
        {
            try
            {
                await CreateCoreAsync(recovering: true, ct).ConfigureAwait(false);
            }
            catch (ComplexTypeDeliveryException ex) when (Created &&
                ex.Response is CreateSubscriptionResponse or CreateMonitoredItemsResponse or SetPublishingModeResponse)
            {
                m_logger.SubscriptionServiceDeliveryFailed(ex, Id, ex.StatusCode);
            }
        }

        /// <summary>
        /// Updates the available sequence numbers and queues after transfer.
        /// </summary>
        /// <remarks>
        /// If <see cref="RepublishAfterTransfer"/> is set to <c>true</c>, sequence numbers
        /// are queued for republish, otherwise ack may be sent.
        /// </remarks>
        /// <param name="target">The session that now owns the retransmission queue.</param>
        /// <param name="availableSequenceNumbers">The list of available sequence
        /// numbers on the server.</param>
        /// <param name="hasTransferResult">Whether the server supplied a retransmission queue inventory.</param>
        private ArrayOf<uint> ProcessTransferredSequenceNumbers(
            ISession target, ArrayOf<uint> availableSequenceNumbers, bool hasTransferResult)
        {
            lock (m_cache)
            {
                // reset incoming state machine and clear cache
                m_lastSequenceNumberProcessed = 0;
                m_resyncLastSequenceNumberProcessed = true;
                m_republishGeneration++;
                ArrayOf<uint> acknowledgements = availableSequenceNumbers;
                Dictionary<uint, IncomingMessage>? undelivered = null;
                if (m_incomingMessages != null)
                {
                    foreach (IncomingMessage entry in m_incomingMessages)
                    {
                        if (entry.RepublishInProgress || entry.RepublishFailures != 0)
                        {
                            entry.RepublishInProgress = false;
                            entry.Republished = false;
                            entry.RepublishStatus = default;
                            entry.RepublishFailures = 0;
                        }
                        if (hasTransferResult &&
                            entry.Delivery != null &&
                            (entry.Materializing || entry.Message != null) &&
                            entry.Claim == IdClaim)
                        {
                            entry.HasTransferResult = true;
                            entry.RepublishOwner = null;
                            (undelivered ??= [])[entry.SequenceNumber] = entry;
                        }
                    }
                }

                if (!availableSequenceNumbers.IsEmpty && RepublishAfterTransfer)
                {
                    // create queue for the first time.
                    m_incomingMessages ??= new LinkedList<IncomingMessage>();
                    var availableSequenceNumberList = availableSequenceNumbers.ToList();

                    // The server may return the tail out of order and across the rollover to 1.
                    uint lastSequenceNumberToRepublish = 0;
                    foreach (uint sequenceNumber in availableSequenceNumberList)
                    {
                        if (IsNewerSequenceNumber(sequenceNumber, lastSequenceNumberToRepublish))
                        {
                            lastSequenceNumberToRepublish = sequenceNumber;
                        }
                    }
                    m_lastSequenceNumberProcessed = NextSequenceNumber(lastSequenceNumberToRepublish);

                    // only republish consecutive sequence numbers
                    // triggers the republish mechanism immediately,
                    // if event is in the past
                    DateTime now = m_timeProvider.GetUtcNow().UtcDateTime.AddMilliseconds(-RepublishMessageTimeout * 2);
                    long backdatedTimestamp = m_timeProvider.GetTimestamp() -
                        (long)(TimeSpan.FromMilliseconds(RepublishMessageTimeout * 2).TotalSeconds *
                            m_timeProvider.TimestampFrequency);
                    int republishMessages = 0;
                    while (lastSequenceNumberToRepublish != 0 &&
                        availableSequenceNumberList.Contains(lastSequenceNumberToRepublish))
                    {
                        if (m_incomingMessages.Count >= kMaxIncomingMessages)
                        {
                            // The queue keeps its bound: the older messages stay
                            // in the acknowledgement list and are released
                            // instead of republished.
                            break;
                        }
                        IncomingMessage? existing = FindEntry(lastSequenceNumberToRepublish);
                        if (existing == null || (!existing.Processed && existing.Message == null))
                        {
                            IncomingMessage entry = FindOrCreateEntry(
                                now,
                                backdatedTimestamp,
                                lastSequenceNumberToRepublish);
                            entry.Republished = false;
                            entry.RepublishStatus = default;
                            entry.RepublishImmediately = true;
                            // Only messages requiring replay are removed from the acknowledgement list.
                            availableSequenceNumberList.Remove(lastSequenceNumberToRepublish);
                            republishMessages++;
                        }
                        lastSequenceNumberToRepublish = lastSequenceNumberToRepublish == 1
                            ? uint.MaxValue
                            : lastSequenceNumberToRepublish - 1;
                    }

                    m_logger.SubscriptionIdSubscriptionIdRepublishingCountMessagesNext(
                        Id,
                        republishMessages,
                        m_lastSequenceNumberProcessed,
                        Session?.SessionId);
                    // The worker already owns these slots. Do not schedule a second dispatch or let
                    // the new session acknowledge the only remaining copy before conversion completes.
                    if (undelivered != null)
                    {
                        availableSequenceNumberList.RemoveAll(sequence =>
                        {
                            if (!undelivered.TryGetValue(sequence, out IncomingMessage? entry))
                            {
                                return false;
                            }
                            entry.RepublishOwner = target;
                            return true;
                        });
                    }
                    acknowledgements = availableSequenceNumberList.ToArrayOf();
                }

                // save available sequence numbers
                m_availableSequenceNumbers = availableSequenceNumbers;
                return acknowledgements;
            }
        }

        /// <summary>
        /// Starts a timer to ensure publish requests are sent frequently enough
        /// to detect network interruptions.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        private void StartKeepAliveTimer()
        {
            // stop the publish timer.
            lock (m_cache)
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(
                        nameof(Subscription),
                        "Starting keep alive timer on disposed subscription");
                }
                bool startPublishing = false;
                int oldKeepAliveInterval = m_keepAliveInterval;
                m_keepAliveInterval = CalculateKeepAliveInterval();

                // don`t create new KeepAliveTimer if interval did not change and timers are still running
                if (oldKeepAliveInterval != m_keepAliveInterval || m_publishTimer == null)
                {
                    m_publishTimer?.Dispose();
                    m_publishTimer = null;
                    Interlocked.Exchange(ref m_lastNotificationTime, m_timeProvider.GetUtcNow().UtcDateTime.Ticks);
                    m_lastNotificationTimestamp = m_timeProvider.GetTimestamp();
                    m_publishTimer = m_timeProvider.CreateTimer(
                        OnKeepAlive,
                        m_keepAliveInterval,
                        TimeSpan.FromMilliseconds(m_keepAliveInterval),
                        TimeSpan.FromMilliseconds(m_keepAliveInterval));
                    startPublishing = true;
                }

                if (m_messageWorkerTask == null || m_messageWorkerTask.IsCompleted)
                {
                    m_messageWorkerCts?.Dispose();
                    m_messageWorkerCts = new CancellationTokenSource();
                    CancellationToken ct = m_messageWorkerCts.Token;
                    m_messageWorkerTask = Task
                        .Factory.StartNew(
                            () => PublishResponseMessageWorkerAsync(ct),
                            ct,
                            TaskCreationOptions.LongRunning,
                            TaskScheduler.Default)
                        .Unwrap();
                    startPublishing = true;
                }

                if (!startPublishing)
                {
                    return;
                }
            }

            // start publishing. Fill the queue.
            Session?.StartPublishing(BeginPublishTimeout(), false);
        }

        /// <summary>
        /// Checks if a notification has arrived. Sends a publish if it has not.
        /// </summary>
        private void OnKeepAlive(object? state)
        {
            if (!PublishingStopped)
            {
                return;
            }

            // The PublishStatusChanged handlers run on the timer callback.
            // Disposing the timer waits for its running callbacks, so a
            // Dispose from such a handler must take the non-blocking path.
            bool dispatchContext = m_dispatchContext.Value;
            m_dispatchContext.Value = true;
            try
            {
                HandleOnKeepAliveStopped();
            }
            finally
            {
                m_dispatchContext.Value = dispatchContext;
            }
        }

        /// <summary>
        /// Handles callback if publishing stopped. Sends a publish.
        /// </summary>
        private void HandleOnKeepAliveStopped()
        {
            // check if a publish has arrived.
            PublishStateChangedEventHandler? callback = m_PublishStatusChanged;
            ISession? session = Session;

            Interlocked.Increment(ref m_publishLateCount);

            if (session != null &&
                session.Connected &&
                !session.Reconnecting &&
                !session.KeepAliveStopped)
            {
                TraceState("PUBLISHING STOPPED");

                PublishingStateChanged(callback,
                    PublishStateChangedMask.Stopped);

                // The handler may have disposed the subscription or its
                // session; the timer no longer waits for this callback then.
                if (m_disposed)
                {
                    return;
                }

                // try to send a publish to recover stopped publishing.
                session.BeginPublish(BeginPublishTimeout());
            }
            else
            {
                PublishingStateChanged(callback,
                    PublishStateChangedMask.Stopped |
                    PublishStateChangedMask.SessionNotConnected);
            }
        }

        /// <summary>
        /// Publish response worker task for the subscriptions.
        /// </summary>
        private async Task PublishResponseMessageWorkerAsync(CancellationToken ct)
        {
            m_logger.SubscriptionIdSubscriptionIdPublishTaskTaskIdX8(
                Id,
                Task.CurrentId,
                Session?.SessionId);

            // The whole worker flow is the dispatch context: nothing between
            // messages reads the flag, and the async method builder restores
            // the caller's context, so set it once instead of allocating a
            // new ExecutionContext twice per message.
            m_dispatchContext.Value = true;
            try
            {
                bool orderedGap = false;
                while (!ct.IsCancellationRequested && !m_disposed)
                {
                    if (orderedGap)
                    {
                        // A quiet subscription may never produce another message to trigger
                        // recovery of the hole in front of an ordered delivery.
                        using CancellationTokenSource timeout = m_timeProvider.CreateCancellationTokenSource(
                            TimeSpan.FromMilliseconds(RepublishMessageTimeout));
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                        try
                        {
                            await m_messageWorkerEvent.WaitAsync(wait.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                        }
                    }
                    else
                    {
                        await m_messageWorkerEvent.WaitAsync(ct).ConfigureAwait(false);
                    }
                    orderedGap = await OnMessageReceivedAsync(orderedGap, ct).ConfigureAwait(false);
                    m_incomingRoomEvent.Set();
                }
            }
            catch (ObjectDisposedException)
            {
                // intentionally fall through
            }
            catch (OperationCanceledException)
            {
                // intentionally fall through
            }
            catch (Exception e)
            {
                m_logger.SubscriptionIdSubscriptionIdPublishWorkerTaskTaskId(
                    e,
                    Id,
                    Task.CurrentId,
                    Session?.SessionId);
                return;
            }

            m_logger.SubscriptionIdSubscriptionIdPublishTaskTaskIdX82(
                Id,
                Task.CurrentId,
                Session?.SessionId);
        }

        /// <summary>
        /// Dumps the current state of the session queue.
        /// </summary>
        internal void TraceState(string context)
        {
            m_eventLogger.ClientEventSubscriptionState(
                context,
                Id,
                new DateTime(m_lastNotificationTime),
                Session?.GoodPublishRequestCount ?? 0,
                CurrentPublishingInterval,
                CurrentKeepAliveCount,
                CurrentPublishingEnabled,
                MonitoredItemCount,
                Session?.SessionId);
        }

        /// <summary>
        /// Calculate the timeout of a publish request.
        /// </summary>
        private int BeginPublishTimeout()
        {
            // multiply in long: three keep-alive intervals of more than about
            // 8.3 days overflow an int.
            return Math.Max(
                (int)Math.Min(3L * m_keepAliveInterval, int.MaxValue),
                MinKeepAliveTimerInterval);
        }

        /// <summary>
        /// Update the subscription with the given revised settings.
        /// </summary>
        private void ModifySubscription(
            double revisedPublishingInterval,
            uint revisedKeepAliveCount,
            uint revisedLifetimeCounter)
        {
            CreateOrModifySubscription(
                false,
                0,
                revisedPublishingInterval,
                revisedKeepAliveCount,
                revisedLifetimeCounter);
        }

        /// <summary>
        /// Update the subscription with the given revised settings.
        /// </summary>
        private void CreateSubscription(
            uint subscriptionId,
            double revisedPublishingInterval,
            uint revisedKeepAliveCount,
            uint revisedLifetimeCounter)
        {
            CreateOrModifySubscription(
                true,
                subscriptionId,
                revisedPublishingInterval,
                revisedKeepAliveCount,
                revisedLifetimeCounter);
        }

        /// <summary>
        /// Update the subscription with the given revised settings.
        /// </summary>
        private void CreateOrModifySubscription(
            bool created,
            uint subscriptionId,
            double revisedPublishingInterval,
            uint revisedKeepAliveCount,
            uint revisedLifetimeCounter)
        {
            // update current state.
            CurrentPublishingInterval = revisedPublishingInterval;
            CurrentKeepAliveCount = revisedKeepAliveCount;
            CurrentLifetimeCount = revisedLifetimeCounter;
            CurrentPriority = Priority;

            if (!created)
            {
                m_changeMask |= SubscriptionChangeMask.Modified;
            }
            else
            {
                // A new server subscription numbers its messages from 1 again:
                // forget the sequence state of a previous one (this object may
                // be recreated in place or cloned from a template), otherwise
                // its first messages look like late copies of processed ones.
                lock (m_cache)
                {
                    m_lastSequenceNumberProcessed = 0;
                    m_resyncLastSequenceNumberProcessed = false;
                    ClearIncomingMessages();
                }

                CurrentPublishingEnabled = PublishingEnabled;
                TransferId = Id = subscriptionId;
                ClaimId();
                m_changeMask |= SubscriptionChangeMask.Created;
            }

            StartKeepAliveTimer();

            if (KeepAliveCount != revisedKeepAliveCount)
            {
                m_logger.SubscriptionSubscriptionIdKeepAliveCountRevised(
                    Id,
                    KeepAliveCount,
                    revisedKeepAliveCount,
                    Session?.SessionId);
            }

            if (LifetimeCount != revisedLifetimeCounter)
            {
                m_logger.SubscriptionSubscriptionIdLifetimeCountRevisedPrevious(
                    Id,
                    LifetimeCount,
                    revisedLifetimeCounter,
                    Session?.SessionId);
            }

            if (PublishingInterval != revisedPublishingInterval)
            {
                m_logger.SubscriptionSubscriptionIdPublishingIntervalRevisedPrevious(
                    Id,
                    PublishingInterval,
                    revisedPublishingInterval,
                    Session?.SessionId);
            }

            if (revisedLifetimeCounter < revisedKeepAliveCount * 3)
            {
                m_logger.SubscriptionSubscriptionIdRevisedLifetimeCounterValue(
                    Id,
                    revisedLifetimeCounter,
                    revisedKeepAliveCount,
                    Session?.SessionId);
            }

            if (CurrentPriority == 0)
            {
                m_logger.SubscriptionSubscriptionIdPrioritySet(Id);
            }
        }

        /// <summary>
        /// Calculate the KeepAliveInterval based on <see cref="CurrentPublishingInterval"/> and <see cref="CurrentKeepAliveCount"/>
        /// </summary>
        private int CalculateKeepAliveInterval()
        {
            int keepAliveInterval = (int)
                Math.Min(CurrentPublishingInterval * (CurrentKeepAliveCount + 1.0), int.MaxValue);
            if (keepAliveInterval < MinKeepAliveTimerInterval)
            {
                keepAliveInterval = (int)Math.Min(
                    PublishingInterval * (KeepAliveCount + 1.0),
                    int.MaxValue);
                keepAliveInterval = Math.Max(MinKeepAliveTimerInterval, keepAliveInterval);
            }
            return keepAliveInterval;
        }

        /// <summary>
        /// Records the acknowledgement handle of a delivered notification. Only messages whose
        /// acknowledgement the classic engine tracks have a handle: it uses the scope captured
        /// when the message was received, so it matches the tracked acknowledgement.
        /// </summary>
        private void RecordAcknowledgementHandle(
            NotificationData notification,
            AcknowledgementScope? acknowledgementScope,
            uint sequenceNumber)
        {
            if (acknowledgementScope == null)
            {
                return;
            }
            m_acknowledgementHandles.GetValue(notification, static _ => new StrongBox<AcknowledgementHandle>()).Value =
                new AcknowledgementHandle(acknowledgementScope, sequenceNumber);
        }

        /// <summary>
        /// Delete the subscription.
        /// Ignore errors, always reset all parameter.
        /// </summary>
        private void DeleteSubscription()
        {
            // The id is cleared before the generation advances, so an acknowledgement stamped
            // in between belongs to the ended lifetime and never shares a scope with a later
            // lifetime that reuses the id. Retired afterwards: none can be stamped for this
            // subscription any more.
            TransferId = Id = 0;
            Interlocked.Increment(ref m_acknowledgementGeneration);
            if (Session is Session { SubscriptionEngine: ClassicSubscriptionEngine engine })
            {
                engine.RetireAcknowledgementsOf(this, includeCurrentLifetime: true);
            }
            CurrentPublishingInterval = 0;
            CurrentKeepAliveCount = 0;
            CurrentPublishingEnabled = false;
            CurrentPriority = 0;

            // update items.
            ResetMonitoredItemServerIds();

            m_changeMask |= SubscriptionChangeMask.Deleted;
        }

        /// <summary>
        /// Marks the monitored items as not created on the server and drops
        /// pending deletions, whose server ids no longer exist.
        /// </summary>
        /// <param name="createdOnly">Leave items that are not created (and
        /// their last error) untouched.</param>
        private void ResetMonitoredItemServerIds(bool createdOnly = false)
        {
            lock (m_cache)
            {
                foreach (MonitoredItem monitoredItem in m_monitoredItems.Values)
                {
                    if (!createdOnly || monitoredItem.Status.Created)
                    {
                        monitoredItem.SetDeleteResult(StatusCodes.Good, -1, default, null);
                    }
                }

                foreach (MonitoredItem monitoredItem in m_deletedItems)
                {
                    monitoredItem.SetDeleteResult(StatusCodes.Good, -1, default, null);
                }
                m_deletedItems.Clear();
                m_deletingItems.Clear();
            }
        }

        /// <summary>
        /// Ensures sensible values for the counts.
        /// </summary>
        private void AdjustCounts(double sessionTimeout, ref uint keepAliveCount, ref uint lifetimeCount)
        {
            const uint kDefaultKeepAlive = 10;
            const uint kDefaultLifeTime = 1000;

            // keep alive count must be at least 1, 10 is a good default.
            if (keepAliveCount == 0)
            {
                m_logger.AdjustedKeepAliveCountValuePreviousValueNew(
                    keepAliveCount,
                    kDefaultKeepAlive,
                    Id);
                keepAliveCount = kDefaultKeepAlive;
            }

            // ensure the lifetime is sensible given the sampling interval.
            if (PublishingInterval > 0)
            {
                if (MinLifetimeInterval > 0 && MinLifetimeInterval < sessionTimeout)
                {
                    m_logger.SmallerMinLifetimeIntervalLifetimeIntervalMsThanSession(
                        MinLifetimeInterval,
                        sessionTimeout,
                        Id);
                }

                uint minLifetimeCount = (uint)(MinLifetimeInterval / PublishingInterval);

                if (lifetimeCount < minLifetimeCount)
                {
                    lifetimeCount = minLifetimeCount;

                    if (MinLifetimeInterval % PublishingInterval != 0)
                    {
                        lifetimeCount++;
                    }

                    m_logger.AdjustedLifetimeCountValueNewSubscriptionSubscriptionId(
                        lifetimeCount,
                        Id);
                }

                if (lifetimeCount * PublishingInterval < sessionTimeout)
                {
                    m_logger.LifetimeLifetimeCountMsConfiguredSubscriptionSubscriptionId(
                        lifetimeCount * PublishingInterval,
                        Id,
                        sessionTimeout);
                }
            }
            else if (lifetimeCount == 0)
            {
                // don't know what the sampling interval will be - use something large enough
                // to ensure the user does not experience unexpected drop outs.
                m_logger.AdjustedLifetimeCountValuePreviousValueNew(
                    lifetimeCount,
                    kDefaultLifeTime,
                    Id);
                lifetimeCount = kDefaultLifeTime;
            }

            // validate spec: lifetimecount shall be at least 3*keepAliveCount
            uint minLifeTimeCount = 3 * keepAliveCount;
            if (lifetimeCount < minLifeTimeCount)
            {
                m_logger.AdjustedLifetimeCountValuePreviousValueNew(
                    lifetimeCount,
                    minLifeTimeCount,
                    Id);
                lifetimeCount = minLifeTimeCount;
            }
        }

        /// <summary>
        /// Processes the incoming messages.
        /// </summary>
        private async Task<bool> OnMessageReceivedAsync(bool checkOrderedGap, CancellationToken ct)
        {
            bool orderedGap = false;
            try
            {
                Interlocked.Increment(ref m_outstandingMessageWorkers);

                ISession? session = null;
                uint subscriptionId = 0;
                int republishGeneration;
                PublishStateChangedEventHandler? callback = null;

                // list of new messages to process.
                List<(NotificationMessage Message, IncomingMessage Entry)>? messagesToProcess = null;

                // list of keep alive messages to process.

                // list of new messages to republish.
                List<IncomingMessage>? messagesToRepublish = null;

                // whether messages left the message cache, released after the dispatch below.
                bool messagesEvicted = false;

                PublishStateChangedMask publishStateChangedMask = PublishStateChangedMask.None;

                lock (m_cache)
                {
                    if (m_incomingMessages == null)
                    {
                        return false;
                    }
                    if (checkOrderedGap)
                    {
                        RemoveResolvedIncomingMessages();
                    }

                    republishGeneration = m_republishGeneration;
                    bool earlierGap = false;
                    for (LinkedListNode<IncomingMessage>? ii = m_incomingMessages.First;
                        ii != null;
                        ii = ii.Next)
                    {
                        // Transfer can resynchronize the cursor beyond a placeholder. A materialized
                        // successor must still wait until the missing entry is received or expired.
                        earlierGap |= !ii.Value.Processed && ii.Value.Message == null;
                        // update monitored items with unprocessed messages.
                        if (ii.Value.Message != null &&
                            !ii.Value.Processed &&
                            (ii.Value.Delivery == null || !earlierGap) &&
                            ((!State.SequentialPublishing && ii.Value.Delivery == null) ||
                                ValidSequentialPublishMessage(ii.Value)))
                        {
                            (messagesToProcess ??= []).Add((ii.Value.Message, ii.Value));
                            if (ii.Value.Delivery == null)
                            {
                                messagesEvicted |= CacheMessage(ii.Value.Message);
                            }

                            ii.Value.Processed = true;
                            ii.Value.Materializing = ii.Value.Delivery != null;

                            // The entry stays queued until the messages before it
                            // are resolved. It only needs its sequence number for
                            // that; the dispatch below owns the complete message.
                            ii.Value.Message = null;

                            // Keep the last sequence number processed going up
                            if (IsNewerSequenceNumber(ii.Value.SequenceNumber, m_lastSequenceNumberProcessed))
                            {
                                m_lastSequenceNumberProcessed = ii.Value.SequenceNumber;
                                if (m_resyncLastSequenceNumberProcessed)
                                {
                                    m_logger.SubscriptionIdSubscriptionIdResyncedLastSequenceNumber(
                                        Id,
                                        m_lastSequenceNumberProcessed,
                                        Session?.SessionId);
                                    m_resyncLastSequenceNumberProcessed = false;
                                }
                            }
                        }
                        else if (ii.Value.Delivery != null && ii.Value.Message != null)
                        {
                            orderedGap = true;
                        }
                        // process keep alive messages
                        else if (ii.Next == null &&
                            ii.Value.Message == null &&
                            !ii.Value.Processed &&
                            !ii.Value.RepublishImmediately)
                        {
                            publishStateChangedMask |= PublishStateChangedMask.KeepAlive;
                        }
                        // check for missing messages.
                        else if ((ii.Value.RepublishImmediately || ii.Next != null) &&
                            ii.Value.Message == null &&
                            !ii.Value.Processed &&
                            !ii.Value.Republished)
                        {
                            // tolerate if a single request was received out of order
                            if (ii.Value.RepublishImmediately ||
                                ((checkOrderedGap || ii.Next?.Next != null) &&
                                    m_timeProvider.GetElapsedTime(ii.Value.MonotonicTimestamp)
                                        .TotalMilliseconds >= RepublishMessageTimeout))
                            {
                                ii.Value.Republished = true;
                                publishStateChangedMask |= PublishStateChangedMask.Republish;

                                // only call republish if the sequence number is available
                                if (m_availableSequenceNumbers.Contains(i => i == ii.Value.SequenceNumber))
                                {
                                    ii.Value.RepublishInProgress = true;
                                    (messagesToRepublish ??= []).Add(ii.Value);
                                }
                                else
                                {
                                    m_logger.SkippedReceiveRepublishAsyncSubscriptionSubscriptionIdSequenceNumber(
                                        subscriptionId,
                                        ii.Value.SequenceNumber,
                                        Session?.SessionId);
                                    ii.Value.RepublishStatus = StatusCodes.BadMessageNotAvailable;
                                    if (checkOrderedGap)
                                    {
                                        publishStateChangedMask |= PublishStateChangedMask.MessagesLost;
                                        m_messageWorkerEvent.Set();
                                    }
                                }
                            }
                        }
#if DEBUG
                        // a message that is deferred because of a missing sequence number
                        else if (ii.Value.Message != null && !ii.Value.Processed && m_logger.IsEnabled(LogLevel.Debug))
                        {
                            m_logger.SubscriptionSubscriptionIdDelayedMessageSequenceNumber(
                                Id,
                                ii.Value.SequenceNumber,
                                NextSequenceNumber(m_lastSequenceNumberProcessed),
                                Session?.SessionId);
                        }
#endif
                    }

                    session = Session;
                    subscriptionId = Id;
                    callback = m_PublishStatusChanged;
                }

                // process new messages.
                if (messagesToProcess != null)
                {
                    int noNotificationsReceived;
                    Subscriptions.ISubscriptionNotificationMessageHandler? messageHandler = NotificationMessageHandler;

                    foreach ((NotificationMessage received, IncomingMessage entry) in messagesToProcess)
                    {
                        NotificationMessage message = received;
                        AcknowledgementScope? acknowledgementScope = entry.AcknowledgementScope;
                        ServiceResult? failure = null;
                        if (entry.Delivery is INotificationDelivery delivery)
                        {
                            if (ct.IsCancellationRequested || m_disposed)
                            {
                                FinishMaterialization(entry);
                                ReleaseUndeliveredMessage(received);
                                continue;
                            }
                            ISession? republishOwner;
                            try
                            {
                                (message, failure) = await NotificationDelivery.PrepareAsync(delivery, received, ct)
                                    .ConfigureAwait(false);
                                if (failure != null)
                                {
                                    (NotificationMessage? replacement, delivery, republishOwner) =
                                        await RecoverExpiredCaptureAsync(session, subscriptionId, entry, failure, ct)
                                        .ConfigureAwait(false);
                                    if (replacement != null)
                                    {
                                        message = replacement;
                                        failure = null;
                                        entry.IsRepublishResponse = true;
                                    }
                                }
                                else
                                {
                                    republishOwner = FinishMaterialization(entry);
                                }
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                FinishMaterialization(entry);
                                continue;
                            }
                            lock (m_cache)
                            {
                                // A live transfer changes the session, not the server subscription's claim.
                                if (ct.IsCancellationRequested ||
                                    m_disposed ||
                                    entry.Claim != IdClaim ||
                                    IsIdClaimSuperseded ||
                                    Id != subscriptionId)
                                {
                                    continue;
                                }
                                if (failure == null)
                                {
                                    m_messagesHandedOut |= entry.NotifySession;
                                    messagesEvicted |= CacheMessage(message);
                                }
                            }
                            if (republishOwner is Session target && ReferenceEquals(target, Session))
                            {
                                acknowledgementScope = CompleteTransferredDelivery(target, subscriptionId, entry);
                            }
                            if (failure != null)
                            {
                                delivery.ReportDeliveryFailure(
                                    subscriptionId, NotificationDelivery.ForFailureObserver(received), failure,
                                    acknowledgementScope == null ? default :
                                        new AcknowledgementHandle(acknowledgementScope, received.SequenceNumber));
                            }
                            else if (entry.NotifySession)
                            {
                                delivery.OnMaterializedNotification(this, message);
                            }
                        }
                        noNotificationsReceived = 0;
                        try
                        {
                            foreach (ExtensionObject notificationData in message.NotificationData)
                            {
                                if (failure == null &&
                                    notificationData.TryGetValue(out DataChangeNotification? datachange))
                                {
                                    datachange.PublishTime = message.PublishTime;
                                    datachange.SequenceNumber = message.SequenceNumber;
                                    RecordAcknowledgementHandle(datachange, acknowledgementScope, message.SequenceNumber);
                                    datachange.MoreNotifications = message.MoreNotifications;

                                    noNotificationsReceived += datachange.MonitoredItems.Count;

                                    if (!DisableMonitoredItemCache)
                                    {
                                        SaveDataChange(message, datachange);
                                    }
                                }
                                else if (failure == null &&
                                    notificationData.TryGetValue(out EventNotificationList? events))
                                {
                                    events.PublishTime = message.PublishTime;
                                    events.SequenceNumber = message.SequenceNumber;
                                    RecordAcknowledgementHandle(events, acknowledgementScope, message.SequenceNumber);
                                    events.MoreNotifications = message.MoreNotifications;

                                    noNotificationsReceived += events.Events.Count;

                                    if (!DisableMonitoredItemCache)
                                    {
                                        SaveEvents(message, events);
                                    }
                                }
                                else if (notificationData.TryGetValue(out StatusChangeNotification? statusChanged))
                                {
                                    statusChanged.PublishTime = message.PublishTime;
                                    statusChanged.SequenceNumber = message.SequenceNumber;
                                    statusChanged.MoreNotifications = message.MoreNotifications;

                                    if (m_logger.IsEnabled(LogLevel.Warning))
                                    {
                                        m_logger.StatusChangeNotificationReceived(
                                            statusChanged.Status.ToString(),
                                            Id,
                                            Session?.SessionId);
                                    }

                                    if (statusChanged.Status == StatusCodes
                                        .GoodSubscriptionTransferred)
                                    {
                                        publishStateChangedMask
                                            |= PublishStateChangedMask.Transferred;

                                        HandleGoodSubscriptionTransferred(
                                            entry.SavedDuringTransfer,
                                            entry.TransferGeneration);
                                    }
                                    else if (statusChanged.Status == StatusCodes.BadTimeout)
                                    {
                                        publishStateChangedMask |= PublishStateChangedMask.Timeout;
                                    }
                                }
                            }
                            if (failure == null && messageHandler != null)
                            {
                                AcknowledgementScope scope = acknowledgementScope ?? GetAcknowledgementScope();
                                var handle = new AcknowledgementHandle(scope, message.SequenceNumber);
                                await messageHandler.OnNotificationMessageAsync(
                                    Subscriptions.NotificationMessageDispatch.CreateClassic(
                                        message, handle, entry.IsRepublishResponse), ct)
                                    .ConfigureAwait(false);
                            }
                        }
                        catch (Exception e)
                        {
                            m_logger.ErrorWhileProcessingIncomingMessageSequenceNumber(
                                e,
                                message.SequenceNumber,
                                Id,
                                Session?.SessionId);
                        }

                        // The message stays reachable after its dispatch (message cache,
                        // monitored item caches), so a body decoded on first use keeps
                        // its bytes, not its value: kept decoded, the notifications of
                        // every cached message would be promoted, and under Workstation
                        // GC the client falls behind the server (#5003). A later read of
                        // a cached message decodes it again, with what the dispatch set.
                        for (int jj = 0; entry.Delivery == null && jj < message.NotificationData.Count; jj++)
                        {
                            message.NotificationData[jj].RewindDeferredBody(s_restoreDispatchState, message);
                        }

                        if (MaxNotificationsPerPublish != 0 &&
                            noNotificationsReceived > MaxNotificationsPerPublish)
                        {
                            m_logger.SubscriptionSubscriptionIdMoreNotificationsWereReceived(
                                Id,
                                noNotificationsReceived,
                                MaxNotificationsPerPublish,
                                Session?.SessionId);
                        }
                    }
                }

                // Report the publish state also for a batch of keep-alives only,
                // so a keep-alive raises PublishStatusChanged with KeepAlive set.
                if (publishStateChangedMask != PublishStateChangedMask.None)
                {
                    PublishingStateChanged(callback, publishStateChangedMask);
                }

                if (messagesEvicted)
                {
                    ReleaseEvictedMessages();
                }

                // do any re-publishes.
                if (messagesToRepublish != null)
                {
                    int count = messagesToRepublish.Count;
                    (bool, ServiceResult)[]? results = null;
                    bool expired = false;
                    try
                    {
                        if (session != null &&
                            subscriptionId != 0 &&
                            republishGeneration == Volatile.Read(ref m_republishGeneration))
                        {
                            var tasks = new Task<(bool, ServiceResult)>[count];
                            for (int ii = 0; ii < count; ii++)
                            {
                                tasks[ii] = session.RepublishAsync(
                                    subscriptionId,
                                    messagesToRepublish[ii].SequenceNumber,
                                    ct);
                            }
                            results = await Task.WhenAll(tasks).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        lock (m_cache)
                        {
                            for (int ii = 0; ii < count && republishGeneration == m_republishGeneration; ii++)
                            {
                                IncomingMessage missing = messagesToRepublish[ii];
                                missing.RepublishInProgress = false;
                                (bool success, ServiceResult result) = results == null
                                    ? (false, ServiceResult.Bad) : results[ii];
                                missing.Republished = success;
                                missing.RepublishStatus = result.StatusCode;
                                if (!success &&
                                    orderedGap &&
                                    missing.Message == null &&
                                    ++missing.RepublishFailures >=
                                        Subscriptions.MessageProcessor.kMaxConsecutiveRepublishFailures)
                                {
                                    // A server can keep advertising a message it never returns.
                                    missing.Republished = true;
                                    missing.RepublishStatus = StatusCodes.BadMessageNotAvailable;
                                    expired = true;
                                }
                            }
                        }
                    }
                    if (expired)
                    {
                        m_messageWorkerEvent.Set();
                        PublishingStateChanged(callback, PublishStateChangedMask.MessagesLost);
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                m_logger.ErrorWhileProcessingIncomingMessages(e);
            }
            finally
            {
                Interlocked.Decrement(ref m_outstandingMessageWorkers);
            }
            return orderedGap;
        }

        /// <summary>
        /// Throws an exception if the subscription is not in the correct state.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        [MemberNotNull(nameof(Session))]
        private void VerifySessionAndSubscriptionState(bool verifyCreated)
        {
            if (verifyCreated && Id == 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState,
                    "Subscription has not been created.");
            }

            if (!verifyCreated && Id != 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState,
                    "Subscription has already been created.");
            }

            VerifySession();
        }

        /// <summary>
        /// Verify session is assigned.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        [MemberNotNull(nameof(Session))]
        private void VerifySession()
        {
            if (Session is null) // Occurs only on Create() and CreateAsync()
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState,
                    "Subscription has not been assigned to a Session");
            }
        }

        /// <summary>
        /// Validates the sequence number of the incoming publish request.
        /// </summary>
        private bool ValidSequentialPublishMessage(IncomingMessage message)
        {
            // A late gap fill may be behind the cursor, but a new message must be its successor.
            return m_resyncLastSequenceNumberProcessed ||
                message.SequenceNumber == NextSequenceNumber(m_lastSequenceNumberProcessed) ||
                !IsNewerSequenceNumber(message.SequenceNumber, m_lastSequenceNumberProcessed);
        }

        /// <summary>
        /// Update the results to monitored items
        /// after updating the monitoring mode.
        /// </summary>
        private static bool UpdateMonitoringMode(
            ArrayOf<MonitoredItem> monitoredItems,
            List<ServiceResult?> errors,
            ArrayOf<StatusCode> results,
            ArrayOf<DiagnosticInfo> diagnosticInfos,
            ResponseHeader responseHeader,
            MonitoringMode monitoringMode)
        {
            // update results.
            bool noErrors = true;

            for (int ii = 0; ii < results.Count; ii++)
            {
                ServiceResult? error = null;

                if (StatusCode.IsBad(results[ii]))
                {
                    error = ClientBase.GetResult(results[ii], ii, diagnosticInfos, responseHeader);
                    noErrors = false;
                }
                else
                {
                    monitoredItems[ii].MonitoringMode = monitoringMode;
                    monitoredItems[ii].Status.SetMonitoringMode(monitoringMode);
                }

                errors.Add(error);
            }

            return noErrors;
        }

        /// <summary>
        /// Prepare the creation requests for all monitored items that have not yet been created.
        /// </summary>
        private async Task<(
            ArrayOf<MonitoredItemCreateRequest>,
            ArrayOf<MonitoredItem>
            )> PrepareItemsToCreateAsync(CancellationToken ct = default)
        {
            VerifySessionAndSubscriptionState(true);

            var prepared = new List<(MonitoredItem Item, MonitoredItemOptions Options, long Revision)>();
            lock (m_cache)
            {
                foreach (MonitoredItem item in m_monitoredItems.Values)
                {
                    if (item.TryPrepareCreate(out MonitoredItemOptions options, out long revision))
                    {
                        prepared.Add((item, options, revision));
                    }
                }
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                await ResolveItemNodeIdsAsync(prepared, ct).ConfigureAwait(false);
                var requestItems = new List<MonitoredItemCreateRequest>(prepared.Count);
                var itemsToCreate = new List<MonitoredItem>(prepared.Count);
                foreach ((MonitoredItem monitoredItem, MonitoredItemOptions targetOptions, _) in prepared)
                {
                    if (!string.IsNullOrEmpty(targetOptions.RelativePath) &&
                        monitoredItem.ResolvedNodeId.IsNull &&
                        ServiceResult.IsBad(monitoredItem.Status.Error))
                    {
                        monitoredItem.CompleteCreate();
                        continue;
                    }

                    MonitoredItemOptions options = monitoredItem.State;
                    // build item request.
                    var request = new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = monitoredItem.ResolvedNodeId,
                            AttributeId = options.AttributeId,
                            IndexRange = options.IndexRange,
                            DataEncoding = options.Encoding
                        }
                    };

                    request.MonitoringMode = options.MonitoringMode;

                    request.RequestedParameters.ClientHandle = monitoredItem.ClientHandle;
                    request.RequestedParameters.SamplingInterval = options.SamplingIntervalMilliseconds;
                    request.RequestedParameters.QueueSize = options.QueueSize;
                    request.RequestedParameters.DiscardOldest = options.DiscardOldest;

                    if (options.Filter != null)
                    {
                        request.RequestedParameters.Filter
                            = new ExtensionObject(options.Filter);
                    }

                    requestItems.Add(request);
                    itemsToCreate.Add(monitoredItem);
                }

                return (requestItems, itemsToCreate);
            }
            catch
            {
                foreach ((MonitoredItem item, _, _) in prepared)
                {
                    item.CompleteCreate();
                }
                throw;
            }
        }

        /// <summary>
        /// Prepare the modify requests for all monitored items
        /// that need modification.
        /// </summary>
        private (ArrayOf<MonitoredItemModifyRequest>, ArrayOf<MonitoredItem>) PrepareItemsToModify()
        {
            List<MonitoredItemModifyRequest> requestItems = [];
            List<MonitoredItem> itemsToModify = [];
            lock (m_cache)
            {
                foreach (MonitoredItem monitoredItem in m_monitoredItems.Values)
                {
                    // ignore items that have been created or modified.
                    if (!monitoredItem.Status.Created || !monitoredItem.AttributesModified)
                    {
                        continue;
                    }

                    // build item request.
                    var request = new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = monitoredItem.Status.Id
                    };
                    request.RequestedParameters.ClientHandle = monitoredItem.ClientHandle;
                    request.RequestedParameters.SamplingInterval = monitoredItem.SamplingIntervalMilliseconds;
                    request.RequestedParameters.QueueSize = monitoredItem.QueueSize;
                    request.RequestedParameters.DiscardOldest = monitoredItem.DiscardOldest;

                    if (monitoredItem.Filter != null)
                    {
                        request.RequestedParameters.Filter
                            = new ExtensionObject(monitoredItem.Filter);
                    }

                    requestItems.Add(request);
                    itemsToModify.Add(monitoredItem);
                }
            }
            return (requestItems, itemsToModify);
        }

        /// <summary>
        /// Transfer all monitored items and prepares the modify
        /// requests if transfer of client handles is not possible.
        /// </summary>
        private void TransferItems(
            ArrayOf<uint> serverHandles,
            ArrayOf<uint> clientHandles,
            out IList<MonitoredItem> itemsToModify)
        {
            lock (m_cache)
            {
                int count = clientHandles.Count;
                itemsToModify = new List<MonitoredItem>(count);
                var updatedMonitoredItems = new ConcurrentDictionary<uint, MonitoredItem>(1, count);
                foreach (MonitoredItem monitoredItem in m_monitoredItems.Values)
                {
                    int index = serverHandles.FindIndex(
                        handle => handle == monitoredItem.Status.Id);
                    if (index >= 0 && index < count)
                    {
                        uint clientHandle = clientHandles[index];
                        updatedMonitoredItems[clientHandle] = monitoredItem;
                        monitoredItem.SetTransferResult(clientHandle);
                    }
                    else
                    {
                        // modify client handle on server
                        updatedMonitoredItems[monitoredItem.ClientHandle] = monitoredItem;
                        itemsToModify.Add(monitoredItem);
                    }
                }
                m_monitoredItems = updatedMonitoredItems;
            }
        }

        /// <summary>
        /// Resolves captured targets and rejects results for superseded item configurations.
        /// </summary>
        private async Task ResolveItemNodeIdsAsync(
            List<(MonitoredItem Item, MonitoredItemOptions Options, long Revision)> items,
            CancellationToken ct)
        {
            VerifySessionAndSubscriptionState(true);
            (ArrayOf<BrowsePath> browsePaths, List<(MonitoredItem Item, long Revision)> itemsToBrowse)
                = PrepareResolveItemNodeIds(items);
            if (browsePaths.Count == 0)
            {
                return;
            }

            TranslateBrowsePathsToNodeIdsResponse response = await Session
                .TranslateBrowsePathsToNodeIdsAsync(null, browsePaths, ct)
                .ConfigureAwait(false);

            ArrayOf<BrowsePathResult> results = response.Results;
            ClientBase.ValidateResponse(results, browsePaths);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, browsePaths);

            for (int ii = 0; ii < results.Count; ii++)
            {
                itemsToBrowse[ii].Item.SetResolvePathResult(
                    itemsToBrowse[ii].Revision,
                    results[ii],
                    ii,
                    response.DiagnosticInfos,
                    response.ResponseHeader);
            }
            m_changeMask |= SubscriptionChangeMask.ItemsModified;
        }

        /// <summary>
        /// Prepare the ResolveItem to NodeId service call.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private (ArrayOf<BrowsePath>, List<(MonitoredItem Item, long Revision)>) PrepareResolveItemNodeIds(
            List<(MonitoredItem Item, MonitoredItemOptions Options, long Revision)> items)
        {
            List<BrowsePath> browsePaths = [];
            List<(MonitoredItem Item, long Revision)> itemsToBrowse = [];
            foreach ((MonitoredItem item, MonitoredItemOptions options, long revision) in items)
            {
                if (!string.IsNullOrEmpty(options.RelativePath) && item.ResolvedNodeId.IsNull)
                {
                    var browsePath = new BrowsePath
                    {
                        StartingNode = options.StartNodeId
                    };

                    // parse the relative path.
                    try
                    {
                        browsePath.RelativePath = RelativePath.Parse(options.RelativePath!, Session!.TypeTree);
                    }
                    catch (Exception e)
                    {
                        item.SetError(new ServiceResult(e));
                        continue;
                    }

                    browsePaths.Add(browsePath);
                    itemsToBrowse.Add((item, revision));
                }
            }
            return (browsePaths, itemsToBrowse);
        }

        /// <summary>
        /// Returns the buffers of deferred bodies of messages that left the message
        /// cache. Only while the application cannot hold one of them: it was never
        /// handed messages of this subscription (<see cref="LastNotification"/>,
        /// <see cref="Notifications"/>, <see cref="MonitoredItem.LastMessage"/>), and
        /// no <see cref="ISession.Notification"/> handler was ever attached to the
        /// session. Otherwise the messages keep their bytes, for the garbage collector.
        /// </summary>
        /// <remarks>
        /// Runs after the dispatch of the messages that left the cache. They wait
        /// until about one per <see cref="kMonitoredItemsPerReleasedMessage"/> monitored
        /// items left the cache, so that the check of the last message of every item
        /// costs a bounded share per message also in a large subscription.
        /// </remarks>
        private void ReleaseEvictedMessages()
        {
            List<NotificationMessage> pending;
            MonitoredItem[] monitoredItems;
            var keep = new HashSet<NotificationMessage>(ReferenceComparer.Instance);
            lock (m_cache)
            {
                if (m_messagesHandedOut ||
                    Session is not Session { NotificationHandlerAttached: false })
                {
                    m_releasePending = null;
                    m_detachedLastMessages = null;
                    return;
                }
                if (m_releasePending == null ||
                    (long)m_releasePending.Count * kMonitoredItemsPerReleasedMessage < m_monitoredItems.Count)
                {
                    return;
                }
                pending = m_releasePending;
                m_releasePending = null;
                if (m_detachedLastMessages != null)
                {
                    // the messages detached items hold leave the set with this check.
                    foreach (NotificationMessage message in pending)
                    {
                        if (m_detachedLastMessages.Remove(message))
                        {
                            keep.Add(message);
                        }
                    }
                    if (m_detachedLastMessages.Count == 0)
                    {
                        m_detachedLastMessages = null;
                    }
                }

                // taken under the same lock: an item removed after this point is
                // still in the snapshot, one removed before it is in the detached set.
                monitoredItems = [.. m_monitoredItems.Values];
            }

            // A monitored item that got nothing newer still returns the message as its
            // LastMessage, which the application can read at any time; so does one that
            // was removed from the subscription since (detached).
            var candidates = new HashSet<NotificationMessage>(pending, ReferenceComparer.Instance);
            foreach (MonitoredItem monitoredItem in monitoredItems)
            {
                if (monitoredItem.LastMessageInCache is NotificationMessage last &&
                    candidates.Contains(last))
                {
                    keep.Add(last);
                }
            }
            foreach (NotificationMessage message in pending)
            {
                if (keep.Contains(message))
                {
                    continue;
                }
                for (int ii = 0; ii < message.NotificationData.Count; ii++)
                {
                    message.NotificationData[ii].ReleaseDeferredBody();
                }
            }
        }

        /// <summary>
        /// Queues a message that left the message cache for <see cref="ReleaseEvictedMessages"/>
        /// when a body of it is decoded on first use and its buffers can still be
        /// returned. Called under the cache lock, so that a monitored item removed
        /// before the release finds the message (<see cref="KeepLastMessageOfDetachedItem"/>).
        /// </summary>
        private void EvictMessage(NotificationMessage message)
        {
            if (!m_messagesHandedOut && HasDeferredBody(message))
            {
                (m_releasePending ??= []).Add(message);
            }
        }

        /// <summary>
        /// Whether a body of the message is decoded on first use.
        /// </summary>
        private static bool HasDeferredBody(NotificationMessage message)
        {
            for (int ii = 0; ii < message.NotificationData.Count; ii++)
            {
                if (message.NotificationData[ii].IsDeferred)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Keeps the last message of a monitored item that leaves the subscription,
        /// which the application can still read as <see cref="MonitoredItem.LastMessage"/>,
        /// when the message can still be released: it is cached or waits for release.
        /// Called under the cache lock.
        /// </summary>
        private void KeepLastMessageOfDetachedItem(MonitoredItem monitoredItem)
        {
            if (m_messagesHandedOut ||
                monitoredItem.LastMessageInCache is not NotificationMessage last)
            {
                return;
            }
            bool releasable = m_releasePending != null && m_releasePending.Contains(last);
            for (LinkedListNode<NotificationMessage>? node = m_messageCache.First;
                !releasable && node != null;
                node = node.Next)
            {
                releasable = ReferenceEquals(node.Value, last);
            }
            if (releasable)
            {
                (m_detachedLastMessages ??= new(ReferenceComparer.Instance)).Add(last);
            }
        }

        /// <summary>
        /// Records that the application was handed a message of this subscription,
        /// which it can keep after the message left the message cache.
        /// </summary>
        internal void MarkMessagesHandedOut()
        {
            Volatile.Write(ref m_messagesHandedOut, true);
        }

        private AcknowledgementScope? CompleteTransferredDelivery(
            Session target, uint subscriptionId, IncomingMessage entry)
        {
            if (target.SubscriptionEngine is ClassicSubscriptionEngine classic)
            {
                return classic.CompleteTransferredDelivery(this, entry.Claim, subscriptionId, entry.SequenceNumber);
            }
            if (target.SubscriptionEngine is DefaultSubscriptionEngine bridge)
            {
                AcknowledgementScope? scope = bridge.GetSessionSubscriptionScope(subscriptionId);
                if (scope != null &&
                    ReferenceEquals(scope.Owner, this) &&
                    IdClaim == entry.Claim &&
                    !IsIdClaimSuperseded)
                {
                    bridge.QueueSessionAcknowledgement(subscriptionId, entry.SequenceNumber, scope);
                    return scope;
                }
            }
            return null;
        }

        private ISession? FinishMaterialization(IncomingMessage entry)
        {
            lock (m_cache)
            {
                ISession? target = entry.RepublishOwner;
                entry.Materializing = false;
                entry.RepublishOwner = null;
                return target;
            }
        }

        private async ValueTask<(NotificationMessage? Message, INotificationDelivery Delivery, ISession? Owner)>
            RecoverExpiredCaptureAsync(
                ISession? source, uint subscriptionId, IncomingMessage entry, ServiceResult failure,
                CancellationToken ct)
        {
            // Keep one ordered slot across transfers. An obsolete response cannot release the
            // next owner's reservation, even if that owner has the same public session ID.
            long started = m_timeProvider.GetTimestamp();
            while (true)
            {
                int generation;
                ISession? session;
                lock (m_cache)
                {
                    generation = m_republishGeneration;
                    session = entry.HasTransferResult ? entry.RepublishOwner : source;
                    if (ct.IsCancellationRequested ||
                        m_disposed ||
                        entry.Claim != IdClaim ||
                        IsIdClaimSuperseded ||
                        Id != subscriptionId ||
                        (failure is not NotificationConversionError { GenerationRetired: true } &&
                            entry.RepublishOwner == null &&
                            Volatile.Read(ref m_transfersInProgress) == 0))
                    {
                        return (null, entry.Delivery!, FinishMaterialization(entry));
                    }
                }
                (NotificationMessage? replacement, INotificationDelivery delivery) =
                    await RepublishForDeliveryAsync(session, subscriptionId, entry, generation, started, ct)
                        .ConfigureAwait(false);
                lock (m_cache)
                {
                    if (generation == m_republishGeneration && Volatile.Read(ref m_transfersInProgress) == 0)
                    {
                        return (replacement, delivery, FinishMaterialization(entry));
                    }
                    if ((entry.HasTransferResult &&
                        entry.RepublishOwner == null &&
                        Volatile.Read(ref m_transfersInProgress) == 0) ||
                        m_timeProvider.GetElapsedTime(started).TotalMilliseconds >= kRepublishMessageExpiredTimeout)
                    {
                        return (null, entry.Delivery!, FinishMaterialization(entry));
                    }
                }
            }
        }

        private async ValueTask<(NotificationMessage? Message, INotificationDelivery Delivery)>
            RepublishForDeliveryAsync(
                ISession? session, uint subscriptionId, IncomingMessage entry, int generation,
                long started, CancellationToken ct)
        {
            INotificationDelivery delivery = entry.Delivery!;
            uint sequenceNumber = entry.SequenceNumber;
            try
            {
                // The ordered worker owns the slot, not the cache lock or the Publish receiver.
                // Reconnect may retire the decoder while discovery is still in flight.
                while (true)
                {
                    if (Volatile.Read(ref m_transfersInProgress) == 0)
                    {
                        if (session == null || !ReferenceEquals(session, Session))
                        {
                            return (null, delivery);
                        }
                        if (!IsRecovering(session))
                        {
                            break;
                        }
                    }
                    if (m_timeProvider.GetElapsedTime(started).TotalMilliseconds >= kRepublishMessageExpiredTimeout)
                    {
                        throw new ServiceResultException(StatusCodes.BadTimeout);
                    }
                    await m_timeProvider.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
                }
                // A transfer can finish while waiting for recovery and reuse the same Session instance.
                if (ct.IsCancellationRequested ||
                    m_disposed ||
                    !ReferenceEquals(session, Session) ||
                    generation != Volatile.Read(ref m_republishGeneration) ||
                    entry.Claim != IdClaim ||
                    IsIdClaimSuperseded ||
                    Id != subscriptionId)
                {
                    return (null, delivery);
                }
                if (session is Session target && ReferenceEquals(target, entry.RepublishOwner))
                {
                    // A transferred body must not be decoded through the previous session's type cache.
                    delivery = target.GetNotificationDelivery();
                }
                RepublishResponse response = await SubscriptionServiceDelivery.Control(session)
                    .RepublishAsync(null, subscriptionId, sequenceNumber, ct).ConfigureAwait(false);
                NotificationMessage copy = response.NotificationMessage;
                if (StatusCode.IsNotGood(response.ResponseHeader.ServiceResult) ||
                    copy.SequenceNumber != sequenceNumber ||
                    copy.NotificationData.Count == 0)
                {
                    ReleaseUndeliveredMessage(copy);
                    throw new ServiceResultException(StatusCodes.BadMessageNotAvailable);
                }
                copy.StringTable = response.ResponseHeader.StringTable;
                // The replacement is a new receipt. Capture its owner's eligibility before conversion.
                entry.NotifySession = session is not Session { NotificationHandlerAttached: false };
                (NotificationMessage message, ServiceResult? error) = await NotificationDelivery.PrepareAsync(
                    delivery, copy, ct).ConfigureAwait(false);
                if (error != null)
                {
                    throw new ServiceResultException(error);
                }
                return (message, delivery);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                // Acknowledgement may already have evicted the server's copy. Report the original failure.
                m_logger.ErrorWhileProcessingIncomingMessageSequenceNumber(
                    ex, sequenceNumber, subscriptionId, session?.SessionId);
                return (null, delivery);
            }

            static bool IsRecovering(ISession owner)
            {
                if (owner is Session physical)
                {
                    return physical.NotificationRecoveryInProgress;
                }
                return owner.Reconnecting ||
                    owner.TransportChannel is IManagedTransportChannel
                    {
                        State: ChannelState.TransportReconnecting or ChannelState.TransportConnectedSessionReactivating
                    };
            }
        }

        private async Task CreateCoreAsync(bool recovering, CancellationToken ct)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            VerifySessionAndSubscriptionState(false);

            // The subscription is not created, so a server id an item still
            // carries (restored from storage, or left by a failed transfer)
            // belongs to another server subscription. Reset it, otherwise the
            // item is taken as created and never created on the new one.
            ResetMonitoredItemServerIds(createdOnly: true);
            lock (m_cache)
            {
                foreach (MonitoredItem item in m_monitoredItems.Values)
                {
                    item.ResolvedNodeId = NodeId.Null;
                }
            }

            // create the subscription.
            uint revisedMaxKeepAliveCount = KeepAliveCount;
            uint revisedLifetimeCount = LifetimeCount;

            AdjustCounts(Session.SessionTimeout, ref revisedMaxKeepAliveCount, ref revisedLifetimeCount);

            (CreateSubscriptionResponse response, ComplexTypeDeliveryException? deliveryError) =
                await SubscriptionServiceDelivery.ReceiveAsync(() => Session.CreateSubscriptionAsync(
                    null, PublishingInterval, revisedLifetimeCount, revisedMaxKeepAliveCount,
                    MaxNotificationsPerPublish, false, Priority, ct)).ConfigureAwait(false);

            CreateSubscription(
                response.SubscriptionId,
                response.RevisedPublishingInterval,
                response.RevisedMaxKeepAliveCount,
                response.RevisedLifetimeCount);

            try
            {
                try
                {
                    await CreateItemsAsync(ct).ConfigureAwait(false);
                }
                catch (ComplexTypeDeliveryException ex) when (ex.Response is CreateMonitoredItemsResponse)
                {
                    // The items exist. Finish enabling publication before surfacing the failed filter result.
                    deliveryError ??= ex;
                }

                // only enable publishing after CreateSubscription is called
                // to avoid race conditions with subscription cleanup.
                if (PublishingEnabled)
                {
                    // Once the server has issued item IDs, cancellation during filter conversion
                    // must not cancel activation and roll the whole subscription back.
                    using CancellationTokenSource? completion = deliveryError == null || recovering ? null :
                        m_timeProvider.CreateCancellationTokenSource(TimeSpan.FromSeconds(10));
                    await SetPublishingModeAsync(PublishingEnabled, completion?.Token ?? ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!recovering &&
                deliveryError?.Response is CreateMonitoredItemsResponse &&
                ex is ServiceResultException or OperationCanceledException or
                    ComplexTypeDeliveryException { Response: SetPublishingModeResponse })
            {
                CurrentPublishingEnabled = ex is ComplexTypeDeliveryException { Response: SetPublishingModeResponse };
                m_logger.SubscriptionActivationFailedAfterItemCreation(ex, Id);
            }
            catch (Exception ex) when (ex is not ComplexTypeDeliveryException { Response: SetPublishingModeResponse })
            {
                if (Created)
                {
                    await DeleteAsync(silent: true, CancellationToken.None).ConfigureAwait(false);
                }
                throw;
            }

            ChangesCompleted();
            deliveryError?.Rethrow();
        }

        private static void ReleaseUndeliveredMessage(NotificationMessage message)
        {
            foreach (ExtensionObject body in message.NotificationData)
            {
                body.ReleaseDeferredBody();
            }
        }

        private void ClearIncomingMessages()
        {
            lock (m_cache)
            {
                if (m_incomingMessages != null)
                {
                    foreach (IncomingMessage entry in m_incomingMessages)
                    {
                        if (entry.Delivery != null && entry.Message != null)
                        {
                            ReleaseUndeliveredMessage(entry.Message);
                        }
                    }
                    m_incomingMessages.Clear();
                }
            }
        }

        private async Task<ArrayOf<Variant>> CallControlAsync(
            NodeId objectId, NodeId methodId, CancellationToken ct, params Variant[] args)
        {
            VerifySession();
            ISession session = Session;
            ArrayOf<CallMethodRequest> requests =
                [new CallMethodRequest { ObjectId = objectId, MethodId = methodId, InputArguments = args }];
            (CallResponse response, ComplexTypeDeliveryException? error) = await SubscriptionServiceDelivery
                .ReceiveAsync(() => SubscriptionServiceDelivery.Control(session).CallAsync(null, requests, ct))
                .ConfigureAwait(false);
            if (error != null)
            {
                m_logger.SubscriptionServiceDeliveryFailed(error, TransferId, error.StatusCode);
            }
            ClientBase.ValidateResponse(response.Results, requests);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);
            CallMethodResult result = response.Results[0];
            if (StatusCode.IsBad(result.StatusCode) ||
                (objectId == ObjectTypeIds.ConditionType && StatusCode.IsUncertain(result.StatusCode)))
            {
                throw new ServiceResultException(ClientBase.GetResult(
                    result.StatusCode, 0, response.DiagnosticInfos, response.ResponseHeader));
            }
            return result.OutputArguments;
        }

        private bool CacheMessage(NotificationMessage message)
        {
            Debug.Assert(m_cache.IsHeldByCurrentThread);
            m_messageCache.AddLast(message);
            bool evicted = false;
            // LastNotification needs the newest message even when MaxMessageCount is zero.
            while (m_messageCache.Count > 1 && m_messageCache.Count > MaxMessageCount)
            {
                EvictMessage(m_messageCache.First!.Value);
                evicted = true;
                m_messageCache.RemoveFirst();
            }
            return evicted;
        }

        /// <summary>
        /// Keeps the message just saved as the last message of a monitored item that
        /// was removed between its lookup and the save. A removal before the save has
        /// already cleared <see cref="MonitoredItem.Subscription"/>, and one after it
        /// finds the message itself (<see cref="KeepLastMessageOfDetachedItem"/>).
        /// </summary>
        private void KeepLastMessageIfDetached(MonitoredItem monitoredItem)
        {
            if (!ReferenceEquals(monitoredItem.Subscription, this))
            {
                lock (m_cache)
                {
                    KeepLastMessageOfDetachedItem(monitoredItem);
                }
            }
        }

        /// <summary>
        /// Sets on a body of a cached message, decoded again after its dispatch, what the
        /// dispatch set on the first decoded instance: the message fields of the
        /// notification list. A data change or an event, a value, carries neither its
        /// message nor its diagnostic info.
        /// </summary>
        private static void RestoreDispatchState(IEncodeable value, object? state)
        {
            var message = (NotificationMessage)state!;
            if (value is DataChangeNotification datachange)
            {
                datachange.PublishTime = message.PublishTime;
                datachange.SequenceNumber = message.SequenceNumber;
                datachange.MoreNotifications = message.MoreNotifications;
            }
            else if (value is EventNotificationList events)
            {
                events.PublishTime = message.PublishTime;
                events.SequenceNumber = message.SequenceNumber;
                events.MoreNotifications = message.MoreNotifications;
            }
        }

        private static readonly Action<IEncodeable, object?> s_restoreDispatchState = RestoreDispatchState;

        /// <summary>
        /// Compares messages by reference.
        /// </summary>
        private sealed class ReferenceComparer : IEqualityComparer<NotificationMessage>
        {
            public static readonly ReferenceComparer Instance = new();

            public bool Equals(NotificationMessage? x, NotificationMessage? y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(NotificationMessage obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }

        /// <summary>
        /// Saves a data change in the monitored item cache.
        /// </summary>
        private void SaveDataChange(
            NotificationMessage message,
            DataChangeNotification notifications)
        {
            // check for empty monitored items list.
            if (notifications.MonitoredItems.IsEmpty)
            {
                m_logger.PublishResponseContainsEmptyMonitoredItemsList(Id, Session?.SessionId);
                return;
            }

            for (int ii = 0; ii < notifications.MonitoredItems.Count; ii++)
            {
                MonitoredItemNotification notification = notifications.MonitoredItems[ii];

                if (!m_monitoredItems.TryGetValue(notification.ClientHandle, out MonitoredItem? monitoredItem))
                {
                    m_logger.PublishResponseContainsInvalidMonitoredItemSubscriptionId(
                        Id,
                        notification.ClientHandle,
                        Session?.SessionId);
                    continue;
                }

                // save in cache with the message and diagnostic info.
                monitoredItem.SaveValueInCache(
                    notification,
                    message,
                    notifications.DiagnosticInfos.Count > ii ? notifications.DiagnosticInfos[ii] : null);
                KeepLastMessageIfDetached(monitoredItem);
            }
        }

        /// <summary>
        /// Saves events in the monitored item cache.
        /// </summary>
        private void SaveEvents(
            NotificationMessage message,
            EventNotificationList notifications)
        {
            for (int ii = 0; ii < notifications.Events.Count; ii++)
            {
                EventFieldList eventFields = notifications.Events[ii];

                MonitoredItem? monitoredItem;
                lock (m_cache)
                {
                    if (!m_monitoredItems.TryGetValue(eventFields.ClientHandle, out monitoredItem))
                    {
                        m_logger.PublishResponseContainsInvalidMonitoredItemSubscriptionId2(
                            Id,
                            eventFields.ClientHandle,
                            Session?.SessionId);
                        continue;
                    }
                }

                // save in cache with the message.
                monitoredItem.SaveValueInCache(eventFields, message);
                KeepLastMessageIfDetached(monitoredItem);
            }
        }

        private static uint NextSequenceNumber(uint sequenceNumber)
        {
            return sequenceNumber == uint.MaxValue ? 1 : sequenceNumber + 1;
        }

        private static bool IsNewerSequenceNumber(uint sequenceNumber, uint previous)
        {
            return sequenceNumber != 0 &&
                (previous == 0 || unchecked(sequenceNumber - previous) is > 0 and < (1u << 31));
        }

        private static uint ForwardSequenceGap(uint expected, uint actual)
        {
            return actual >= expected ? actual - expected : uint.MaxValue - expected + actual;
        }

        /// <summary>
        /// Returns the entry for the sequence number, or null if there is none.
        /// </summary>
        private IncomingMessage? FindEntry(uint sequenceNumber)
        {
            Debug.Assert(m_cache.IsHeldByCurrentThread);
            for (LinkedListNode<IncomingMessage>? node = m_incomingMessages?.Last;
                node != null;
                node = node.Previous)
            {
                if (node.Value.SequenceNumber == sequenceNumber)
                {
                    return node.Value;
                }
            }
            return null;
        }

        /// <summary>
        /// Find or create an entry for the incoming sequence number.
        /// </summary>
        /// <param name="utcNow">The current Utc time.</param>
        /// <param name="monotonicTimestamp">The current monotonic timestamp from <see cref="TimeProvider.GetTimestamp"/>.</param>
        /// <param name="sequenceNumber">The sequence number for the new entry.</param>
        private IncomingMessage FindOrCreateEntry(
            DateTime utcNow,
            long monotonicTimestamp,
            uint sequenceNumber)
        {
            m_incomingMessages ??= new LinkedList<IncomingMessage>();
            LinkedListNode<IncomingMessage>? node = m_incomingMessages.Last;

            Debug.Assert(m_cache.IsHeldByCurrentThread);
            while (node != null)
            {
                if (node.Value.SequenceNumber == sequenceNumber)
                {
                    node.Value.Timestamp = utcNow;
                    node.Value.MonotonicTimestamp = monotonicTimestamp;
                    return node.Value;
                }

                // A pre-rollover placeholder can precede a numerically smaller message.
                if (IsNewerSequenceNumber(sequenceNumber, node.Value.SequenceNumber))
                {
                    break;
                }

                node = node.Previous;
            }

            var entry = new IncomingMessage
            {
                SequenceNumber = sequenceNumber,
                Timestamp = utcNow,
                MonotonicTimestamp = monotonicTimestamp
            };
            if (node != null)
            {
                m_incomingMessages.AddAfter(node, entry);
            }
            else if (sequenceNumber == 0)
            {
                // Zero is outside the sequence space. Do not put it ahead of pending notifications.
                m_incomingMessages.AddLast(entry);
            }
            else
            {
                m_incomingMessages.AddFirst(entry);
            }

            return entry;
        }

        /// <summary>
        /// Helper to callback event handlers and to catch exceptions.
        /// </summary>
        private void PublishingStateChanged(
            PublishStateChangedEventHandler? callback,
            PublishStateChangedMask newState)
        {
            try
            {
                callback?.Invoke(this, new PublishStateChangedEventArgs(newState));
            }
            catch (Exception e)
            {
                if (m_logger.IsEnabled(LogLevel.Error))
                {
                    m_logger.ErrorWhileRaisingPublishStateChangedEventState(
                        e,
                        newState.ToString(),
                        Id,
                        Session?.SessionId);
                }
            }
        }

        private readonly List<MonitoredItem> m_deletedItems = [];
        private readonly HashSet<MonitoredItem> m_deletingItems = [];
        private event SubscriptionStateChangedEventHandler? m_StateChanged;
        private event PublishStateChangedEventHandler? m_PublishStatusChanged;
        private SubscriptionChangeMask m_changeMask;
        private readonly TimeProvider m_timeProvider;
        private ITimer? m_publishTimer;
        private long m_lastNotificationTime;
        private long m_lastNotificationTimestamp;
        private int m_keepAliveInterval;
        private int m_publishLateCount;

        private readonly BackgroundTaskScope m_backgroundWork =
            new(nameof(Subscription), AmbientMessageContext.Telemetry);

        private bool m_disposed;

        /// <summary>
        /// True while the current asynchronous flow is dispatching one of this
        /// subscription's notification callbacks, i.e. while it runs on the
        /// message worker. Used so a Dispose from inside such a callback does
        /// not block on the worker it is running on.
        /// </summary>
        private readonly AsyncLocal<bool> m_dispatchContext = new();
        private int m_recreateAfterTransferInProgress;
        private int m_transfersInProgress;
        private int m_transferGeneration;
        private int m_republishGeneration;
        private readonly Lock m_cache = new();
        private readonly LinkedList<NotificationMessage> m_messageCache = new();
        private bool m_messagesHandedOut;
        private List<NotificationMessage>? m_releasePending;
        private HashSet<NotificationMessage>? m_detachedLastMessages;
        private const int kMonitoredItemsPerReleasedMessage = 64;
        private ArrayOf<uint> m_availableSequenceNumbers;
        private ConcurrentDictionary<uint, MonitoredItem> m_monitoredItems = new();
        private readonly AsyncAutoResetEvent m_messageWorkerEvent = new();
        private readonly AsyncAutoResetEvent m_incomingRoomEvent = new();
        private static readonly TimeSpan kIncomingRoomPollInterval = TimeSpan.FromSeconds(1);
        private CancellationTokenSource? m_messageWorkerCts;
        private Task? m_messageWorkerTask;
        private int m_outstandingMessageWorkers;
        private uint m_lastSequenceNumberProcessed;
        private bool m_resyncLastSequenceNumberProcessed;
        private LinkedList<IncomingMessage>? m_incomingMessages;

        /// <summary>
        /// The activity source for service calls, resolved once per telemetry
        /// context: the GetActivitySource extension walks the stack to find the
        /// calling assembly, which is too expensive to repeat for every call.
        /// </summary>
        private ActivitySource CachedActivitySource
        {
            get
            {
                ITelemetryContext? telemetry = m_telemetry;
                Tuple<ITelemetryContext?, ActivitySource>? cached = m_activitySource;
                if (cached == null || !ReferenceEquals(cached.Item1, telemetry))
                {
                    cached = Tuple.Create(telemetry, telemetry.GetActivitySource());
                    m_activitySource = cached;
                }
                return cached.Item2;
            }
        }

        private Tuple<ITelemetryContext?, ActivitySource>? m_activitySource;
        private ITelemetryContext? m_telemetry;
        private AcknowledgementScope? m_acknowledgementScope;
        private long m_acknowledgementGeneration;
        private long m_idClaim;
        private long m_supersededIdClaim;

        private readonly ConditionalWeakTable<NotificationData, StrongBox<AcknowledgementHandle>>
            m_acknowledgementHandles = new();

        private ILogger m_logger;
        private ILogger m_eventLogger;

        /// <summary>
        /// A message received from the server cached until is processed or discarded.
        /// </summary>
        private class IncomingMessage
        {
            public uint SequenceNumber;
            public DateTime Timestamp;
            public long MonotonicTimestamp;
            public NotificationMessage? Message;
            public bool Processed;
            public bool Republished;
            public bool RepublishInProgress;
            public int RepublishFailures;

            /// <summary>
            /// Whether the message arrived via Republish, not merely a requested retry.
            /// </summary>
            public bool IsRepublishResponse;
            public bool RepublishImmediately;
            public StatusCode RepublishStatus;
            public bool SavedDuringTransfer;
            public int TransferGeneration;
            public AcknowledgementScope? AcknowledgementScope;
            public INotificationDelivery? Delivery;
            public bool Materializing;

            /// <summary>
            /// Once a transfer has supplied an inventory, a null owner means no copy was reserved.
            /// </summary>
            public bool HasTransferResult;
            public volatile ISession? RepublishOwner;
            public bool NotifySession;
            public long Claim;
        }
    }

    /// <summary>
    /// Flags indicating what has changed in a subscription.
    /// </summary>
    [Flags]
    public enum SubscriptionChangeMask
    {
        /// <summary>
        /// The subscription has not changed.
        /// </summary>
        None = 0x00,

        /// <summary>
        /// The subscription was created on the server.
        /// </summary>
        Created = 0x01,

        /// <summary>
        /// The subscription was deleted on the server.
        /// </summary>
        Deleted = 0x02,

        /// <summary>
        /// The subscription was modified on the server.
        /// </summary>
        Modified = 0x04,

        /// <summary>
        /// Monitored items were added to the subscription (but not created on the server)
        /// </summary>
        ItemsAdded = 0x08,

        /// <summary>
        /// Monitored items were removed to the subscription (but not deleted on the server)
        /// </summary>
        ItemsRemoved = 0x10,

        /// <summary>
        /// Monitored items were created on the server.
        /// </summary>
        ItemsCreated = 0x20,

        /// <summary>
        /// Monitored items were deleted on the server.
        /// </summary>
        ItemsDeleted = 0x40,

        /// <summary>
        /// Monitored items were modified on the server.
        /// </summary>
        ItemsModified = 0x80,

        /// <summary>
        /// Subscription was transferred on the server.
        /// </summary>
        Transferred = 0x100
    }

    /// <summary>
    /// Flags indicating what has changed in a publish state change.
    /// </summary>
    [Flags]
    public enum PublishStateChangedMask
    {
        /// <summary>
        /// The publish state has not changed.
        /// </summary>
        None = 0x00,

        /// <summary>
        /// The publishing stopped.
        /// </summary>
        Stopped = 0x01,

        /// <summary>
        /// The publishing recovered.
        /// </summary>
        Recovered = 0x02,

        /// <summary>
        /// A keep alive message was received.
        /// </summary>
        KeepAlive = 0x04,

        /// <summary>
        /// A republish for a missing message was issued.
        /// </summary>
        Republish = 0x08,

        /// <summary>
        /// The publishing was transferred to another node.
        /// </summary>
        Transferred = 0x10,

        /// <summary>
        /// The publishing was timed out
        /// </summary>
        Timeout = 0x20,

        /// <summary>
        /// Session is not connected
        /// </summary>
        SessionNotConnected = 0x40,

        /// <summary>
        /// Received or missing messages were given up without being delivered,
        /// because the incoming message queue reached its limit. The server
        /// was already told it could discard them, so they cannot be republished.
        /// </summary>
        MessagesLost = 0x80
    }

    /// <summary>
    /// The event arguments provided when the state of a subscription changes.
    /// </summary>
    public class SubscriptionStateChangedEventArgs : EventArgs
    {
        /// <summary>
        /// Creates a new instance.
        /// </summary>
        internal SubscriptionStateChangedEventArgs(SubscriptionChangeMask changeMask)
        {
            Status = changeMask;
        }

        /// <summary>
        /// The changes that have affected the subscription.
        /// </summary>
        public SubscriptionChangeMask Status { get; }
    }

    /// <summary>
    /// The delegate used to receive subscription state change notifications.
    /// </summary>
    public delegate void SubscriptionStateChangedEventHandler(
        Subscription subscription,
        SubscriptionStateChangedEventArgs e);

    /// <summary>
    /// The event arguments provided when the state of a subscription changes.
    /// </summary>
    public class PublishStateChangedEventArgs : EventArgs
    {
        /// <summary>
        /// Creates a new instance.
        /// </summary>
        internal PublishStateChangedEventArgs(PublishStateChangedMask changeMask)
        {
            Status = changeMask;
        }

        /// <summary>
        /// The publish state changes.
        /// </summary>
        public PublishStateChangedMask Status { get; }
    }

    /// <summary>
    /// The delegate used to receive publish state change notifications.
    /// </summary>
    public delegate void PublishStateChangedEventHandler(
        Subscription subscription,
        PublishStateChangedEventArgs e);

    /// <summary>
    /// A collection of subscriptions.
    /// </summary>
    public class SubscriptionCollection : List<Subscription>, ICloneable
    {
        /// <summary>
        /// Initializes an empty collection.
        /// </summary>
        public SubscriptionCollection()
        {
        }

        /// <summary>
        /// Initializes the collection from another collection.
        /// </summary>
        /// <param name="collection">The existing collection to use as the basis of creating this collection</param>
        public SubscriptionCollection(IEnumerable<Subscription> collection)
            : base(collection)
        {
        }

        /// <summary>
        /// Initializes the collection with the specified capacity.
        /// </summary>
        /// <param name="capacity">The max. capacity of the collection</param>
        public SubscriptionCollection(int capacity)
            : base(capacity)
        {
        }

        /// <inheritdoc/>
        public virtual object Clone()
        {
            return (SubscriptionCollection)MemberwiseClone();
        }

        /// <inheritdoc/>
        public new object MemberwiseClone()
        {
            var clone = new SubscriptionCollection();
            clone.AddRange(this.Select(item => (Subscription)item.Clone()));
            return clone;
        }

        /// <summary>
        /// Helper to clone a SubscriptionCollection with event handlers using the
        /// <see cref="Subscription.CloneSubscription(bool)"/> method.
        /// </summary>
        public virtual SubscriptionCollection CloneSubscriptions(bool copyEventhandlers)
        {
            var clone = new SubscriptionCollection();
            clone.AddRange(this.Select(item => item.CloneSubscription(copyEventhandlers)));
            return clone;
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="Subscription"/>.
    /// </summary>
    internal static partial class SubscriptionLog
    {
        [LoggerMessage(EventId = ClientEventIds.Subscription + 0, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId} - Reset Publish Worker exception.")]
        public static partial void SubscriptionIdSubscriptionIdResetPublishWorkerException(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 1, Level = LogLevel.Warning,
            Message = "SubscriptionId {SubscriptionId}: unsolicited Good_SubscriptionTransferred received —" +
                " auto-recreating on the same session (RecoveryPolicy=RecreateOnUnsolicitedTransfer).")]
        public static partial void SubscriptionIdSubscriptionIdUnsolicitedGoodSubscriptionTransferredReceived(
            this ILogger logger,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 2, Level = LogLevel.Information,
            Message = "SubscriptionId {SubscriptionId}: dropped {Count} stale acknowledgement(s) before recovery" +
                " recreate.")]
        public static partial void SubscriptionIdSubscriptionIdDroppedCountStaleAcknowledgement(
            this ILogger logger,
            uint subscriptionId,
            int count);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 3, Level = LogLevel.Information,
            Message = "Subscription recreated on the same session after unsolicited Good_SubscriptionTransferred" +
                " (old SubscriptionId={OldId}, new SubscriptionId={NewId}).")]
        public static partial void SubscriptionRecreatedSameSessionAfterUnsolicited(
            this ILogger logger,
            uint oldId,
            uint newId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 4, Level = LogLevel.Warning,
            Message = "SubscriptionId {DeadId}: recovery after unsolicited Good_SubscriptionTransferred failed;" +
                " the subscription is no longer dispatching notifications until reconnect or manual recreate.")]
        public static partial void SubscriptionIdDeadIdRecoveryAfterUnsolicitedGood(
            this ILogger logger,
            Exception? exception,
            uint deadId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 5, Level = LogLevel.Error,
            Message = "Subscription state change callback exception with change mask 0x{ChangeMask:X2}," +
                " SubscriptionId={SubscriptionId}, SessionId={SessionId}")]
        public static partial void SubscriptionStateChangeCallbackExceptionChange(
            this ILogger logger,
            Exception? exception,
            SubscriptionChangeMask changeMask,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 6, Level = LogLevel.Information,
            Message = "Restored {Count} triggering links for MonitoredItem {TriggeringItemId} in Subscription" +
                " {SubscriptionId}, SessionId={SessionId}")]
        public static partial void RestoredCountTriggeringLinksMonitoredItemTriggeringItemId(
            this ILogger logger,
            int count,
            uint triggeringItemId,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 7, Level = LogLevel.Error,
            Message = "Failed to restore triggering links for MonitoredItem {TriggeringItemId} in Subscription" +
                " {SubscriptionId}, SessionId={SessionId}")]
        public static partial void FailedRestoreTriggeringLinksMonitoredItemTriggeringItemId(
            this ILogger logger,
            Exception? exception,
            uint triggeringItemId,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 8, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId}: Failed to remove transferred subscription from owner" +
                " SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdFailedRemoveTransferredSubscription(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 9, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId}: Failed to add transferred subscription to" +
                " SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdFailedAddTransferredSubscription(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 10, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId}: The server failed to respond to GetMonitoredItems after" +
                " transfer. SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdServerFailedRespondGetMonitoredItems(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 11, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId}: Number of Monitored Items on client and server do not" +
                " match after transfer {Previous}!={New}, SessionId={SessionId}")]
        public static partial void SubscriptionIdSubscriptionIdNumberMonitoredItemsClient(
            this ILogger logger,
            uint subscriptionId,
            int previous,
            int @new,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 12, Level = LogLevel.Information,
            Message = "Session {SessionId}, subscription {SubscriptionName} ({SubscriptionId}): added placeholder" +
                " for missing incoming message with sequence number {MissingSequenceNumber}")]
        public static partial void SessionSessionIdSubscriptionSubscriptionNameSubscriptionIdAdded(
            this ILogger logger,
            NodeId? sessionId,
            string subscriptionName,
            uint subscriptionId,
            uint missingSequenceNumber);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 13, Level = LogLevel.Warning,
            Message = "SubscriptionId {SubscriptionId} skipping PublishResponse Sequence Number" +
                " {SequenceNumber}, SessionId={SessionId}")]
        public static partial void SubscriptionIdSubscriptionIdSkippingPublishResponseSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint sequenceNumber,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 14, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId}: Failed to call ResendData on server")]
        public static partial void SubscriptionIdSubscriptionIdFailedCallResendDataServer(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 15, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId}: Failed to call GetMonitoredItems on server," +
                " SessionId={SessionId}")]
        public static partial void SubscriptionIdSubscriptionIdFailedCallGetMonitoredItemsServer(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 16, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId}: Failed to call SetSubscriptionDurable on server," +
                " SessionId={SessionId}")]
        public static partial void SubscriptionIdSubscriptionIdFailedCallSetSubscriptionDurableServer(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 17, Level = LogLevel.Information,
            Message = "SubscriptionId {SubscriptionId}: Republishing {Count} messages, next sequencenumber" +
                " {SequenceNumber} after transfer. SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdRepublishingCountMessagesNext(
            this ILogger logger,
            uint subscriptionId,
            int count,
            uint sequenceNumber,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 18, Level = LogLevel.Trace,
            Message = "SubscriptionId {SubscriptionId} - Publish Task {TaskId:X8} Started. SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdPublishTaskTaskIdX8(
            this ILogger logger,
            uint subscriptionId,
            int? taskId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 19, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId} - Publish Worker Task {TaskId:X8} Exited Unexpectedly." +
                " SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdPublishWorkerTaskTaskId(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId,
            int? taskId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 20, Level = LogLevel.Trace,
            Message = "SubscriptionId {SubscriptionId} - Publish Task {TaskId:X8} Exited Normally." +
                " SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdPublishTaskTaskIdX82(
            this ILogger logger,
            uint subscriptionId,
            int? taskId,
            NodeId? sessionId);

        [LoggerMessage(
            EventId = ClientEventIds.LegacySubscriptionStateId,
            EventName = "SubscriptionState",
            Level = LogLevel.Trace,
            Message = "Subscription {Context}, Id={Id}, LastNotificationTime={LastNotificationTime:HH:mm:ss}, " +
                "GoodPublishRequestCount={GoodPublishRequestCount}, PublishingInterval={CurrentPublishingInterval}, " +
                "KeepAliveCount={CurrentKeepAliveCount}, PublishingEnabled={CurrentPublishingEnabled}, " +
                "MonitoredItemCount={MonitoredItemCount}, SessionId={SessionId}")]
        public static partial void ClientEventSubscriptionState(
            this ILogger logger,
            string context,
            uint id,
            DateTime lastNotificationTime,
            int goodPublishRequestCount,
            double currentPublishingInterval,
            uint currentKeepAliveCount,
            bool currentPublishingEnabled,
            uint monitoredItemCount,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 22, Level = LogLevel.Information,
            Message = "For subscription {SubscriptionId}, Keep alive count was revised from {Previous} to {New}," +
                " SessionId={SessionId}")]
        public static partial void SubscriptionSubscriptionIdKeepAliveCountRevised(
            this ILogger logger,
            uint subscriptionId,
            uint previous,
            uint @new,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 23, Level = LogLevel.Information,
            Message = "For subscription {SubscriptionId}, Lifetime count was revised from {Previous} to {New}," +
                " SessionId={SessionId}")]
        public static partial void SubscriptionSubscriptionIdLifetimeCountRevisedPrevious(
            this ILogger logger,
            uint subscriptionId,
            uint previous,
            uint @new,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 24, Level = LogLevel.Information,
            Message = "For subscription {SubscriptionId}, Publishing interval was revised from {Previous} to" +
                " {New}, SessionId={SessionId}")]
        public static partial void SubscriptionSubscriptionIdPublishingIntervalRevisedPrevious(
            this ILogger logger,
            uint subscriptionId,
            double previous,
            double @new,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 25, Level = LogLevel.Information,
            Message = "For subscription {SubscriptionId}, Revised lifetime counter (value={LifetimeCounter}) is" +
                " less than three times the keep alive count (value={KeepAliveCount}), SessionId={SessionId}")]
        public static partial void SubscriptionSubscriptionIdRevisedLifetimeCounterValue(
            this ILogger logger,
            uint subscriptionId,
            uint lifetimeCounter,
            uint keepAliveCount,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 26, Level = LogLevel.Information,
            Message = "For subscription {SubscriptionId}, the priority was set to 0.")]
        public static partial void SubscriptionSubscriptionIdPrioritySet(this ILogger logger, uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 27, Level = LogLevel.Information,
            Message = "Adjusted KeepAliveCount from value={Previous} to value={New}, for subscription" +
                " {SubscriptionId}.")]
        public static partial void AdjustedKeepAliveCountValuePreviousValueNew(
            this ILogger logger,
            uint previous,
            uint @new,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 28, Level = LogLevel.Warning,
            Message = "A smaller minLifetimeInterval {LifetimeInterval}ms than session timeout {SessionTimeout}ms" +
                " configured for subscription {SubscriptionId}.")]
        public static partial void SmallerMinLifetimeIntervalLifetimeIntervalMsThanSession(
            this ILogger logger,
            double lifetimeInterval,
            double sessionTimeout,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 29, Level = LogLevel.Information,
            Message = "Adjusted LifetimeCount to value={New}, for subscription {SubscriptionId}. ")]
        public static partial void AdjustedLifetimeCountValueNewSubscriptionSubscriptionId(
            this ILogger logger,
            uint @new,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 30, Level = LogLevel.Warning,
            Message = "Lifetime {LifetimeCount}ms configured for subscription {SubscriptionId} is less than" +
                " session timeout {SessionTimeout}ms.")]
        public static partial void LifetimeLifetimeCountMsConfiguredSubscriptionSubscriptionId(
            this ILogger logger,
            double lifetimeCount,
            uint subscriptionId,
            double sessionTimeout);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 31, Level = LogLevel.Information,
            Message = "Adjusted LifetimeCount from value={Previous}, to value={New}, for subscription" +
                " {SubscriptionId}. ")]
        public static partial void AdjustedLifetimeCountValuePreviousValueNew(
            this ILogger logger,
            uint previous,
            uint @new,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 32, Level = LogLevel.Information,
            Message = "SubscriptionId {SubscriptionId}: Resynced last sequence number processed to" +
                " {SequenceNumber}. SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdResyncedLastSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint sequenceNumber,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 33, Level = LogLevel.Information,
            Message = "Skipped to receive RepublishAsync for subscription" +
                " {SubscriptionId}-{SequenceNumber}-BadMessageNotAvailable, SessionId={SessionId}")]
        public static partial void SkippedReceiveRepublishAsyncSubscriptionSubscriptionIdSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint sequenceNumber,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 34, Level = LogLevel.Debug,
            Message = "Subscription {SubscriptionId}: Delayed message with sequence number {SequenceNumber}," +
                " expected sequence number is {ExpectedSequenceNumber}. SessionId={SessionId}.")]
        public static partial void SubscriptionSubscriptionIdDelayedMessageSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint sequenceNumber,
            uint expectedSequenceNumber,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 35, Level = LogLevel.Warning,
            Message = "StatusChangeNotification received with Status = {Status} for" +
                " SubscriptionId={SubscriptionId}:. SessionId={SessionId}.")]
        public static partial void StatusChangeNotificationReceived(
            this ILogger logger,
            string status,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 36, Level = LogLevel.Error,
            Message = "Error while processing incoming message #{SequenceNumber}." +
                " SubscriptionId={SubscriptionId}, SessionId={SessionId}.")]
        public static partial void ErrorWhileProcessingIncomingMessageSequenceNumber(
            this ILogger logger,
            Exception? exception,
            uint sequenceNumber,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 37, Level = LogLevel.Warning,
            Message = "For subscription {SubscriptionId}, more notifications were received={Count} than the max" +
                " notifications per publish value={MaxNotificationsPerPublish}, SessionId={SessionId}")]
        public static partial void SubscriptionSubscriptionIdMoreNotificationsWereReceived(
            this ILogger logger,
            uint subscriptionId,
            int count,
            uint maxNotificationsPerPublish,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 38, Level = LogLevel.Error,
            Message = "Error while processing incoming messages.")]
        public static partial void ErrorWhileProcessingIncomingMessages(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 39, Level = LogLevel.Information,
            Message = "Publish response contains empty MonitoredItems list for SubscriptionId={SubscriptionId}:." +
                " SessionId={SessionId}.")]
        public static partial void PublishResponseContainsEmptyMonitoredItemsList(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 40, Level = LogLevel.Warning,
            Message = "Publish response contains invalid MonitoredItem. SubscriptionId={SubscriptionId}," +
                " ClientHandle = {ClientHandle}, SessionId={SessionId}")]
        public static partial void PublishResponseContainsInvalidMonitoredItemSubscriptionId(
            this ILogger logger,
            uint subscriptionId,
            uint clientHandle,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 41, Level = LogLevel.Warning,
            Message = "Publish response contains invalid MonitoredItem.SubscriptionId={SubscriptionId}," +
                " ClientHandle = {ClientHandle}, SessionId={SessionId}")]
        public static partial void PublishResponseContainsInvalidMonitoredItemSubscriptionId2(
            this ILogger logger,
            uint subscriptionId,
            uint clientHandle,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 42, Level = LogLevel.Error,
            Message = "Error while raising PublishStateChanged event for state {State}." +
                " SubscriptionId={SubscriptionId}, SessionId={SessionId}.")]
        public static partial void ErrorWhileRaisingPublishStateChangedEventState(
            this ILogger logger,
            Exception? exception,
            string state,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 68, Level = LogLevel.Warning,
            Message = "SubscriptionId {SubscriptionId}: Failed to delete the transferred subscription that" +
                " could not be adopted, SessionId={SessionId}.")]
        public static partial void SubscriptionIdFailedDeleteTransferredSubscription(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 69, Level = LogLevel.Debug,
            Message = "SubscriptionId {SubscriptionId}: Ignored late message with sequence number" +
                " {SequenceNumber}, last processed is {LastSequenceNumber}. SessionId={SessionId}.")]
        public static partial void SubscriptionIdIgnoredAlreadyProcessedSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint sequenceNumber,
            uint lastSequenceNumber,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 70, Level = LogLevel.Information,
            Message = "SubscriptionId {SubscriptionId}: Good_SubscriptionTransferred reports a transfer this" +
                " client made itself; the subscription is kept running.")]
        public static partial void SubscriptionIdIgnoredGoodSubscriptionTransferredOwnTransfer(
            this ILogger logger,
            uint subscriptionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 71, Level = LogLevel.Warning,
            Message = "SubscriptionId {SubscriptionId}: GetMonitoredItems is not available after transfer" +
                " ({StatusCode}), using the {Count} monitored item ids known to the client." +
                " SessionId={SessionId}")]
        public static partial void SubscriptionIdUsingCachedHandlesAfterTransfer(
            this ILogger logger,
            uint subscriptionId,
            StatusCode statusCode,
            int count,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 72, Level = LogLevel.Warning,
            Message = "SubscriptionId {SubscriptionId}: GetMonitoredItems is not available after transfer" +
                " ({StatusCode}) and the monitored item ids are unknown, recreating the subscription." +
                " SessionId={SessionId}")]
        public static partial void SubscriptionIdRecreatingAfterTransfer(
            this ILogger logger,
            uint subscriptionId,
            StatusCode statusCode,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Subscription + 73, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId}: Failed to recreate the subscription after transfer." +
                " SessionId={SessionId}")]
        public static partial void SubscriptionIdFailedRecreateAfterTransfer(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId,
            NodeId? sessionId);
    }
}
