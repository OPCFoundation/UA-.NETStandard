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
            INodeProvider provider)
        {
            m_context = context;
            m_provider = provider;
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
        /// the server. They are read first, because that can take time while the provider changes the
        /// access, and again when they have changed since then. Metadata or defaults that cannot be
        /// read fail the operation instead of being skipped.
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
            NodeId nodeId = targetHandle.NodeId;
            for (int attempt = 0; attempt < kMaxPermissionReadAttempts; attempt++)
            {
                NamespaceDefaultPermissions defaults = await ReadNamespaceDefaultsAsync(
                    context, nodeId, cancellationToken).ConfigureAwait(false);
                NodeMetadata? metadata = await m_provider
                    .GetMetadataAsync(context, targetHandle, cancellationToken)
                    .ConfigureAwait(false);
                if (metadata == null)
                {
                    return null;
                }
                // a handle does not have to name the node as its metadata does.
                bool isSameNamespace = metadata.NodeId.NamespaceIndex == nodeId.NamespaceIndex;
                nodeId = metadata.NodeId;
                if (isSameNamespace && defaults.Generation == NamespaceDefaultPermissionReader.Generation)
                {
                    return metadata.WithNamespaceDefaults(defaults);
                }
            }
            throw new ServiceResultException(StatusCodes.BadInvalidState);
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
        /// The dispatcher checks the permissions of the user, but not the AccessLevel, and the permissions can
        /// end while it routes the rest of the request: a read that the last answer of the provider does not
        /// allow does not reach it.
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
                uint attributeId = operation.Request.AttributeId;
                ServiceResult access =
                    attributeId == Attributes.Value || NodeManagerServiceDispatcher.IsClientRequest(context)
                    ? await ValidateAccessAsync(
                        context,
                        operation.Handle,
                        attributeId,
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
        /// The permissions on the object and the method are checked again: they can end while the dispatcher
        /// routes the rest of the request. The method can be a node of another node manager, so its
        /// attributes are read, handlers included, as the in-memory tier does before it runs a method. The
        /// host audits the calls it refuses, without the input arguments: only the provider knows which of
        /// them are secret.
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
                        : await ValidateCallAsync(
                            context, operation.Handle, operation.Method, cancellationToken).ConfigureAwait(false);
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
                    context, continuationPoint.NodeToBrowse, isBrowse: true, cancellationToken)
                    .ConfigureAwait(false));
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
        /// The request has more references to go through than it may, or the user may not browse the node.
        /// </exception>
        public ValueTask TranslateBrowsePathAsync(
            OperationContext context,
            NodeHandle sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            CancellationToken cancellationToken = default)
        {
            return TranslateBrowsePathAsync(
                context, sourceHandle, relativePath, targetIds, unresolvedTargetIds, isBrowse: true, cancellationToken);
        }

        /// <summary>
        /// Finds the targets of one element of a path. A user who may call a method may not have to be able to
        /// browse the type that declares it, so <paramref name="isBrowse"/> says whether the user asks.
        /// </summary>
        private async ValueTask TranslateBrowsePathAsync(
            OperationContext context,
            NodeHandle sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            bool isBrowse,
            CancellationToken cancellationToken)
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
                context, sourceHandle, isBrowse, cancellationToken).ConfigureAwait(false);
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
        /// A raw provider has no monitored items, so the members for existing ones have nothing to do.
        /// </remarks>
        public ValueTask CreateMonitoredItemsAsync(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemCreateOperation> operations,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            CancellationToken cancellationToken = default)
        {
            foreach (MonitoredItemCreateOperation operation in operations.Span)
            {
                operation.SetError(StatusCodes.BadNotSupported);
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        /// <inheritdoc/>
        public ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            return default;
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
        /// The node has no <see cref="NodeState"/> on which the AccessRestrictions would be checked
        /// separately, so they are part of this check. A node that is gone has no permissions that
        /// could allow the access, so it is denied.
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
        /// The access needs both what the node allows and what the user may do. The status tells
        /// whether the node denies it for everybody or for this user only. The dispatcher has checked the
        /// permissions and the access restrictions of the user before, but the provider can have changed them
        /// since then, so its last answer counts for them too.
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
            (ServiceResult result, NodeMetadata? node) = await ValidateNodeAsync(
                context,
                handle,
                access == AccessLevels.CurrentRead
                    ? NodeManagerServiceDispatcher.GetReadPermission(attributeId)
                    : NodeManagerServiceDispatcher.GetWritePermission(attributeId),
                cancellationToken).ConfigureAwait(false);
            if (node == null || ServiceResult.IsBad(result))
            {
                return result;
            }
            result = ValidateAccess(node, attributeId, access);
            return ServiceResult.IsBad(result) || writeDetails == 0
                ? result
                : ValidateAccess(node, attributeId, writeDetails);
        }

        /// <summary>
        /// Asks the provider about a node and checks a permission of the user with the answer.
        /// </summary>
        /// <returns>The result of the check, and the metadata unless the provider has no such node.</returns>
        private async ValueTask<(ServiceResult Result, NodeMetadata? Node)> ValidateNodeAsync(
            OperationContext context,
            NodeHandle? handle,
            PermissionType permission,
            CancellationToken cancellationToken)
        {
            NodeMetadata? node = null;
            if (handle != null)
            {
                try
                {
                    node = NodeManagerServiceDispatcher.IsClientRequest(context)
                        ? await GetNodeMetadataAsync(context, handle, BrowseResultMask.All, cancellationToken)
                            .ConfigureAwait(false)
                        : await m_provider.GetMetadataAsync(context, handle, cancellationToken).ConfigureAwait(false);
                }
                catch (ServiceResultException exception)
                {
                    return (new ServiceResult(exception), null);
                }
            }
            return node == null
                ? (StatusCodes.BadNodeIdUnknown, null)
                : (ValidatePermissions(context, node, permission), node);
        }

        /// <summary>
        /// Checks the role permissions and the access restrictions in the metadata of a node, as the dispatcher
        /// does for the request of a client.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="node">The metadata, with the defaults of the namespace.</param>
        /// <param name="permission">The permission the request needs.</param>
        private ServiceResult ValidatePermissions(
            OperationContext context,
            NodeMetadata node,
            PermissionType permission)
        {
            if (!NodeManagerServiceDispatcher.IsClientRequest(context))
            {
                return ServiceResult.Good;
            }
            ServiceResult result = NodeManagerRequestValidation.ValidateRolePermissions(
                m_context.GetServer(), context, node, permission);
            return ServiceResult.IsBad(result)
                ? result
                : NodeManagerRequestValidation.ValidateAccessRestrictions(context, node, permission);
        }

        private static ServiceResult ValidateAccess(NodeMetadata node, uint attributeId, byte access)
        {
            if (Allows(node.AccessLevel, node.WriteMask))
            {
                return Allows(node.UserAccessLevel ?? node.AccessLevel, node.UserWriteMask ?? node.WriteMask)
                    ? ServiceResult.Good
                    : StatusCodes.BadUserAccessDenied;
            }
            return access switch
            {
                AccessLevels.CurrentRead => StatusCodes.BadNotReadable,
                AccessLevels.CurrentWrite => StatusCodes.BadNotWritable,
                _ => StatusCodes.BadWriteNotSupported
            };

            bool Allows(byte accessLevel, AttributeWriteMask writeMask)
            {
                bool isRead = access == AccessLevels.CurrentRead;
                if (attributeId != Attributes.Value)
                {
                    return isRead || (writeMask & Attributes.GetMask(attributeId)) != 0;
                }
                if (node.NodeClass is NodeClass.Variable or NodeClass.Unspecified)
                {
                    return (accessLevel & access) == access;
                }
                // the Value of a VariableType; the provider rejects it for other node classes.
                return isRead || (writeMask & AttributeWriteMask.ValueForVariableType) != 0;
            }
        }

        /// <summary>
        /// Whether the user may call the method on the object now. The method is checked last.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateCallAsync(
            OperationContext context,
            NodeHandle? objectHandle,
            MethodState method,
            CancellationToken cancellationToken)
        {
            if (NodeManagerServiceDispatcher.IsClientRequest(context))
            {
                (ServiceResult result, _) = await ValidateNodeAsync(
                    context, objectHandle, PermissionType.Call, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result))
                {
                    return result;
                }
            }
            return await ValidateExecutableAsync(context, method, cancellationToken).ConfigureAwait(false);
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
            ServiceResult permission = ServiceResult.Good;
            if (method is MethodProxy proxy)
            {
                permission = await UpdateAsync(proxy, context, cancellationToken).ConfigureAwait(false);
            }
            else if (NodeManagerServiceDispatcher.IsClientRequest(context))
            {
                permission = await ValidateRolePermissionsAsync(
                    context, method.NodeId, PermissionType.Call, cancellationToken).ConfigureAwait(false);
            }
            if (ServiceResult.IsBad(permission))
            {
                return permission;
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
        /// owner can revoke that or the permission of the user after the method was found, while the rest of
        /// the request is routed.
        /// </summary>
        private async ValueTask<ServiceResult> UpdateAsync(
            MethodProxy method,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            NodeMetadata? metadata;
            try
            {
                metadata = await method.Owner
                    .GetNodeMetadataAsync(context, method.OwnerHandle, BrowseResultMask.All, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                return new ServiceResult(exception);
            }
            if (metadata == null)
            {
                return StatusCodes.BadMethodInvalid;
            }
            method.Update(metadata);
            return ValidatePermissions(context, metadata, PermissionType.Call);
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
                    if (owner is NodeProviderNodeManager host)
                    {
                        await host
                            .TranslateBrowsePathAsync(
                                context, handle, element, targetIds, foreignIds, isBrowse: false, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await owner
                            .TranslateBrowsePathAsync(
                                context, handle, element, targetIds, foreignIds, cancellationToken)
                            .ConfigureAwait(false);
                    }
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
        /// owner, or a <see cref="MethodProxy"/> made of the metadata when the owner has none. A node that a
        /// raw provider keeps in its handle is its own business: what it tells about the method counts.
        /// </summary>
        private async ValueTask<(MethodState? Method, NodeId ModellingRule)> ResolveMethodAsync(
            OperationContext context, NodeId methodId, CancellationToken cancellationToken)
        {
            (NodeHandle? handle, IAsyncNodeManager? owner, NodeState? node) = await m_context.GetServer().NodeManager
                .ResolveNodeAsync(context, methodId, cancellationToken)
                .ConfigureAwait(false);
            if (owner is not NodeProviderNodeManager && (node ?? handle?.Node) is MethodState method)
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
                DisplayName = metadata.DisplayName
            };
            proxy.Update(metadata);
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
        /// What the type hierarchy needs to know about a type of the provider. It is the same for every user.
        /// </summary>
        /// <returns>
        /// The type, or null when the provider does not have it: a handle only claims the node, and another
        /// node manager with the same namespace can own it.
        /// </returns>
        internal async ValueTask<ProviderType?> FindTypeAsync(NodeHandle handle, CancellationToken cancellationToken)
        {
            NodeMetadata? metadata = await m_provider
                .GetMetadataAsync(null, handle, cancellationToken)
                .ConfigureAwait(false);
            if (metadata == null)
            {
                return null;
            }
            QualifiedName name = metadata.NodeClass == NodeClass.ReferenceType ? metadata.BrowseName : default;
            ArrayOf<ProviderReference> references = await m_provider
                .GetReferencesAsync(null, handle, cancellationToken)
                .ConfigureAwait(false);
            for (int ii = 0; ii < references.Count; ii++)
            {
                ProviderReference reference = ToLocal(references[ii]);
                if (reference.IsInverse &&
                    reference.ReferenceTypeId == ReferenceTypeIds.HasSubtype &&
                    !reference.TargetId.IsAbsolute)
                {
                    return new ProviderType((NodeId)reference.TargetId, name);
                }
            }
            return new ProviderType(NodeId.Null, name);
        }

        /// <summary>
        /// The references of a node as the provider returns them; read each with
        /// <see cref="ToLocal"/>. With <paramref name="isBrowse"/> the user must be allowed to browse the
        /// node, also when that ended after the dispatcher checked it.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The provider does not have the node, or the user may not browse it.
        /// </exception>
        private async ValueTask<ArrayOf<ProviderReference>> GetReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            bool isBrowse,
            CancellationToken cancellationToken)
        {
            if (isBrowse && context != null)
            {
                (ServiceResult result, _) = await ValidateNodeAsync(
                    context, handle, PermissionType.Browse, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result))
                {
                    throw new ServiceResultException(result);
                }
            }
            else if (await m_provider.GetMetadataAsync(context, handle, cancellationToken)
                .ConfigureAwait(false) == null)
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

            /// <summary>
            /// Takes over whether anybody and whether the user can run the method.
            /// </summary>
            public void Update(NodeMetadata metadata)
            {
                Executable = metadata.Executable;
                UserExecutable = metadata.UserExecutable ?? metadata.Executable;
            }
        }

        /// <summary>
        /// The references a continuation point goes through. The array belongs to the provider.
        /// </summary>
        private sealed record BrowsedReferences(ArrayOf<ProviderReference> References);

        /// <summary>
        /// How often the metadata is read again because the defaults of the namespace have changed meanwhile.
        /// </summary>
        private const int kMaxPermissionReadAttempts = 64;

        private readonly INodeProviderContext m_context;
        private readonly INodeProvider m_provider;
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
        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 6, Level = LogLevel.Warning,
            Message = "The provider of node {NodeId} does not keep the references other node managers declare on it.")]
        public static partial void ExternalReferencesNotKept(this ILogger logger, NodeId nodeId);
    }
}
