// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Hosts a raw provider: the host owns the data change monitored items and samples them through
    /// <see cref="INodeProvider.ReadAsync"/>.
    /// </summary>
    /// <remarks>
    /// An item needs only the NodeId, so the host restores the items of a durable subscription
    /// after a restart and hands the items over when the provider is replaced at runtime.
    /// </remarks>
    internal sealed class SampledNodeProviderNodeManager :
        NodeProviderNodeManager,
        INodeManagerMonitoredItemSource
    {
        public SampledNodeProviderNodeManager(
            INodeProviderContext context,
            INodeProvider provider,
            ApplicationConfiguration? configuration)
            : base(context, provider, configuration)
        {
            if (configuration?.ServerConfiguration is { } limits)
            {
                m_maxDurableQueueSize = (uint)limits.MaxDurableNotificationQueueSize;
                m_samplingRates = limits.AvailableSamplingRates.ToArray() ?? [];
            }
            m_logger = context.Telemetry.CreateLogger<SampledNodeProviderNodeManager>();
            // WaitForSamplingAsync decides how long a caller waits. The work itself has no limit.
            m_requestWork = new BackgroundTaskScope(
                nameof(SampledNodeProviderNodeManager),
                context.Telemetry,
                drainTimeout: Timeout.InfiniteTimeSpan);
            m_stopping = m_requestWork.ShutdownToken;
            m_items = new SamplingGroupMonitoredItemManager(
                this,
                Server,
                new SamplingGroupManager(Server, this, MaxQueueSize, m_maxDurableQueueSize, m_samplingRates));
        }

        /// <summary>
        /// How long the teardown waits for the requests and the samples that still read from the
        /// provider, from the moment the sampling stops.
        /// </summary>
        internal TimeSpan DrainLimit { get; set; } = TimeSpan.FromSeconds(30);

        /// <inheritdoc/>
        /// <remarks>
        /// The server goes on without a provider that is still read after <see cref="DrainLimit"/>. The
        /// disposal of the host stops it once the reads have ended.
        /// </remarks>
        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            m_isDeletionPending = true;
            // no sample may reach a provider that is stopped.
            if (!await WaitForSamplingAsync(cancellationToken).ConfigureAwait(false))
            {
                EndService();
                return;
            }
            try
            {
                await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
                m_isDeletionPending = false;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // the caller learns that the provider failed to stop, and can delete once more.
                m_isDeletionPending = false;
                throw;
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A provider that is still read after <see cref="DrainLimit"/> is stopped and disposed in the
        /// background, once the reads have ended.
        /// </remarks>
        private protected override async ValueTask DisposeProviderAsync()
        {
            if (await WaitForSamplingAsync(CancellationToken.None).ConfigureAwait(false))
            {
                await DisposeSampledProviderAsync().ConfigureAwait(false);
            }
            else
            {
                _ = Task.Run(DisposeLateAsync, CancellationToken.None);
            }

            async Task DisposeLateAsync()
            {
                try
                {
                    await StopSamplingAsync().ConfigureAwait(false);
                    await DisposeSampledProviderAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    m_logger.LateProviderDisposalFailed(exception);
                }
            }

            async ValueTask DisposeSampledProviderAsync()
            {
                try
                {
                    if (m_isDeletionPending)
                    {
                        // the deletion did not wait until the reads had ended.
                        await base.DeleteAddressSpaceAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    try
                    {
                        await base.DisposeProviderAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        m_requestWork.Dispose();
                        m_items.Dispose();
                        m_registrationLock.Dispose();
                        m_continuations.Dispose();
                        m_continuationCalls.Dispose();
                    }
                }
            }
        }

        /// <inheritdoc/>
        public override async ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default)
        {
            bool isServed = await TryRunAsync(
                ct => CreateItemsAsync(
                    context,
                    subscriptionId,
                    publishingInterval,
                    timestampsToReturn,
                    operations,
                    createDurable,
                    monitoredItemIdFactory,
                    ct),
                cancellationToken).ConfigureAwait(false);
            for (int ii = 0; !isServed && ii < operations.Length; ii++)
            {
                MonitoredItemCreateOperation operation = operations.Span[ii];
                if (operation.Handle != null && operation.MonitoredItem == null)
                {
                    // the nodes go with their provider.
                    operation.SetError(StatusCodes.BadNodeIdUnknown);
                }
            }
        }

        private async ValueTask CreateItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken)
        {
            ServerSystemContext systemContext = GetSystemContext(context);
            var accepted = new List<(
                MonitoredItemCreateOperation Operation,
                NodeHandle Handle,
                AsyncCustomNodeManager.ValidateMonitoringFilterResult Filter)>(operations.Length);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemCreateOperation operation = operations.Span[ii];
                if (operation.Handle is not { } handle)
                {
                    continue;
                }
                MonitoredItemCreateRequest request = operation.Request;
                uint attributeId = request.ItemToMonitor.AttributeId;
                (ServiceResult error, NodeMetadata? metadata) = await GetMonitoredNodeAsync(
                    context, handle, attributeId, cancellationToken).ConfigureAwait(false);
                if (metadata != null)
                {
                    error = await ValidateRolePermissionsAsync(
                        context,
                        handle.NodeId,
                        MonitoredReadAuthorization.PermissionFor(attributeId),
                        cancellationToken).ConfigureAwait(false);
                }
                if (metadata == null || ServiceResult.IsBad(error))
                {
                    operation.SetError(error);
                    continue;
                }
                AsyncCustomNodeManager.ValidateMonitoringFilterResult filter = await ValidateFilterAsync(
                    context,
                    handle,
                    metadata,
                    attributeId,
                    request.RequestedParameters.Filter,
                    isRouted: true,
                    cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(filter.StatusCode))
                {
                    operation.SetError(filter.StatusCode);
                    continue;
                }
                accepted.Add((operation, handle, filter));
            }
            double[] minimumIntervals = await ReadMinimumSamplingIntervalsAsync(
                accepted.ConvertAll(entry => (entry.Handle, entry.Operation.Request.ItemToMonitor.AttributeId)),
                cancellationToken).ConfigureAwait(false);

            var created = new List<(MonitoredItemCreateOperation Operation, ISampledDataChangeMonitoredItem Item)>(
                accepted.Count);
            int completed = 0;
            try
            {
                for (int ii = 0; ii < accepted.Count; ii++)
                {
                    (MonitoredItemCreateOperation operation, NodeHandle handle,
                        AsyncCustomNodeManager.ValidateMonitoringFilterResult filter) = accepted[ii];
                    MonitoringParameters parameters = operation.Request.RequestedParameters;
                    ISampledDataChangeMonitoredItem item = m_items.CreateUnsampledItem(
                        context,
                        handle,
                        subscriptionId,
                        publishingInterval,
                        timestampsToReturn,
                        operation.Request,
                        filter.Range,
                        filter.FilterToUse,
                        ReviseSamplingInterval(
                            parameters.SamplingInterval, publishingInterval, minimumIntervals[ii]),
                        minimumIntervals[ii],
                        createDurable,
                        monitoredItemIdFactory);
                    created.Add((operation, item));
                    if (MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? native))
                    {
                        native.SetRange(context, filter.Range, MonitoredItemBinding.Get(item).SourceRevision);
                    }
                }
                // the provider can have changed the access since the check above. It does not read a
                // value the subscriber may not see: the item reports the denial. As for a sample, a provider
                // that throws from here on fails only the items it has not answered, which report the failure.
                var denials = new ServiceResult?[created.Count];
                var readable = new List<ISampledDataChangeMonitoredItem>(created.Count);
                for (int ii = 0; ii < denials.Length; ii++)
                {
                    ISampledDataChangeMonitoredItem item = created[ii].Item;
                    ServiceResult permission;
                    try
                    {
                        permission = await ValidateRolePermissionsAsync(
                            context,
                            item.ManagerHandle!.NodeId,
                            MonitoredReadAuthorization.PermissionFor(item.AttributeId),
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (IsProviderFailure(exception, cancellationToken))
                    {
                        permission = ReportSampleFailure(exception);
                    }
                    if (ServiceResult.IsBad(permission))
                    {
                        denials[ii] = permission;
                    }
                    else
                    {
                        readable.Add(item);
                    }
                }
                (DataValue[] values, ServiceResult[] errors, long readTime) = await ReadItemsAsync(
                    context, readable, cancellationToken).ConfigureAwait(false);
                int read = 0;
                for (; completed < created.Count; completed++)
                {
                    (MonitoredItemCreateOperation operation, ISampledDataChangeMonitoredItem item) = created[completed];
                    DataValue value = default;
                    ServiceResult error = ServiceResult.Good;
                    ServiceResult? denial = denials[completed];
                    bool isRead = denial == null;
                    if (denial == null)
                    {
                        value = values[read];
                        error = errors[read++];
                        if (IsRefused(error, value, out ServiceResult? refusal))
                        {
                            Discard(systemContext, item);
                            operation.SetError(refusal);
                            continue;
                        }
                        // the provider can change the access to a node while it reads the value. The check
                        // reads a value that depends on the user again.
                        DeliveryAccess access;
                        try
                        {
                            access = await CheckDeliveryAsync(
                                context, item.ManagerHandle!, item.GetReadValueId(), cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception exception) when (IsProviderFailure(exception, cancellationToken))
                        {
                            access = new DeliveryAccess(ReportSampleFailure(exception));
                        }
                        if (ServiceResult.IsBad(access.Status))
                        {
                            denial = access.Status;
                        }
                        else if (MonitoredReadAuthorization.DependsOnUser(item.AttributeId))
                        {
                            value = access.Value;
                            error = access.Status;
                        }
                    }
                    // a provider can ignore the cancellation, and an item that nothing samples is no result.
                    cancellationToken.ThrowIfCancellationRequested();
                    bool isQueued = Queue(
                        context,
                        item,
                        denial == null ? value : CreateDenial(denial),
                        denial ?? error,
                        ignoreFilters: false,
                        initialValue: true);
                    if (isQueued && isRead && MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? native))
                    {
                        native.MarkSourceRead(readTime);
                    }
                    m_items.StartSampling(context, item, isQueued);
                    operation.SetResult(item);
                }
            }
            finally
            {
                // the stop cancels its token before it takes the lock to end the sampling: it is seen
                // here, or it finds the items of this request.
                await m_registrationLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    // a provider that stops samples none of the items, so those that are complete are no
                    // result either.
                    int discarded = m_stopping.IsCancellationRequested ? completed : 0;
                    for (int ii = 0; ii < discarded; ii++)
                    {
                        (MonitoredItemCreateOperation operation, ISampledDataChangeMonitoredItem item) = created[ii];
                        if (ReferenceEquals(operation.MonitoredItem, item))
                        {
                            Discard(systemContext, item);
                            operation.SetResult(null!, StatusCodes.BadNodeIdUnknown);
                        }
                    }
                    // items without a result after a failure or a cancellation.
                    for (; completed < created.Count; completed++)
                    {
                        Discard(systemContext, created[completed].Item);
                    }
                    m_items.ApplyChanges();
                }
                finally
                {
                    m_registrationLock.Release();
                }
            }
        }

        /// <inheritdoc/>
        public override async ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default)
        {
            bool isServed = await TryRunAsync(
                ct => ModifyItemsAsync(context, timestampsToReturn, operations, ct),
                cancellationToken).ConfigureAwait(false);
            for (int ii = 0; !isServed && ii < operations.Length; ii++)
            {
                MonitoredItemModifyOperation operation = operations.Span[ii];
                if (operation.MonitoredItem is { DataChangeItem: not null, ManagerHandle: not null })
                {
                    // the nodes go with their provider.
                    operation.SetError(StatusCodes.BadNodeIdUnknown);
                }
            }
        }

        private async ValueTask ModifyItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken)
        {
            ServerSystemContext systemContext = GetSystemContext(context);
            var accepted = new List<(
                MonitoredItemModifyOperation Operation,
                ISampledDataChangeMonitoredItem Item,
                AsyncCustomNodeManager.ValidateMonitoringFilterResult Filter)>(operations.Length);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemModifyOperation operation = operations.Span[ii];
                if (operation.MonitoredItem is not { DataChangeItem: { } item, ManagerHandle: { } handle })
                {
                    continue;
                }
                (ServiceResult error, NodeMetadata? metadata) = await GetMonitoredNodeAsync(
                    context, handle, item.AttributeId, cancellationToken).ConfigureAwait(false);
                if (metadata == null)
                {
                    operation.SetError(error);
                    continue;
                }
                AsyncCustomNodeManager.ValidateMonitoringFilterResult filter = await ValidateFilterAsync(
                    context,
                    handle,
                    metadata,
                    item.AttributeId,
                    operation.Request.RequestedParameters.Filter,
                    isRouted: true,
                    cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(filter.StatusCode))
                {
                    operation.SetError(filter.StatusCode);
                    continue;
                }
                accepted.Add((operation, item, filter));
            }
            double[] minimumIntervals = await ReadMinimumSamplingIntervalsAsync(
                accepted.ConvertAll(entry => (entry.Operation.MonitoredItem.ManagerHandle!, entry.Item.AttributeId)),
                cancellationToken).ConfigureAwait(false);
            // not while a restored item begins to be sampled with the settings it had before.
            await m_registrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // from here on all of the items are modified, or none.
                cancellationToken.ThrowIfCancellationRequested();
                for (int ii = 0; ii < accepted.Count; ii++)
                {
                    (MonitoredItemModifyOperation operation, ISampledDataChangeMonitoredItem item,
                        AsyncCustomNodeManager.ValidateMonitoringFilterResult filter) = accepted[ii];
                    IMonitoredItem monitoredItem = operation.MonitoredItem;
                    MonitoringParameters parameters = operation.Request.RequestedParameters;
                    // a negative sampling interval selects the publishing interval (OPC 10000-4 7.21).
                    double publishingInterval = monitoredItem.SubscriptionCallback is ISubscription subscription
                        ? subscription.PublishingInterval
                        : item.SamplingInterval;
                    // a replacement can have taken the item over since the provider was asked. The item has
                    // the interval of that one then, and the modification is refused.
                    DataChangeMonitoredItem? native = null;
                    if (IsRegistered(item) && MonitoredItemFastPath.TryGetNative(item, out native))
                    {
                        native.SetMinimumSamplingInterval(minimumIntervals[ii]);
                    }
                    ServiceResult? error = m_items.ModifyMonitoredItem(
                        systemContext,
                        context.DiagnosticsMask,
                        timestampsToReturn,
                        filter.FilterToUse,
                        filter.Range,
                        ReviseSamplingInterval(
                            parameters.SamplingInterval, publishingInterval, minimumIntervals[ii]),
                        ReviseQueueSize(monitoredItem.IsDurable, parameters.QueueSize),
                        item,
                        operation.Request);
                    if (!ServiceResult.IsBad(error))
                    {
                        native?.SetRange(context, filter.Range, MonitoredItemBinding.Get(item).SourceRevision);
                    }
                    operation.SetError(error);
                }
            }
            finally
            {
                m_items.ApplyChanges();
                m_registrationLock.Release();
            }
        }

        /// <inheritdoc/>
        public override async ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetSystemContext(context);
            await m_registrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (MonitoredItemOperation operation in operations.Span)
                {
                    if (operation.MonitoredItem is { DataChangeItem: { } item, ManagerHandle: { } handle })
                    {
                        operation.SetError(m_items.DeleteMonitoredItem(systemContext, item, handle));
                    }
                }
                m_items.ApplyChanges();
            }
            finally
            {
                m_registrationLock.Release();
            }
        }

        /// <inheritdoc/>
        public override async ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetSystemContext(context);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemOperation operation = operations.Span[ii];
                if (operation.MonitoredItem is { DataChangeItem: { } item, ManagerHandle: { } handle })
                {
                    (ServiceResult error, _) = await m_items
                        .SetMonitoringModeAsync(systemContext, item, monitoringMode, handle, cancellationToken)
                        .ConfigureAwait(false);
                    operation.SetError(error);
                }
            }
            m_items.ApplyChanges();
        }

        /// <inheritdoc/>
        public override ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            foreach (MonitoredItemOperation operation in operations.Span)
            {
                if (sendInitialValues && !transferOptions.DeferInitialValues)
                {
                    operation.MonitoredItem.SetupResendDataTrigger();
                }
                operation.SetError(ServiceResult.Good);
            }
            return default;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The items are registered at once, but the provider is read for them only when the server
        /// runs, see <see cref="ContinueItemsAsync"/>.
        /// </remarks>
        public override async ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            // the items a provider that stops leaves alone stay unresolved.
            _ = await TryRunAsync(
                ct => RestoreItemsAsync(itemsToRestore, monitoredItems, savedOwnerIdentity, ct),
                cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask RestoreItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken)
        {
            ServerSystemContext systemContext = Server.DefaultSystemContext.Copy();
            var restoredItems = new List<ISampledDataChangeMonitoredItem>();
            try
            {
                for (int ii = 0; ii < itemsToRestore.Count; ii++)
                {
                    IStoredMonitoredItem stored = itemsToRestore[ii];
                    // the handle claims the node, as for a request. The start of the server does not wait for
                    // more: whether the provider has the node is found out once the server runs.
                    if (stored.IsRestored ||
                        await ResolveOwnAsync(stored.NodeId, cancellationToken).ConfigureAwait(false) is not
                            { } handle)
                    {
                        continue;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    // as a source that reports its changes: nothing samples the item yet.
                    stored.SourceSamplingInterval = 0;
                    stored.QueueSize = ReviseQueueSize(stored.IsDurable, stored.QueueSize);
                    if (m_items.RestoreMonitoredItem(
                        Server,
                        this,
                        systemContext,
                        handle,
                        stored,
                        savedOwnerIdentity,
                        s_addNoNode,
                        out ISampledDataChangeMonitoredItem restored))
                    {
                        stored.IsRestored = true;
                        monitoredItems[ii] = restored;
                        restoredItems.Add(restored);
                    }
                }
            }
            finally
            {
                m_items.ApplyChanges();
                if (restoredItems.Count > 0)
                {
                    m_requestWork.Run(
                        nameof(ContinueItemsAsync),
                        ct => ContinueItemsAsync(restoredItems, savedOwnerIdentity, ignoreFilters: false, ct));
                }
            }
        }

        /// <summary>
        /// Begins to sample registered items that nothing samples yet, once the server runs. The items of
        /// stored subscriptions are restored before that, when the provider may not be ready to be read:
        /// what it answers then would decide for good whether the filter of the item fits, and which
        /// interval and EURange the item has. The provider is read for each item on its own. An item whose read
        /// does not return keeps no other one waiting for long, and a provider that blocks its caller holds a
        /// limited number of threads, however many items and stored subscriptions there are.
        /// </summary>
        /// <param name="items">The items.</param>
        /// <param name="savedOwnerIdentity">The owner of the items that belong to no session.</param>
        /// <param name="ignoreFilters">Whether the first value is queued also when the filter would skip it.</param>
        /// <param name="cancellationToken">Ends the attempts.</param>
        private async ValueTask ContinueItemsAsync(
            List<ISampledDataChangeMonitoredItem> items,
            IUserIdentity savedOwnerIdentity,
            bool ignoreFilters,
            CancellationToken cancellationToken)
        {
            await SamplingGroup.WaitUntilRunningAsync(Server, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(items.ConvertAll(ContinueAsync)).ConfigureAwait(false);

            async Task ContinueAsync(ISampledDataChangeMonitoredItem item)
            {
                for (bool isFirst = true; ; isFirst = false)
                {
                    await m_continuations.WaitAsync(cancellationToken).ConfigureAwait(false);
                    // a provider can also block the thread that calls it.
                    var attempt = Task.Run(() => TryContinueAsync(item), cancellationToken);
                    bool isOverdue = false;
                    try
                    {
                        // the token of the attempt ends it: the wait for it goes on below in any case, because
                        // the host does not stop the provider while it is read.
                        await attempt.WaitAsync(GetTurn(), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (TimeoutException) when (!attempt.IsFaulted)
                    {
                        // the next item has its turn.
                        isOverdue = true;
                        Interlocked.Increment(ref m_overdueContinuations);
                    }
                    finally
                    {
                        m_continuations.Release();
                    }
                    ServiceResult result;
                    try
                    {
                        result = await attempt.ConfigureAwait(false);
                    }
                    finally
                    {
                        if (isOverdue)
                        {
                            Interlocked.Decrement(ref m_overdueContinuations);
                        }
                    }
                    if (!ServiceResult.IsBad(result))
                    {
                        return;
                    }
                    if (isFirst)
                    {
                        m_logger.ItemNotContinued(item.Id, result);
                    }
                    await Task.Delay(kContinueRetryInterval, cancellationToken).ConfigureAwait(false);
                }
            }

            // the more reads do not return, the sooner the next item has its turn: a provider that hangs for most
            // of its nodes delays the others by seconds, not by a second for every few of them.
            TimeSpan GetTurn()
            {
                int overdue = Volatile.Read(ref m_overdueContinuations);
                return TimeSpan.FromTicks(s_longestTurn.Ticks / (1 + (overdue / kMaxContinuedItems)));
            }

            async Task<ServiceResult> TryContinueAsync(ISampledDataChangeMonitoredItem item)
            {
                try
                {
                    return await ContinueItemAsync(item, savedOwnerIdentity, ignoreFilters, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (IsProviderFailure(exception, cancellationToken))
                {
                    return ToError(exception);
                }
            }
        }

        /// <summary>
        /// Reads the settings and the first value of a registered item, and begins to sample it. An item
        /// whose node is gone, or has changed so that the filter does not fit any more, becomes unresolved:
        /// the server adopts it once a provider can.
        /// </summary>
        /// <returns>A bad status when the item has to be tried again.</returns>
        private async ValueTask<ServiceResult> ContinueItemAsync(
            ISampledDataChangeMonitoredItem item,
            IUserIdentity savedOwnerIdentity,
            bool ignoreFilters,
            CancellationToken cancellationToken)
        {
            IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(item);
            for (int ii = 1; ii <= kMaxPreparations; ii++)
            {
                long sourceRevision = binding.SourceRevision;
                long settingsRevision = binding.SettingsRevision;
                if (!IsPending(sourceRevision))
                {
                    return ServiceResult.Good;
                }
                // CA2000: the session or the item owns the shared context, so callers never dispose it.
#pragma warning disable CA2000
                OperationContext subscriber = GetSubscriber(item);
#pragma warning restore CA2000
                ServiceResult error;
                AdoptedSource? source = null;
                try
                {
                    (error, source) = await PrepareAsync(subscriber).ConfigureAwait(false);
                }
                catch (Exception exception) when (IsProviderFailure(exception, cancellationToken))
                {
                    error = ToError(exception);
                }
                NodeManagerGeneration? released = null;
                if (source == null && NodeManagerLifecycle.IsExpectedMonitoredItemIncompatibility(error))
                {
                    released = NodeManagerEventSources.GetItemSourceGeneration(Server, this, binding);
                    await released.CompleteSourceReleasesAsync(item, cancellationToken).ConfigureAwait(false);
                }
                await m_registrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsPending(sourceRevision))
                    {
                        // deleted, or another source has it.
                        return ServiceResult.Good;
                    }
                    if (binding.SettingsRevision != settingsRevision)
                    {
                        // the client has modified the item meanwhile: what was found out does not count.
                        continue;
                    }
                    if (released != null)
                    {
                        NodeHandle handle = item.ManagerHandle!;
                        ServiceResult result = ReleaseSource(item, binding, released, sourceRevision);
                        if (ServiceResult.IsBad(result) ||
                            binding.IsRemoved ||
                            binding.IsDisposed ||
                            binding.TryInvalidateRejectedSource(sourceRevision, settingsRevision, subscriber))
                        {
                            return result;
                        }
                        // the filter may fit for the one the item belongs to now.
                        result = RegisterAgain(handle, sourceRevision);
                        if (ServiceResult.IsBad(result))
                        {
                            return result;
                        }
                        continue;
                    }
                    // the session can have changed since the value was read.
                    // CA2000: the shared context is owned by the item and never disposed by callers.
#pragma warning disable CA2000
                    OperationContext context = MonitoredReadAuthorization.GetSubscriberContext(item);
#pragma warning restore CA2000
                    if (source == null)
                    {
                        _ = Queue(
                            context, item, CreateDenial(error), error, ignoreFilters: false, initialValue: false);
                        return error;
                    }
                    if (!Continue(item, source, ignoreFilters))
                    {
                        // the item has another subscriber by now, or the grants of its subscriber have changed.
                        continue;
                    }
                    m_items.ContinueSampling(
                        context, item, initialValueQueued: true, item.EffectiveIdentity ?? savedOwnerIdentity);
                    m_items.ApplyChanges();
                    return ServiceResult.Good;
                }
                finally
                {
                    m_registrationLock.Release();
                }
            }
            return ServiceResult.Create(
                StatusCodes.BadInvalidState, "The item changes faster than the provider is read.");

            async ValueTask<(ServiceResult Error, AdoptedSource? Source)> PrepareAsync(OperationContext subscriber)
            {
                using IDisposable limit = m_continuationCalls.Apply();
                return await PrepareAdoptionAsync(item, subscriber, reportsFailure: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            // registers the item like after its restore: nothing samples it yet.
            ServiceResult RegisterAgain(NodeHandle handle, long sourceRevision)
            {
                using var context = new OperationContext(item);
                (ServiceResult result, _) = ((IMonitoredItemSourceManager)m_items).AdoptSource(
                    GetSystemContext(context),
                    handle,
                    item,
                    s_addNoNode,
                    s_removeNoNode,
                    sourceRevision,
                    new MonitoredItemAdoption(sourceRevision) { Bound = static () => false });
                return result;
            }

            bool IsPending(long sourceRevision)
            {
                return binding.SourceRevision == sourceRevision &&
                    item.MinimumSamplingInterval == 0 &&
                    IsRegistered(item);
            }
        }

        /// <summary>
        /// Whether this host still has the item. The answer counts as long as the caller holds the
        /// registration lock.
        /// </summary>
        private bool IsRegistered(ISampledDataChangeMonitoredItem item)
        {
            return m_items.MonitoredItems.TryGetValue(item.Id, out IMonitoredItem? current) &&
                ReferenceEquals(current, item);
        }

        /// <summary>
        /// Takes over the settings an item has at this provider, and queues its first value.
        /// </summary>
        /// <returns>
        /// <c>false</c> when the item belongs to another subscriber since the provider was read, or the grants
        /// of its subscriber have changed: neither the value nor the EURange counts then, and nothing samples
        /// the item until the host has read the provider again.
        /// </returns>
        private static bool Continue(ISampledDataChangeMonitoredItem item, AdoptedSource source, bool ignoreFilters)
        {
            if (!MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? native))
            {
                item.QueueValue(source.Value, source.Error, ignoreFilters);
                return true;
            }
            if (!native.TryContinue(
                source.Context,
                source.Range,
                source.SamplingInterval,
                source.MinimumInterval,
                source.Value,
                source.Error,
                ignoreFilters))
            {
                return false;
            }
            native.MarkSourceRead(source.ReadTime);
            return true;
        }

        /// <summary>
        /// The context of the subscriber an item has now, which its session or the item owns. It stays the
        /// same as long as the subscriber and its grants do.
        /// </summary>
        private OperationContext GetSubscriber(IMonitoredItem item)
        {
            // the channel of the session counts, as for a sample.
            _ = MonitoredReadAuthorization.TryRefreshIdentity(Server, item.Session);
            // CA2000: the session or the item owns the shared context, so callers never dispose it.
#pragma warning disable CA2000
            return MonitoredReadAuthorization.GetSubscriberContext(item);
#pragma warning restore CA2000
        }

        /// <summary>
        /// Whether an item still belongs to the subscriber with a context, whose grants are the same.
        /// </summary>
        private bool IsSubscriber(IMonitoredItem item, OperationContext subscriber)
        {
            // CA2000: the session or the item owns the shared context, so callers never dispose it.
#pragma warning disable CA2000
            return ReferenceEquals(GetSubscriber(item), subscriber);
#pragma warning restore CA2000
        }

        /// <inheritdoc/>
        /// <remarks>The host queues no notifications outside the monitored items.</remarks>
        Func<CancellationToken, ValueTask>? INodeManagerMonitoredItemSource.GetNotificationDrain(NodeId nodeId)
        {
            return null;
        }

        /// <inheritdoc/>
        async ValueTask<ServiceResult> INodeManagerMonitoredItemSource.ValidateSourceAsync(
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            ServiceResult result = StatusCodes.BadNodeIdUnknown;
            bool isServed = await TryRunAsync(
                async ct => result = await ValidateItemAsync(monitoredItem, ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            return isServed ? result : StatusCodes.BadNodeIdUnknown;
        }

        /// <summary>
        /// Checks whether the provider can take over an item. What does not fit any more can be a filter
        /// that the client has just replaced, or one that another subscriber may use: the provider is asked
        /// again then. The value is not read before the item is taken over: the provider can allow the next
        /// read only much later.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateItemAsync(
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            IMonitoredItemGenerationBinding? binding = MonitoredItemBinding.Find(monitoredItem);
            for (int ii = 1; ; ii++)
            {
                long? settingsRevision = binding?.SettingsRevision;
                // CA2000: the session or the item owns the shared context, so callers never dispose it.
#pragma warning disable CA2000
                OperationContext subscriber = GetSubscriber(monitoredItem);
#pragma warning restore CA2000
                (ServiceResult result, _) = await FindAdoptionAsync(monitoredItem, subscriber, cancellationToken)
                    .ConfigureAwait(false);
                if (ServiceResult.IsGood(result) ||
                    ii == kMaxPreparations ||
                    (binding?.SettingsRevision == settingsRevision && IsSubscriber(monitoredItem, subscriber)))
                {
                    return result;
                }
            }
        }

        /// <inheritdoc/>
        async ValueTask<ServiceResult> INodeManagerMonitoredItemSource.ReleaseSourceAsync(
            IMonitoredItem monitoredItem,
            long sourceRevision,
            CancellationToken cancellationToken)
        {
            if (!MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                return StatusCodes.BadNotSupported;
            }
            NodeManagerGeneration generation = NodeManagerEventSources.GetItemSourceGeneration(Server, this, binding);
            await generation.CompleteSourceReleasesAsync(monitoredItem, cancellationToken).ConfigureAwait(false);
            await m_registrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return ReleaseSource(monitoredItem, binding, generation, sourceRevision);
            }
            finally
            {
                m_registrationLock.Release();
            }
        }

        /// <summary>
        /// Ends the sampling of an item, unless another source has it by now. The caller holds the
        /// registration lock.
        /// </summary>
        private ServiceResult ReleaseSource(
            IMonitoredItem monitoredItem,
            IMonitoredItemGenerationBinding binding,
            NodeManagerGeneration generation,
            long sourceRevision)
        {
            MonitoredItemSourceSnapshot source = binding.CaptureSource();
            if (source.Revision != sourceRevision ||
                (source.Generation is not null && !source.Generation.Identifies(generation)))
            {
                return ServiceResult.Good;
            }
            using var context = new OperationContext(monitoredItem);
            (ServiceResult result, _) = ((IMonitoredItemSourceManager)m_items).ReleaseSource(
                GetSystemContext(context), monitoredItem, sourceRevision, s_removeNoNode);
            return result;
        }

        /// <inheritdoc/>
        async ValueTask<ServiceResult> INodeManagerMonitoredItemSource.AdoptSourceAsync(
            IMonitoredItem monitoredItem,
            MonitoredItemAdoption adoption,
            CancellationToken cancellationToken)
        {
            if (!MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                return StatusCodes.BadNotSupported;
            }
            await NodeManagerEventSources.GetItemSourceGeneration(Server, this, binding)
                .CompleteSourceReleasesAsync(monitoredItem, cancellationToken).ConfigureAwait(false);
            ServiceResult result = StatusCodes.BadNodeIdUnknown;
            bool isServed = await TryRunAsync(
                async ct => result = await AdoptItemAsync(monitoredItem, binding, adoption, ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            return isServed ? result : StatusCodes.BadNodeIdUnknown;
        }

        /// <summary>
        /// Takes over an item. The value it continues with is queued before the host samples the
        /// item, so it never follows a newer sample. A client can modify the item until it is bound, and
        /// another subscriber can get it: the provider is then asked again.
        /// </summary>
        private async ValueTask<ServiceResult> AdoptItemAsync(
            IMonitoredItem monitoredItem,
            IMonitoredItemGenerationBinding binding,
            MonitoredItemAdoption adoption,
            CancellationToken cancellationToken)
        {
            for (int ii = 1; ; ii++)
            {
                long sourceRevision = adoption.SourceRevision;
                long settingsRevision = binding.SettingsRevision;
                // CA2000: the session or the item owns the shared context, so callers never dispose it.
#pragma warning disable CA2000
                OperationContext subscriber = GetSubscriber(monitoredItem);
#pragma warning restore CA2000
                (ServiceResult result, AdoptedSource? source) = await PrepareAdoptionAsync(
                    monitoredItem, subscriber, reportsFailure: true, cancellationToken).ConfigureAwait(false);
                if (source != null)
                {
                    result = await AdoptAsync(source, settingsRevision).ConfigureAwait(false);
                }
                if (ServiceResult.IsGood(result) ||
                    ii == kMaxPreparations ||
                    binding.SourceRevision != sourceRevision ||
                    (binding.SettingsRevision == settingsRevision && IsSubscriber(monitoredItem, subscriber)))
                {
                    return result;
                }
            }

            async ValueTask<ServiceResult> AdoptAsync(AdoptedSource source, long settingsRevision)
            {
                await m_registrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool isContinued = true;
                    adoption.SettingsRevision = settingsRevision;
                    adoption.Bound = () =>
                        isContinued = Continue(monitoredItem.DataChangeItem!, source, ignoreFilters: true);
                    // the session can have changed since the value was read.
                    // CA2000: the shared context is owned by the item and never disposed by callers.
#pragma warning disable CA2000
                    OperationContext context = MonitoredReadAuthorization.GetSubscriberContext(monitoredItem);
#pragma warning restore CA2000
                    (ServiceResult result, _) = ((IMonitoredItemSourceManager)m_items).AdoptSource(
                        GetSystemContext(context),
                        source.Handle,
                        monitoredItem,
                        s_addNoNode,
                        s_removeNoNode,
                        adoption.SourceRevision,
                        adoption);
                    adoption.Generation = null;
                    if (ServiceResult.IsGood(result) && !isContinued)
                    {
                        // the item is this host's, but the provider has to be read for its new subscriber.
                        IUserIdentity owner = monitoredItem.EffectiveIdentity;
                        m_requestWork.Run(
                            nameof(ContinueItemsAsync),
                            ct => ContinueItemsAsync(
                                [monitoredItem.DataChangeItem!], owner, ignoreFilters: true, ct));
                    }
                    return result;
                }
                finally
                {
                    m_registrationLock.Release();
                }
            }
        }

        /// <summary>
        /// Checks that the provider can take over an item of the provider it replaces, without reading the
        /// value.
        /// </summary>
        /// <param name="monitoredItem">The item.</param>
        /// <param name="context">The context of the subscriber.</param>
        /// <param name="cancellationToken">Cancels the reads.</param>
        /// <returns>The node is <c>null</c> when the item cannot be taken over.</returns>
        private async ValueTask<(ServiceResult Error, AdoptedNode? Node)> FindAdoptionAsync(
            IMonitoredItem monitoredItem,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            // the provider reports no events.
            if (monitoredItem.DataChangeItem is not { } item)
            {
                return (StatusCodes.BadNotSupported, null);
            }
            NodeHandle? handle = await ResolveOwnAsync(monitoredItem.NodeId, cancellationToken)
                .ConfigureAwait(false);
            if (handle == null)
            {
                return (StatusCodes.BadNodeIdUnknown, null);
            }
            (ServiceResult error, NodeMetadata? metadata) = await GetMonitoredNodeAsync(
                context, handle, item.AttributeId, cancellationToken).ConfigureAwait(false);
            if (metadata == null)
            {
                return (error, null);
            }
            ExtensionObject filter = item.ToStorableMonitoredItem().OriginalFilter is { } original
                ? new ExtensionObject(original)
                : default;
            AsyncCustomNodeManager.ValidateMonitoringFilterResult validation = await ValidateFilterAsync(
                context, handle, metadata, item.AttributeId, filter, isRouted: false, cancellationToken)
                .ConfigureAwait(false);
            if (StatusCode.IsBad(validation.StatusCode))
            {
                return (MonitoredItemFilterValidation.ToAttachResult(validation.StatusCode), null);
            }
            return (ServiceResult.Good, new AdoptedNode(item, handle, validation.Range));
        }

        /// <summary>
        /// Checks that the provider can take over an item, and reads the value the item continues with: the
        /// denial when the subscriber has no access to the node of this provider.
        /// </summary>
        /// <param name="monitoredItem">The item.</param>
        /// <param name="context">The context of the subscriber.</param>
        /// <param name="reportsFailure">
        /// Whether the item continues with the failure of a provider that throws while it reads the value, unless
        /// the provider had answered before.
        /// </param>
        /// <param name="cancellationToken">Cancels the reads.</param>
        /// <returns>The source is <c>null</c> when the item cannot be taken over.</returns>
        private async ValueTask<(ServiceResult Error, AdoptedSource? Source)> PrepareAdoptionAsync(
            IMonitoredItem monitoredItem,
            OperationContext context,
            bool reportsFailure,
            CancellationToken cancellationToken)
        {
            (ServiceResult error, AdoptedNode? node) = await FindAdoptionAsync(
                monitoredItem, context, cancellationToken).ConfigureAwait(false);
            if (node == null)
            {
                return (error, null);
            }
            (ISampledDataChangeMonitoredItem item, NodeHandle handle, Range? range) = node;
            (double samplingInterval, double minimumInterval) = await ReviseSamplingIntervalAsync(
                handle, item.AttributeId, item.SamplingInterval, cancellationToken).ConfigureAwait(false);
            // the provider can have changed the access since it described the node.
            (error, NodeMetadata? metadata) = await GetMonitoredNodeAsync(
                context, handle, item.AttributeId, cancellationToken).ConfigureAwait(false);
            if (metadata == null)
            {
                return (error, null);
            }
            ServiceResult access = await ValidateAccessAsync(context, monitoredItem, handle, cancellationToken)
                .ConfigureAwait(false);
            long readTime = 0;
            if (ServiceResult.IsBad(access))
            {
                return Deny();
            }
            // an item that nothing else serves any more must not end because of one failed read, nor lose what
            // the provider had answered before it failed.
            (DataValue[] values, ServiceResult[] errors, readTime) = await ReadAsync(
                context,
                [item.GetReadValueId()],
                [handle],
                [item.IndexRange],
                reportsFailures: reportsFailure,
                cancellationToken).ConfigureAwait(false);
            (DataValue value, ServiceResult readError) = (values[0], errors[0]);
            if (IsRefused(readError, value, out ServiceResult? refusal))
            {
                return (refusal, null);
            }
            if (ServiceResult.IsBad(readError))
            {
                value = value.IsNull
                    ? CreateDenial(readError)
                    : value.WithWrappedValue(default).WithStatus(readError.StatusCode);
            }

            // the provider can change the access to a node while it reads the value.
            (error, metadata) = await GetMonitoredNodeAsync(
                context, handle, item.AttributeId, cancellationToken).ConfigureAwait(false);
            if (metadata == null)
            {
                return (error, null);
            }
            (access, value) = await CheckReadAsync(
                context, handle, item.AttributeId, value, readError, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(access))
            {
                return Deny();
            }
            return (ServiceResult.Good, new AdoptedSource(
                context,
                handle,
                value,
                readError,
                readTime,
                range,
                samplingInterval,
                minimumInterval));

            (ServiceResult, AdoptedSource?) Deny()
            {
                return (
                    ServiceResult.Good,
                    new AdoptedSource(
                        context,
                        handle,
                        CreateDenial(access),
                        access,
                        readTime,
                        range,
                        samplingInterval,
                        minimumInterval));
            }
        }

        /// <summary>
        /// Whether the subscriber of an item may access a node of the provider.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateAccessAsync(
            OperationContext context,
            IMonitoredItem monitoredItem,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            // as for a sample: a session that no SessionManager created has no grants.
            if (monitoredItem.Session is not null && Session.Resolve(monitoredItem.Session) is null)
            {
                return StatusCodes.BadUserAccessDenied;
            }
            return await ValidateOwnPermissionsAsync(
                context,
                handle,
                MonitoredReadAuthorization.PermissionFor(monitoredItem.DataChangeItem!.AttributeId),
                checksRestrictions: true,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The value an item reports when the subscriber has no access.
        /// </summary>
        private DataValue CreateDenial(ServiceResult access)
        {
            return DataValue.FromStatusCode(access.StatusCode, Clock.GetUtcNow().UtcDateTime);
        }

        /// <summary>
        /// The shortest interval at which the Value of each node may be sampled, or
        /// <see cref="MinimumSamplingIntervals.Indeterminate"/> for another attribute and when the
        /// provider does not tell it. The host samples a node that reports continuously too.
        /// </summary>
        private async ValueTask<double[]> ReadMinimumSamplingIntervalsAsync(
            List<(NodeHandle Handle, uint AttributeId)> nodes,
            CancellationToken cancellationToken)
        {
            double[] intervals = await GetMinimumSamplingIntervalsAsync(nodes, cancellationToken)
                .ConfigureAwait(false);
            for (int ii = 0; ii < intervals.Length; ii++)
            {
                if (intervals[ii] <= 0)
                {
                    intervals[ii] = MinimumSamplingIntervals.Indeterminate;
                }
            }
            return intervals;
        }

        /// <summary>
        /// The interval at which this provider is polled for an item that another source served
        /// before: no faster than its variable supports. The other interval is the one the variable tells.
        /// </summary>
        private async ValueTask<(double SamplingInterval, double MinimumInterval)> ReviseSamplingIntervalAsync(
            NodeHandle handle,
            uint attributeId,
            double samplingInterval,
            CancellationToken cancellationToken)
        {
            double[] minimumIntervals = await ReadMinimumSamplingIntervalsAsync(
                [(handle, attributeId)], cancellationToken).ConfigureAwait(false);
            double revised = ReviseSamplingInterval(samplingInterval, samplingInterval, minimumIntervals[0]);
            // as for a new item: 0 asks for the fastest rate.
            return (revised > 0 ? revised : DataChangeMonitoredItem.PolledSourceInterval, minimumIntervals[0]);
        }

        /// <summary>
        /// Reads the values of new items for the user of the context, and tells when the provider was asked. A
        /// provider that throws fails the items it has not answered.
        /// </summary>
        private ValueTask<(DataValue[] Values, ServiceResult[] Errors, long ReadTime)> ReadItemsAsync(
            OperationContext context,
            List<ISampledDataChangeMonitoredItem> items,
            CancellationToken cancellationToken)
        {
            var requests = new ReadValueId[items.Count];
            var handles = new NodeHandle?[items.Count];
            var indexRanges = new NumericRange[items.Count];
            for (int ii = 0; ii < items.Count; ii++)
            {
                requests[ii] = items[ii].GetReadValueId();
                handles[ii] = items[ii].ManagerHandle;
                indexRanges[ii] = items[ii].IndexRange;
            }
            return ReadAsync(context, requests, handles, indexRanges, reportsFailures: true, cancellationToken);
        }

        private async ValueTask<(DataValue[] Values, ServiceResult[] Errors, long ReadTime)> ReadAsync(
            OperationContext context,
            ReadValueId[] requests,
            NodeHandle?[] handles,
            NumericRange[]? indexRanges,
            bool reportsFailures,
            CancellationToken cancellationToken)
        {
            var values = new DataValue[requests.Length];
            var errors = new ServiceResult[requests.Length];
            long readTime = 0;
            if (requests.Length == 0)
            {
                return (values, errors, readTime);
            }
            var batch = new OperationBatch<ReadValueId, DataValue>(requests, handles, null, values, errors)
            {
                IndexRanges = indexRanges
            };
            var operations = new ReadOperation[requests.Length];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new ReadOperation(batch, ii);
            }
            await ReadAsync(context, 0, operations, Admit, reportsFailures, cancellationToken).ConfigureAwait(false);
            for (int ii = 0; ii < errors.Length; ii++)
            {
                errors[ii] ??= ServiceResult.Good;
            }
            return (values, errors, readTime);

            ReadOnlyMemory<ReadOperation> Admit(ReadOnlyMemory<ReadOperation> reads)
            {
                readTime = Clock.GetTimestamp();
                return reads;
            }
        }

        /// <summary>
        /// Queues a value that was read for the user of the context.
        /// </summary>
        /// <returns>
        /// <c>false</c> when the item belongs to another user by now, who may not see the value.
        /// </returns>
        private static bool Queue(
            OperationContext context,
            ISampledDataChangeMonitoredItem item,
            in DataValue value,
            ServiceResult error,
            bool ignoreFilters,
            bool initialValue)
        {
            if (MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? native))
            {
                return native.QueueValueIfCurrent(context, value, error, ignoreFilters, initialValue);
            }
            if (initialValue)
            {
                item.QueueInitialValue(value, error, ignoreFilters);
            }
            else
            {
                item.QueueValue(value, error, ignoreFilters);
            }
            return true;
        }

        private void Discard(ServerSystemContext context, ISampledDataChangeMonitoredItem item)
        {
            m_items.DeleteMonitoredItem(context, item, item.ManagerHandle!);
            item.Dispose();
        }

        /// <summary>
        /// Whether the first read shows that the item cannot be monitored at all. Any other error
        /// is the first value of the item. A provider can answer with an error or with the status of
        /// the value.
        /// </summary>
        private static bool IsRefused(
            ServiceResult error,
            in DataValue value,
            [NotNullWhen(true)] out ServiceResult? refusal)
        {
            bool isError = ServiceResult.IsBad(error);
            StatusCode code = isError ? error.StatusCode : value.StatusCode;
            if (code != StatusCodes.BadAttributeIdInvalid &&
                code != StatusCodes.BadDataEncodingInvalid &&
                code != StatusCodes.BadDataEncodingUnsupported)
            {
                refusal = null;
                return false;
            }
            refusal = isError ? error : new ServiceResult(code);
            return true;
        }

        private uint ReviseQueueSize(bool isDurable, uint requested)
        {
            return SubscriptionManager.CalculateRevisedQueueSize(
                isDurable, requested, MaxQueueSize, m_maxDurableQueueSize);
        }

        /// <summary>
        /// Runs a request that registers items for sampling, unless the provider is about to stop. The
        /// stop cancels the request, and the provider stops only after the request has ended.
        /// </summary>
        /// <returns><c>false</c> when the provider stops: the request was refused or cut off.</returns>
        private async ValueTask<bool> TryRunAsync(
            Func<CancellationToken, ValueTask> request,
            CancellationToken cancellationToken)
        {
            bool isEntered = m_requests.TryEnter(out GenerationGate.Lease? lease);
            using (lease)
            {
                if (!isEntered)
                {
                    return false;
                }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, m_stopping);
                try
                {
                    await request(linked.Token).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) when (
                    m_stopping.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Stops the sampling and waits for the reads that have begun, until <see cref="DrainLimit"/>
        /// has passed since the first call.
        /// </summary>
        /// <returns>Whether nothing reads from the provider any more.</returns>
        private async ValueTask<bool> WaitForSamplingAsync(CancellationToken cancellationToken)
        {
            Task stopped = StopSamplingAsync();
            TimeSpan remaining = DrainLimit - m_stopTime.Elapsed;
            if (remaining > TimeSpan.Zero && !stopped.IsCompleted)
            {
                try
                {
                    await stopped.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException) when (!stopped.IsFaulted)
                {
                    // the limit has passed.
                }
            }
            if (!stopped.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref m_isStillReadLogged, 1) == 0)
                {
                    m_logger.ProviderStillRead(DrainLimit.TotalSeconds);
                }
                return false;
            }
            await stopped.ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Stops the sampling for good and waits for the requests and the samples that still read
        /// from the provider, however long they take. Another call waits for the same ones.
        /// </summary>
        private Task StopSamplingAsync()
        {
            lock (m_stopLock)
            {
                if (m_samplingStopped == null)
                {
                    m_requests.Retire();
                    m_stopTime.Start();
                    // not under the lock: the cancellation runs callbacks of the provider.
                    m_samplingStopped = Task.Run(StopAsync, CancellationToken.None);
                }
                return m_samplingStopped;
            }

            async Task StopAsync()
            {
                // the scope cancels the requests, and waits for them too.
                m_requestWork.Run(nameof(StopSamplingAsync), _ => new ValueTask(m_requests.WaitForDrainAsync()));
                Task requests = m_requestWork.DisposeAsync().AsTask();
                // a request that ignores the cancellation does not keep the sampling going. The lock is
                // held only while items change, never while the provider is read.
                Task samples;
                await m_registrationLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    samples = m_items.StopAsync().AsTask();
                }
                finally
                {
                    m_registrationLock.Release();
                }
                await Task.WhenAll(requests, samples).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The node of this provider that can serve an item.
        /// </summary>
        /// <param name="Item">The item.</param>
        /// <param name="Handle">The handle of the node.</param>
        /// <param name="Range">The EURange a deadband in percent refers to.</param>
        private sealed record AdoptedNode(ISampledDataChangeMonitoredItem Item, NodeHandle Handle, Range? Range);

        /// <summary>
        /// What an item continues with when the provider takes it over.
        /// </summary>
        /// <param name="Context">The context of the subscriber, which its session owns.</param>
        /// <param name="Handle">The handle of the node.</param>
        /// <param name="Value">The first value, or the status the item reports instead.</param>
        /// <param name="Error">The error that goes with the value.</param>
        /// <param name="ReadTime">When the provider was asked for the value, as a timestamp, or 0.</param>
        /// <param name="Range">The EURange a deadband in percent refers to.</param>
        /// <param name="SamplingInterval">The interval at which the provider is polled.</param>
        /// <param name="MinimumInterval">The shortest interval the variable supports, if the provider tells
        /// it.</param>
        private sealed record AdoptedSource(
            OperationContext Context,
            NodeHandle Handle,
            DataValue Value,
            ServiceResult Error,
            long ReadTime,
            Range? Range,
            double SamplingInterval,
            double MinimumInterval);

        // the nodes are no NodeState objects, so there is nothing to keep in a component cache.
        private static readonly Func<ISystemContext, NodeHandle, NodeState, NodeState> s_addNoNode =
            static (_, _, node) => node;
        private static readonly Action<ISystemContext, NodeHandle> s_removeNoNode = static (_, _) => { };

        /// <summary>
        /// The time until an item that could not be continued is tried again, in milliseconds.
        /// </summary>
        private const int kContinueRetryInterval = 1000;

        /// <summary>
        /// For how many items at a time the host reads the provider to continue them.
        /// </summary>
        private const int kMaxContinuedItems = 16;

        /// <summary>
        /// How long the read for an item counts as one of <see cref="kMaxContinuedItems"/>. After that the
        /// next item has its turn, also when the read never returns. The time gets shorter with the number of
        /// reads that have not returned in theirs.
        /// </summary>
        private static readonly TimeSpan s_longestTurn = TimeSpan.FromSeconds(1);

        /// <summary>
        /// How many threads the provider can block at a time while the host continues items. Reads the provider
        /// awaits do not count.
        /// </summary>
        private const int kMaxBlockingCalls = 16;

        /// <summary>
        /// How often the provider is asked again for an item in a row because its client modified the item
        /// meanwhile or its subscriber changed. The other items do not wait longer for such a client.
        /// </summary>
        private const int kMaxPreparations = 10;

        private readonly SemaphoreSlim m_registrationLock = new(1, 1);
        private readonly SemaphoreSlim m_continuations = new(kMaxContinuedItems);
        private readonly ProviderCallLimit m_continuationCalls = new(kMaxBlockingCalls);
        private int m_overdueContinuations;
        private readonly GenerationGate m_requests = new(NodeManagerGenerationState.Live);
        private readonly BackgroundTaskScope m_requestWork;
        private readonly CancellationToken m_stopping;
        private readonly Lock m_stopLock = new();
        private readonly uint m_maxDurableQueueSize = 200000;
        private readonly SamplingRateGroup[] m_samplingRates = [];
        private readonly SamplingGroupMonitoredItemManager m_items;
        private readonly ILogger m_logger;
        private readonly Stopwatch m_stopTime = new();
        private Task? m_samplingStopped;
        private int m_isStillReadLogged;
        private volatile bool m_isDeletionPending;
    }

    /// <summary>
    /// Source-generated log messages of the host that samples a raw provider.
    /// </summary>
    internal static partial class SampledNodeProviderNodeManagerLog
    {
        [LoggerMessage(EventId = ServerEventIds.SampledNodeProviderNodeManager + 0, Level = LogLevel.Warning,
            Message = "A provider is still read {Seconds} s after its node manager stopped. It is stopped and disposed when the reads have ended.")]
        public static partial void ProviderStillRead(this ILogger logger, double seconds);

        [LoggerMessage(EventId = ServerEventIds.SampledNodeProviderNodeManager + 1, Level = LogLevel.Error,
            Message = "A provider whose reads ended late was not stopped or disposed.")]
        public static partial void LateProviderDisposalFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = ServerEventIds.SampledNodeProviderNodeManager + 2, Level = LogLevel.Warning,
            Message = "The monitored item {MonitoredItemId} is not sampled yet, the host tries again: {Error}")]
        public static partial void ItemNotContinued(
            this ILogger logger, uint monitoredItemId, ServiceResult error);
    }
}
