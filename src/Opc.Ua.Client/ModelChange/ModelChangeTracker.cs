// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Client.Subscriptions;
using Opc.Ua.Client.Subscriptions.Streaming;
using MonitoringOptions = Opc.Ua.Client.Subscriptions.MonitoredItems.MonitoredItemOptions;

namespace Opc.Ua.Client.ModelChange
{
    /// <summary>
    /// Default <see cref="IModelChangeTracker"/> backed by a
    /// streaming subscription on the Server object's
    /// <c>GeneralModelChangeEventType</c> notifier.
    /// </summary>
    /// <remarks>
    /// The tracker invalidates lazy type definitions through the owning session supplied as
    /// the acknowledgement or namespace facet, or through the built-in session node cache.
    /// When only a custom cache or a stream is supplied and no session can be identified,
    /// the application is responsible for refreshing any private type definitions.
    /// </remarks>
    public sealed class ModelChangeTracker : IModelChangeTracker
    {
        private readonly IStreamingSubscription? m_streaming;
        private readonly ISubscriptionManager? m_subscriptionManager;
        private readonly ISessionAcknowledgements? m_acknowledgements;
        private readonly INodeCache? m_nodeCache;
        private readonly INamespaceTableRefresher? m_namespaceTables;
        private readonly ILogger m_logger;
        private readonly Lock m_stateLock = new();
        private CancellationTokenSource? m_cts;
        private Task? m_pumpTask;
        private Task? m_startReadyTask;

        /// <summary>
        /// Incremented for every pump this tracker starts, so a pump that is
        /// shutting down only clears <see cref="IsTracking"/> when it is still
        /// the current one.
        /// </summary>
        private long m_trackingEpoch;

        /// <summary>
        /// Callers of <see cref="StartTrackingAsync"/> still waiting for the
        /// current generation to become ready. The pump is torn down on an
        /// abandoned start only when the last of them gives up, so one
        /// caller's cancellation does not fail another that joined the start.
        /// </summary>
        private int m_startWaiters;
        private bool m_disposed;

        /// <inheritdoc/>
        public event EventHandler<ModelChangedEventArgs>? ModelChanged;

        /// <inheritdoc/>
        public bool IsTracking { get; private set; }

        /// <summary>
        /// Initializes a new model change tracker.
        /// </summary>
        /// <param name="streaming">Streaming subscription used to
        /// receive the server's model change events.</param>
        /// <param name="nodeCache">Optional node cache to invalidate
        /// when changes arrive.</param>
        /// <param name="logger">Optional logger.</param>
        /// <param name="namespaceTables">Optional namespace table to
        /// refresh when a change indicates that the server namespace
        /// array may have changed. Pass <c>null</c> to never refresh.
        /// <see cref="Session"/> and <see cref="ManagedSession"/> both
        /// implement <see cref="INamespaceTableRefresher"/>.</param>
        /// <exception cref="ArgumentNullException"><paramref name="streaming"/>
        /// is <c>null</c>.</exception>
        public ModelChangeTracker(
            IStreamingSubscription streaming,
            INodeCache? nodeCache = null,
            ILogger? logger = null,
            INamespaceTableRefresher? namespaceTables = null)
        {
            m_streaming = streaming ?? throw new ArgumentNullException(nameof(streaming));
            m_nodeCache = nodeCache;
            m_namespaceTables = namespaceTables;
            m_logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        }

