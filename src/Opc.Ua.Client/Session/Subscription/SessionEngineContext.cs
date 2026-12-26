// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Client
{
    public partial class Session
    {
        /// <summary>
        /// Gets the delivery policy for a classic message saved outside an engine callback.
        /// </summary>
        internal INotificationDelivery? GetNotificationDelivery()
        {
            return RequiresMaterializedNotifications ? new SessionEngineContext(this) : null;
        }

        /// <summary>
        /// Adapter that implements <see cref="ISubscriptionEngineContext"/>
        /// by delegating to the owning <see cref="Session"/> instance.
        /// </summary>
        private sealed partial class SessionEngineContext :
            ISubscriptionEngineContext,
            ISubscriptionServiceSetClientMethods,
            IAcknowledgementPolicyCapability,
            INotificationDelivery,
            ISessionTakeoverContext
        {
            public SessionEngineContext(Session session)
            {
                m_session = session
                    ?? throw new ArgumentNullException(
                        nameof(session));
            }

            /// <inheritdoc/>
            public NodeId SessionId => m_session.SessionId;

            /// <inheritdoc/>
            public void AbandonServerSession()
            {
                m_session.AbandonServerSession();
            }

            /// <inheritdoc/>
            public bool Reconnecting => m_session.Reconnecting;

            /// <inheritdoc/>
            public bool Connected => m_session.Connected;

            /// <inheritdoc/>
            public bool Closing => m_session.Closing;

            /// <inheritdoc/>
            public bool KeepAliveStopped => m_session.KeepAliveStopped;

            /// <inheritdoc/>
            public bool HasAcknowledgementPolicy => false;

            /// <inheritdoc/>
            public SessionAcknowledgements? Acknowledgements => m_session.Acknowledgements;

            /// <inheritdoc/>
            public DateTime LastKeepAliveTime => m_session.LastKeepAliveTime;

            /// <inheritdoc/>
            public bool Disposed => m_session.Disposed;

            /// <inheritdoc/>
            public bool DeleteSubscriptionsOnClose
                => m_session.DeleteSubscriptionsOnClose;

            /// <inheritdoc/>
            public int OperationTimeout
                => m_session.OperationTimeout;

            /// <inheritdoc/>
            public double SessionTimeout
                => m_session.SessionTimeout;

            /// <inheritdoc/>
            public ServerState ServerState
                => m_session.m_serverState;

            /// <inheritdoc/>
            public DiagnosticsMasks ReturnDiagnostics
                => m_session.ReturnDiagnostics;

            /// <inheritdoc/>
            public ITelemetryContext Telemetry
                => m_session.m_telemetry;

            /// <inheritdoc/>
            public IReadOnlyList<Subscription> Subscriptions
            {
                get
                {
                    lock (m_session.m_lock)
                    {
                        return [.. m_session.m_subscriptions];
                    }
                }
            }

            /// <inheritdoc/>
            public SemaphoreSlim ReconnectLock
                => m_session.m_reconnectLock;

            /// <inheritdoc/>
            public int GoodPublishRequestCount
                => m_session.GoodPublishRequestCount;

            /// <inheritdoc/>
            public ISubscriptionServiceSetClientMethods SubscriptionServiceSet
                => m_session.m_serviceAdapter == null ? m_session : this;

            /// <inheritdoc/>
            public IMonitoredItemServiceSetClientMethods MonitoredItemServiceSet
                => m_session;

            /// <inheritdoc/>
            public IMethodServiceSetClientMethods MethodServiceSet
                => m_session.ControlServices;

            /// <inheritdoc/>
            public bool RequiresMaterializedNotifications => m_session.RequiresMaterializedNotifications;

            /// <inheritdoc/>
            public bool NotificationRecoveryInProgress => m_session.NotificationRecoveryInProgress;

            /// <inheritdoc/>
            public ValueTask<NotificationMessage> MaterializeNotificationAsync(
                NotificationMessage message, CancellationToken ct)
            {
                return m_session.MaterializeNotificationAsync(message, ct);
            }

            /// <inheritdoc/>
            public void ReportDeliveryFailure(
                uint subscriptionId, NotificationMessage message, ServiceResult error,
                AcknowledgementHandle acknowledgement)
            {
                m_session.ReportDeliveryFailure(subscriptionId, message, error, acknowledgement);
            }

            /// <inheritdoc/>
            public void OnMaterializedNotification(Subscription subscription, NotificationMessage message)
            {
                NotificationEventHandler? handler = m_session.m_Publish;
                if (handler != null)
                {
                    RaisePublishNotification(
                        handler, new NotificationEventArgs(subscription, message, message.StringTable));
                }
            }

            /// <inheritdoc/>
            public ValueTask<PublishResponse> PublishAsync(
                RequestHeader? requestHeader,
                ArrayOf<SubscriptionAcknowledgement>
                    acknowledgements,
                CancellationToken ct = default)
            {
                m_session.ApplyDeferNotificationDecoding();
                return m_session.ReceivePublishAsync(
                    requestHeader,
                    acknowledgements,
                    ct);
            }

            /// <inheritdoc/>
            ValueTask<RepublishResponse> ISubscriptionServiceSetClientMethods.RepublishAsync(
                RequestHeader? requestHeader,
                uint subscriptionId,
                uint retransmitSequenceNumber,
                CancellationToken ct)
            {
                return m_session.ReceiveRepublishAsync(requestHeader, subscriptionId, retransmitSequenceNumber, ct);
            }

            /// <inheritdoc/>
            ValueTask<DeleteSubscriptionsResponse> ISubscriptionEngineContext.DeleteSubscriptionsAsync(
                RequestHeader? requestHeader, ArrayOf<uint> subscriptionIds, CancellationToken ct)
            {
                // The Publish worker needs only the result of orphan cleanup, not application headers.
                return m_session.ControlServices.DeleteSubscriptionsAsync(requestHeader, subscriptionIds, ct);
            }

            /// <inheritdoc/>
            public void OnKeepAlive(
                ServerState serverState,
                DateTime timestamp)
            {
                m_session.OnKeepAlive(serverState, timestamp);
            }

            /// <inheritdoc/>
            public void OnPublishError(
                ServiceResult error,
                uint subscriptionId,
                uint sequenceNumber)
            {
                PublishErrorEventHandler? callback =
                    m_session.m_PublishError;

                if (callback != null)
                {
                    try
                    {
                        callback(
                            m_session,
                            new PublishErrorEventArgs(
                                error,
                                subscriptionId,
                                sequenceNumber));
                    }
                    catch (Exception e)
                    {
                        m_session.m_logger.SessionUnexpectedErrorInvokingPublishErrorCallback(e);
                    }
                }
            }

            /// <inheritdoc/>
            public void OnPublishNotification(
                Subscription subscription,
                NotificationEventArgs notification)
            {
                NotificationEventHandler? publishEventHandler =
                    m_session.m_Publish;

                if (publishEventHandler != null)
                {
                    m_session.RunBackgroundWork(
                        nameof(RaisePublishNotification),
                        () => RaisePublishNotification(
                            publishEventHandler, notification));
                }
            }

            /// <inheritdoc/>
            public void OnKeepAliveError(ServiceResult error)
            {
                m_session.OnKeepAliveError(error);
            }

            /// <inheritdoc/>
            public void AsyncRequestStarted(
                Task task,
                Activity? activity,
                uint requestHandle,
                uint requestTypeId)
            {
                m_session.AsyncRequestStarted(
                    task,
                    activity,
                    requestHandle,
                    requestTypeId);
            }

            /// <inheritdoc/>
            public void AsyncRequestCompleted(
                Task task,
                uint requestHandle,
                uint requestTypeId)
            {
                m_session.AsyncRequestCompleted(
                    task,
                    requestHandle,
                    requestTypeId);
            }

            /// <inheritdoc/>
            public (List<SubscriptionAcknowledgement> toSend,
                List<SubscriptionAcknowledgement> updatedPending)
                PrepareAcknowledgementsToSend(
                    List<SubscriptionAcknowledgement>
                        currentAcknowledgements)
            {
                // The session has no acknowledgement deferral policy: send all acks.
                return (currentAcknowledgements, []);
            }

            /// <inheritdoc/>
            public ValueTask DeleteOrphanedSubscriptionAsync(
                uint subscriptionId)
            {
                return m_session.DeleteSubscriptionAsync(
                    subscriptionId);
            }

            /// <inheritdoc/>
            public bool TryDispatchToSessionSubscription(
                uint subscriptionId,
                NotificationMessage message,
                ArrayOf<uint> availableSequenceNumbers,
                ArrayOf<string> stringTable,
                bool moreNotifications)
            {
                if (subscriptionId == 0 || message == null)
                {
                    return false;
                }

                Subscription? target = null;
                foreach (Subscription subscription in m_session.Subscriptions)
                {
                    if (subscription.Id == subscriptionId)
                    {
                        target = subscription;
                        break;
                    }
                }
                if (target == null)
                {
                    return false;
                }

                message.MoreNotifications = moreNotifications;
                message.StringTable = stringTable;
                // raised only when a handler was attached when the message was saved.
                if (target.SaveMessageInCache(availableSequenceNumbers, message, null, this))
                {
                    OnPublishNotification(
                        target,
                        new NotificationEventArgs(target, message, stringTable));
                }
                return true;
            }

            /// <summary>
            /// Delivers a message recovered with Republish to the classic
            /// subscription that holds <paramref name="subscriptionId"/>. A
            /// Republish response lists no available sequence numbers, so the
            /// subscription keeps the ones from the last Publish response. The
            /// subscription must still be in the lifetime the Republish was
            /// requested for.
            /// </summary>
            /// <returns><c>true</c> when a subscription took the message.</returns>
            internal bool TryDispatchRepublishedToSessionSubscription(
                uint subscriptionId,
                NotificationMessage message,
                ArrayOf<string> stringTable,
                AcknowledgementScope? requiredScope)
            {
                if (subscriptionId == 0 || message == null || requiredScope == null)
                {
                    return false;
                }
                foreach (Subscription subscription in m_session.Subscriptions)
                {
                    if (subscription.Id == subscriptionId)
                    {
                        message.StringTable = stringTable;
                        if (!subscription.TrySaveRepublishedMessageInCache(
                            message, requiredScope, out bool raiseNotification, this))
                        {
                            return false;
                        }
                        if (raiseNotification)
                        {
                            OnPublishNotification(
                                subscription,
                                new NotificationEventArgs(subscription, message, stringTable));
                        }
                        return true;
                    }
                }
                return false;
            }

            private void RaisePublishNotification(
                NotificationEventHandler callback,
                NotificationEventArgs args)
            {
                try
                {
                    if (args.Subscription.Id != 0)
                    {
                        callback(m_session, args);
                    }
                }
                catch (Exception e)
                {
                    m_session.m_logger.SessionUnexpectedErrorWhileRaisingNotification(e);
                }
            }

            private readonly Session m_session;
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="Session"/>.
    /// </summary>
    internal static partial class SessionLog
    {
        [LoggerMessage(EventId = ClientEventIds.Session + 69, Level = LogLevel.Error,
            Message = "Session: Unexpected error invoking PublishErrorCallback.")]
        public static partial void SessionUnexpectedErrorInvokingPublishErrorCallback(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 71, Level = LogLevel.Error,
            Message = "Session: Unexpected error while raising Notification event.")]
        public static partial void SessionUnexpectedErrorWhileRaisingNotification(
            this ILogger logger,
            Exception? exception);
    }
}
