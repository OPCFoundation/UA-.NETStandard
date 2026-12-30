// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Hosts a raw <see cref="INodeProvider"/> as a node manager: answers the
    /// operations of capabilities the provider does not have, enforces the access the
    /// metadata of a node allows, reads the attributes the metadata holds, and derives Browse and
    /// TranslateBrowsePath from <see cref="INodeProvider.GetReferencesAsync"/>.
    /// </summary>
    /// <remarks>
    /// This host passes the monitored items on to an <see cref="IMonitoringNodeProvider"/>;
    /// <see cref="SampledNodeProviderNodeManager"/> samples the nodes of every other provider.
    /// </remarks>
    internal class NodeProviderNodeManager :
        IAsyncNodeManager,
        IAsyncDisposable,
        INodeManagerOverrideBrowseCapability,
        INodeManagerReloadParticipant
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

        /// <summary>
        /// The server that hosts the provider.
        /// </summary>
        protected IServerInternal Server => m_context.GetServer();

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
        public virtual async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            // a change of a reference that has begun ends first; a later one finds the host stopped.
            // A request that is cancelled already stops the provider when there is nothing to wait for.
            if (!await m_referenceGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            {
                await m_referenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            try
            {
                if (!m_isStopped)
                {
                    await FindSourceOwnersAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                // before the host shows that it is stopped, so a disposal finds the stop it waits for.
                bool isOwnStop = TryBeginStop(out TaskCompletionSource<bool> stop);
                EndService();
                m_referenceGate.Release();
                await StopProviderAsync(stop, isOwnStop, cancellationToken).ConfigureAwait(false);
            }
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

        /// <summary>
        /// Stops the provider when it still runs, and disposes it. Runs once.
        /// </summary>
        private protected virtual async ValueTask DisposeProviderAsync()
        {
            if (!m_isStopped)
            {
                await m_referenceGate.WaitAsync().ConfigureAwait(false);
                EndService();
                m_referenceGate.Release();
            }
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
            return ResolveOwnAsync(nodeId, cancellationToken);
        }

        /// <summary>
        /// Asks the provider for the handle of a node. What the host has to know about monitored nodes it asks
        /// with this and the three methods that follow, so work in the background can limit the calls.
        /// </summary>
        protected ValueTask<NodeHandle?> ResolveOwnAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            return ProviderCallLimit.Current is { } limit
                ? limit.CallAsync(
                    (m_provider, nodeId, cancellationToken),
                    static call => call.m_provider.ResolveAsync(call.nodeId, call.cancellationToken),
                    cancellationToken)
                : m_provider.ResolveAsync(nodeId, cancellationToken);
        }

        /// <summary>
        /// Asks the provider for the metadata of a node. A provider does not have to tell the NodeClass: the
        /// node counts as a variable then, for every service.
        /// </summary>
        private async ValueTask<NodeMetadata?> GetOwnMetadataAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            ValueTask<NodeMetadata?> answer = ProviderCallLimit.Current is { } limit
                ? limit.CallAsync(
                    (m_provider, context, handle, cancellationToken),
                    static call => call.m_provider.GetMetadataAsync(call.context, call.handle, call.cancellationToken),
                    cancellationToken)
                : m_provider.GetMetadataAsync(context, handle, cancellationToken);
            NodeMetadata? metadata = await answer.ConfigureAwait(false);
            return metadata?.WithDefaultNodeClass(NodeClass.Variable);
        }

        /// <summary>
        /// Asks the provider for the references of a node.
        /// </summary>
        private ValueTask<ArrayOf<ProviderReference>> GetOwnReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            return ProviderCallLimit.Current is { } limit
                ? limit.CallAsync(
                    (m_provider, context, handle, cancellationToken),
                    static call => call.m_provider.GetReferencesAsync(call.context, call.handle, call.cancellationToken),
                    cancellationToken)
                : m_provider.GetReferencesAsync(context, handle, cancellationToken);
        }

        /// <summary>
        /// Asks the provider for the values that the caller admits.
        /// </summary>
        private ValueTask ReadOwnAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            Func<ReadOnlyMemory<ReadOperation>, ReadOnlyMemory<ReadOperation>>? admitReads,
            CancellationToken cancellationToken)
        {
            return ProviderCallLimit.Current is { } limit
                ? limit.CallAsync(
                    (host: this, context, maxAge, operations, admitReads, cancellationToken),
                    static call => call.host.ReadAdmittedAsync(
                        call.context, call.maxAge, call.operations, call.admitReads, call.cancellationToken),
                    cancellationToken)
                : ReadAdmittedAsync(context, maxAge, operations, admitReads, cancellationToken);
        }

        private ValueTask ReadAdmittedAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            Func<ReadOnlyMemory<ReadOperation>, ReadOnlyMemory<ReadOperation>>? admitReads,
            CancellationToken cancellationToken)
        {
            if (admitReads != null && !operations.IsEmpty)
            {
                operations = admitReads(operations);
            }
            return operations.IsEmpty
                ? default
                : m_provider.ReadAsync(context, maxAge, operations, cancellationToken);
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
            NamespaceDefaultPermissions defaults = await NamespaceDefaultPermissionReader.ReadAsync(
                Server,
                GetSystemContext(context),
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
        /// a variable that is not readable does not reach the provider. An attribute the provider
        /// leaves unanswered is read from the metadata of the node.
        /// </remarks>
        public ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return ReadAsync(
                context, maxAge, operations, admitReads: null, reportsFailures: false, cancellationToken);
        }

        /// <summary>
        /// Reads like <see cref="ReadAsync(OperationContext, double, ReadOnlyMemory{ReadOperation}, CancellationToken)"/>
        /// and lets the caller decide right before the provider is asked: the checks before that can take long.
        /// No dispatcher has checked the permissions of such a read, so the Value needs those too.
        /// </summary>
        /// <param name="context">The context of the operation.</param>
        /// <param name="maxAge">The maximum age of the values.</param>
        /// <param name="operations">The operations.</param>
        /// <param name="admitReads">
        /// Called right before the provider is asked, if it is, with the operations it is asked for. Returns
        /// those that still count, and sets an error for the others.
        /// </param>
        /// <param name="reportsFailures">
        /// Whether a provider that throws fails only the operations it has not answered, as a sample needs it:
        /// nothing else tells the subscribers. An operation counts as answered once it has an error, also a
        /// Good one, so it must not have one yet.
        /// </param>
        /// <param name="cancellationToken">Cancels the request.</param>
        internal async ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            Func<ReadOnlyMemory<ReadOperation>, ReadOnlyMemory<ReadOperation>>? admitReads,
            bool reportsFailures,
            CancellationToken cancellationToken)
        {
            List<ReadOperation>? allowed = null;
            bool readsMetadata = false;
            for (int ii = 0; ii < operations.Length; ii++)
            {
                ReadOperation operation = operations.Span[ii];
                if (operation.Request.AttributeId != Attributes.Value)
                {
                    operation.SetError(s_unanswered);
                    readsMetadata = true;
                    allowed?.Add(operation);
                    continue;
                }
                ServiceResult access;
                try
                {
                    access = admitReads == null
                        ? await ValidateAccessAsync(
                            context,
                            operation.Handle,
                            Attributes.Value,
                            AccessLevels.CurrentRead,
                            writeDetails: 0,
                            cancellationToken).ConfigureAwait(false)
                        : await ValidateReadAccessAsync(
                            context, operation.Handle, Attributes.Value, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (reportsFailures && IsProviderFailure(exception, cancellationToken))
                {
                    access = ReportSampleFailure(exception);
                }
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
            ReadOnlyMemory<ReadOperation> reads = allowed?.ToArray() ?? operations;
            try
            {
                await ReadOwnAsync(context, maxAge, reads, admitReads, cancellationToken).ConfigureAwait(false);
                if (reportsFailures && !reads.IsEmpty && Volatile.Read(ref m_isSampleFailureLogged) != 0)
                {
                    // the next failure is a new one.
                    Volatile.Write(ref m_isSampleFailureLogged, 0);
                }
            }
            catch (Exception exception) when (reportsFailures && IsProviderFailure(exception, cancellationToken))
            {
                ServiceResult failure = ReportSampleFailure(exception);
                foreach (ReadOperation operation in reads.Span)
                {
                    if (operation.Error == null || ReferenceEquals(operation.Error, s_unanswered))
                    {
                        operation.SetError(failure);
                    }
                }
            }
            for (int ii = 0; readsMetadata && ii < operations.Length; ii++)
            {
                ReadOperation operation = operations.Span[ii];
                try
                {
                    await CompleteFromMetadataAsync(context, operation, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (reportsFailures && IsProviderFailure(exception, cancellationToken))
                {
                    operation.SetError(ReportSampleFailure(exception));
                }
            }
        }

        /// <summary>
        /// Answers the read of an attribute that the provider left unanswered with the metadata of the node,
        /// and limits what it answered for an attribute of the user.
        /// </summary>
        private async ValueTask CompleteFromMetadataAsync(
            OperationContext context,
            ReadOperation operation,
            CancellationToken cancellationToken)
        {
            uint attributeId = operation.Request.AttributeId;
            bool ofUser = attributeId is
                Attributes.UserAccessLevel or
                Attributes.UserWriteMask or
                Attributes.UserExecutable or
                Attributes.UserRolePermissions;
            if (!ReferenceEquals(operation.Error, s_unanswered))
            {
                if (ofUser &&
                    !ServiceResult.IsBad(operation.Error) &&
                    !StatusCode.IsBad(operation.Result.StatusCode))
                {
                    await LimitToNodeAsync(context, operation, cancellationToken).ConfigureAwait(false);
                }
                return;
            }
            // these tell what the node allows; the user has attributes of its own.
            bool ofNode = attributeId is
                Attributes.AccessLevel or
                Attributes.AccessLevelEx or
                Attributes.WriteMask or
                Attributes.Executable;
            (ServiceResult error, NodeMetadata? metadata) = await GetProviderMetadataAsync(
                ofNode ? null : context, operation.Handle, cancellationToken).ConfigureAwait(false);
            NodeMetadata? node = metadata;
            if (metadata != null && ofUser)
            {
                // the user never gets more than the node allows.
                (error, node) = await GetProviderMetadataAsync(
                    null, operation.Handle, cancellationToken).ConfigureAwait(false);
            }
            if (metadata == null || node == null)
            {
                operation.SetError(error);
            }
            else if (TryGetAttribute(metadata, node, attributeId, out Variant value))
            {
                if (attributeId == Attributes.UserRolePermissions)
                {
                    (error, value) = await LimitRolePermissionsAsync(
                        context, operation.Handle, value, cancellationToken).ConfigureAwait(false);
                    if (ServiceResult.IsBad(error))
                    {
                        operation.SetError(error);
                        return;
                    }
                }
                operation.SetResult(await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                    this,
                    context,
                    metadata.NodeId,
                    attributeId,
                    new DataValue(value, StatusCodes.Good, DateTimeUtc.MinValue, DateTimeUtc.Now),
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Whether an exception is a failure of the provider, and not the end of the work it was called for.
        /// </summary>
        internal static bool IsProviderFailure(Exception exception, CancellationToken cancellationToken)
        {
            return exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested;
        }

        /// <summary>
        /// The error a monitored item reports when the provider throws.
        /// </summary>
        internal static ServiceResult ToError(Exception exception)
        {
            return ServiceResult.Create(
                exception, StatusCodes.BadUnexpectedError, "The provider failed for a monitored item.");
        }

        /// <summary>
        /// The error the items of a sample report when the provider throws. A provider can fail for many
        /// items and samples in a row, so only the first exception since the last read that worked is logged.
        /// </summary>
        internal ServiceResult ReportSampleFailure(Exception exception)
        {
            if (Interlocked.Exchange(ref m_isSampleFailureLogged, 1) == 0)
            {
                m_logger.ProviderFailedForSample(exception);
            }
            return ToError(exception);
        }

        /// <summary>
        /// Limits what the provider says the user may do to what the metadata of the node allows, both
        /// that of the node itself and that the user gets, so a client is not told about an access the
        /// host refuses.
        /// </summary>
        private async ValueTask LimitToNodeAsync(
            OperationContext context,
            ReadOperation operation,
            CancellationToken cancellationToken)
        {
            uint attributeId = operation.Request.AttributeId;
            DataValue result = operation.Result;
            Variant value = result.WrappedValue;
            if (attributeId == Attributes.UserRolePermissions)
            {
                (ServiceResult refused, value) = await LimitRolePermissionsAsync(
                    context, operation.Handle, value, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(refused))
                {
                    operation.SetError(refused);
                }
                else
                {
                    operation.SetResult(result.WithWrappedValue(value), operation.Error);
                }
                return;
            }
            (ServiceResult error, NodeMetadata? metadata) = await GetProviderMetadataAsync(
                context, operation.Handle, cancellationToken).ConfigureAwait(false);
            NodeMetadata? node = null;
            if (metadata != null)
            {
                (error, node) = await GetProviderMetadataAsync(
                    null, operation.Handle, cancellationToken).ConfigureAwait(false);
            }
            if (metadata == null || node == null)
            {
                operation.SetError(error);
                return;
            }
            Variant limited = attributeId switch
            {
                Attributes.UserAccessLevel when value.TryGetValue(out byte access) =>
                    Variant.From((byte)(access & metadata.AccessLevel & node.AccessLevel)),
                Attributes.UserWriteMask when value.TryGetValue(out uint mask) =>
                    Variant.From(mask & (uint)(metadata.WriteMask & node.WriteMask)),
                Attributes.UserExecutable when value.TryGetValue(out bool executable) =>
                    Variant.From(executable && metadata.Executable && node.Executable),
                _ => value
            };
            operation.SetResult(
                await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                    this,
                    context,
                    node.NodeId,
                    attributeId,
                    result.WithWrappedValue(limited),
                    cancellationToken).ConfigureAwait(false),
                operation.Error);
        }

        /// <summary>
        /// Limits the UserRolePermissions of a node to the roles of the user and to the permissions the
        /// host enforces: those in the metadata the user gets and in that of the node itself, and the
        /// defaults of the namespace for the ones they do not have.
        /// </summary>
        private async ValueTask<(ServiceResult Error, Variant Value)> LimitRolePermissionsAsync(
            OperationContext context,
            NodeHandle? handle,
            Variant value,
            CancellationToken cancellationToken)
        {
            if (!value.TryGetStructure(out ArrayOf<RolePermissionType> reported))
            {
                return (ServiceResult.Good, value);
            }
            (ServiceResult error, _, _, NodeMetadata? limited) = await GetLimitedMetadataAsync(
                context, handle, cancellationToken).ConfigureAwait(false);
            return limited == null
                ? (error, Variant.Null)
                : (
                    ServiceResult.Good,
                    Variant.FromStructure(
                        NodeManagerRequestValidation.LimitUserRolePermissions(
                            Server, context.UserIdentity, limited, reported)));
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
                : await GetOwnMetadataAsync(context, objectHandle, cancellationToken).ConfigureAwait(false);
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
        public virtual async ValueTask CreateMonitoredItemsAsync(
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
                MonitoredItemCreateRequest request = operation.Request;
                (ServiceResult error, NodeMetadata? metadata) = await GetMonitoredNodeAsync(
                    context, operation.Handle, request.ItemToMonitor.AttributeId, cancellationToken)
                    .ConfigureAwait(false);
                AsyncCustomNodeManager.ValidateMonitoringFilterResult? filter = null;
                if (metadata != null && !request.RequestedParameters.Filter.IsNull)
                {
                    filter = await ValidateFilterAsync(
                        context,
                        operation.Handle!,
                        metadata,
                        request.ItemToMonitor.AttributeId,
                        request.RequestedParameters.Filter,
                        isRouted: true,
                        cancellationToken).ConfigureAwait(false);
                    error = filter.StatusCode;
                }
                if (ServiceResult.IsBad(error))
                {
                    operation.SetError(error);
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
        /// The metadata of a node to monitor, or the error that refuses the item.
        /// </summary>
        protected async ValueTask<(ServiceResult Error, NodeMetadata? Metadata)> GetMonitoredNodeAsync(
            OperationContext? context,
            NodeHandle? handle,
            uint attributeId,
            CancellationToken cancellationToken)
        {
            (ServiceResult error, NodeMetadata? metadata) = await GetProviderMetadataAsync(
                context, handle, cancellationToken).ConfigureAwait(false);
            return metadata == null || Attributes.IsValid(metadata.NodeClass, attributeId)
                ? (error, metadata)
                : (StatusCodes.BadAttributeIdInvalid, null);
        }

        /// <summary>
        /// The MinimumSamplingInterval of the nodes whose Value is monitored, or
        /// <see cref="MinimumSamplingIntervals.Indeterminate"/> for another attribute and when the
        /// provider does not tell it. It limits the item whether or not the user may read it.
        /// </summary>
        protected async ValueTask<double[]> GetMinimumSamplingIntervalsAsync(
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
        protected double ReviseSamplingInterval(double samplingInterval, double publishingInterval, double minimumInterval)
        {
            return SubscriptionManager.CalculateRevisedSamplingInterval(
                samplingInterval, publishingInterval, minimumInterval, m_minSamplingInterval);
        }

        /// <summary>
        /// Validates the filter of a monitored item and determines the one the item applies. A
        /// deadband in percent refers to the EURange property of the node. An aggregate is refused:
        /// nothing calculates it from the values of a provider.
        /// </summary>
        /// <param name="context">The context of the subscriber.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="metadata">The metadata of the node.</param>
        /// <param name="attributeId">The monitored attribute.</param>
        /// <param name="filter">The filter the client requested.</param>
        /// <param name="isRouted">
        /// Whether a Read of the user finds the EURange. The server does not route requests to this
        /// node manager while it takes items over from the one it replaces, and a restored item has
        /// no session yet that could read; the EURange of the provider itself is used then, or the one
        /// that replaces it, and the types of the provider itself.
        /// </param>
        /// <param name="cancellationToken">Cancels the request.</param>
        protected async ValueTask<AsyncCustomNodeManager.ValidateMonitoringFilterResult> ValidateFilterAsync(
            OperationContext context,
            NodeHandle handle,
            NodeMetadata metadata,
            uint attributeId,
            ExtensionObject filter,
            bool isRouted,
            CancellationToken cancellationToken)
        {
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
                    DataType = metadata.DataType,
                    ValueRank = metadata.ValueRank
                };
                try
                {
                    if (deadband.DeadbandType != (uint)DeadbandType.None)
                    {
                        // a deadband needs a number, and the type tree cannot tell that of a raw provider's type.
                        variable.DataType = await ProviderTypeHierarchy
                            .FindKnownTypeAsync(
                                m_context.GetServer(),
                                context,
                                metadata.DataType,
                                isRouted ? null : this,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    if (deadband.DeadbandType == (uint)DeadbandType.Percent)
                    {
                        var range = QualifiedName.From(BrowseNames.EURange);
                        Variant? own = isRouted
                            ? null
                            : await ReadOwnPropertyAsync(context, handle, range, cancellationToken)
                                .ConfigureAwait(false);
                        variable.AddChild(new PropertyState(variable)
                        {
                            BrowseName = range,
                            Value = own ??
                                await ReadPropertyAsync(context, handle, range, cancellationToken)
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
                Server, GetSystemContext(context), variable, attributeId, filter);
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
            (ArrayOf<DataValue> values, _) = await Server.NodeManager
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
        /// The value of a property the provider has itself, as the subscriber may read it, or null
        /// when it has none. A node manager that replaces the property answers instead, as for a Read.
        /// The value is empty when the subscriber may not read it. A subscriber without a session has
        /// no channel the access restrictions could be checked for, so only the roles count until a
        /// session takes the subscription over.
        /// </summary>
        /// <exception cref="ServiceResultException">The references cannot be read.</exception>
        private async ValueTask<Variant?> ReadOwnPropertyAsync(
            OperationContext context,
            NodeHandle parent,
            QualifiedName browseName,
            CancellationToken cancellationToken)
        {
            ArrayOf<ProviderReference> references = await GetReferencesAsync(
                context, parent, cancellationToken).ConfigureAwait(false);
            var isProperty = new ReferenceFilter(
                this, context, BrowseDirection.Forward, ReferenceTypeIds.HasProperty, includeSubtypes: true);
            for (int ii = 0; ii < references.Count; ii++)
            {
                ProviderReference reference = ToLocal(references[ii]);
                if (reference.TargetId.IsAbsolute ||
                    !await isProperty.MatchesAsync(reference, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                var targetId = (NodeId)reference.TargetId;
                IAsyncNodeManager owner = this;
                NodeHandle? handle;
                NodeMetadata? metadata = null;
                NodeMetadata? permissions = null;
                try
                {
                    if (Server.NodeManager is IRequestRouting routing && routing.IsOverridden(context, targetId))
                    {
                        (handle, IAsyncNodeManager? replacement) = await routing
                            .GetManagerHandleAsync(context, targetId, cancellationToken)
                            .ConfigureAwait(false);
                        if (handle != null && replacement != null)
                        {
                            owner = replacement;
                            metadata = await owner
                                .GetNodeMetadataAsync(context, handle, BrowseResultMask.All, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                    else if ((handle = await ResolveOwnAsync(targetId, cancellationToken)
                        .ConfigureAwait(false)) != null)
                    {
                        metadata = await GetOwnMetadataAsync(context, handle, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    if (handle == null ||
                        metadata?.NodeClass != NodeClass.Variable ||
                        metadata.BrowseName != browseName)
                    {
                        continue;
                    }
                    if (!ReferenceEquals(owner, this))
                    {
                        // as for a Read: a node manager can tell the permissions only when it is asked for them.
                        permissions = await owner
                            .GetPermissionMetadataAsync(
                                context,
                                handle,
                                BrowseResultMask.NodeClass,
                                [],
                                permissionsOnly: true,
                                cancellationToken)
                            .ConfigureAwait(false) ?? metadata;
                    }
                }
                catch (ServiceResultException exception)
                {
                    // one property that fails does not hide the others, nor one of another node manager.
                    cancellationToken.ThrowIfCancellationRequested();
                    m_logger.ReferenceTargetResolutionFailed(exception, targetId);
                    continue;
                }
                bool checksRestrictions = context.Session != null;
                ServiceResult access = permissions == null
                    ? await ValidateOwnPermissionsAsync(
                        context, handle, PermissionType.Read, checksRestrictions, cancellationToken)
                        .ConfigureAwait(false)
                    : await ValidatePermissionsAsync(
                        context, permissions, PermissionType.Read, checksRestrictions, cancellationToken)
                        .ConfigureAwait(false);
                if (ServiceResult.IsBad(access))
                {
                    return Variant.Null;
                }
                var values = new DataValue[1];
                var errors = new ServiceResult[1];
                var batch = new OperationBatch<ReadValueId, DataValue>(
                    new[] { new ReadValueId { NodeId = handle.NodeId, AttributeId = Attributes.Value } },
                    [handle],
                    null,
                    values,
                    errors);
                await owner.ReadAsync(context, 0, new[] { new ReadOperation(batch, 0) }, cancellationToken)
                    .ConfigureAwait(false);
                // a provider can return the last value it had together with a bad status.
                return ServiceResult.IsBad(errors[0]) || StatusCode.IsBad(values[0].StatusCode)
                    ? Variant.Null
                    : values[0].WrappedValue;
            }
            return null;
        }

        /// <summary>
        /// Checks the role permissions and the access restrictions the provider currently tells for a node,
        /// for the user and for the node itself, and the defaults of its namespace. The node may not be
        /// published yet, so the server cannot look them up.
        /// </summary>
        /// <param name="context">The context of the user.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="permission">The permission the access needs.</param>
        /// <param name="checksRestrictions">Whether the access restrictions count too.</param>
        /// <param name="cancellationToken">Cancels the check.</param>
        protected async ValueTask<ServiceResult> ValidateOwnPermissionsAsync(
            OperationContext context,
            NodeHandle handle,
            PermissionType permission,
            bool checksRestrictions,
            CancellationToken cancellationToken)
        {
            (ServiceResult error, _, _, NodeMetadata? limited) = await GetLimitedMetadataAsync(
                context, handle, cancellationToken).ConfigureAwait(false);
            return limited == null ? error : ValidatePermissions(context, limited, permission, checksRestrictions);
        }

        /// <summary>
        /// Checks the role permissions and the access restrictions in the metadata another node manager
        /// has for a node, and in the defaults of its namespace.
        /// </summary>
        /// <param name="context">The context of the user.</param>
        /// <param name="metadata">The metadata of the node.</param>
        /// <param name="permission">The permission the access needs.</param>
        /// <param name="checksRestrictions">Whether the access restrictions count too.</param>
        /// <param name="cancellationToken">Cancels the check.</param>
        private async ValueTask<ServiceResult> ValidatePermissionsAsync(
            OperationContext context,
            NodeMetadata metadata,
            PermissionType permission,
            bool checksRestrictions,
            CancellationToken cancellationToken)
        {
            try
            {
                metadata = metadata.WithNamespaceDefaults(await ReadNamespaceDefaultsAsync(
                    context, metadata.NodeId, cancellationToken).ConfigureAwait(false));
            }
            catch (ServiceResultException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new ServiceResult(exception);
            }
            return ValidatePermissions(context, metadata, permission, checksRestrictions);
        }

        private ServiceResult ValidatePermissions(
            OperationContext context,
            NodeMetadata metadata,
            PermissionType permission,
            bool checksRestrictions = true)
        {
            ServiceResult result = NodeManagerRequestValidation.ValidateRolePermissions(
                Server, context, metadata, permission);
            return ServiceResult.IsBad(result) || !checksRestrictions
                ? result
                : NodeManagerRequestValidation.ValidateAccessRestrictions(context, metadata, permission);
        }

        /// <summary>
        /// What the subscriber may currently see of the attribute a monitored item reports, as a
        /// Read of the subscriber would. An attribute whose value depends on the user is read: the
        /// provider reports it without knowing who the subscriber is by now.
        /// </summary>
        protected async ValueTask<DeliveryAccess> CheckDeliveryAsync(
            OperationContext context,
            NodeHandle handle,
            ReadValueId itemToMonitor,
            CancellationToken cancellationToken)
        {
            uint attributeId = itemToMonitor.AttributeId;
            PermissionType permission = MonitoredReadAuthorization.PermissionFor(attributeId);
            ServiceResult result = await ValidateRolePermissionsAsync(
                context, handle.NodeId, permission, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(result))
            {
                return new DeliveryAccess(result);
            }
            if (!MonitoredReadAuthorization.DependsOnUser(attributeId))
            {
                return new DeliveryAccess(await ValidateReadAccessAsync(
                    context, handle, attributeId, cancellationToken).ConfigureAwait(false));
            }

            var values = new DataValue[1];
            // the result of an operation the provider leaves alone, as for a Read of a client.
            ServiceResult[] errors = [new ServiceResult(StatusCodes.BadNodeIdUnknown)];
            var batch = new OperationBatch<ReadValueId, DataValue>([itemToMonitor], [handle], null, values, errors);
            await ReadAsync(context, 0, new[] { new ReadOperation(batch, 0) }, cancellationToken).ConfigureAwait(false);
            DataValue value = values[0];
            if (!ServiceResult.IsBad(errors[0]))
            {
                value = await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                    this, context, handle.NodeId, attributeId, value, cancellationToken).ConfigureAwait(false);
            }

            // the provider can change the access to the node while it reads the attribute.
            (result, _, _) = await GetPermittedMetadataAsync(
                context, handle, attributeId, permission, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(result))
            {
                return new DeliveryAccess(result);
            }
            if (ServiceResult.IsBad(errors[0]))
            {
                return new DeliveryAccess(errors[0]);
            }
            if (StatusCode.IsBad(value.StatusCode))
            {
                return new DeliveryAccess(value.StatusCode);
            }
            // a provider can tell that a value is uncertain with the result of the operation.
            return new DeliveryAccess(
                result, StatusCode.IsGood(errors[0].StatusCode) ? value : value.WithStatus(errors[0].StatusCode));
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
        /// <param name="attributeId">The attribute.</param>
        /// <param name="permission">The permission the access needs.</param>
        /// <param name="cancellationToken">Cancels the check.</param>
        /// <returns>The metadata, or the error when it is missing or does not allow the access.</returns>
        private async ValueTask<(ServiceResult Error, NodeMetadata? Node, NodeMetadata? User)> GetPermittedMetadataAsync(
            OperationContext context,
            NodeHandle handle,
            uint attributeId,
            PermissionType permission,
            CancellationToken cancellationToken)
        {
            (ServiceResult result, NodeMetadata? node, NodeMetadata? user, NodeMetadata? limited) =
                await GetLimitedMetadataAsync(context, handle, cancellationToken).ConfigureAwait(false);
            if (node == null || limited == null)
            {
                return (result, null, null);
            }
            if (!Attributes.IsValid(node.NodeClass, attributeId))
            {
                return (StatusCodes.BadAttributeIdInvalid, null, null);
            }
            result = ValidatePermissions(context, limited, permission);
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
            NodeHandle? handle,
            CancellationToken cancellationToken)
        {
            if (handle == null)
            {
                return (StatusCodes.BadNodeIdUnknown, null, null, null);
            }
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
                // every node has a NodeId.
                (ServiceResult error, NodeMetadata? node, NodeMetadata? user) = await GetAccessMetadataAsync(
                    context, handle, Attributes.NodeId, cancellationToken).ConfigureAwait(false);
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
                            ? NodeManagerRequestValidation.GetNamespaceDefaultRolePermissions(Server)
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
        public virtual async ValueTask ModifyMonitoredItemsAsync(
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
                (ServiceResult error, AsyncCustomNodeManager.ValidateMonitoringFilterResult? filter) =
                    operation.MonitoredItem is DataChangeMonitoredItem { ChecksDeliveries: true } item
                        ? await ValidateModificationAsync(
                            context, item, operation.Request.RequestedParameters.Filter, cancellationToken)
                            .ConfigureAwait(false)
                        : (new ServiceResult(StatusCodes.BadMonitoredItemIdInvalid), null);
                if (ServiceResult.IsBad(error))
                {
                    operation.SetError(error);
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
        /// <returns>The error, and the filter, which is null when the client requests none.</returns>
        private async ValueTask<(ServiceResult Error, AsyncCustomNodeManager.ValidateMonitoringFilterResult? Filter)>
            ValidateModificationAsync(
                OperationContext context,
                DataChangeMonitoredItem item,
                ExtensionObject filter,
                CancellationToken cancellationToken)
        {
            if (filter.IsNull)
            {
                return (ServiceResult.Good, null);
            }
            (ServiceResult error, NodeMetadata? metadata) = await GetMonitoredNodeAsync(
                context, item.ManagerHandle, item.AttributeId, cancellationToken).ConfigureAwait(false);
            if (metadata == null)
            {
                return (error, null);
            }
            AsyncCustomNodeManager.ValidateMonitoringFilterResult result = await ValidateFilterAsync(
                context, item.ManagerHandle!, metadata, item.AttributeId, filter, isRouted: true, cancellationToken)
                .ConfigureAwait(false);
            return (result.StatusCode, result);
        }

        /// <inheritdoc/>
        public virtual ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            return m_provider is IMonitoringNodeProvider monitoring
                ? monitoring.DeleteMonitoredItemsAsync(context, operations, cancellationToken)
                : default;
        }

        /// <inheritdoc/>
        public virtual ValueTask SetMonitoringModeAsync(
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
        public virtual ValueTask TransferMonitoredItemsAsync(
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
        public virtual ValueTask RestoreMonitoredItemsAsync(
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
                cancellationToken.ThrowIfCancellationRequested();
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
        /// providers add, also when that is the provider that is about to replace it.
        /// </summary>
        /// <param name="owner">The node manager of the node.</param>
        /// <param name="nodeId">The node that would get the reference.</param>
        /// <exception cref="ServiceResultException">The provider does not keep it.</exception>
        internal static void EnsureKeepsExternalReferences(IAsyncNodeManager? owner, NodeId nodeId)
        {
            if (owner is NodeProviderNodeManager host &&
                (host.m_provider is not IExternalReferenceTarget ||
                    host.GetReplacements().Any(
                        replacement => replacement.m_provider is not IExternalReferenceTarget)))
            {
                throw CreateNotKept(nodeId);
            }
        }

        private static ServiceResultException CreateNotKept(NodeId nodeId)
        {
            return ServiceResultException.Create(
                StatusCodes.BadNotSupported,
                "The provider of node {0} does not keep references other node managers add.",
                nodeId);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The server passes the references of all node managers at startup and after a reload, so
        /// the provider gets only those on its own nodes. One that the provider cannot keep must not
        /// fail those, so it is logged only. The dispatcher refuses a reference that is added to a
        /// single node. A reference that the provider keeps and its replacement would lose is refused
        /// here: the replacement can have been prepared after the dispatcher checked.
        /// </remarks>
        /// <exception cref="ServiceResultException">The replacement does not keep a reference.</exception>
        public ValueTask AddReferencesAsync(
            ExternalReferences references,
            CancellationToken cancellationToken = default)
        {
            references = NameTargetsLocally(references);
            return ChangeReferencesAsync(isAddition: true, AddAsync, cancellationToken);

            async ValueTask AddAsync(NodeProviderNodeManager host, List<ReferenceChange>? changes)
            {
                ExternalReferences added = references;
                if (ReferenceEquals(host, this))
                {
                    if (m_isStopped)
                    {
                        // the cleanup after the stop removes the other half, unless a replacement keeps it.
                        List<ExternalReference> own = GetOwnReferences(references);
                        // nothing is taken back at the provider, which must not be called any more.
                        changes?.AddRange(own.Select(reference => new ReferenceChange(
                            this, reference, Existed: true, m_addedReferences.Contains(reference))));
                        m_addedReferences.UnionWith(own);
                        return;
                    }
                }
                else
                {
                    (added, _) = await SplitAsync(host, GetOwnReferences(references), cancellationToken)
                        .ConfigureAwait(false);
                    if (m_provider is IExternalReferenceTarget &&
                        host.m_provider is not IExternalReferenceTarget &&
                        added.Declared.Any())
                    {
                        throw CreateNotKept(added.Sources.First());
                    }
                }
                await host.AddOwnReferencesAsync(added, changes, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Changes references at this provider, which serves, and then at its replacements. When one
        /// of them fails, the change is taken back at all of them: a request that failed must not take
        /// effect with the replacement either. A replacement that is stopped is left out: a host stops
        /// with its gate held.
        /// </summary>
        /// <param name="isAddition">Whether the references are added.</param>
        /// <param name="change">
        /// Changes the references of one host, and records in the list what would have to be taken back.
        /// This host can be stopped; its provider must not be called then.
        /// </param>
        /// <param name="cancellationToken">Cancels the change.</param>
        private async ValueTask ChangeReferencesAsync(
            bool isAddition,
            Func<NodeProviderNodeManager, List<ReferenceChange>?, ValueTask> change,
            CancellationToken cancellationToken)
        {
            // every host follows the one it replaces, so two changes take the gates in the same order.
            var hosts = new List<NodeProviderNodeManager> { this };
            int entered = 0;
            List<ReferenceChange>? changes = null;
            try
            {
                for (int ii = 0; ii < hosts.Count; ii++)
                {
                    NodeProviderNodeManager host = hosts[ii];
                    await host.m_referenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    entered++;
                    if (ii == 0 && (!isAddition || GetReplacements().Count > 0))
                    {
                        changes = [];
                    }
                    if (ii == 0 || !host.m_isStopped)
                    {
                        await change(host, changes).ConfigureAwait(false);
                    }
                    foreach (NodeProviderNodeManager replacement in host.GetReplacements())
                    {
                        if (!hosts.Contains(replacement))
                        {
                            hosts.Add(replacement);
                        }
                    }
                }
            }
            catch (Exception) when (changes is { Count: > 0 })
            {
                await UndoAsync(isAddition, changes).ConfigureAwait(false);
                throw;
            }
            finally
            {
                while (entered > 0)
                {
                    hosts[--entered].m_referenceGate.Release();
                }
            }
        }

        /// <summary>
        /// Takes back the changes of a request that failed. The caller holds the gates of the hosts.
        /// </summary>
        private async ValueTask UndoAsync(bool isAddition, List<ReferenceChange> changes)
        {
            for (int ii = changes.Count - 1; ii >= 0; ii--)
            {
                (NodeProviderNodeManager host, ExternalReference reference, bool existed, bool isRecorded) =
                    changes[ii];
                try
                {
                    if (isAddition && !existed)
                    {
                        await ((IExternalReferenceTarget)host.m_provider).RemoveReferenceAsync(
                            reference.SourceId,
                            reference.ReferenceTypeId,
                            reference.IsInverse,
                            reference.TargetId,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    else if (!isAddition && existed)
                    {
                        var removed = new ExternalReferences();
                        removed.Add(
                            reference.SourceId, reference.ReferenceTypeId, reference.IsInverse, reference.TargetId);
                        await ((IExternalReferenceTarget)host.m_provider).AddReferencesAsync(
                            removed, CancellationToken.None).ConfigureAwait(false);
                    }
                    if (isRecorded)
                    {
                        host.m_addedReferences.Add(reference);
                    }
                    else
                    {
                        host.m_addedReferences.Remove(reference);
                    }
                }
                catch (Exception exception)
                {
                    // the others are taken back nevertheless; the caller gets the failure of the request.
                    m_logger.ReferenceChangeNotTakenBack(exception, reference.SourceId);
                }
            }
        }

        /// <summary>
        /// Adds references to the nodes of this provider only.
        /// </summary>
        private async ValueTask AddOwnReferencesAsync(
            ExternalReferences references,
            List<ReferenceChange>? changes,
            CancellationToken cancellationToken)
        {
            var target = m_provider as IExternalReferenceTarget;
            var kept = new ExternalReferences(references.Publisher);
            var keptSources = new HashSet<NodeId>();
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
                keptSources.Add(sourceId);
                foreach (IReference reference in references.GetReferences(sourceId))
                {
                    kept.Add(sourceId, reference);
                }
            }
            if (target == null)
            {
                return;
            }
            // those on nodes the provider does not have are remembered: a replacement can have the node.
            List<ExternalReference> own = GetOwnReferences(references);
            if (changes != null)
            {
                // recorded first: a provider can fail after it has added some of them.
                var additions = new List<ReferenceChange>(own.Count);
                foreach (IGrouping<NodeId, ExternalReference> source in own.GroupBy(
                    reference => reference.SourceId))
                {
                    // nothing is taken back at the provider for a node it does not have.
                    HashSet<ExternalReference>? existing = keptSources.Contains(source.Key)
                        ? await FindReferencesAsync(source.Key, cancellationToken).ConfigureAwait(false)
                        : null;
                    foreach (ExternalReference reference in source)
                    {
                        additions.Add(new ReferenceChange(
                            this,
                            reference,
                            existing == null || existing.Contains(reference),
                            m_addedReferences.Contains(reference)));
                    }
                }
                changes.AddRange(additions);
            }
            if (keptSources.Count > 0)
            {
                await target.AddReferencesAsync(kept, cancellationToken).ConfigureAwait(false);
            }
            m_addedReferences.UnionWith(own);
        }

        /// <summary>
        /// Removes a reference from a node of this provider only. One that is already gone is no
        /// error: a cleanup may run twice.
        /// </summary>
        private async ValueTask RemoveOwnReferenceAsync(
            ExternalReference reference,
            List<ReferenceChange> changes,
            CancellationToken cancellationToken)
        {
            bool isRecorded = m_addedReferences.Contains(reference);
            // the provider can have dropped a recorded one since then, so it has to tell.
            HashSet<ExternalReference> references = await FindReferencesAsync(
                reference.SourceId, cancellationToken).ConfigureAwait(false);
            bool existed = references.Contains(reference);
            // recorded first: a provider can fail after it has removed the reference.
            int index = changes.Count;
            changes.Add(new ReferenceChange(this, reference, existed, isRecorded));
            existed = await ((IExternalReferenceTarget)m_provider)
                .RemoveReferenceAsync(
                    reference.SourceId,
                    reference.ReferenceTypeId,
                    reference.IsInverse,
                    reference.TargetId,
                    cancellationToken)
                .ConfigureAwait(false);
            changes[index] = changes[index] with { Existed = existed };
            m_addedReferences.Remove(reference);
        }

        /// <summary>
        /// The references the provider has on a node, or none when it does not have the node.
        /// </summary>
        /// <exception cref="ServiceResultException">The provider cannot tell.</exception>
        private async ValueTask<HashSet<ExternalReference>> FindReferencesAsync(
            NodeId sourceId,
            CancellationToken cancellationToken)
        {
            var found = new HashSet<ExternalReference>();
            NodeHandle? handle = await GetManagerHandleAsync(sourceId, cancellationToken).ConfigureAwait(false);
            (ServiceResult error, NodeMetadata? metadata) = await GetProviderMetadataAsync(
                null, handle, cancellationToken).ConfigureAwait(false);
            if (metadata == null && error.StatusCode != StatusCodes.BadNodeIdUnknown)
            {
                throw new ServiceResultException(error);
            }
            if (metadata != null)
            {
                ArrayOf<ProviderReference> references = await m_provider
                    .GetReferencesAsync(null, handle!, cancellationToken)
                    .ConfigureAwait(false);
                for (int ii = 0; ii < references.Count; ii++)
                {
                    ProviderReference reference = ToLocal(references[ii]);
                    found.Add(new ExternalReference(
                        sourceId, reference.ReferenceTypeId, reference.IsInverse, reference.TargetId));
                }
            }
            return found;
        }

        /// <summary>
        /// Names the targets on this server with their namespace index, so the removal finds a
        /// reference no matter how the request that added it named the target.
        /// </summary>
        private ExternalReferences NameTargetsLocally(ExternalReferences references)
        {
            if (!references.Declared.Any(reference => ToLocal(reference.TargetId) != reference.TargetId))
            {
                return references;
            }
            var local = new ExternalReferences(references.Publisher);
            foreach (ExternalReference reference in references.Declared)
            {
                local.Add(
                    reference.SourceId, reference.ReferenceTypeId, reference.IsInverse, ToLocal(reference.TargetId));
            }
            return local;
        }

        /// <summary>
        /// The references on nodes in the namespaces of the provider: at startup every node manager
        /// receives the references of all of them.
        /// </summary>
        private List<ExternalReference> GetOwnReferences(ExternalReferences references)
        {
            var namespaceIndexes = new HashSet<int>();
            foreach (string namespaceUri in m_provider.NamespaceUris)
            {
                namespaceIndexes.Add(Server.NamespaceUris.GetIndex(namespaceUri));
            }
            var own = new List<ExternalReference>();
            foreach (ExternalReference reference in references.Declared)
            {
                if (namespaceIndexes.Contains(reference.SourceId.NamespaceIndex))
                {
                    own.Add(reference);
                }
            }
            return own;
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
            if (sourceHandle == null || m_provider is not IExternalReferenceTarget)
            {
                return StatusCodes.BadNotSupported;
            }
            targetId = ToLocal(targetId);
            await ChangeReferencesAsync(isAddition: false, RemoveAsync, cancellationToken).ConfigureAwait(false);
            return ServiceResult.Good;

            async ValueTask RemoveAsync(NodeProviderNodeManager host, List<ReferenceChange>? changes)
            {
                if (host.m_isStopped || host.m_provider is not IExternalReferenceTarget)
                {
                    return;
                }
                await host.RemoveOwnReferenceAsync(
                    new ExternalReference(sourceHandle.NodeId, referenceTypeId, isInverse, targetId),
                    changes!,
                    cancellationToken).ConfigureAwait(false);
                if (deleteBidirectional &&
                    !targetId.IsAbsolute &&
                    await host.m_provider.ResolveAsync((NodeId)targetId, cancellationToken)
                        .ConfigureAwait(false) != null)
                {
                    // the other direction, when the target is a node of the same provider too.
                    await host.RemoveOwnReferenceAsync(
                        new ExternalReference((NodeId)targetId, referenceTypeId, !isInverse, sourceHandle.NodeId),
                        changes!,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The replacement declares its own references when it starts. The references other node
        /// managers added to the nodes of the provider are handed over here; those on nodes the
        /// replacement does not have are reported, so the other side is removed too. The provider
        /// serves until the replacement is published, and requests that started before finish with
        /// it, so from here on every change of a reference reaches both.
        /// </remarks>
        /// <exception cref="NotSupportedException">
        /// The replacement is no raw provider, or cannot take over the references.
        /// </exception>
        public async ValueTask<ArrayOf<LocalReference>> PrepareReloadAsync(
            IAsyncNodeManager replacement,
            CancellationToken ct = default)
        {
            if (replacement is not NodeProviderNodeManager next)
            {
                throw new NotSupportedException("A raw provider can only be reloaded with another raw provider.");
            }
            await m_referenceGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                (ExternalReferences kept, List<ExternalReference> missing) = await SplitAsync(
                    next, m_addedReferences, ct).ConfigureAwait(false);
                var dropped = new List<LocalReference>();
                foreach (IGrouping<NodeId, ExternalReference> source in missing.GroupBy(
                    reference => reference.SourceId))
                {
                    (ServiceResult error, NodeMetadata? metadata) = await FindNodeAsync(source.Key, ct)
                        .ConfigureAwait(false);
                    if (metadata != null || error.StatusCode != StatusCodes.BadNodeIdUnknown)
                    {
                        // otherwise another node manager with the same namespace owns the node.
                        dropped.AddRange(GetCounterparts(source));
                    }
                }
                if (next.m_provider is not IExternalReferenceTarget && kept.Declared.Any())
                {
                    throw new NotSupportedException(
                        "The raw provider has references of other node managers, so its replacement has to implement " +
                        "IExternalReferenceTarget.");
                }
                await next.AddReferencesAsync(kept, ct).ConfigureAwait(false);
                lock (m_replacementsLock)
                {
                    next.m_replaced = new WeakReference<NodeProviderNodeManager>(this);
                    m_replacements.Add(next);
                }
                return dropped.ToArrayOf();
            }
            finally
            {
                m_referenceGate.Release();
            }
        }

        /// <summary>
        /// Finds out which of the nodes other node managers declared references on belong to yet
        /// another node manager with the same namespace. Those references stay when this provider goes.
        /// The provider can only tell before it stops. The nodes that a cancellation leaves out stay
        /// unknown, and <see cref="GetRemovedExternalReferencesAsync"/> looks for their owner. The caller
        /// holds the gate.
        /// </summary>
        private async ValueTask FindSourceOwnersAsync(CancellationToken cancellationToken)
        {
            foreach (IGrouping<NodeId, ExternalReference> source in m_addedReferences.GroupBy(
                reference => reference.SourceId))
            {
                bool isForeign = false;
                try
                {
                    (ServiceResult error, NodeMetadata? metadata) = await FindNodeAsync(
                        source.Key, cancellationToken).ConfigureAwait(false);
                    isForeign = metadata == null && error.StatusCode == StatusCodes.BadNodeIdUnknown;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // a provider that cannot tell must be stopped nevertheless.
                    m_logger.ReferenceTargetResolutionFailed(exception, source.Key);
                }
                m_foreignSources[source.Key] = isForeign;
            }
        }

        /// <summary>
        /// Whether another node manager serves a node, for one this provider was not asked about before
        /// it stopped.
        /// </summary>
        private async ValueTask<bool> IsServedByAnotherAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            (NodeHandle? handle, IAsyncNodeManager? owner) = await Server.NodeManager
                .GetManagerHandleAsync(nodeId, cancellationToken).ConfigureAwait(false);
            if (handle == null || owner == null || ReferenceEquals(owner, this))
            {
                return false;
            }
            using var context = OperationContext.CreateServerInitiated();
            return await owner
                .GetNodeMetadataAsync(context, handle, BrowseResultMask.None, cancellationToken)
                .ConfigureAwait(false) != null;
        }

        /// <summary>
        /// The references other node managers still hold to nodes that are gone with the provider,
        /// for the cleanup after it stopped. A replacement has taken over the others.
        /// </summary>
        internal async ValueTask<List<LocalReference>> GetRemovedExternalReferencesAsync(
            CancellationToken cancellationToken)
        {
            await m_referenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!m_isStopped)
                {
                    // the provider can still tell.
                    await FindSourceOwnersAsync(cancellationToken).ConfigureAwait(false);
                }
                foreach (NodeId sourceId in m_addedReferences.Select(reference => reference.SourceId).Distinct())
                {
                    if (!m_foreignSources.ContainsKey(sourceId))
                    {
                        m_foreignSources.Add(
                            sourceId,
                            await IsServedByAnotherAsync(sourceId, cancellationToken).ConfigureAwait(false));
                    }
                }
                var removed = new HashSet<ExternalReference>(m_addedReferences);
                removed.RemoveWhere(reference => m_foreignSources[reference.SourceId]);
                foreach (NodeProviderNodeManager replacement in GetReplacements())
                {
                    await replacement.m_referenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        removed.ExceptWith(replacement.m_addedReferences);
                    }
                    finally
                    {
                        replacement.m_referenceGate.Release();
                    }
                }
                return GetCounterparts(removed);
            }
            finally
            {
                m_referenceGate.Release();
            }
        }

        /// <summary>
        /// The other halves of references, as the node managers of the targets hold them. A node of
        /// another server has none here.
        /// </summary>
        private static List<LocalReference> GetCounterparts(IEnumerable<ExternalReference> references)
        {
            var counterparts = new List<LocalReference>();
            foreach (ExternalReference reference in references)
            {
                if (!reference.TargetId.IsAbsolute)
                {
                    counterparts.Add(new LocalReference(
                        (NodeId)reference.TargetId,
                        reference.ReferenceTypeId,
                        !reference.IsInverse,
                        reference.SourceId));
                }
            }
            return counterparts;
        }

        /// <summary>
        /// Splits references into those on nodes a replacement has and those on nodes it does not have.
        /// </summary>
        /// <exception cref="ServiceResultException">The replacement cannot tell whether it has a node.</exception>
        private static async ValueTask<(ExternalReferences Kept, List<ExternalReference> Missing)> SplitAsync(
            NodeProviderNodeManager replacement,
            IEnumerable<ExternalReference> references,
            CancellationToken cancellationToken)
        {
            var kept = new ExternalReferences();
            var missing = new List<ExternalReference>();
            foreach (IGrouping<NodeId, ExternalReference> source in references.GroupBy(
                reference => reference.SourceId))
            {
                (ServiceResult error, NodeMetadata? metadata) = await replacement
                    .FindNodeAsync(source.Key, cancellationToken).ConfigureAwait(false);
                if (metadata == null && error.StatusCode != StatusCodes.BadNodeIdUnknown)
                {
                    throw new ServiceResultException(error);
                }
                foreach (ExternalReference reference in source)
                {
                    if (metadata == null)
                    {
                        missing.Add(reference);
                    }
                    else
                    {
                        kept.Add(source.Key, reference.ReferenceTypeId, reference.IsInverse, reference.TargetId);
                    }
                }
            }
            return (kept, missing);
        }

        /// <summary>
        /// The node managers a reload prepared to replace this one. Those it gave up are forgotten,
        /// and one that was itself replaced since then stands for its own replacements.
        /// </summary>
        private List<NodeProviderNodeManager> GetReplacements()
        {
            lock (m_replacementsLock)
            {
                for (int ii = m_replacements.Count - 1; ii >= 0; ii--)
                {
                    NodeProviderNodeManager replacement = m_replacements[ii];
                    if (!replacement.m_isStopped)
                    {
                        continue;
                    }
                    m_replacements.RemoveAt(ii);
                    foreach (NodeProviderNodeManager next in replacement.GetReplacements())
                    {
                        next.m_replaced = new WeakReference<NodeProviderNodeManager>(this);
                        m_replacements.Add(next);
                    }
                }
                return [.. m_replacements];
            }
        }

        /// <summary>
        /// Ends the service of this node manager. The one it was prepared to replace, which goes on
        /// serving when the reload was given up, does not keep it and its provider. A caller that goes
        /// on to stop the provider holds the gate of the references, so no change reaches it then.
        /// </summary>
        protected void EndService()
        {
            m_isStopped = true;
            if (m_replaced is { } link && link.TryGetTarget(out NodeProviderNodeManager? replaced))
            {
                _ = replaced.GetReplacements();
            }
        }

        /// <summary>
        /// The metadata of a node of the provider. The form of an id can be enough for a handle, so
        /// only the metadata tells that the node exists.
        /// </summary>
        private async ValueTask<(ServiceResult Error, NodeMetadata? Metadata)> FindNodeAsync(
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            NodeHandle? handle = await GetManagerHandleAsync(nodeId, cancellationToken).ConfigureAwait(false);
            return await GetProviderMetadataAsync(null, handle, cancellationToken).ConfigureAwait(false);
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
        protected async ValueTask<ServiceResult> ValidateAccessAsync(
            OperationContext context,
            NodeHandle? handle,
            uint attributeId,
            byte access,
            byte writeDetails,
            CancellationToken cancellationToken)
        {
            (ServiceResult result, NodeMetadata? node, NodeMetadata? user) = await GetAccessMetadataAsync(
                context, handle, attributeId, cancellationToken).ConfigureAwait(false);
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
        /// Whether the user may still read the Value the provider has just read. The caller checked the
        /// permissions before, but the provider can change the access while it is asked for the
        /// AccessLevel, so its last answer decides about both. For any other attribute the permissions
        /// alone count.
        /// </summary>
        internal async ValueTask<ServiceResult> ValidateReadAccessAsync(
            OperationContext context,
            NodeHandle? handle,
            uint attributeId,
            CancellationToken cancellationToken)
        {
            if (attributeId != Attributes.Value)
            {
                return ServiceResult.Good;
            }
            if (handle == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }
            (ServiceResult result, NodeMetadata? node, NodeMetadata? user) = await GetPermittedMetadataAsync(
                context,
                handle,
                attributeId,
                MonitoredReadAuthorization.PermissionFor(attributeId),
                cancellationToken).ConfigureAwait(false);
            return node == null || user == null
                ? result
                : ValidateAccess(node, user, attributeId, AccessLevels.CurrentRead);
        }

        /// <summary>
        /// What the provider currently tells about a node: what the node allows, and what the user of the
        /// context may do.
        /// </summary>
        /// <remarks>
        /// The node can stop allowing something while the provider finds out about the user. So the provider
        /// is asked about the node last: its answer is never older than the one for the user.
        /// </remarks>
        /// <returns>
        /// The metadata, or the error when one of them is missing or when the node has no such attribute.
        /// </returns>
        private async ValueTask<(ServiceResult Error, NodeMetadata? Node, NodeMetadata? User)> GetAccessMetadataAsync(
            OperationContext? context,
            NodeHandle? handle,
            uint attributeId,
            CancellationToken cancellationToken)
        {
            (ServiceResult userError, NodeMetadata? user) = await GetProviderMetadataAsync(
                context, handle, cancellationToken).ConfigureAwait(false);
            (ServiceResult error, NodeMetadata? node) = context == null
                ? (userError, user)
                : await GetProviderMetadataAsync(null, handle, cancellationToken).ConfigureAwait(false);
            if (node == null)
            {
                return (error, null, null);
            }
            return Attributes.IsValid(node.NodeClass, attributeId)
                ? (userError, node, user)
                : (StatusCodes.BadAttributeIdInvalid, null, null);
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
            if (metadata.NodeClass == NodeClass.Variable)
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
            ServerSystemContext systemContext = GetSystemContext(context);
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
        /// The system context of an operation, or of the server without one.
        /// </summary>
        protected ServerSystemContext GetSystemContext(OperationContext? context)
        {
            ServerSystemContext template = m_context.DefaultSystemContext;
            return context == null ? template : context.Execution.GetSystemContext(context, template);
        }

        /// <summary>
        /// The metadata the provider has for a node, or the error of an operation on the node.
        /// </summary>
        protected async ValueTask<(ServiceResult Error, NodeMetadata? Metadata)> GetProviderMetadataAsync(
            OperationContext? context,
            NodeHandle? handle,
            CancellationToken cancellationToken)
        {
            if (handle == null)
            {
                return (StatusCodes.BadNodeIdUnknown, null);
            }
            try
            {
                NodeMetadata? metadata = await GetOwnMetadataAsync(context, handle, cancellationToken)
                    .ConfigureAwait(false);
                return (metadata == null ? StatusCodes.BadNodeIdUnknown : ServiceResult.Good, metadata);
            }
            catch (ServiceResultException exception)
            {
                // the error of a request that was given up says nothing about the node.
                cancellationToken.ThrowIfCancellationRequested();
                return (new ServiceResult(exception), null);
            }
        }

        /// <summary>
        /// The value of an attribute that the metadata of a node holds.
        /// </summary>
        /// <param name="metadata">The metadata to read.</param>
        /// <param name="node">What the node allows, which limits the attributes of the user.</param>
        /// <param name="attributeId">The attribute.</param>
        /// <param name="value">The value of the attribute.</param>
        /// <returns>Whether the node has the attribute and its metadata sets it.</returns>
        private static bool TryGetAttribute(
            NodeMetadata metadata,
            NodeMetadata node,
            uint attributeId,
            out Variant value)
        {
            value = default;
            if (!Attributes.IsValid(metadata.NodeClass, attributeId))
            {
                return false;
            }
            switch (attributeId)
            {
                case Attributes.NodeId:
                    value = metadata.NodeId;
                    return true;
                case Attributes.NodeClass:
                    value = Variant.From(metadata.NodeClass);
                    return true;
                case Attributes.BrowseName:
                    value = metadata.BrowseName;
                    return true;
                case Attributes.DisplayName:
                    value = metadata.DisplayName;
                    return true;
                case Attributes.WriteMask:
                case Attributes.UserWriteMask:
                    value = (uint)(metadata.WriteMask & node.WriteMask);
                    return true;
                case Attributes.EventNotifier:
                    value = metadata.EventNotifier;
                    return true;
                case Attributes.DataType:
                    value = metadata.DataType;
                    return true;
                case Attributes.ValueRank:
                    value = metadata.ValueRank;
                    return true;
                case Attributes.ArrayDimensions:
                    value = metadata.ArrayDimensions;
                    return true;
                case Attributes.AccessLevel:
                case Attributes.UserAccessLevel:
                    value = (byte)(metadata.AccessLevel & node.AccessLevel);
                    return true;
                case Attributes.AccessLevelEx:
                    value = (uint)metadata.AccessLevel;
                    return true;
                case Attributes.Historizing:
                    // the host answers no history service for a raw provider.
                    value = false;
                    return true;
                case Attributes.Executable:
                case Attributes.UserExecutable:
                    value = metadata.Executable && node.Executable;
                    return true;
                case Attributes.RolePermissions when !metadata.RolePermissions.IsNull:
                    value = Variant.FromStructure(metadata.RolePermissions);
                    return true;
                case Attributes.UserRolePermissions when !metadata.UserRolePermissions.IsNull:
                    value = Variant.FromStructure(metadata.UserRolePermissions);
                    return true;
                case Attributes.AccessRestrictions when metadata.HasAccessRestrictions:
                    value = (ushort)metadata.AccessRestrictions;
                    return true;
                default:
                    return false;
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
                    .GetAccessMetadataAsync(context, method.OwnerHandle, Attributes.Executable, cancellationToken)
                    .ConfigureAwait(false);
                if (ServiceResult.IsBad(error) &&
                    error.StatusCode != StatusCodes.BadNodeIdUnknown &&
                    error.StatusCode != StatusCodes.BadAttributeIdInvalid)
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
                    (NodeHandle? handle, IAsyncNodeManager? owner, NodeState? node) = await Server.NodeManager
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
        /// The supertype of a type when the provider has the type, or else null.
        /// </summary>
        internal async ValueTask<NodeId?> FindOwnSuperTypeAsync(NodeId typeId, CancellationToken cancellationToken)
        {
            NodeHandle? handle = await ResolveOwnAsync(typeId, cancellationToken).ConfigureAwait(false);
            return handle == null
                ? null
                : await FindSuperTypeAsync(handle, cancellationToken).ConfigureAwait(false);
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
        /// <see cref="ToLocal(ProviderReference)"/>.
        /// </summary>
        private async ValueTask<ArrayOf<ProviderReference>> GetReferencesAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            NodeMetadata? metadata = await GetOwnMetadataAsync(context, handle, cancellationToken)
                .ConfigureAwait(false);
            if (metadata == null)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            }
            return await GetOwnReferencesAsync(context, handle, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Names a target of this server with its namespace index when the provider names it with
        /// the namespace URI, so it is not taken for a node of another server.
        /// </summary>
        private ProviderReference ToLocal(ProviderReference reference)
        {
            return reference.TargetId.IsAbsolute
                ? reference with { TargetId = ToLocal(reference.TargetId) }
                : reference;
        }

        /// <summary>
        /// Names a node of this server with its namespace index. An id of another server, or with a
        /// namespace this server does not know, stays as it is.
        /// </summary>
        private ExpandedNodeId ToLocal(ExpandedNodeId nodeId)
        {
            if (!nodeId.IsAbsolute || nodeId.ServerIndex != 0)
            {
                return nodeId;
            }
            var localId = ExpandedNodeId.ToNodeId(nodeId, m_context.NamespaceUris);
            return localId.IsNull ? nodeId : localId;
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

        /// <summary>
        /// The largest queue of a monitored item.
        /// </summary>
        protected uint MaxQueueSize => m_maxQueueSize;

        private const int kDefaultMaxQueueSize = 1000;

        /// <summary>
        /// How often the metadata is read again because the defaults of the namespace have changed meanwhile.
        /// </summary>
        private const int kMaxPermissionReadAttempts = 64;

        /// <summary>
        /// Whether a failure of the provider was logged since the last sample it was read for.
        /// </summary>
        private int m_isSampleFailureLogged;

        // the answer to an attribute that neither the provider nor the metadata has. The instance
        // marks the operations the provider left unanswered.
        private static readonly ServiceResult s_unanswered = new(StatusCodes.BadAttributeIdInvalid);

        /// <summary>
        /// A reference that a request changed at one host.
        /// </summary>
        /// <param name="Host">The host whose provider changed the reference.</param>
        /// <param name="Reference">The reference.</param>
        /// <param name="Existed">
        /// Whether the provider had the reference before. Also set for an addition the provider is not asked for.
        /// </param>
        /// <param name="IsRecorded">Whether the host knew before that another node manager declared it.</param>
        private readonly record struct ReferenceChange(
            NodeProviderNodeManager Host,
            ExternalReference Reference,
            bool Existed,
            bool IsRecorded);

        // held while the provider changes a reference and the change is recorded and passed on, and
        // while the host stops. A change that reaches this host from the one it replaces can still
        // enter it when the host is disposed, and it has no wait handle to free.
#pragma warning disable CA2213
        private readonly SemaphoreSlim m_referenceGate = new(1, 1);
#pragma warning restore CA2213
        private readonly HashSet<ExternalReference> m_addedReferences = [];

        /// <summary>
        /// Whether the nodes of <see cref="m_addedReferences"/> belong to another node manager, as far
        /// as that is known.
        /// </summary>
        private readonly Dictionary<NodeId, bool> m_foreignSources = [];
        private readonly Lock m_stopLock = new();
        private TaskCompletionSource<bool>? m_stop;
        private TaskCompletionSource<bool>? m_disposal;

        /// <summary>Whether <see cref="CreateAddressSpaceAsync"/> has started the provider.</summary>
        private volatile bool m_isStarted;
        private readonly Lock m_replacementsLock = new();
        private readonly List<NodeProviderNodeManager> m_replacements = [];
        private volatile WeakReference<NodeProviderNodeManager>? m_replaced;
        private volatile bool m_isStopped;
        private readonly INodeProviderContext m_context;
        private readonly INodeProvider m_provider;
        private readonly uint m_maxQueueSize;
        private readonly double m_minSamplingInterval;
        private readonly ILogger m_logger;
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

        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 8, Level = LogLevel.Error,
            Message = "The change of a reference of node {NodeId} failed at one provider and was not taken back at another.")]
        public static partial void ReferenceChangeNotTakenBack(this ILogger logger, Exception exception, NodeId nodeId);

        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 9, Level = LogLevel.Warning,
            Message = "A provider cannot tell the MinimumSamplingInterval of its nodes; the minimum of the server applies.")]
        public static partial void MinimumSamplingIntervalNotRead(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = ServerEventIds.SampledNodeProviderNodeManager + 3, Level = LogLevel.Error,
            Message = "The provider failed while it was read for monitored items, which report the failure.")]
        public static partial void ProviderFailedForSample(this ILogger logger, Exception exception);
    }
}