        /// <summary>
        /// Creates a tracker with its own whole-message subscription. It confirms each
        /// message only after all model-change events were processed, without sharing
        /// acknowledgement ownership with application streams.
        /// </summary>
        /// <param name="subscriptionManager">The session's subscription manager.</param>
        /// <param name="acknowledgements">The same session's acknowledgement facet.</param>
        /// <param name="nodeCache">Optional node cache to invalidate.</param>
        /// <param name="logger">Optional logger.</param>
        /// <param name="namespaceTables">Optional namespace table refresher.</param>
        public ModelChangeTracker(
            ISubscriptionManager subscriptionManager,
            ISessionAcknowledgements acknowledgements,
            INodeCache? nodeCache = null,
            ILogger? logger = null,
            INamespaceTableRefresher? namespaceTables = null)
        {
            m_subscriptionManager = subscriptionManager ?? throw new ArgumentNullException(nameof(subscriptionManager));
            m_acknowledgements = acknowledgements ?? throw new ArgumentNullException(nameof(acknowledgements));
            m_nodeCache = nodeCache;
            m_namespaceTables = namespaceTables;
            m_logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        }

        /// <inheritdoc/>
        public async ValueTask StartTrackingAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            long waitEpoch;
            Task readyTask;

            lock (m_stateLock)
            {
                if (IsTracking)
                {
                    readyTask = m_startReadyTask ?? Task.CompletedTask;
                }
                else
                {
                    var ready = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);

                    // Do NOT link to the caller's token: it bounds the wait for
                    // the tracker to become ready, not the lifetime of the
                    // pump. Linking it makes a per-request token silently kill
                    // tracking as soon as that request completes.
                    m_cts = new CancellationTokenSource();
                    // Capture the token before launching the pump task so a racing
                    // StopTrackingAsync (which nulls m_cts) cannot NRE the lambda.
                    CancellationToken pumpToken = m_cts.Token;
                    long epoch = ++m_trackingEpoch;
                    m_startWaiters = 0;
                    m_startReadyTask = ready.Task;
                    m_pumpTask = Task.Run(
                        () => PumpAsync(ready, epoch, pumpToken),
                        CancellationToken.None);
                    IsTracking = true;
                    readyTask = ready.Task;
                }

                waitEpoch = m_trackingEpoch;
                m_startWaiters++;
            }

