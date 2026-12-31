// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Client.ComplexTypes;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Owns per-generation type discovery and installs the optional delivery adapter.
    /// </summary>
    public partial class Session : ITypeMetadataInvalidator
    {
        /// <summary>
        /// Gets the effective discovery and application value delivery policy for this session.
        /// </summary>
        public ClientComplexTypeOptions ComplexTypes => ConfiguredComplexTypes ?? ClientComplexTypeOptions.Manual;

        /// <summary>
        /// Raised instead of a successful notification when local conversion fails.
        /// </summary>
        public event EventHandler<ComplexTypeDeliveryFailedEventArgs>? ComplexTypeDeliveryFailed;

        /// <summary>
        /// Distinguishes an unconfigured factory from one that explicitly selected Manual.
        /// </summary>
        internal ClientComplexTypeOptions? ConfiguredComplexTypes { get; private set; }

        /// <summary>
        /// Whether the engine must complete local conversion before exposing any of the message.
        /// </summary>
        internal bool RequiresMaterializedNotifications { get; private set; }

        /// <summary>
        /// Includes the outer managed client's backoff before the physical session starts reactivation.
        /// </summary>
        internal bool NotificationRecoveryInProgress =>
            m_complexTypeOwner?.Reconnecting == true ||
            Reconnecting ||
            ChannelRecoveryInProgress ||
            ManagedChannel?.State is ChannelState.TransportReconnecting
                or ChannelState.TransportConnectedSessionReactivating;

        /// <summary>
        /// Sends protocol operations without awaiting application discovery under the managed
        /// service gate. Ordered dispatch owns any notification conversion.
        /// </summary>
        internal ISessionClient ControlServices =>
            m_serviceAdapter == null ? this : GetBatchClient(GetComplexTypes());

        /// <summary>
        /// Wakes ordered readers if a reactivation marker arrived before the managed owner became ready.
        /// </summary>
        internal void ResumeNotificationRecovery()
        {
            if (RequiresMaterializedNotifications && !NotificationRecoveryInProgress)
            {
                ValueRefreshManager?.RecoverRetiredNotifications();
            }
        }

        /// <summary>
        /// Attaches immutable configuration to a newly created session.
        /// </summary>
        internal void ConfigureComplexTypes(ClientComplexTypeOptions? options, ManagedSession? managedOwner = null)
        {
            options = options?.ForChannel(TransportChannel);
            if (managedOwner != null && options?.Discovery == ComplexTypeDiscovery.OnDemand)
            {
                m_complexTypeOwner = managedOwner;
            }
            if (options == null || options.Matches(ConfiguredComplexTypes))
            {
                return;
            }
            if (ConfiguredComplexTypes != null)
            {
                throw new InvalidOperationException("The session already has a different complex type policy.");
            }
            ConfiguredComplexTypes = options;
            if (options.Delivery == ComplexTypeDelivery.Registered)
            {
                return;
            }
            RequiresMaterializedNotifications = options.Delivery == ComplexTypeDelivery.Materialized;
            RequiresExplicitResolution = options.Delivery == ComplexTypeDelivery.Explicit;
            var adapter = new ComplexTypeServiceAdapter(this, m_timeProvider);
            m_serviceAdapter = adapter;
            BindingDispatch = adapter.SendBoundAsync;
        }

        /// <summary>
        /// Waits for the first full load on open. The factory may already have completed it.
        /// </summary>
        internal ValueTask InitializeComplexTypesAsync(ISession owner, CancellationToken ct)
        {
            if (ComplexTypes.Discovery != ComplexTypeDiscovery.Full)
            {
                return default;
            }
            long generation;
            lock (m_requestContextIdentity)
            {
                generation = m_requestContextGeneration;
                if (m_fullLoadGeneration == generation)
                {
                    return default;
                }
            }
            return LoadFullTypeSystemAsync(owner, generation, ct);
        }

        private async ValueTask LoadFullTypeSystemAsync(ISession owner, long generation, CancellationToken ct)
        {
            IComplexTypeSystemFactory factory = ComplexTypes.SystemFactory ??
                new DefaultComplexTypeSystemFactory(m_telemetry);
            using ComplexTypeSystem system = factory.Create(owner);
            bool complete;
            try
            {
                // With throwOnError, false means the traversal finished but not every type was supported.
                complete = await system.LoadAsync(throwOnError: true, ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ct.ThrowIfCancellationRequested();
                m_logger.FullTypeLoadInterrupted(ex);
                return;
            }
            ct.ThrowIfCancellationRequested();
            if (!complete)
            {
                m_logger.IncompleteComplexTypeLoad();
            }
            lock (m_requestContextIdentity)
            {
                // A late load from a replaced session cannot mark the new generation as initialized.
                if (generation == m_requestContextGeneration)
                {
                    m_fullLoadGeneration = generation;
                }
            }
        }

        /// <summary>
        /// Queues discovery after publishing resumes. It must not consume the channel participant's
        /// deadline or send metadata requests through a later session generation.
        /// </summary>
        private void ScheduleFullTypeReload()
        {
            if (ComplexTypes.Discovery != ComplexTypeDiscovery.Full)
            {
                return;
            }
            lock (m_requestContextIdentity)
            {
                long generation = m_requestContextGeneration;
                if (m_disposeAsyncCalled || m_fullLoadGeneration == generation || m_fullReloadGeneration == generation)
                {
                    return;
                }
                if (BackgroundWork.Run(nameof(ScheduleFullTypeReload), ct => ReloadAsync(generation, ct)))
                {
                    m_fullReloadGeneration = generation;
                }
            }
        }

        private async ValueTask ReloadAsync(long generation, CancellationToken ct)
        {
            try
            {
                SessionRequestContext context;
                lock (m_requestContextIdentity)
                {
                    if (generation != m_requestContextGeneration || m_disposeAsyncCalled || Closing || !Connected)
                    {
                        return;
                    }
                    context = CreateRequestContext(owner: null);
                }
                await using (context.ConfigureAwait(false))
                {
                    await LoadFullTypeSystemAsync(context.Session, generation, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (m_requestContextIdentity)
                {
                    if (m_fullReloadGeneration == generation)
                    {
                        m_fullReloadGeneration = -1;
                    }
                }
            }
        }

        /// <summary>
        /// Shares a captured generation, not ownership of the worker or its connection.
        /// </summary>
        internal void BorrowComplexTypes(ClientComplexTypeOptions options, ComplexValueOrigin origin)
        {
            ConfigureComplexTypes(options);
            m_borrowedTypes = origin;
        }

        /// <summary>
        /// Shares one generation-checked service client across concurrent managed calls.
        /// The service reader is needed for capture and dispatch, not during conversion.
        /// </summary>
        internal Session GetApplicationClient(ManagedSession owner)
        {
            lock (m_requestContextIdentity)
            {
                GetComplexTypes();
                if (m_applicationClient?.Invalidated.IsCompleted == true)
                {
                    RetireApplicationClient();
                }

                m_applicationClient ??= CreateRequestContext(owner, applicationClient: true);
                var client = (Session)m_applicationClient.Session;
                client.m_applicationOwner = this;
                client.CopyOperationLimitsFrom(this);
                client.ActivityTraceFlags = ActivityTraceFlags;
                client.ReturnDiagnostics = ReturnDiagnostics;
                client.DefaultTimeoutHint = DefaultTimeoutHint;
                client.OperationTimeout = OperationTimeout;
                return client;
            }
        }

        /// <summary>
        /// Pins all wire calls in a logical operation to the generation that prepared it.
        /// Borrowed clients still dispatch through their own checked transport.
        /// </summary>
        internal SessionClientBatched GetBatchClient(ComplexTypeCoordinator coordinator)
        {
            lock (m_requestContextIdentity)
            {
                if (m_disposeAsyncCalled ||
                    !coordinator.IsCurrent ||
                    !ReferenceEquals(m_borrowedTypes ?? m_complexTypes?.Origin, coordinator.Origin))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                return m_batchClient ??= new BatchClient(this, coordinator.Origin);
            }
        }

        /// <summary>
        /// Starts the send under the same identity guard that retires the generation.
        /// A borrowed transport checks again after it enters its owner's managed service gate.
        /// </summary>
        internal ValueTask<IServiceResponse> SendForGenerationAsync(
            ITransportChannel channel,
            IServiceRequest request,
            ComplexValueOrigin origin,
            CancellationToken ct)
        {
            if (m_borrowedTypes != null)
            {
                return ResponsePolicyChannel.SendAsync(channel, request, origin, ct);
            }
            lock (m_requestContextIdentity)
            {
                if (m_complexTypes == null ||
                    !ReferenceEquals(m_complexTypes.Origin, origin) ||
                    !m_complexTypes.IsCurrent)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                return ResponsePolicyChannel.SendAsync(channel, request, origin, ct);
            }
        }

        /// <inheritdoc/>
        void ITypeMetadataInvalidator.InvalidateTypeMetadata()
        {
            InvalidateTypeMetadata();
        }

        /// <summary>
        /// Drops stale definitions without invalidating handles bound to this authenticated session.
        /// A registration refresh is rechecked under the identity guard to coalesce concurrent readers.
        /// </summary>
        internal void InvalidateTypeMetadata(ComplexTypeCoordinator? registrationOwner = null)
        {
            lock (m_requestContextIdentity)
            {
                if (m_complexTypes is { IsCurrent: true } owner &&
                    (registrationOwner == null ||
                        (ReferenceEquals(registrationOwner, owner) &&
                            !owner.RegistrationsCurrent)))
                {
                    TrackRetirement(owner.ResetMetadataAsync());
                }
            }
        }

        /// <summary>
        /// Retires pending work without waiting under the session identity or recovery gate.
        /// </summary>
        internal void RetireComplexTypes()
        {
            if (m_serviceAdapter == null)
            {
                return;
            }
            lock (m_requestContextIdentity)
            {
                m_batchClient?.Dispose();
                m_batchClient = null;
                RetireApplicationClient();
                if (m_complexTypes != null)
                {
                    TrackRetirement(m_complexTypes.DisposeAsync());
                    m_complexTypes = null;
                }
            }
        }

        /// <summary>
        /// Receives Publish on the internal pump. Ordered dispatch owns application delivery.
        /// </summary>
        internal ValueTask<PublishResponse> ReceivePublishAsync(
            RequestHeader? requestHeader, ArrayOf<SubscriptionAcknowledgement> acks, CancellationToken ct)
        {
            return ControlServices.PublishAsync(requestHeader, acks, ct);
        }

        /// <summary>
        /// Receives Republish for the subscription's ordered recovery path.
        /// </summary>
        internal ValueTask<RepublishResponse> ReceiveRepublishAsync(
            RequestHeader? requestHeader, uint subscriptionId, uint sequenceNumber, CancellationToken ct)
        {
            return ControlServices.RepublishAsync(requestHeader, subscriptionId, sequenceNumber, ct);
        }

        /// <summary>
        /// Resolves a complete notification before publication to subscribers and caches.
        /// </summary>
        internal ValueTask<NotificationMessage> MaterializeNotificationAsync(
            NotificationMessage message, CancellationToken ct)
        {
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

        /// <summary>
        /// Returns the coordinator for the current generation, never a retired worker.
        /// </summary>
        internal ComplexTypeCoordinator GetComplexTypes()
        {
            lock (m_requestContextIdentity)
            {
                if (m_disposeAsyncCalled)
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
                if (m_serviceAdapter == null)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                return m_complexTypes ??= new ComplexTypeCoordinator(this, ComplexTypes, m_timeProvider);
            }
        }

        private static ITransportChannel ValidateSessionChannel(
            ITransportChannel channel, ClientComplexTypeOptions? options)
        {
            if (channel == null)
            {
                throw new ArgumentNullException(nameof(channel));
            }
            options?.ForChannel(channel);
            return channel;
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

        private Task DisposeComplexTypesAsync()
        {
            RetireComplexTypes();
            ComplexTypeDeliveryFailed = null;
            return m_retiredTypes;
        }

        /// <summary>
        /// Reuses the normal operation-limit splitting and generated service methods, without
        /// re-entering delivery for each batch. The session owns the channel and request accounting.
        /// </summary>
        private sealed class BatchClient : SessionClientBatched
        {
            /// <summary>
            /// Binds the batch to the owner's request limits and the selected delivery generation.
            /// </summary>
            internal BatchClient(Session owner, ComplexValueOrigin origin)
                : base(owner.TransportChannel, owner.m_telemetry, owner)
            {
                m_owner = owner;
                m_origin = origin;
                ServiceDispatch = SendBatchAsync;
            }

            protected override void UpdateRequestHeader(IServiceRequest request, bool useDefaults, string serviceName)
            {
                m_origin.GetOwner();
                m_owner.UpdateRequestHeader(request, useDefaults, serviceName);
            }

            protected override void RequestCompleted(
                IServiceRequest request,
                IServiceResponse response,
                string serviceName)
            {
                m_owner.RequestCompleted(request, response, serviceName);
            }

            protected override void Dispose(bool disposing)
            {
                DisposeBorrowedClient();
                base.Dispose(disposing);
            }

            private ValueTask<IServiceResponse> SendBatchAsync(
                ITransportChannel channel,
                IServiceRequest request,
                CancellationToken ct)
            {
                return m_owner.SendForGenerationAsync(channel, request, m_origin, ct);
            }

            private readonly Session m_owner;
            private readonly ComplexValueOrigin m_origin;
        }

        private ISessionClientMethods? m_serviceAdapter;
        private ManagedSession? m_complexTypeOwner;
        private BatchClient? m_batchClient;
        private long m_fullLoadGeneration = -1;
        private long m_fullReloadGeneration = -1;
        private ComplexValueOrigin? m_borrowedTypes;
        private ComplexTypeCoordinator? m_complexTypes;
        private SessionRequestContext? m_applicationClient;
        private Session? m_applicationOwner;
        private Task m_retiredTypes = Task.CompletedTask;
    }

    /// <summary>
    /// Local delivery events are distinct from server Publish failures.
    /// </summary>
    internal static partial class SessionLog
    {
        /// <summary>
        /// Reports the failed physical message without logging its payload.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.SessionContinued + 0, Level = LogLevel.Error,
            Message = "Subscription {SubscriptionId} message {SequenceNumber} failed local delivery: {StatusCode}.")]
        public static partial void ComplexDeliveryFailed(
            this ILogger logger, uint subscriptionId, uint sequenceNumber, StatusCode statusCode);

        /// <summary>
        /// A failure observer must not interrupt protocol processing.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.SessionContinued + 1, Level = LogLevel.Error,
            Message = "The local delivery error handler failed.")]
        public static partial void ComplexDeliveryObserverFailed(this ILogger logger, Exception exception);

        /// <summary>
        /// Full loading is best effort: some types may still require manual registration.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.SessionContinued + 2, Level = LogLevel.Warning,
            Message = "Full complex type loading did not register every type. Unknown values may remain encoded.")]
        public static partial void IncompleteComplexTypeLoad(this ILogger logger);

        /// <summary>
        /// Reports a failed discovery shutdown without preventing the rest of the session from closing.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.SessionContinued + 3, Level = LogLevel.Error,
            Message = "Error retiring complex type discovery during session disposal.")]
        public static partial void ComplexTypeRetirementFailed(this ILogger logger, Exception exception);

        /// <summary>
        /// A traversal that did not reach the registration commit can run again on recovery.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.SessionContinued + 4, Level = LogLevel.Warning,
            Message = "Full complex type loading was interrupted. The next session recovery will retry it.")]
        public static partial void FullTypeLoadInterrupted(this ILogger logger, Exception exception);
    }
}
