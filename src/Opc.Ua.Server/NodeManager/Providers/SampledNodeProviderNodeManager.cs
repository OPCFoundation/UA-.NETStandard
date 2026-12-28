// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Hosts a raw provider that does not monitor its nodes itself: the host owns the data
    /// change monitored items and samples them through <see cref="INodeProvider.ReadAsync"/>.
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
                m_minSamplingInterval = limits.MinSupportedSamplingInterval;
                m_samplingRates = limits.AvailableSamplingRates.ToArray() ?? [];
            }
        }

        /// <inheritdoc/>
        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            // no sample may reach a provider that is stopped.
            await StopSamplingAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public override async ValueTask DisposeAsync()
        {
            await StopSamplingAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
            m_registrationLock.Dispose();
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
            SamplingGroupMonitoredItemManager items = GetItems();
            ServerSystemContext systemContext = GetSystemContext(context);
            var created = new List<(MonitoredItemCreateOperation Operation, ISampledDataChangeMonitoredItem Item)>(
                operations.Length);
            int completed = 0;
            try
            {
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    MonitoredItemCreateOperation operation = operations.Span[ii];
                    if (operation.Handle is not { } handle)
                    {
                        continue;
                    }
                    MonitoredItemCreateRequest request = operation.Request;
                    uint attributeId = request.ItemToMonitor.AttributeId;
                    (ServiceResult error, NodeMetadata? metadata) = await ValidateSourceNodeAsync(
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
                    MonitoringParameters parameters = request.RequestedParameters;
                    AsyncCustomNodeManager.ValidateMonitoringFilterResult filter = await ValidateFilterAsync(
                        context, handle, metadata, attributeId, parameters.Filter, cancellationToken)
                        .ConfigureAwait(false);
                    if (StatusCode.IsBad(filter.StatusCode))
                    {
                        operation.SetError(filter.StatusCode);
                        continue;
                    }
                    created.Add((operation, items.CreateMonitoredItem(
                        Server,
                        this,
                        systemContext,
                        handle,
                        subscriptionId,
                        publishingInterval,
                        context.DiagnosticsMask,
                        timestampsToReturn,
                        request,
                        filter.Range,
                        filter.FilterToUse,
                        ReviseSamplingInterval(parameters.SamplingInterval, publishingInterval),
                        ReviseQueueSize(createDurable, parameters.QueueSize),
                        createDurable,
                        monitoredItemIdFactory,
                        s_addNoNode)));
                }

                (DataValue[] values, ServiceResult[] errors) = await ReadItemsAsync(
                    context, created.ConvertAll(entry => entry.Item), cancellationToken).ConfigureAwait(false);
                for (; completed < created.Count; completed++)
                {
                    (MonitoredItemCreateOperation operation, ISampledDataChangeMonitoredItem item) = created[completed];
                    if (IsFatal(errors[completed]))
                    {
                        Discard(items, systemContext, item);
                        operation.SetError(errors[completed]);
                        continue;
                    }
                    Queue(context, item, values[completed], errors[completed], ignoreFilters: false, initialValue: true);
                    operation.SetResult(item);
                }
            }
            finally
            {
                // items without a result after a failure or a cancellation.
                for (; completed < created.Count; completed++)
                {
                    Discard(items, systemContext, created[completed].Item);
                }
                items.ApplyChanges();
            }
        }

        /// <inheritdoc/>
        public override async ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default)
        {
            SamplingGroupMonitoredItemManager items = GetItems();
            ServerSystemContext systemContext = GetSystemContext(context);
            try
            {
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    MonitoredItemModifyOperation operation = operations.Span[ii];
                    if (operation.MonitoredItem is not
                        { DataChangeItem: { } item, ManagerHandle: { } handle } monitoredItem)
                    {
                        continue;
                    }
                    (ServiceResult error, NodeMetadata? metadata) = await ValidateSourceNodeAsync(
                        context, handle, item.AttributeId, cancellationToken).ConfigureAwait(false);
                    if (metadata == null)
                    {
                        operation.SetError(error);
                        continue;
                    }
                    MonitoringParameters parameters = operation.Request.RequestedParameters;
                    AsyncCustomNodeManager.ValidateMonitoringFilterResult filter = await ValidateFilterAsync(
                        context, handle, metadata, item.AttributeId, parameters.Filter, cancellationToken)
                        .ConfigureAwait(false);
                    if (StatusCode.IsBad(filter.StatusCode))
                    {
                        operation.SetError(filter.StatusCode);
                        continue;
                    }
                    // a negative sampling interval selects the publishing interval (OPC 10000-4 7.21).
                    double publishingInterval = monitoredItem.SubscriptionCallback is ISubscription subscription
                        ? subscription.PublishingInterval
                        : item.SamplingInterval;
                    operation.SetError(items.ModifyMonitoredItem(
                        systemContext,
                        context.DiagnosticsMask,
                        timestampsToReturn,
                        filter.FilterToUse,
                        filter.Range,
                        ReviseSamplingInterval(parameters.SamplingInterval, publishingInterval),
                        ReviseQueueSize(monitoredItem.IsDurable, parameters.QueueSize),
                        item,
                        operation.Request));
                }
            }
            finally
            {
                items.ApplyChanges();
            }
        }

        /// <inheritdoc/>
        public override async ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            SamplingGroupMonitoredItemManager items = GetItems();
            ServerSystemContext systemContext = GetSystemContext(context);
            await m_registrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (MonitoredItemOperation operation in operations.Span)
                {
                    if (operation.MonitoredItem is { DataChangeItem: { } item, ManagerHandle: { } handle })
                    {
                        operation.SetError(items.DeleteMonitoredItem(systemContext, item, handle));
                    }
                }
                items.ApplyChanges();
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
            SamplingGroupMonitoredItemManager items = GetItems();
            ServerSystemContext systemContext = GetSystemContext(context);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemOperation operation = operations.Span[ii];
                if (operation.MonitoredItem is { DataChangeItem: { } item, ManagerHandle: { } handle })
                {
                    (ServiceResult error, _) = await items
                        .SetMonitoringModeAsync(systemContext, item, monitoringMode, handle, cancellationToken)
                        .ConfigureAwait(false);
                    operation.SetError(error);
                }
            }
            items.ApplyChanges();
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
        public override async ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            SamplingGroupMonitoredItemManager items = GetItems();
            ServerSystemContext systemContext = Server.DefaultSystemContext.Copy();
            try
            {
                for (int ii = 0; ii < itemsToRestore.Count; ii++)
                {
                    IStoredMonitoredItem stored = itemsToRestore[ii];
                    if (stored.IsRestored ||
                        await Provider.ResolveAsync(stored.NodeId, cancellationToken).ConfigureAwait(false) is not
                            { } handle)
                    {
                        continue;
                    }
                    // an item whose node is missing stays unresolved: the server adopts it once the
                    // node is back.
                    (_, NodeMetadata? metadata) = await ValidateSourceNodeAsync(
                        null, handle, stored.AttributeId, cancellationToken).ConfigureAwait(false);
                    if (metadata == null)
                    {
                        continue;
                    }
                    stored.QueueSize = ReviseQueueSize(stored.IsDurable, stored.QueueSize);
                    if (items.RestoreMonitoredItem(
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
                    }
                }
            }
            finally
            {
                items.ApplyChanges();
            }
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
            (ServiceResult error, _) = await PrepareAdoptionAsync(monitoredItem, cancellationToken)
                .ConfigureAwait(false);
            return error;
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
            using var context = new OperationContext(monitoredItem);
            await m_registrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                MonitoredItemSourceSnapshot source = binding.CaptureSource();
                if (source.Revision != sourceRevision ||
                    (source.Generation is not null && !source.Generation.Identifies(generation)))
                {
                    return ServiceResult.Good;
                }
                (ServiceResult result, _) = ((IMonitoredItemSourceManager)GetItems()).ReleaseSource(
                    GetSystemContext(context), monitoredItem, sourceRevision, s_removeNoNode);
                return result;
            }
            finally
            {
                m_registrationLock.Release();
            }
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
            (ServiceResult error, AdoptedSource? source) = await PrepareAdoptionAsync(
                monitoredItem, cancellationToken).ConfigureAwait(false);
            if (source == null)
            {
                return error;
            }
            await m_registrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                adoption.Range = source.Range;
                (ServiceResult result, bool changed) = ((IMonitoredItemSourceManager)GetItems()).AdoptSource(
                    GetSystemContext(source.Context),
                    source.Handle,
                    monitoredItem,
                    s_addNoNode,
                    s_removeNoNode,
                    adoption.SourceRevision,
                    adoption);
                adoption.Generation = null;
                if (changed && ServiceResult.IsGood(result))
                {
                    Queue(
                        source.Context,
                        monitoredItem.DataChangeItem!,
                        source.Value,
                        source.Error,
                        ignoreFilters: true,
                        initialValue: false);
                }
                return result;
            }
            finally
            {
                m_registrationLock.Release();
            }
        }

        /// <summary>
        /// Checks that the provider can take over an item of the provider it replaces, and reads
        /// the value the item continues with: the denial when the subscriber has no access to the
        /// node of this provider.
        /// </summary>
        /// <returns>The source is <c>null</c> when the item cannot be taken over.</returns>
        private async ValueTask<(ServiceResult Error, AdoptedSource? Source)> PrepareAdoptionAsync(
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            // the provider reports no events.
            if (monitoredItem.DataChangeItem is not { } item)
            {
                return (StatusCodes.BadNotSupported, null);
            }
            NodeHandle? handle = await Provider.ResolveAsync(monitoredItem.NodeId, cancellationToken)
                .ConfigureAwait(false);
            if (handle == null)
            {
                return (StatusCodes.BadNodeIdUnknown, null);
            }
            // the channel of the session counts, as for a sample.
            _ = MonitoredReadAuthorization.TryRefreshIdentity(Server, monitoredItem.Session);
            // CA2000: the session owns the shared context, so callers never dispose it.
#pragma warning disable CA2000
            OperationContext context = MonitoredReadAuthorization.GetSubscriberContext(monitoredItem);
#pragma warning restore CA2000
            (ServiceResult error, NodeMetadata? metadata) = await ValidateSourceNodeAsync(
                context, handle, item.AttributeId, cancellationToken).ConfigureAwait(false);
            if (metadata == null)
            {
                return (error, null);
            }
            ExtensionObject filter = item.ToStorableMonitoredItem().OriginalFilter is { } original
                ? new ExtensionObject(original)
                : default;
            AsyncCustomNodeManager.ValidateMonitoringFilterResult validation = await ValidateFilterAsync(
                context, handle, metadata, item.AttributeId, filter, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(validation.StatusCode))
            {
                // ends this item only: another status would refuse the replacement for all items.
                return (
                    new ServiceResult(StatusCodes.BadFilterNotAllowed, new ServiceResult(validation.StatusCode)), null);
            }
            ServiceResult access = await ValidateAccessAsync(context, monitoredItem, metadata, cancellationToken)
                .ConfigureAwait(false);
            if (ServiceResult.IsBad(access))
            {
                return (
                    ServiceResult.Good,
                    new AdoptedSource(
                        context,
                        handle,
                        DataValue.FromStatusCode(
                            access.StatusCode,
                            ((Server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System)
                                .GetUtcNow().UtcDateTime),
                        access,
                        validation.Range));
            }
            (DataValue[] values, ServiceResult[] errors) = await ReadAsync(
                context, [item.GetReadValueId()], [handle], [item.IndexRange], cancellationToken)
                .ConfigureAwait(false);
            return IsFatal(errors[0])
                ? (errors[0], null)
                : (ServiceResult.Good, new AdoptedSource(
                    context,
                    handle,
                    ServiceResult.IsBad(errors[0])
                        ? values[0].WithWrappedValue(default).WithStatus(errors[0].StatusCode)
                        : values[0],
                    ServiceResult.Good,
                    validation.Range));
        }

        /// <summary>
        /// Whether the subscriber of an item may access the node with the given metadata. The
        /// node may not be published yet, so the server cannot look up its permissions.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateAccessAsync(
            OperationContext context,
            IMonitoredItem monitoredItem,
            NodeMetadata metadata,
            CancellationToken cancellationToken)
        {
            // as for a sample: a session that no SessionManager created has no grants.
            if (monitoredItem.Session is not null && Session.Resolve(monitoredItem.Session) is null)
            {
                return StatusCodes.BadUserAccessDenied;
            }
            PermissionType permission = MonitoredReadAuthorization.PermissionFor(
                monitoredItem.DataChangeItem!.AttributeId);
            try
            {
                metadata = await AddNamespaceDefaultsAsync(context, metadata, cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                return new ServiceResult(exception);
            }
            ServiceResult result = NodeManagerRequestValidation.ValidateRolePermissions(
                Server, context, metadata, permission);
            return ServiceResult.IsBad(result)
                ? result
                : NodeManagerRequestValidation.ValidateAccessRestrictions(context, metadata, permission);
        }

        /// <summary>
        /// The metadata of the node of an item, or the error that refuses the item.
        /// </summary>
        private async ValueTask<(ServiceResult Error, NodeMetadata? Metadata)> ValidateSourceNodeAsync(
            OperationContext? context,
            NodeHandle handle,
            uint attributeId,
            CancellationToken cancellationToken)
        {
            NodeMetadata? metadata;
            try
            {
                metadata = await Provider.GetMetadataAsync(context, handle, cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                return (new ServiceResult(exception), null);
            }
            if (metadata == null)
            {
                return (StatusCodes.BadNodeIdUnknown, null);
            }
            return Attributes.IsValid(metadata.NodeClass, attributeId)
                ? (ServiceResult.Good, metadata)
                : (StatusCodes.BadAttributeIdInvalid, null);
        }

        /// <summary>
        /// Reads the values of items for the user of the context.
        /// </summary>
        private ValueTask<(DataValue[] Values, ServiceResult[] Errors)> ReadItemsAsync(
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
            return ReadAsync(context, requests, handles, indexRanges, cancellationToken);
        }

        private async ValueTask<(DataValue[] Values, ServiceResult[] Errors)> ReadAsync(
            OperationContext context,
            ReadValueId[] requests,
            NodeHandle?[] handles,
            NumericRange[]? indexRanges,
            CancellationToken cancellationToken)
        {
            var values = new DataValue[requests.Length];
            var errors = new ServiceResult[requests.Length];
            if (requests.Length == 0)
            {
                return (values, errors);
            }
            var batch = new OperationBatch<ReadValueId, DataValue>(requests, handles, null, values, errors)
            {
                IndexRanges = indexRanges
            };
            var operations = new ReadOperation[requests.Length];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                errors[ii] = ServiceResult.Good;
                operations[ii] = new ReadOperation(batch, ii);
            }
            await ReadAsync(context, 0, operations, cancellationToken).ConfigureAwait(false);
            return (values, errors);
        }

        /// <summary>
        /// Queues a value that was read for the user of the context.
        /// </summary>
        private static void Queue(
            OperationContext context,
            ISampledDataChangeMonitoredItem item,
            in DataValue value,
            ServiceResult error,
            bool ignoreFilters,
            bool initialValue)
        {
            if (MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? native))
            {
                native.QueueValueIfCurrent(context, value, error, ignoreFilters, initialValue);
            }
            else if (initialValue)
            {
                item.QueueInitialValue(value, error, ignoreFilters);
            }
            else
            {
                item.QueueValue(value, error, ignoreFilters);
            }
        }

        private static void Discard(
            SamplingGroupMonitoredItemManager items,
            ServerSystemContext context,
            ISampledDataChangeMonitoredItem item)
        {
            items.DeleteMonitoredItem(context, item, item.ManagerHandle!);
            item.Dispose();
        }

        /// <summary>
        /// Whether the first read shows that the item cannot be monitored at all. Any other error
        /// is the first value of the item.
        /// </summary>
        private static bool IsFatal(ServiceResult error)
        {
            StatusCode code = error?.StatusCode ?? StatusCodes.Good;
            return code == StatusCodes.BadAttributeIdInvalid ||
                code == StatusCodes.BadDataEncodingInvalid ||
                code == StatusCodes.BadDataEncodingUnsupported;
        }

        private double ReviseSamplingInterval(double requested, double publishingInterval)
        {
            return SubscriptionManager.CalculateRevisedSamplingInterval(
                requested, publishingInterval, MinimumSamplingIntervals.Indeterminate, m_minSamplingInterval);
        }

        private uint ReviseQueueSize(bool isDurable, uint requested)
        {
            return SubscriptionManager.CalculateRevisedQueueSize(
                isDurable, requested, MaxQueueSize, m_maxDurableQueueSize);
        }

        private SamplingGroupMonitoredItemManager GetItems()
        {
            lock (m_itemsLock)
            {
                return m_items ??= new SamplingGroupMonitoredItemManager(
                    this,
                    Server,
                    new SamplingGroupManager(
                        Server, this, MaxQueueSize, m_maxDurableQueueSize, m_samplingRates));
            }
        }

        /// <summary>
        /// Stops the sampling and waits for the samples that still read from the provider. A call
        /// after a cancelled one waits for the same samples.
        /// </summary>
        private Task StopSamplingAsync()
        {
            lock (m_itemsLock)
            {
                if (m_items is { } items)
                {
                    m_items = null;
                    // not under the lock: the cancellation runs callbacks of the provider.
                    m_samplingStopped = Task.WhenAll(
                        m_samplingStopped, Task.Run(() => items.StopAsync().AsTask(), CancellationToken.None));
                }
                return m_samplingStopped;
            }
        }

        /// <summary>
        /// What an item continues with when the provider takes it over.
        /// </summary>
        /// <param name="Context">The context of the subscriber, which its session owns.</param>
        /// <param name="Handle">The handle of the node.</param>
        /// <param name="Value">The first value, or the status the item reports instead.</param>
        /// <param name="Error">The error that goes with the value.</param>
        /// <param name="Range">The EURange a deadband in percent refers to.</param>
        private sealed record AdoptedSource(
            OperationContext Context,
            NodeHandle Handle,
            DataValue Value,
            ServiceResult Error,
            Range? Range);

        // the nodes are no NodeState objects, so there is nothing to keep in a component cache.
        private static readonly Func<ISystemContext, NodeHandle, NodeState, NodeState> s_addNoNode =
            static (_, _, node) => node;
        private static readonly Action<ISystemContext, NodeHandle> s_removeNoNode = static (_, _) => { };

        private readonly SemaphoreSlim m_registrationLock = new(1, 1);
        private readonly Lock m_itemsLock = new();
        private readonly uint m_maxDurableQueueSize = 200000;
        private readonly double m_minSamplingInterval;
        private readonly SamplingRateGroup[] m_samplingRates = [];
        private SamplingGroupMonitoredItemManager? m_items;
        private Task m_samplingStopped = Task.CompletedTask;
    }
}
