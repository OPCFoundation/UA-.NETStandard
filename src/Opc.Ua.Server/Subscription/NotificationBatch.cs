// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Takes the notifications of the monitored items of one subscription and builds the
    /// messages of a publish pass from them.
    /// </summary>
    /// <remarks>
    /// Has no lock of its own: the subscription calls every member under its lock, and the
    /// monitored items take their own locks while they publish. The collections are reused
    /// by every publish pass of the subscription; the messages copy what they keep.
    /// </remarks>
    internal sealed class NotificationBatch
    {
        /// <summary>
        /// Creates an empty batch.
        /// </summary>
        /// <param name="server">The server whose event manager admits the event fields.</param>
        /// <param name="messageQueue">Assigns the sequence numbers and limits the messages.</param>
        /// <param name="diagnostics">Records the notifications.</param>
        /// <param name="valuePublications">Learns which message a data change is in.</param>
        /// <param name="logger">The logger passed to the monitored items.</param>
        public NotificationBatch(
            IServerInternal server,
            SentMessageQueue messageQueue,
            SubscriptionDiagnosticsRecorder diagnostics,
            ValuePublicationTracker valuePublications,
            ILogger logger)
        {
            m_server = server;
            m_messageQueue = messageQueue;
            m_diagnostics = diagnostics;
            m_valuePublications = valuePublications;
            m_logger = logger;
        }

        /// <summary>
        /// The messages built by the pass.
        /// </summary>
        public List<NotificationMessage> Messages { get; } = [];

        /// <summary>
        /// The pooled arrays of each message.
        /// </summary>
        public List<RentedNotificationArrays> RentedArrays { get; } = [];

        /// <summary>
        /// Forgets the messages, whose owner is now the message queue.
        /// </summary>
        public void ClearMessages()
        {
            Messages.Clear();
            RentedArrays.Clear();
        }

        /// <summary>
        /// Associates an observation with the notification a monitored item just added to
        /// <paramref name="notifications"/>.
        /// </summary>
        /// <returns><c>false</c> for a queue that is not the one of the publish pass.</returns>
        public bool TrackValuePublication(
            MonitoredValuePublication publication,
            Queue<MonitoredItemNotification> notifications)
        {
            // only the queue of the publish pass ends up in a message of this subscription.
            if (!ReferenceEquals(notifications, m_dataChanges))
            {
                return false;
            }
            m_valuePublications.Track(publication, notifications.Count);
            return true;
        }

        /// <summary>
        /// Publishes the items of the publish list into <see cref="Messages"/>, up to the
        /// number of messages the message queue holds.
        /// </summary>
        /// <param name="context">The context of the Publish request.</param>
        /// <param name="items">The items of the subscription.</param>
        /// <param name="maxNotificationsPerPublish">The most notifications in a message, or 0 for no limit.</param>
        public void Collect(
            OperationContext context,
            SubscriptionItemTable items,
            uint maxNotificationsPerPublish)
        {
            // collect notifications to publish.
            m_events.Clear();
            m_valuePublications.AssignMessage(null, m_dataChanges.Count);
            m_dataChanges.Clear();
            m_dataChangeDiagnostics.Clear();
            m_optionalValues?.Clear();
            m_optionalMessages?.Clear();

            // check for monitored items that are ready to publish.
            LinkedListNode<IMonitoredItem>? current = items.FirstToPublish;

            uint messageBudget = Math.Max(1u, m_messageQueue.MaxMessageCount);
            uint maxNotificationsPerMonitoredItem =
                maxNotificationsPerPublish == 0
                    ? uint.MaxValue
                    : (uint)Math.Min(uint.MaxValue, (ulong)maxNotificationsPerPublish * 3);

            while (current != null && Messages.Count < messageBudget)
            {
                IMonitoredItem monitoredItem = current.Value;

                // A triggering item that is still draining a backlog stays in the publish
                // list and is never re-evaluated by the publish timer. Trigger its links
                // before its queue is drained, which clears its trigger flag, so every
                // notification it reports triggers the linked items (OPC 10000-4
                // §5.13.1.6). Linked items that became ready are appended to this pass.
                items.TriggerLinkedItems(monitoredItem, promoteTriggeredItems: true);

                LinkedListNode<IMonitoredItem>? next = current.Next;

                // An item that left REPORTING after it was queued for publishing must
                // not report: a DISABLED item never, a SAMPLING item only when
                // triggered, and a pending resend does not count for either.
                MonitoringMode monitoringMode = monitoredItem.MonitoringMode;
                if (monitoringMode == MonitoringMode.Disabled ||
                    (monitoringMode == MonitoringMode.Sampling && !monitoredItem.IsReadyToPublish))
                {
                    items.MoveToCheckList(current);
                    current = next;
                    continue;
                }

                uint notificationLimit = maxNotificationsPerMonitoredItem;
                if (maxNotificationsPerPublish > 0)
                {
                    // Reserve room for every value before taking it out of its monitored-item queue.
                    ulong remaining = (((ulong)messageBudget - (uint)Messages.Count) * maxNotificationsPerPublish) -
                        (ulong)m_events.Count -
                        (ulong)m_dataChanges.Count;
                    notificationLimit = (uint)Math.Min(notificationLimit, remaining);
                }

                // A native facet alone does not authorize bypassing the wrapper's Publish callback.
                bool hasMoreValuesToPublish;
                if (MonitoredItemFastPath.TryGetNative(
                    monitoredItem as ISampledDataChangeMonitoredItem, out DataChangeMonitoredItem? native))
                {
                    hasMoreValuesToPublish = native.PublishBatch(
                        context, m_dataChanges, m_dataChangeDiagnostics, notificationLimit, this);
                }
                else if ((monitoredItem.DataChangeItem ?? monitoredItem) is
                    IOptionalDataChangeMonitoredItem { AttributeId: Attributes.Value } custom)
                {
                    int previousCount = m_dataChanges.Count;
                    hasMoreValuesToPublish = custom.PublishWithOmissionPolicy(
                        context, m_dataChanges, m_dataChangeDiagnostics, notificationLimit, m_logger,
                        out ArrayOf<bool> optionalValues);
                    if (optionalValues.Count == m_dataChanges.Count - previousCount)
                    {
                        for (int i = 0; i < optionalValues.Count; i++)
                        {
                            if (optionalValues[i])
                            {
                                MarkOptional(previousCount + i);
                            }
                        }
                    }
                }
                else
                {
                    hasMoreValuesToPublish = monitoredItem.Publish(
                        context, m_dataChanges, m_dataChangeDiagnostics, m_events, notificationLimit, m_logger);
                }

                // if item has more values to publish leave it at the front of the list
                // to execute publish in next cycle, no checking needed
                // if no more values to publish are left add it to the check list
                // to check status on next publish cylce
                if (!hasMoreValuesToPublish)
                {
                    items.MoveToCheckList(current);
                }

                while (maxNotificationsPerPublish > 0 &&
                    m_events.Count + m_dataChanges.Count >= maxNotificationsPerPublish &&
                    Messages.Count < messageBudget)
                {
                    AddMessage(maxNotificationsPerPublish);
                }

                current = next;
            }

            // publish the remaining notifications.
            while (m_events.Count + m_dataChanges.Count > 0)
            {
                AddMessage(maxNotificationsPerPublish);
            }

            // All diagnostics have now contributed their header strings. Finalize the
            // whole batch before any message is shared with the queue or a mirror.
            if (m_optionalMessages is { Count: > 0 } && context.Execution.ResponseBytesRemaining > 0)
            {
                FitMessages(context, messageBudget);
            }
        }

        /// <summary>
        /// Marks a notification in the current queue, before releasing the native item's lock.
        /// </summary>
        internal void MarkOptional(int index)
        {
            m_optionalValues ??= new Queue<bool>();
            while (m_optionalValues.Count < index)
            {
                m_optionalValues.Enqueue(false);
            }
            m_optionalValues.Enqueue(true);
        }

        /// <summary>
        /// Builds a message from the notifications taken so far and adds it to the pass.
        /// </summary>
        private void AddMessage(uint maxNotificationsPerPublish)
        {
            EventNotificationBuffer? rentedEvents = null;
            DataChangeNotificationBuffer? rentedItems = null;

            var message = (NotificationMessage)NotificationMessageActivator.Instance.CreateInstance();
            message.SequenceNumber = m_messageQueue.AssignSequenceNumber();
            message.PublishTime = DateTimeUtc.Now;

            m_diagnostics.SetNextSequenceNumber(m_messageQueue.NextSequenceNumber);

            uint notificationLimit = maxNotificationsPerPublish == 0
                ? uint.MaxValue
                : maxNotificationsPerPublish;

            // the counts are known up front, so every list is allocated once at its final size.
            int eventCount = (int)Math.Min((uint)m_events.Count, notificationLimit);
            int dataChangeCount = (int)Math.Min((uint)m_dataChanges.Count, notificationLimit - (uint)eventCount);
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
                    QueuedEvent queued = m_events.Dequeue();
                    eventManager?.AdmitEventFields(queued);
                    eventList[ii] = queued.Fields;
                    stamps[ii] = queued.AdmissionStamp;
                }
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
                List<int>? optionalIndices = null;

                // the diagnostics list is only sent when one of the notifications has one,
                // which is rare, so it is only allocated then.
                DiagnosticInfo[]? diagnosticInfos = null;
                for (int ii = 0; ii < dataChangeCount; ii++)
                {
                    dataChangeList[ii] = m_dataChanges.Dequeue();
                    if (m_optionalValues is { Count: > 0 } && m_optionalValues.Dequeue() &&
                        StatusCode.IsNotBad(dataChangeList[ii].Value.StatusCode) &&
                        !dataChangeList[ii].Value.WrappedValue.IsNull)
                    {
                        (optionalIndices ??= []).Add(ii);
                    }

                    DiagnosticInfo diagnosticInfo = m_dataChangeDiagnostics.Dequeue();
                    if (diagnosticInfo != null)
                    {
                        diagnosticInfos ??= new DiagnosticInfo[dataChangeCount];
                        diagnosticInfos[ii] = diagnosticInfo;
                    }
                }
                m_valuePublications.AssignMessage(message, dataChangeCount, optionalIndices);
                if (optionalIndices is { Count: > 0 })
                {
                    (m_optionalMessages ??= []).Add((Messages.Count, optionalIndices));
                }

                var notification = (DataChangeNotification)DataChangeNotificationActivator.Instance.CreateInstance();
                notification.MonitoredItems = new ArrayOf<MonitoredItemNotification>(
                    dataChangeList.AsMemory(0, dataChangeCount));
                notification.DiagnosticInfos = diagnosticInfos.ToArrayOf();
                notificationData[dataIndex] = new ExtensionObject(notification);
            }

            message.NotificationData = notificationData;
            Messages.Add(message);
            RentedArrays.Add(new RentedNotificationArrays(rentedItems, rentedEvents));

            m_diagnostics.RecordNotifications(
                (uint)dataChangeCount,
                (uint)eventCount,
                (uint)(dataChangeCount + eventCount));
        }

        private void FitMessages(OperationContext context, uint capacity)
        {
            long remaining = context.Execution.ResponseBytesRemaining;
            IServiceMessageContext encoding = ResponseSizeEstimator.BoundStrings(m_server.MessageContext, remaining);
            ResponseHeader? header = context.Execution.GetResponseHeader(context);
            if (header == null && context.Execution.CreatedStringTable is { Count: > 0 } strings)
            {
                header = new ResponseHeader { StringTable = strings.ToArrayOf() };
            }
            if (header != null)
            {
                remaining -= ResponseSizeEstimator.Measure(
                    header, encoding, remaining + ResponseSizeEstimator.EmptyHeaderSize) -
                    ResponseSizeEstimator.EmptyHeaderSize;
            }

            // Enqueue evicts older messages to make room for the entire batch. Assume
            // no acknowledgements before each queued message is eventually delivered.
            long retained = Math.Min(capacity, (long)m_messageQueue.SentCount + Messages.Count) - Messages.Count;
            foreach ((int index, List<int> indices) in m_optionalMessages!)
            {
                long sequenceCount = retained + index + 1;
                long limit = remaining - (sizeof(uint) * sequenceCount);
                if (sequenceCount <= 0 || limit <= 0)
                {
                    continue;
                }
                try
                {
                    FitMessage(Messages[index], RentedArrays[index].Items!.Items, indices, encoding, limit);
                }
                catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadEncodingError ||
                    ex.StatusCode == StatusCodes.BadEncodingLimitsExceeded ||
                    ex.StatusCode == StatusCodes.BadDecodingError)
                {
                    m_logger.NotificationSizingFailed(Messages[index].SequenceNumber, ex);
                }
            }
            m_optionalMessages.Clear();
        }

        private static void FitMessage(
            NotificationMessage message,
            MonitoredItemNotification[] items,
            List<int> indices,
            IServiceMessageContext encoding,
            long limit)
        {
            var candidates = new ResponseSizeEstimator.InlineValue[indices.Count];
            long fullCost = 0;
            for (int i = 0; i < indices.Count; i++)
            {
                int index = indices[i];
                DataValue value = items[index].Value;
                long cost = ResponseSizeEstimator.InlineCost(value, encoding, limit);
                candidates[i] = new ResponseSizeEstimator.InlineValue(index, value, cost);
                fullCost += Math.Max(0, cost);
            }
            if (fullCost == 0)
            {
                return;
            }

            long available;
            try
            {
                foreach (ResponseSizeEstimator.InlineValue candidate in candidates)
                {
                    items[candidate.Index].Value = candidate.Minimum;
                }
                available = limit - ResponseSizeEstimator.Measure(message, encoding, limit);
            }
            finally
            {
                // Sizing may fail, or the required data alone may already exceed the limit.
                foreach (ResponseSizeEstimator.InlineValue candidate in candidates)
                {
                    items[candidate.Index].Value = candidate.Original;
                }
            }
            if (available < 0 || fullCost <= available)
            {
                return;
            }
            Array.Sort(candidates, ResponseSizeEstimator.InlineValue.Compare);
            foreach (ResponseSizeEstimator.InlineValue candidate in candidates)
            {
                if (!candidate.TryKeep(ref available))
                {
                    items[candidate.Index].Value = candidate.Minimum;
                }
            }
        }

        private readonly IServerInternal m_server;
        private readonly SentMessageQueue m_messageQueue;
        private readonly SubscriptionDiagnosticsRecorder m_diagnostics;
        private readonly ValuePublicationTracker m_valuePublications;
        private readonly ILogger m_logger;
        private readonly Queue<QueuedEvent> m_events = new();
        private readonly Queue<MonitoredItemNotification> m_dataChanges = new();
        private readonly Queue<DiagnosticInfo> m_dataChangeDiagnostics = new();
        private Queue<bool>? m_optionalValues;
        private List<(int Index, List<int> Indices)>? m_optionalMessages;
    }

    /// <summary>
    /// Diagnostics for notification batch creation.
    /// </summary>
    internal static partial class NotificationBatchLog
    {
        /// <summary>
        /// The transport will handle a message that cannot be measured.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.NotificationBatch, Level = LogLevel.Warning,
            Message = "Could not size notification {SequenceNumber}; sending the original payload.")]
        public static partial void NotificationSizingFailed(
            this ILogger logger, uint sequenceNumber, Exception exception);
    }
}
