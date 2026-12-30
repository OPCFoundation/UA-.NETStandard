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
            m_notificationEpoch = NotificationEpoch.Capture(session);
            m_owner = new SubscriptionOwnerIdentity(session);
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_logger = server.Telemetry.CreateLogger<Subscription>();
            m_maxNotificationsPerPublish = maxNotificationsPerPublish;
            Priority = priority;
            m_messageQueue = new SentMessageQueue(
                () => Id,
                maxMessageCount,
                m_server.TryGetSubscriptionStore() as ISubscriptionRetransmissionStore,
                m_logger);
            m_supportsDurable = m_server.MonitoredItemQueueFactory.SupportsDurableQueues;
            IsDurable = false;

            m_items = new SubscriptionItemTable(new MonitoredItemClaims(server, this));

            m_diagnostics = new SubscriptionDiagnosticsRecorder(server, new SubscriptionDiagnosticsDataType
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
            });

            m_batch = new NotificationBatch(server, m_messageQueue, m_diagnostics, m_valuePublications, m_logger);

            //Per OPC UA spec Part 4 Section 5.13.1.2, the server must send a message (notification or keep-alive)
            //at the end of the first publishing cycle to inform the client the subscription is operational
            //So we initialize the keep-alive counter to maxKeepAliveCount to force a message at the end of the first publish cycle
            m_cycle = new PublishingCycle(
                GetTimeProvider(server, timeProvider),
                m_diagnostics,
                publishingInterval,
                maxLifetimeCount,
                maxKeepAliveCount,
                publishingEnabled,
                lifetimeCount: 0,
                keepAliveCount: maxKeepAliveCount);

            m_diagnostics.CreateNode(m_server.DefaultSystemContext.Copy(session));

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
                        !Items.Contains(link.Key))
                    {
                        continue;
                    }

                    TriggeringLinkTable.LinkEdit edit = Items.Links.Edit(link.Key);
                    foreach (uint linkedItemId in link.Value)
                    {
                        if (Items.TryGet(linkedItemId, out IMonitoredItem? linkedItem) &&
                            !edit.TryAdd(linkedItem))
                        {
                            break;
                        }
                    }
                    edit.Complete();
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
            Session = null!;
            Id = storedSubscription.Id;
            m_maxNotificationsPerPublish = storedSubscription.MaxNotificationsPerPublish;
            bool publishingEnabled = storedSubscription is not IStoredSubscriptionState storedState || storedState.PublishingEnabled;
            Priority = storedSubscription.Priority;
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
            m_owner = new SubscriptionOwnerIdentity(storedSubscription);

            m_items = new SubscriptionItemTable(new MonitoredItemClaims(server, this));

            m_diagnostics = new SubscriptionDiagnosticsRecorder(server, new SubscriptionDiagnosticsDataType
            {
                SubscriptionId = Id,
                Priority = Priority,
                PublishingInterval = storedSubscription.PublishingInterval,
                MaxKeepAliveCount = storedSubscription.MaxKeepaliveCount,
                MaxLifetimeCount = storedSubscription.MaxLifetimeCount,
                MaxNotificationsPerPublish = m_maxNotificationsPerPublish,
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
            });

            m_batch = new NotificationBatch(server, m_messageQueue, m_diagnostics, m_valuePublications, m_logger);
            m_cycle = new PublishingCycle(
                GetTimeProvider(server, timeProvider),
                m_diagnostics,
                storedSubscription.PublishingInterval,
                storedSubscription.MaxLifetimeCount,
                storedSubscription.MaxKeepaliveCount,
                publishingEnabled,
                storedSubscription.LifetimeCounter,
                keepAliveCount: 0);

            m_diagnostics.CreateNode(m_server.DefaultSystemContext.Copy());

            TraceState(LogLevel.Information, TraceStateId.Config, "RESTORED");
        }

        private static TimeProvider GetTimeProvider(IServerInternal server, TimeProvider? timeProvider)
        {
            return timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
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
                    m_valuePublications.End();
                    foreach (IMonitoredItem monitoredItem in Items.RemoveAll())
                    {
                        monitoredItem.Dispose();
                    }
                    MessageQueue.Clear();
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
            => Session != null ? Session.EffectiveIdentity : m_owner.SavedIdentity!;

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
        /// properties. The callback runs under the diagnostics lock, so it must only use the
        /// diagnostics and must not take another lock or call back into the subscription. The
        /// diagnostic nodes are marked dirty inside the critical section; the old
        /// <c>DiagnosticsWriteLock</c> getter did that outside the lock it then returned.
        /// </remarks>
        /// <param name="update">The mutation to apply to the diagnostics.</param>
        /// <exception cref="ArgumentNullException">Thrown if update is null.</exception>
        internal void UpdateDiagnostics(Action<SubscriptionDiagnosticsDataType> update)
        {
            m_diagnostics.Update(update);
        }

        /// <summary>
        /// Reads a value derived from the subscription diagnostics while holding the
        /// subscription's diagnostics lock.
        /// </summary>
        /// <remarks>
        /// The callback runs under the diagnostics lock: it must only read the diagnostics and
        /// must not take another lock or use other members of the subscription, whose lock
        /// comes before this one. Do not let the diagnostics object itself escape the callback:
        /// once the lock is released, any field read from it is unsynchronized.
        /// </remarks>
        /// <typeparam name="TResult">The type of the value produced.</typeparam>
        /// <param name="read">The projection applied to the diagnostics.</param>
        /// <exception cref="ArgumentNullException">Thrown if read is null.</exception>
        public TResult ReadDiagnostics<TResult>(
            Func<SubscriptionDiagnosticsDataType, TResult> read)
        {
            return m_diagnostics.Read(read);
        }

        /// <summary>
        /// Gets the current diagnostics for the subscription.
        /// </summary>
        public SubscriptionDiagnosticsDataType Diagnostics => m_diagnostics.Diagnostics;

        /// <summary>
        /// The publishing rate for the subscription.
        /// </summary>
        public double PublishingInterval
        {
            get
            {
                lock (m_lock)
                {
                    return Cycle.PublishingInterval;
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
                    return Items.Count;
                }
            }
        }

        /// <summary>
        /// The number of triggering links of the subscription.
        /// </summary>
        internal int TriggeringLinkCount
        {
            get
            {
                lock (m_lock)
                {
                    return Items.Links.Count;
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
                return Items.Items.Any(monitoredItem =>
                    !MonitoredItemBinding.IsDetached(monitoredItem) &&
                    IsOwnedBy(monitoredItem, nodeManager));
            }
        }

        /// <inheritdoc/>
        bool ISubscriptionMonitoredItemLifecycle.ContainsMonitoredItem(
            IMonitoredItem monitoredItem)
        {
            lock (m_lock)
            {
                return Items.TryGet(monitoredItem.Id, out IMonitoredItem? current) &&
                    ReferenceEquals(current, monitoredItem);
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
                Items.AddExternal(monitoredItem);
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
                    subscription.Items.RemoveExternal(m_item);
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
                monitoredItems = Items.ToList();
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
            m_valuePublications.End();

            try
            {
                TraceState(LogLevel.Information, TraceStateId.Deleted, "DELETED");

                // detach the monitored items from the subscription.
                List<IMonitoredItem> monitoredItems;
                lock (m_lock)
                {
                    monitoredItems = Items.RemoveAll();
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

            await m_diagnostics.DeleteNodeAsync(Session).ConfigureAwait(false);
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

                if (!Cycle.TryEndCycle(publishRequestQueued, out PublishingState state))
                {
                    if (state == PublishingState.Expired)
                    {
                        TraceState(LogLevel.Information, TraceStateId.Deleted, "EXPIRED");
                    }
                    return state;
                }

                // check for monitored items.
                if (Cycle.PublishingEnabled && Session != null)
                {
                    Items.PromoteReady();

                    if (Items.ToPublishCount > 0 ||
                        MessageQueue.LastSentMessage < MessageQueue.SentCount)
                    {
                        Cycle.WaitingForPublish = true;
                        return PublishingState.NotificationsAvailable;
                    }
                }

                // check if keep alive expired.
                if (Cycle.IsKeepAliveDue)
                {
                    Cycle.WaitingForPublish = true;
                    return PublishingState.NotificationsAvailable;
                }

                // do nothing.
                return PublishingState.Idle;
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemReadySink.OnMonitoredItemReady(
            IMonitoredItem monitoredItem,
            uint monitoredItemId,
            bool readyToReport)
        {
            m_items.OnItemReady(monitoredItem, monitoredItemId, readyToReport);
        }

        /// <inheritdoc/>
        void IMonitoredItemReadySink.OnMonitoredItemReadinessInvalidated()
        {
            m_items.OnReadinessInvalidated();
        }

        /// <summary>
        /// The ApplicationUri of the client that owns the subscription, also known
        /// while the subscription is abandoned or restored without a session.
        /// </summary>
        internal string? OwnerClientApplicationUri
            => Session?.ClientApplicationUri ?? m_owner.ClientApplicationUri;

        /// <inheritdoc/>
        internal bool IsTransferIdentityCompatible(ISession targetSession)
        {
            if (targetSession == null)
            {
                throw new ArgumentNullException(nameof(targetSession));
            }

            return m_owner.IsTransferCompatible(Session, targetSession);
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
                monitoredItems = Items.ToList();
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
                        DeferInitialValues = sendInitialValues,
                        Committed = []
                    },
                    cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var transferOptions = new MonitoredItemTransferOptions { Committed = [] };
                var fallbackTransaction = new ResendStateTransferTransaction(
                    monitoredItems,
                    transferOptions);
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
                        transferOptions,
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
                        m_subscription.m_valuePublications.End(StatusCodes.BadInvalidState);
                    });
                }

                m_subscription.m_diagnostics.RelinkNode(
                    m_sourceSession?.Id ?? default,
                    m_destinationSession.Id);
                m_subscription.m_diagnostics.SetSession(m_destinationSession.Id);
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

                    m_subscription.m_diagnostics.RelinkNode(
                        m_destinationSession.Id,
                        m_sourceSession?.Id ?? default);
                    m_subscription.m_diagnostics.SetSession(m_sourceSession?.Id ?? default);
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

            /// <summary>
            /// Tells the node managers of the monitored items that the transfer is committed.
            /// </summary>
            /// <param name="cancellationToken">The token of the request.</param>
            public ValueTask NotifyCommittedAsync(CancellationToken cancellationToken)
            {
                return m_monitoredItemTransaction?.NotifyCommittedAsync(cancellationToken) ?? default;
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
            /// <param name="options">The options the node managers get.</param>
            public ResendStateTransferTransaction(
                IList<IMonitoredItem> monitoredItems,
                MonitoredItemTransferOptions options)
            {
                m_monitoredItems = monitoredItems;
                m_options = options;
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
            /// Runs what the node managers deferred until the transfer is committed.
            /// </summary>
            /// <param name="cancellationToken">The token of the request.</param>
            public ValueTask NotifyCommittedAsync(CancellationToken cancellationToken)
            {
                return m_options.NotifyCommittedAsync(cancellationToken);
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
            private readonly MonitoredItemTransferOptions m_options;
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
                    Owner.Update(sourceSession);
                }
            }

            m_diagnostics.SetSession(sourceSession?.Id ?? default);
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
                foreach (IMonitoredItem monitoredItem in Items.ToList())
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
                    Owner.Save(closingSession);
                    if (!m_diagnostics.NodeId.IsNull)
                    {
                        m_diagnostics.RelinkNode(closingSession.Id, default);
                    }
                    Session = null!;
                    m_valuePublications.End();
                });
            }

            m_diagnostics.SetSession(default);
            return true;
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

            var epoch = NotificationEpoch.Capture(session);
            if (m_notificationEpoch.IsReplacedBy(epoch))
            {
                MessageQueue.InvalidateAuthorization();
                foreach (IMonitoredItem item in Items.Items)
                {
                    MonitoredItemBinding.Find(item)?.EnsureNotificationAuthorization();
                }
                m_diagnostics.SetUnacknowledgedMessageCount(0);
            }
            m_notificationEpoch = epoch;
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
        /// Runs an operation unless the subscription belongs to another subscriber by now, or the grants of its
        /// subscriber have changed. Neither can happen before the operation has ended.
        /// </summary>
        /// <param name="subscriber">The context of the subscriber the operation is meant for.</param>
        /// <param name="operation">The operation, which may lock a monitored item, as a publish does.</param>
        /// <returns>What the operation returns, or <c>false</c> when it did not run.</returns>
        internal bool TryRunFor(OperationContext subscriber, Func<bool> operation)
        {
            lock (m_lock)
            {
                if (!ReferenceEquals(Session, subscriber.Session))
                {
                    return false;
                }
                // a session that no SessionManager created has no grants that could change.
                return Opc.Ua.Server.Session.Resolve(Session) is not { } session
                    ? operation()
                    : session.ExecuteNotificationOperation(() =>
                        ReferenceEquals(session.NotificationAuthorization, subscriber.NotificationAuthorization) &&
                        operation());
            }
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
            m_diagnostics.RecordQueueOverflow();
        }

        /// <summary>
        /// Update the event queue overflow count when a monitored item reports an
        /// EventQueueOverflowEventType event (OPC 10000-5 §12.15).
        /// </summary>
        void ISubscriptionPublishPipeline.EventQueueOverflowHandler()
        {
            m_diagnostics.RecordEventQueueOverflow();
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
            Cycle.ResetLifetime();

            if (MessageQueue.TryAcknowledge(sequenceNumber))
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
                    m_diagnostics.RecordPublishRequest();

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

                    m_diagnostics.SetUnacknowledgedMessageCount((uint)availableSequenceNumbers.Count);
                }
                finally
                {
                    // clear counters on success.
                    if (message != null)
                    {
                        // TraceState(LogLevel.Trace, TraceStateId.Items, Utils.Format("PUBLISH #{0}", message.SequenceNumber));
                        Cycle.OnMessagePublished(moreNotifications);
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
                m_valuePublications.End();

                message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
                message.SequenceNumber = MessageQueue.AssignSequenceNumber();
                message.PublishTime = DateTimeUtc.Now;

                m_diagnostics.SetNextSequenceNumber(MessageQueue.NextSequenceNumber);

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
                message.SequenceNumber = MessageQueue.AssignSequenceNumber();
                message.PublishTime = DateTimeUtc.Now;

                m_diagnostics.SetNextSequenceNumber(MessageQueue.NextSequenceNumber);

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
            bool keepAliveIfNoData = Cycle.IsKeepAliveDue;

            // The publish timer only moves ready monitored items to the publish list while a
            // Session owns the subscription. Values queued while it was abandoned (durable
            // subscriptions, TransferSubscriptions) are still in the check list when the first
            // Publish after the transfer arrives with the keep-alive already due. A keep-alive
            // is only sent when no notifications are available (OPC 10000-4 §5.14.1.1).
            if (keepAliveIfNoData && Cycle.PublishingEnabled && Items.ToPublishCount == 0)
            {
                Items.PromoteReady();
            }

            List<uint> availableSequenceNumberList = [];

            moreNotifications = false;

            // OPC 10000-4 §5.14.1.2: while PublishingEnabled is FALSE a Publish request only
            // yields a keep-alive. Messages already built for a previous Publish stay queued
            // until publishing is enabled again.
            NotificationMessage? queuedMessage = Cycle.PublishingEnabled
                ? MessageQueue.TryDequeueQueued(
                    availableSequenceNumberList,
                    Items.ToPublishCount > 0,
                    out moreNotifications,
                    out lease)
                : null;
            if (queuedMessage != null)
            {
                Cycle.WaitingForPublish = moreNotifications;

                // TraceState(LogLevel.Trace, TraceStateId.Items, "PUBLISH QUEUED MESSAGE");
                availableSequenceNumbers = availableSequenceNumberList;
                return queuedMessage;
            }

            List<NotificationMessage> messages = Batch.Messages;
            Batch.ClearMessages();

            if (Cycle.PublishingEnabled)
            {
                DateTime start1 = DateTime.UtcNow;

                Batch.Collect(context, Items, m_maxNotificationsPerPublish);

                // check for missing notifications.
                if (!keepAliveIfNoData && messages.Count == 0)
                {
                    m_logger.OopsMonitoredItemsQueuedButNoNotificationsAvailable(SessionId, Id);

                    Cycle.WaitingForPublish = false;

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
            }

            if (messages.Count == 0)
            {
                // create a keep alive message.
                var message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
                message.PublishTime = DateTimeUtc.Now;

                // Messages held back while publishing is disabled are sent next, so the
                // keep-alive carries the first of them as the next sequence number and
                // only advertises the messages already sent for republish.
                message.SequenceNumber = MessageQueue.KeepAliveSequenceNumber;
                MessageQueue.FillAvailableSequenceNumbers(availableSequenceNumberList);

                // the keep-alive is not retained: the response is its only owner.
                lease = new NotificationMessageLease(message);

                // TraceState(LogLevel.Trace, TraceStateId.Items, "PUBLISH KEEPALIVE");
                availableSequenceNumbers = availableSequenceNumberList;
                return message;
            }

            NotificationMessage newMessage = MessageQueue.Enqueue(
                messages,
                availableSequenceNumberList,
                out moreNotifications,
                out uint discardedMessageCount,
                out NotificationMessageLease newLease,
                Batch.RentedArrays);
            lease = newLease;
            Batch.ClearMessages();
            moreNotifications |= Items.ToPublishCount > 0;

            if (discardedMessageCount > 0)
            {
                // Messages dropped unsent on overflow or evicted from the retransmission queue
                // were discarded before the client acknowledged them (Part 5
                // SubscriptionDiagnosticsDataType). The UnacknowledgedMessageCount is recomputed
                // from the queue by Publish.
                m_diagnostics.RecordDiscardedMessages(discardedMessageCount);
            }

            Cycle.WaitingForPublish = moreNotifications;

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
                return ExecuteNotificationOperation(MessageQueue.AvailableSequenceNumbersForRetransmission);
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
            Cycle.ResetLifetime();

            m_diagnostics.RecordRepublishRequest();

            if (!NotificationAuthorization.IsCurrent(Session, context.NotificationAuthorization))
            {
                throw new ServiceResultException(StatusCodes.BadMessageNotAvailable);
            }

            NotificationMessage? sentMessage = MessageQueue.FindForRepublish(retransmitSequenceNumber);
            if (sentMessage != null)
            {
                if (!NotificationAuthorization.IsCurrent(Session, context.NotificationAuthorization))
                {
                    EnsureNotificationAuthorization();
                    throw new ServiceResultException(StatusCodes.BadMessageNotAvailable);
                }
                m_diagnostics.RecordRepublishedMessage();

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
                Cycle.ResetLifetime();

                Cycle.Modify(publishingInterval, maxLifetimeCount, maxKeepAliveCount);
                m_maxNotificationsPerPublish = maxNotificationsPerPublish;

                // update priority.
                Priority = priority;

                m_diagnostics.RecordModified(
                    publishingInterval,
                    maxKeepAliveCount,
                    maxLifetimeCount,
                    m_maxNotificationsPerPublish,
                    priority);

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
                Cycle.ResetLifetime();

                Cycle.SetPublishingEnabled(publishingEnabled);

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
                Cycle.ResetLifetime();

                // look up triggering item.

                if (!Items.TryGet(triggeringItemId, out IMonitoredItem? triggeringItem))
                {
                    throw new ServiceResultException(StatusCodes.BadMonitoredItemIdInvalid);
                }

                // remove old links.
                TriggeringLinkTable.LinkEdit links = Items.Links.Edit(triggeringItemId);
                for (int ii = 0; ii < linksToRemove.Count; ii++)
                {
                    removeResultList.Add(StatusCodes.Good);

                    if (!links.Remove(linksToRemove[ii]))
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

                // add new links.
                for (int ii = 0; ii < linksToAdd.Count; ii++)
                {
                    addResultList.Add(StatusCodes.Good);

                    if (!Items.TryGet(linksToAdd[ii], out IMonitoredItem? triggeredItem))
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

                    if (!links.TryAdd(triggeredItem))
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

                    // update diagnostics.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        addDiagnosticInfoList!.Add(null!);
                    }
                }

                // The trigger flag is only consumed while the item has links, so it can still
                // carry a notification queued before the first link existed.
                if (links.Complete())
                {
                    // OPC 10000-4 §5.13.1.6: the first trigger occurs when the first
                    // notification is queued for the triggering item after the link was
                    // created, so discard a flag left over from before the first link.
                    triggeringItem.IsReadyToTrigger = false;
                }

                // the links changed: look at the triggering item at the next publish timer.
                Items.MarkReadyCandidate(triggeringItem);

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
            double publishingInterval;

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                Cycle.ResetLifetime();
                publishingInterval = Cycle.PublishingInterval;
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
                    publishingInterval,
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

                                Items.Add(monitoredItem);
                                countChange?.Increment();

                                errors[ii] = monitoredItem.GetCreateResult(out result);

                                // e.g. per-clause EventFilterResult for a partially valid filter.
                                if (filterResults[ii] != null && result.FilterResult.IsNull)
                                {
                                    result.FilterResult = new ExtensionObject(filterResults[ii]);
                                }

                                m_diagnostics.RecordItemAdded(itemsToCreate[ii].MonitoringMode);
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

            bool validItems = false;

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                Cycle.ResetLifetime();

                for (int ii = 0; ii < count; ii++)
                {
                    filterResults.Add(null!);

                    if (!Items.TryGet(itemsToModify[ii].MonitoredItemId, out IMonitoredItem? monitoredItem))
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

                    monitoredItems.Add(monitoredItem);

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

                    if (ServiceResult.IsGood(error))
                    {
                        // a new filter or sampling interval can change when the item is ready.
                        Items.MarkReadyCandidate(monitoredItems[ii]);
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
            var originalMonitoringModes = new MonitoringMode[count];

            bool validItems = false;
            HashSet<uint>? deletedTriggeredTargets = null;

            lock (m_lock)
            {
                // check session.
                VerifySession(context);

                // clear lifetime counter.
                Cycle.ResetLifetime();

                for (int ii = 0; ii < count; ii++)
                {
                    if (!Items.Remove(
                        monitoredItemIds[ii],
                        ref deletedTriggeredTargets,
                        out IMonitoredItem? monitoredItem))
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

                    monitoredItems.Add(monitoredItem);

                    countChange?.Decrement();

                    originalMonitoringModes[ii] = monitoredItem.MonitoringMode;

                    errors.Add(null!);
                    validItems = true;

                    // update diagnostics.
                    if ((context.DiagnosticsMask & DiagnosticsMasks.OperationAll) != 0)
                    {
                        diagnosticInfos!.Add(null!);
                    }
                }

                if (validItems)
                {
                    Items.CompleteRemoval(deletedTriggeredTargets);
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
                        m_diagnostics.RecordItemRemoved(originalMonitoringModes[ii]);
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
                Cycle.ResetLifetime();

                for (int ii = 0; ii < count; ii++)
                {
                    if (!Items.TryGet(monitoredItemIds[ii], out IMonitoredItem? monitoredItem))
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
                        m_diagnostics.RecordMonitoringModeChanged(
                            originalMonitoringModes[ii],
                            monitoringMode);

                        // values a SAMPLING item kept are reported once it is REPORTING.
                        Items.MarkReadyCandidate(monitoredItems[ii]);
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
                if (!Items.Contains(monitoredItemId))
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
                foreach (IMonitoredItem monitoredItem in Items.Items)
                {
                    if (monitoredItem.EventItem is { } eventMonitoredItem &&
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
                if (Items.TryGet(monitoredItemId, out IMonitoredItem? monitoredItem))
                {
                    if (monitoredItem.EventItem is { } eventMonitoredItem &&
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

                e.SetChildValue(systemContext, BrowseNames.SourceNode, m_diagnostics.NodeId, false);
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

                    e.SetChildValue(systemContext, BrowseNames.SourceNode, m_diagnostics.NodeId, false);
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
                Cycle.ResetLifetime();

                Cycle.SetDurableLifetime(maxLifetimeCount);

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
                uint[] serverHandleList = new uint[Items.Count];
                uint[] clientHandleList = new uint[Items.Count];

                int ii = 0;

                foreach (IMonitoredItem monitoredItem in Items.Items)
                {
                    serverHandleList[ii] = monitoredItem.Id;
                    clientHandleList[ii] = monitoredItem.ClientHandle;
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

            foreach (IMonitoredItem monitoredItem in Items.Items)
            {
                monitoredItemsToStore.Add(monitoredItem.ToStorableMonitoredItem());
            }

            return new StoredSubscription
            {
                SentMessages = MessageQueue.CreateSnapshot(),
                Id = Id,
                SequenceNumber = MessageQueue.NextSequenceNumber,
                LastSentMessage = MessageQueue.LastSentMessage,
                LifetimeCounter = Cycle.LifetimeCount,
                MaxKeepaliveCount = Cycle.MaxKeepAliveCount,
                MaxLifetimeCount = Cycle.MaxLifetimeCount,
                MaxMessageCount = MessageQueue.MaxMessageCount,
                MaxNotificationsPerPublish = m_maxNotificationsPerPublish,
                Priority = Priority,
                PublishingInterval = PublishingInterval,
                UserIdentityToken = EffectiveIdentity?.TokenHandler.Token!,
                PublishingEnabled = Cycle.PublishingEnabled,
                OwnerClientApplicationUri = Owner.ClientApplicationUri,
                MonitoredItems = monitoredItemsToStore,
                TriggeringLinks = Items.Links.ToStorable(),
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
                    m_owner.SavedIdentity!,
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

                        Items.Add(monitoredItem);

                        m_diagnostics.RecordItemAdded(monitoredItem.MonitoringMode);
                    }
                }
            }

            TraceState(LogLevel.Information, TraceStateId.Items, "ITEMS RESTORED");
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
            double publishingInterval;
            uint maxKeepAliveCount;
            uint maxLifetimeCount;
            uint keepAliveCount;
            uint lifetimeCount;
            lock (m_lock)
            {
                sequenceNumber = MessageQueue.NextSequenceNumber;
                itemsToCheck = Items.ToCheckCount;
                monitoredItems = Items.Count;
                itemsToPublish = Items.ToPublishCount;
                sentMessages = MessageQueue.SentCount;
                publishingEnabled = Cycle.PublishingEnabled;
                waitingForPublish = Cycle.WaitingForPublish;
                publishingInterval = Cycle.PublishingInterval;
                maxKeepAliveCount = Cycle.MaxKeepAliveCount;
                maxLifetimeCount = Cycle.MaxLifetimeCount;
                keepAliveCount = Cycle.KeepAliveCount;
                lifetimeCount = Cycle.LifetimeCount;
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
                        publishingInterval,
                        maxKeepAliveCount,
                        maxLifetimeCount,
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
                        keepAliveCount,
                        lifetimeCount,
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

        /// <summary>
        /// The monitored items; only used while <see cref="m_lock"/> is held.
        /// </summary>
        /// <remarks>
        /// This property and the ones below assert the lock in debug builds. The fields behind them
        /// are used directly only where the lock is not needed or must not be taken: in the
        /// constructors, while stored state is loaded before the subscription is in use, for the
        /// ready signals that a monitored item sends under its own lock, and to read the identity
        /// of the owner for callers that do not hold the lock.
        /// </remarks>
        private SubscriptionItemTable Items
        {
            get
            {
                Debug.Assert(m_lock.IsHeldByCurrentThread);
                return m_items;
            }
        }

        /// <summary>
        /// The publishing timer and its counters; only used while <see cref="m_lock"/> is held.
        /// </summary>
        private PublishingCycle Cycle
        {
            get
            {
                Debug.Assert(m_lock.IsHeldByCurrentThread);
                return m_cycle;
            }
        }

        /// <summary>
        /// The identity of the owner; only used while <see cref="m_lock"/> is held.
        /// </summary>
        private SubscriptionOwnerIdentity Owner
        {
            get
            {
                Debug.Assert(m_lock.IsHeldByCurrentThread);
                return m_owner;
            }
        }

        /// <summary>
        /// The notifications of the current publish pass; only used while <see cref="m_lock"/> is held.
        /// </summary>
        private NotificationBatch Batch
        {
            get
            {
                Debug.Assert(m_lock.IsHeldByCurrentThread);
                return m_batch;
            }
        }

        /// <summary>
        /// The messages retained for retransmission; only used while <see cref="m_lock"/> is held.
        /// </summary>
        private SentMessageQueue MessageQueue
        {
            get
            {
                Debug.Assert(m_lock.IsHeldByCurrentThread);
                return m_messageQueue;
            }
        }

        /// <summary>
        /// Guards the owner session, the transfer, expiry and refresh flags, and the state of
        /// the collaborators that have no lock of their own: <see cref="SubscriptionItemTable"/>
        /// with its <see cref="TriggeringLinkTable"/> and <see cref="MonitoredItemClaims"/>,
        /// <see cref="PublishingCycle"/>, <see cref="NotificationBatch"/>,
        /// <see cref="SubscriptionOwnerIdentity"/> and <see cref="SentMessageQueue"/>.
        /// </summary>
        /// <remarks>
        /// <see cref="SubscriptionRegistry"/> records the locks that are taken before this one.
        /// Taken after it are, in this order, the notification boundary of the session, the lock
        /// of a monitored item, and the ready intake lock of <see cref="SubscriptionItemTable"/>.
        /// The lock of <see cref="SubscriptionDiagnosticsRecorder"/> is a leaf that may be taken
        /// under any of them. A monitored item calls back under its own lock, so what it calls
        /// (the ready signal, the diagnostics, <see cref="ValuePublicationTracker"/>) must not
        /// take this lock.
        /// </remarks>
        private readonly Lock m_lock = new();
        private readonly SubscriptionDiagnosticsRecorder m_diagnostics;
        private readonly IServerInternal m_server;
        private readonly PublishingCycle m_cycle;
        private readonly SubscriptionOwnerIdentity m_owner;
        private uint m_maxNotificationsPerPublish;
        private readonly SentMessageQueue m_messageQueue;

        /// <summary>The epoch the retained messages belong to.</summary>
        private NotificationEpoch m_notificationEpoch;
        private readonly NotificationBatch m_batch;
        private readonly SubscriptionItemTable m_items;
        private bool m_refreshInProgress;
        private bool m_expired;
        private bool m_transferInProgress;
        private bool m_expirationClaimed;
        private int m_deleted;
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