            try
            {
                // The caller's token bounds this wait; the catch below stops
                // the pump when the last waiter abandons it.
                await readyTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                CancellationTokenSource? cts = null;
                Task? pumpTask = null;
                bool detached = false;
                lock (m_stateLock)
                {
                    // Only tear down the generation this call waited for: a
                    // failing pump clears IsTracking from its own finally, so
                    // a concurrent caller can have installed a replacement by
                    // the time this cleanup runs, and stopping unconditionally
                    // would cancel that replacement instead. A caller that
                    // joined the start and is still waiting keeps it alive.
                    // The last-waiter decision and the detach share this lock
                    // so a caller cannot join a generation that is being torn
                    // down.
                    if (LeaveStartWaitLocked(waitEpoch))
                    {
                        detached = TryDetachLocked(out cts, out pumpTask);
                    }
                }
                if (detached)
                {
                    await CompleteStopAsync(cts, pumpTask).ConfigureAwait(false);
                }
                throw;
            }
            lock (m_stateLock)
            {
                LeaveStartWaitLocked(waitEpoch);
            }
        }

        /// <summary>
        /// Leaves the wait for <paramref name="epoch"/> to become ready.
        /// Returns <c>true</c> when this was the last waiter of the current
        /// generation. Must be called under <see cref="m_stateLock"/>.
        /// </summary>
        private bool LeaveStartWaitLocked(long epoch)
        {
            return m_trackingEpoch == epoch && --m_startWaiters == 0;
        }

        /// <inheritdoc/>
        public async ValueTask StopTrackingAsync(CancellationToken ct = default)
        {
            CancellationTokenSource? cts;
            Task? pumpTask;
            lock (m_stateLock)
            {
                if (!TryDetachLocked(out cts, out pumpTask))
                {
                    return;
                }
            }
            await CompleteStopAsync(cts, pumpTask).ConfigureAwait(false);
        }

        /// <summary>
        /// Detaches the current generation so no later caller can join it.
        /// Must be called under <see cref="m_stateLock"/>.
        /// </summary>
        private bool TryDetachLocked(out CancellationTokenSource? cts, out Task? pumpTask)
        {
            cts = null;
            pumpTask = null;

            // Not gated on IsTracking alone: a pump that ended or faulted
            // on its own already cleared the flag while leaving its token
            // source and task behind, and returning here would leak them -
            // the next StartTrackingAsync would overwrite the fields.
            if (!IsTracking && m_cts == null && m_pumpTask == null)
            {
                return false;
            }

            IsTracking = false;
            cts = m_cts;
            pumpTask = m_pumpTask;
            m_cts = null;
            m_pumpTask = null;
            m_startReadyTask = null;
            return true;
        }

        /// <summary>
        /// Cancels and awaits a detached generation.
        /// </summary>
        private static async ValueTask CompleteStopAsync(
            CancellationTokenSource? cts,
            Task? pumpTask)
        {
            if (cts != null)
            {
                try
                {
                    await cts.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // already disposed
                }
            }

            if (pumpTask != null)
            {
                try
                {
                    await pumpTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // expected
                }
            }

            cts?.Dispose();
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;
            await StopTrackingAsync().ConfigureAwait(false);
        }

        private async Task PumpAsync(
            TaskCompletionSource<bool> ready,
            long epoch,
            CancellationToken ct)
        {
            try
            {
                if (m_subscriptionManager != null)
                {
                    await PumpMessagesAsync(ready, ct).ConfigureAwait(false);
                    return;
                }
                EventFilter filter = BuildModelChangeFilter();
                var options = new MonitoringOptions
                {
                    StartNodeId = ObjectIds.Server,
                    AttributeId = Attributes.EventNotifier,
                    QueueSize = 50
                };

                IAsyncEnumerable<EventNotification> source = SubscribeModelChangeEvents(
                    filter, options, ready, ct);
                await foreach (EventNotification notification in source.ConfigureAwait(false))
                {
                    _ = await HandleNotificationAsync(notification, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                ready.TrySetCanceled(ct);
                // graceful shutdown
            }
            catch (Exception ex)
            {
                ready.TrySetException(ex);
                m_logger.ModelChangeTrackerPumpFailed(ex);
            }
            finally
            {
                // The pump is gone, so nothing is tracking any more. Leaving
                // IsTracking set would report a live tracker that never
                // delivers another model change and would make
                // StartTrackingAsync a no-op forever. The epoch check keeps a
                // dying pump from clearing the flag of its replacement.
                lock (m_stateLock)
                {
                    if (m_trackingEpoch == epoch)
                    {
                        IsTracking = false;
                    }
                }
            }
        }

        private IAsyncEnumerable<EventNotification> SubscribeModelChangeEvents(
            EventFilter filter,
            MonitoringOptions options,
            TaskCompletionSource<bool> ready,
            CancellationToken ct)
        {
            if (m_streaming is IStreamingSubscriptionReadiness readiness)
            {
                return readiness.SubscribeEventsAsync(
                    ObjectIds.Server,
                    filter,
                    options,
                    async (item, itemCt) =>
                    {
                        await item.WaitForMonitoredItemCreatedAsync(itemCt)
                            .ConfigureAwait(false);
                        ready.TrySetResult(true);
                    },
                    ct);
            }

            ready.TrySetResult(true);
            return m_streaming!.SubscribeEventsAsync(ObjectIds.Server, filter, options, ct);
        }

        /// <summary>
        /// Processes complete model-change messages on a dedicated, bounded subscription.
        /// </summary>
        private async Task PumpMessagesAsync(TaskCompletionSource<bool> ready, CancellationToken ct)
        {
            var messages = Channel.CreateBounded<SubscriptionNotificationMessage>(new BoundedChannelOptions(50)
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            ISubscription subscription = m_subscriptionManager!.Add(
                new MessageHandler(messages.Writer, ct),
                new OptionsMonitor<Subscriptions.SubscriptionOptions>(new Subscriptions.SubscriptionOptions
                {
                    PublishingEnabled = true,
                    DisableUnboundedItemMode = true
                }));
            try
            {
                if (!subscription.MonitoredItems.TryAdd(
                    "ModelChange",
                    new OptionsMonitor<MonitoringOptions>(new MonitoringOptions
                    {
                        StartNodeId = ObjectIds.Server,
                        AttributeId = Attributes.EventNotifier,
                        Filter = BuildModelChangeFilter(),
                        QueueSize = 50
                    }),
                    out Subscriptions.MonitoredItems.IMonitoredItem? item))
                {
                    throw new ServiceResultException(StatusCodes.BadUnexpectedError,
                        "The model-change monitored item could not be registered.");
                }
                await item!.WaitForMonitoredItemCreatedAsync(ct).ConfigureAwait(false);
                ready.TrySetResult(true);
                await foreach (SubscriptionNotificationMessage message in messages.Reader.ReadAllAsync(ct)
                    .ConfigureAwait(false))
                {
                    bool succeeded = true;
                    for (int i = 0; i < message.Notifications.Count; i++)
                    {
                        ArrayOf<EventNotification> events = message.Notifications[i].Events;
                        for (int j = 0; j < events.Count; j++)
                        {
                            succeeded &= await HandleNotificationAsync(events[j], ct).ConfigureAwait(false);
                        }
                    }
                    if (succeeded)
                    {
                        m_acknowledgements!.Confirm(message.Acknowledgement);
                    }
                }
            }
            finally
            {
                messages.Writer.TryComplete();
                await subscription.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Transfers complete messages to the tracker without dropping a partial message.
        /// </summary>
        private sealed class MessageHandler(
            ChannelWriter<SubscriptionNotificationMessage> writer,
            CancellationToken lifetime) : ISubscriptionNotificationMessageHandler
        {
            /// <inheritdoc/>
            public async ValueTask OnNotificationMessageAsync(
                SubscriptionNotificationMessage message, CancellationToken ct = default)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, ct);
                await writer.WriteAsync(message, linked.Token).ConfigureAwait(false);
            }
        }

        private static EventFilter BuildModelChangeFilter()
        {
            var filter = new EventFilter();
            filter.AddSelectClause(ObjectTypeIds.BaseEventType,
                QualifiedName.From(BrowseNames.EventId));
            filter.AddSelectClause(ObjectTypeIds.BaseEventType,
                QualifiedName.From(BrowseNames.EventType));
            filter.AddSelectClause(ObjectTypeIds.GeneralModelChangeEventType,
                QualifiedName.From(BrowseNames.Changes));

            filter.WhereClause.Push(FilterOperator.OfType,
                Variant.From(ObjectTypeIds.BaseModelChangeEventType));

            return filter;
        }

        private async ValueTask<bool> HandleNotificationAsync(
            EventNotification notification,
            CancellationToken ct)
        {
            Variant[] fields = notification.Fields.ToArray() ?? [];
            if (fields.Length < 3)
            {
                m_logger.ModelChangeTrackerInvalidNotification(fields.Length);
                return false;
            }

            Variant changesVariant = fields[2];

            var changes = new List<ModelChange>();
            bool requiresFullInvalidation = false;

            if (changesVariant.TryGetValue(out ArrayOf<ExtensionObject> extObjs))
            {
                foreach (ExtensionObject ext in extObjs)
                {
                    ModelChangeStructureDataType? change = ReadChange(ext);
                    if (change == null)
                    {
                        // A partial list cannot establish which cached nodes are still valid.
                        changes.Clear();
                        requiresFullInvalidation = true;
                        break;
                    }
                    changes.Add(new ModelChange(
                        (ModelChangeVerb)change.Verb,
                        change.Affected,
                        change.AffectedType));
                }
            }
            else
            {
                requiresFullInvalidation = true;
            }

            // Refresh the namespace table before anything else so
            // subscribers that re-browse from the ModelChanged handler —
            // and the per-node cache invalidation below — see NodeIds
            // from namespaces the server has just added.
            (bool namespaceTableRefreshed, bool succeeded) = await TryRefreshNamespaceTablesAsync(
                changes, requiresFullInvalidation, ct).ConfigureAwait(false);

            try
            {
                if (requiresFullInvalidation)
                {
                    m_nodeCache?.Clear();
                }
                else
                {
                    foreach (ModelChange change in changes)
                    {
                        InvalidateCache(change);
                    }
                }
            }
            catch (Exception ex)
            {
                succeeded = false;
                m_logger.ModelChangeTrackerFailedInvalidateCache(ex);
            }

            // The dedicated tracker can receive the same session through both facets.
            // Refresh its private definitions once, even if node cache invalidation failed.
            try
            {
                ITypeMetadataInvalidator? owner =
                    GetMetadataOwner(m_acknowledgements) ??
                    GetMetadataOwner(m_namespaceTables) ??
                    GetMetadataOwner((m_nodeCache as NodeCache)?.Session);
                if (owner != null)
                {
                    owner.InvalidateTypeMetadata();
                }
                else
                {
                    m_logger.ModelChangeTrackerNoMetadataOwner();
                }
            }
            catch (Exception ex)
            {
                succeeded = false;
                m_logger.ModelChangeTrackerFailedInvalidateCache(ex);
            }

            try
            {
                ModelChanged?.Invoke(this,
                    new ModelChangedEventArgs(changes, requiresFullInvalidation,
                        namespaceTableRefreshed));
            }
            catch (Exception ex)
            {
                succeeded = false;
                m_logger.ModelChangeTrackerSubscriberThrew(ex);
            }
            return succeeded;
        }

        private static ITypeMetadataInvalidator? GetMetadataOwner(object? source)
        {
            // Resolve a movable facade on every event, not when the tracker is constructed.
            return source as ITypeMetadataInvalidator ??
                (source as IActiveSessionSource)?.Current as ITypeMetadataInvalidator;
        }

        private ModelChangeStructureDataType? ReadChange(ExtensionObject entry)
        {
            if (entry.TryGetValue(out ModelChangeStructureDataType? change))
            {
                return change;
            }

            // This field belongs to the tracker's own select clause. Decode only
            // the standard control record, without discovery or changing the event.
            if (entry.CapturePolicy is not ComplexValueOrigin origin ||
                (entry.TypeId != DataTypeIds.ModelChangeStructureDataType &&
                    entry.TypeId != ObjectIds.ModelChangeStructureDataType_Encoding_DefaultBinary &&
                    entry.TypeId != ObjectIds.ModelChangeStructureDataType_Encoding_DefaultXml))
            {
                return null;
            }
            try
            {
                ComplexTypeCoordinator owner = origin.GetOwner();
                return entry.TryDecodeRetained(owner.Source, out IEncodeable? decoded) && owner.IsCurrent
                    ? decoded as ModelChangeStructureDataType
                    : null;
            }
            catch (ServiceResultException ex)
            {
                m_logger.ModelChangeRecordDecodeFailed(ex.StatusCode);
                return null;
            }
        }

        /// <summary>
        /// Re-reads the server namespace table when the reported change
        /// indicates that the server namespace array may have changed.
        /// A failure is logged and swallowed: the model change itself
        /// must still be surfaced and the pump must keep running.
        /// </summary>
        /// <returns>Whether a refresh occurred and whether the required work succeeded.</returns>
        private async ValueTask<(bool Refreshed, bool Succeeded)> TryRefreshNamespaceTablesAsync(
            IReadOnlyList<ModelChange> changes,
            bool requiresFullInvalidation,
            CancellationToken ct)
        {
            INamespaceTableRefresher? namespaceTables = m_namespaceTables;
            if (namespaceTables == null)
            {
                return (false, true);
            }
            try
            {
                // A redundant session can lose its leader while we inspect NamespaceUris.
                if (!RequiresNamespaceTableRefresh(namespaceTables, changes, requiresFullInvalidation))
                {
                    return (false, true);
                }
                await namespaceTables.FetchNamespaceTablesAsync(ct)
                    .ConfigureAwait(false);
                return (true, true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                m_logger.ModelChangeTrackerFailedRefreshNamespaceTables(ex);
                return (false, false);
            }
        }

        /// <summary>
        /// Whether a reported change means the client's namespace table
        /// can no longer be trusted. A server that appends a namespace
        /// uri while running (for example when a NodeManager is
        /// registered live) updates <c>Server_NamespaceArray</c> and
        /// reports the change without per-node detail, so an
        /// unqualified change is treated as a namespace change too.
        /// </summary>
        private static bool RequiresNamespaceTableRefresh(
            INamespaceTableRefresher namespaceTables,
            IReadOnlyList<ModelChange> changes,
            bool requiresFullInvalidation)
        {
            if (requiresFullInvalidation)
            {
                return true;
            }
            int knownNamespaces = namespaceTables.NamespaceUris.Count;
            foreach (ModelChange change in changes)
            {
                if (change.AffectedNode == VariableIds.Server_NamespaceArray)
                {
                    return true;
                }
                if (IsUnresolvable(change.AffectedNode, knownNamespaces) ||
                    IsUnresolvable(change.TypeDefinition, knownNamespaces))
                {
                    return true;
                }
            }
            return false;

            static bool IsUnresolvable(NodeId nodeId, int knownNamespaces) =>
                !nodeId.IsNull && nodeId.NamespaceIndex >= knownNamespaces;
        }

        private void InvalidateCache(ModelChange change)
        {
            if (m_nodeCache == null || change.Verb == ModelChangeVerb.None)
            {
                return;
            }

            // Targeted per-node invalidation. Falls back to Clear()
            // automatically through the INodeCache default impl when
            // an implementation doesn't override per-node eviction.
            m_nodeCache.InvalidateNode(change.AffectedNode);
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="ModelChangeTracker"/>.
    /// </summary>
    internal static partial class ModelChangeTrackerLog
    {
        [LoggerMessage(EventId = ClientEventIds.ModelChangeTracker + 0, Level = LogLevel.Error,
            Message = "ModelChangeTracker pump failed")]
        public static partial void ModelChangeTrackerPumpFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ModelChangeTracker + 1, Level = LogLevel.Warning,
            Message = "ModelChangeTracker failed to invalidate cache")]
        public static partial void ModelChangeTrackerFailedInvalidateCache(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ModelChangeTracker + 2, Level = LogLevel.Error,
            Message = "ModelChangeTracker subscriber threw")]
        public static partial void ModelChangeTrackerSubscriberThrew(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ModelChangeTracker + 3, Level = LogLevel.Warning,
            Message = "ModelChangeTracker failed to refresh the namespace table")]
        public static partial void ModelChangeTrackerFailedRefreshNamespaceTables(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ModelChangeTracker + 4, Level = LogLevel.Warning,
            Message = "ModelChangeTracker received an incomplete event with {FieldCount} fields")]
        public static partial void ModelChangeTrackerInvalidNotification(this ILogger logger, int fieldCount);

        /// <summary>
        /// Reports fallback to full invalidation when a retained control record cannot be read.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.ModelChangeTrackerContinued + 0, Level = LogLevel.Warning,
            Message = "Could not decode a model change ({StatusCode}); invalidating the entire node cache.")]
        public static partial void ModelChangeRecordDecodeFailed(this ILogger logger, StatusCode statusCode);

        /// <summary>
        /// Reports when a standalone tracker cannot refresh a session's private definitions.
        /// </summary>
        [LoggerMessage(EventId = ClientEventIds.ModelChangeTrackerContinued + 1, Level = LogLevel.Debug,
            Message = "No owning session was available to invalidate lazy type definitions after a model change.")]
        public static partial void ModelChangeTrackerNoMetadataOwner(this ILogger logger);
    }
}
