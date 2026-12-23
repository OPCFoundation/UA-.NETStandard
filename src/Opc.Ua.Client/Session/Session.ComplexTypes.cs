// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Owns per-generation type discovery and routes generated service requests.
    /// </summary>
    public partial class Session
    {
        /// <summary>
        /// Selects application value delivery before opening a standalone session.
        /// </summary>
        public LazyComplexTypeOptions? LazyComplexTypes
        {
            get => m_lazyOptions;
            init => ConfigureComplexTypes(value);
        }

        /// <summary>
        /// Raised instead of a successful notification when local conversion fails.
        /// </summary>
        public event EventHandler<ComplexTypeDeliveryFailedEventArgs>? ComplexTypeDeliveryFailed;

        /// <summary>
        /// Whether the engine must complete local conversion before exposing any of the message.
        /// </summary>
        internal bool RequiresMaterializedNotifications =>
            m_lazyOptions?.Delivery == ComplexTypeDelivery.Materialized;

        /// <summary>
        /// Attaches immutable configuration to a newly created session.
        /// </summary>
        internal void ConfigureComplexTypes(LazyComplexTypeOptions? options, ManagedSession? managedOwner = null)
        {
            if (managedOwner != null && options != null)
            {
                m_complexTypeOwner = managedOwner;
            }
            if (options == null || options == m_lazyOptions)
            {
                return;
            }
            options.Validate();
            if (m_lazyOptions != null)
            {
                throw new InvalidOperationException("The session already has a different complex type policy.");
            }
            if (TransportChannel is not IResponsePolicyChannel)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "The session transport does not support per-request application value delivery.");
            }
            m_lazyOptions = options;
            RequiresExplicitResolution = options.Delivery == ComplexTypeDelivery.Explicit;
            ServiceDispatch = SendComplexServiceAsync;
            BindingDispatch = SendBoundComplexServiceAsync;
        }

        /// <summary>
        /// Shares a captured generation, not ownership of the worker or its connection.
        /// </summary>
        internal void BorrowComplexTypes(Session owner)
        {
            if (owner.LazyComplexTypes != null)
            {
                ConfigureComplexTypes(owner.LazyComplexTypes);
                m_borrowedTypes = owner.GetComplexTypes().Origin;
            }
        }

        /// <summary>
        /// Shares one generation-checked service client across concurrent managed calls.
        /// The service reader is needed for capture and dispatch, not during conversion.
        /// </summary>
        internal Session GetApplicationClient(ManagedSession owner)
        {
            lock (m_requestContextIdentity)
            {
                ComplexTypeCoordinator coordinator = GetComplexTypes();
                if (m_applicationClient != null &&
                    (m_applicationClient.Invalidated.IsCompleted ||
                    m_applicationClient.Session.NamespaceUris.Count != coordinator.Source.NamespaceUris.Count ||
                    m_applicationClient.Session.ServerUris.Count != coordinator.Source.ServerUris.Count))
                {
                    RetireApplicationClient();
                }
                m_applicationClient ??= CreateRequestContext(owner);
                return (Session)m_applicationClient.Session;
            }
        }

        /// <summary>
        /// Retires pending work without waiting under the session identity or recovery gate.
        /// </summary>
        internal void RetireComplexTypes()
        {
            if (m_lazyOptions == null || m_borrowedTypes != null)
            {
                return;
            }
            lock (m_requestContextIdentity)
            {
                RetireApplicationClient();
                if (m_complexTypes != null)
                {
                    TrackRetirement(m_complexTypes.DisposeAsync());
                    m_complexTypes = null;
                }
            }
        }

        private void RetireApplicationClient()
        {
            if (m_applicationClient != null)
            {
                TrackRetirement(m_applicationClient.DisposeAsync());
                m_applicationClient = null;
            }
        }

        private void TrackRetirement(ValueTask disposal)
        {
            Task retired = disposal.AsTask();
            m_retiredTypes = m_retiredTypes.Status == TaskStatus.RanToCompletion
                ? retired
                : Task.WhenAll(m_retiredTypes, retired);
        }

        /// <summary>
        /// Receives Publish on the internal pump. Ordered dispatch owns application delivery.
        /// </summary>
        internal ValueTask<PublishResponse> ReceivePublishAsync(
            RequestHeader? requestHeader, ArrayOf<SubscriptionAcknowledgement> acks, CancellationToken ct)
        {
            return m_lazyOptions == null
                ? PublishAsync(requestHeader, acks, ct)
                : base.PublishAsync(requestHeader, acks, ct);
        }

        /// <summary>
        /// Receives Republish for the subscription's ordered recovery path.
        /// </summary>
        internal ValueTask<RepublishResponse> ReceiveRepublishAsync(
            RequestHeader? requestHeader, uint subscriptionId, uint sequenceNumber, CancellationToken ct)
        {
            return m_lazyOptions == null
                ? RepublishAsync(requestHeader, subscriptionId, sequenceNumber, ct)
                : base.RepublishAsync(requestHeader, subscriptionId, sequenceNumber, ct);
        }

        /// <summary>
        /// Resolves a complete notification before publication to subscribers and caches.
        /// </summary>
        internal ValueTask<NotificationMessage> MaterializeNotificationAsync(
            NotificationMessage message, CancellationToken ct)
        {
            foreach (ExtensionObject payload in message.NotificationData)
            {
                if (payload.Encoding == ExtensionObjectEncoding.None)
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError,
                        "A notification body could not be retained.");
                }
            }
            return GetComplexTypes().DeliverAsync(message, ct);
        }

        /// <summary>
        /// Reports a local failure on the same ordered path as a successful notification.
        /// </summary>
        internal void ReportDeliveryFailure(uint subscriptionId, NotificationMessage message,
            ServiceResult error, AcknowledgementHandle acknowledgement)
        {
            m_logger.ComplexDeliveryFailed(subscriptionId, message.SequenceNumber, error.StatusCode);
            try
            {
                ComplexTypeDeliveryFailed?.Invoke(this,
                    new ComplexTypeDeliveryFailedEventArgs(subscriptionId, message, error, acknowledgement));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.ComplexDeliveryObserverFailed(ex);
            }
        }

        private Task DisposeComplexTypesAsync()
        {
            RetireComplexTypes();
            ComplexTypeDeliveryFailed = null;
            return m_retiredTypes;
        }

        private ComplexTypeCoordinator GetComplexTypes()
        {
            lock (m_requestContextIdentity)
            {
                if (m_disposeAsyncCalled || m_lazyOptions == null)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                if (m_borrowedTypes != null)
                {
                    return m_borrowedTypes.GetOwner();
                }
                if (m_complexTypes is { IsCurrent: false })
                {
                    RetireComplexTypes();
                }
                return m_complexTypes ??= new ComplexTypeCoordinator(this, m_lazyOptions, m_timeProvider);
            }
        }

        private ValueTask<IServiceResponse> SendComplexServiceAsync(
            ITransportChannel channel, IServiceRequest request, CancellationToken ct)
        {
            if (request is CreateSessionRequest or ActivateSessionRequest or CloseSessionRequest or
                HistoryReadRequest { ReleaseContinuationPoints: true } or
                QueryNextRequest { ReleaseContinuationPoint: true } or
                BrowseNextRequest { ReleaseContinuationPoints: true })
            {
                return channel.SendRequestAsync(request, ct);
            }
            if (request is ReadRequest or WriteRequest or HistoryReadRequest or HistoryUpdateRequest or
                CallRequest or AddNodesRequest or CreateMonitoredItemsRequest or ModifyMonitoredItemsRequest or
                PublishRequest or RepublishRequest)
            {
                return ResponsePolicyChannel.SendAsync(channel, request, GetComplexTypes().ResponseContext, ct);
            }
            return SendBoundComplexServiceAsync(channel, request, ct);
        }

        private async ValueTask<IServiceResponse> SendBoundComplexServiceAsync(
            ITransportChannel channel, IServiceRequest request, CancellationToken ct)
        {
            ComplexTypeCoordinator coordinator = GetComplexTypes();
            IServiceRequest prepared = await coordinator.PrepareAsync(request, ct).ConfigureAwait(false);
            if (prepared is CreateMonitoredItemsRequest create)
            {
                coordinator.Prefetch(create.ItemsToCreate);
            }
            IServiceResponse response = await ResponsePolicyChannel.SendAsync(
                channel, prepared, coordinator.ResponseContext, ct).ConfigureAwait(false);
            if (response == null || StatusCode.IsBad(response.ResponseHeader.ServiceResult))
            {
                return response!;
            }
            return await CompleteDeliveryAsync(coordinator, request, response, ct).ConfigureAwait(false);
        }

        private ManagedSession? m_complexTypeOwner;
        private LazyComplexTypeOptions? m_lazyOptions;
        private ComplexValueOrigin? m_borrowedTypes;
        private ComplexTypeCoordinator? m_complexTypes;
        private SessionRequestContext? m_applicationClient;
        private Task m_retiredTypes = Task.CompletedTask;
    }

    /// <summary>
    /// Local delivery events are distinct from server Publish failures.
    /// </summary>
    internal static partial class ComplexTypeDeliveryLog
    {
        /// <summary>
        /// Reports the failed physical message without logging its payload.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.ComplexTypeDelivery, Level = LogLevel.Error,
            Message = "Subscription {SubscriptionId} message {SequenceNumber} failed local delivery: {StatusCode}.")]
        internal static partial void ComplexDeliveryFailed(
            this ILogger logger, uint subscriptionId, uint sequenceNumber, StatusCode statusCode);

        /// <summary>
        /// A failure observer must not interrupt protocol processing.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.ComplexTypeDelivery + 1, Level = LogLevel.Error,
            Message = "The local delivery error handler failed.")]
        internal static partial void ComplexDeliveryObserverFailed(this ILogger logger, Exception exception);
    }
}
