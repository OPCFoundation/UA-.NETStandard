// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Manages a subscription created by a client.
    /// </summary>
    /// <remarks>
    /// Only a <see cref="SubscriptionManager"/> creates subscriptions. The subscription
    /// services and the publish pipeline are internal; <see cref="ISubscription"/> is the
    /// read-only view of a subscription.
    /// </remarks>
    public sealed partial class Subscription :
        IDisposable,
        ISubscriptionPublishPipeline,
        ISubscriptionMonitoredItemLifecycle,
        IMonitoredItemReadySink
    {
        /// <summary>
        /// Initializes the object.
        /// </summary>
        /// <param name="server">The server that owns the subscription.</param>
        /// <param name="session">The session that owns the subscription.</param>
        /// <param name="subscriptionId">The identifier of the subscription.</param>
        /// <param name="publishingInterval">The publishing interval in milliseconds.</param>
        /// <param name="maxLifetimeCount">The maximum lifetime count.</param>
        /// <param name="maxKeepAliveCount">The maximum keep-alive count.</param>
        /// <param name="maxNotificationsPerPublish">The maximum notifications per publish response.</param>
        /// <param name="priority">The subscription priority.</param>
        /// <param name="publishingEnabled">Whether publishing is initially enabled.</param>
        /// <param name="maxMessageCount">The maximum number of retained notification messages.</param>
        internal Subscription(
            IServerInternal server,
            ISession session,
            uint subscriptionId,
            double publishingInterval,
            uint maxLifetimeCount,
            uint maxKeepAliveCount,
            uint maxNotificationsPerPublish,
            byte priority,
            bool publishingEnabled,
            uint maxMessageCount)
            : this(
                server,
                session,
                subscriptionId,
                publishingInterval,
                maxLifetimeCount,
                maxKeepAliveCount,
                maxNotificationsPerPublish,
                priority,
                publishingEnabled,
                maxMessageCount,
                null)
        {
        }

        /// <summary>
        /// Initializes the subscription with an explicit
        /// <see cref="TimeProvider"/> so the monotonic publish-timer expiry can
        /// be mocked in tests.
        /// </summary>
        /// <param name="server">The server that owns the subscription.</param>
        /// <param name="session">The session that owns the subscription.</param>
        /// <param name="subscriptionId">The identifier of the subscription.</param>
        /// <param name="publishingInterval">The publishing interval in milliseconds.</param>
        /// <param name="maxLifetimeCount">The maximum lifetime count.</param>
        /// <param name="maxKeepAliveCount">The maximum keep-alive count.</param>
        /// <param name="maxNotificationsPerPublish">The maximum notifications per publish response.</param>
        /// <param name="priority">The subscription priority.</param>
        /// <param name="publishingEnabled">Whether publishing is initially enabled.</param>
        /// <param name="maxMessageCount">The maximum number of retained notification messages.</param>
        /// <param name="timeProvider">The time provider, or <c>null</c> to use the server or system provider.</param>
        internal Subscription(
            IServerInternal server,
            ISession session,
            uint subscriptionId,
            double publishingInterval,
            uint maxLifetimeCount,
            uint maxKeepAliveCount,
            uint maxNotificationsPerPublish,
            byte priority,
            bool publishingEnabled,
            uint maxMessageCount,
            TimeProvider? timeProvider)
        {
            Id = subscriptionId;
            Session = session ?? throw new ArgumentNullException(nameof(session));
            m_notificationSession = session;
            m_notificationAuthorization = NotificationAuthorization.Capture(session);
            UpdateOwnerIdentity(Session);
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_logger = server.Telemetry.CreateLogger<Subscription>();
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            m_publishingInterval = publishingInterval;
            m_maxLifetimeCount = maxLifetimeCount;
            m_maxKeepAliveCount = maxKeepAliveCount;
            m_maxNotificationsPerPublish = maxNotificationsPerPublish;
            m_publishingEnabled = publishingEnabled;
            Priority = priority;
            m_publishTimerExpiry = m_timeProvider.GetTimestampMilliseconds() + (long)publishingInterval;
            //Per OPC UA spec Part 4 Section 5.13.1.2, the server must send a message (notification or keep-alive)
            //at the end of the first publishing cycle to inform the client the subscription is operational
            //So we initialize the keep-alive counter to maxKeepAliveCount to force a message at the end of the first publish cycle
            m_keepAliveCounter = maxKeepAliveCount;
            m_lifetimeCounter = 0;
            m_waitingForPublish = false;
            m_messageQueue = new SentMessageQueue(
                () => Id,
                maxMessageCount,
                m_server.TryGetSubscriptionStore() as ISubscriptionRetransmissionStore,
                m_logger);
            m_supportsDurable = m_server.MonitoredItemQueueFactory.SupportsDurableQueues;
            IsDurable = false;

            m_monitoredItems = [];
            m_itemsToCheck = new LinkedList<IMonitoredItem>();
            m_itemsToPublish = new LinkedList<IMonitoredItem>();
            m_itemsToTrigger = [];

            // initialize diagnostics.
            Diagnostics = new SubscriptionDiagnosticsDataType
            {
                SessionId = Session.Id,
                SubscriptionId = Id,
                Priority = priority,
                PublishingInterval = publishingInterval,
                MaxKeepAliveCount = maxKeepAliveCount,
                MaxLifetimeCount = maxLifetimeCount,
                MaxNotificationsPerPublish = maxNotificationsPerPublish,
                PublishingEnabled = publishingEnabled,
                ModifyCount = 0,
                EnableCount = 0,
                DisableCount = 0,
                RepublishMessageRequestCount = 0,
                RepublishMessageCount = 0,
                TransferRequestCount = 0,
                TransferredToSameClientCount = 0,
                TransferredToAltClientCount = 0,
                PublishRequestCount = 0,
                DataChangeNotificationsCount = 0,
                EventNotificationsCount = 0,
                NotificationsCount = 0,
                LatePublishRequestCount = 0,
                CurrentKeepAliveCount = 0,
                CurrentLifetimeCount = 0,
                UnacknowledgedMessageCount = 0,
                DiscardedMessageCount = 0,
                MonitoredItemCount = 0,
                DisabledMonitoredItemCount = 0,
                MonitoringQueueOverflowCount = 0,
                NextSequenceNumber = m_messageQueue.NextSequenceNumber
            };

            ServerSystemContext systemContext = m_server.DefaultSystemContext.Copy(session);

            m_diagnosticsId = server.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                systemContext,
                Diagnostics,
                OnUpdateDiagnostics).AsTask().GetAwaiter().GetResult();

            TraceState(LogLevel.Information, TraceStateId.Config, "CREATED");
        }

        /// <summary>
        /// Restore a subscription and its monitored items after a restart from a template
        /// </summary>
        internal static ValueTask<Subscription> RestoreAsync(
            IServerInternal server,
            IStoredSubscription storedSubscription,
            CancellationToken cancellationToken = default)
        {
            return RestoreAsync(server, storedSubscription, null, cancellationToken);
        }

        /// <summary>
        /// Restore a subscription and its monitored items after a restart from a template
        /// with an explicit <see cref="TimeProvider"/>.
        /// </summary>
        internal static ValueTask<Subscription> RestoreAsync(
            IServerInternal server,
            IStoredSubscription storedSubscription,
            TimeProvider? timeProvider,
            CancellationToken cancellationToken = default)
        {
            return RestoreAsync(server, storedSubscription, timeProvider, null, cancellationToken);
        }

        /// <summary>
        /// Restore a subscription whose queued events are charged to
        /// <paramref name="eventQueueBudget"/>.
        /// </summary>
        internal static async ValueTask<Subscription> RestoreAsync(
            IServerInternal server,
            IStoredSubscription storedSubscription,
            TimeProvider? timeProvider,
            EventQueueBudget? eventQueueBudget,
            CancellationToken cancellationToken)
        {
            var subscription = new Subscription(server, storedSubscription, timeProvider);
            if (eventQueueBudget != null)
            {
                subscription.EventQueueBudget = eventQueueBudget;
            }
            try
            {
                await subscription.LoadRetransmissionStateAsync(cancellationToken).ConfigureAwait(false);

                await subscription.RestoreMonitoredItemsAsync(storedSubscription.MonitoredItems, cancellationToken)
                    .ConfigureAwait(false);

                subscription.RestoreTriggeringLinks(
                    (storedSubscription as IStoredSubscriptionTriggering)?.TriggeringLinks);
            }
            catch
            {
                // The subscription is not returned, so release its monitored items
                // and diagnostics here; the stored item queues are kept for a retry.
                try
                {
                    await subscription.ReleaseAbortedRestoreAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    subscription.m_logger.DeleteItemsForSubscriptionFailed(e);
                }
                finally
                {
                    subscription.Dispose();
                }
                throw;
            }

            return subscription;
        }

        /// <summary>
        /// Rebuilds the triggering links between restored monitored items
        /// (OPC 10000-4 §5.13.1.6). Links to or from items that could not be restored
        /// are dropped.
        /// </summary>
        private void RestoreTriggeringLinks(
            IReadOnlyDictionary<uint, IReadOnlyList<uint>>? triggeringLinks)
        {
            if (triggeringLinks == null)
            {
                return;
            }

            lock (m_lock)
            {
                foreach (KeyValuePair<uint, IReadOnlyList<uint>> link in triggeringLinks)
                {
                    if (link.Value == null ||
                        !m_monitoredItems.ContainsKey(link.Key) ||
                        m_itemsToTrigger.ContainsKey(link.Key))
                    {
                        continue;
                    }

                    var triggeredItems = new List<ITriggeredMonitoredItem>(
                        Math.Min(link.Value.Count, kMaxTriggeringLinks - m_triggeringLinkCount));
                    var linkedIds = new HashSet<uint>();
                    foreach (uint linkedItemId in link.Value)
                    {
                        if (m_triggeringLinkCount >= kMaxTriggeringLinks)
                        {
                            break;
                        }
                        if (m_monitoredItems.TryGetValue(
                                linkedItemId,
                                out LinkedListNode<IMonitoredItem>? linkedNode) &&
                            linkedIds.Add(linkedItemId))
                        {
                            triggeredItems.Add(linkedNode.Value);
                            AddTriggeredTarget(linkedItemId);
                        }
                    }

                    if (triggeredItems.Count > 0)
                    {
                        m_itemsToTrigger[link.Key] = triggeredItems;
                    }
                }
            }
        }

        /// <summary>
        /// Initialize subscription after a restart from a template
        /// </summary>
        private Subscription(IServerInternal server, IStoredSubscription storedSubscription)
            : this(server, storedSubscription, null)
        {
        }

        /// <summary>
        /// Initialize subscription after a restart from a template with an
        /// explicit <see cref="TimeProvider"/>.
        /// </summary>
        private Subscription(
            IServerInternal server,
            IStoredSubscription storedSubscription,
            TimeProvider? timeProvider)
        {
            if (server.IsRunning)
            {
                throw new InvalidOperationException(
                    "Subscription restore can only occur on startup");
            }

            m_server = server;
            m_logger = server.Telemetry.CreateLogger<Subscription>();
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            Session = null!;
            Id = storedSubscription.Id;
            m_publishingInterval = storedSubscription.PublishingInterval;
            m_maxLifetimeCount = storedSubscription.MaxLifetimeCount;
            m_lifetimeCounter = storedSubscription.LifetimeCounter;
            m_maxKeepAliveCount = storedSubscription.MaxKeepaliveCount;
            m_maxNotificationsPerPublish = storedSubscription.MaxNotificationsPerPublish;
            m_publishingEnabled = storedSubscription is not IStoredSubscriptionState storedState || storedState.PublishingEnabled;
            Priority = storedSubscription.Priority;
            m_publishTimerExpiry = m_timeProvider.GetTimestampMilliseconds() +
                (long)storedSubscription.PublishingInterval;
            m_keepAliveCounter = 0;
            m_waitingForPublish = false;
            m_messageQueue = SentMessageQueue.CreateRestored(
                () => Id,
                storedSubscription.MaxMessageCount,
                m_server.TryGetSubscriptionStore() as ISubscriptionRetransmissionStore,
                m_logger,
                storedSubscription.SentMessages,
                storedSubscription.SequenceNumber,
                storedSubscription.LastSentMessage);
            m_supportsDurable = m_server.MonitoredItemQueueFactory.SupportsDurableQueues;
            IsDurable = storedSubscription.IsDurable;
            // UserIdentityToken is null for anonymous sessions; the owner is then an
            // anonymous identity, so EffectiveIdentity is never null before a Session
            // reclaims the subscription (TransferSubscriptions checks its token type).
            m_savedOwnerIdentity = storedSubscription.UserIdentityToken != null
                ? new UserIdentity(storedSubscription.UserIdentityToken)
                : new UserIdentity();
            m_ownerUserTokenType = m_savedOwnerIdentity.TokenType;
            m_ownerClientApplicationUri = storedSubscription is IStoredSubscriptionState ownerState
                ? ownerState.OwnerClientApplicationUri
                : null;
            if (storedSubscription.UserIdentityToken != null)
            {
                ClientUserIdResolver.TryResolveContinuityKey(
                    m_savedOwnerIdentity.TokenHandler,
                    m_savedOwnerIdentity,
                    out m_ownerClientUserId);
            }

            m_monitoredItems = [];
            m_itemsToCheck = new LinkedList<IMonitoredItem>();
            m_itemsToPublish = new LinkedList<IMonitoredItem>();
            m_itemsToTrigger = [];

            // initialize diagnostics.
            Diagnostics = new SubscriptionDiagnosticsDataType
            {
                SubscriptionId = Id,
                Priority = Priority,
                PublishingInterval = m_publishingInterval,
                MaxKeepAliveCount = m_maxKeepAliveCount,
                MaxLifetimeCount = m_maxLifetimeCount,
                MaxNotificationsPerPublish = m_maxNotificationsPerPublish,
                PublishingEnabled = m_publishingEnabled,
                ModifyCount = 0,
                EnableCount = 0,
                DisableCount = 0,
                RepublishMessageRequestCount = 0,
                RepublishMessageCount = 0,
                TransferRequestCount = 0,
                TransferredToSameClientCount = 0,
                TransferredToAltClientCount = 0,
                PublishRequestCount = 0,
                DataChangeNotificationsCount = 0,
                EventNotificationsCount = 0,
                NotificationsCount = 0,
                LatePublishRequestCount = 0,
                CurrentKeepAliveCount = 0,
                CurrentLifetimeCount = 0,
                UnacknowledgedMessageCount = 0,
                DiscardedMessageCount = 0,
                MonitoredItemCount = 0,
                DisabledMonitoredItemCount = 0,
                MonitoringQueueOverflowCount = 0,
                NextSequenceNumber = m_messageQueue.NextSequenceNumber
            };

            ServerSystemContext systemContext = m_server.DefaultSystemContext.Copy();

            m_diagnosticsId = server.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                systemContext,
                Diagnostics,
                OnUpdateDiagnostics).AsTask().GetAwaiter().GetResult();

            TraceState(LogLevel.Information, TraceStateId.Config, "RESTORED");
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
        private void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (m_lock)
                {
                    EndValuePublications();
                    foreach (KeyValuePair<uint, LinkedListNode<IMonitoredItem>> monitoredItemKVP in m_monitoredItems)
                    {
                        if (monitoredItemKVP.Value?.Value is { } monitoredItem)
                        {
                            ReleaseMonitoredItemOwnership(monitoredItem);
                            monitoredItem.Dispose();
                        }
                    }

                    m_monitoredItems.Clear();
                    m_messageQueue.Clear();
                    m_itemsToCheck.Clear();
                    m_itemsToPublish.Clear();
                    ClearReadyCandidates();
                }
                EventQueueBudget.Close();
            }
        }

        /// <summary>
        /// The memory that the queued events of the subscription may hold. The subscription
        /// manager sets it before the subscription has monitored items; a subscription created
        /// without a manager has the default limit.
        /// </summary>
        internal EventQueueBudget EventQueueBudget { get; set; } =
            new(ServerConfiguration.DefaultMaxEventQueueMemoryPerSubscription);

        /// <summary>
        /// The session that owns the monitored item.
        /// </summary>
        public ISession Session { get; private set; } = null!;

        /// <summary>
        /// The unique identifier assigned to the subscription.
        /// </summary>
        public uint Id { get; }

        /// <summary>
        /// The subscriptions owner identity.
        /// </summary>
        public IUserIdentity EffectiveIdentity
            => Session != null ? Session.EffectiveIdentity : m_savedOwnerIdentity!;

        /// <summary>
        /// The identifier for the session that owns the subscription.
        /// </summary>
        public NodeId SessionId
        {
            get
            {
                lock (m_lock)
                {
                    if (Session == null)
                    {
                        return default;
                    }

                    return Session.Id;
                }
            }
        }

        /// <summary>
        /// True if the subscription is set to durable and supports long lifetime and queue size
        /// </summary>
        public bool IsDurable { get; private set; }

        /// <summary>
        /// True once the subscription has been deleted. Set when <see cref="DeleteAsync"/> is
        /// called and never cleared: a deleted subscription is on its way out and must not serve
        /// any further work.
        /// </summary>
        public bool IsDeleted => Volatile.Read(ref m_deleted) != 0;

        /// <summary>
        /// Applies an update to the subscription diagnostics while holding the
        /// subscription's diagnostics lock.
        /// </summary>
        /// <remarks>
        /// Replaces the former <c>DiagnosticsLock</c> and <c>DiagnosticsWriteLock</c>
        /// properties. The subscription owns its lock and never hands it out, so callers
        /// cannot participate in - or deadlock against - the server's locking order. The
        /// diagnostic nodes are marked dirty inside the critical section; the old
        /// <c>DiagnosticsWriteLock</c> getter did that outside the lock it then returned.
        /// </remarks>
        /// <param name="update">The mutation to apply to the diagnostics.</param>
        /// <exception cref="ArgumentNullException">Thrown if update is null.</exception>
        internal void UpdateDiagnostics(Action<SubscriptionDiagnosticsDataType> update)
        {
            if (update == null)
            {
                throw new ArgumentNullException(nameof(update));
            }

            lock (m_diagnosticsLock)
            {
                update.Invoke(Diagnostics);
                MarkDiagnosticsDirty();
            }
        }

        /// <summary>
        /// Reads a value derived from the subscription diagnostics while holding the
        /// subscription's diagnostics lock.
        /// </summary>
        /// <remarks>
        /// Do not let the diagnostics object itself escape the callback: once the lock is
        /// released, any field read from it is unsynchronized.
        /// </remarks>
        /// <typeparam name="TResult">The type of the value produced.</typeparam>
        /// <param name="read">The projection applied to the diagnostics.</param>
        /// <exception cref="ArgumentNullException">Thrown if read is null.</exception>
        public TResult ReadDiagnostics<TResult>(
            Func<SubscriptionDiagnosticsDataType, TResult> read)
        {
            if (read == null)
            {
                throw new ArgumentNullException(nameof(read));
            }

            lock (m_diagnosticsLock)
            {
                return read.Invoke(Diagnostics);
            }
        }

        /// <summary>
        /// Marks the diagnostic nodes dirty so the next scan refreshes them.
        /// </summary>
        /// <remarks>
        /// Must be called with <c>m_diagnosticsLock</c> held. Sets a flag consumed by the
        /// read paths and the periodic scan timer; it does not perform a scan.
        /// </remarks>
        private void MarkDiagnosticsDirty()
        {
            m_server?.TryGetDiagnostics()?.ForceDiagnosticsScan();
        }

        /// <summary>
        /// Gets the current diagnostics for the subscription.
        /// </summary>
        public SubscriptionDiagnosticsDataType Diagnostics { get; }

        /// <summary>
        /// The publishing rate for the subscription.
        /// </summary>
        public double PublishingInterval
        {
            get
            {
                lock (m_lock)
                {
                    return m_publishingInterval;
                }
            }
        }

        /// <summary>
        /// The number of monitored items.
        /// </summary>
        public int MonitoredItemCount
        {
            get
            {
                lock (m_lock)
                {
                    return m_monitoredItems.Count;
                }
            }
        }

        /// <summary>
        /// The priority assigned to the subscription.
        /// </summary>
        public byte Priority { get; private set; }

        /// <inheritdoc/>
        public bool HasMonitoredItems(IAsyncNodeManager nodeManager)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            lock (m_lock)
            {
                return m_monitoredItems.Values.Any(monitoredItem =>
                    !MonitoredItemBinding.IsDetached(monitoredItem.Value) &&
                    IsOwnedBy(monitoredItem.Value, nodeManager));
            }
        }

        /// <inheritdoc/>
        bool ISubscriptionMonitoredItemLifecycle.ContainsMonitoredItem(
            IMonitoredItem monitoredItem)
        {
            lock (m_lock)
            {
                return m_monitoredItems.TryGetValue(
                        monitoredItem.Id,
                        out LinkedListNode<IMonitoredItem>? node) &&
                    ReferenceEquals(node.Value, monitoredItem);
            }
        }

        /// <summary>
        /// Temporarily includes an externally owned item in membership without creating or rebinding its source.
        /// </summary>
        /// <param name="monitoredItem">The item whose lifetime remains with its caller.</param>
        /// <returns>A lease removing only this membership when disposed.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="monitoredItem"/> is null.</exception>
        internal IDisposable IncludeExternalMonitoredItem(IMonitoredItem monitoredItem)
        {
            if (monitoredItem is null)
            {
                throw new ArgumentNullException(nameof(monitoredItem));
            }
            var membership = new ExternalItemMembership(this, monitoredItem);
            lock (m_lock)
            {
                m_monitoredItems.Add(monitoredItem.Id, new LinkedListNode<IMonitoredItem>(monitoredItem));
            }
            return membership;
        }

        /// <summary>
        /// Removes a temporary external membership without deleting its item or changing a replacement.
        /// </summary>
        private sealed class ExternalItemMembership : IDisposable
        {
            /// <summary>
            /// Creates an unregistered membership owned by the caller.
            /// </summary>
            public ExternalItemMembership(Subscription subscription, IMonitoredItem item)
            {
                m_subscription = subscription;
                m_item = item;
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                Subscription? subscription = Interlocked.Exchange(ref m_subscription, null);
                if (subscription is null)
                {
                    return;
                }
                lock (subscription.m_lock)
                {
                    if (subscription.m_monitoredItems.TryGetValue(
                        m_item.Id, out LinkedListNode<IMonitoredItem>? node) &&
                        ReferenceEquals(node.Value, m_item))
                    {
                        subscription.m_monitoredItems.Remove(m_item.Id);
                    }
                }
            }

            /// <summary>The subscription until membership is released.</summary>
            private Subscription? m_subscription;

            /// <summary>The externally owned item whose exact membership is removed.</summary>
            private readonly IMonitoredItem m_item;
        }

        private static bool IsOwnedBy(
            IMonitoredItem monitoredItem,
            IAsyncNodeManager nodeManager)
        {
            return ReferenceEquals(monitoredItem.NodeManager, nodeManager);
        }

        /// <summary>
        /// Deletes the subscription.
        /// </summary>
        /// <remarks>
        /// Once deletion starts, monitored-item cleanup is not cancelled. Diagnostics
        /// teardown follows that cleanup so cancellation or shutdown cannot leave items registered.
        /// </remarks>
        internal ValueTask DeleteAsync(OperationContext context, CancellationToken cancellationToken = default)
        {
            return DeleteCoreAsync(context, keepStoredQueues: false);
        }

        /// <summary>
        /// Releases a subscription whose restore was aborted. Its monitored items are
        /// removed from the node managers and disposed and its diagnostics are deleted
        /// as by <see cref="DeleteAsync"/>, but the stored contents of the item queues
        /// are kept, because a retry of the restore needs them.
        /// </summary>
        internal ValueTask ReleaseAbortedRestoreAsync()
        {
            return DeleteCoreAsync(null, keepStoredQueues: true);
        }

        /// <summary>
        /// The subscription that runs the publish pipeline for a subscription view.
        /// </summary>
        /// <remarks>
        /// The only place the server tells a <see cref="Subscription"/> from another
        /// <see cref="ISubscription"/>. The publish pipeline drives subscriptions through an
        /// internal contract that only <see cref="Subscription"/> implements, so an
        /// <see cref="ISubscription"/> of another type (a test double, or the result of an
        /// override that did not create a <see cref="Subscription"/>) is never published:
        /// the subscription manager refuses it, and monitored items skip the pipeline calls.
        /// </remarks>
        /// <param name="subscription">The subscription view.</param>
        /// <returns>The subscription, or <c>null</c> for an <see cref="ISubscription"/> of another type.</returns>
        internal static Subscription? Resolve(ISubscription? subscription)
        {
            return subscription as Subscription;
        }

        /// <inheritdoc/>
        string? ISubscriptionPublishPipeline.OwnerClientApplicationUri => OwnerClientApplicationUri;

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.CompleteValuePublications(NotificationMessage message)
        {
            CompleteValuePublications(message);
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.CommitRestoredQueues()
        {
            CommitRestoredQueues();
        }

        /// <inheritdoc/>
        ValueTask ISubscriptionPublishPipeline.ReleaseAbortedRestoreAsync()
        {
            return ReleaseAbortedRestoreAsync();
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.UpdateDiagnostics(Action<SubscriptionDiagnosticsDataType> update)
        {
            UpdateDiagnostics(update);
        }

        /// <inheritdoc/>
        ValueTask ISubscriptionPublishPipeline.DeleteAsync(
            OperationContext context,
            CancellationToken cancellationToken)
        {
            return DeleteAsync(context, cancellationToken);
        }

        /// <inheritdoc/>
        bool ISubscriptionPublishPipeline.IsTransferIdentityCompatible(ISession targetSession)
        {
            return IsTransferIdentityCompatible(targetSession);
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.ResendData(OperationContext context)
        {
            ResendData(context);
        }

        /// <inheritdoc/>
        NotificationMessage ISubscriptionPublishPipeline.Republish(
            OperationContext context,
            uint retransmitSequenceNumber)
        {
            return Republish(context, retransmitSequenceNumber);
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.Modify(
            OperationContext context,
            double publishingInterval,
            uint maxLifetimeCount,
            uint maxKeepAliveCount,
            uint maxNotificationsPerPublish,
            byte priority)
        {
            Modify(
                context,
                publishingInterval,
                maxLifetimeCount,
                maxKeepAliveCount,
                maxNotificationsPerPublish,
                priority);
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.SetPublishingMode(OperationContext context, bool publishingEnabled)
        {
            SetPublishingMode(context, publishingEnabled);
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.SetTriggering(
            OperationContext context,
            uint triggeringItemId,
            ArrayOf<uint> linksToAdd,
            ArrayOf<uint> linksToRemove,
            out ArrayOf<StatusCode> addResults,
            out ArrayOf<DiagnosticInfo> addDiagnosticInfos,
            out ArrayOf<StatusCode> removeResults,
            out ArrayOf<DiagnosticInfo> removeDiagnosticInfos)
        {
            SetTriggering(
                context,
                triggeringItemId,
                linksToAdd,
                linksToRemove,
                out addResults,
                out addDiagnosticInfos,
                out removeResults,
                out removeDiagnosticInfos);
        }

        /// <inheritdoc/>
        ValueTask<CreateMonitoredItemsResponse> ISubscriptionPublishPipeline.CreateMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            CancellationToken cancellationToken)
        {
            return CreateMonitoredItemsAsync(context, timestampsToReturn, itemsToCreate, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask<ModifyMonitoredItemsResponse> ISubscriptionPublishPipeline.ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            CancellationToken cancellationToken)
        {
            return ModifyMonitoredItemsAsync(context, timestampsToReturn, itemsToModify, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask<DeleteMonitoredItemsResponse> ISubscriptionPublishPipeline.DeleteMonitoredItemsAsync(
            OperationContext context,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken)
        {
            return DeleteMonitoredItemsAsync(context, monitoredItemIds, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)>
            ISubscriptionPublishPipeline.SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken)
        {
            return SetMonitoringModeAsync(context, monitoringMode, monitoredItemIds, cancellationToken);
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.ValidateConditionRefresh(OperationContext context)
        {
            ValidateConditionRefresh(context);
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.ValidateConditionRefresh2(
            OperationContext context,
            uint monitoredItemId)
        {
            ValidateConditionRefresh2(context, monitoredItemId);
        }

        /// <inheritdoc/>
        ValueTask ISubscriptionPublishPipeline.ConditionRefreshAsync(CancellationToken cancellationToken)
        {
            return ConditionRefreshAsync(cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask ISubscriptionPublishPipeline.ConditionRefresh2Async(
            uint monitoredItemId,
            CancellationToken cancellationToken)
        {
            return ConditionRefresh2Async(monitoredItemId, cancellationToken);
        }

        /// <inheritdoc/>
        ServiceResult ISubscriptionPublishPipeline.SetSubscriptionDurable(uint maxLifetimeCount)
        {
            return SetSubscriptionDurable(maxLifetimeCount);
        }

        /// <inheritdoc/>
        IStoredSubscription ISubscriptionPublishPipeline.ToStorableSubscription()
        {
            return ToStorableSubscription();
        }

        /// <summary>
        /// Writes the queues the restore of the monitored items staged to their
        /// storage. Called once every stored subscription was restored.
        /// </summary>
        internal void CommitRestoredQueues()
        {
            List<IMonitoredItem> monitoredItems;
            lock (m_lock)
            {
                monitoredItems = [.. m_monitoredItems.Values.Select(node => node.Value)];
            }

            foreach (IMonitoredItem monitoredItem in monitoredItems)
            {
                MonitoredItemBinding.Find(monitoredItem)?.CommitQueueRestore();
            }
        }

        private async ValueTask DeleteCoreAsync(OperationContext? context, bool keepStoredQueues)
        {
            // Mark the subscription deleted first so any concurrent service call that reaches a
            // publicly callable method fails fast with Bad_SubscriptionIdInvalid instead of
            // operating on a subscription that is being torn down.
            Volatile.Write(ref m_deleted, 1);
            EndValuePublications();

            try
            {
                TraceState(LogLevel.Information, TraceStateId.Deleted, "DELETED");

                // detach the monitored items from the subscription.
                List<IMonitoredItem> monitoredItems;
                lock (m_lock)
                {
                    monitoredItems = [.. m_monitoredItems.Values.Select(node => node.Value)];
                    foreach (IMonitoredItem monitoredItem in monitoredItems)
                    {
                        ReleaseMonitoredItemOwnership(monitoredItem);
                    }
                    m_monitoredItems.Clear();
                    ClearTriggeringLinks();
                    m_itemsToCheck.Clear();
                    m_itemsToPublish.Clear();
                    ClearReadyCandidates();
                }

                if (keepStoredQueues)
                {
                    foreach (IMonitoredItem monitoredItem in monitoredItems)
                    {
                        MonitoredItemBinding.Find(monitoredItem)?.AbortQueueRestore();
                    }
                }

                if (monitoredItems.Count > 0)
                {
                    using OperationContext? ownedContext = context is null
                        ? new OperationContext(
                            new RequestHeader
                            {
                                ReturnDiagnostics = (int)DiagnosticsMasks.OperationSymbolicIdAndText
                            },
                            null,
                            RequestType.Unknown,
                            RequestLifetime.None)
                        : null;

                    var errors = new List<ServiceResult>(monitoredItems.Count);
                    for (int ii = 0; ii < monitoredItems.Count; ii++)
                    {
                        errors.Add(null!);
                    }

                    try
                    {
                        await m_server.NodeManager
                            .DeleteMonitoredItemsAsync(
                                context ?? ownedContext!, Id, monitoredItems, errors, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        foreach (IMonitoredItem monitoredItem in monitoredItems)
                        {
                            monitoredItem?.Dispose();
                        }
                    }
                }
            }
            catch (Exception e)
            {
                m_logger.DeleteItemsForSubscriptionFailed(e);
            }

            EventQueueBudget.Close();

            if (!m_diagnosticsId.IsNull)
            {
                ServerSystemContext systemContext = m_server.DefaultSystemContext.Copy(Session);
                await m_server.Diagnostics.DeleteSubscriptionDiagnosticsAsync(
                    systemContext, m_diagnosticsId, CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Checks if the subscription is ready to publish.
        /// </summary>
        PublishingState ISubscriptionPublishPipeline.PublishTimerExpired()
        {
            return PublishTimerExpired(publishRequestQueued: false);
        }

        /// <inheritdoc/>
        PublishingState ISubscriptionPublishPipeline.PublishTimerExpired(bool publishRequestQueued)
        {
            return PublishTimerExpired(publishRequestQueued);
        }

        private PublishingState PublishTimerExpired(bool publishRequestQueued)
        {
            lock (m_lock)
            {
                // OPC 10000-4 §5.14.1.2, Table 79 handles TransferSubscriptions as a single transition
                // that sets the new Session, returns the response and issues Good_SubscriptionTransferred.
                if (m_transferInProgress)
                {
                    return PublishingState.Idle;
                }

                long currentTime = m_timeProvider.GetTimestampMilliseconds();

                // check if publish interval has elapsed; a sweep that runs exactly at the
                // deadline counts as elapsed.
                if (m_publishTimerExpiry > currentTime)
                {
                    // check if waiting for publish.
                    if (m_waitingForPublish)
                    {
                        return PublishingState.WaitingForPublish;
                    }

                    return PublishingState.Idle;
                }

                // set next expiry time. The publish timer sweep runs on its own cadence, and
                // when it runs at the publishing interval a sweep that wakes a little late
                // can find the subscription a whole interval behind. Advancing by one
                // interval keeps that expiry due for the next sweep instead of dropping a
                // publishing cycle; only a subscription that is still behind by a whole
                // interval after that (a stalled sweep) skips the missed expiries.
                long publishingInterval = (long)m_publishingInterval;
                m_publishTimerExpiry += publishingInterval;
                if (m_publishTimerExpiry <= currentTime - publishingInterval)
                {
                    while (m_publishTimerExpiry <= currentTime)
                    {
                        m_publishTimerExpiry += publishingInterval;
                    }
                }

                // OPC 10000-4 §5.14.1.2 row 27: the LifetimeCounter is decremented when the
                // publishing timer expires while no Publish request is queued
                // (PublishingReqQueued == FALSE) and reset while one is queued, in the NORMAL,
                // LATE and KEEPALIVE states alike. It is also reset when a NotificationMessage
                // or keep-alive is sent or a request acknowledges a message, so it only
                // reaches MaxLifetimeCount when the client has stopped sending Publish
                // requests. A subscription already waiting for a request (LATE) did not get
                // the queued one, so it keeps counting.
                if (publishRequestQueued && !m_waitingForPublish)
                {
                    m_lifetimeCounter = 0;
                }
                else
                {
                    m_lifetimeCounter++;
                }

                // A subscription that was already waiting for a Publish request when the
                // timer expired has entered the LATE state; count the entry only once per
                // episode (Part 5 §12.15 latePublishRequestCount).
                bool enteredLate = m_waitingForPublish && !m_isLate;
                m_isLate = m_waitingForPublish;

                lock (m_diagnosticsLock)
                {
                    if (enteredLate)
                    {
                        Diagnostics.LatePublishRequestCount++;
                    }
                    Diagnostics.CurrentLifetimeCount = m_lifetimeCounter;
                    MarkDiagnosticsDirty();
                }

                if (m_lifetimeCounter >= m_maxLifetimeCount)
                {
                    TraceState(LogLevel.Information, TraceStateId.Deleted, "EXPIRED");
                    return PublishingState.Expired;
                }

                // increment keep alive counter.
                m_keepAliveCounter++;

                lock (m_diagnosticsLock)
                {
                    Diagnostics.CurrentKeepAliveCount = m_keepAliveCounter;
                    MarkDiagnosticsDirty();
                }

                // check for monitored items.
                if (m_publishingEnabled && Session != null)
                {
                    PromoteReadyMonitoredItems();

                    if (m_itemsToPublish.Count > 0 ||
                        m_messageQueue.LastSentMessage < m_messageQueue.SentCount)
                    {
                        if (!m_waitingForPublish)
                        {
                            // TraceState(LogLevel.Trace, TraceStateId.Deleted, "READY TO PUBLISH");
                        }

                        m_waitingForPublish = true;
                        return PublishingState.NotificationsAvailable;
                    }
                }

                // check if keep alive expired.
                if (m_keepAliveCounter >= m_maxKeepAliveCount)
                {
                    if (!m_waitingForPublish)
                    {
                        // TraceState(LogLevel.Trace, TraceStateId.Items, "READY TO KEEPALIVE");
                    }

                    m_waitingForPublish = true;
                    return PublishingState.NotificationsAvailable;
                }

                // do nothing.
                return PublishingState.Idle;
            }
        }

        /// <summary>
        /// Moves the monitored items that have data to report from the check list to the
        /// publish list, including items linked to a triggering item that has data.
        /// </summary>
        /// <remarks>
        /// The caller holds <c>m_lock</c>. Only the items that signalled pending
        /// notifications since they were last looked at are checked
        /// (<see cref="IMonitoredItem.IsReadySignaling"/>), so the cost follows the number of
        /// changed items rather than the size of the subscription. A subscription that has
        /// an item which cannot signal scans all items, as before.
        /// </remarks>
        private void PromoteReadyMonitoredItems()
        {
            // a change an item made to itself outside of a publish may have made a
            // ready-to-report signal stale. Invalidations are consumed before the intake is
            // taken, so the candidate of an item that signalled and then invalidated is in
            // this pass; a newer invalidation is also honoured now but kept for the next pass.
            bool invalidated = Interlocked.Exchange(ref m_readinessInvalidated, 0) != 0;

            TakeReadyIntake();

            // an item the subscription does not know to signal: a custom IMonitoredItem.
            if (m_monitoredItems.Count != m_signalingItemCount)
            {
                // the scan reads every item, but the candidates it leaves keep their flags
                // for when the subscription stops scanning.
                m_recheckReadyCandidates |= invalidated;
                DropPublishListCandidates();
                ScanAllMonitoredItems();
                return;
            }

            // so may a configuration change.
            bool recheck = invalidated ||
                m_recheckReadyCandidates ||
                Volatile.Read(ref m_readinessInvalidated) != 0;
            m_recheckReadyCandidates = false;

            // compacts the candidates in place; triggered items may be appended while the
            // list is walked and are checked in the same pass.
            int kept = 0;
            for (int ii = 0; ii < m_readyCandidates.Count; ii++)
            {
                ReadyCandidate candidate = m_readyCandidates[ii];
                IMonitoredItem monitoredItem = candidate.Item;

                if (!m_monitoredItems.TryGetValue(
                        candidate.Id,
                        out LinkedListNode<IMonitoredItem>? node) ||
                    !ReferenceEquals(node.Value, monitoredItem))
                {
                    // deleted.
                    monitoredItem.ReleaseReadySignal();
                    continue;
                }

                if (!ReferenceEquals(node.List, m_itemsToCheck))
                {
                    // already in the publish list, which holds the signal and checks the
                    // item again when it leaves the list.
                    continue;
                }

                // The item said it was ready to report when it signalled, and a value or the
                // passing time does not take that back: move it without reading it, so the
                // publish step is its only cold touch. The publish list keeps the signal.
                if (candidate.ReadyToReport && !recheck)
                {
                    m_itemsToCheck.Remove(node);
                    m_itemsToPublish.AddLast(node);
                    TriggerLinkedItems(monitoredItem, promoteTriggeredItems: true);
                    continue;
                }

                IMonitoredItem signaling = monitoredItem;
                bool ready = IsReadyToReport(monitoredItem);
                if (ready)
                {
                    m_itemsToCheck.Remove(node);
                    m_itemsToPublish.AddLast(node);
                }

                // update any triggered items; ready ones are appended to the publish list.
                TriggerLinkedItems(monitoredItem, promoteTriggeredItems: true);

                if (ready)
                {
                    continue;
                }

                if (signaling.HasPendingNotifications)
                {
                    m_readyCandidates[kept++] = new ReadyCandidate(monitoredItem, candidate.Id, false);
                    continue;
                }

                // a value queued after the flags were read signals again; one queued before
                // the release is seen by the second check.
                signaling.ReleaseReadySignal();
                if (signaling.HasPendingNotifications &&
                    signaling.TryAcquireReadySignal())
                {
                    m_readyCandidates[kept++] = new ReadyCandidate(monitoredItem, candidate.Id, false);
                }
            }

            m_readyCandidates.RemoveRange(kept, m_readyCandidates.Count - kept);
        }

        /// <summary>
        /// Drops the candidates whose item is in the publish list or deleted while the
        /// subscription scans all items, so the candidates stay bounded until the
        /// subscription uses them again.
        /// </summary>
        /// <remarks>
        /// The caller holds <c>m_lock</c>. The publish list releases the signal of an item
        /// when the item leaves it and adds a new candidate when something is pending, so
        /// the entries of those items are not needed.
        /// </remarks>
        private void DropPublishListCandidates()
        {
            int kept = 0;
            for (int ii = 0; ii < m_readyCandidates.Count; ii++)
            {
                ReadyCandidate candidate = m_readyCandidates[ii];
                if (!m_monitoredItems.TryGetValue(
                        candidate.Id,
                        out LinkedListNode<IMonitoredItem>? node) ||
                    !ReferenceEquals(node.Value, candidate.Item))
                {
                    candidate.Item.ReleaseReadySignal();
                    continue;
                }
                if (!ReferenceEquals(node.List, m_itemsToCheck))
                {
                    continue;
                }
                m_readyCandidates[kept++] = candidate;
            }
            m_readyCandidates.RemoveRange(kept, m_readyCandidates.Count - kept);
        }

        /// <summary>
        /// A monitored item that signalled it has something to report.
        /// </summary>
        /// <param name="Item">The item.</param>
        /// <param name="Id">The id of the item, read by the item when it signalled.</param>
        /// <param name="ReadyToReport">Whether the item was ready to report when it
        /// signalled.</param>
        private readonly record struct ReadyCandidate(IMonitoredItem Item, uint Id, bool ReadyToReport);

        /// <summary>
        /// Moves the ready signals received from the monitored items to the candidates.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private void TakeReadyIntake()
        {
            List<ReadyCandidate> taken;
            lock (m_readyIntakeLock)
            {
                taken = m_readyIntake;
                if (taken.Count == 0)
                {
                    return;
                }
                m_readyIntake = m_readyIntakeSpare;
            }

            m_readyCandidates.AddRange(taken);
            taken.Clear();
            m_readyIntakeSpare = taken;
        }

        /// <inheritdoc/>
        void IMonitoredItemReadySink.OnMonitoredItemReady(
            IMonitoredItem monitoredItem,
            uint monitoredItemId,
            bool readyToReport)
        {
            lock (m_readyIntakeLock)
            {
                m_readyIntake.Add(new ReadyCandidate(monitoredItem, monitoredItemId, readyToReport));
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemReadySink.OnMonitoredItemReadinessInvalidated()
        {
            Interlocked.Exchange(ref m_readinessInvalidated, 1);
        }

        /// <summary>
        /// Makes the publish timer check a monitored item at its next expiry, for changes
        /// that the item does not signal itself (created, restored, modified, monitoring
        /// mode or triggering links changed).
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private void MarkReadyCandidate(IMonitoredItem monitoredItem, bool configurationChanged = true)
        {
            if (!monitoredItem.IsReadySignaling)
            {
                return;
            }

            IMonitoredItem signaling = monitoredItem;

            if (signaling.TryAcquireReadySignal())
            {
                m_readyCandidates.Add(new ReadyCandidate(monitoredItem, monitoredItem.Id, false));
            }
            else if (configurationChanged)
            {
                // the candidate that holds the signal may say the item is ready to report
                // from before the change; the next pass checks every candidate.
                m_recheckReadyCandidates = true;
            }
        }

        /// <summary>
        /// Moves a monitored item that was found ready to report from the check list to the
        /// publish list, outside of a candidate that holds its ready signal.
        /// </summary>
        /// <remarks>
        /// The caller holds <c>m_lock</c>. The publish list holds the signal while the item
        /// is in it. When a candidate holds the signal instead, the candidate may say the
        /// item is ready to report although this publish takes the value, so the next pass
        /// checks every candidate.
        /// </remarks>
        private void MoveCheckedToPublishList(LinkedListNode<IMonitoredItem> node)
        {
            m_itemsToCheck.Remove(node);
            m_itemsToPublish.AddLast(node);

            if (node.Value.IsReadySignaling &&
                !node.Value.TryAcquireReadySignal())
            {
                m_recheckReadyCandidates = true;
            }
        }

        /// <summary>
        /// Releases the ready signal of a monitored item that left the publish list and
        /// marks it as a candidate when it still has something pending.
        /// </summary>
        /// <remarks>
        /// The caller holds <c>m_lock</c>. The publish list holds the signal of the items
        /// the publish timer moved to it. The item was just published, so reading it here
        /// is cheap and the candidate says whether it is ready to report.
        /// </remarks>
        private void MarkPendingCandidate(IMonitoredItem monitoredItem)
        {
            if (!monitoredItem.IsReadySignaling)
            {
                return;
            }

            IMonitoredItem signaling = monitoredItem;

            // a value queued after the release signals again; one queued before it is seen
            // by the check.
            signaling.ReleaseReadySignal();
            if (signaling.HasPendingNotifications &&
                signaling.TryAcquireReadySignal())
            {
                m_readyCandidates.Add(new ReadyCandidate(
                    monitoredItem,
                    monitoredItem.Id,
                    IsReadyToReport(monitoredItem)));
            }
        }

        /// <summary>
        /// Drops the candidates of deleted monitored items once they outnumber the live
        /// ones.
        /// </summary>
        /// <remarks>
        /// The caller holds <c>m_lock</c>. A deleted item keeps its candidate entry until
        /// the publish timer looks at it, which a subscription with publishing disabled
        /// never does, so without this a create/delete loop would retain every deleted item.
        /// A live item holds at most one entry (its ready signal), so the lists are compacted
        /// only when they hold more than twice the live items plus a slack; the cost is
        /// amortized over at least as many deletes as entries are walked.
        /// </remarks>
        private void PurgeDeletedReadyCandidates()
        {
            int intake;
            lock (m_readyIntakeLock)
            {
                intake = m_readyIntake.Count;
            }
            if (m_readyCandidates.Count + intake <= (2 * m_signalingItemCount) + kReadyCandidateSlack)
            {
                return;
            }

            TakeReadyIntake();

            int kept = 0;
            for (int ii = 0; ii < m_readyCandidates.Count; ii++)
            {
                ReadyCandidate candidate = m_readyCandidates[ii];
                if (!m_monitoredItems.TryGetValue(
                        candidate.Id,
                        out LinkedListNode<IMonitoredItem>? node) ||
                    !ReferenceEquals(node.Value, candidate.Item))
                {
                    candidate.Item.ReleaseReadySignal();
                    continue;
                }
                m_readyCandidates[kept++] = candidate;
            }
            m_readyCandidates.RemoveRange(kept, m_readyCandidates.Count - kept);
        }

        /// <summary>
        /// The candidate entries of deleted items tolerated before they are purged.
        /// </summary>
        private const int kReadyCandidateSlack = 64;

        /// <summary>
        /// Forgets all candidates when the monitored items are removed together.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private void ClearReadyCandidates()
        {
            lock (m_readyIntakeLock)
            {
                m_readyIntake.Clear();
            }
            m_readyCandidates.Clear();
            m_signalingItemCount = 0;
        }

        /// <summary>
        /// Tracks a monitored item that was added to the subscription.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private void OnMonitoredItemAdded(IMonitoredItem monitoredItem)
        {
            if (MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                binding.BindSubscription(this);
            }
            else
            {
                NodeManagerGeneration? generation = monitoredItem.NodeManager is { } nodeManager
                    ? NodeManagerGenerationRegistry.Of(m_server).GetOrCreate(nodeManager)
                    : null;
                m_foreignItemGenerations ??= new Dictionary<IMonitoredItem, NodeManagerGeneration?>(
                    MonitoredItemReferenceComparer.Instance);
                m_foreignItemGenerations.Add(monitoredItem, generation);
                if (generation is not null)
                {
                    generation.MonitoredItems[monitoredItem] = this;
                }
            }
            if (monitoredItem.IsReadySignaling)
            {
                m_signalingItemCount++;

                // a value queued before the item was attached to the subscription was not
                // signalled to it.
                MarkReadyCandidate(monitoredItem);
            }
        }

        /// <summary>
        /// Removes the subscription's claim without changing the callback needed during manager cleanup.
        /// </summary>
        /// <param name="monitoredItem">The item leaving this subscription.</param>
        private void ReleaseMonitoredItemOwnership(IMonitoredItem monitoredItem)
        {
            if (MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                binding.UnbindSubscription(this);
            }
            else
            {
                if (m_foreignItemGenerations?.TryGetValue(
                    monitoredItem, out NodeManagerGeneration? generation) != true)
                {
                    throw new InvalidOperationException("The monitored item's subscription claim is unavailable.");
                }
                generation?.MonitoredItems.TryRemove(monitoredItem, out _);
                m_foreignItemGenerations.Remove(monitoredItem);
                if (m_foreignItemGenerations.Count == 0)
                {
                    m_foreignItemGenerations = null;
                }
            }
        }

        /// <summary>
        /// Checks all monitored items for data to report; used while the subscription has an
        /// item that does not signal it.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private void ScanAllMonitoredItems()
        {
            // check for monitored items that are ready to publish.
            LinkedListNode<IMonitoredItem>? current = m_itemsToCheck.First;
            bool itemsTriggered = false;

            while (current != null)
            {
                LinkedListNode<IMonitoredItem>? next = current.Next;
                IMonitoredItem monitoredItem = current.Value;

                // check if the item is ready to publish.
                if (IsReadyToReport(monitoredItem))
                {
                    MoveCheckedToPublishList(current);
                }

                // update any triggered items.
                if (TriggerLinkedItems(monitoredItem, promoteTriggeredItems: false))
                {
                    itemsTriggered = true;
                }

                current = next;
            }

            // need to go through the list again if items were triggered.
            if (itemsTriggered)
            {
                current = m_itemsToCheck.First;

                while (current != null)
                {
                    LinkedListNode<IMonitoredItem>? next = current.Next;
                    IMonitoredItem monitoredItem = current.Value;

                    if (IsReadyToReport(monitoredItem))
                    {
                        MoveCheckedToPublishList(current);
                    }

                    current = next;
                }
            }
        }

        /// <summary>
        /// Returns whether a monitored item has notifications to report. A DISABLED item
        /// reports nothing and a SAMPLING item only reports when it was triggered (OPC
        /// 10000-4 §5.12.1.3, §5.13.1.6), so a pending resend (ResendData, a transfer with
        /// initial values) only counts for a REPORTING item. Applied by the pipeline so the
        /// rule holds for every <see cref="IMonitoredItem"/> implementation.
        /// </summary>
        private static bool IsReadyToReport(IMonitoredItem monitoredItem)
        {
            switch (monitoredItem.MonitoringMode)
            {
                case MonitoringMode.Reporting:
                    return monitoredItem.IsResendData || monitoredItem.IsReadyToPublish;
                case MonitoringMode.Sampling:
                    return monitoredItem.IsReadyToPublish;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The ApplicationUri of the client that owns the subscription, also known
        /// while the subscription is abandoned or restored without a session.
        /// </summary>
        internal string? OwnerClientApplicationUri
            => Session?.ClientApplicationUri ?? m_ownerClientApplicationUri;

        /// <summary>
        /// Triggers the items linked to a triggering item that has queued a notification
        /// since its links were last evaluated (OPC 10000-4 §5.13.1.6).
        /// </summary>
        /// <remarks>
        /// The caller holds <c>m_lock</c>. When <paramref name="promoteTriggeredItems"/> is
        /// set, linked items that became ready are moved from the check list to the end of
        /// the publish list so the publish pass in progress reports them.
        /// </remarks>
        /// <returns><c>true</c> when at least one linked item was triggered.</returns>
        private bool TriggerLinkedItems(IMonitoredItem monitoredItem, bool promoteTriggeredItems)
        {
            if (m_itemsToTrigger.Count == 0 ||
                !monitoredItem.IsReadyToTrigger ||
                !m_itemsToTrigger.TryGetValue(
                    monitoredItem.Id,
                    out List<ITriggeredMonitoredItem>? triggeredItems))
            {
                return false;
            }

            bool itemsTriggered = false;
            for (int ii = 0; ii < triggeredItems.Count; ii++)
            {
                if (!triggeredItems[ii].SetTriggered())
                {
                    continue;
                }

                itemsTriggered = true;

                if (promoteTriggeredItems &&
                    m_monitoredItems.TryGetValue(
                        triggeredItems[ii].Id,
                        out LinkedListNode<IMonitoredItem>? triggeredNode) &&
                    ReferenceEquals(triggeredNode.List, m_itemsToCheck))
                {
                    if (IsReadyToReport(triggeredNode.Value))
                    {
                        MoveCheckedToPublishList(triggeredNode);
                    }
                    else
                    {
                        MarkReadyCandidate(triggeredNode.Value, configurationChanged: false);
                    }
                }
            }

            // clear ReadyToTrigger flag after trigger
            monitoredItem.IsReadyToTrigger = false;
            return itemsTriggered;
        }

        /// <inheritdoc/>
        internal bool IsTransferIdentityCompatible(ISession targetSession)
        {
            if (targetSession == null)
            {
                throw new ArgumentNullException(nameof(targetSession));
            }

            ISession? ownerSession = Session;
            UserTokenType ownerTokenType = ownerSession?.IdentityToken.TokenType ?? m_ownerUserTokenType;
            UserTokenType targetTokenType = targetSession.IdentityToken.TokenType;
            if (ownerTokenType == UserTokenType.Anonymous ||
                targetTokenType == UserTokenType.Anonymous)
            {
                return ownerTokenType == UserTokenType.Anonymous &&
                    targetTokenType == UserTokenType.Anonymous &&
                    !string.IsNullOrEmpty(ownerSession?.ClientApplicationUri ?? m_ownerClientApplicationUri) &&
                    string.Equals(
                        ownerSession?.ClientApplicationUri ?? m_ownerClientApplicationUri,
                        targetSession.ClientApplicationUri,
                        StringComparison.Ordinal);
            }

            if (ownerSession != null)
            {
                return ClientUserIdResolver.TryResolveContinuityKey(
                        ownerSession.IdentityToken,
                        ownerSession.Identity,
                        out string? ownerClientUserId) &&
                    ownerClientUserId != null &&
                    ClientUserIdResolver.TryResolveContinuityKey(
                        targetSession.IdentityToken,
                        targetSession.Identity,
                        out string? currentTargetClientUserId) &&
                    currentTargetClientUserId != null &&
                    string.Equals(ownerClientUserId, currentTargetClientUserId, StringComparison.Ordinal);
            }

            return m_ownerClientUserId != null &&
                ClientUserIdResolver.TryResolveContinuityKey(
                    targetSession.IdentityToken,
                    targetSession.Identity,
                    out string? restoredTargetClientUserId) &&
                restoredTargetClientUserId != null &&
                string.Equals(
                    m_ownerClientUserId,
                    restoredTargetClientUserId,
                    StringComparison.Ordinal);
        }

        /// <summary>
        /// Reserves the subscription for transfer while it is still owned by the expected source session.
        /// </summary>
        /// <param name="sourceSession">The session that currently owns the subscription.</param>
        /// <returns><c>true</c> when the transfer reservation was acquired.</returns>
        bool ISubscriptionPublishPipeline.TryBeginTransfer(ISession? sourceSession)
        {
            lock (m_lock)
            {
                if (m_transferInProgress ||
                    m_expirationClaimed ||
                    m_expired ||
                    !ReferenceEquals(Session, sourceSession))
                {
                    return false;
                }

                m_transferInProgress = true;
                return true;
            }
        }

        /// <inheritdoc/>
        bool ISubscriptionPublishPipeline.TryClaimExpiration(ISession? ownerSession)
        {
            lock (m_lock)
            {
                // A transfer reservation and an expiry claim exclude each other: the
                // first one taken under this lock decides whether the subscription is
                // transferred or expires.
                if (m_transferInProgress ||
                    m_expirationClaimed ||
                    m_expired ||
                    !ReferenceEquals(Session, ownerSession))
                {
                    return false;
                }

                m_expirationClaimed = true;
                return true;
            }
        }

        /// <inheritdoc/>
        void ISubscriptionPublishPipeline.ReleaseExpirationClaim()
        {
            lock (m_lock)
            {
                m_expirationClaimed = false;
            }
        }

        /// <inheritdoc/>
        bool ISubscriptionPublishPipeline.IsExpirationClaimed
        {
            get
            {
                lock (m_lock)
                {
                    return m_expirationClaimed;
                }
            }
        }

        /// <summary>
        /// Prepares monitored item state for a session transfer without making the new owner visible yet.
        /// </summary>
        /// <param name="context">The operation context for the destination session.</param>
        /// <param name="sourceSession">The session that currently owns the subscription.</param>
        /// <param name="sendInitialValues">Whether initial values should be sent after transfer commits.</param>
        /// <param name="cancellationToken">The token that aborts transfer preparation.</param>
        /// <returns>A prepared transfer that can be committed or rolled back by the caller.</returns>
        /// <exception cref="ServiceResultException">
        /// The subscription is no longer reserved by the source session.
        /// </exception>
        async ValueTask<PreparedSessionTransfer> ISubscriptionPublishPipeline.PrepareSessionTransferAsync(
            OperationContext context,
            ISession? sourceSession,
            bool sendInitialValues,
            CancellationToken cancellationToken)
        {
            List<IMonitoredItem> monitoredItems;
            lock (m_lock)
            {
                if (!m_transferInProgress ||
                    !ReferenceEquals(Session, sourceSession))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSubscriptionIdInvalid,
                        "Subscription source changed during transfer.");
                }
                monitoredItems = [.. m_monitoredItems.Select(v => v.Value.Value)];
            }

            foreach (IMonitoredItem item in monitoredItems)
            {
                if ((item.MonitoredItemType & MonitoredItemTypeMask.Events) == 0 ||
                    item.EventItem is null ||
                    MonitoredItemBinding.IsDetached(item))
                {
                    continue;
                }
                if (item.NodeManager is not { } owner || item.ManagerHandle is not { } handle)
                {
                    throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
                }
                NodeMetadata? metadata = await owner.GetNodeMetadataAsync(
                    context, handle, BrowseResultMask.All, cancellationToken).ConfigureAwait(false);
                if (metadata == null || !ReferenceEquals(owner, item.NodeManager) ||
                    !ReferenceEquals(handle, item.ManagerHandle))
                {
                    throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
                }
                ServiceResult permission = NodeManagerRequestValidation.ValidateRolePermissions(
                    m_server, context, metadata, PermissionType.ReceiveEvents);
                if (ServiceResult.IsGood(permission))
                {
                    permission = NodeManagerRequestValidation.ValidateAccessRestrictions(
                        context, metadata, PermissionType.ReceiveEvents);
                }
                if (ServiceResult.IsBad(permission))
                {
                    throw new ServiceResultException(permission);
                }
            }

            var errors = new List<ServiceResult>(monitoredItems.Count);
            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                errors.Add(null!);
            }

            IMonitoredItemTransferTransaction? monitoredItemTransaction = null;
            if (m_server.TryGetNodeManager() is IMonitoredItemTransferCoordinator coordinator)
            {
                monitoredItemTransaction = await coordinator.PrepareMonitoredItemsTransferAsync(
                    context,
                    sendInitialValues,
                    monitoredItems,
                    errors,
                    new MonitoredItemTransferOptions
                    {
                        DeferInitialValues = sendInitialValues
                    },
                    cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var fallbackTransaction = new ResendStateTransferTransaction(
                    monitoredItems);
                try
                {
                    // The non-coordinator contract has no commit callback.
                    // Keep legacy eager resend semantics instead of
                    // requesting deferral that cannot be committed here.
                    await m_server.NodeManager.TransferMonitoredItemsAsync(
                        context,
                        sendInitialValues,
                        monitoredItems,
                        errors,
                        new MonitoredItemTransferOptions(),
                        cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    fallbackTransaction.Rollback();
                    throw;
                }
                monitoredItemTransaction = fallbackTransaction;
            }

            int badTransfers = 0;
            for (int ii = 0; ii < errors.Count; ii++)
            {
                if (ServiceResult.IsBad(errors[ii]))
                {
                    badTransfers++;
                }
            }
            if (badTransfers > 0)
            {
                m_logger.FailedToTransferCountMonitoredItems(badTransfers, Id, SessionId);
            }

            return new PreparedSessionTransfer(
                this,
                sourceSession,
                context.Session,
                monitoredItemTransaction);
        }

        /// <summary>
        /// Releases the transfer reservation after the destination session is already the owner.
        /// </summary>
        /// <param name="destinationSession">The session that must currently own the subscription.</param>
        /// <exception cref="ServiceResultException">Ownership changed before transfer completion.</exception>
        void ISubscriptionPublishPipeline.CompleteTransfer(ISession destinationSession)
        {
            lock (m_lock)
            {
                if (!m_transferInProgress ||
                    !ReferenceEquals(Session, destinationSession))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSubscriptionIdInvalid,
                        "Subscription ownership changed while completing transfer.");
                }
                m_transferInProgress = false;
            }
        }

        /// <summary>
        /// Releases a transfer reservation without changing ownership when preparation cannot continue.
        /// </summary>
        /// <param name="sourceSession">The source session that still owns the subscription.</param>
        void ISubscriptionPublishPipeline.AbortTransfer(ISession? sourceSession)
        {
            lock (m_lock)
            {
                if (m_transferInProgress &&
                    ReferenceEquals(Session, sourceSession))
                {
                    m_transferInProgress = false;
                }
            }
        }

        /// <summary>
        /// Represents a prepared subscription transfer whose ownership and monitored item effects can
        /// still be committed or rolled back.
        /// </summary>
        internal sealed class PreparedSessionTransfer
        {
            /// <summary>
            /// Initializes a prepared transfer with the monitored item transaction to commit.
            /// </summary>
            /// <param name="subscription">The subscription being transferred.</param>
            /// <param name="sourceSession">The session that owned the subscription when preparation started.</param>
            /// <param name="destinationSession">The session that will own the subscription after commit.</param>
            /// <param name="monitoredItemTransaction">The prepared monitored item transfer, if one was needed.</param>
            public PreparedSessionTransfer(
                Subscription subscription,
                ISession? sourceSession,
                ISession destinationSession,
                IMonitoredItemTransferTransaction? monitoredItemTransaction)
            {
                m_subscription = subscription;
                m_sourceSession = sourceSession;
                m_destinationSession = destinationSession;
                m_monitoredItemTransaction = monitoredItemTransaction;
            }

            /// <summary>
            /// Moves subscription ownership and diagnostics to the destination session.
            /// </summary>
            /// <exception cref="ServiceResultException">
            /// The subscription is no longer owned by the source session.
            /// </exception>
            public void CommitOwnership()
            {
                lock (m_subscription.m_lock)
                {
                    if (!m_subscription.m_transferInProgress ||
                        !ReferenceEquals(m_subscription.Session, m_sourceSession))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadSubscriptionIdInvalid,
                            "Subscription ownership changed during transfer.");
                    }
                    m_subscription.ExecuteNotificationOperation(() =>
                    {
                        m_subscription.Session = m_destinationSession;
                        m_subscription.EndValuePublications(StatusCodes.BadInvalidState);
                    });
                }

                if (m_subscription.m_server.TryGetDiagnostics() is ServerDiagnosticsService serverDiagnostics)
                {
                    serverDiagnostics.RelinkSubscriptionDiagnostics(
                        m_subscription.m_diagnosticsId,
                        m_sourceSession?.Id ?? default,
                        m_destinationSession.Id);
                }

                m_subscription.UpdateDiagnostics(
                    diagnostics => diagnostics.SessionId = m_destinationSession.Id);
            }

            /// <summary>
            /// Makes the prepared monitored item transfer effects visible after ownership commits.
            /// </summary>
            public void CommitMonitoredItemEffects()
            {
                m_monitoredItemTransaction?.Commit();
            }

            /// <summary>
            /// Restores source ownership when a later transfer step fails.
            /// </summary>
            /// <param name="cancellationToken">The unused cancellation token.</param>
            /// <returns>A task that completes when rollback has finished.</returns>
            /// <exception cref="AggregateException">One or more rollback steps failed.</exception>
            /// <exception cref="ServiceResultException"></exception>
            public ValueTask RollbackAsync(CancellationToken cancellationToken)
            {
                _ = cancellationToken;
                var rollbackErrors = new List<Exception>();
                try
                {
                    lock (m_subscription.m_lock)
                    {
                        if (ReferenceEquals(m_subscription.Session, m_destinationSession))
                        {
                            m_subscription.Session = m_sourceSession!;
                        }
                        else if (!ReferenceEquals(m_subscription.Session, m_sourceSession))
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadSubscriptionIdInvalid,
                                "Subscription ownership changed while rolling back transfer.");
                        }
                    }

                    if (m_subscription.m_server.TryGetDiagnostics() is ServerDiagnosticsService serverDiagnostics)
                    {
                        serverDiagnostics.RelinkSubscriptionDiagnostics(
                            m_subscription.m_diagnosticsId,
                            m_destinationSession.Id,
                            m_sourceSession?.Id ?? default);
                    }

                    m_subscription.UpdateDiagnostics(
                        diagnostics => diagnostics.SessionId = m_sourceSession?.Id ?? default);
                }
                catch (Exception error)
                {
                    rollbackErrors.Add(error);
                }

                if (rollbackErrors.Count > 0)
                {
                    throw new AggregateException(
                        "The subscription transfer could not be fully rolled back.",
                        rollbackErrors);
                }

                return default;
            }

            /// <summary>
            /// Completes the prepared transfer after all transfer steps have succeeded.
            /// </summary>
            public void Complete()
            {
            }

            private readonly Subscription m_subscription;
            private readonly ISession? m_sourceSession;
            private readonly ISession m_destinationSession;
            private readonly IMonitoredItemTransferTransaction? m_monitoredItemTransaction;
        }

        private sealed class ResendStateTransferTransaction :
            IMonitoredItemTransferTransaction
        {
            /// <summary>
            /// Captures resend-data state so the legacy transfer path can be rolled back.
            /// </summary>
            /// <param name="monitoredItems">The monitored items whose resend state is captured.</param>
            public ResendStateTransferTransaction(IList<IMonitoredItem> monitoredItems)
            {
                m_monitoredItems = monitoredItems;
                m_resendStates = new bool[monitoredItems.Count];
                for (int ii = 0; ii < monitoredItems.Count; ii++)
                {
                    m_resendStates[ii] = monitoredItems[ii]?.IsResendData ?? false;
                }
            }

            /// <summary>
            /// Completes the legacy transfer transaction; no deferred work is required.
            /// </summary>
            public void Commit()
            {
            }

            /// <summary>
            /// Restores each monitored item's resend-data trigger to the captured value.
            /// </summary>
            public void Rollback()
            {
                if (Interlocked.Exchange(ref m_rolledBack, 1) != 0)
                {
                    return;
                }

                for (int ii = 0; ii < m_monitoredItems.Count; ii++)
                {
                    if (MonitoredItemBinding.TryGet(m_monitoredItems[ii], out IMonitoredItemGenerationBinding? transferState))
                    {
                        transferState.RestoreResendDataTrigger(m_resendStates[ii]);
                    }
                }
            }

            private readonly IList<IMonitoredItem> m_monitoredItems;
            private readonly bool[] m_resendStates;
            private int m_rolledBack;
        }

        /// <summary>
        /// Restores ownership if a transfer failed after assigning its destination.
        /// </summary>
        bool ISubscriptionPublishPipeline.TryRestoreSessionAfterFailedTransfer(
            ISession destinationSession,
            ISession? sourceSession)
        {
            lock (m_lock)
            {
                if (ReferenceEquals(Session, sourceSession))
                {
                    return true;
                }
                if (!ReferenceEquals(Session, destinationSession))
                {
                    return false;
                }
                Session = sourceSession!;

                // Roll the recorded owner identity back with the owner, so a failed transfer
                // cannot leave the destination's identity attached to the source session.
                if (sourceSession != null)
                {
                    UpdateOwnerIdentity(sourceSession);
                }
            }

            lock (m_diagnosticsLock)
            {
                Diagnostics.SessionId = sourceSession?.Id ?? default;
                MarkDiagnosticsDirty();
            }
            return true;
        }

        /// <summary>
        /// Initiates resending of all data monitored items in a Subscription
        /// </summary>
        internal void ResendData(OperationContext context)
        {
            ThrowIfDeleted();

            // check session.
            VerifySession(context);
            lock (m_lock)
            {
                foreach (IMonitoredItem monitoredItem in m_monitoredItems.Select(v => v.Value.Value)
                    .ToList())
                {
                    monitoredItem.SetupResendDataTrigger();
                }
            }
        }

        /// <inheritdoc/>
        bool ISubscriptionPublishPipeline.SessionClosed(ISession closingSession)
        {
            lock (m_lock)
            {
                if (!ReferenceEquals(Session, closingSession))
                {
                    return false;
                }

                ExecuteNotificationOperation(() =>
                {
                    m_savedOwnerIdentity = closingSession.EffectiveIdentity;
                    UpdateOwnerIdentity(closingSession);
                    if (!m_diagnosticsId.IsNull &&
                        m_server.TryGetDiagnostics() is ServerDiagnosticsService serverDiagnostics)
                    {
                        serverDiagnostics.RelinkSubscriptionDiagnostics(
                            m_diagnosticsId,
                            closingSession.Id,
                            default);
                    }
                    Session = null!;
                    EndValuePublications();
                });
            }

            lock (m_diagnosticsLock)
            {
                Diagnostics.SessionId = default;
                MarkDiagnosticsDirty();
            }
            return true;
        }

        /// <summary>
        /// Resets the keepalive counter.
        /// </summary>
        private void ResetKeepaliveCount()
        {
            m_keepAliveCounter = 0;

            lock (m_diagnosticsLock)
            {
                Diagnostics.CurrentKeepAliveCount = 0;
                MarkDiagnosticsDirty();
            }
        }

        /// <summary>
        /// Resets the lifetime count.
        /// </summary>
        private void ResetLifetimeCount()
        {
            m_lifetimeCounter = 0;

            lock (m_diagnosticsLock)
            {
                Diagnostics.CurrentLifetimeCount = 0;
                MarkDiagnosticsDirty();
            }
        }

        private void UpdateOwnerIdentity(ISession session)
        {
            m_ownerUserTokenType = session.IdentityToken.TokenType;
            ClientUserIdResolver.TryResolveContinuityKey(
                session.IdentityToken,
                session.Identity,
                out m_ownerClientUserId);
            m_ownerClientApplicationUri = session.ClientApplicationUri;
        }

        /// <summary>
        /// Retires cached messages and only the monitored-item queues that still belong to the previous epoch.
        /// A new identity's events may already have arrived before its first Publish.
        /// </summary>
        private void EnsureNotificationAuthorization()
        {
            ISession? session = Session;
            if (session == null)
            {
                return;
            }

            NotificationAuthorization? authorization = NotificationAuthorization.Capture(session);
            bool sameSession = ReferenceEquals(m_notificationSession, session);
            bool sameAuthorization = ReferenceEquals(m_notificationAuthorization, authorization) ||
                (m_notificationAuthorization != null &&
                    authorization != null &&
                    m_notificationAuthorization.IsEquivalentTo(authorization, sameSession));
            if (m_notificationSession != null && !sameAuthorization)
            {
                m_messageQueue.InvalidateAuthorization();
                foreach (LinkedListNode<IMonitoredItem> item in m_monitoredItems.Values)
                {
                    MonitoredItemBinding.Find(item.Value)?.EnsureNotificationAuthorization();
                }
                lock (m_diagnosticsLock)
                {
                    Diagnostics.UnacknowledgedMessageCount = 0;
                    MarkDiagnosticsDirty();
                }
            }
            m_notificationSession = session;
            m_notificationAuthorization = authorization;
        }

        /// <summary>
        /// Uses the owning Session's identity boundary after entering the subscription, never the reverse.
        /// </summary>
        /// <typeparam name="T">The operation's result type.</typeparam>
        private T ExecuteNotificationOperation<T>(Func<T> operation)
        {
            return Opc.Ua.Server.Session.Resolve(Session) is { } session
                ? session.ExecuteNotificationOperation(() =>
                {
                    EnsureNotificationAuthorization();
                    return operation();
                })
                : ExecuteWithoutSessionBoundary(operation);
        }

        /// <summary>
        /// Completes an ownership transition in the source owner's notification epoch.
        /// </summary>
        private void ExecuteNotificationOperation(Action operation)
        {
            ExecuteNotificationOperation(() =>
            {
                operation();
                return true;
            });
        }

        /// <summary>
        /// Runs an operation of a subscription without an owning session, checking its authorization first.
        /// The check fails closed for an <see cref="ISession"/> that no <see cref="SessionManager"/> created.
        /// </summary>
        /// <typeparam name="T">The operation's result type.</typeparam>
        private T ExecuteWithoutSessionBoundary<T>(Func<T> operation)
        {
            EnsureNotificationAuthorization();
            return operation();
        }

        /// <summary>
        /// Rejects a Publish request admitted under an identity that has since been replaced.
        /// </summary>
        private void VerifyNotificationAuthorization(OperationContext context)
        {
            if (!NotificationAuthorization.IsCurrent(Session, context.NotificationAuthorization))
            {
                throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
            }
        }

        /// <summary>
        /// Update the monitoring queue overflow count.
        /// </summary>
        void ISubscriptionPublishPipeline.QueueOverflowHandler()
        {
            lock (m_diagnosticsLock)
            {
                Diagnostics.MonitoringQueueOverflowCount++;
                MarkDiagnosticsDirty();
            }
        }

        /// <summary>
        /// Update the event queue overflow count when a monitored item reports an
        /// EventQueueOverflowEventType event (OPC 10000-5 §12.15).
        /// </summary>
        void ISubscriptionPublishPipeline.EventQueueOverflowHandler()
        {
            lock (m_diagnosticsLock)
            {
                Diagnostics.EventQueueOverflowCount++;
                MarkDiagnosticsDirty();
            }
        }

        /// <summary>
        /// Removes a message from the message queue.
        /// </summary>
        ServiceResult? ISubscriptionPublishPipeline.Acknowledge(OperationContext context, uint sequenceNumber)
        {
            ThrowIfDeleted();

            lock (m_lock)
            {
                return ExecuteNotificationOperation(() => AcknowledgeCore(context, sequenceNumber));
            }
        }

        /// <summary>
        /// Acknowledges a retained message without crossing an identity commit.
        /// </summary>
        private ServiceResult? AcknowledgeCore(OperationContext context, uint sequenceNumber)
        {
            VerifySession(context);
            ResetLifetimeCount();

            if (m_messageQueue.TryAcknowledge(sequenceNumber))
            {
                return null;
            }

            if (sequenceNumber == 0)
            {
                return StatusCodes.BadSequenceNumberInvalid;
            }

            return StatusCodes.BadSequenceNumberUnknown;
        }

        /// <summary>
        /// Returns all available notifications.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        NotificationMessage? ISubscriptionPublishPipeline.Publish(
            OperationContext context,
            out ArrayOf<uint> availableSequenceNumbers,
            out bool moreNotifications)
        {
            // without a lease the message is never recycled.
            return ((ISubscriptionPublishPipeline)this).Publish(
                context,
                out availableSequenceNumbers,
                out moreNotifications,
                out _);
        }

        /// <inheritdoc/>
        NotificationMessage? ISubscriptionPublishPipeline.Publish(
            OperationContext context,
            out ArrayOf<uint> availableSequenceNumbers,
            out bool moreNotifications,
            out NotificationMessageLease? lease)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            NotificationMessage? message = null;

            lock (m_lock)
            {
                moreNotifications = false;
                availableSequenceNumbers = default;
                lease = null;

                // check if expired.
                if (m_expired)
                {
                    return null;
                }

                try
                {
                    // update diagnostics.
                    lock (m_diagnosticsLock)
                    {
                        Diagnostics.PublishRequestCount++;
                        MarkDiagnosticsDirty();
                    }

                    (message, availableSequenceNumbers, moreNotifications, lease) = ExecuteNotificationOperation(() =>
                    {
                        NotificationMessage? result = InnerPublish(
                            context,
                            out ArrayOf<uint> available,
                            out bool more,
                            out NotificationMessageLease? messageLease);
                        if (!NotificationAuthorization.IsCurrent(Session, context.NotificationAuthorization))
                        {
                            messageLease?.Release();
                            EnsureNotificationAuthorization();
                            throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
                        }
                        return (result, available, more, messageLease);
                    });

                    lock (m_diagnosticsLock)
                    {
                        Diagnostics.UnacknowledgedMessageCount = (uint)availableSequenceNumbers.Count;
                        MarkDiagnosticsDirty();
                    }
                }
                finally
                {
                    // clear counters on success.
                    if (message != null)
                    {
                        // TraceState(LogLevel.Trace, TraceStateId.Items, Utils.Format("PUBLISH #{0}", message.SequenceNumber));
                        ResetKeepaliveCount();
                        m_waitingForPublish = moreNotifications;
                        m_isLate = false;
                        ResetLifetimeCount();
                    }
                }
            }

            return message;
        }

        /// <summary>
        /// Publishes a timeout status message.
        /// </summary>
        NotificationMessage ISubscriptionPublishPipeline.PublishTimeout()
        {
            NotificationMessage? message;
            lock (m_lock)
            {
                m_expired = true;
                EndValuePublications();

                message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
                message.SequenceNumber = m_messageQueue.AssignSequenceNumber();
                message.PublishTime = DateTimeUtc.Now;

                lock (m_diagnosticsLock)
                {
                    Diagnostics.NextSequenceNumber = m_messageQueue.NextSequenceNumber;
                    MarkDiagnosticsDirty();
                }

                var notification = (StatusChangeNotification)StatusChangeNotificationActivator.Instance.CreateInstance();
                notification.Status = StatusCodes.BadTimeout;
                message.NotificationData = message.NotificationData.AddItem(
                    new ExtensionObject(notification));
            }

            return message;
        }

        /// <summary>
        /// Publishes a SubscriptionTransferred status message.
        /// </summary>
        NotificationMessage ISubscriptionPublishPipeline.SubscriptionTransferred()
        {
            NotificationMessage? message;
            lock (m_lock)
            {
                message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
                message.SequenceNumber = m_messageQueue.AssignSequenceNumber();
                message.PublishTime = DateTimeUtc.Now;

                lock (m_diagnosticsLock)
                {
                    Diagnostics.NextSequenceNumber = m_messageQueue.NextSequenceNumber;
                    MarkDiagnosticsDirty();
                }

                var notification = (StatusChangeNotification)StatusChangeNotificationActivator.Instance.CreateInstance();
                notification.Status = StatusCodes.GoodSubscriptionTransferred;
                message.NotificationData =
                    message.NotificationData.AddItem(new ExtensionObject(notification));
            }

            return message;
        }

        /// <summary>
        /// Returns all available notifications.
        /// </summary>
        private NotificationMessage? InnerPublish(
            OperationContext context,
            out ArrayOf<uint> availableSequenceNumbers,
            out bool moreNotifications,
            out NotificationMessageLease? lease)
        {
            lease = null;

            // check session.
            VerifySession(context);
            VerifyNotificationAuthorization(context);

            // TraceState(LogLevel.Trace, TraceStateId.Items, "PUBLISH");

            // check if a keep alive should be sent if there is no data.
            bool keepAliveIfNoData = m_keepAliveCounter >= m_maxKeepAliveCount;

            // The publish timer only moves ready monitored items to the publish list while a
            // Session owns the subscription. Values queued while it was abandoned (durable
            // subscriptions, TransferSubscriptions) are still in the check list when the first
            // Publish after the transfer arrives with the keep-alive already due. A keep-alive
            // is only sent when no notifications are available (OPC 10000-4 §5.14.1.1).
            if (keepAliveIfNoData && m_publishingEnabled && m_itemsToPublish.Count == 0)
            {
                PromoteReadyMonitoredItems();
            }

            List<uint> availableSequenceNumberList = [];

            moreNotifications = false;

            // OPC 10000-4 §5.14.1.2: while PublishingEnabled is FALSE a Publish request only
            // yields a keep-alive. Messages already built for a previous Publish stay queued
            // until publishing is enabled again.
            NotificationMessage? queuedMessage = m_publishingEnabled
                ? m_messageQueue.TryDequeueQueued(
                    availableSequenceNumberList,
                    m_itemsToPublish.Count > 0,
                    out moreNotifications,
                    out lease)
                : null;
            if (queuedMessage != null)
            {
                m_waitingForPublish = moreNotifications;

                // TraceState(LogLevel.Trace, TraceStateId.Items, "PUBLISH QUEUED MESSAGE");
                availableSequenceNumbers = availableSequenceNumberList;
                return queuedMessage;
            }

            // the collections are reused by every Publish of the subscription (under m_lock);
            // the constructed messages copy what they keep.
            List<NotificationMessage> messages = m_publishMessages;
            List<RentedNotificationArrays> rentedItemArrays = m_publishRentedItemArrays;
            messages.Clear();
            rentedItemArrays.Clear();

            if (m_publishingEnabled)
            {
                DateTime start1 = DateTime.UtcNow;

                // collect notifications to publish.
                Queue<QueuedEvent> events = m_publishEvents;
                Queue<MonitoredItemNotification> datachanges = m_publishDataChanges;
                Queue<DiagnosticInfo> datachangeDiagnostics = m_publishDataChangeDiagnostics;
                events.Clear();
                AdvanceDataChangeOrdinal(null, datachanges.Count);
                datachanges.Clear();
                datachangeDiagnostics.Clear();

                // check for monitored items that are ready to publish.
                LinkedListNode<IMonitoredItem>? current = m_itemsToPublish.First;

                uint messageBudget = Math.Max(1u, m_messageQueue.MaxMessageCount);
                long responseBytes = context.Execution.ResponseBytesRemaining;
                Queue<bool>? inlineValues = null;
                uint maxNotificationsPerMonitoredItem =
                    m_maxNotificationsPerPublish == 0
                        ? uint.MaxValue
                        : (uint)Math.Min(uint.MaxValue, (ulong)m_maxNotificationsPerPublish * 3);

                while (current != null && messages.Count < messageBudget)
                {
                    IMonitoredItem monitoredItem = current.Value;

                    // A triggering item that is still draining a backlog stays in the publish
                    // list and is never re-evaluated by the publish timer. Trigger its links
                    // before its queue is drained, which clears its trigger flag, so every
                    // notification it reports triggers the linked items (OPC 10000-4
                    // §5.13.1.6). Linked items that became ready are appended to this pass.
                    TriggerLinkedItems(monitoredItem, promoteTriggeredItems: true);

                    LinkedListNode<IMonitoredItem>? next = current.Next;

                    // An item that left REPORTING after it was queued for publishing must
                    // not report: a DISABLED item never, a SAMPLING item only when
                    // triggered, and a pending resend does not count for either.
                    MonitoringMode monitoringMode = monitoredItem.MonitoringMode;
                    if (monitoringMode == MonitoringMode.Disabled ||
                        (monitoringMode == MonitoringMode.Sampling && !monitoredItem.IsReadyToPublish))
                    {
                        m_itemsToPublish.Remove(current);
                        m_itemsToCheck.AddLast(current);
                        MarkPendingCandidate(monitoredItem);
                        current = next;
                        continue;
                    }

                    bool hasMoreValuesToPublish;
                    uint notificationLimit = maxNotificationsPerMonitoredItem;
                    if (m_maxNotificationsPerPublish > 0)
                    {
                        // Reserve room for every value before taking it out of its monitored-item queue.
                        ulong remaining = (((ulong)messageBudget - (uint)messages.Count) * m_maxNotificationsPerPublish) -
                            (ulong)events.Count -
                            (ulong)datachanges.Count;
                        notificationLimit = (uint)Math.Min(notificationLimit, remaining);
                    }

                    // the item fills the queues for its kind.
                    int previousDataChangeCount = datachanges.Count;
                    hasMoreValuesToPublish = monitoredItem.Publish(
                        context,
                        datachanges,
                        datachangeDiagnostics,
                        events,
                        notificationLimit,
                        m_logger);
                    if (responseBytes >= 0 && datachanges.Count > previousDataChangeCount)
                    {
                        bool optional = monitoredItem is MonitoredItem
                        {
                            AttributeId: Attributes.Value,
                            ManagerHandle.Node: BaseVariableState { OmitValueOnResponseOverflow: true }
                        };
                        if (optional && inlineValues is null)
                        {
                            inlineValues = new Queue<bool>(datachanges.Count);
                            for (int i = 0; i < previousDataChangeCount; i++)
                            {
                                inlineValues.Enqueue(false);
                            }
                        }
                        if (inlineValues is not null)
                        {
                            for (int i = previousDataChangeCount; i < datachanges.Count; i++)
                            {
                                inlineValues.Enqueue(optional);
                            }
                        }
                    }

                    // if item has more values to publish leave it at the front of the list
                    // to execute publish in next cycle, no checking needed
                    // if no more values to publish are left add it to m_itemsToCheck
                    // to check status on next publish cylce
                    if (!hasMoreValuesToPublish)
                    {
                        m_itemsToPublish.Remove(current);
                        m_itemsToCheck.AddLast(current);

                        // a value queued while the item was in the publish list was not
                        // looked at by the publish timer.
                        MarkPendingCandidate(monitoredItem);
                    }

                    while (m_maxNotificationsPerPublish > 0 &&
                        events.Count + datachanges.Count >= m_maxNotificationsPerPublish &&
                        messages.Count < messageBudget)
                    {
                        // construct message.
                        int eventCount = events.Count;
                        int dataChangeCount = datachanges.Count;

                        NotificationMessage message = ConstructMessage(
                            events,
                            datachanges,
                            datachangeDiagnostics,
                            inlineValues,
                            NotificationBudget(),
                            out int notificationCount,
                            out RentedNotificationArrays rentedItems);

                        // add to list of messages to send.
                        messages.Add(message);
                        rentedItemArrays.Add(rentedItems);

                        lock (m_diagnosticsLock)
                        {
                            Diagnostics.DataChangeNotificationsCount += (uint)(dataChangeCount -
                                datachanges.Count);
                            Diagnostics.EventNotificationsCount += (uint)(eventCount -
                                events.Count);
                            Diagnostics.NotificationsCount += (uint)notificationCount;
                            MarkDiagnosticsDirty();
                        }
                    }

                    current = next;
                }

                // publish the remaining notifications.
                while (events.Count + datachanges.Count > 0)
                {
                    // construct message.
                    int eventCount = events.Count;
                    int dataChangeCount = datachanges.Count;

                    NotificationMessage message = ConstructMessage(
                        events,
                        datachanges,
                        datachangeDiagnostics,
                        inlineValues,
                        NotificationBudget(),
                        out int notificationCount,
                        out RentedNotificationArrays rentedItems);

                    // add to list of messages to send.
                    messages.Add(message);
                    rentedItemArrays.Add(rentedItems);

                    lock (m_diagnosticsLock)
                    {
                        Diagnostics.DataChangeNotificationsCount += (uint)(dataChangeCount -
                            datachanges.Count);
                        Diagnostics.EventNotificationsCount += (uint)(eventCount - events.Count);
                        Diagnostics.NotificationsCount += (uint)notificationCount;
                        MarkDiagnosticsDirty();
                    }
                }

                // check for missing notifications.
                if (!keepAliveIfNoData && messages.Count == 0)
                {
                    m_logger.OopsMonitoredItemsQueuedButNoNotificationsAvailable(SessionId, Id);

                    m_waitingForPublish = false;

                    availableSequenceNumbers = availableSequenceNumberList;
                    return null;
                }

                DateTime end1 = DateTime.UtcNow;

                double delta1 = ((double)(end1.Ticks - start1.Ticks)) /
                    TimeSpan.TicksPerMillisecond;

                if (delta1 > 200)
                {
                    TraceState(
                        LogLevel.Trace,
                        TraceStateId.Publish,
                        Utils.Format("PUBLISHING DELAY ({0}ms)", delta1));
                }

                long NotificationBudget()
                {
                    if (responseBytes < 0)
                    {
                        return -1;
                    }
                    // This message and any earlier messages can be advertised, up to queue capacity.
                    long availableNumbers = Math.Min(messageBudget, (long)m_messageQueue.SentCount + messages.Count + 1);
                    return Math.Max(0, responseBytes - (4 * availableNumbers));
                }
            }

            if (messages.Count == 0)
            {
                // create a keep alive message.
                var message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
                message.PublishTime = DateTimeUtc.Now;

                // Messages held back while publishing is disabled are sent next, so the
                // keep-alive carries the first of them as the next sequence number and
                // only advertises the messages already sent for republish.
                message.SequenceNumber = m_messageQueue.KeepAliveSequenceNumber;
                m_messageQueue.FillAvailableSequenceNumbers(availableSequenceNumberList);

                // the keep-alive is not retained: the response is its only owner.
                lease = new NotificationMessageLease(message);

                // TraceState(LogLevel.Trace, TraceStateId.Items, "PUBLISH KEEPALIVE");
                availableSequenceNumbers = availableSequenceNumberList;
                return message;
            }

            NotificationMessage newMessage = m_messageQueue.Enqueue(
                messages,
                availableSequenceNumberList,
                out moreNotifications,
                out uint discardedMessageCount,
                out NotificationMessageLease newLease,
                rentedItemArrays);
            lease = newLease;
            messages.Clear();
            rentedItemArrays.Clear();
            moreNotifications |= m_itemsToPublish.Count > 0;

            if (discardedMessageCount > 0)
            {
                // Messages dropped unsent on overflow or evicted from the retransmission queue
                // were discarded before the client acknowledged them (Part 5
                // SubscriptionDiagnosticsDataType). The UnacknowledgedMessageCount is recomputed
                // from the queue by Publish.
                lock (m_diagnosticsLock)
                {
                    Diagnostics.DiscardedMessageCount += discardedMessageCount;
                    MarkDiagnosticsDirty();
                }
            }

            m_waitingForPublish = moreNotifications;

            // TraceState(LogLevel.Trace, TraceStateId.Items, "PUBLISH NEW MESSAGE");
            availableSequenceNumbers = availableSequenceNumberList;
            return newMessage;
        }

        private ValueTask LoadRetransmissionStateAsync(CancellationToken cancellationToken)
        {
            return m_messageQueue.LoadRetransmissionStateAsync(cancellationToken);
        }

        /// <summary>
        /// Returns the available sequence numbers for retransmission
        /// For example used in Transfer Subscription
        /// </summary>
        ArrayOf<uint> ISubscriptionPublishPipeline.AvailableSequenceNumbersForRetransmission()
        {
            lock (m_lock)
            {
                return ExecuteNotificationOperation(m_messageQueue.AvailableSequenceNumbersForRetransmission);
            }
        }

        /// <summary>
        /// Construct a message from the queues.
        /// </summary>
        private NotificationMessage ConstructMessage(
            Queue<QueuedEvent> events,
            Queue<MonitoredItemNotification> datachanges,
            Queue<DiagnosticInfo> datachangeDiagnostics,
            Queue<bool>? inlineValues,
            long notificationBudget,
            out int notificationCount,
            out RentedNotificationArrays rented)
        {
            notificationCount = 0;
            EventNotificationBuffer? rentedEvents = null;
            DataChangeNotificationBuffer? rentedItems = null;
            List<int>? inlineIndices = null;

            var message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
            message.SequenceNumber = m_messageQueue.AssignSequenceNumber();
            message.PublishTime = DateTimeUtc.Now;

            lock (m_diagnosticsLock)
            {
                Diagnostics.NextSequenceNumber = m_messageQueue.NextSequenceNumber;
                MarkDiagnosticsDirty();
            }

            uint notificationLimit = m_maxNotificationsPerPublish == 0
                ? uint.MaxValue
                : m_maxNotificationsPerPublish;

            // the counts are known up front, so every list is allocated once at its final size.
            int eventCount = (int)Math.Min((uint)events.Count, notificationLimit);
            int dataChangeCount = (int)Math.Min((uint)datachanges.Count, notificationLimit - (uint)eventCount);
            var notificationData = new ExtensionObject[(eventCount > 0 ? 1 : 0) + (dataChangeCount > 0 ? 1 : 0)];
            int dataIndex = 0;

            // add events.
            if (eventCount > 0)
            {
                // the buffer is pooled and returned with the payload of the message like the
                // data change array. The admission stamps stay referenced by the message until
                // its last owner releases it, so the occurrences it reports keep their EventIds.
                // A dedicated pool, because every retained message holds one until it is
                // acknowledged, which is more than ArrayPool.Shared keeps.
                rentedEvents = EventNotificationBuffer.Rent(eventCount);
                EventFieldList[] eventList = rentedEvents.Events;
                object?[] stamps = rentedEvents.Stamps;
                EventManager? eventManager = m_server.EventManager;
                for (int ii = 0; ii < eventCount; ii++)
                {
                    QueuedEvent queued = events.Dequeue();
                    eventManager?.AdmitEventFields(queued);
                    eventList[ii] = queued.Fields;
                    stamps[ii] = queued.AdmissionStamp;
                }
                notificationCount += eventCount;
                notificationData[dataIndex++] = new ExtensionObject(new EventNotificationList
                {
                    Events = new ArrayOf<EventFieldList>(eventList.AsMemory(0, eventCount))
                });
            }

            // add datachanges (space permitting).
            if (dataChangeCount > 0)
            {
                // the array is pooled and returned with the payload of the message
                // (NotificationMessageLease); the message sees an exact-length slice. A
                // dedicated pool, because every retained message holds one until it is
                // acknowledged, which is more than ArrayPool.Shared keeps.
                rentedItems = DataChangeNotificationBuffer.Rent(dataChangeCount);
                MonitoredItemNotification[] dataChangeList = rentedItems.Items;

                // the diagnostics list is only sent when one of the notifications has one,
                // which is rare, so it is only allocated then.
                DiagnosticInfo[]? diagnosticInfos = null;
                for (int ii = 0; ii < dataChangeCount; ii++)
                {
                    dataChangeList[ii] = datachanges.Dequeue();
                    if (inlineValues?.Dequeue() == true &&
                        StatusCode.IsGood(dataChangeList[ii].Value.StatusCode) &&
                        !dataChangeList[ii].Value.WrappedValue.IsNull)
                    {
                        (inlineIndices ??= []).Add(ii);
                    }

                    DiagnosticInfo diagnosticInfo = datachangeDiagnostics.Dequeue();
                    if (diagnosticInfo != null)
                    {
                        diagnosticInfos ??= new DiagnosticInfo[dataChangeCount];
                        diagnosticInfos[ii] = diagnosticInfo;
                    }
                }
                notificationCount += dataChangeCount;
                AdvanceDataChangeOrdinal(message, dataChangeCount);

                var notification = (DataChangeNotification)DataChangeNotificationActivator.Instance.CreateInstance();
                notification.MonitoredItems = new ArrayOf<MonitoredItemNotification>(
                    dataChangeList.AsMemory(0, dataChangeCount));
                notification.DiagnosticInfos = diagnosticInfos.ToArrayOf();
                notificationData[dataIndex] = new ExtensionObject(notification);
            }

            message.NotificationData = notificationData;
            if (inlineIndices is not null && rentedItems is not null && !FitsNotification(message, notificationBudget))
            {
                OmitInlineNotifications(message, rentedItems.Items, inlineIndices, notificationBudget);
            }
            rented = new RentedNotificationArrays(rentedItems, rentedEvents);
            return message;
        }

        private void OmitInlineNotifications(
            NotificationMessage message, MonitoredItemNotification[] items, List<int> indices, long limit)
        {
            var original = new DataValue[indices.Count];
            for (int i = 0; i < indices.Count; i++)
            {
                int index = indices[i];
                original[i] = items[index].Value;
                items[index].Value = ResponseSizeEstimator.OmitInlineValue(original[i]);
            }
            if (!FitsNotification(message, limit))
            {
                for (int i = 0; i < indices.Count; i++)
                {
                    items[indices[i]].Value = original[i];
                }
            }
        }

        private bool FitsNotification(NotificationMessage message, long limit)
        {
            using var stream = new ResponseByteCountingStream { Limit = limit };
            using var encoder = new BinaryEncoder(stream, m_server.MessageContext, leaveOpen: true);
            try
            {
                message.Encode(encoder);
                return true;
            }
            catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadEncodingLimitsExceeded)
            {
                return false;
            }
        }

        /// <summary>
        /// Returns a cached notification message.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        internal NotificationMessage Republish(
            OperationContext context,
            uint retransmitSequenceNumber)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDeleted();

            lock (m_lock)
            {
                return ExecuteNotificationOperation(() => RepublishCore(context, retransmitSequenceNumber));
            }
        }

        /// <summary>
        /// Returns a retained message while the owning identity cannot change.
        /// </summary>
        private NotificationMessage RepublishCore(OperationContext context, uint retransmitSequenceNumber)
        {
            VerifySession(context);
            ResetLifetimeCount();

            lock (m_diagnosticsLock)
            {
                Diagnostics.RepublishRequestCount++;
                Diagnostics.RepublishMessageRequestCount++;
                MarkDiagnosticsDirty();
            }

            if (!NotificationAuthorization.IsCurrent(Session, context.NotificationAuthorization))
            {
                throw new ServiceResultException(StatusCodes.BadMessageNotAvailable);
            }

            NotificationMessage? sentMessage = m_messageQueue.FindForRepublish(retransmitSequenceNumber);
            if (sentMessage != null)
            {
                if (!NotificationAuthorization.IsCurrent(Session, context.NotificationAuthorization))
                {
                    EnsureNotificationAuthorization();
                    throw new ServiceResultException(StatusCodes.BadMessageNotAvailable);
                }
                lock (m_diagnosticsLock)
                {
                    Diagnostics.RepublishMessageCount++;
                    MarkDiagnosticsDirty();
                }

                return sentMessage;
            }

            throw new ServiceResultException(StatusCodes.BadMessageNotAvailable);
        }

        /// <summary>
        /// Updates the publishing parameters for the subscription.
        /// </summary>
        internal void Modify(
            OperationContext context,
            double publishingInterval,
            uint maxLifetimeCount,
            uint maxKeepAliveCount,
            uint maxNotificationsPerPublish,
            byte priority)
        {
            ThrowIfDeleted();

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                ResetLifetimeCount();

                m_maxLifetimeCount = maxLifetimeCount;

                // update publishing interval.
                if (publishingInterval != m_publishingInterval)
                {
                    m_publishingInterval = publishingInterval;
                    m_publishTimerExpiry = m_timeProvider.GetTimestampMilliseconds() + (long)publishingInterval;
                    ResetKeepaliveCount();
                }

                // update keep alive count.
                if (maxKeepAliveCount != m_maxKeepAliveCount)
                {
                    m_maxKeepAliveCount = maxKeepAliveCount;
                }

                m_maxNotificationsPerPublish = maxNotificationsPerPublish;

                // update priority.
                Priority = priority;

                // update diagnostics
                lock (m_diagnosticsLock)
                {
                    Diagnostics.ModifyCount++;
                    Diagnostics.PublishingInterval = m_publishingInterval;
                    Diagnostics.MaxKeepAliveCount = m_maxKeepAliveCount;
                    Diagnostics.MaxLifetimeCount = m_maxLifetimeCount;
                    Diagnostics.Priority = Priority;
                    Diagnostics.MaxNotificationsPerPublish = m_maxNotificationsPerPublish;
                    MarkDiagnosticsDirty();
                }

                TraceState(LogLevel.Information, TraceStateId.Config, "MODIFIED");
            }
        }

        /// <summary>
        /// Enables/disables publishing for the subscription.
        /// </summary>
        internal void SetPublishingMode(OperationContext context, bool publishingEnabled)
        {
            ThrowIfDeleted();

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                ResetLifetimeCount();

                // update publishing interval.
                if (publishingEnabled != m_publishingEnabled)
                {
                    m_publishingEnabled = publishingEnabled;

                    // update diagnostics
                    lock (m_diagnosticsLock)
                    {
                        Diagnostics.PublishingEnabled = m_publishingEnabled;

                        if (m_publishingEnabled)
                        {
                            Diagnostics.EnableCount++;
                        }
                        else
                        {
                            Diagnostics.DisableCount++;
                        }
                        MarkDiagnosticsDirty();
                    }
                }

                TraceState(
                    LogLevel.Information,
                    TraceStateId.Config,
                    publishingEnabled ? "ENABLED" : "DISABLED");
            }
        }

        /// <summary>
        /// Updates the triggers for the monitored item.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        internal void SetTriggering(
            OperationContext context,
            uint triggeringItemId,
            ArrayOf<uint> linksToAdd,
            ArrayOf<uint> linksToRemove,
            out ArrayOf<StatusCode> addResults,
            out ArrayOf<DiagnosticInfo> addDiagnosticInfos,
            out ArrayOf<StatusCode> removeResults,
            out ArrayOf<DiagnosticInfo> removeDiagnosticInfos)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDeleted();

            // allocate results.
            bool diagnosticsExist = false;
            List<StatusCode> addResultList = [];
            List<DiagnosticInfo>? addDiagnosticInfoList = null;
            List<StatusCode> removeResultList = [];
            List<DiagnosticInfo>? removeDiagnosticInfoList = null;

            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
            {
                addDiagnosticInfoList = [];
                removeDiagnosticInfoList = [];
            }

            // build list of items to modify.
            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                ResetLifetimeCount();

                // look up triggering item.

                if (!m_monitoredItems.TryGetValue(
                    triggeringItemId,
                    out LinkedListNode<IMonitoredItem>? triggeringNode))
                {
                    throw new ServiceResultException(StatusCodes.BadMonitoredItemIdInvalid);
                }

                // lookup existing list.

                if (!m_itemsToTrigger.TryGetValue(
                    triggeringItemId,
                    out List<ITriggeredMonitoredItem>? triggeredItems))
                {
                    m_itemsToTrigger[triggeringItemId] = triggeredItems = [];
                }

                // the ids linked from the triggering item: the lookups below cost one hash
                // probe each instead of a scan of the link list.
                var linkedIds = new HashSet<uint>();
                foreach (ITriggeredMonitoredItem linkedItem in triggeredItems)
                {
                    linkedIds.Add(linkedItem.Id);
                }

                // remove old links.
                HashSet<uint>? removedIds = null;
                for (int ii = 0; ii < linksToRemove.Count; ii++)
                {
                    removeResultList.Add(StatusCodes.Good);

                    bool found = linkedIds.Remove(linksToRemove[ii]);
                    if (found)
                    {
                        (removedIds ??= []).Add(linksToRemove[ii]);
                        RemoveTriggeredTarget(linksToRemove[ii]);
                    }

                    if (!found)
                    {
                        removeResultList[ii] = StatusCodes.BadMonitoredItemIdInvalid;

                        // update diagnostics.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                m_server,
                                context,
                                removeResultList[ii],
                                m_logger);
                            diagnosticsExist = true;
                            removeDiagnosticInfoList!.Add(diagnosticInfo!);
                        }

                        continue;
                    }

                    // update diagnostics.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        removeDiagnosticInfoList!.Add(null!);
                    }
                }

                if (removedIds != null)
                {
                    triggeredItems.RemoveAll(item => removedIds.Contains(item.Id));
                }

                // The trigger flag is only consumed while the item has links, so it can still
                // carry a notification queued before the first link existed.
                bool hadLinks = triggeredItems.Count > 0;

                // add new links.
                for (int ii = 0; ii < linksToAdd.Count; ii++)
                {
                    addResultList.Add(StatusCodes.Good);

                    if (!m_monitoredItems.TryGetValue(
                        linksToAdd[ii],
                        out LinkedListNode<IMonitoredItem>? node))
                    {
                        addResultList[ii] = StatusCodes.BadMonitoredItemIdInvalid;

                        // update diagnostics.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                m_server,
                                context,
                                addResultList[ii],
                                m_logger);
                            diagnosticsExist = true;
                            addDiagnosticInfoList!.Add(diagnosticInfo!);
                        }

                        continue;
                    }

                    ITriggeredMonitoredItem triggeredItem = node.Value;

                    // add value if not already in list.
                    if (!linkedIds.Contains(triggeredItem.Id))
                    {
                        if (m_triggeringLinkCount >= kMaxTriggeringLinks)
                        {
                            addResultList[ii] = StatusCodes.BadTooManyOperations;

                            // update diagnostics.
                            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                            {
                                DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                    m_server,
                                    context,
                                    addResultList[ii],
                                    m_logger);
                                diagnosticsExist = true;
                                addDiagnosticInfoList!.Add(diagnosticInfo!);
                            }

                            continue;
                        }

                        linkedIds.Add(triggeredItem.Id);
                        triggeredItems.Add(triggeredItem);
                        AddTriggeredTarget(triggeredItem.Id);
                    }

                    // update diagnostics.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        addDiagnosticInfoList!.Add(null!);
                    }
                }

                // remove an empty list.
                if (triggeredItems.Count == 0)
                {
                    m_itemsToTrigger.Remove(triggeringItemId);
                }
                else if (!hadLinks)
                {
                    // OPC 10000-4 §5.13.1.6: the first trigger occurs when the first
                    // notification is queued for the triggering item after the link was
                    // created, so discard a flag left over from before the first link.
                    triggeringNode.Value.IsReadyToTrigger = false;
                }

                // the links changed: look at the triggering item at the next publish timer.
                MarkReadyCandidate(triggeringNode.Value);

                // clear diagnostics if not required.
                if (!diagnosticsExist)
                {
                    addDiagnosticInfoList?.Clear();
                    removeDiagnosticInfoList?.Clear();
                }
            }
            addResults = addResultList;
            removeResults = removeResultList;
            addDiagnosticInfos = addDiagnosticInfoList!;
            removeDiagnosticInfos = removeDiagnosticInfoList!;
        }

        /// <summary>
        /// Adds monitored items to a subscription.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            CancellationToken cancellationToken = default)
        {
            return CreateMonitoredItemsCoreAsync(
                context,
                timestampsToReturn,
                itemsToCreate,
                null,
                cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask<CreateMonitoredItemsResponse> ISubscriptionPublishPipeline.CreateMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            MonitoredItemCountChange countChange,
            CancellationToken cancellationToken)
        {
            return CreateMonitoredItemsCoreAsync(
                context,
                timestampsToReturn,
                itemsToCreate,
                countChange,
                cancellationToken);
        }

        private async ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsCoreAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            MonitoredItemCountChange? countChange,
            CancellationToken cancellationToken)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDeleted();

            int count = itemsToCreate.Count;

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                ResetLifetimeCount();
            }

            // create the monitored items.
            var monitoredItems = new List<IMonitoredItem>(count);
            var errors = new List<ServiceResult>(count);
            var filterResults = new List<MonitoringFilterResult>(count);

            for (int ii = 0; ii < count; ii++)
            {
                monitoredItems.Add(null!);
                errors.Add(null!);
                filterResults.Add(null!);
            }

            bool ownershipTransferred = false;
            try
            {
                await m_server.NodeManager.CreateMonitoredItemsAsync(
                    context,
                    Id,
                    m_publishingInterval,
                    timestampsToReturn,
                    itemsToCreate,
                    errors,
                    filterResults,
                    monitoredItems,
                    IsDurable,
                    cancellationToken).ConfigureAwait(false);

                bool diagnosticsExist = false;
                var results = new List<MonitoredItemCreateResult>(count);
                List<DiagnosticInfo>? diagnosticInfos = null;
                if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                {
                    diagnosticInfos = new List<DiagnosticInfo>(count);
                }

                lock (m_lock)
                {
                    // The dispatcher preserves completed items and reports cancellation per unfinished item.
                    ThrowIfDeleted();
                    VerifySession(context);
                    ownershipTransferred = true;

                    for (int ii = 0; ii < errors.Count; ii++)
                    {
                        MonitoredItemCreateResult? result = null;
                        if (ServiceResult.IsBad(errors[ii]))
                        {
                            result = new MonitoredItemCreateResult { StatusCode = errors[ii].Code };

                            if (filterResults[ii] != null)
                            {
                                result.FilterResult = new ExtensionObject(filterResults[ii]);
                            }
                        }
                        else
                        {
                            IMonitoredItem monitoredItem = monitoredItems[ii];
                            if (monitoredItem != null)
                            {
                                monitoredItem.SubscriptionCallback = this;

                                LinkedListNode<IMonitoredItem> node = m_itemsToCheck.AddLast(monitoredItem);
                                m_monitoredItems.Add(monitoredItem.Id, node);
                                OnMonitoredItemAdded(monitoredItem);
                                countChange?.Increment();

                                errors[ii] = monitoredItem.GetCreateResult(out result);

                                // e.g. per-clause EventFilterResult for a partially valid filter.
                                if (filterResults[ii] != null && result.FilterResult.IsNull)
                                {
                                    result.FilterResult = new ExtensionObject(filterResults[ii]);
                                }

                                AddItemToSamplingInterval(
                                    result.RevisedSamplingInterval,
                                    itemsToCreate[ii].MonitoringMode);
                            }
                        }

                        results.Add(result!);

                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            DiagnosticInfo? diagnosticInfo = null;
                            if (errors[ii] != null && errors[ii].Code != StatusCodes.Good)
                            {
                                diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                    m_server, context, errors[ii], m_logger);
                                diagnosticsExist = true;
                            }

                            diagnosticInfos!.Add(diagnosticInfo!);
                        }
                    }
                    if (!diagnosticsExist && diagnosticInfos != null)
                    {
                        diagnosticInfos.Clear();
                    }
                    TraceState(LogLevel.Information, TraceStateId.Items, "ITEMS CREATED");
                }
                return new CreateMonitoredItemsResponse
                {
                    Results = results,
                    DiagnosticInfos = diagnosticInfos!
                };
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    await DeleteUnattachedMonitoredItemsAsync(context, monitoredItems).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Deletes and disposes created monitored items whose ownership was not transferred to the subscription.
        /// </summary>
        private async ValueTask DeleteUnattachedMonitoredItemsAsync(
            OperationContext context,
            List<IMonitoredItem> monitoredItems)
        {
            List<IMonitoredItem> created = monitoredItems.FindAll(item => item != null);
            if (created.Count == 0)
            {
                return;
            }
            var errors = new ServiceResult[created.Count];
            try
            {
                await m_server.NodeManager.DeleteMonitoredItemsAsync(
                    context, Id, created, errors, CancellationToken.None).ConfigureAwait(false);
                foreach (ServiceResult error in errors)
                {
                    if (ServiceResult.IsBad(error))
                    {
                        m_logger.DeleteItemsForSubscriptionFailed(error.GetServiceResultException());
                    }
                }
            }
            catch (Exception ex)
            {
                m_logger.DeleteItemsForSubscriptionFailed(ex);
            }
            finally
            {
                foreach (IMonitoredItem item in created)
                {
                    try
                    {
                        item.Dispose();
                    }
                    catch (Exception ex)
                    {
                        m_logger.DeleteItemsForSubscriptionFailed(ex);
                    }
                }
            }
        }

        /// <summary>
        /// Adds an item to the sampling interval.
        /// </summary>
        private void AddItemToSamplingInterval(
            double samplingInterval,
            MonitoringMode monitoringMode)
        {
            // update diagnostics
            lock (m_diagnosticsLock)
            {
                if (monitoringMode == MonitoringMode.Disabled)
                {
                    Diagnostics.DisabledMonitoredItemCount++;
                }
                Diagnostics.MonitoredItemCount++;
                MarkDiagnosticsDirty();
            }
        }

        /// <summary>
        /// Adds an item to the sampling interval.
        /// </summary>
        private static void ModifyItemSamplingInterval(
            double oldInterval,
            double newInterval,
            MonitoringMode monitoringMode)
        {
            // TBD
        }

        /// <summary>
        /// Removes an item from the sampling interval.
        /// </summary>
        private void RemoveItemToSamplingInterval(
            double samplingInterval,
            MonitoringMode monitoringMode)
        {
            // update diagnostics
            lock (m_diagnosticsLock)
            {
                if (monitoringMode == MonitoringMode.Disabled)
                {
                    Diagnostics.DisabledMonitoredItemCount--;
                }
                Diagnostics.MonitoredItemCount--;
                MarkDiagnosticsDirty();
            }
        }

        /// <summary>
        /// Changes the monitoring mode for an item.
        /// </summary>
        private void ModifyItemMonitoringMode(
            double samplingInterval,
            MonitoringMode oldMode,
            MonitoringMode newMode)
        {
            if (newMode != oldMode)
            {
                // update diagnostics
                lock (m_diagnosticsLock)
                {
                    if (newMode == MonitoringMode.Disabled)
                    {
                        Diagnostics.DisabledMonitoredItemCount++;
                    }
                    else if (oldMode == MonitoringMode.Disabled)
                    {
                        Diagnostics.DisabledMonitoredItemCount--;
                    }
                    MarkDiagnosticsDirty();
                }
            }
        }

        /// <summary>
        /// Modifies monitored items in a subscription.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal async ValueTask<ModifyMonitoredItemsResponse> ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            CancellationToken cancellationToken = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDeleted();

            int count = itemsToModify.Count;

            // allocate results.
            bool diagnosticsExist = false;
            var results = new List<MonitoredItemModifyResult>(count);
            List<DiagnosticInfo>? diagnosticInfos = null;

            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
            {
                diagnosticInfos = new List<DiagnosticInfo>(count);
            }

            // build list of items to modify.
            var monitoredItems = new List<IMonitoredItem>(count);
            var errors = new List<ServiceResult>(count);
            var filterResults = new List<MonitoringFilterResult>(count);
            double[] originalSamplingIntervals = new double[count];

            bool validItems = false;

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                ResetLifetimeCount();

                for (int ii = 0; ii < count; ii++)
                {
                    filterResults.Add(null!);

                    if (!m_monitoredItems.TryGetValue(
                            itemsToModify[ii].MonitoredItemId,
                            out LinkedListNode<IMonitoredItem>? node))
                    {
                        monitoredItems.Add(null!);
                        errors.Add(StatusCodes.BadMonitoredItemIdInvalid);

                        // update diagnostics.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                m_server,
                                context,
                                errors[ii],
                                m_logger);
                            diagnosticsExist = true;
                            diagnosticInfos!.Add(diagnosticInfo!);
                        }

                        continue;
                    }

                    IMonitoredItem monitoredItem = node.Value;
                    monitoredItems.Add(monitoredItem);
                    originalSamplingIntervals[ii] = monitoredItem.SamplingInterval;

                    errors.Add(null!);
                    validItems = true;

                    // update diagnostics.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfos!.Add(null!);
                    }
                }
            }

            // update items.
            if (validItems)
            {
                await m_server.NodeManager.ModifyMonitoredItemsAsync(
                    context,
                    timestampsToReturn,
                    monitoredItems,
                    itemsToModify,
                    errors,
                    filterResults,
                    cancellationToken)
                    .ConfigureAwait(false);
            }

            lock (m_lock)
            {
                // create results.
                for (int ii = 0; ii < errors.Count; ii++)
                {
                    ServiceResult error = errors[ii];

                    MonitoredItemModifyResult? result = null;

                    if (ServiceResult.IsGood(error))
                    {
                        error = monitoredItems[ii].GetModifyResult(out result);
                    }

                    result ??= new MonitoredItemModifyResult();

                    if (error == null)
                    {
                        result.StatusCode = StatusCodes.Good;
                    }
                    else
                    {
                        result.StatusCode = error.StatusCode;
                    }

                    // update diagnostics.
                    if (ServiceResult.IsGood(error))
                    {
                        ModifyItemSamplingInterval(
                            originalSamplingIntervals[ii],
                            result.RevisedSamplingInterval,
                            monitoredItems[ii].MonitoringMode);

                        // a new filter or sampling interval can change when the item is ready.
                        MarkReadyCandidate(monitoredItems[ii]);
                    }

                    if (filterResults[ii] != null)
                    {
                        result.FilterResult = new ExtensionObject(filterResults[ii]);
                    }

                    results.Add(result);

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0 &&
                        error != null &&
                        error.Code != StatusCodes.Good)
                    {
                        diagnosticInfos![ii] = ServerUtils.CreateDiagnosticInfo(
                            m_server,
                            context,
                            error,
                            m_logger)!;
                        diagnosticsExist = true;
                    }
                }

                // clear diagnostics if not required.
                if (!diagnosticsExist && diagnosticInfos != null)
                {
                    diagnosticInfos.Clear();
                }

                TraceState(LogLevel.Information, TraceStateId.Items, "ITEMS MODIFIED");
            }

            return new ModifyMonitoredItemsResponse
            {
                Results = results,
                DiagnosticInfos = diagnosticInfos!
            };
        }

        /// <summary>
        /// Deletes the monitored items in a subscription.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal ValueTask<DeleteMonitoredItemsResponse> DeleteMonitoredItemsAsync(
            OperationContext context,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken = default)
        {
            return DeleteMonitoredItemsCoreAsync(context, monitoredItemIds, null);
        }

        /// <inheritdoc/>
        ValueTask<DeleteMonitoredItemsResponse> ISubscriptionPublishPipeline.DeleteMonitoredItemsAsync(
            OperationContext context,
            ArrayOf<uint> monitoredItemIds,
            MonitoredItemCountChange countChange,
            CancellationToken cancellationToken)
        {
            return DeleteMonitoredItemsCoreAsync(context, monitoredItemIds, countChange);
        }

        private async ValueTask<DeleteMonitoredItemsResponse> DeleteMonitoredItemsCoreAsync(
            OperationContext context,
            ArrayOf<uint> monitoredItemIds,
            MonitoredItemCountChange? countChange)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDeleted();

            int count = monitoredItemIds.Count;

            bool diagnosticsExist = false;
            var results = new List<StatusCode>(count);
            List<DiagnosticInfo>? diagnosticInfos = null;

            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
            {
                diagnosticInfos = new List<DiagnosticInfo>(count);
            }

            // build list of items to modify.
            var monitoredItems = new List<IMonitoredItem>(count);
            var errors = new List<ServiceResult>(count);
            double[] originalSamplingIntervals = new double[count];
            var originalMonitoringModes = new MonitoringMode[count];

            bool validItems = false;
            HashSet<uint>? deletedTriggeredTargets = null;

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                ResetLifetimeCount();

                for (int ii = 0; ii < count; ii++)
                {
                    if (!m_monitoredItems.TryGetValue(
                        monitoredItemIds[ii],
                        out LinkedListNode<IMonitoredItem>? node))
                    {
                        monitoredItems.Add(null!);
                        errors.Add(StatusCodes.BadMonitoredItemIdInvalid);

                        // update diagnostics.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                m_server,
                                context,
                                errors[ii],
                                m_logger);
                            diagnosticsExist = true;
                            diagnosticInfos!.Add(diagnosticInfo!);
                        }

                        continue;
                    }

                    IMonitoredItem monitoredItem = node.Value;
                    monitoredItems.Add(monitoredItem);

                    // remove the item from the internal lists.
                    m_monitoredItems.Remove(monitoredItemIds[ii]);
                    ReleaseMonitoredItemOwnership(monitoredItem);
                    if (monitoredItem.IsReadySignaling)
                    {
                        m_signalingItemCount--;
                    }
                    countChange?.Decrement();
                    RemoveTriggeringLinksOfDeletedItem(monitoredItemIds[ii], ref deletedTriggeredTargets);

                    node.List?.Remove(node);

                    originalSamplingIntervals[ii] = monitoredItem.SamplingInterval;
                    originalMonitoringModes[ii] = monitoredItem.MonitoringMode;

                    errors.Add(null!);
                    validItems = true;

                    // update diagnostics.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfos!.Add(null!);
                    }
                }

                RemoveDeletedTriggeredTargets(deletedTriggeredTargets);
                if (validItems)
                {
                    PurgeDeletedReadyCandidates();
                }
            }

            // update items.
            if (validItems)
            {
                await m_server.NodeManager.DeleteMonitoredItemsAsync(
                    context,
                    Id,
                    monitoredItems,
                    errors,
                    CancellationToken.None)
                    .ConfigureAwait(false);
            }

            //dispose monitored Items
            foreach (IMonitoredItem monitoredItem in monitoredItems)
            {
                monitoredItem?.Dispose();
            }

            lock (m_lock)
            {
                // update diagnostics.
                for (int ii = 0; ii < errors.Count; ii++)
                {
                    ServiceResult error = errors[ii];

                    if (error == null)
                    {
                        results.Add(StatusCodes.Good);
                    }
                    else
                    {
                        results.Add(error.StatusCode);
                    }

                    // update diagnostics for every item that was removed from the
                    // subscription above, even if its NodeManager reported a failure: the
                    // item is gone and must no longer be counted.
                    if (monitoredItems[ii] != null)
                    {
                        RemoveItemToSamplingInterval(
                            originalSamplingIntervals[ii],
                            originalMonitoringModes[ii]);
                    }

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0 &&
                        error != null &&
                        error.Code != StatusCodes.Good)
                    {
                        diagnosticInfos![ii] = ServerUtils.CreateDiagnosticInfo(
                            m_server,
                            context,
                            error,
                            m_logger)!;
                        diagnosticsExist = true;
                    }
                }

                // clear diagnostics if not required.
                if (!diagnosticsExist && diagnosticInfos != null)
                {
                    diagnosticInfos.Clear();
                }

                TraceState(LogLevel.Information, TraceStateId.Items, "ITEMS DELETED");
            }

            return new DeleteMonitoredItemsResponse
            {
                Results = results,
                DiagnosticInfos = diagnosticInfos!
            };
        }

        /// <summary>
        /// Changes the monitoring mode for a set of items.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        internal async ValueTask<(ArrayOf<StatusCode> results, ArrayOf<DiagnosticInfo> diagnosticInfos)> SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ArrayOf<uint> monitoredItemIds,
            CancellationToken cancellationToken = default)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            ThrowIfDeleted();

            int count = monitoredItemIds.Count;

            bool diagnosticsExist = false;
            var results = new List<StatusCode>(count);
            List<DiagnosticInfo>? diagnosticInfos = null;

            if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
            {
                diagnosticInfos = new List<DiagnosticInfo>(count);
            }

            // build list of items to modify.
            var monitoredItems = new List<IMonitoredItem>(count);
            var errors = new List<ServiceResult>(count);
            var originalMonitoringModes = new MonitoringMode[count];

            bool validItems = false;

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                if (monitoringMode is < MonitoringMode.Disabled or > MonitoringMode.Reporting)
                {
                    throw new ServiceResultException(StatusCodes.BadMonitoringModeInvalid);
                }

                // clear lifetime counter.
                ResetLifetimeCount();

                for (int ii = 0; ii < count; ii++)
                {
                    if (!m_monitoredItems.TryGetValue(
                        monitoredItemIds[ii],
                        out LinkedListNode<IMonitoredItem>? node))
                    {
                        monitoredItems.Add(null!);
                        errors.Add(StatusCodes.BadMonitoredItemIdInvalid);

                        // update diagnostics.
                        if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                        {
                            DiagnosticInfo? diagnosticInfo = ServerUtils.CreateDiagnosticInfo(
                                m_server,
                                context,
                                errors[ii],
                                m_logger);
                            diagnosticsExist = true;
                            diagnosticInfos!.Add(diagnosticInfo!);
                        }

                        continue;
                    }

                    IMonitoredItem monitoredItem = node.Value;
                    monitoredItems.Add(monitoredItem);
                    originalMonitoringModes[ii] = monitoredItem.MonitoringMode;

                    errors.Add(null!);
                    validItems = true;

                    // update diagnostics.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfos!.Add(null!);
                    }
                }
            }

            // update items.
            if (validItems)
            {
                await m_server.NodeManager
                    .SetMonitoringModeAsync(context, monitoringMode, monitoredItems, errors, cancellationToken)
                    .ConfigureAwait(false);
            }

            lock (m_lock)
            {
                // update diagnostics.
                for (int ii = 0; ii < errors.Count; ii++)
                {
                    ServiceResult error = errors[ii];

                    if (error == null)
                    {
                        results.Add(StatusCodes.Good);
                    }
                    else
                    {
                        results.Add(error.StatusCode);
                    }

                    // update diagnostics.
                    if (ServiceResult.IsGood(error))
                    {
                        ModifyItemMonitoringMode(
                            monitoredItems[ii].SamplingInterval,
                            originalMonitoringModes[ii],
                            monitoringMode);

                        // values a SAMPLING item kept are reported once it is REPORTING.
                        MarkReadyCandidate(monitoredItems[ii]);
                    }

                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0 &&
                        error != null &&
                        error.Code != StatusCodes.Good)
                    {
                        diagnosticInfos![ii] = ServerUtils.CreateDiagnosticInfo(
                            m_server,
                            context,
                            error,
                            m_logger)!;
                        diagnosticsExist = true;
                    }
                }

                // clear diagnostics if not required.
                if (!diagnosticsExist && diagnosticInfos != null)
                {
                    diagnosticInfos.Clear();
                }

                if (monitoringMode == MonitoringMode.Disabled)
                {
                    TraceState(LogLevel.Information, TraceStateId.Monitor, "MONITORING DISABLED");
                }
                else if (monitoringMode == MonitoringMode.Reporting)
                {
                    TraceState(LogLevel.Information, TraceStateId.Monitor, "REPORTING");
                }
                else
                {
                    TraceState(LogLevel.Information, TraceStateId.Monitor, "SAMPLING");
                }
            }

            return (results, diagnosticInfos!);
        }

        /// <summary>
        /// Verifies that a condition refresh operation is permitted.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal void ValidateConditionRefresh(OperationContext context)
        {
            ThrowIfDeleted();

            lock (m_lock)
            {
                VerifySession(context);

                if (m_refreshInProgress)
                {
                    throw new ServiceResultException(StatusCodes.BadRefreshInProgress);
                }
            }
        }

        /// <summary>
        /// Verifies that a condition refresh operation is permitted.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal void ValidateConditionRefresh2(OperationContext context, uint monitoredItemId)
        {
            ValidateConditionRefresh(context);

            lock (m_lock)
            {
                if (!m_monitoredItems.ContainsKey(monitoredItemId))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadMonitoredItemIdInvalid,
                        "Cannot refresh conditions for a monitored item that does not exist.");
                }
            }
        }

        /// <summary>
        /// Refreshes the conditions.
        /// </summary>
        internal async ValueTask ConditionRefreshAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDeleted();

            var monitoredItems = new List<IEventMonitoredItem>();

            lock (m_lock)
            {
                // build list of items to refresh.
                foreach (LinkedListNode<IMonitoredItem> monitoredItem in m_monitoredItems.Values)
                {
                    if (monitoredItem.Value.EventItem is { } eventMonitoredItem &&
                        eventMonitoredItem.EventFilter != null)
                    {
                        // add to list that gets reported to the NodeManagers.
                        monitoredItems.Add(eventMonitoredItem);
                    }
                }

                // nothing to do if no event subscriptions.
                if (monitoredItems.Count == 0)
                {
                    return;
                }
            }

            await ConditionRefreshAsync(monitoredItems, 0, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Refreshes the conditions.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal async ValueTask ConditionRefresh2Async(uint monitoredItemId, CancellationToken cancellationToken = default)
        {
            ThrowIfDeleted();

            var monitoredItems = new List<IEventMonitoredItem>();

            lock (m_lock)
            {
                // build list of items to refresh.
                if (m_monitoredItems.TryGetValue(
                    monitoredItemId,
                    out LinkedListNode<IMonitoredItem>? monitoredItem))
                {
                    if (monitoredItem.Value.EventItem is { } eventMonitoredItem &&
                        eventMonitoredItem.EventFilter != null)
                    {
                        // add to list that gets reported to the NodeManagers.
                        monitoredItems.Add(eventMonitoredItem);
                    }
                }
                else
                {
                    throw new ServiceResultException(
                        StatusCodes.BadMonitoredItemIdInvalid,
                        "Cannot refresh conditions for a monitored item that does not exist.");
                }

                // nothing to do if no event subscriptions.
                if (monitoredItems.Count == 0)
                {
                    return;
                }
            }

            await ConditionRefreshAsync(monitoredItems, monitoredItemId, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Refreshes the conditions.  Works for both ConditionRefresh and ConditionRefresh2
        /// </summary>
        private async ValueTask ConditionRefreshAsync(
            List<IEventMonitoredItem> monitoredItems,
            uint monitoredItemId,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = m_server.DefaultSystemContext.Copy(Session);

            string messageTemplate = Utils.Format(
                "Condition refresh {{0}} for subscription {0}.",
                Id);
            if (monitoredItemId > 0)
            {
                messageTemplate = Utils.Format(
                    "Condition refresh {{0}} for subscription {0}, monitored item {1}.",
                    Id,
                    monitoredItemId);
            }

            lock (m_lock)
            {
                // nothing to do if no event subscriptions.
                if (monitoredItems.Count == 0)
                {
                    return;
                }

                // generate start event.
                var e = new RefreshStartEventState(null);

                var message = new TranslationInfo(
                    "RefreshStartEvent",
                    "en-US",
                    Utils.Format(messageTemplate, "started"));

                e.Initialize(systemContext, null, EventSeverity.Low, new LocalizedText(message));

                e.SetChildValue(systemContext, BrowseNames.SourceNode, m_diagnosticsId, false);
                e.SetChildValue(
                    systemContext,
                    BrowseNames.SourceName,
                    Utils.Format("Subscription/{0}", Id),
                    false);
                e.SetChildValue(systemContext, BrowseNames.ReceiveTime, DateTimeUtc.Now, false);

                // OPC 10000-9 §5.5.7: the refresh is in progress from the RefreshStartEvent
                // until the RefreshEndEvent has been queued. The flag is set and cleared under
                // m_lock together with queueing those events so ValidateConditionRefresh never
                // observes a gap.
                m_refreshInProgress = true;

                // build list of items to refresh.
                try
                {
                    QueueRefreshEvent(monitoredItems, e, static () => new RefreshStartEventState(null));
                }
                catch
                {
                    m_refreshInProgress = false;
                    throw;
                }
            }

            // tell the NodeManagers to report the current state of the conditions.
            try
            {
                using var operationContext = new OperationContext(Session, DiagnosticsMasks.None);
                await m_server.NodeManager.ConditionRefreshAsync(operationContext, monitoredItems, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                lock (m_lock)
                {
                    m_refreshInProgress = false;
                }
                throw;
            }

            lock (m_lock)
            {
                try
                {
                    // generate end event.
                    var e = new RefreshEndEventState(null);

                    var message = new TranslationInfo(
                        "RefreshEndEvent",
                        "en-US",
                        Utils.Format(messageTemplate, "completed"));

                    e.Initialize(systemContext, null, EventSeverity.Low, new LocalizedText(message));

                    e.SetChildValue(systemContext, BrowseNames.SourceNode, m_diagnosticsId, false);
                    e.SetChildValue(
                        systemContext,
                        BrowseNames.SourceName,
                        Utils.Format("Subscription/{0}", Id),
                        false);
                    e.SetChildValue(systemContext, BrowseNames.ReceiveTime, DateTimeUtc.Now, false);

                    // send refresh end event.
                    QueueRefreshEvent(monitoredItems, e, static () => new RefreshEndEventState(null));
                }
                finally
                {
                    // the refresh ends once its RefreshEndEvent has been queued.
                    m_refreshInProgress = false;
                }

                // TraceState("CONDITION REFRESH");
            }
        }

        /// <summary>
        /// Queues a RefreshStartEvent or RefreshEndEvent on the items of a refresh. The items
        /// with an equal filter share the event fields, like the items of a notifier.
        /// </summary>
        /// <param name="monitoredItems">The items to refresh.</param>
        /// <param name="e">The event.</param>
        /// <param name="createEvent">Creates an uninitialized event of the same type.</param>
        private void QueueRefreshEvent(
            List<IEventMonitoredItem> monitoredItems,
            BaseEventState e,
            Func<BaseEventState> createEvent)
        {
            ServerSystemContext systemContext = m_server.DefaultSystemContext;
            EventManager? eventManager = m_server.TryGetEventManager();
            if (eventManager != null)
            {
                e.EventId!.Value = eventManager.CreateRefreshEventId();
            }
            var target = new RefreshEventTarget(systemContext, e, createEvent);
            eventManager?.AdmitRefreshEvent(systemContext, target, e);
            Dictionary<EventMonitoredItem.SharedEventFilterKey, EventMonitoredItem.SharedEventEvaluation>?
                evaluations = null;

            foreach (IEventMonitoredItem monitoredItem in monitoredItems)
            {
                if (monitoredItem.EventFilter == null)
                {
                    continue;
                }

                if (!MonitoredItemFastPath.TryGetNative(monitoredItem, out EventMonitoredItem? native))
                {
                    monitoredItem.QueueEvent(e, true);
                }
                else if (native.GetSharedEventFilterKey() is { } key)
                {
                    evaluations ??= [];
                    if (!evaluations.TryGetValue(
                        key,
                        out EventMonitoredItem.SharedEventEvaluation? evaluation))
                    {
                        evaluation = new EventMonitoredItem.SharedEventEvaluation();
                        evaluations.Add(key, evaluation);
                    }
                    native.QueueSharedEvent(target, key, evaluation, bypassFilter: true);
                }
            }

            target.ReleaseEvent();
        }

        /// <summary>
        /// Sets the subscription to durable mode.
        /// </summary>
        internal ServiceResult SetSubscriptionDurable(uint maxLifetimeCount)
        {
            ThrowIfDeleted();

            lock (m_lock)
            {
                if (!m_supportsDurable)
                {
                    m_logger.SetSubscriptionDurableRequestedForSubscription(Id);
                    TraceState(
                        LogLevel.Information,
                        TraceStateId.Config,
                        "SetSubscriptionDurable Failed");
                    return StatusCodes.BadNotSupported;
                }

                IsDurable = true;

                // clear lifetime counter.
                ResetLifetimeCount();

                // the lifetime must be at least three keep-alive intervals (Part 4
                // 5.14.2.2), or the subscription expires before its keep-alive is due.
                ulong minimumLifetimeCount = 3UL * m_maxKeepAliveCount;
                m_maxLifetimeCount = (uint)Math.Min(
                    uint.MaxValue,
                    Math.Max(maxLifetimeCount, minimumLifetimeCount));

                // update diagnostics
                lock (m_diagnosticsLock)
                {
                    Diagnostics.ModifyCount++;
                    Diagnostics.MaxLifetimeCount = m_maxLifetimeCount;
                    MarkDiagnosticsDirty();
                }

                TraceState(LogLevel.Information, TraceStateId.Config, "SET DURABLE");

                return StatusCodes.Good;
            }
        }

        /// <summary>
        /// Gets the monitored items for the subscription.
        /// </summary>
        public void GetMonitoredItems(out ArrayOf<uint> serverHandles, out ArrayOf<uint> clientHandles)
        {
            ThrowIfDeleted();

            lock (m_lock)
            {
                uint[] serverHandleList = new uint[m_monitoredItems.Count];
                uint[] clientHandleList = new uint[m_monitoredItems.Count];

                int ii = 0;

                foreach (KeyValuePair<uint, LinkedListNode<IMonitoredItem>> entry in m_monitoredItems)
                {
                    serverHandleList[ii] = entry.Key;
                    clientHandleList[ii] = entry.Value.Value.ClientHandle;
                    ii++;
                }

                serverHandles = serverHandleList.ToArrayOf();
                clientHandles = clientHandleList.ToArrayOf();
            }
        }

        /// <summary>
        /// Return a StorableSubscription for restore after a server restart
        /// </summary>
        internal IStoredSubscription ToStorableSubscription()
        {
            lock (m_lock)
            {
                return ExecuteNotificationOperation(ToStorableSubscriptionCore);
            }
        }

        /// <summary>
        /// Captures pending items and retained messages in the same authorization epoch as their stored owner.
        /// </summary>
        private IStoredSubscription ToStorableSubscriptionCore()
        {
            var monitoredItemsToStore = new List<IStoredMonitoredItem>();

            foreach (KeyValuePair<uint, LinkedListNode<IMonitoredItem>> kvp in m_monitoredItems)
            {
                monitoredItemsToStore.Add(kvp.Value.Value.ToStorableMonitoredItem());
            }

            Dictionary<uint, IReadOnlyList<uint>>? triggeringLinks = null;
            foreach (KeyValuePair<uint, List<ITriggeredMonitoredItem>> link in m_itemsToTrigger)
            {
                if (link.Value.Count == 0)
                {
                    continue;
                }

                triggeringLinks ??= [];
                triggeringLinks[link.Key] = [.. link.Value.Select(item => item.Id)];
            }

            return new StoredSubscription
            {
                SentMessages = m_messageQueue.CreateSnapshot(),
                Id = Id,
                SequenceNumber = m_messageQueue.NextSequenceNumber,
                LastSentMessage = m_messageQueue.LastSentMessage,
                LifetimeCounter = m_lifetimeCounter,
                MaxKeepaliveCount = m_maxKeepAliveCount,
                MaxLifetimeCount = m_maxLifetimeCount,
                MaxMessageCount = m_messageQueue.MaxMessageCount,
                MaxNotificationsPerPublish = m_maxNotificationsPerPublish,
                Priority = Priority,
                PublishingInterval = PublishingInterval,
                UserIdentityToken = EffectiveIdentity?.TokenHandler.Token!,
                PublishingEnabled = m_publishingEnabled,
                OwnerClientApplicationUri = m_ownerClientApplicationUri,
                MonitoredItems = monitoredItemsToStore,
                TriggeringLinks = triggeringLinks,
                IsDurable = IsDurable
            };
        }

        /// <summary>
        /// Restore MonitoredItems after a Server restart
        /// </summary>
        private async ValueTask RestoreMonitoredItemsAsync(
            IEnumerable<IStoredMonitoredItem> storedMonitoredItems,
            CancellationToken cancellationToken = default)
        {
            int count = storedMonitoredItems.Count();

            // create the monitored items.
            var monitoredItems = new List<IMonitoredItem>(count);

            for (int ii = 0; ii < count; ii++)
            {
                monitoredItems.Add(null!);
            }

            try
            {
                await m_server.NodeManager.RestoreMonitoredItemsAsync(
                    [.. storedMonitoredItems],
                    monitoredItems,
                    m_savedOwnerIdentity!,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Items created before a failure are added too, so that deleting the
                // subscription releases them.
                lock (m_lock)
                {
                    foreach (IMonitoredItem monitoredItem in monitoredItems)
                    {
                        // skip MonitoredItem if recreation failed
                        if (monitoredItem == null)
                        {
                            continue;
                        }
                        monitoredItem.SubscriptionCallback = this;

                        LinkedListNode<IMonitoredItem> node = m_itemsToCheck.AddLast(monitoredItem);
                        m_monitoredItems.Add(monitoredItem.Id, node);
                        OnMonitoredItemAdded(monitoredItem);

                        // update sampling interval diagnostics.
                        AddItemToSamplingInterval(
                            monitoredItem.SamplingInterval,
                            monitoredItem.MonitoringMode);
                    }
                }
            }

            TraceState(LogLevel.Information, TraceStateId.Items, "ITEMS RESTORED");
        }

        /// <summary>
        /// Returns a copy of the current diagnostics.
        /// </summary>
        /// <remarks>
        /// <c>copy: true</c> is what makes it a copy: the default overload wraps the live
        /// structure without copying it, so the caller would read the fields after the lock
        /// was released and see them change under it.
        /// </remarks>
        private ServiceResult OnUpdateDiagnostics(
            ISystemContext context,
            NodeState node,
            ref Variant value)
        {
            lock (m_diagnosticsLock)
            {
                value = Variant.FromStructure(Diagnostics, copy: true);
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Throws an exception if the session is not the owner.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void VerifySession(OperationContext context)
        {
            if (m_expired)
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }

            if (m_transferInProgress)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSubscriptionIdInvalid,
                    "Subscription transfer is in progress.");
            }

            if (!ReferenceEquals(context.Session, Session))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSubscriptionIdInvalid,
                    "Subscription belongs to a different session.");
            }
        }

        private void ThrowIfDeleted()
        {
            if (IsDeleted)
            {
                throw new ServiceResultException(StatusCodes.BadSubscriptionIdInvalid);
            }
        }

        /// <summary>
        /// The states to log.
        /// </summary>
        private enum TraceStateId
        {
            Config,
            Items,
            Monitor,
            Publish,
            Deleted
        }

        /// <summary>
        /// Dumps the current state of the session queue.
        /// </summary>
        private void TraceState(LogLevel logLevel, TraceStateId id, string context)
        {
            if (!m_logger.IsEnabled(logLevel))
            {
                return;
            }

            // save counters
            long sequenceNumber;
            int itemsToCheck;
            int monitoredItems;
            int itemsToPublish;
            int sentMessages;
            bool publishingEnabled;
            bool waitingForPublish;
            lock (m_lock)
            {
                sequenceNumber = m_messageQueue.NextSequenceNumber;
                itemsToCheck = m_itemsToCheck.Count;
                monitoredItems = m_monitoredItems.Count;
                itemsToPublish = m_itemsToPublish.Count;
                sentMessages = m_messageQueue.SentCount;
                publishingEnabled = m_publishingEnabled;
                waitingForPublish = m_waitingForPublish;
            }

            switch (id)
            {
                case TraceStateId.Deleted:
                    m_logger.Log(
                        logLevel,
                        "Subscription {Subscription}, SessionId={SessionId}, Id={SubscriptionId}, SeqNo={SequenceNumber}, MessageCount={MessageCount}",
                        context,
                        Session?.Id,
                        Id,
                        sequenceNumber,
                        sentMessages);
                    break;
                case TraceStateId.Config:
                    m_logger.Log(
                        logLevel,
                        "Subscription {Subscription}, SessionId={SessionId}, Id={SubscriptionId}, Priority={Priority}, Publishing={Publishing}, KeepAlive={KeepAlive}, LifeTime={LifeTime}, MaxNotifications={MaxNotifications}, Enabled={Enabled}",
                        context,
                        Session?.Id,
                        Id,
                        Priority,
                        m_publishingInterval,
                        m_maxKeepAliveCount,
                        m_maxLifetimeCount,
                        m_maxNotificationsPerPublish,
                        publishingEnabled);
                    break;
                case TraceStateId.Items:
                    m_logger.Log(
                        logLevel,
                        "Subscription {Subscription}, SessionId={SessionId}, Id={SubscriptionId}, ItemCount={ItemCount}, ItemsToCheck={ItemsToCheck}, ItemsToPublish={ItemsToPublish}",
                        context,
                        Session?.Id,
                        Id,
                        monitoredItems,
                        itemsToCheck,
                        itemsToPublish);
                    break;
                case TraceStateId.Publish:
                case TraceStateId.Monitor:
                    m_logger.Log(
                        logLevel,
                        "Subscription {Subscription}, SessionId={SessionId}, Id={SubscriptionId}, KeepAliveCounter={KeepAliveCounter}, LifeTimeCount={LifeTimeCount}, WaitingForPublish={WaitingForPublish}, SeqNo={SequenceNumber}, ItemCount={ItemCount}, ItemsToCheck={ItemsToCheck}, ItemsToPublish={ItemsToPublish}, MessageCount={MessageCount}",
                        context,
                        Session?.Id,
                        Id,
                        m_keepAliveCounter,
                        m_lifetimeCounter,
                        waitingForPublish,
                        sequenceNumber,
                        monitoredItems,
                        itemsToCheck,
                        itemsToPublish,
                        sentMessages);
                    break;
                default:
                    Debug.Fail($"Unexpected TraceStateId: {id}");
                    break;
            }
        }

        private readonly Lock m_lock = new();

        /// <summary>
        /// Guards the subscription diagnostics. Never exposed: callers reach the
        /// diagnostics through <see cref="UpdateDiagnostics"/> and
        /// <see cref="ReadDiagnostics{TResult}"/>.
        /// </summary>
        private readonly Lock m_diagnosticsLock = new();
        private readonly IServerInternal m_server;
        private readonly TimeProvider m_timeProvider;
        private IUserIdentity? m_savedOwnerIdentity;
        private UserTokenType m_ownerUserTokenType;
        private string? m_ownerClientUserId;
        private string? m_ownerClientApplicationUri;
        private double m_publishingInterval;
        private uint m_maxLifetimeCount;
        private uint m_maxKeepAliveCount;
        private uint m_maxNotificationsPerPublish;
        private bool m_publishingEnabled;
        private long m_publishTimerExpiry;
        private uint m_keepAliveCounter;
        private uint m_lifetimeCounter;
        private bool m_waitingForPublish;
        private bool m_isLate;
        private readonly SentMessageQueue m_messageQueue;

        /// <summary>The Session whose notification epoch the retained messages belong to.</summary>
        private ISession? m_notificationSession;

        /// <summary>The authorization epoch of the retained messages.</summary>
        private NotificationAuthorization? m_notificationAuthorization;
        private readonly List<NotificationMessage> m_publishMessages = [];
        private readonly List<RentedNotificationArrays> m_publishRentedItemArrays = [];
        private readonly Queue<QueuedEvent> m_publishEvents = new();
        private readonly Queue<MonitoredItemNotification> m_publishDataChanges = new();
        private readonly Queue<DiagnosticInfo> m_publishDataChangeDiagnostics = new();
        private readonly Dictionary<uint, LinkedListNode<IMonitoredItem>> m_monitoredItems;

        /// <summary>Exact generation claims for items that do not manage their own generation binding.</summary>
        private Dictionary<IMonitoredItem, NodeManagerGeneration?>? m_foreignItemGenerations;

        private readonly LinkedList<IMonitoredItem> m_itemsToCheck;
        private readonly LinkedList<IMonitoredItem> m_itemsToPublish;
        private readonly Lock m_readyIntakeLock = new();
        private List<ReadyCandidate> m_readyIntake = [];
        private List<ReadyCandidate> m_readyIntakeSpare = [];
        private readonly List<ReadyCandidate> m_readyCandidates = [];
        private bool m_recheckReadyCandidates;
        private int m_readinessInvalidated;
        private int m_signalingItemCount;
        private readonly NodeId m_diagnosticsId;
        private bool m_refreshInProgress;
        private bool m_expired;
        private bool m_transferInProgress;
        private bool m_expirationClaimed;
        private int m_deleted;
        private readonly Dictionary<uint, List<ITriggeredMonitoredItem>> m_itemsToTrigger;
        private readonly bool m_supportsDurable;
        private readonly ILogger m_logger;
    }

    /// <summary>
    /// Source-generated log messages for Subscription.
    /// </summary>
    internal static partial class SubscriptionLog
    {
        /// <summary>
        /// Logs that deleting monitored items for a subscription failed.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.Subscription + 0, Level = LogLevel.Error,
            Message = "Delete items for subscription failed.")]
        public static partial void DeleteItemsForSubscriptionFailed(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs the number of monitored items that could not be transferred.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.Subscription + 1, Level = LogLevel.Trace,
            Message = "Failed to transfer {Count} Monitored Items, " +
                "SubscriptionId={SubscriptionId}, SessionId={SessionId}")]
        public static partial void FailedToTransferCountMonitoredItems(
            this ILogger logger,
            int count,
            uint subscriptionId,
            NodeId? sessionId);

        /// <summary>
        /// Logs an invariant violation where monitored items were queued without available notifications.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.Subscription + 2, Level = LogLevel.Error,
            Message = "Oops! MonitoredItems queued but no notifications available. " +
                "SessionId={SessionId}, SubscriptionId={SubscriptionId}")]
        public static partial void OopsMonitoredItemsQueuedButNoNotificationsAvailable(
            this ILogger logger,
            NodeId? sessionId,
            uint subscriptionId);

        /// <summary>
        /// Logs that durable subscription setup was requested without a durable monitored item queue factory.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.Subscription + 3, Level = LogLevel.Error,
            Message = "SetSubscriptionDurable requested for subscription with id {SubscriptionId}, but no " +
                "IMonitoredItemQueueFactory that supports durable queues was registered")]
        public static partial void SetSubscriptionDurableRequestedForSubscription(
            this ILogger logger,
            uint subscriptionId);
    }
}
