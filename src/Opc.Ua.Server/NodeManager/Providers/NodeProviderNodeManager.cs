// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Hosts a raw <see cref="INodeProvider"/> as a node manager: answers the
    /// operations of capabilities the provider does not have, enforces the access the
    /// metadata of a node allows, and derives Browse and TranslateBrowsePath from
    /// <see cref="INodeProvider.GetReferencesAsync"/>.
    /// </summary>
    internal sealed class NodeProviderNodeManager :
        IAsyncNodeManager,
        IAsyncDisposable,
        INodeManagerOverrideBrowseCapability
    {
        public NodeProviderNodeManager(
            INodeProviderContext context,
            INodeProvider provider,
            ApplicationConfiguration? configuration)
        {
            m_context = context;
            m_provider = provider;
            m_maxQueueSize = (uint)Math.Max(
                configuration?.ServerConfiguration?.MaxNotificationQueueSize ?? kDefaultMaxQueueSize, 1);
            m_minSamplingInterval = configuration?.ServerConfiguration?.MinSupportedSamplingInterval ?? 0;
            m_logger = context.Telemetry.CreateLogger<NodeProviderNodeManager>();
        }

        /// <summary>
        /// The hosted provider.
        /// </summary>
        public INodeProvider Provider => m_provider;

        /// <inheritdoc/>
        public IEnumerable<string> NamespaceUris => m_provider.NamespaceUris.ToArray() ?? [];

        /// <inheritdoc/>
        public bool AllowNodeManagement => false;

        /// <inheritdoc/>
        /// <remarks>
        /// Browse returns target ids only, which the dispatcher resolves with the routes of the
        /// operation, and a continuation point keeps ids and no nodes. TranslateBrowsePath
        /// defers overridden targets the same way.
        /// </remarks>
        bool INodeManagerOverrideBrowseCapability.SupportsOverrideBrowse(ArrayOf<NodeId> targets)
        {
            return OverrideNodeBrowser.Supports(targets);
        }

        /// <inheritdoc/>
        public ValueTask CreateAddressSpaceAsync(
            ExternalReferences externalReferences,
            CancellationToken cancellationToken = default)
        {
            // also a start that fails can leave something to stop.
            m_isStarted = true;
            return m_provider.StartAsync(m_context, externalReferences, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            bool isOwnStop = TryBeginStop(out TaskCompletionSource<bool> stop);
            return StopProviderAsync(stop, isOwnStop, cancellationToken);
        }

        /// <summary>
        /// Begins the stop of the provider, unless another call runs it or has completed it.
        /// </summary>
        /// <param name="stop">
        /// The stop of this call, which has to complete it, or that of the other one. The result tells
        /// whether the provider has stopped.
        /// </param>
        private bool TryBeginStop(out TaskCompletionSource<bool> stop)
        {
            lock (m_stopLock)
            {
                bool isOwn = m_stop == null;
                stop = m_stop ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return isOwn;
            }
        }

        /// <summary>
        /// Stops the provider once: a call that finds it stopping waits for that stop. A stop that
        /// failed is repeated by the next call.
        /// </summary>
        private async ValueTask StopProviderAsync(
            TaskCompletionSource<bool> stop,
            bool isOwn,
            CancellationToken cancellationToken)
        {
            while (!isOwn)
            {
                if (await stop.Task.WaitAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
                isOwn = TryBeginStop(out stop);
            }
            try
            {
                await m_provider.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (m_stopLock)
                {
                    m_stop = null;
                }
                stop.SetResult(false);
                throw;
            }
            stop.SetResult(true);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Stops the provider first when no deletion did. The provider is disposed also when that fails.
        /// Every call waits for the same disposal and has its outcome.
        /// </remarks>
        public async ValueTask DisposeAsync()
        {
            bool isOwn;
            TaskCompletionSource<bool> disposal;
            lock (m_stopLock)
            {
                isOwn = m_disposal == null;
                disposal = m_disposal ??= new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
            if (isOwn)
            {
                try
                {
                    await DisposeProviderAsync().ConfigureAwait(false);
                    disposal.SetResult(true);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    disposal.SetException(exception);
                }
            }
            await disposal.Task.ConfigureAwait(false);
        }

        private async ValueTask DisposeProviderAsync()
        {
            // the provider keeps what it needs until a stop that runs has ended. No later call stops a
            // provider that is disposed.
            bool isOwnStop;
            TaskCompletionSource<bool> stop;
            do
            {
                isOwnStop = TryBeginStop(out stop);
            }
            while (!isOwnStop && !await stop.Task.ConfigureAwait(false));
            try
            {
                if (isOwnStop && m_isStarted)
                {
                    await m_provider.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                stop.TrySetResult(true);
                switch (m_provider)
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
        }

        /// <inheritdoc/>
        public ValueTask<NodeHandle?> GetManagerHandleAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return m_provider.ResolveAsync(nodeId, cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The provider describes the node; the default permissions of the namespace come from
        /// the server. The role permissions and the access restrictions are limited to what the node
        /// itself allows, so every service that checks them counts both. Metadata or defaults that
        /// cannot be read fail the operation instead of being skipped.
        /// </remarks>
        /// <exception cref="ServiceResultException">
        /// The metadata of the node or the defaults of the namespace cannot be read.
        /// </exception>
        public async ValueTask<NodeMetadata?> GetNodeMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            CancellationToken cancellationToken = default)
        {
            (ServiceResult error, _, _, NodeMetadata? limited) = await GetLimitedMetadataAsync(
                context, targetHandle, cancellationToken).ConfigureAwait(false);
            return limited != null || error.StatusCode == StatusCodes.BadNodeIdUnknown
                ? limited
                : throw new ServiceResultException(error);
        }

        /// <summary>
        /// Reads the default permissions of the namespace of a node.
        /// </summary>
        /// <exception cref="ServiceResultException">The defaults of the namespace cannot be read.</exception>
        private async ValueTask<NamespaceDefaultPermissions> ReadNamespaceDefaultsAsync(
            OperationContext? context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            IServerInternal server = m_context.GetServer();
            NamespaceDefaultPermissions defaults = await NamespaceDefaultPermissionReader.ReadAsync(
                server,
                context?.Execution.GetSystemContext(context, server.DefaultSystemContext) ??
                    server.DefaultSystemContext,
                nodeId.NamespaceIndex,
                cancellationToken).ConfigureAwait(false);
            return StatusCode.IsGood(defaults.Status)
                ? defaults
                : throw new ServiceResultException(defaults.Status);
        }

        /// <inheritdoc/>
        public ValueTask<NodeMetadata?> GetPermissionMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            CancellationToken cancellationToken = default)
        {
            return GetNodeMetadataAsync(context, targetHandle, resultMask, cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The dispatcher checks the permissions of the user, but not the AccessLevel: the Value of
        /// a variable that is not readable does not reach the provider.
        /// </remarks>
        public async ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken = default)
        {
            List<ReadOperation>? allowed = null;
            for (int ii = 0; ii < operations.Length; ii++)
            {
                ReadOperation operation = operations.Span[ii];
                ServiceResult access = operation.Request.AttributeId == Attributes.Value
                    ? await ValidateAccessAsync(
                        context,
                        operation.Handle,
                        Attributes.Value,
                        AccessLevels.CurrentRead,
                        writeDetails: 0,
                        cancellationToken).ConfigureAwait(false)
                    : ServiceResult.Good;
                if (ServiceResult.IsBad(access))
                {
                    operation.SetError(access);
                    allowed ??= Take(operations, ii);
                }
                else
                {
                    allowed?.Add(operation);
                }
            }
            if (allowed is not { Count: 0 })
            {
                await m_provider
                    .ReadAsync(context, maxAge, allowed?.ToArray() ?? operations, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The dispatcher checks the permissions of the user, but neither the AccessLevel nor the
        /// WriteMask: an attribute that is not writable does not reach the provider. The host
        /// audits the writes. It does not know the old value, which only the provider could read.
        /// </remarks>
        public async ValueTask WriteAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken = default)
        {
            if (!m_context.Auditing)
            {
                await WriteAllowedAsync(context, operations, cancellationToken).ConfigureAwait(false);
                return;
            }

            // the dispatcher audits an operation that keeps the result it had before.
            var unhandled = new ServiceResult?[operations.Length];
            for (int ii = 0; ii < unhandled.Length; ii++)
            {
                unhandled[ii] = operations.Span[ii].Error;
            }
            ServiceResult? failure = null;
            try
            {
                await WriteAllowedAsync(context, operations, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = ServiceResult.Create(
                    exception, StatusCodes.BadUnexpectedError, "The provider failed to write.");
                throw;
            }
            finally
            {
                ServerSystemContext systemContext = m_context.DefaultSystemContext.Copy(context);
                for (int ii = 0; ii < unhandled.Length; ii++)
                {
                    WriteOperation operation = operations.Span[ii];
                    ServiceResult? result = ReferenceEquals(operation.Error, unhandled[ii])
                        ? failure
                        : operation.Error ?? ServiceResult.Good;
                    if (result != null)
                    {
                        m_context.ReportAuditWriteUpdateEvent(
                            systemContext, operation.Request, default, result.StatusCode, m_logger);
                    }
                }
            }
        }

        /// <summary>
        /// Passes the writes the metadata allows on to the provider and refuses the others.
        /// </summary>
        private async ValueTask WriteAllowedAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken)
        {
            var writable = m_provider as IWritableNodeProvider;
            List<WriteOperation>? allowed = null;
            for (int ii = 0; ii < operations.Length; ii++)
            {
                WriteOperation operation = operations.Span[ii];
                ServiceResult access = writable == null
                    ? StatusCodes.BadNotWritable
                    : await ValidateWriteAsync(context, operation, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(access))
                {
                    operation.SetError(access);
                    allowed ??= Take(operations, ii);
                }
                else
                {
                    allowed?.Add(operation);
                }
            }
            if (writable != null && allowed is not { Count: 0 })
            {
                await writable
                    .WriteAsync(context, allowed?.ToArray() ?? operations, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// OPC 10000-4 5.12.2.2: the method is a component of the object, or of its type or a
        /// supertype. Such a declaration stands for the component of the object with the same name,
        /// whose permissions the dispatcher then checks. The type, the declaration and the component
        /// can be nodes of other node managers, so they are resolved with the routes of the operation.
        /// </remarks>
        /// <exception cref="ServiceResultException">The object or the method cannot be called.</exception>
        public async ValueTask<MethodState?> FindMethodStateAsync(
            OperationContext context,
            CallMethodRequest methodToCall,
            NodeHandle? objectHandle,
            NodeState? objectNode,
            CancellationToken cancellationToken = default)
        {
            NodeMetadata? target = objectHandle == null
                ? null
                : await m_provider.GetMetadataAsync(context, objectHandle, cancellationToken).ConfigureAwait(false);
            if (target == null)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            }
            // OPC 10000-4 Table 61: the ObjectId must be an Object or an ObjectType.
            if (target.NodeClass is not NodeClass.Object and not NodeClass.ObjectType)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeIdInvalid,
                    "The ObjectId of a call must be an Object or an ObjectType.");
            }
            if (m_provider is not ICallableNodeProvider)
            {
                return null;
            }

            bool isType = target.NodeClass == NodeClass.ObjectType;
            ArrayOf<ProviderReference> references = await m_provider
                .GetReferencesAsync(context, objectHandle!, cancellationToken)
                .ConfigureAwait(false);
            var components = new List<NodeId>();
            var isComponent = new ReferenceFilter(
                this, context, BrowseDirection.Forward, ReferenceTypeIds.HasComponent, includeSubtypes: true);
            ExpandedNodeId typeDefinition = target.TypeDefinition;
            for (int ii = 0; ii < references.Count; ii++)
            {
                ProviderReference reference = ToLocal(references[ii]);
                if (reference.TargetId.IsAbsolute || reference.IsInverse)
                {
                    continue;
                }
                if (await isComponent.MatchesAsync(reference, cancellationToken).ConfigureAwait(false))
                {
                    components.Add((NodeId)reference.TargetId);
                }
                else if (typeDefinition.IsNull && reference.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition)
                {
                    typeDefinition = reference.TargetId;
                }
            }

            // The dispatcher checks no permissions for a method it does not know, so this throws.
            (MethodState? method, NodeId modellingRule) = await ResolveMethodAsync(
                context, methodToCall.MethodId, cancellationToken).ConfigureAwait(false);
            if (method == null)
            {
                throw new ServiceResultException(StatusCodes.BadMethodInvalid);
            }
            if (components.Contains(methodToCall.MethodId))
            {
                // OPC 10000-4 Table 59: an instance declaration cannot be called on its ObjectType.
                return isType && !modellingRule.IsNull
                    ? throw new ServiceResultException(StatusCodes.BadMethodInvalid)
                    : method;
            }
            if (isType ||
                !await IsDeclaredAsync(context, typeDefinition, method, cancellationToken).ConfigureAwait(false))
            {
                throw new ServiceResultException(StatusCodes.BadMethodInvalid);
            }
            foreach (NodeId componentId in components)
            {
                (MethodState? component, _) = await ResolveMethodAsync(context, componentId, cancellationToken)
                    .ConfigureAwait(false);
                if (component != null && component.BrowseName == method.BrowseName)
                {
                    return component;
                }
            }
            return method;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The method can be a node of another node manager, so its attributes are read, handlers
        /// included, as the in-memory tier does before it runs a method. The host audits the calls
        /// it refuses, without the input arguments: only the provider knows which of them are secret.
        /// </remarks>
        public async ValueTask CallAsync(
            OperationContext context,
            ReadOnlyMemory<CallOperation> operations,
            CancellationToken cancellationToken = default)
        {
            var callable = m_provider as ICallableNodeProvider;
            var allowed = new List<CallOperation>(operations.Length);
            ServerSystemContext? auditContext = null;
            for (int ii = 0; ii < operations.Length; ii++)
            {
                CallOperation operation = operations.Span[ii];
                ServiceResult access = callable == null
                    ? StatusCodes.BadNotImplemented
                    : operation.Method == null
                        ? StatusCodes.BadMethodInvalid
                        : await ValidateExecutableAsync(context, operation.Method, cancellationToken)
                            .ConfigureAwait(false);
                if (ServiceResult.IsBad(access))
                {
                    operation.SetError(access);
                    if (m_context.Auditing)
                    {
                        m_context.ReportAuditUpdateMethodEvent(
                            auditContext ??= m_context.DefaultSystemContext.Copy(context),
                            operation.Request.ObjectId,
                            operation.Request.MethodId,
                            default,
                            "Method/Call",
                            access.StatusCode,
                            m_logger);
                    }
                }
                else
                {
                    allowed.Add(new CallOperation(operation, context));
                }
            }
            if (callable != null && allowed.Count > 0)
            {
                await callable.CallAsync(context, allowed.ToArray(), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public ValueTask HistoryReadAsync(
            OperationContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ReadOnlyMemory<HistoryReadOperation> operations,
            CancellationToken cancellationToken = default)
        {
            foreach (HistoryReadOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask HistoryUpdateAsync(
            OperationContext context,
            Type detailsType,
            ReadOnlyMemory<HistoryUpdateOperation> operations,
            CancellationToken cancellationToken = default)
        {
            foreach (HistoryUpdateOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A continuation point keeps the list of the provider and a position in it. Only the
        /// references of the page are described.
        /// </remarks>
        public async ValueTask<ContinuationPoint?> BrowseAsync(
            OperationContext context,
            ContinuationPoint continuationPoint,
            IList<ReferenceDescription> references,
            CancellationToken cancellationToken = default)
        {
            if (continuationPoint == null)
            {
                throw new ArgumentNullException(nameof(continuationPoint));
            }
            if (references == null)
            {
                throw new ArgumentNullException(nameof(references));
            }

            if (continuationPoint.Data is not BrowsedReferences browsed)
            {
                if (!ViewDescription.IsDefault(continuationPoint.View))
                {
                    throw new ServiceResultException(StatusCodes.BadViewIdUnknown);
                }
                browsed = new BrowsedReferences(await GetReferencesAsync(
                    context, continuationPoint.NodeToBrowse, cancellationToken).ConfigureAwait(false));
                continuationPoint.Data = browsed;
                continuationPoint.Index = 0;
            }

            var filter = new ReferenceFilter(
                this,
                context,
                continuationPoint.BrowseDirection,
                continuationPoint.ReferenceTypeId,
                continuationPoint.IncludeSubtypes);
            for (int index = continuationPoint.Index; index < browsed.References.Count; index++)
            {
                ProviderReference reference = ToLocal(browsed.References[index]);
                // remote targets are only returned when no node class filter applies.
                if ((reference.TargetId.IsAbsolute && continuationPoint.NodeClassMask != 0) ||
                    !await filter.MatchesAsync(reference, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                if (context.Execution.RoutingSnapshot is { } snapshot && continuationPoint.OverrideOwners is not null)
                {
                    continuationPoint.ValidateOverrideTarget(snapshot, reference.TargetId);
                }
                if (!await IsTargetVisibleAsync(context, reference.TargetId, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                if (continuationPoint.MaxResultsToReturn != 0 &&
                    references.Count >= continuationPoint.MaxResultsToReturn)
                {
                    continuationPoint.Index = index;
                    return continuationPoint;
                }
                var description = new ReferenceDescription
                {
                    NodeId = reference.TargetId,
                    // the dispatcher fills the target attributes and applies the node class
                    // filter, for targets of this provider and of others alike.
                    Unfiltered = !reference.TargetId.IsAbsolute
                };
                description.SetReferenceType(
                    continuationPoint.ResultMask,
                    reference.ReferenceTypeId,
                    !reference.IsInverse);
                references.Add(description);
            }

            continuationPoint.Dispose();
            return null;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The host goes through every reference of the node, whichever ones the path selects, and
        /// looks up the name of those targets in the backend. So each reference is charged to the work
        /// the request may cost, before any of them is looked at.
        /// </remarks>
        /// <exception cref="ServiceResultException">
        /// The request has more references to go through than it may.
        /// </exception>
        public async ValueTask TranslateBrowsePathAsync(
            OperationContext context,
            NodeHandle sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            CancellationToken cancellationToken = default)
        {
            if (sourceHandle == null)
            {
                throw new ArgumentNullException(nameof(sourceHandle));
            }
            if (relativePath == null)
            {
                throw new ArgumentNullException(nameof(relativePath));
            }
            if (targetIds == null)
            {
                throw new ArgumentNullException(nameof(targetIds));
            }

            ArrayOf<ProviderReference> references = await GetReferencesAsync(
                context, sourceHandle, cancellationToken).ConfigureAwait(false);
            if (context?.Execution.TranslateBudget?.TryCharge(references.Count) == false)
            {
                throw new ServiceResultException(StatusCodes.BadQueryTooComplex);
            }
            var filter = new ReferenceFilter(
                this,
                context,
                relativePath.IsInverse ? BrowseDirection.Inverse : BrowseDirection.Forward,
                relativePath.ReferenceTypeId,
                relativePath.IncludeSubtypes);
            var found = new HashSet<ExpandedNodeId>(targetIds);
            for (int ii = 0; ii < references.Count; ii++)
            {
                ProviderReference reference = ToLocal(references[ii]);
                if (reference.TargetId.IsAbsolute ||
                    !await filter.MatchesAsync(reference, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                var targetId = (NodeId)reference.TargetId;
                if (context?.Execution.RoutingSnapshot?.NodeOverrides.ContainsKey(targetId) == true)
                {
                    // another provider replaces the node: the dispatcher asks that one.
                    unresolvedTargetIds?.Add(targetId);
                    continue;
                }
                NodeMetadata? target;
                try
                {
                    NodeHandle? targetHandle = await m_provider
                        .ResolveAsync(targetId, cancellationToken)
                        .ConfigureAwait(false);
                    if (targetHandle == null)
                    {
                        // a node of another provider: the dispatcher checks its browse name.
                        unresolvedTargetIds?.Add(targetId);
                        continue;
                    }
                    target = await m_provider
                        .GetMetadataAsync(context, targetHandle, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException exception)
                {
                    // one target that fails does not hide the others, as in Browse.
                    cancellationToken.ThrowIfCancellationRequested();
                    m_logger.ReferenceTargetResolutionFailed(exception, targetId);
                    continue;
                }
                if (target != null &&
                    target.BrowseName == relativePath.TargetName &&
                    found.Add(reference.TargetId))
                {
                    targetIds.Add(reference.TargetId);
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The provider reports the values of its items at any time, so it creates them with a
        /// factory of the host, which binds a check of the subscriber's current access to each. An
        /// item whose attribute or filter is not valid for the node does not reach the provider.
        /// </remarks>
        public async ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default)
        {
            // a restart could not restore a durable item: the provider has no way to adopt it.
            if (createDurable || m_provider is not IMonitoringNodeProvider monitoring)
            {
                foreach (MonitoredItemCreateOperation operation in operations.Span)
                {
                    operation.SetError(StatusCodes.BadNotSupported);
                }
                return;
            }
            var items = new MonitoredItemFactory(
                this, context, subscriptionId, publishingInterval, timestampsToReturn, monitoredItemIdFactory);
            var allowed = new List<(
                MonitoredItemCreateOperation Operation,
                AsyncCustomNodeManager.ValidateMonitoringFilterResult? Filter)>(operations.Length);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemCreateOperation operation = operations.Span[ii];
                (NodeMetadata? node, StatusCode status) = await GetMonitoredNodeAsync(
                    context, operation.Handle, operation.Request.ItemToMonitor.AttributeId, cancellationToken)
                    .ConfigureAwait(false);
                AsyncCustomNodeManager.ValidateMonitoringFilterResult? filter = null;
                if (node != null)
                {
                    filter = await ValidateFilterAsync(
                        context,
                        operation.Handle!,
                        node,
                        operation.Request.ItemToMonitor.AttributeId,
                        operation.Request.RequestedParameters.Filter,
                        cancellationToken).ConfigureAwait(false);
                    status = filter?.StatusCode ?? status;
                }
                if (StatusCode.IsBad(status))
                {
                    operation.SetError(status);
                    continue;
                }
                allowed.Add((operation, filter));
            }
            if (allowed.Count == 0)
            {
                return;
            }
            double[] minimumIntervals = await GetMinimumSamplingIntervalsAsync(
                allowed.ConvertAll(entry =>
                    (entry.Operation.Handle!, entry.Operation.Request.ItemToMonitor.AttributeId)),
                cancellationToken).ConfigureAwait(false);
            for (int ii = 0; ii < allowed.Count; ii++)
            {
                (MonitoredItemCreateOperation operation,
                    AsyncCustomNodeManager.ValidateMonitoringFilterResult? filter) = allowed[ii];
                items.Validated.Add(operation.Batch, operation.Index, new(filter, minimumIntervals[ii]));
            }
            if (allowed.Count < operations.Length)
            {
                operations = allowed.ConvertAll(entry => entry.Operation).ToArray();
            }
            try
            {
                await monitoring
                    .CreateMonitoredItemsAsync(context, items, operations, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                // also when the provider failed: the items it created before stay valid.
                await CompleteCreationAsync(context, monitoring, items, operations).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Reports the status of the items the subscriber has no access to. Only the item the factory
        /// created for an operation is bound to its node, filter and subscription, so any other one is
        /// refused, and so is a good result without an item. The items of the request that are no result
        /// are deleted.
        /// </summary>
        private async ValueTask CompleteCreationAsync(
            OperationContext context,
            IMonitoringNodeProvider monitoring,
            MonitoredItemFactory factory,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations)
        {
            Dictionary<DataChangeMonitoredItem, int> created = factory.Complete();
            var refused = new List<IMonitoredItem>();
            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemCreateOperation operation = operations.Span[ii];
                if (operation.MonitoredItem is not { } item)
                {
                    if (!ServiceResult.IsBad(operation.Error))
                    {
                        // the client would wait for the values of an item that does not exist.
                        operation.SetError(CreateItemNotCreatedError());
                    }
                    continue;
                }
                var native = item as DataChangeMonitoredItem;
                if (native != null && created.TryGetValue(native, out int index) && index == operation.Index)
                {
                    if (ServiceResult.IsBad(operation.Error))
                    {
                        // the subscription does not take the item over.
                        operation.SetResult(null!, operation.Error);
                        continue;
                    }
                    created.Remove(native);
                    native.ReportDeniedAccess();
                    continue;
                }
                operation.SetResult(null!, CreateItemNotCreatedError());

                // an item of another request or subscription stays as it is.
                if (native is not { ChecksDeliveries: true } &&
                    item.SubscriptionCallback == null &&
                    !refused.Contains(item))
                {
                    refused.Add(item);
                }
            }
            refused.AddRange(created.Keys);
            if (refused.Count == 0)
            {
                return;
            }
            IMonitoredItem[] items = [.. refused];
            var batch = new OperationBatch<IMonitoredItem, bool>(
                items.ToArrayOf(), null, null, null, new ServiceResult[items.Length], null, items);
            var deletes = new MonitoredItemOperation[items.Length];
            for (int ii = 0; ii < deletes.Length; ii++)
            {
                deletes[ii] = new MonitoredItemOperation(batch, ii);
            }
            try
            {
                await monitoring
                    .DeleteMonitoredItemsAsync(context, deletes, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                m_logger.RefusedMonitoredItemCleanupFailed(exception);
            }
            // no subscription owns these items, so nobody else disposes them.
            foreach (IMonitoredItem item in items)
            {
                try
                {
                    item.Dispose();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    m_logger.RefusedMonitoredItemCleanupFailed(exception);
                }
            }

            static ServiceResult CreateItemNotCreatedError()
            {
                return ServiceResult.Create(
                    StatusCodes.BadNotSupported,
                    "A provider has to create its monitored items with the factory of the request.");
            }
        }

        /// <summary>
        /// The metadata of a node a client wants to monitor, or the reason why it cannot.
        /// </summary>
        private async ValueTask<(NodeMetadata? Node, StatusCode Status)> GetMonitoredNodeAsync(
            OperationContext context,
            NodeHandle? handle,
            uint attributeId,
            CancellationToken cancellationToken)
        {
            try
            {
                NodeMetadata? node = handle == null
                    ? null
                    : await m_provider.GetMetadataAsync(context, handle, cancellationToken).ConfigureAwait(false);
                if (node == null)
                {
                    return (null, StatusCodes.BadNodeIdUnknown);
                }
                return node.NodeClass == NodeClass.Unspecified || Attributes.IsValid(node.NodeClass, attributeId)
                    ? (node, StatusCodes.Good)
                    : (null, StatusCodes.BadAttributeIdInvalid);
            }
            catch (ServiceResultException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (null, exception.StatusCode);
            }
        }

        /// <summary>
        /// The MinimumSamplingInterval of the nodes whose Value is monitored, or
        /// <see cref="MinimumSamplingIntervals.Indeterminate"/> for another attribute and when the
        /// provider does not tell it. It limits the item whether or not the user may read it.
        /// </summary>
        private async ValueTask<double[]> GetMinimumSamplingIntervalsAsync(
            List<(NodeHandle Handle, uint AttributeId)> nodes,
            CancellationToken cancellationToken)
        {
            var intervals = new double[nodes.Count];
            var indexes = new List<int>(nodes.Count);
            for (int ii = 0; ii < intervals.Length; ii++)
            {
                intervals[ii] = MinimumSamplingIntervals.Indeterminate;
                if (nodes[ii].AttributeId == Attributes.Value)
                {
                    indexes.Add(ii);
                }
            }
            if (indexes.Count == 0)
            {
                return intervals;
            }
            var values = new DataValue[indexes.Count];
            var errors = new ServiceResult[indexes.Count];
            errors.AsSpan().Fill(new ServiceResult(StatusCodes.BadAttributeIdInvalid));
            var batch = new OperationBatch<ReadValueId, DataValue>(
                indexes
                    .ConvertAll(index => new ReadValueId
                    {
                        NodeId = nodes[index].Handle.NodeId,
                        AttributeId = Attributes.MinimumSamplingInterval
                    })
                    .ToArrayOf(),
                indexes.ConvertAll<NodeHandle?>(index => nodes[index].Handle).ToArray(),
                null,
                values,
                errors);
            var operations = new ReadOperation[indexes.Count];
            for (int ii = 0; ii < operations.Length; ii++)
            {
                operations[ii] = new ReadOperation(batch, ii);
            }
            try
            {
                using var context = OperationContext.CreateServerInitiated();
                await ReadAsync(context, 0, operations, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // the minimum of the server applies, as for a node without the attribute.
                m_logger.MinimumSamplingIntervalNotRead(exception);
                return intervals;
            }
            for (int ii = 0; ii < values.Length; ii++)
            {
                if (!ServiceResult.IsBad(errors[ii]) &&
                    !StatusCode.IsBad(values[ii].StatusCode) &&
                    values[ii].WrappedValue.TryGetValue(out double interval) &&
                    !double.IsNaN(interval))
                {
                    intervals[indexes[ii]] = interval;
                }
            }
            return intervals;
        }

        /// <summary>
        /// The sampling interval of an item: what the provider chose, but no less than the server and
        /// the node support, as for the items of every other node manager.
        /// </summary>
        private double ReviseSamplingInterval(double samplingInterval, double publishingInterval, double minimumInterval)
        {
            return SubscriptionManager.CalculateRevisedSamplingInterval(
                samplingInterval, publishingInterval, minimumInterval, m_minSamplingInterval);
        }

        /// <summary>
        /// Validates the filter a client requests for a monitored item and determines the one the
        /// item applies. A deadband in percent refers to the EURange property of the node. An
        /// aggregate is refused: nothing calculates it from the values a provider reports.
        /// </summary>
        /// <returns>The result, or null when the client requests no filter.</returns>
        private async ValueTask<AsyncCustomNodeManager.ValidateMonitoringFilterResult?> ValidateFilterAsync(
            OperationContext context,
            NodeHandle handle,
            NodeMetadata node,
            uint attributeId,
            ExtensionObject filter,
            CancellationToken cancellationToken)
        {
            if (filter.IsNull)
            {
                return null;
            }
            IEncodeable? requested = ExtensionObject.ToEncodeable(filter);
            if (requested is AggregateFilter)
            {
                return new AsyncCustomNodeManager.ValidateMonitoringFilterResult
                {
                    StatusCode = StatusCodes.BadMonitoredItemFilterUnsupported
                };
            }
            // the shared validation reads the data type and the EURange from a variable.
            BaseDataVariableState? variable = null;
            if (requested is DataChangeFilter deadband && attributeId == Attributes.Value)
            {
                variable = new BaseDataVariableState(null)
                {
                    DataType = node.DataType,
                    ValueRank = node.ValueRank
                };
                try
                {
                    if (deadband.DeadbandType != (uint)DeadbandType.None)
                    {
                        // a deadband needs a number, and the type tree knows no type of a raw provider.
                        variable.DataType = await ProviderTypeHierarchy
                            .FindKnownTypeAsync(m_context.GetServer(), context, node.DataType, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    if (deadband.DeadbandType == (uint)DeadbandType.Percent)
                    {
                        variable.AddChild(new PropertyState(variable)
                        {
                            BrowseName = QualifiedName.From(BrowseNames.EURange),
                            Value = await ReadPropertyAsync(
                                context, handle, QualifiedName.From(BrowseNames.EURange), cancellationToken)
                                .ConfigureAwait(false)
                        });
                    }
                }
                catch (ServiceResultException exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return new AsyncCustomNodeManager.ValidateMonitoringFilterResult
                    {
                        StatusCode = exception.StatusCode
                    };
                }
            }
            return MonitoredItemFilterValidation.Validate(
                m_context.GetServer(), m_context.DefaultSystemContext, variable, attributeId, filter);
        }

        /// <summary>
        /// The value of a property of a node as a Read of the user returns it, or null when the node
        /// has no such property or the user may not read it. Another node manager can own or replace
        /// the property, so it is read with the routes of the operation.
        /// </summary>
        /// <exception cref="ServiceResultException">The property cannot be looked up or read.</exception>
        private async ValueTask<Variant> ReadPropertyAsync(
            OperationContext context,
            NodeHandle parent,
            QualifiedName browseName,
            CancellationToken cancellationToken)
        {
            NodeId propertyId = await FindPropertyAsync(context, parent, browseName, cancellationToken)
                .ConfigureAwait(false);
            if (propertyId.IsNull)
            {
                return Variant.Null;
            }
            (ArrayOf<DataValue> values, _) = await m_context.GetServer().NodeManager
                .ReadAsync(
                    context,
                    0,
                    TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = propertyId, AttributeId = Attributes.Value }],
                    cancellationToken)
                .ConfigureAwait(false);
            return StatusCode.IsBad(values[0].StatusCode) ? Variant.Null : values[0].WrappedValue;
        }

        /// <summary>
        /// What the subscriber may currently see of the attribute a monitored item reports, as a
        /// Read of the subscriber would. An attribute whose value depends on the user is read: the
        /// provider reports it without knowing who the subscriber is by now.
        /// </summary>
        private async ValueTask<DeliveryAccess> CheckDeliveryAsync(
            OperationContext context,
            NodeHandle handle,
            ReadValueId itemToMonitor,
            CancellationToken cancellationToken)
        {
            uint attributeId = itemToMonitor.AttributeId;
            PermissionType permission = MonitoredReadAuthorization.PermissionFor(attributeId);
            ServiceResult result = await ValidateRolePermissionsAsync(
                context, handle.NodeId, permission, cancellationToken).ConfigureAwait(false);
            bool isReadForUser = MonitoredReadAuthorization.DependsOnUser(attributeId);
            if (ServiceResult.IsBad(result) || (attributeId != Attributes.Value && !isReadForUser))
            {
                return new DeliveryAccess(result);
            }

            DataValue value = default;
            ServiceResult[] errors = [ServiceResult.Good];
            if (isReadForUser)
            {
                // the result of an operation the provider leaves alone, as for a Read of a client.
                errors[0] = StatusCodes.BadNodeIdUnknown;
                var values = new DataValue[1];
                var batch = new OperationBatch<ReadValueId, DataValue>([itemToMonitor], [handle], null, values, errors);
                await ReadAsync(context, 0, new[] { new ReadOperation(batch, 0) }, cancellationToken)
                    .ConfigureAwait(false);
                value = values[0];
                if (!ServiceResult.IsBad(errors[0]))
                {
                    value = await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                        this, context, handle.NodeId, attributeId, value, cancellationToken).ConfigureAwait(false);
                }
            }

            // the provider can change the access while it is asked, so its last answer decides about the
            // permissions and the AccessLevel together.
            (result, NodeMetadata? node, NodeMetadata? user) = await GetPermittedMetadataAsync(
                context, handle, permission, cancellationToken).ConfigureAwait(false);
            if (node == null || user == null)
            {
                return new DeliveryAccess(result);
            }
            if (!isReadForUser)
            {
                return new DeliveryAccess(ValidateAccess(node, user, attributeId, AccessLevels.CurrentRead));
            }
            if (ServiceResult.IsBad(errors[0]))
            {
                return new DeliveryAccess(errors[0]);
            }
            return StatusCode.IsBad(value.StatusCode)
                ? new DeliveryAccess(value.StatusCode)
                : new DeliveryAccess(result, value);
        }

        /// <summary>
        /// What the provider currently tells about a node whose role permissions and access restrictions, or
        /// the defaults of its namespace, allow the user the access.
        /// </summary>
        /// <remarks>
        /// Nothing is awaited between the last answer of the provider and the checks, so no permission ends
        /// unnoticed in between.
        /// </remarks>
        /// <param name="context">The context of the user.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="permission">The permission the access needs.</param>
        /// <param name="cancellationToken">Cancels the check.</param>
        /// <returns>The metadata, or the error when it is missing or does not allow the access.</returns>
        private async ValueTask<(ServiceResult Error, NodeMetadata? Node, NodeMetadata? User)> GetPermittedMetadataAsync(
            OperationContext context,
            NodeHandle handle,
            PermissionType permission,
            CancellationToken cancellationToken)
        {
            (ServiceResult result, NodeMetadata? node, NodeMetadata? user, NodeMetadata? limited) =
                await GetLimitedMetadataAsync(context, handle, cancellationToken).ConfigureAwait(false);
            if (limited == null)
            {
                return (result, null, null);
            }
            result = NodeManagerRequestValidation.ValidateRolePermissions(
                m_context.GetServer(), context, limited, permission);
            if (!ServiceResult.IsBad(result))
            {
                result = NodeManagerRequestValidation.ValidateAccessRestrictions(context, limited, permission);
            }
            return ServiceResult.IsBad(result) ? (result, null, null) : (ServiceResult.Good, node, user);
        }

        /// <summary>
        /// What the provider currently tells about a node, also as one metadata: that of the user, whose role
        /// permissions and access restrictions, or the defaults of its namespace, are limited to what the node
        /// itself allows.
        /// </summary>
        /// <remarks>
        /// The defaults are read first, because that can take time while the provider changes the access. They
        /// are read again when they have changed since then.
        /// </remarks>
        /// <param name="context">The context of the user, or null for the metadata of the node itself.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="cancellationToken">Cancels the lookups.</param>
        /// <returns>The metadata, or the error when some of it is missing.</returns>
        private async ValueTask<(
            ServiceResult Error,
            NodeMetadata? Node,
            NodeMetadata? User,
            NodeMetadata? Limited)> GetLimitedMetadataAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            NodeId nodeId = handle.NodeId;
            for (int attempt = 0; attempt < kMaxPermissionReadAttempts; attempt++)
            {
                NamespaceDefaultPermissions defaults;
                try
                {
                    defaults = await ReadNamespaceDefaultsAsync(context, nodeId, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (new ServiceResult(exception), null, null, null);
                }
                (ServiceResult error, NodeMetadata? node, NodeMetadata? user) = await GetAccessMetadataAsync(
                    context, handle, cancellationToken).ConfigureAwait(false);
                if (node == null || user == null)
                {
                    return (error, null, null, null);
                }
                // a handle does not have to name the node as its metadata does.
                bool isSameNamespace = user.NodeId.NamespaceIndex == nodeId.NamespaceIndex;
                nodeId = user.NodeId;
                if (!isSameNamespace || defaults.Generation != NamespaceDefaultPermissionReader.Generation)
                {
                    continue;
                }
                NodeMetadata limited = user.WithNamespaceDefaults(defaults);
                if (!ReferenceEquals(node, user))
                {
                    limited = limited.LimitedTo(
                        node.WithNamespaceDefaults(defaults),
                        nodeId.NamespaceIndex != 0
                            ? NodeManagerRequestValidation.GetNamespaceDefaultRolePermissions(m_context.GetServer())
                            : default);
                }
                return (ServiceResult.Good, node, user, limited);
            }
            return (StatusCodes.BadInvalidState, null, null, null);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A modification whose filter is not valid for the node does not reach the provider. The
        /// provider applies the others with a modifier of the host, which keeps the validated filter
        /// and its EURange with their operation.
        /// </remarks>
        public async ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default)
        {
            if (m_provider is not IMonitoringNodeProvider monitoring)
            {
                return;
            }
            var items = new MonitoredItemModifier(this, context, timestampsToReturn);
            var allowed = new List<(
                MonitoredItemModifyOperation Operation,
                AsyncCustomNodeManager.ValidateMonitoringFilterResult? Filter)>(operations.Length);
            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemModifyOperation operation = operations.Span[ii];
                (AsyncCustomNodeManager.ValidateMonitoringFilterResult? filter, StatusCode status) =
                    operation.MonitoredItem is DataChangeMonitoredItem { ChecksDeliveries: true } item
                        ? await ValidateModificationAsync(
                            context, item, operation.Request.RequestedParameters.Filter, cancellationToken)
                            .ConfigureAwait(false)
                        : (null, StatusCodes.BadMonitoredItemIdInvalid);
                if (StatusCode.IsBad(status))
                {
                    operation.SetError(status);
                    continue;
                }
                allowed.Add((operation, filter));
            }
            if (allowed.Count == 0)
            {
                return;
            }
            double[] minimumIntervals = await GetMinimumSamplingIntervalsAsync(
                allowed.ConvertAll(entry => (
                    entry.Operation.MonitoredItem.ManagerHandle!,
                    ((DataChangeMonitoredItem)entry.Operation.MonitoredItem).AttributeId)),
                cancellationToken).ConfigureAwait(false);
            for (int ii = 0; ii < allowed.Count; ii++)
            {
                (MonitoredItemModifyOperation operation,
                    AsyncCustomNodeManager.ValidateMonitoringFilterResult? filter) = allowed[ii];
                items.Validated.Add(operation.Batch, operation.Index, new(filter, minimumIntervals[ii]));
            }
            if (allowed.Count < operations.Length)
            {
                operations = allowed.ConvertAll(entry => entry.Operation).ToArray();
            }
            try
            {
                await monitoring
                    .ModifyMonitoredItemsAsync(context, items, operations, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                HashSet<int> modified = items.Complete();
                foreach (MonitoredItemModifyOperation operation in operations.Span)
                {
                    // the client would take the parameters it requested for applied.
                    if (!ServiceResult.IsBad(operation.Error) && !modified.Contains(operation.Index))
                    {
                        operation.SetError(ServiceResult.Create(
                            StatusCodes.BadNotSupported,
                            "A provider has to modify its monitored items with the modifier of the request."));
                    }
                }
            }
        }

        /// <summary>
        /// Validates the filter of a modification.
        /// </summary>
        /// <returns>The filter, or null when the client requests none, and the status.</returns>
        private async ValueTask<(AsyncCustomNodeManager.ValidateMonitoringFilterResult?, StatusCode)>
            ValidateModificationAsync(
                OperationContext context,
                DataChangeMonitoredItem item,
                ExtensionObject filter,
                CancellationToken cancellationToken)
        {
            if (filter.IsNull)
            {
                return (null, StatusCodes.Good);
            }
            (NodeMetadata? node, StatusCode status) = await GetMonitoredNodeAsync(
                context, item.ManagerHandle, item.AttributeId, cancellationToken).ConfigureAwait(false);
            if (node == null)
            {
                return (null, status);
            }
            AsyncCustomNodeManager.ValidateMonitoringFilterResult? result = await ValidateFilterAsync(
                context, item.ManagerHandle!, node, item.AttributeId, filter, cancellationToken)
                .ConfigureAwait(false);
            return (result, result?.StatusCode ?? StatusCodes.Good);
        }

        /// <inheritdoc/>
        public ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return m_provider is IMonitoringNodeProvider monitoring
                ? monitoring.DeleteMonitoredItemsAsync(context, operations, cancellationToken)
                : default;
        }

        /// <inheritdoc/>
        public ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return m_provider is IMonitoringNodeProvider monitoring
                ? monitoring.SetMonitoringModeAsync(context, monitoringMode, operations, cancellationToken)
                : default;
        }

        /// <inheritdoc/>
        public ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            return m_provider is IMonitoringNodeProvider monitoring
                ? monitoring.TransferMonitoredItemsAsync(
                    context, sendInitialValues, operations, transferOptions, cancellationToken)
                : default;
        }

        /// <inheritdoc/>
        public ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> SubscribeToEventsAsync(
            OperationContext context,
            NodeHandle sourceId,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(
                unsubscribe ? ServiceResult.Good : new ServiceResult(StatusCodes.BadNotSupported));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> ValidateEventRolePermissionsAsync(
            IEventMonitoredItem monitoredItem,
            IFilterTarget filterTarget,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A sampled monitored item asks this for every value. Its node has no
        /// <see cref="NodeState"/> on which the AccessRestrictions would be checked separately, so
        /// they are part of this check. A node that is gone has no permissions that could allow
        /// the access, so it is denied.
        /// </remarks>
        public async ValueTask<ServiceResult> ValidateRolePermissionsAsync(
            OperationContext operationContext,
            NodeId nodeId,
            PermissionType requestedPermission,
            CancellationToken cancellationToken = default)
        {
            try
            {
                return await AsyncCustomNodeManager.ValidateTargetPermissionsAsync(
                    m_context.GetServer(),
                    operationContext,
                    nodeId,
                    requestedPermission,
                    describeDenial: true,
                    validateAccessRestrictions: true,
                    requireNode: true,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                return new ServiceResult(exception);
            }
        }

        /// <inheritdoc/>
        public bool IsMultipleEventConsumerNode(NodeId nodeId)
        {
            return false;
        }

        /// <inheritdoc/>
        public void AddRootNotifier(NodeState notifier)
        {
        }

        /// <inheritdoc/>
        public ValueTask<bool> IsNodeInViewAsync(
            OperationContext context,
            NodeId viewId,
            NodeHandle nodeHandle,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<bool>(viewId.IsNull);
        }

        /// <summary>
        /// Refuses a reference on a node of a raw provider that does not keep the references other
        /// providers add.
        /// </summary>
        /// <param name="owner">The node manager of the node.</param>
        /// <param name="nodeId">The node that would get the reference.</param>
        /// <exception cref="ServiceResultException">The provider does not keep it.</exception>
        internal static void EnsureKeepsExternalReferences(IAsyncNodeManager? owner, NodeId nodeId)
        {
            if (owner is NodeProviderNodeManager { m_provider: not IExternalReferenceTarget })
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNotSupported,
                    "The provider of node {0} does not keep references other node managers add.",
                    nodeId);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The server passes the references of all node managers at startup and after a reload, so
        /// the provider gets only those on its own nodes. One that the provider cannot keep must not
        /// fail those, so it is logged only. The dispatcher refuses a reference that is added to a
        /// single node.
        /// </remarks>
        public async ValueTask AddReferencesAsync(
            ExternalReferences references,
            CancellationToken cancellationToken = default)
        {
            var target = m_provider as IExternalReferenceTarget;
            var owned = new ExternalReferences(references.Publisher);
            bool ownsAny = false;
            foreach (NodeId sourceId in references.Sources)
            {
                if (await m_provider.ResolveAsync(sourceId, cancellationToken).ConfigureAwait(false) == null)
                {
                    continue;
                }
                if (target == null)
                {
                    m_logger.ExternalReferencesNotKept(sourceId);
                    continue;
                }
                ownsAny = true;
                foreach (IReference reference in references.GetReferences(sourceId))
                {
                    owned.Add(sourceId, reference);
                }
            }
            if (ownsAny)
            {
                await target!.AddReferencesAsync(owned, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async ValueTask<ServiceResult> DeleteReferenceAsync(
            NodeHandle sourceHandle,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            bool deleteBidirectional,
            CancellationToken cancellationToken = default)
        {
            if (sourceHandle == null || m_provider is not IExternalReferenceTarget target)
            {
                return StatusCodes.BadNotSupported;
            }
            // a reference that is already gone is no error: a cleanup may run twice.
            await target
                .RemoveReferenceAsync(sourceHandle.NodeId, referenceTypeId, isInverse, targetId, cancellationToken)
                .ConfigureAwait(false);
            if (deleteBidirectional && targetId.ServerIndex == 0)
            {
                // the other direction, when the target is a node of this provider too.
                var localId = ExpandedNodeId.ToNodeId(targetId, m_context.NamespaceUris);
                if (!localId.IsNull &&
                    await m_provider.ResolveAsync(localId, cancellationToken).ConfigureAwait(false) != null)
                {
                    await target
                        .RemoveReferenceAsync(
                            localId, referenceTypeId, !isInverse, sourceHandle.NodeId, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            return ServiceResult.Good;
        }

        /// <inheritdoc/>
        public ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask SessionActivatedAsync(
            OperationContext context,
            NodeId sessionId,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<(ServiceResult, NodeId)>(
                (new ServiceResult(StatusCodes.BadUserAccessDenied), NodeId.Null));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> DeleteNodeAsync(
            OperationContext context,
            DeleteNodesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> AddReferenceAsync(
            OperationContext context,
            AddReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
        }

        /// <inheritdoc/>
        public ValueTask<ServiceResult> DeleteReferenceAsync(
            OperationContext context,
            DeleteReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadUserAccessDenied));
        }

        /// <inheritdoc/>
        public NodeId New(ISystemContext context, NodeState node)
        {
            return node?.NodeId ?? NodeId.Null;
        }

        /// <summary>
        /// Checks whether an attribute may be written, together with the StatusCode and the
        /// timestamps of the request. The rules are those of the in-memory tier.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateWriteAsync(
            OperationContext context,
            WriteOperation operation,
            CancellationToken cancellationToken)
        {
            DataValue value = operation.Request.Value;
            // the info bits of a Good value do not count, but no other attribute has any status.
            bool writesStatus = !value.StatusCode.Equals(
                StatusCodes.Good,
                operation.Request.AttributeId == Attributes.Value
                    ? StatusCodeComparison.CodeBitsOnly
                    : StatusCodeComparison.AllBits);
            bool writesTimestamp = value.SourceTimestamp != DateTimeUtc.MinValue;
            if (value.ServerTimestamp != DateTimeUtc.MinValue ||
                (operation.Request.AttributeId != Attributes.Value && (writesStatus || writesTimestamp)))
            {
                return StatusCodes.BadWriteNotSupported;
            }
            return await ValidateAccessAsync(
                context,
                operation.Handle,
                operation.Request.AttributeId,
                AccessLevels.CurrentWrite,
                (byte)((writesStatus ? AccessLevels.StatusWrite : 0) |
                    (writesTimestamp ? AccessLevels.TimestampWrite : 0)),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks the access the metadata of a node allows for one attribute: the AccessLevel for
        /// the Value of a Variable, the WriteMask for a write of any other attribute.
        /// </summary>
        /// <remarks>
        /// The metadata without a context holds what the node allows, and the metadata for the
        /// context of the request what its user may do. The access needs both; the status tells
        /// whether the node denies it for everybody or for this user only.
        /// </remarks>
        /// <param name="context">The context of the request.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="attributeId">The attribute.</param>
        /// <param name="access">
        /// <see cref="AccessLevels.CurrentRead"/> or <see cref="AccessLevels.CurrentWrite"/>.
        /// </param>
        /// <param name="writeDetails">
        /// <see cref="AccessLevels.StatusWrite"/> and <see cref="AccessLevels.TimestampWrite"/> when
        /// a write of a Value also sets the StatusCode or the SourceTimestamp.
        /// </param>
        /// <param name="cancellationToken">Cancels the check.</param>
        private async ValueTask<ServiceResult> ValidateAccessAsync(
            OperationContext context,
            NodeHandle? handle,
            uint attributeId,
            byte access,
            byte writeDetails,
            CancellationToken cancellationToken)
        {
            (ServiceResult result, NodeMetadata? node, NodeMetadata? user) = await GetAccessMetadataAsync(
                context, handle, cancellationToken).ConfigureAwait(false);
            if (node == null || user == null)
            {
                return result;
            }
            result = ValidateAccess(node, user, attributeId, access);
            return ServiceResult.IsBad(result) || writeDetails == 0
                ? result
                : ValidateAccess(node, user, attributeId, writeDetails);
        }

        /// <summary>
        /// What the provider currently tells about a node: what the node allows, and what the user of the
        /// context may do.
        /// </summary>
        /// <remarks>
        /// The node can stop allowing something while the provider finds out about the user. So the provider
        /// is asked about the node last: its answer is never older than the one for the user.
        /// </remarks>
        /// <returns>The metadata, or the error when one of them is missing.</returns>
        private async ValueTask<(ServiceResult Error, NodeMetadata? Node, NodeMetadata? User)> GetAccessMetadataAsync(
            OperationContext? context,
            NodeHandle? handle,
            CancellationToken cancellationToken)
        {
            if (handle == null)
            {
                return (StatusCodes.BadNodeIdUnknown, null, null);
            }
            try
            {
                NodeMetadata? user = await m_provider
                    .GetMetadataAsync(context, handle, cancellationToken)
                    .ConfigureAwait(false);
                NodeMetadata? node = context == null
                    ? user
                    : await m_provider.GetMetadataAsync(null, handle, cancellationToken).ConfigureAwait(false);
                return node == null || user == null
                    ? (StatusCodes.BadNodeIdUnknown, null, null)
                    : (ServiceResult.Good, node, user);
            }
            catch (ServiceResultException exception)
            {
                return (new ServiceResult(exception), null, null);
            }
        }

        private static ServiceResult ValidateAccess(NodeMetadata node, NodeMetadata user, uint attributeId, byte access)
        {
            if (Allows(node, attributeId, access))
            {
                return Allows(user, attributeId, access) ? ServiceResult.Good : StatusCodes.BadUserAccessDenied;
            }
            return access switch
            {
                AccessLevels.CurrentRead => StatusCodes.BadNotReadable,
                AccessLevels.CurrentWrite => StatusCodes.BadNotWritable,
                _ => StatusCodes.BadWriteNotSupported
            };
        }

        private static bool Allows(NodeMetadata metadata, uint attributeId, byte access)
        {
            bool isRead = access == AccessLevels.CurrentRead;
            if (attributeId != Attributes.Value)
            {
                return isRead || (metadata.WriteMask & Attributes.GetMask(attributeId)) != 0;
            }
            if (metadata.NodeClass is NodeClass.Variable or NodeClass.Unspecified)
            {
                return (metadata.AccessLevel & access) == access;
            }
            // the Value of a VariableType; the provider rejects it for other node classes.
            return isRead || (metadata.WriteMask & AttributeWriteMask.ValueForVariableType) != 0;
        }

        /// <summary>
        /// Whether the user may run the method, as the in-memory tier checks it.
        /// </summary>
        /// <remarks>
        /// The method can be disabled for everybody while it tells whether the user may run it. So it is asked
        /// about the node last, whose denial is the one the client gets.
        /// </remarks>
        private async ValueTask<ServiceResult> ValidateExecutableAsync(
            OperationContext context,
            MethodState method,
            CancellationToken cancellationToken)
        {
            if (method is MethodProxy proxy)
            {
                ServiceResult update = await UpdateAsync(proxy, context, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(update))
                {
                    return update;
                }
            }
            ServerSystemContext systemContext = context.Execution.GetSystemContext(
                context, m_context.DefaultSystemContext);
            ServiceResult ofUser = await ReadFlagAsync(Attributes.UserExecutable, StatusCodes.BadUserAccessDenied)
                .ConfigureAwait(false);
            ServiceResult ofNode = await ReadFlagAsync(Attributes.Executable, StatusCodes.BadNotExecutable)
                .ConfigureAwait(false);
            return ServiceResult.IsBad(ofNode) ? ofNode : ofUser;

            async ValueTask<ServiceResult> ReadFlagAsync(uint attributeId, StatusCode denied)
            {
                (ServiceResult read, DataValue value) = await method.ReadAttributeAsync(
                    systemContext, attributeId, default, QualifiedName.Null, new DataValue(), cancellationToken)
                    .ConfigureAwait(false);
                if (ServiceResult.IsBad(read))
                {
                    return read;
                }
                if (StatusCode.IsBad(value.StatusCode))
                {
                    return value.StatusCode;
                }
                return value.WrappedValue.TryGetValue(out bool allowed) && allowed ? ServiceResult.Good : denied;
            }
        }

        /// <summary>
        /// Asks the owner of a method that has no <see cref="MethodState"/> whether it can be run now. The
        /// owner can revoke that after the method was found, while the rest of the request is routed.
        /// </summary>
        private static async ValueTask<ServiceResult> UpdateAsync(
            MethodProxy method,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            NodeMetadata? node;
            NodeMetadata? user;
            if (method.Owner is NodeProviderNodeManager host)
            {
                // the metadata of the node itself tells whether anybody may run it.
                (ServiceResult error, node, user) = await host
                    .GetAccessMetadataAsync(context, method.OwnerHandle, cancellationToken)
                    .ConfigureAwait(false);
                if (ServiceResult.IsBad(error) && error.StatusCode != StatusCodes.BadNodeIdUnknown)
                {
                    return error;
                }
            }
            else
            {
                try
                {
                    node = user = await method.Owner
                        .GetNodeMetadataAsync(context, method.OwnerHandle, BrowseResultMask.All, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException exception)
                {
                    return new ServiceResult(exception);
                }
            }
            if (node == null || user == null)
            {
                return StatusCodes.BadMethodInvalid;
            }
            method.Executable = node.Executable;
            method.UserExecutable = user.Executable;
            return ServiceResult.Good;
        }

        /// <summary>
        /// Finds a property of a node with the routes of the operation: another node manager can own
        /// or replace it.
        /// </summary>
        /// <returns>The NodeId, or a null NodeId when the node has no such property.</returns>
        /// <exception cref="ServiceResultException">
        /// The property was not found, but the lookup of at least one of them failed.
        /// </exception>
        private async ValueTask<NodeId> FindPropertyAsync(
            OperationContext context,
            NodeHandle parent,
            QualifiedName browseName,
            CancellationToken cancellationToken)
        {
            ServiceResultException? failure = null;
            var isProperty = new ReferenceFilter(
                this, context, BrowseDirection.Forward, ReferenceTypeIds.HasProperty, includeSubtypes: true);
            ArrayOf<ProviderReference> references = await GetReferencesAsync(
                context, parent, cancellationToken).ConfigureAwait(false);
            for (int ii = 0; ii < references.Count; ii++)
            {
                ProviderReference reference = ToLocal(references[ii]);
                if (reference.TargetId.IsAbsolute ||
                    !await isProperty.MatchesAsync(reference, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                var targetId = (NodeId)reference.TargetId;
                try
                {
                    (NodeHandle? handle, IAsyncNodeManager? owner, NodeState? node) = await m_context.GetServer()
                        .NodeManager
                        .ResolveNodeAsync(context, targetId, cancellationToken)
                        .ConfigureAwait(false);
                    node ??= handle?.Node;
                    NodeMetadata? metadata = node != null || handle == null || owner == null
                        ? null
                        : await owner
                            .GetNodeMetadataAsync(context, handle, BrowseResultMask.All, cancellationToken)
                            .ConfigureAwait(false);
                    if ((node?.NodeClass ?? metadata?.NodeClass) == NodeClass.Variable &&
                        (node?.BrowseName ?? metadata!.BrowseName) == browseName)
                    {
                        return targetId;
                    }
                }
                catch (ServiceResultException exception)
                {
                    // one property that fails does not hide the others.
                    cancellationToken.ThrowIfCancellationRequested();
                    m_logger.ReferenceTargetResolutionFailed(exception, targetId);
                    failure = exception;
                }
            }
            return failure == null ? NodeId.Null : throw failure;
        }

        /// <summary>
        /// Whether a type or one of its supertypes has the method as a component. Other node managers
        /// can own the types, so they are resolved with the routes of the operation.
        /// </summary>
        private async ValueTask<bool> IsDeclaredAsync(
            OperationContext context,
            ExpandedNodeId typeDefinition,
            MethodState method,
            CancellationToken cancellationToken)
        {
            var element = new RelativePathElement
            {
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                IncludeSubtypes = true,
                TargetName = method.BrowseName
            };
            var typeId = ExpandedNodeId.ToNodeId(typeDefinition, m_context.NamespaceUris);
            for (int depth = 0; depth < ProviderTypeHierarchy.MaxDepth && !typeId.IsNull; depth++)
            {
                (NodeHandle? handle, IAsyncNodeManager? owner) = await m_context.GetServer().NodeManager
                    .ResolveManagerHandleAsync(context, typeId, cancellationToken)
                    .ConfigureAwait(false);
                if (handle != null && owner != null)
                {
                    var targetIds = new List<ExpandedNodeId>();
                    var foreignIds = new List<NodeId>();
                    await owner
                        .TranslateBrowsePathAsync(
                            context, handle, element, targetIds, foreignIds, cancellationToken)
                        .ConfigureAwait(false);
                    if (foreignIds.Contains(method.NodeId) || targetIds.Contains(method.NodeId))
                    {
                        return true;
                    }
                }
                typeId = await ProviderTypeHierarchy
                    .FindSuperTypeAsync(m_context.GetServer(), context, typeId, cancellationToken)
                    .ConfigureAwait(false);
            }
            return false;
        }

        /// <summary>
        /// Finds a method with the routes of the operation: the <see cref="MethodState"/> of its
        /// owner, or a <see cref="MethodProxy"/> made of the metadata when the owner has none.
        /// </summary>
        private async ValueTask<(MethodState? Method, NodeId ModellingRule)> ResolveMethodAsync(
            OperationContext context, NodeId methodId, CancellationToken cancellationToken)
        {
            (NodeHandle? handle, IAsyncNodeManager? owner, NodeState? node) = await m_context.GetServer().NodeManager
                .ResolveNodeAsync(context, methodId, cancellationToken)
                .ConfigureAwait(false);
            if ((node ?? handle?.Node) is MethodState method)
            {
                return (method, method.ModellingRuleId);
            }
            NodeMetadata? metadata = handle == null || owner == null
                ? null
                : await owner
                    .GetNodeMetadataAsync(context, handle, BrowseResultMask.All, cancellationToken)
                    .ConfigureAwait(false);
            if (metadata?.NodeClass != NodeClass.Method)
            {
                return (null, default);
            }
            var proxy = new MethodProxy(owner!, handle!)
            {
                NodeId = methodId,
                BrowseName = metadata.BrowseName,
                DisplayName = metadata.DisplayName,
                Executable = metadata.Executable,
                UserExecutable = metadata.Executable
            };
            return (proxy, metadata.ModellingRule);
        }

        /// <summary>
        /// The operations before the first one that does not reach the provider.
        /// </summary>
        /// <typeparam name="T">The kind of operation.</typeparam>
        private static List<T> Take<T>(ReadOnlyMemory<T> operations, int count)
        {
            var taken = new List<T>(operations.Length);
            foreach (T operation in operations.Span[..count])
            {
                taken.Add(operation);
            }
            return taken;
        }

        /// <summary>
        /// The supertype of a type of the provider, or a null NodeId when it has none. It is the same
        /// for every user.
        /// </summary>
        internal async ValueTask<NodeId> FindSuperTypeAsync(NodeHandle handle, CancellationToken cancellationToken)
        {
            ArrayOf<ProviderReference> references = await GetReferencesAsync(null, handle, cancellationToken)
                .ConfigureAwait(false);
            for (int ii = 0; ii < references.Count; ii++)
            {
                ProviderReference reference = ToLocal(references[ii]);
                if (reference.IsInverse &&
                    reference.ReferenceTypeId == ReferenceTypeIds.HasSubtype &&
                    !reference.TargetId.IsAbsolute)
                {
                    return (NodeId)reference.TargetId;
                }
            }
            return NodeId.Null;
        }

        /// <summary>
        /// The BrowseName of a ReferenceType of the provider, or a null name for another node.
        /// </summary>
        internal async ValueTask<QualifiedName> FindReferenceTypeNameAsync(
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            NodeMetadata? metadata = await m_provider
                .GetMetadataAsync(null, handle, cancellationToken)
                .ConfigureAwait(false);
            return metadata?.NodeClass == NodeClass.ReferenceType ? metadata.BrowseName : default;
        }

        /// <summary>
        /// The references of a node as the provider returns them; read each with
        /// <see cref="ToLocal"/>.
        /// </summary>
        private async ValueTask<ArrayOf<ProviderReference>> GetReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            NodeMetadata? metadata = await m_provider
                .GetMetadataAsync(context, handle, cancellationToken)
                .ConfigureAwait(false);
            if (metadata == null)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            }
            return await m_provider
                .GetReferencesAsync(context, handle, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Names a target of this server with its namespace index when the provider names it with
        /// the namespace URI, so it is not taken for a node of another server.
        /// </summary>
        private ProviderReference ToLocal(ProviderReference reference)
        {
            if (!reference.TargetId.IsAbsolute || reference.TargetId.ServerIndex != 0)
            {
                return reference;
            }
            var localId = ExpandedNodeId.ToNodeId(reference.TargetId, m_context.NamespaceUris);
            return localId.IsNull ? reference : reference with { TargetId = localId };
        }

        /// <summary>
        /// Whether the user may browse the target. The dispatcher checks the browsed node only.
        /// </summary>
        private async ValueTask<bool> IsTargetVisibleAsync(
            OperationContext context,
            ExpandedNodeId targetId,
            CancellationToken cancellationToken)
        {
            if (targetId.IsAbsolute)
            {
                return true;
            }
            try
            {
                ServiceResult result = await AsyncCustomNodeManager.ValidateTargetPermissionsAsync(
                    m_context.GetServer(),
                    context,
                    (NodeId)targetId,
                    PermissionType.Browse,
                    describeDenial: false,
                    validateAccessRestrictions: true,
                    requireNode: false,
                    cancellationToken).ConfigureAwait(false);
                return !ServiceResult.IsBad(result);
            }
            catch (ServiceResultException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                m_logger.ReferenceTargetResolutionFailed(exception, targetId);
                return false;
            }
        }

        /// <summary>
        /// The references of a node an operation asks for.
        /// </summary>
        private sealed class ReferenceFilter(
            NodeProviderNodeManager host,
            OperationContext? context,
            BrowseDirection direction,
            NodeId referenceTypeId,
            bool includeSubtypes)
        {
            public ValueTask<bool> MatchesAsync(ProviderReference reference, CancellationToken cancellationToken)
            {
                if ((direction == BrowseDirection.Forward && reference.IsInverse) ||
                    (direction == BrowseDirection.Inverse && !reference.IsInverse))
                {
                    return new ValueTask<bool>(false);
                }
                return m_types.MatchesAsync(reference.ReferenceTypeId, cancellationToken);
            }

            private readonly ReferenceTypeFilter m_types = new(
                host.m_context.TypeTree,
                host.m_context.GetServer,
                context,
                referenceTypeId,
                includeSubtypes,
                host.m_logger);
        }

        /// <summary>
        /// A method whose owner has no <see cref="MethodState"/> for it. The host asks the owner again
        /// before it relies on whether the method can be run.
        /// </summary>
        private sealed class MethodProxy(IAsyncNodeManager owner, NodeHandle handle) : MethodState(null)
        {
            public IAsyncNodeManager Owner { get; } = owner;

            public NodeHandle OwnerHandle { get; } = handle;
        }

        /// <summary>
        /// The references a continuation point goes through. The array belongs to the provider.
        /// </summary>
        private sealed record BrowsedReferences(ArrayOf<ProviderReference> References);

        /// <summary>
        /// What the host validated for an operation.
        /// </summary>
        /// <param name="Filter">The validated filter, or null when the client requests none.</param>
        /// <param name="MinimumSamplingInterval">The MinimumSamplingInterval of the node.</param>
        private readonly record struct ValidatedParameters(
            AsyncCustomNodeManager.ValidateMonitoringFilterResult? Filter,
            double MinimumSamplingInterval);

        /// <summary>
        /// The operations of a request that passed the validation, with the parameters of each. Until
        /// the request completes, the provider can apply them from any thread.
        /// </summary>
        private sealed class ValidatedOperations
        {
            /// <summary>
            /// Adds an operation.
            /// </summary>
            /// <param name="batch">
            /// The batch of the operation. The parameters the client requests do not identify the
            /// request: a client in the process can use the same object for two requests.
            /// </param>
            /// <param name="index">The index of the operation.</param>
            /// <param name="parameters">What the host validated for the operation.</param>
            public void Add(object batch, int index, ValidatedParameters parameters)
            {
                m_operations[(batch, index)] = parameters;
            }

            /// <summary>
            /// Runs an action with the validated parameters of an operation.
            /// </summary>
            /// <typeparam name="T">The result of the action.</typeparam>
            /// <exception cref="ArgumentException">The operation is not part of the request.</exception>
            /// <exception cref="InvalidOperationException">The request has completed.</exception>
            public T Apply<T>(object batch, int index, Func<ValidatedParameters, T> action)
            {
                lock (m_lock)
                {
                    if (m_isComplete)
                    {
                        throw new InvalidOperationException("The request has completed.");
                    }
                    if (!m_operations.TryGetValue((batch, index), out ValidatedParameters parameters))
                    {
                        throw new ArgumentException("The operation is not part of the request.");
                    }
                    return action(parameters);
                }
            }

            /// <summary>
            /// Accepts no more operations.
            /// </summary>
            public void Complete()
            {
                lock (m_lock)
                {
                    m_isComplete = true;
                }
            }

            private readonly Lock m_lock = new();
            private readonly Dictionary<(object Batch, int Index), ValidatedParameters> m_operations = [];
            private bool m_isComplete;
        }

        /// <summary>
        /// Modifies the monitored items of one request.
        /// </summary>
        private sealed class MonitoredItemModifier(
            NodeProviderNodeManager host,
            OperationContext context,
            TimestampsToReturn timestampsToReturn) : IProviderMonitoredItemModifier
        {
            public TimestampsToReturn TimestampsToReturn => timestampsToReturn;

            public ValidatedOperations Validated { get; } = new();

            public void Modify(MonitoredItemModifyOperation operation, double samplingInterval, uint queueSize)
            {
                _ = Validated.Apply(operation.Batch, operation.Index, validated =>
                {
                    var item = (DataChangeMonitoredItem)operation.MonitoredItem;
                    MonitoringParameters parameters = operation.Request.RequestedParameters;
                    _ = parameters.Filter.TryGetValue(out MonitoringFilter? originalFilter);
                    double publishingInterval = item.SubscriptionCallback is ISubscription subscription
                        ? subscription.PublishingInterval
                        : item.SamplingInterval;
                    operation.SetError(item.ModifyValidatedAttributes(
                        context.DiagnosticsMask,
                        timestampsToReturn,
                        parameters.ClientHandle,
                        originalFilter,
                        validated.Filter?.FilterToUse,
                        validated.Filter?.Range,
                        host.ReviseSamplingInterval(
                            samplingInterval, publishingInterval, validated.MinimumSamplingInterval),
                        queueSize,
                        parameters.DiscardOldest));
                    return m_modified.Add(operation.Index);
                });
            }

            /// <summary>
            /// Ends the request and returns the indexes of the operations it applied.
            /// </summary>
            public HashSet<int> Complete()
            {
                Validated.Complete();
                return m_modified;
            }

            private readonly HashSet<int> m_modified = [];
        }

        /// <summary>
        /// Creates the monitored items of one request.
        /// </summary>
        private sealed class MonitoredItemFactory(
            NodeProviderNodeManager host,
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemIdFactory ids) : IProviderMonitoredItemFactory
        {
            public uint SubscriptionId => subscriptionId;

            public double PublishingInterval => publishingInterval;

            public TimestampsToReturn TimestampsToReturn => timestampsToReturn;

            public ValidatedOperations Validated { get; } = new();

            /// <summary>
            /// Ends the request and returns the items it created with the index of their operation.
            /// </summary>
            public Dictionary<DataChangeMonitoredItem, int> Complete()
            {
                Validated.Complete();
                return m_created;
            }

            public ISampledDataChangeMonitoredItem Create(
                MonitoredItemCreateOperation operation,
                double samplingInterval,
                uint queueSize)
            {
                return Validated.Apply(operation.Batch, operation.Index, validated =>
                {
                    DataChangeMonitoredItem item = Create(operation, validated, samplingInterval, queueSize);
                    m_created.Add(item, operation.Index);
                    operation.SetResult(item);
                    return item;
                });
            }

            private DataChangeMonitoredItem Create(
                MonitoredItemCreateOperation operation,
                ValidatedParameters validated,
                double samplingInterval,
                uint queueSize)
            {
                // the item keeps the check of its deliveries, which must not keep the request.
                NodeProviderNodeManager owner = host;
                // the validation resolved the node with the handle.
                NodeHandle handle = operation.Handle!;
                ReadValueId itemToMonitor = operation.Request.ItemToMonitor;
                MonitoringParameters parameters = operation.Request.RequestedParameters;
                _ = parameters.Filter.TryGetValue(out MonitoringFilter? originalFilter);
                var item = new DataChangeMonitoredItem(
                    owner.m_context.GetServer(),
                    owner,
                    handle,
                    subscriptionId,
                    ids.GetNextId(),
                    itemToMonitor,
                    context.DiagnosticsMask,
                    timestampsToReturn,
                    operation.Request.MonitoringMode,
                    parameters.ClientHandle,
                    originalFilter,
                    validated.Filter?.FilterToUse,
                    validated.Filter?.Range,
                    owner.ReviseSamplingInterval(
                        samplingInterval, publishingInterval, validated.MinimumSamplingInterval),
                    Math.Min(queueSize, owner.m_maxQueueSize),
                    parameters.DiscardOldest,
                    sourceSamplingInterval: 0);
                item.CheckDeliveries(
                    context.Session,
                    owner.m_maxQueueSize,
                    (subscriber, ct) => owner.CheckDeliveryAsync(subscriber, handle, itemToMonitor, ct));
                return item;
            }

            private readonly Dictionary<DataChangeMonitoredItem, int> m_created = [];
        }

        private const int kDefaultMaxQueueSize = 1000;

        /// <summary>
        /// How often the metadata is read again because the defaults of the namespace have changed meanwhile.
        /// </summary>
        private const int kMaxPermissionReadAttempts = 64;

        private readonly INodeProviderContext m_context;
        private readonly INodeProvider m_provider;
        private readonly uint m_maxQueueSize;
        private readonly double m_minSamplingInterval;
        private readonly ILogger m_logger;
        private readonly Lock m_stopLock = new();
        private TaskCompletionSource<bool>? m_stop;
        private TaskCompletionSource<bool>? m_disposal;
        private volatile bool m_isStarted;
    }

    /// <summary>
    /// Source-generated log messages of the host of a raw provider.
    /// </summary>
    internal static partial class NodeProviderNodeManagerLog
    {
        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 5, Level = LogLevel.Warning,
            Message = "A monitored item that a provider created, but that is not the result of the request, was not cleaned up.")]
        public static partial void RefusedMonitoredItemCleanupFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 6, Level = LogLevel.Warning,
            Message = "The provider of node {NodeId} does not keep the references other node managers declare on it.")]
        public static partial void ExternalReferencesNotKept(this ILogger logger, NodeId nodeId);

        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 9, Level = LogLevel.Warning,
            Message = "A provider cannot tell the MinimumSamplingInterval of its nodes; the minimum of the server applies.")]
        public static partial void MinimumSamplingIntervalNotRead(this ILogger logger, Exception exception);
    }
}
