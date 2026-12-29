// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Owns the diagnostics of one subscription and the diagnostics node that shows them.
    /// </summary>
    /// <remarks>
    /// The recorder's lock guards the fields of the diagnostics structure only. It is a leaf:
    /// it may be taken under the lock of the subscription, and the recorder itself runs nothing
    /// but the request to refresh the diagnostics nodes under it. The delegates passed to
    /// <see cref="Update"/> and <see cref="Read"/>, and so those of the public
    /// <see cref="Subscription.ReadDiagnostics"/>, also run under it. They must only
    /// use the diagnostics they are given and must not take another lock or call back into the
    /// subscription, whose lock comes before this one. The nodes are marked dirty inside the
    /// critical section, so a scan never sees the mark without the change.
    /// </remarks>
    internal sealed class SubscriptionDiagnosticsRecorder
    {
        /// <summary>
        /// Creates the recorder for the initial diagnostics of a subscription.
        /// </summary>
        /// <param name="server">The server whose diagnostics show the subscription.</param>
        /// <param name="diagnostics">The initial diagnostics; owned by the recorder from now on.</param>
        public SubscriptionDiagnosticsRecorder(
            IServerInternal server,
            SubscriptionDiagnosticsDataType diagnostics)
        {
            m_server = server;
            Diagnostics = diagnostics;
        }

        /// <summary>
        /// The live diagnostics. Its fields change under the lock of the recorder.
        /// </summary>
        public SubscriptionDiagnosticsDataType Diagnostics { get; }

        /// <summary>
        /// The node that shows the diagnostics, or a null NodeId when there is none.
        /// </summary>
        public NodeId NodeId { get; private set; }

        /// <summary>
        /// Creates the diagnostics node; called once while the subscription is constructed.
        /// </summary>
        public void CreateNode(ServerSystemContext systemContext)
        {
            NodeId = m_server.Diagnostics.CreateSubscriptionDiagnosticsAsync(
                systemContext,
                Diagnostics,
                OnUpdateDiagnostics).AsTask().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Deletes the diagnostics node of a deleted subscription.
        /// </summary>
        public async ValueTask DeleteNodeAsync(ISession session)
        {
            if (!NodeId.IsNull)
            {
                ServerSystemContext systemContext = m_server.DefaultSystemContext.Copy(session);
                await m_server.Diagnostics.DeleteSubscriptionDiagnosticsAsync(
                    systemContext, NodeId, CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Moves the diagnostics node from the session that lost the subscription to the one
        /// that owns it now. The structure is not changed; see <see cref="SetSession"/>.
        /// </summary>
        public void RelinkNode(NodeId sourceSessionId, NodeId destinationSessionId)
        {
            if (m_server.TryGetDiagnostics() is ServerDiagnosticsService serverDiagnostics)
            {
                serverDiagnostics.RelinkSubscriptionDiagnostics(
                    NodeId,
                    sourceSessionId,
                    destinationSessionId);
            }
        }

        /// <summary>
        /// Applies an update to the diagnostics under the lock.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="update"/> is <c>null</c>.</exception>
        public void Update(Action<SubscriptionDiagnosticsDataType> update)
        {
            if (update == null)
            {
                throw new ArgumentNullException(nameof(update));
            }

            lock (m_lock)
            {
                update.Invoke(Diagnostics);
                MarkDirty();
            }
        }

        /// <summary>
        /// Reads a value derived from the diagnostics under the lock.
        /// </summary>
        /// <typeparam name="TResult">The type of the value produced.</typeparam>
        /// <exception cref="ArgumentNullException"><paramref name="read"/> is <c>null</c>.</exception>
        public TResult Read<TResult>(Func<SubscriptionDiagnosticsDataType, TResult> read)
        {
            if (read == null)
            {
                throw new ArgumentNullException(nameof(read));
            }

            lock (m_lock)
            {
                return read.Invoke(Diagnostics);
            }
        }

        /// <summary>
        /// Records the session that owns the subscription, or a null NodeId for none.
        /// </summary>
        public void SetSession(NodeId sessionId)
        {
            lock (m_lock)
            {
                Diagnostics.SessionId = sessionId;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records an expiry of the publishing timer.
        /// </summary>
        /// <param name="lifetimeCount">The lifetime counter after the expiry.</param>
        /// <param name="enteredLate">Whether the subscription entered the LATE state.</param>
        public void RecordPublishTimerExpired(uint lifetimeCount, bool enteredLate)
        {
            lock (m_lock)
            {
                if (enteredLate)
                {
                    Diagnostics.LatePublishRequestCount++;
                }
                Diagnostics.CurrentLifetimeCount = lifetimeCount;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records the value of the keep-alive counter.
        /// </summary>
        public void SetKeepAliveCount(uint keepAliveCount)
        {
            lock (m_lock)
            {
                Diagnostics.CurrentKeepAliveCount = keepAliveCount;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records the value of the lifetime counter.
        /// </summary>
        public void SetLifetimeCount(uint lifetimeCount)
        {
            lock (m_lock)
            {
                Diagnostics.CurrentLifetimeCount = lifetimeCount;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records a Publish request handled by the subscription.
        /// </summary>
        public void RecordPublishRequest()
        {
            lock (m_lock)
            {
                Diagnostics.PublishRequestCount++;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records the number of messages the client has not acknowledged.
        /// </summary>
        public void SetUnacknowledgedMessageCount(uint messageCount)
        {
            lock (m_lock)
            {
                Diagnostics.UnacknowledgedMessageCount = messageCount;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records the sequence number of the next message.
        /// </summary>
        public void SetNextSequenceNumber(uint nextSequenceNumber)
        {
            lock (m_lock)
            {
                Diagnostics.NextSequenceNumber = nextSequenceNumber;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records the notifications put into a message.
        /// </summary>
        public void RecordNotifications(uint dataChangeCount, uint eventCount, uint notificationCount)
        {
            lock (m_lock)
            {
                Diagnostics.DataChangeNotificationsCount += dataChangeCount;
                Diagnostics.EventNotificationsCount += eventCount;
                Diagnostics.NotificationsCount += notificationCount;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records messages that were discarded before the client acknowledged them.
        /// </summary>
        public void RecordDiscardedMessages(uint messageCount)
        {
            lock (m_lock)
            {
                Diagnostics.DiscardedMessageCount += messageCount;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records a Republish request.
        /// </summary>
        public void RecordRepublishRequest()
        {
            lock (m_lock)
            {
                Diagnostics.RepublishRequestCount++;
                Diagnostics.RepublishMessageRequestCount++;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records a message returned by Republish.
        /// </summary>
        public void RecordRepublishedMessage()
        {
            lock (m_lock)
            {
                Diagnostics.RepublishMessageCount++;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records the parameters set by ModifySubscription.
        /// </summary>
        public void RecordModified(
            double publishingInterval,
            uint maxKeepAliveCount,
            uint maxLifetimeCount,
            uint maxNotificationsPerPublish,
            byte priority)
        {
            lock (m_lock)
            {
                Diagnostics.ModifyCount++;
                Diagnostics.PublishingInterval = publishingInterval;
                Diagnostics.MaxKeepAliveCount = maxKeepAliveCount;
                Diagnostics.MaxLifetimeCount = maxLifetimeCount;
                Diagnostics.Priority = priority;
                Diagnostics.MaxNotificationsPerPublish = maxNotificationsPerPublish;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records the lifetime set when the subscription became durable.
        /// </summary>
        public void RecordDurable(uint maxLifetimeCount)
        {
            lock (m_lock)
            {
                Diagnostics.ModifyCount++;
                Diagnostics.MaxLifetimeCount = maxLifetimeCount;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records that publishing was enabled or disabled.
        /// </summary>
        public void RecordPublishingMode(bool publishingEnabled)
        {
            lock (m_lock)
            {
                Diagnostics.PublishingEnabled = publishingEnabled;

                if (publishingEnabled)
                {
                    Diagnostics.EnableCount++;
                }
                else
                {
                    Diagnostics.DisableCount++;
                }
                MarkDirty();
            }
        }

        /// <summary>
        /// Records an overflow of the queue of a monitored item.
        /// </summary>
        public void RecordQueueOverflow()
        {
            lock (m_lock)
            {
                Diagnostics.MonitoringQueueOverflowCount++;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records an EventQueueOverflowEventType event of a monitored item (OPC 10000-5 §12.15).
        /// </summary>
        public void RecordEventQueueOverflow()
        {
            lock (m_lock)
            {
                Diagnostics.EventQueueOverflowCount++;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records a monitored item that was added.
        /// </summary>
        public void RecordItemAdded(MonitoringMode monitoringMode)
        {
            lock (m_lock)
            {
                if (monitoringMode == MonitoringMode.Disabled)
                {
                    Diagnostics.DisabledMonitoredItemCount++;
                }
                Diagnostics.MonitoredItemCount++;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records a monitored item that was removed.
        /// </summary>
        public void RecordItemRemoved(MonitoringMode monitoringMode)
        {
            lock (m_lock)
            {
                if (monitoringMode == MonitoringMode.Disabled)
                {
                    Diagnostics.DisabledMonitoredItemCount--;
                }
                Diagnostics.MonitoredItemCount--;
                MarkDirty();
            }
        }

        /// <summary>
        /// Records a change of the monitoring mode of an item.
        /// </summary>
        public void RecordMonitoringModeChanged(MonitoringMode oldMode, MonitoringMode newMode)
        {
            if (newMode == oldMode)
            {
                return;
            }

            lock (m_lock)
            {
                if (newMode == MonitoringMode.Disabled)
                {
                    Diagnostics.DisabledMonitoredItemCount++;
                }
                else if (oldMode == MonitoringMode.Disabled)
                {
                    Diagnostics.DisabledMonitoredItemCount--;
                }
                MarkDirty();
            }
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
            lock (m_lock)
            {
                value = Variant.FromStructure(Diagnostics, copy: true);
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Marks the diagnostics nodes dirty so the next scan refreshes them.
        /// </summary>
        /// <remarks>
        /// The caller holds the lock. Sets a flag consumed by the read paths and the periodic
        /// scan timer; it does not perform a scan.
        /// </remarks>
        private void MarkDirty()
        {
            m_server?.TryGetDiagnostics()?.ForceDiagnosticsScan();
        }

        private readonly Lock m_lock = new();
        private readonly IServerInternal m_server;
    }
}
