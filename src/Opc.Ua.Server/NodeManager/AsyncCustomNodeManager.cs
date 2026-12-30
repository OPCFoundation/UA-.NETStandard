// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.NodeManager;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A sample implementation of the IAsyncNodeManager interface.
    /// </summary>
    /// <remarks>
    /// This node manager is a base class used in multiple samples. It implements the IAsyncNodeManager
    /// interface and allows sub-classes to override only the methods that they need. This example
    /// is not part of the SDK because most real implementations of a node manager will need to
    /// modify the behavior of the base class.
    /// </remarks>
    public partial class AsyncCustomNodeManager :
        IAsyncNodeManager,
        IAllEventsSubscriptionAsyncNodeManager,
        IDisposable,
        IAsyncDisposable,
        ILocalAddressSpaceSource,
        IAddressSpaceEditorProvider,
        INodeManagerMonitoredItemSource,
        INodeValuePublication,
        INodeManagerOverrideBrowseCapability
    {
        /// <inheritdoc/>
        bool INodeManagerOverrideBrowseCapability.SupportsOverrideBrowse(ArrayOf<NodeId> targets)
        {
            return OverrideNodeBrowser.Supports(targets);
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected AsyncCustomNodeManager(
            INodeProviderContext server,
            params string[] namespaceUris)
            : this(server, null!, ValueSamplingPolicy.Auto, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected AsyncCustomNodeManager(
            INodeProviderContext server,
            ILogger logger,
            params string[] namespaceUris)
            : this(server, null!, logger, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected AsyncCustomNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            params string[] namespaceUris)
            : this(server, configuration, ValueSamplingPolicy.Auto, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected AsyncCustomNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            ILogger logger,
            params string[] namespaceUris)
            : this(server, configuration, ValueSamplingPolicy.Auto, logger, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <remarks>
        /// The node manager logs under the full name of its concrete type.
        /// </remarks>
        /// <param name="server">The context the host created for the node manager.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="samplingPolicy">Which data-change items the shared sampler polls.</param>
        /// <param name="namespaceUris">The namespaces of the node manager.</param>
        protected AsyncCustomNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            ValueSamplingPolicy samplingPolicy,
            params string[] namespaceUris)
            : this(server, configuration, samplingPolicy, null!, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <remarks>
        /// When <paramref name="logger"/> is <c>null</c> the node manager logs
        /// under the full name of its concrete type.
        /// </remarks>
        /// <param name="server">The context the host created for the node manager.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="samplingPolicy">Which data-change items the shared sampler polls.</param>
        /// <param name="logger">The logger, or <c>null</c>.</param>
        /// <param name="namespaceUris">The namespaces of the node manager.</param>
        protected AsyncCustomNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            ValueSamplingPolicy samplingPolicy,
            ILogger logger,
            params string[] namespaceUris)
        {
            SamplingPolicy = samplingPolicy;
            // set defaults.
            MaxQueueSize = 1000;
            MaxDurableQueueSize = 200000; //default value in deprecated Conformance Unit Subscription Durable StorageLevel High

            if (configuration?.ServerConfiguration != null)
            {
                MaxQueueSize = (uint)configuration.ServerConfiguration.MaxNotificationQueueSize;
                MaxDurableQueueSize = (uint)configuration.ServerConfiguration
                    .MaxDurableNotificationQueueSize;
                MinSupportedSamplingInterval = configuration.ServerConfiguration.MinSupportedSamplingInterval;
            }

            // save a reference to the UA server instance that owns the node manager.
            Context = server ?? throw new ArgumentNullException(nameof(server));
            Server = server.GetServer();
            m_logger = logger ?? Server.Telemetry.CreateLogger(this);

            // all operations require information about the system
            SystemContext = Server.DefaultSystemContext.Copy();

            // the node id factory assigns new node ids to new nodes.
            // the strategy used by a NodeManager depends on what kind of information it provides.
            // this points at the NodeManager rather than at its factory so that a sub-class
            // overriding New() is still the one node level code reaches. A sub-class therefore
            // never has to repeat this assignment.
            SystemContext.NodeIdFactory = this;

            // the namespaces the manager owns; BindNamespaces is the one place that adds
            // them to the server's namespace table (here, because routing and the NodeId
            // factory need the indexes before activation, and again at activation).
            m_namespaceUris = namespaceUris;
            m_namespaceIndexes = [];
            BindNamespaces();

            // nodes created at runtime get a deterministic NodeId derived
            // from their browse path unless a sub-class picks another rule.
            m_nodeIdFactory = ResolveNodeIdFactory(Server, DefaultNamespaceIndex);

            // push-first monitoring with a shared sampler for the values that cannot be pushed.
            m_monitoredItemManager = new ValueMonitoringManager(
                this,
                Server,
                configuration,
                samplingPolicy,
                SystemContext,
                m_logger);

            PredefinedNodes = [];
            RootNotifiers = [];
        }

        /// <summary>
        /// Stops admission and starts releasing the node manager's owned resources.
        /// </summary>
        /// <remarks>
        /// This compatibility entry point does not synchronously wait for admitted operations or
        /// asynchronous cleanup. Call <see cref="DisposeAsync()"/> to await the shared completion and
        /// observe cleanup failures. Blocking here could prevent an admitted callback from returning
        /// and therefore prevent the drain that disposal is waiting for.
        /// </remarks>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Closes operation admission and initiates cleanup when disposing managed resources.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing)
            {
                return;
            }
            lock (m_operationLifetimeLock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                // Operations enter without the lock: publish the flag before counting them, so
                // an operation entering now either is counted here or reads the flag and backs out.
                Interlocked.MemoryBarrier();
            }
            RevokeSecurityAdminCallPermissions();
            m_valuePublicationShutdown.Cancel();
            // Cleanup starts inline until its first incomplete await, then publishes the shared
            // success or failure that DisposeAsync awaits; no separate Task.Run is queued here.
            _ = DisposeOwnedResourcesAsync();
        }

        /// <summary>
        /// Stops admission and waits for active operations before releasing owned resources.
        /// </summary>
        /// <remarks>
        /// Concurrent callers join the same completion, including <see cref="DisposeAsyncCore()"/>
        /// and every owned-resource cleanup attempt, even if <see cref="Dispose()"/> started it earlier.
        /// </remarks>
        public virtual async ValueTask DisposeAsync()
        {
            Dispose();
            await m_disposalCompleted.Task.ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases subclass resources after admitted node-manager operations have drained.
        /// </summary>
        protected virtual ValueTask DisposeAsyncCore()
        {
            return default;
        }

        /// <summary>
        /// Retains manager resources until a companion operation and its awaited cleanup finish.
        /// Nested manager calls remain available to that operation after shutdown closes admission.
        /// </summary>
        /// <typeparam name="T">The companion operation's result type.</typeparam>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ObjectDisposedException"></exception>
        protected async ValueTask<T> ExecuteNodeManagerOperationAsync<T>(
            Func<CancellationToken, ValueTask<T>> operation,
            CancellationToken cancellationToken = default)
        {
            if (operation == null)
            {
                throw new ArgumentNullException(nameof(operation));
            }
            cancellationToken.ThrowIfCancellationRequested();
            using NodeManagerOperation admitted = BeginNodeManagerOperation();
            return await operation(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Admits an operation until it exits, allowing nested access by an admitted operation or teardown callback.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        /// <remarks>
        /// Admission runs per service call and per monitored-item notification on every core, so
        /// before disposal it counts in a per-processor slot instead of taking the operation
        /// lifetime lock. The operation is counted before the disposal flag is read: disposal
        /// either counts it, or the operation reads the flag and backs out. Once disposal has
        /// started, the admissions it still allows (nested operations and the teardown callback)
        /// are counted under the lock, where every drain check sees them; a per-processor slot
        /// could be entered after a drain check had already summed it.
        /// </remarks>
        private protected NodeManagerOperation BeginNodeManagerOperation()
        {
            NodeManagerOperationContext? previous = m_operationContext.Value;
            NodeManagerOperationContext context;
            int slot = m_operationCount.Enter();
            if (!m_disposed)
            {
                context = new NodeManagerOperationContext(previous, slot);
            }
            else
            {
                ExitNodeManagerOperation(slot);
                lock (m_operationLifetimeLock)
                {
                    if (previous?.Active != true && !IsInTeardownCallbackLocked())
                    {
                        throw new ObjectDisposedException(GetType().Name);
                    }
                    m_lockedOperationCount++;
                    context = new NodeManagerOperationContext(previous, kLockedOperationSlot);
                }
            }
            m_operationContext.Value = context;
            return new NodeManagerOperation(this, context);
        }

        /// <summary>
        /// Admits a part of the teardown, also when the disposal has begun: what it calls keeps access
        /// to the manager, and the disposal releases the resources after it.
        /// </summary>
        private NodeManagerOperation BeginTeardownOperation()
        {
            NodeManagerOperationContext context;
            lock (m_operationLifetimeLock)
            {
                m_lockedOperationCount++;
                context = new NodeManagerOperationContext(m_operationContext.Value, kLockedOperationSlot);
            }
            m_operationContext.Value = context;
            return new NodeManagerOperation(this, context);
        }

        /// <summary>
        /// Admits a nested step of the caller's admitted operation, such as a per-item check
        /// it awaits. The admission is counted in the stripe of that operation, so the step
        /// keeps the manager alive even if it outlives the operation, without a new execution
        /// context scope: setting the scope copies the execution context, several times per
        /// monitored item. Without an active operation in the flow this is
        /// <see cref="BeginNodeManagerOperation"/>.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        private protected NodeManagerOperation JoinNodeManagerOperation()
        {
            NodeManagerOperationContext? current = m_operationContext.Value;
            if (current is { Active: true } && current.Slot != kLockedOperationSlot)
            {
                // Counted before the disposal flag is read, as in BeginNodeManagerOperation.
                m_operationCount.Enter(current.Slot);
                if (!m_disposed)
                {
                    return new NodeManagerOperation(this, current.Slot);
                }
                ExitNodeManagerOperation(current.Slot);
            }
            return BeginNodeManagerOperation();
        }

        /// <summary>
        /// Rejects access after admission closes unless an admitted operation or teardown callback owns it.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        private protected void ThrowIfNodeManagerStopping()
        {
            lock (m_operationLifetimeLock)
            {
                if (m_disposed && m_operationContext.Value?.Active != true && !IsInTeardownCallbackLocked())
                {
                    throw new ObjectDisposedException(GetType().Name);
                }
            }
        }

        /// <summary>
        /// Acquires a semaphore asynchronously and releases it if shutdown has already closed admission.
        /// </summary>
        private async ValueTask<SemaphoreLease> AcquireSemaphoreAsync(
            SemaphoreSlim semaphore,
            CancellationToken ct)
        {
            await semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfNodeManagerStopping();
                return new SemaphoreLease(semaphore);
            }
            catch
            {
                semaphore.Release();
                throw;
            }
        }

        private async ValueTask<SemaphoreLease> AcquireMonitoredItemCommitAsync()
        {
            // The admitted operation keeps resources alive until commit or cancellation cleanup finishes.
            await m_monitoredItemSemaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            return new SemaphoreLease(m_monitoredItemSemaphore);
        }

        /// <summary>
        /// Acquires a semaphore for a synchronous operation and verifies that access is still admitted.
        /// </summary>
        private SemaphoreLease AcquireSemaphore(SemaphoreSlim semaphore)
        {
            semaphore.Wait();
            try
            {
                ThrowIfNodeManagerStopping();
                return new SemaphoreLease(semaphore);
            }
            catch
            {
                semaphore.Release();
                throw;
            }
        }

        /// <summary>
        /// Releases an admitted operation and signals shutdown when the final operation exits.
        /// </summary>
        private void CompleteNodeManagerOperation(NodeManagerOperationContext context)
        {
            if (!context.Deactivate())
            {
                return;
            }
            if (ReferenceEquals(m_operationContext.Value, context))
            {
                m_operationContext.Value = context.Previous;
            }
            if (context.Slot == kLockedOperationSlot)
            {
                lock (m_operationLifetimeLock)
                {
                    m_lockedOperationCount--;
                    CompleteOperationsDrainLocked();
                }
                return;
            }
            ExitNodeManagerOperation(context.Slot);
        }

        /// <summary>
        /// Exits an operation admitted in a per-processor slot and signals a pending disposal when
        /// it was the last one.
        /// </summary>
        private void ExitNodeManagerOperation(int slot)
        {
            m_operationCount.Exit(slot);
            if (m_disposed)
            {
                lock (m_operationLifetimeLock)
                {
                    CompleteOperationsDrainLocked();
                }
            }
        }

        /// <summary>
        /// Waits until no operation is admitted. The disposal calls it after the deactivating steps:
        /// what they start can outlive them and still use the resources.
        /// </summary>
        private Task<bool> DrainOperationsAsync()
        {
            lock (m_operationLifetimeLock)
            {
                m_operationsDrained ??= new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                CompleteOperationsDrainLocked();
                return m_operationsDrained.Task;
            }
        }

        /// <summary>
        /// Signals the disposal drain, once it waits, when no operation is admitted. No slot admission
        /// can stick after the disposal flag is published, so a zero sum read under the lock is final.
        /// </summary>
        private void CompleteOperationsDrainLocked()
        {
            if (m_operationsDrained != null && m_lockedOperationCount == 0 && m_operationCount.Count == 0)
            {
                m_operationsDrained.TrySetResult(true);
            }
        }

        /// <summary>
        /// Drains operations, runs subclass and owned-resource cleanup, and publishes the shared disposal result.
        /// </summary>
        private async Task DisposeOwnedResourcesAsync()
        {
            try
            {
                // before the drain: what the steps stop can hold an operation, and so can what they start.
                EnterTeardownCallback();
                List<Exception> errors;
                try
                {
                    errors = await DeactivateAsync().ConfigureAwait(false);
                }
                finally
                {
                    ExitTeardownCallback();
                }
                await DrainOperationsAsync().ConfigureAwait(false);
                DisposeSessionClosingHandlers();
                DisposeValueReadAuthorizations();
                EnterTeardownCallback();
                try
                {
                    await DisposeAsyncCore().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.NodeManagerDeferredCleanupFailed(ex);
                    errors.Add(ex);
                }
                finally
                {
                    ExitTeardownCallback();
                }
                // admitted operations (writes included) have drained: no node lock is held.
                try
                {
                    PredefinedNodes.Clear();
                }
                catch (Exception ex)
                {
                    m_logger.NodeManagerDeferredCleanupFailed(ex);
                    errors.Add(ex);
                }
                if (m_monitoredItemManager is ValueMonitoringManager valueMonitoring)
                {
                    // the value monitors release what they started (device subscriptions,
                    // polling) before the registry is cleared.
                    try
                    {
                        await valueMonitoring.Registry.StopAllAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        m_logger.NodeManagerDeferredCleanupFailed(ex);
                        errors.Add(ex);
                    }
                }
                await DisposeOwnedResourceAsync(m_monitoredItemSemaphore,
                    () => m_monitoredItemManager?.Dispose(), errors).ConfigureAwait(false);
                m_valuePublicationShutdown.Dispose();
                await DisposeOwnedResourceAsync(m_componentCacheSemaphore,
                    () => m_componentCache?.Clear(), errors).ConfigureAwait(false);
                // a manager whose definition was never built owns nothing yet.
                await RunReleaseStepsAsync(BuiltDefinition?.DisposeSteps ?? [], errors).ConfigureAwait(false);
                if (errors.Count > 0)
                {
                    m_disposalCompleted.TrySetException(
                        new AggregateException("Node-manager resource cleanup failed.", errors));
                }
                else
                {
                    m_disposalCompleted.TrySetResult(true);
                }
            }
            catch (Exception ex)
            {
                m_logger.NodeManagerDeferredCleanupFailed(ex);
                m_disposalCompleted.TrySetException(ex);
            }
        }

        /// <summary>
        /// Admits the calls a callback of the disposal makes to the manager from this flow.
        /// </summary>
        private void EnterTeardownCallback()
        {
            object callback = new();
            lock (m_operationLifetimeLock)
            {
                m_teardownCallback = callback;
            }
            m_disposeAsyncCoreContext.Value = callback;
        }

        /// <summary>
        /// Whether this flow belongs to the callback of the disposal that runs now, and not to an
        /// earlier one that it outlived.
        /// </summary>
        private bool IsInTeardownCallbackLocked()
        {
            return m_teardownCallback != null &&
                ReferenceEquals(m_teardownCallback, m_disposeAsyncCoreContext.Value);
        }

        /// <summary>
        /// Ends the admission of <see cref="EnterTeardownCallback"/>.
        /// </summary>
        private void ExitTeardownCallback()
        {
            m_disposeAsyncCoreContext.Value = null;
            lock (m_operationLifetimeLock)
            {
                m_teardownCallback = null;
            }
        }

        /// <summary>
        /// Runs steps of the definition in reverse registration order and collects their failures.
        /// </summary>
        private async ValueTask RunReleaseStepsAsync(
            IReadOnlyList<Func<ValueTask>> steps,
            List<Exception> errors)
        {
            for (int ii = steps.Count - 1; ii >= 0; ii--)
            {
                try
                {
                    await steps[ii]().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.NodeManagerDeferredCleanupFailed(ex);
                    errors.Add(ex);
                }
            }
        }

        /// <summary>
        /// Waits for a resource's semaphore owner, records cleanup failures, and disposes the semaphore.
        /// </summary>
        private async ValueTask DisposeOwnedResourceAsync(
            SemaphoreSlim semaphore,
            Action cleanup,
            List<Exception> errors)
        {
            await semaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                cleanup();
            }
            catch (Exception ex)
            {
                m_logger.NodeManagerDeferredCleanupFailed(ex);
                errors.Add(ex);
            }
            finally
            {
                semaphore.Release();
                semaphore.Dispose();
            }
        }

        /// <summary>
        /// Tracks whether an operation inherited through an execution context is still admitted.
        /// </summary>
        private protected sealed class NodeManagerOperationContext(NodeManagerOperationContext? previous, int slot)
        {
            /// <summary>
            /// Gets the surrounding operation to restore when this scope completes.
            /// </summary>
            public NodeManagerOperationContext? Previous { get; } = previous;

            /// <summary>
            /// Gets the admission counter slot the operation exits from.
            /// </summary>
            public int Slot { get; } = slot;

            /// <summary>
            /// Gets whether this scope still retains operation admission.
            /// </summary>
            public bool Active => Volatile.Read(ref m_active) != 0;

            /// <summary>
            /// Ends the admission once.
            /// </summary>
            /// <returns><c>true</c> for the call that ended it.</returns>
            public bool Deactivate()
            {
                return Interlocked.Exchange(ref m_active, 0) != 0;
            }

            private int m_active = 1;
        }

        /// <summary>
        /// Retains operation admission through semaphore scopes and any deferred callbacks.
        /// </summary>
        private protected readonly struct NodeManagerOperation : IDisposable
        {
            /// <summary>
            /// Captures the node manager whose admitted operation this scope completes.
            /// </summary>
            public NodeManagerOperation(AsyncCustomNodeManager owner, NodeManagerOperationContext context)
            {
                m_owner = owner;
                m_context = context;
                m_slot = context.Slot;
            }

            /// <summary>
            /// Captures an admission counted in the stripe of the operation it joined.
            /// </summary>
            public NodeManagerOperation(AsyncCustomNodeManager owner, int joinedSlot)
            {
                m_owner = owner;
                m_context = null;
                m_slot = joinedSlot;
            }

            /// <summary>
            /// Completes the admitted operation and allows a pending disposal drain to progress.
            /// </summary>
            public void Dispose()
            {
                if (m_context != null)
                {
                    m_owner.CompleteNodeManagerOperation(m_context);
                }
                else
                {
                    m_owner.ExitNodeManagerOperation(m_slot);
                }
            }

            /// <summary>
            /// Owns the admission count retained by this operation scope.
            /// </summary>
            private readonly AsyncCustomNodeManager m_owner;

            /// <summary>
            /// The execution-context scope retained by this operation, or <c>null</c> for an
            /// admission that joined the operation of its caller.
            /// </summary>
            private readonly NodeManagerOperationContext? m_context;

            /// <summary>The admission counter stripe the operation exits from.</summary>
            private readonly int m_slot;
        }

        /// <summary>
        /// Releases an acquired semaphore without ending the surrounding operation's lifetime.
        /// </summary>
        private readonly struct SemaphoreLease : IDisposable
        {
            /// <summary>
            /// Captures an already-acquired semaphore for release when the scope exits.
            /// </summary>
            public SemaphoreLease(SemaphoreSlim semaphore)
            {
                m_semaphore = semaphore;
            }

            /// <summary>
            /// Releases the semaphore retained by this scope.
            /// </summary>
            public void Dispose()
            {
                m_semaphore.Release();
            }

            /// <summary>
            /// Holds the semaphore acquisition released by this scope.
            /// </summary>
            private readonly SemaphoreSlim m_semaphore;
        }

        /// <summary>
        /// Mints NodeIds for nodes that this NodeManager creates at runtime.
        /// </summary>
        /// <remarks>
        /// Resolved from dependency injection when the server was composed
        /// that way, otherwise a <see cref="NodeIdAssignmentMode.Numeric"/>
        /// factory, which derives a deterministic identifier from the node's
        /// browse path. Assign a factory to mint a different identifier
        /// type, or a <see cref="NodeIdAssignmentMode.None"/> factory
        /// together with a <see cref="New"/> override to assign NodeIds by
        /// another rule entirely. The assigned factory is rebased onto this
        /// NodeManager's own namespace.
        /// </remarks>
        /// <exception cref="ArgumentNullException">
        /// Thrown when the factory is set to <c>null</c>.
        /// </exception>
        public IRebasableNodeIdFactory NodeIdFactory
        {
            get => m_nodeIdFactory;
            set
            {
                if (value is null)
                {
                    throw new ArgumentNullException(nameof(value));
                }

                // A factory that names no namespace adopts this NodeManager's
                // own, which is what a bare "new DefaultNodeIdFactory(mode)"
                // means. One that names a namespace is left alone: namespace 0
                // is the OPC UA namespace and never a place a NodeManager
                // mints into, so it is unambiguous as "not specified", and
                // forcing the namespace back here would silently undo the
                // rebase of a NodeManager whose instance namespace is not its
                // first one.
                IRebasableNodeIdFactory rebased = value.DefaultNamespaceIndex == 0
                    ? value.WithDefaultNamespaceIndex(DefaultNamespaceIndex)
                    : value;

                // whether to watch for collisions is the server's decision,
                // so it is reapplied to whatever factory a NodeManager
                // assigns rather than left to the factory that was handed in.
                m_nodeIdFactory = ApplyCollisionDetection(Server, rebased);
            }
        }

        /// <summary>
        /// Creates the NodeId for the specified node.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="node">The node.</param>
        /// <returns>The new NodeId.</returns>
        /// <remarks>
        /// Delegates to <see cref="NodeIdFactory"/>. A NodeManager selects
        /// its identifier style by assigning that factory rather than by
        /// overriding this method.
        /// </remarks>
        public virtual NodeId New(ISystemContext context, NodeState node)
        {
            return m_nodeIdFactory.New(context, node);
        }

        /// <inheritdoc/>
        public void AddRootNotifier(NodeState notifier)
        {
            AddRootNotifierSynchronously(notifier);
        }

        /// <summary>
        /// Registers a node owned by this manager as a root notifier.
        /// </summary>
        /// <remarks>
        /// For a published manager, this publishes the forward HasNotifier reference
        /// on the Server object and attempts to attach monitored items that already
        /// subscribe to all Server events. During address-space creation for a
        /// lifecycle candidate, the reference is staged and existing subscriptions
        /// are attached during reconciliation after publication. A notifier that
        /// rejects an all-events subscription is not attached by that attempt.
        /// Deleting the node through this manager removes the registration, so there
        /// is no separate removal API. If registration fails, delete the node to
        /// discard any partial registration.
        /// </remarks>
        /// <param name="notifier">The notifier to register.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="notifier"/> is <c>null</c>.</exception>
        public ValueTask RegisterRootNotifierAsync(
            NodeState notifier,
            CancellationToken cancellationToken = default)
        {
            if (notifier == null)
            {
                throw new ArgumentNullException(nameof(notifier));
            }
            return AddRootNotifierAsync(notifier, cancellationToken);
        }

        private async ValueTask AddReferenceFromNodeCoreAsync(
            NodeState target,
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            bool requireExternalSource,
            CancellationToken cancellationToken)
        {
            if (target is null)
            {
                throw new ArgumentNullException(nameof(target));
            }
            if (sourceId.IsNull)
            {
                throw new ArgumentException(
                    requireExternalSource ? "An external source NodeId is required." : "A source NodeId is required.",
                    nameof(sourceId));
            }
            if (referenceTypeId.IsNull)
            {
                throw new ArgumentException("A reference type NodeId is required.", nameof(referenceTypeId));
            }
            if (!ReferenceEquals(Find(target.NodeId), target))
            {
                throw new ArgumentException(
                    "The target must be an indexed node owned by this manager.", nameof(target));
            }
            NodeState? localSource = Find(sourceId);
            if (requireExternalSource && localSource is not null)
            {
                throw new ArgumentException("The source node must be owned by another node manager.", nameof(sourceId));
            }
            cancellationToken.ThrowIfCancellationRequested();

            ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
            if (stagingServer?.IsDetached == true)
            {
                throw new InvalidOperationException("External references cannot be added to a detached node manager.");
            }
            if (stagingServer?.IsStaging != true)
            {
                (NodeHandle? sourceHandle, IAsyncNodeManager? sourceManager) =
                    await Server.NodeManager.GetManagerHandleAsync(sourceId, cancellationToken).ConfigureAwait(false);
                if (sourceHandle is null || sourceManager is null)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNodeIdUnknown,
                        requireExternalSource
                            ? "The external source node is not available."
                            : "The source node is not available.");
                }
                if (requireExternalSource && ReferenceEquals(sourceManager, this))
                {
                    throw new ArgumentException(
                        "The source node must be owned by another node manager.", nameof(sourceId));
                }
                // before the target gets its half, which would otherwise remain alone.
                NodeProviderNodeManager.EnsureKeepsExternalReferences(sourceManager, sourceId);
            }
            var reference = new LocalReference(sourceId, referenceTypeId, isInverse, target.NodeId);
            if (stagingServer?.IsStaging != true &&
                TryStageReference(sourceId, referenceTypeId, isInverse, target.NodeId))
            {
                // an activated step runs: a later one can still fail the activation, so other
                // managers get the reference from the host once every step succeeded.
                target.AddReferenceIfMissing(referenceTypeId, !isInverse, sourceId);
                localSource?.AddReferenceIfMissing(referenceTypeId, isInverse, target.NodeId);
                return;
            }
            if (stagingServer?.IsStaging == true)
            {
                target.AddReferenceIfMissing(referenceTypeId, !isInverse, sourceId);
                localSource?.AddReferenceIfMissing(referenceTypeId, isInverse, target.NodeId);
                if (stagingServer.TryStageExternalReference(this, target, reference))
                {
                    return;
                }
            }
            if (Server.TryGetManagedNodeHost() is { } managedNodes &&
                await managedNodes.TryAddManagedNodeReferenceAsync(this, target, reference, cancellationToken)
                    .ConfigureAwait(false))
            {
                return;
            }

            target.AddReferenceIfMissing(referenceTypeId, !isInverse, sourceId);
            localSource?.AddReferenceIfMissing(referenceTypeId, isInverse, target.NodeId);
            await Server.NodeManager.AddReferencesAsync(
                sourceId,
                [new NodeStateReference(referenceTypeId, isInverse, target.NodeId)],
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Follows the NodeId factory onto the manager's new default
        /// namespace, unless it was deliberately pointed somewhere else.
        /// </summary>
        /// <param name="previousDefault">
        /// The default namespace index before the namespaces changed.
        /// </param>
        private void RebaseNodeIdFactory(ushort previousDefault)
        {
            if (m_nodeIdFactory.DefaultNamespaceIndex == previousDefault)
            {
                m_nodeIdFactory = m_nodeIdFactory.WithDefaultNamespaceIndex(
                    DefaultNamespaceIndex);
            }
        }

        /// <summary>
        /// Resolves the NodeId factory the server was configured with,
        /// falling back to the deterministic default.
        /// </summary>
        private static IRebasableNodeIdFactory ResolveNodeIdFactory(
            IServerInternal server,
            ushort namespaceIndex)
        {
            if (server is INodeIdFactoryProvider { NodeIdFactory: { } configured })
            {
                return ApplyCollisionDetection(
                    server,
                    configured.WithDefaultNamespaceIndex(namespaceIndex));
            }

            return ApplyCollisionDetection(
                server,
                new DefaultNodeIdFactory(NodeIdAssignmentMode.Numeric, namespaceIndex));
        }

        /// <summary>
        /// Applies the server's answer on collision detection to a factory.
        /// </summary>
        /// <remarks>
        /// A server that has not answered leaves the factory on its own
        /// default, so a factory built with an explicit answer keeps it.
        /// </remarks>
        private static IRebasableNodeIdFactory ApplyCollisionDetection(
            IServerInternal server,
            IRebasableNodeIdFactory factory)
        {
            if (server is INodeIdFactoryProvider { DetectNodeIdCollisions: { } detect })
            {
                factory = factory.WithCollisionDetection(detect);
            }
            return server is INodeIdFactoryProvider { NodeIdFactory: INodeIdFactoryPolicy policy }
                ? policy.Apply(factory)
                : factory;
        }

        /// <summary>
        /// The namespace index that <see cref="NodeIdFactory"/> mints into
        /// when a node's browse name is in namespace 0.
        /// </summary>
        private ushort DefaultNamespaceIndex
            => m_namespaceIndexes.Length > 0 ? m_namespaceIndexes[0] : (ushort)0;

        /// <inheritdoc/>
        ILocalAddressSpace ILocalAddressSpaceSource.CreateLocalAddressSpace()
        {
            if (m_localAddressSpace != null)
            {
                return m_localAddressSpace;
            }
            var addressSpace = new PredefinedNodesAddressSpace(
                SystemContext,
                PredefinedNodes,
                async (node, cancellationToken) => await RegisterSubtreeAsync(
                    SystemContext, node, PredefinedNodeRegistration.FromAddressSpace, cancellationToken)
                    .ConfigureAwait(false),
                DeleteNodeFromLocalAddressSpaceAsync);
            return Interlocked.CompareExchange(ref m_localAddressSpace, addressSpace, null) ?? addressSpace;
        }

        /// <summary>
        /// What the node manager may use of the server that hosts it.
        /// </summary>
        public INodeProviderContext Context { get; }

        /// <summary>
        /// The server, for the in-memory implementation in this assembly. Providers use
        /// <see cref="Context"/>.
        /// </summary>
        internal IServerInternal Server { get; }

        /// <summary>
        /// The default context to use.
        /// </summary>
        public ServerSystemContext SystemContext { get; }

        /// <summary>
        /// Returns the system context for an operation, reusing the copy already made
        /// for the same request. Service calls and the callbacks that run once per node
        /// of a request share one copy, so a request copies the context once per node
        /// manager instead of once per call.
        /// </summary>
        private ServerSystemContext GetOperationSystemContext(OperationContext context)
        {
            return context != null ? context.Execution.GetSystemContext(context, SystemContext) : SystemContext.Copy(context!);
        }

        /// <summary>
        /// Gets the default index for the node manager's namespace.
        /// </summary>
        public ushort NamespaceIndex => m_namespaceIndexes[0];

        /// <summary>
        /// Gets the namespace indexes owned by the node manager.
        /// </summary>
        /// <value>The namespace indexes.</value>
        public IReadOnlyList<ushort> NamespaceIndexes => m_namespaceIndexes;

        /// <summary>
        /// Gets or sets the maximum size of a monitored item queue.
        /// </summary>
        /// <value>The maximum size of a monitored item queue.</value>
        public uint MaxQueueSize { get; set; }

        /// <summary>
        /// Gets or sets the maximum size of a durable monitored item queue.
        /// </summary>
        /// <value>The maximum size of a durable monitored item queue.</value>
        public uint MaxDurableQueueSize { get; set; }

        /// <summary>
        /// Gets or sets how many levels deep the AddNodes service may nest nodes, or 0 for no limit.
        /// </summary>
        /// <value>The maximum number of levels. The default is 256.</value>
        /// <remarks>
        /// The level of a node is the number of nodes from the root of its subtree in this node
        /// manager down to the node itself: a node below a node of another node manager is on
        /// level 1. AddNodes answers an item beyond the limit with
        /// <see cref="StatusCodes.BadReferenceNotAllowed"/>. Nodes the server adds itself, from a
        /// NodeSet or with the <see cref="IAddressSpaceEditor"/>, are not limited, but a client
        /// cannot add nodes below one that is on the last level or deeper.
        /// </remarks>
        public uint MaxAddNodesDepth { get; set; } = 256;

        /// <summary>
        /// Gets or sets the minimum sampling interval supported by the server (in milliseconds).
        /// </summary>
        /// <value>The minimum supported sampling interval.</value>
        /// <remarks>
        /// Applied as a lower bound when the sampling interval of a monitored item is revised.
        /// Nodes that declare a MinimumSamplingInterval of
        /// <see cref="MinimumSamplingIntervals.Continuous"/> report by exception and are not
        /// bound by this value.
        /// </remarks>
        public double MinSupportedSamplingInterval { get; set; }

        /// <summary>
        /// Which data-change monitored items the shared sampler of the node manager polls;
        /// every other item receives the changes its value source pushes.
        /// </summary>
        public ValueSamplingPolicy SamplingPolicy { get; }

        /// <summary>
        /// The monitored value of a variable of this node manager whose value source has a
        /// <see cref="VariableValueSource.Monitor"/>, or <c>null</c> while no monitored item
        /// monitors it. Report changes of the value with <see cref="MonitoredValue.ReportAsync"/>.
        /// </summary>
        /// <param name="variableId">The variable.</param>
        public MonitoredValue? GetMonitoredValue(NodeId variableId)
        {
            return (m_monitoredItemManager as ValueMonitoringManager)?.Registry.Find(variableId);
        }

        /// <summary>
        /// Whether a monitored item of this manager holds a reference on the component cache:
        /// pushed items do, items of the shared sampler do not.
        /// </summary>
        private bool HoldsComponentCacheReference(IMonitoredItem? item)
        {
            return m_monitoredItemManager switch
            {
                ValueMonitoringManager monitoring => monitoring.HoldsComponentCacheReference(item),
                MonitoredNodeMonitoredItemManager => true,
                _ => false
            };
        }

        /// <summary>
        /// Sends the start and stop notifications of the value sources whose monitoring
        /// changed. Called after every monitored-item batch.
        /// </summary>
        private async ValueTask NotifyValueMonitorsAsync(CancellationToken cancellationToken)
        {
            if (m_monitoredItemManager is ValueMonitoringManager monitoring)
            {
                await monitoring.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The root for the alias assigned to the node manager.
        /// </summary>
        public string AliasRoot { get; set; } = null!;

        /// <summary>
        /// The predefined nodes managed by the node manager.
        /// </summary>
        protected PredefinedNodeDictionary PredefinedNodes { get; }

        /// <summary>
        /// The root notifiers for the node manager.
        /// </summary>
        protected PredefinedNodeDictionary RootNotifiers { get; }

        /// <summary>
        /// Gets the table of nodes being monitored.
        /// </summary>
        protected NodeIdDictionary<MonitoredNode2> MonitoredNodes
            => m_monitoredItemManager.MonitoredNodes;

        /// <summary>
        /// Gets the table of monitored items managed by the node manager.
        /// </summary>
        protected ConcurrentDictionary<uint, IMonitoredItem> MonitoredItems
            => m_monitoredItemManager.MonitoredItems;

        /// <inheritdoc/>
        Func<CancellationToken, ValueTask>? INodeManagerMonitoredItemSource.GetNotificationDrain(NodeId nodeId)
        {
            return m_monitoredItemManager.GetNotificationDrain(nodeId);
        }

        /// <inheritdoc/>
        ValueTask<ServiceResult> INodeManagerMonitoredItemSource.ValidateSourceAsync(
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            return ValidateMonitoredItemSourceAsync(monitoredItem, cancellationToken);
        }

        /// <inheritdoc/>
        async ValueTask<ServiceResult> INodeManagerMonitoredItemSource.ReleaseSourceAsync(
            IMonitoredItem monitoredItem,
            long sourceRevision,
            CancellationToken cancellationToken)
        {
            if (m_monitoredItemManager is not IMonitoredItemSourceManager lifecycle ||
                !MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                return StatusCodes.BadNotSupported;
            }

            ServerSystemContext context = SystemContext.Copy(new OperationContext(monitoredItem));
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            await NodeManagerEventSources.GetItemSourceGeneration(Server, this, binding)
                .CompleteSourceReleasesAsync(monitoredItem, cancellationToken).ConfigureAwait(false);
            ServiceResult released = await ReleaseMonitoredItemSourceAsync(
                context,
                monitoredItem,
                lifecycle,
                sourceRevision,
                cancellationToken).ConfigureAwait(false);
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);
            return released;
        }

        /// <inheritdoc/>
        ValueTask<ServiceResult> INodeManagerMonitoredItemSource.AdoptSourceAsync(
            IMonitoredItem monitoredItem,
            MonitoredItemAdoption adoption,
            CancellationToken cancellationToken)
        {
            return AdoptMonitoredItemSourceAndNotifyAsync(
                monitoredItem,
                adoption,
                cancellationToken);
        }

        private async ValueTask<ServiceResult> AdoptMonitoredItemSourceAndNotifyAsync(
            IMonitoredItem monitoredItem,
            MonitoredItemAdoption adoption,
            CancellationToken cancellationToken)
        {
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            if (!MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding) ||
                m_monitoredItemManager is not IMonitoredItemSourceManager lifecycle)
            {
                return StatusCodes.BadNotSupported;
            }
            await NodeManagerEventSources.GetItemSourceGeneration(Server, this, binding)
                .CompleteSourceReleasesAsync(monitoredItem, cancellationToken).ConfigureAwait(false);
            (ServiceResult result, bool changed) = await AdoptMonitoredItemSourceAsync(
                monitoredItem,
                adoption,
                cancellationToken).ConfigureAwait(false);
            if (changed && ServiceResult.IsGood(result) &&
                monitoredItem.ManagerHandle is { } handle)
            {
                ServerSystemContext context =
                    SystemContext.Copy(new OperationContext(monitoredItem));
                long sourceRevision = adoption.SourceRevision;
                try
                {
                    await OnMonitoredItemAttachedAsync(
                        context,
                        handle,
                        monitoredItem,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    try
                    {
                        ServiceResult release = await ReleaseMonitoredItemSourceAsync(
                            context, monitoredItem, lifecycle, sourceRevision, CancellationToken.None).ConfigureAwait(false);
                        if (ServiceResult.IsBad(release))
                        {
                            throw new ServiceResultException(release);
                        }
                    }
                    catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                    {
                        throw new AggregateException(
                            "Monitored-item adoption and source cleanup both failed.", failure, cleanupFailure);
                    }
                    throw;
                }
            }
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }

        /// <summary>
        /// Called after an existing monitored item attaches to this manager.
        /// </summary>
        protected virtual async ValueTask OnMonitoredItemAttachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken = default)
        {
            // an observer that fails refuses the item, unlike for what has happened already.
            ArrayOf<NodeManagerObserver> observers = Definition.Observers;
            for (int ii = 0; ii < observers.Count; ii++)
            {
                await observers[ii].OnMonitoredItemAttachedAsync(context, handle, monitoredItem, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Called after an existing monitored item detaches from this manager.
        /// </summary>
        protected virtual ValueTask OnMonitoredItemDetachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken = default)
        {
            return NotifyObserversAsync(
                (context, handle, monitoredItem),
                static (observer, item, ct) => observer.OnMonitoredItemDetachedAsync(
                    item.context, item.handle, item.monitoredItem, ct),
                cancellationToken);
        }

        /// <summary>
        /// Validates whether a sampled item can be rebound to this node manager's current address space.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateMonitoredItemSourceAsync(
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            if (m_monitoredItemManager is not IMonitoredItemSourceManager)
            {
                return StatusCodes.BadNotSupported;
            }

            using var operationContext = new OperationContext(monitoredItem);
            ServerSystemContext context = SystemContext.Copy(operationContext);
            NodeHandle handle = await GetManagerHandleAsync(
                context,
                monitoredItem.NodeId,
                null!,
                cancellationToken).ConfigureAwait(false);
            if (handle == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            NodeState source = await ValidateNodeAsync(
                context,
                handle,
                null!,
                cancellationToken).ConfigureAwait(false);
            if (source == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            bool isEvent =
                (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0;
            if (isEvent)
            {
                return CanSubscribeToEvents(source)
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadNotSupported);
            }

            ISampledDataChangeMonitoredItem sampledMonitoredItem = monitoredItem.DataChangeItem!;
            ServiceResult validationResult = await ValidateMonitoredItemForAttachAsync(
                context,
                handle,
                sampledMonitoredItem,
                cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(validationResult))
            {
                return validationResult;
            }

            if ((monitoredItem.MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) != 0)
            {
                return ServiceResult.Good;
            }
            (ServiceResult readResult, _) = await ReadMonitoredValueAsync(
                context, handle, sampledMonitoredItem, cancellationToken).ConfigureAwait(false);
            return IsFatalInitialReadError(readResult)
                ? readResult
                : ServiceResult.Good;
        }

        private async ValueTask<ServiceResult> ReleaseMonitoredItemSourceAsync(
            ServerSystemContext context,
            IMonitoredItem monitoredItem,
            IMonitoredItemSourceManager lifecycle,
            long expectedSourceRevision,
            CancellationToken cancellationToken)
        {
            MonitoredNode2? monitoredNode = null;
            NodeState? eventSource = null;
            NodeHandle? handle = null;
            bool changed = false;
            bool providerReleased = true;
            bool restoredNative = false;
            long sourceRevision = 0;
            IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(monitoredItem);
            NodeManagerGeneration generation = NodeManagerEventSources.GetItemSourceGeneration(Server, this, binding);
            bool isEvent =
                (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0;
            ServiceResult result;
            try
            {
                using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
                {
                    MonitoredItemSourceSnapshot source = binding.CaptureSource();
                    if (source.Revision != expectedSourceRevision ||
                        source.Generation is not null && !source.Generation.Identifies(generation))
                    {
                        return ServiceResult.Good;
                    }
                    sourceRevision = source.Revision;
                    handle = source.Handle;
                    monitoredNode = isEvent ? handle?.MonitoredNode : null;
                    eventSource = isEvent ? handle?.Node : null;
                    (result, changed) = lifecycle.ReleaseSource(
                        context,
                        monitoredItem,
                        sourceRevision,
                        RemoveNodeFromComponentCache);
                    if (ServiceResult.IsBad(result) || !changed)
                    {
                        return result;
                    }
                    providerReleased = monitoredNode == null || eventSource == null;
                    if (!providerReleased)
                    {
                        eventSource!.SetAreEventsMonitored(context, false, true);
                    }
                }

                await CompleteSourceReleaseAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && changed)
            {
                var compensationFailures = new List<Exception>();
                MonitoredNode2? restoredNode = null;
                if (!providerReleased && handle != null && monitoredNode != null && eventSource != null)
                {
                    using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                    {
                        MonitoredItemSourceSnapshot current = binding.CaptureSource();
                        if (current.Revision == sourceRevision && current.Generation is null &&
                            !binding.IsRemoved && !MonitoredItems.ContainsKey(monitoredItem.Id))
                        {
                            try
                            {
                                (ServiceResult restoreResult, bool restored) = lifecycle.AdoptSource(
                                    context,
                                    handle,
                                    monitoredItem,
                                    AddNodeToComponentCache,
                                    RemoveNodeFromComponentCache,
                                    sourceRevision);
                                if (ServiceResult.IsBad(restoreResult))
                                {
                                    compensationFailures.Add(new ServiceResultException(restoreResult));
                                }
                                else if (restored)
                                {
                                    restoredNative = true;
                                    eventSource.SetAreEventsMonitored(context, true, true);
                                    restoredNode = handle.MonitoredNode;
                                }
                            }
                            catch (Exception compensationException) when (
                                compensationException is not OutOfMemoryException)
                            {
                                compensationFailures.Add(compensationException);
                            }
                        }
                    }
                }
                if (restoredNode != null)
                {
                    try
                    {
                        await CompensateEventSubscriptionAsync(
                            context, restoredNode, false).ConfigureAwait(false);
                    }
                    catch (Exception compensationException) when (
                        compensationException is not OutOfMemoryException)
                    {
                        compensationFailures.Add(compensationException);
                    }
                }
                if (!restoredNative)
                {
                    generation.RetainSourceRelease(monitoredItem, sourceRevision, CompleteSourceReleaseAsync);
                }

                if (compensationFailures.Count > 0)
                {
                    compensationFailures.Insert(0, ex);
                    throw new AggregateException(
                        "Event monitored-item detachment and compensation both failed.",
                        compensationFailures);
                }
                throw;
            }

            return result;

            async ValueTask CompleteSourceReleaseAsync(CancellationToken ct)
            {
                if (await HasNewerNativeSourceAsync(monitoredItem, binding, generation, sourceRevision)
                    .ConfigureAwait(false))
                {
                    return;
                }
                if (!providerReleased)
                {
                    await OnSubscribeToEventsAsync(context, monitoredNode!, true, ct).ConfigureAwait(false);
                    providerReleased = true;
                }
                if (handle != null &&
                    !await HasNewerNativeSourceAsync(monitoredItem, binding, generation, sourceRevision)
                        .ConfigureAwait(false))
                {
                    await OnMonitoredItemDetachedAsync(context, handle, monitoredItem, ct).ConfigureAwait(false);
                }
            }

        }

        /// <summary>
        /// Detects a newer native binding that has assumed this generation's provider ownership.
        /// </summary>
        private async ValueTask<bool> HasNewerNativeSourceAsync(
            IMonitoredItem monitoredItem,
            IMonitoredItemGenerationBinding binding,
            NodeManagerGeneration generation,
            long sourceRevision)
        {
            using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
            {
                MonitoredItemSourceSnapshot current = binding.CaptureSource();
                return current.Generation?.Identifies(generation) == true &&
                    current.Revision != sourceRevision &&
                    MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? nativeItem) &&
                    ReferenceEquals(nativeItem, monitoredItem);
            }
        }

        /// <summary>
        /// Resolves the current node and attaches an existing sampled item to its monitoring manager. A client
        /// can modify the item until it is bound: what was found out for the settings it had before does not
        /// count then, and the item is validated again.
        /// </summary>
        private async ValueTask<(ServiceResult Result, bool Changed)> AdoptMonitoredItemSourceAsync(
            IMonitoredItem monitoredItem,
            MonitoredItemAdoption adoption,
            CancellationToken cancellationToken = default)
        {
            IMonitoredItemGenerationBinding? binding = MonitoredItemBinding.Find(monitoredItem);
            for (int ii = 1; ; ii++)
            {
                long sourceRevision = adoption.SourceRevision;
                long? settingsRevision = binding?.SettingsRevision;
                adoption.SettingsRevision = settingsRevision;
                (ServiceResult result, bool changed) = await AdoptValidatedItemSourceAsync(
                    monitoredItem, adoption, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsGood(result) ||
                    ii == kMaxAdoptions ||
                    binding == null ||
                    binding.SourceRevision != sourceRevision ||
                    binding.SettingsRevision == settingsRevision)
                {
                    return (result, changed);
                }
            }
        }

        /// <summary>
        /// Validates an item and binds it, unless a client has modified it since the attempt began.
        /// </summary>
        /// <exception cref="AggregateException"></exception>
        /// <exception cref="InvalidOperationException">The adopted source has no generation.</exception>
        private async ValueTask<(ServiceResult Result, bool Changed)> AdoptValidatedItemSourceAsync(
            IMonitoredItem monitoredItem,
            MonitoredItemAdoption adoption,
            CancellationToken cancellationToken)
        {
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            if (m_monitoredItemManager is not IMonitoredItemSourceManager lifecycle ||
                !MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                return (StatusCodes.BadNotSupported, false);
            }

            long sourceRevision = adoption.SourceRevision;
            using var operationContext = new OperationContext(monitoredItem);
            ServerSystemContext context = SystemContext.Copy(operationContext);
            NodeHandle handle = await GetManagerHandleAsync(
                context,
                monitoredItem.NodeId,
                null!,
                cancellationToken).ConfigureAwait(false);
            if (handle == null)
            {
                return (StatusCodes.BadNodeIdUnknown, false);
            }

            NodeState source = await ValidateNodeAsync(
                context,
                handle,
                null!,
                cancellationToken).ConfigureAwait(false);
            if (source == null)
            {
                return (StatusCodes.BadNodeIdUnknown, false);
            }

            ISampledDataChangeMonitoredItem? sampledMonitoredItem = monitoredItem.DataChangeItem;
            bool isEvent = (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0;
            bool externalValues =
                (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) != 0;
            DataValue initialValue = default;
            ServiceResult readResult = ServiceResult.Good;
            if (isEvent)
            {
                if (!CanSubscribeToEvents(source))
                {
                    return (StatusCodes.BadNotSupported, false);
                }
            }
            else
            {
                ServiceResult validationResult = await ValidateMonitoredItemForAttachAsync(
                    context,
                    handle,
                    sampledMonitoredItem!,
                    cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(validationResult))
                {
                    return (validationResult, false);
                }

                if (!externalValues)
                {
                    (readResult, initialValue) = await ReadMonitoredValueAsync(
                        context, handle, sampledMonitoredItem!, cancellationToken).ConfigureAwait(false);
                    if (IsFatalInitialReadError(readResult))
                    {
                        return (readResult, false);
                    }
                }
            }

            MonitoredNode2? monitoredNode = null;
            NodeManagerGeneration? boundGeneration = null;
            bool changed = false;
            long boundRevision = 0;
            ServiceResult result;
            try
            {
                using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
                {
                    (result, changed) = lifecycle.AdoptSource(
                        context,
                        handle,
                        monitoredItem,
                        AddNodeToComponentCache,
                        RemoveNodeFromComponentCache,
                        sourceRevision,
                        adoption);
                    boundGeneration = adoption.Generation;
                    adoption.Generation = null;
                    if (ServiceResult.IsBad(result) || !changed)
                    {
                        return (result, changed);
                    }
                    boundRevision = adoption.SourceRevision;
                    if (!isEvent)
                    {
                        if (!externalValues)
                        {
                            if (MonitoredItemFastPath.TryGetNative(sampledMonitoredItem, out DataChangeMonitoredItem? concreteItem))
                            {
                                concreteItem.QueueValueIfCurrent(
                                    operationContext, initialValue, readResult, ignoreFilters: true);
                            }
                            else
                            {
                                sampledMonitoredItem!.QueueValue(initialValue, readResult, true);
                            }
                        }
                        return (result, changed);
                    }
                    monitoredNode = handle.MonitoredNode;
                    if (monitoredNode == null)
                    {
                        return (result, changed);
                    }
                    if (boundGeneration is null)
                    {
                        throw new InvalidOperationException("The adopted source has no generation.");
                    }
                    source.SetAreEventsMonitored(context, true, true);
                }

                await OnSubscribeToEventsAsync(
                    context, monitoredNode, false, cancellationToken).ConfigureAwait(false);
                using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (binding.CaptureSource().Revision == boundRevision &&
                        ReferenceEquals(monitoredItem.ManagerHandle, handle) &&
                        ReferenceEquals(monitoredItem.NodeManager, this) &&
                        MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? current) &&
                        ReferenceEquals(current, monitoredItem))
                    {
                        return (result, changed);
                    }
                    throw new ServiceResultException(StatusCodes.BadMonitoredItemIdInvalid);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && changed && monitoredNode != null)
            {
                var compensationFailures = new List<Exception>();
                bool removed = false;
                using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                {
                    if (binding.CaptureSource().Revision == boundRevision &&
                        ReferenceEquals(monitoredItem.ManagerHandle, handle) &&
                        ReferenceEquals(monitoredItem.NodeManager, this) &&
                        MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? current) &&
                        ReferenceEquals(current, monitoredItem))
                    {
                        try
                        {
                            (ServiceResult detachResult, bool detached) = lifecycle.ReleaseSource(
                                context,
                                monitoredItem,
                                boundRevision,
                                RemoveNodeFromComponentCache);
                            if (ServiceResult.IsBad(detachResult))
                            {
                                compensationFailures.Add(new ServiceResultException(detachResult));
                            }
                            else if (detached)
                            {
                                removed = true;
                                source.SetAreEventsMonitored(context, false, true);
                            }
                        }
                        catch (Exception compensationException) when (
                            compensationException is not OutOfMemoryException)
                        {
                            compensationFailures.Add(compensationException);
                        }
                    }
                    else if (!MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? registered) ||
                        !ReferenceEquals(registered, monitoredItem))
                    {
                        // A late provider still owns its old registration after native release or handoff.
                        removed = true;
                    }
                }
                if (removed && boundGeneration is not null)
                {
                    try
                    {
                        await CompensateEventSubscriptionAsync(
                            context, monitoredNode, true).ConfigureAwait(false);
                    }
                    catch (Exception compensationException) when (
                        compensationException is not OutOfMemoryException)
                    {
                        compensationFailures.Add(compensationException);
                        NodeManagerGeneration generation = boundGeneration;
                        generation.RetainSourceRelease(monitoredItem, boundRevision, async _ =>
                        {
                            if (!await HasNewerNativeSourceAsync(
                                monitoredItem, binding, generation, boundRevision).ConfigureAwait(false))
                            {
                                await CompensateEventSubscriptionAsync(context, monitoredNode, true)
                                    .ConfigureAwait(false);
                            }
                        });
                    }
                }
                if (compensationFailures.Count > 0)
                {
                    compensationFailures.Insert(0, ex);
                    throw new AggregateException(
                        "Event monitored-item attachment and compensation both failed.",
                        compensationFailures);
                }
                throw;
            }
        }

        private async ValueTask<ServiceResult> ValidateMonitoredItemForAttachAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            if (!Attributes.IsValid(handle.Node.NodeClass, monitoredItem.AttributeId))
            {
                return StatusCodes.BadAttributeIdInvalid;
            }

            IStoredMonitoredItem storedItem = monitoredItem.ToStorableMonitoredItem();
            ExtensionObject filter = storedItem.OriginalFilter == null
                ? default
                : new ExtensionObject(storedItem.OriginalFilter);
            ValidateMonitoringFilterResult result = await ValidateMonitoringFilterAsync(
                context,
                handle,
                monitoredItem.AttributeId,
                monitoredItem.SamplingInterval,
                monitoredItem.QueueSize,
                filter,
                cancellationToken).ConfigureAwait(false);
            return MonitoredItemFilterValidation.ToAttachResult(result.StatusCode);
        }

        private static bool CanSubscribeToEvents(NodeState source)
        {
            return source switch
            {
                BaseObjectState instance =>
                    (instance.EventNotifier & EventNotifiers.SubscribeToEvents) != 0,
                ViewState view =>
                    (view.EventNotifier & EventNotifiers.SubscribeToEvents) != 0,
                _ => false
            };
        }

        private static bool IsFatalInitialReadError(ServiceResult error)
        {
            return error.StatusCode == StatusCodes.BadAttributeIdInvalid ||
                error.StatusCode == StatusCodes.BadDataEncodingInvalid ||
                error.StatusCode == StatusCodes.BadDataEncodingUnsupported;
        }

        /// <summary>
        /// Gets or sets whether new root notifiers skip attachment to existing event subscriptions.
        /// </summary>
        internal bool SuppressExistingEventSubscriptions
        {
            get => Volatile.Read(ref m_suppressExistingEventSubscriptions);
            set => Volatile.Write(ref m_suppressExistingEventSubscriptions, value);
        }

        /// <summary>
        /// Waits for owned-resource cleanup after an asynchronous disposal request.
        /// </summary>
        /// <returns>The completion of the manager's disposal core and owned-resource cleanup.</returns>
        /// <exception cref="InvalidOperationException">The manager did not start its base disposal.</exception>
        internal ValueTask WaitForDisposalCompletionAsync()
        {
            if (!m_disposed)
            {
                throw new InvalidOperationException(
                    "The node manager did not start its base resource disposal.");
            }
            return new ValueTask(m_disposalCompleted.Task);
        }

        /// <summary>
        /// Gets a snapshot of the removed cross-manager references awaiting reconciliation.
        /// </summary>
        /// <remarks>
        /// Node deletions on other flows may record references concurrently, so callers receive a copy
        /// rather than the live collection.
        /// </remarks>
        internal List<LocalReference> GetRemovedExternalReferences()
        {
            lock (m_removedExternalReferencesLock)
            {
                return [.. m_removedExternalReferences];
            }
        }

        /// <summary>
        /// Retains references removed from a generation that is no longer serving.
        /// </summary>
        internal void RetainRemovedExternalReferences(List<LocalReference> references)
        {
            lock (m_removedExternalReferencesLock)
            {
                foreach (LocalReference reference in references)
                {
                    RecordRemovedExternalReferenceLocked(reference);
                }
            }
        }

        /// <summary>
        /// Clears the removed-reference collection after reconciliation.
        /// </summary>
        internal void ClearRemovedExternalReferences()
        {
            lock (m_removedExternalReferencesLock)
            {
                m_removedExternalReferences.Clear();
            }
        }

        /// <summary>
        /// Replaces the monitored-item manager and disposes the previous manager.
        /// </summary>
        /// <exception cref="ArgumentNullException">The replacement manager is null.</exception>
        internal void ReplaceMonitoredItemManager(
            IMonitoredItemManager monitoredItemManager)
        {
            IMonitoredItemManager replacement = monitoredItemManager ??
                throw new ArgumentNullException(nameof(monitoredItemManager));
            m_monitoredItemManager.Dispose();
            m_monitoredItemManager = replacement;
        }

        /// <summary>
        /// Marks a node for dynamic scaling of event consumer tasks. When a
        /// monitored node is created for a node in this set, the
        /// <see cref="MonitoredNode2"/> will scale its consumer tasks with
        /// the number of event monitored items. The Server node
        /// (<see cref="ObjectIds.Server"/>) is always auto-opted-in.
        /// </summary>
        /// <param name="nodeId">The <see cref="NodeId"/> of the node to opt in.</param>
        /// <param name="enable">
        /// <c>true</c> to opt in (default); <c>false</c> to opt out.
        /// </param>
        /// <exception cref="ArgumentException"></exception>
        protected void AllowMultipleEventConsumers(NodeId nodeId, bool enable = true)
        {
            if (nodeId.IsNull)
            {
                throw new ArgumentException("NodeId must not be null.", nameof(nodeId));
            }
            if (enable)
            {
                MultiConsumerNodeIds[nodeId] = true;
            }
            else
            {
                MultiConsumerNodeIds.Remove(nodeId);
            }
        }

        /// <inheritdoc/>
        public bool IsMultipleEventConsumerNode(NodeId nodeId)
        {
            return MultiConsumerNodeIds.ContainsKey(nodeId);
        }

        /// <summary>
        /// Returns true if the namespace for the node id is one of the namespaces managed by the node manager.
        /// </summary>
        /// <remarks>
        /// It is thread safe to call this method outside the node manager lock.
        /// </remarks>
        /// <param name="nodeId">The node id to check.</param>
        /// <returns>True if the namespace is one of the nodes.</returns>
        protected virtual bool IsNodeIdInNamespace(NodeId nodeId)
        {
            // nulls are never a valid node.
            if (nodeId.IsNull)
            {
                return false;
            }

            // quickly exclude nodes that not in the namespace.
            return m_namespaceIndexes.Contains(nodeId.NamespaceIndex);
        }

        /// <summary>
        /// Returns the handle if it refers to a node of this node manager: an ownership check
        /// of a handle that can come from another node manager (browse continuation points,
        /// metadata, permission and event subscription calls).
        /// </summary>
        /// <remarks>
        /// It is thread safe to call this method outside the node manager lock.
        /// </remarks>
        /// <param name="managerHandle">The handle to check.</param>
        /// <returns>Non-null if the handle belongs to the node manager.</returns>
        protected virtual NodeHandle? IsHandleInNamespace(NodeHandle? managerHandle)
        {
            if (managerHandle is not { } source)
            {
                return null;
            }

            if (!IsNodeIdInNamespace(source.NodeId))
            {
                return null;
            }

            return source;
        }

        /// <summary>
        /// Returns the state object for the specified node if it exists.
        /// </summary>
        public NodeState? Find(NodeId nodeId)
        {
            if (PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
            {
                return node;
            }

            return null;
        }

        /// <summary>
        /// Assigns final instance NodeIds to a subtree before a fluent
        /// builder exposes it for callback wiring, so callbacks keyed by
        /// NodeId stay valid once the node is registered.
        /// </summary>
        /// <remarks>
        /// This pass assigns an id to every node that still lacks one, pulls
        /// namespace-0 nodes into this manager's namespace, and rebases nodes
        /// whose id collides with a type declaration it owns. Together those
        /// cover a subtree materialised with <code>NodeState.Create(...,
        /// assignNodeIds: false)</code>, whose nodes keep their declaration ids.
        /// Which of the two catches such a node depends on where the
        /// declaration lives:
        /// <list type="bullet">
        /// <item>a declaration in a model this manager loaded is in its
        /// <c>PredefinedNodes</c>, so the collision check sees it;</item>
        /// <item>a declaration in namespace 0 - every standard
        /// <c>Opc.Ua.*State</c> - belongs to the server node manager, so
        /// the collision check cannot see it and
        /// <see cref="HasStandardDeclarationNodeId"/> is the only thing that
        /// catches it.</item>
        /// </list>
        /// That second test applies to the root as well as its descendants.
        /// It does not cover a namespace-0 id a caller invented, which stays
        /// an error rather than becoming a silent repair.
        /// Rebasing here rather than at registration is what
        /// keeps the ids the fluent builder hands back final — the same
        /// repair <c>PrepareInstanceNodeIdsForRegistration</c> would
        /// otherwise apply later, silently invalidating them.
        /// It is idempotent: a second call over an already prepared subtree
        /// assigns nothing.
        /// </remarks>
        /// <param name="node">The root of the subtree to prepare.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="node"/> is null.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// The system context carries no NodeId factory.
        /// </exception>
        internal void PrepareAuthoredNodeIdsForRegistration(NodeState node)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }

            if (SystemContext.NodeIdFactory == null)
            {
                throw new InvalidOperationException(
                    "The system context does not provide a NodeId factory.");
            }

            var nodes = new List<NodeState> { node };
            var children = new List<BaseInstanceState>();
            var mappingTable = new Dictionary<NodeId, NodeId>();
            for (int i = 0; i < nodes.Count; i++)
            {
                NodeState candidate = nodes[i];
                if (candidate.NodeId.IsNull ||
                    HasDeclarationNodeIdCollision(candidate) ||
                    HasStandardDeclarationNodeId(candidate))
                {
                    NodeId previousNodeId = SystemContext.AssignInstanceNodeId(candidate);
                    if (!previousNodeId.IsNull &&
                        !candidate.NodeId.IsNull &&
                        previousNodeId != candidate.NodeId)
                    {
                        mappingTable[previousNodeId] = candidate.NodeId;
                    }
                }

                children.Clear();
                candidate.GetChildren(SystemContext, children);
                nodes.AddRange(children);
            }

            if (mappingTable.Count > 0)
            {
                node.UpdateReferenceTargets(SystemContext, mappingTable);
            }
        }

        /// <summary>
        /// Replaces an existing PredefinedNodes entry in place. Used by
        /// runtime upgraders (e.g. <see cref="RoleStateBinding"/>) that
        /// swap a passive child with a typed proxy after the original
        /// nodeset was loaded.
        /// </summary>
        /// <remarks>
        /// The replacement only affects the manager's address-space index.
        /// Parent linkage and child traversal must already be wired up by
        /// the caller via <c>parent.ReplaceChild</c>.
        /// </remarks>
        /// <param name="nodeId">The NodeId whose entry should be replaced.</param>
        /// <param name="node">The replacement node state.</param>
        /// <returns><see langword="true"/> if an existing entry was replaced.</returns>
        internal bool ReplacePredefinedNode(NodeId nodeId, NodeState node)
        {
            if (nodeId.IsNull || node == null)
            {
                return false;
            }
            if (!PredefinedNodes.ContainsKey(nodeId))
            {
                return false;
            }
            NodeState? displaced = PredefinedNodes.AddOrReplace(nodeId, node);
            // event verdicts keep no instance of the event type, so they see the new node only
            // through the address space version. Items bound to this or an earlier replaced
            // instance check their role permissions by NodeId, so a replacement by another
            // instance retires every cached verdict.
            NodeState.InvalidateAddressSpaceVersion();
            if (displaced != null)
            {
                displaced.InvalidatePermissionVerdicts();
                NodeState.InvalidateRolePermissionsCache();
            }
            RefreshComponentCache(nodeId, node);
            return true;
        }

        /// <summary>
        /// Replaces an already registered predefined instance node with a
        /// differently-typed instance (for example a generated subtype) while
        /// preserving the node's identity in the address space.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This is a generic building block for materialising the correct
        /// generated subtype of a well-known instance node whose concrete type
        /// depends on runtime configuration (for example
        /// <c>Server.ServerRedundancy</c>). The caller creates the replacement
        /// via the generated <c>CreateInstanceOf&lt;Type&gt;</c> factory and this
        /// method swaps it into the live address space.
        /// </para>
        /// <para>
        /// The replacement inherits the existing node's <see cref="NodeState.NodeId"/>,
        /// <see cref="NodeState.BrowseName"/>, <see cref="NodeState.SymbolicName"/>,
        /// <see cref="NodeState.DisplayName"/> and
        /// <see cref="BaseInstanceState.ReferenceTypeId"/>. Children shared by both
        /// instances (matched by <see cref="NodeState.BrowseName"/> at any depth)
        /// keep the existing child's NodeId and value, so well-known instance
        /// NodeIds are preserved across the swap. Children that only exist on the
        /// replacement (the subtype-specific members) take their NodeId from
        /// <paramref name="newChildNodeIds"/> when supplied, otherwise a fresh
        /// NodeId is minted via <see cref="New(ISystemContext, NodeState)"/>.
        /// </para>
        /// <para>
        /// The old subtree is removed from and the new subtree added to the
        /// manager's address-space index, and a <c>ModelChange</c> is emitted when
        /// <see cref="ModelChangeEmissionEnabled"/> is <c>true</c> so live clients
        /// observe the change. Use <paramref name="onReplaced"/> to update any
        /// strongly-typed backing slot on the parent (the generated typed child
        /// property setters do not reparent).
        /// </para>
        /// </remarks>
        /// <param name="context">The system context.</param>
        /// <param name="existingNode">The registered predefined instance to replace.</param>
        /// <param name="newInstance">The replacement instance (typically a subtype).</param>
        /// <param name="newChildNodeIds">
        /// Optional well-known NodeIds, keyed by BrowseName, for children that only
        /// exist on <paramref name="newInstance"/>.
        /// </param>
        /// <param name="onReplaced">
        /// Optional callback invoked with <paramref name="newInstance"/> after it is
        /// attached, allowing the caller to update a typed parent slot.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The registered replacement instance.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="existingNode"/> or <paramref name="newInstance"/> is null.
        /// </exception>
        private async ValueTask<BaseInstanceState> ReplaceInstanceCoreAsync(
            ISystemContext context,
            BaseInstanceState existingNode,
            BaseInstanceState newInstance,
            IReadOnlyDictionary<QualifiedName, NodeId>? newChildNodeIds,
            Action<BaseInstanceState>? onReplaced,
            CancellationToken cancellationToken)
        {
            if (existingNode == null)
            {
                throw new ArgumentNullException(nameof(existingNode));
            }
            if (newInstance == null)
            {
                throw new ArgumentNullException(nameof(newInstance));
            }

            NodeId nodeId = existingNode.NodeId;
            NodeId oldTypeDefinition = existingNode.TypeDefinitionId;
            NodeState? parent = existingNode.Parent;

            // preserve the identity of the node in the address space.
            newInstance.NodeId = nodeId;
            newInstance.SymbolicName = existingNode.SymbolicName;
            newInstance.BrowseName = existingNode.BrowseName;
            newInstance.DisplayName = existingNode.DisplayName;
            newInstance.ReferenceTypeId = existingNode.ReferenceTypeId;

            // preserve child NodeIds and values for members shared by both types.
            PreserveChildIdentities(context, existingNode, newInstance, newChildNodeIds);

            // swap the subtree in the address-space index.
            var referencesToRemove = new List<LocalReference>();
            using (new EditCallbackScope(s_editCallback.Value))
            {
                // unlike a plain removal, this one runs its callbacks while the edit gate
                // is held: an edit they make must fail instead of waiting for the gate.
                await RemovePredefinedNodeAsync(context, existingNode, referencesToRemove, cancellationToken)
                    .ConfigureAwait(false);
            }

            parent?.AddChild(newInstance);

            if (await RegisterSubtreeAsync(context, newInstance, PredefinedNodeRegistration.TopLevel, cancellationToken)
                .ConfigureAwait(false) is BaseInstanceState registered)
            {
                newInstance = registered;
            }

            if (onReplaced != null)
            {
                using var callbackScope = new EditCallbackScope(s_editCallback.Value);
                onReplaced(newInstance);
            }

            if (!IsActivatingAddressSpace && ModelChangeEmissionEnabled)
            {
                ModelChangeAggregator.RecordNodeDeleted(nodeId, oldTypeDefinition);
                ModelChangeAggregator.RecordNodeAdded(newInstance.NodeId, newInstance.TypeDefinitionId);
                if (parent != null)
                {
                    ModelChangeAggregator.RecordReferenceAdded(parent.NodeId);
                }
                EmitModelChange(context);
            }

            return newInstance;
        }

        /// <summary>
        /// Copies the NodeId (and, for variables, the value) of every child that
        /// exists on both <paramref name="oldNode"/> and <paramref name="newNode"/>
        /// (matched by BrowseName). Children present only on
        /// <paramref name="newNode"/> receive a NodeId from
        /// <paramref name="newChildNodeIds"/> or a freshly minted one.
        /// </summary>
        private void PreserveChildIdentities(
            ISystemContext context,
            NodeState oldNode,
            NodeState newNode,
            IReadOnlyDictionary<QualifiedName, NodeId>? newChildNodeIds)
        {
            var oldChildren = new List<BaseInstanceState>();
            oldNode.GetChildren(context, oldChildren);

            var oldByName = new Dictionary<QualifiedName, BaseInstanceState>();
            foreach (BaseInstanceState oldChild in oldChildren)
            {
                oldByName[oldChild.BrowseName] = oldChild;
            }

            var newChildren = new List<BaseInstanceState>();
            newNode.GetChildren(context, newChildren);

            foreach (BaseInstanceState newChild in newChildren)
            {
                if (oldByName.TryGetValue(newChild.BrowseName, out BaseInstanceState? oldChild))
                {
                    newChild.NodeId = oldChild.NodeId;
                    if (newChild is BaseVariableState newVariable &&
                        oldChild is BaseVariableState oldVariable)
                    {
                        newVariable.WrappedValue = oldVariable.WrappedValue;
                    }
                    PreserveChildIdentities(context, oldChild, newChild, null);
                }
                else
                {
                    AssignSubtreeNodeIds(context, newChild, newChildNodeIds);
                }
            }
        }

        /// <summary>
        /// Assigns NodeIds to a newly introduced child subtree, preferring the
        /// well-known NodeId supplied in <paramref name="newChildNodeIds"/> and
        /// falling back to a minted NodeId.
        /// </summary>
        private void AssignSubtreeNodeIds(
            ISystemContext context,
            BaseInstanceState node,
            IReadOnlyDictionary<QualifiedName, NodeId>? newChildNodeIds)
        {
            if (newChildNodeIds != null &&
                newChildNodeIds.TryGetValue(node.BrowseName, out NodeId wellKnown) &&
                !wellKnown.IsNull)
            {
                node.NodeId = wellKnown;
            }
            else
            {
                NodeId minted = New(context, node);
                if (!minted.IsNull)
                {
                    node.NodeId = minted;
                }
            }

            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                AssignSubtreeNodeIds(context, child, newChildNodeIds);
            }
        }

        /// <summary>
        /// Deletes a subtree with the normal reference, monitored-item and resource
        /// lifetime handling (the core of <see cref="IAddressSpaceEditor.RemoveNodeAsync(NodeId, RemoveNodeOptions, CancellationToken)"/>).
        /// </summary>
        /// <param name="context">The operation's system context.</param>
        /// <param name="nodeId">The root to remove.</param>
        /// <param name="emitModelChange">
        /// False when a transaction rolls back unpublished staging or emits its own aggregate change.
        /// This does not modify the manager's policy or suppress deletion lifecycle callbacks.
        /// </param>
        /// <param name="cancellationToken">Cancels deletion.</param>
        /// <param name="expected">
        /// When set, the node is removed only while <paramref name="nodeId"/> indexes this instance.
        /// </param>
        /// <returns>Whether the node existed and was removed.</returns>
        private ValueTask<bool> DeleteSubtreeAsync(
            ServerSystemContext context,
            NodeId nodeId,
            bool emitModelChange,
            CancellationToken cancellationToken,
            NodeState? expected = null)
        {
            return CompleteNodeDeletionAsync(
                SystemContext.Copy(context),
                nodeId,
                deleteTargetReferences: true,
                emitModelChange,
                () => DeleteNodeCoreAsync(context, nodeId, notifyAddressSpace: true, cancellationToken, expected));
        }

        /// <summary>
        /// Deletes a subtree for the local address space, which announces the removal itself.
        /// </summary>
        /// <param name="nodeId">The root to remove.</param>
        /// <param name="cancellationToken">Cancels deletion.</param>
        /// <returns>Whether the node existed and was removed.</returns>
        private ValueTask<bool> DeleteNodeFromLocalAddressSpaceAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            ServerSystemContext context = SystemContext;
            return CompleteNodeDeletionAsync(
                SystemContext.Copy(context),
                nodeId,
                deleteTargetReferences: true,
                emitModelChange: true,
                () => DeleteNodeCoreAsync(context, nodeId, notifyAddressSpace: false, cancellationToken));
        }

        private async ValueTask<T> CompleteNodeDeletionAsync<T>(
            ServerSystemContext context,
            NodeId nodeId,
            bool deleteTargetReferences,
            bool emitModelChange,
            Func<ValueTask<T>> delete)
        {
            var changes = new NodeDeletionModelChanges(
                context, nodeId, PredefinedNodes,
                emitModelChange && ModelChangeEmissionEnabled, RequireNodeVersionForModelChange);
            T result = default!;
            Exception? failure = null;
            try
            {
                result = await delete().ConfigureAwait(false);
            }
            catch (Exception deletionFailure) when (deletionFailure is not OutOfMemoryException)
            {
                failure = deletionFailure;
            }
            changes.Complete(failure, deleteTargetReferences, committed =>
            {
                foreach (ModelChangeStructureDataType change in committed)
                {
                    ModelChangeAggregator.Add(change);
                }
                EmitModelChange(context);
            });
            return result;
        }

        private async ValueTask<bool> DeleteNodeCoreAsync(
            ServerSystemContext context,
            NodeId nodeId,
            bool notifyAddressSpace,
            CancellationToken cancellationToken,
            NodeState? expected = null)
        {
            ServerSystemContext contextToUse = SystemContext.Copy(context);

            List<LocalReference> referencesToRemove = notifyAddressSpace
                ? new List<LocalReference>()
                : new UnannouncedRemovalReferences();

            // the lookup runs before the first await; RemovePredefinedNodeAsync removes
            // the captured instance only, so a same-id replacement published while the
            // removal awaits is never deleted.
            if (!PredefinedNodes.TryGetValue(nodeId, out NodeState? node) ||
                (expected != null && !ReferenceEquals(node, expected)))
            {
                return false;
            }

            NodeId parentId = (node as BaseInstanceState)?.Parent?.NodeId ?? default;
            IManagedNodeHost? reservationOwner = Server.TryGetManagedNodeHost();
            var deletedNodes = new List<NodeState>();
            if (reservationOwner is not null)
            {
                CollectSubtree(contextToUse, node, deletedNodes);
            }
            List<NodeState> removedNotifiers = GetSubtreeNotifiers(contextToUse, node);
            IReadOnlyList<MonitoredItemSourceRelease> detachedItems =
                await ReleaseSourcesForNodeDeletionAsync(
                    contextToUse,
                    node,
                    cancellationToken).ConfigureAwait(false);
            try
            {
                try
                {
                    await RemovePredefinedNodeAsync(
                        contextToUse, node!, referencesToRemove, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await RemoveDeletedNotifiersAsync(removedNotifiers).ConfigureAwait(false);
                }
                // Refresh the parent's cached component view so a Browse issued
                // after this runtime delete no longer reflects the removed child.
                await RefreshParentComponentCacheAsync(
                    parentId,
                    cancellationToken).ConfigureAwait(false);

                await RemoveNodeReferencesAsync(referencesToRemove, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                await RestoreSurvivingMonitoredItemsAsync(detachedItems, failure).ConfigureAwait(false);
                throw;
            }

            foreach (MonitoredItemSourceRelease source in detachedItems)
            {
                MonitoredItemBinding.Get(source.Item)
                    .TryInvalidateSource(source.Revision, terminal: false);
            }

            reservationOwner?.ReleaseDeletedManagedNodes(
                this, contextToUse.NamespaceUris, PredefinedNodes, deletedNodes);
            return true;
        }

        /// <summary>
        /// Adds a node and all its descendants to a list, level by level.
        /// </summary>
        private static void CollectSubtree(ISystemContext context, NodeState root, List<NodeState> nodes)
        {
            var children = new List<BaseInstanceState>();
            int next = nodes.Count;
            nodes.Add(root);
            while (next < nodes.Count)
            {
                children.Clear();
                nodes[next++].GetChildren(context, children);
                nodes.AddRange(children);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Defaults to <c>false</c> so that existing node managers do not
        /// accept NodeManagement service requests. A manager opts in with
        /// <see cref="AddressSpaceDefinitionBuilder.AllowNodeManagement"/>, or by
        /// overriding this property.
        /// </remarks>
        public virtual bool AllowNodeManagement => Definition.AllowsNodeManagement;

        /// <inheritdoc/>
        public virtual ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken = default)
        {
            return AddNodeCoreAsync(context, item, cancellationToken);
        }

        /// <summary>
        /// Whether a child of the parent would be nested deeper than <see cref="MaxAddNodesDepth"/>.
        /// </summary>
        private bool ExceedsMaxAddNodesDepth(NodeId parentNodeId)
        {
            uint limit = MaxAddNodesDepth;
            if (limit == 0)
            {
                return false;
            }

            NodeState? ancestor = PredefinedNodes.TryGetValue(parentNodeId, out NodeState? parent) ? parent : null;
            for (uint level = 1; ancestor != null; level++)
            {
                if (level >= limit)
                {
                    return true;
                }
                // a parent of another node manager is not one of the levels.
                ancestor = (ancestor as BaseInstanceState)?.Parent is { } next &&
                    PredefinedNodes.TryGetValue(next.NodeId, out NodeState? indexed) &&
                    ReferenceEquals(indexed, next)
                    ? next
                    : null;
            }
            return false;
        }

        /// <summary>
        /// Validates an AddNodes request and creates its node using the reserved identifier.
        /// </summary>
        private async ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeCoreAsync(
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken)
        {
            if (item == null)
            {
                return (new ServiceResult(StatusCodes.BadNothingToDo), NodeId.Null);
            }

            if (item.BrowseName.IsNull || string.IsNullOrEmpty(item.BrowseName.Name))
            {
                return (new ServiceResult(StatusCodes.BadBrowseNameInvalid), NodeId.Null);
            }

            ServerSystemContext systemContext = SystemContext.Copy(context);

            var parentNodeId = ExpandedNodeId.ToNodeId(item.ParentNodeId, Server.NamespaceUris);
            if (parentNodeId.IsNull)
            {
                return (new ServiceResult(StatusCodes.BadParentNodeIdInvalid), NodeId.Null);
            }

            var typeDefinitionId = ExpandedNodeId.ToNodeId(item.TypeDefinition, Server.NamespaceUris);
            ServiceResult typeDefinitionResult = await ValidateAddNodesTypeDefinitionAsync(
                context,
                item.NodeClass, typeDefinitionId, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(typeDefinitionResult))
            {
                return (typeDefinitionResult, NodeId.Null);
            }

            BaseInstanceState instance;
            try
            {
                instance = CreateInstanceForAddNodes(item, typeDefinitionId);
                await AddMandatoryInstanceDeclarationsAsync(
                    systemContext, instance, instance.TypeDefinitionId, 0, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                return (new ServiceResult(ex), NodeId.Null);
            }

            if (instance is BaseDataVariableState variable)
            {
                ServiceResult attributesResult = await ValidateVariableAttributesAsync(
                    context, item, variable, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(attributesResult))
                {
                    return (attributesResult, NodeId.Null);
                }
            }

            instance.ReferenceTypeId = item.ReferenceTypeId;
            instance.BrowseName = item.BrowseName;
            if (instance.DisplayName.IsNull)
            {
                instance.DisplayName = new LocalizedText(item.BrowseName.Name);
            }

            // Serialize the NodeId and BrowseName checks and reservations with the
            // address space editor, so an add waits for an editor edit in progress and
            // sees its nodes. The gate is left before registration: instance hooks and
            // the owning manager of a remote parent may await (another add, too). From
            // there the reservations keep the identifiers and the BrowseName unique,
            // registration refuses an identifier another node took, and a rollback,
            // like a removal, is not gated.
            using var editLease = new EditLease(await EnterEditAsync(cancellationToken).ConfigureAwait(false));

            // checked under the gate: an edit may have moved or replaced the parent.
            if (ExceedsMaxAddNodesDepth(parentNodeId))
            {
                return (ServiceResult.Create(
                    StatusCodes.BadReferenceNotAllowed,
                    "The node would be nested more than {0} levels deep.",
                    MaxAddNodesDepth), NodeId.Null);
            }

            // Resolve target NodeId: honour caller-supplied NodeId when present and
            // valid, otherwise allocate a fresh one from this manager's namespace.
            //
            // The instance is not linked to its parent yet - that happens after
            // the duplicate-BrowseName check below - so asking a factory to
            // derive an identifier from the node alone would hand two
            // same-named children of different parents the same one, and the
            // second registration would replace the first. The parent identity
            // is therefore passed explicitly, which also covers a parent owned
            // by another NodeManager.
            NodeId newNodeId;
            if (item.RequestedNewNodeId.IsNull)
            {
                newNodeId = AllocateNodeIdForAddNodes(systemContext, instance, parentNodeId);
                if (newNodeId.IsNull)
                {
                    newNodeId = m_nodeIdFactory.NextCounterNodeId();
                }
            }
            else
            {
                newNodeId = ExpandedNodeId.ToNodeId(item.RequestedNewNodeId, Server.NamespaceUris);
                if (newNodeId.IsNull || !IsNodeIdInNamespace(newNodeId))
                {
                    return (new ServiceResult(StatusCodes.BadNodeIdRejected), NodeId.Null);
                }
                if (PredefinedNodes.ContainsKey(newNodeId))
                {
                    return (new ServiceResult(StatusCodes.BadNodeIdExists), NodeId.Null);
                }
            }
            if (newNodeId.IsNull || !IsNodeIdInNamespace(newNodeId))
            {
                return (new ServiceResult(StatusCodes.BadNodeIdRejected), NodeId.Null);
            }
            instance.NodeId = newNodeId;

            // Detect duplicate browse name beneath the parent. For local
            // parents we use the in-memory child list. For cross-NodeManager
            // parents we scan THIS manager's PredefinedNodes for siblings
            // that hold an inverse reference to the same parent — this
            // catches duplicates among nodes created via the SDK in this
            // NodeManager. The BrowseName is reserved beneath the parent first so
            // that concurrent adds of the same name cannot both pass the check.
            // The reservation has the scope of the check: BrowseNames only have to
            // be unique among nodes sharing the same relationship with the parent
            // (Part 4 5.8.2.4), which the cross-NodeManager check tests per
            // ReferenceType; the child list of a local parent keeps BrowseNames
            // unique regardless of the ReferenceType.
            NodeId browseNameReferenceTypeId = PredefinedNodes.ContainsKey(parentNodeId)
                ? NodeId.Null
                : item.ReferenceTypeId;
            (NodeId, QualifiedName, NodeId) browseNameKey =
                (parentNodeId, item.BrowseName, browseNameReferenceTypeId);
            if (!m_addNodesBrowseNameReservations.TryAdd(browseNameKey, 0))
            {
                return (new ServiceResult(StatusCodes.BadBrowseNameDuplicated), NodeId.Null);
            }
            NodeState? parentNode;
            ServiceResult reservation;
            try
            {
                reservation = IsAddNodesBrowseNameDuplicated(
                    systemContext,
                    item,
                    parentNodeId,
                    out parentNode)
                    ? new ServiceResult(StatusCodes.BadBrowseNameDuplicated)
                    : ReserveAddNodesNodeId(
                        ref newNodeId,
                        item.RequestedNewNodeId.IsNull,
                        cancellationToken);
            }
            catch
            {
                m_addNodesBrowseNameReservations.TryRemove(browseNameKey, out _);
                throw;
            }
            if (ServiceResult.IsBad(reservation))
            {
                m_addNodesBrowseNameReservations.TryRemove(browseNameKey, out _);
                return (reservation, NodeId.Null);
            }
            bool committed = false;
            List<NodeId>? reservedChildNodeIds = null;
            try
            {
                instance.NodeId = newNodeId;

                // the Mandatory InstanceDeclarations copied from the type still
                // carry the declaration NodeIds; mint per-instance ones now that
                // the identifier of the new node is final.
                systemContext.AssignInstanceChildNodeIds(instance, NodeId.Null);

                // the child identifiers derive from the root identifier, which the
                // client may choose. Registration would replace any node that already
                // holds one of them, so every one must be free and stays reserved
                // until the add completes, like the root.
                ServiceResult childReservation = ReserveAddNodesChildNodeIds(
                    systemContext,
                    instance,
                    ref reservedChildNodeIds);
                if (ServiceResult.IsBad(childReservation))
                {
                    return (childReservation, NodeId.Null);
                }

                if (parentNode != null)
                {
                    parentNode.AddChild(instance);
                }
                else
                {
                    instance.AddReference(item.ReferenceTypeId, true, parentNodeId);
                }
                editLease.Dispose();

                await RegisterSubtreeAsync(
                    systemContext,
                    instance,
                    PredefinedNodeRegistration.ForAddNodes(newNodeId),
                    cancellationToken).ConfigureAwait(false);

                // Remote parents need an explicit reference added through their owning manager.
                if (parentNode == null)
                {
                    var forward = new List<IReference>
                    {
                        new NodeStateReference(item.ReferenceTypeId, false, instance.NodeId)
                    };
                    await Server.NodeManager.AddReferencesAsync(
                        parentNodeId, forward, cancellationToken).ConfigureAwait(false);
                }

                await RefreshParentComponentCacheAsync(parentNodeId, cancellationToken).ConfigureAwait(false);

                if (ModelChangeEmissionEnabled)
                {
                    ModelChangeAggregator.RecordNodeAdded(instance.NodeId, instance.TypeDefinitionId);
                    ModelChangeAggregator.RecordReferenceAdded(parentNodeId);
                    EmitModelChange(systemContext);
                }

                committed = true;
                return (ServiceResult.Good, instance.NodeId);
            }
            catch (ServiceResultException ex)
            {
                return (new ServiceResult(ex), NodeId.Null);
            }
            finally
            {
                try
                {
                    if (!committed)
                    {
                        var referencesToRemove = new List<LocalReference>();
                        try
                        {
                            // registration may have stopped on an identifier that another
                            // node took after it was reserved; that node is not this add's
                            // to remove, so the rollback only covers what this add indexed.
                            if (PredefinedNodes.TryGetValue(newNodeId, out NodeState? indexedNode) &&
                                ReferenceEquals(indexedNode, instance))
                            {
                                DetachChildrenHeldByOtherNodes(systemContext, indexedNode);
                                List<NodeState> removedNotifiers = GetSubtreeNotifiers(systemContext, indexedNode);
                                IReadOnlyList<MonitoredItemSourceRelease> detachedItems =
                                    await ReleaseSourcesForNodeDeletionAsync(
                                        systemContext, indexedNode, CancellationToken.None).ConfigureAwait(false);
                                try
                                {
                                    await RemovePredefinedNodeAsync(
                                        systemContext, indexedNode, referencesToRemove, CancellationToken.None)
                                        .ConfigureAwait(false);
                                }
                                finally
                                {
                                    foreach (MonitoredItemSourceRelease source in detachedItems)
                                    {
                                        if (!PredefinedNodes.ContainsKey(source.Item.NodeId))
                                        {
                                            MonitoredItemBinding.Get(source.Item).TryInvalidateSource(
                                                source.Revision, terminal: false);
                                        }
                                    }
                                    await RemoveDeletedNotifiersAsync(removedNotifiers).ConfigureAwait(false);
                                }
                            }
                            await RemoveNodeReferencesAsync(referencesToRemove, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            parentNode?.RemoveChild(instance);
                            instance.RemoveReference(item.ReferenceTypeId, true, parentNodeId);
                        }
                    }
                }
                finally
                {
                    m_addNodesReservations.TryRemove(newNodeId, out _);
                    if (reservedChildNodeIds != null)
                    {
                        foreach (NodeId childNodeId in reservedChildNodeIds)
                        {
                            m_addNodesReservations.TryRemove(childNodeId, out _);
                        }
                    }
                    m_addNodesBrowseNameReservations.TryRemove(browseNameKey, out _);
                }
            }
        }

        /// <summary>
        /// Reserves the NodeIds of the descendants of a node that AddNodes is about to
        /// register, refusing the add when one of them is held by an existing node, by
        /// another add in progress or by another node of the same subtree.
        /// </summary>
        /// <param name="systemContext">The system context.</param>
        /// <param name="root">The root of the new subtree; its own NodeId is already reserved.</param>
        /// <param name="reserved">The reserved identifiers, which the caller releases.</param>
        /// <returns><see cref="StatusCodes.Good"/> or <see cref="StatusCodes.BadNodeIdExists"/>.</returns>
        private ServiceResult ReserveAddNodesChildNodeIds(
            ServerSystemContext systemContext,
            NodeState root,
            ref List<NodeId>? reserved)
        {
            var pending = new Stack<NodeState>();
            pending.Push(root);
            var children = new List<BaseInstanceState>();
            while (pending.Count != 0)
            {
                children.Clear();
                pending.Pop().GetChildren(systemContext, children);
                foreach (BaseInstanceState child in children)
                {
                    NodeId childNodeId = child.NodeId;
                    if (!childNodeId.IsNull)
                    {
                        if (childNodeId == root.NodeId ||
                            !m_addNodesReservations.TryAdd(childNodeId, 0))
                        {
                            return StatusCodes.BadNodeIdExists;
                        }
                        (reserved ??= []).Add(childNodeId);

                        // checked after reserving, so that a node registered by
                        // another add between the check and the reservation is seen.
                        if (PredefinedNodes.ContainsKey(childNodeId))
                        {
                            return StatusCodes.BadNodeIdExists;
                        }
                    }
                    pending.Push(child);
                }
            }
            return ServiceResult.Good;
        }

        /// <summary>
        /// Detaches from a subtree that a failed AddNodes is about to roll back every child
        /// whose NodeId is held by a different node, so that removing the subtree and
        /// releasing its monitored sources never touch that node.
        /// </summary>
        /// <param name="systemContext">The system context.</param>
        /// <param name="root">The root of the subtree, indexed by the failed add.</param>
        private void DetachChildrenHeldByOtherNodes(ServerSystemContext systemContext, NodeState root)
        {
            var pending = new Stack<NodeState>();
            pending.Push(root);
            var children = new List<BaseInstanceState>();
            while (pending.Count != 0)
            {
                NodeState node = pending.Pop();
                children.Clear();
                node.GetChildren(systemContext, children);
                foreach (BaseInstanceState child in children)
                {
                    if (PredefinedNodes.TryGetValue(child.NodeId, out NodeState? holder) &&
                        !ReferenceEquals(holder, child))
                    {
                        node.RemoveChild(child);
                        continue;
                    }
                    pending.Push(child);
                }
            }
        }

        /// <summary>
        /// Checks whether a child with the requested BrowseName already exists beneath the parent.
        /// </summary>
        /// <remarks>
        /// For local parents the in-memory child list is used. For cross-NodeManager parents
        /// this manager's PredefinedNodes are scanned for siblings that hold an inverse
        /// reference to the same parent.
        /// </remarks>
        private bool IsAddNodesBrowseNameDuplicated(
            ServerSystemContext systemContext,
            AddNodesItem item,
            NodeId parentNodeId,
            out NodeState? parentNode)
        {
            if (PredefinedNodes.TryGetValue(parentNodeId, out parentNode))
            {
                return parentNode.FindChildWithQualifiedName(systemContext, item.BrowseName) != null;
            }

            foreach (NodeState existing in PredefinedNodes.Values)
            {
                if (existing is BaseInstanceState sibling &&
                    sibling.BrowseName == item.BrowseName &&
                    existing.ReferenceExists(item.ReferenceTypeId, true, parentNodeId))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Reserves an identifier before asynchronous registration, selecting a fresh counter ID
        /// for automatic collisions.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private ServiceResult ReserveAddNodesNodeId(
            ref NodeId nodeId,
            bool serverAssigned,
            CancellationToken cancellationToken)
        {
            HashSet<NodeId>? attempted = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (nodeId.IsNull || !IsNodeIdInNamespace(nodeId))
                {
                    return StatusCodes.BadNodeIdRejected;
                }
                if (!PredefinedNodes.ContainsKey(nodeId) && m_addNodesReservations.TryAdd(nodeId, 0))
                {
                    if (!PredefinedNodes.ContainsKey(nodeId))
                    {
                        return ServiceResult.Good;
                    }
                    m_addNodesReservations.TryRemove(nodeId, out _);
                }
                if (!serverAssigned)
                {
                    return StatusCodes.BadNodeIdExists;
                }

                nodeId = m_nodeIdFactory.NextCounterNodeId();
                cancellationToken.ThrowIfCancellationRequested();
                attempted ??= [];
                if (!attempted.Add(nodeId))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadConfigurationError,
                        "The NodeId factory repeated an occupied identifier while allocating an AddNodes identifier.");
                }
            }
        }

        /// <inheritdoc/>
        public virtual ValueTask<ServiceResult> DeleteNodeAsync(
            OperationContext context,
            DeleteNodesItem item,
            CancellationToken cancellationToken = default)
        {
            return CompleteNodeDeletionAsync(
                SystemContext.Copy(context),
                item == null ? NodeId.Null : item.NodeId,
                item != null && item.DeleteTargetReferences,
                emitModelChange: true,
                () => DeleteNodeCoreAsync(context, item!, cancellationToken));
        }

        private async ValueTask<ServiceResult> DeleteNodeCoreAsync(
            OperationContext context,
            DeleteNodesItem item,
            CancellationToken cancellationToken)
        {
            if (item == null)
            {
                return new ServiceResult(StatusCodes.BadNothingToDo);
            }

            if (item.NodeId.IsNull)
            {
                return new ServiceResult(StatusCodes.BadNodeIdInvalid);
            }

            ServerSystemContext systemContext = SystemContext.Copy(context);

            if (!PredefinedNodes.TryGetValue(item.NodeId, out NodeState? node))
            {
                return new ServiceResult(StatusCodes.BadNodeIdUnknown);
            }

            NodeId parentId = (node as BaseInstanceState)?.Parent?.NodeId ?? default;
            List<NodeState> removedNotifiers = GetSubtreeNotifiers(systemContext, node);
            IReadOnlyList<MonitoredItemSourceRelease> detachedItems =
                await ReleaseSourcesForNodeDeletionAsync(
                    systemContext,
                    node,
                    cancellationToken).ConfigureAwait(false);

            var referencesToRemove = new List<LocalReference>();
            try
            {
                try
                {
                    await RemovePredefinedNodeAsync(
                        systemContext, node!, referencesToRemove, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await RemoveDeletedNotifiersAsync(removedNotifiers).ConfigureAwait(false);
                }
                // Refresh the parent's cached component view so a Browse issued
                // after this runtime delete no longer reflects the removed child.
                await RefreshParentComponentCacheAsync(
                    parentId,
                    cancellationToken).ConfigureAwait(false);

                if (item.DeleteTargetReferences && referencesToRemove.Count > 0)
                {
                    await RemoveNodeReferencesAsync(referencesToRemove, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception failure)
            {
                await RestoreSurvivingMonitoredItemsAsync(detachedItems, failure).ConfigureAwait(false);
                throw;
            }

            foreach (MonitoredItemSourceRelease source in detachedItems)
            {
                MonitoredItemBinding.Get(source.Item)
                    .TryInvalidateSource(source.Revision, terminal: false);
            }

            return ServiceResult.Good;
        }

        private List<NodeState> GetSubtreeNotifiers(ISystemContext context, NodeState node)
        {
            var nodes = new List<NodeState> { node };
            var notifiers = new List<NodeState> { node };
            for (int index = 0; index < nodes.Count; index++)
            {
                NodeState current = nodes[index];
                if (index != 0 && RootNotifiers.ContainsKey(current.NodeId))
                {
                    notifiers.Add(current);
                }
                var children = new List<BaseInstanceState>();
                current.GetChildren(context, children);
                nodes.AddRange(children);
            }
            return notifiers;
        }

        private async ValueTask RemoveDeletedNotifiersAsync(List<NodeState> notifiers)
        {
            List<Exception>? failures = null;
            foreach (NodeState notifier in notifiers)
            {
                if (!PredefinedNodes.ContainsKey(notifier.NodeId))
                {
                    try
                    {
                        await RemoveRootNotifierAsync(notifier, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        (failures ??= []).Add(failure);
                    }
                }
            }
            if (failures != null)
            {
                throw new AggregateException("Root notifier cleanup failed.", failures);
            }
        }

        /// <summary>
        /// Releases sources monitoring a deleted subtree and restores owned incarnations if any release fails.
        /// </summary>
        /// <exception cref="NotSupportedException"></exception>
        private async ValueTask<IReadOnlyList<MonitoredItemSourceRelease>>
            ReleaseSourcesForNodeDeletionAsync(
                ISystemContext context,
                NodeState node,
                CancellationToken cancellationToken)
        {
            var detachedItems = new List<MonitoredItemSourceRelease>();
            Exception? failure = null;
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            IMonitoredItemSourceManager lifecycle;
            IReadOnlyList<IMonitoredItem> monitoredItems;
            using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
            {
                if (m_monitoredItemManager is not IMonitoredItemSourceManager managerLifecycle)
                {
                    if (!MonitoredItems.IsEmpty)
                    {
                        throw new NotSupportedException(
                            "The configured monitored-item manager does not support node deletion.");
                    }
                    return [];
                }
                lifecycle = managerLifecycle;

                var nodeIds = new List<NodeId>();
                var nodes = new List<NodeState> { node };
                for (int ii = 0; ii < nodes.Count; ii++)
                {
                    NodeState current = nodes[ii];
                    nodeIds.Add(current.NodeId);
                    var children = new List<BaseInstanceState>();
                    current.GetChildren(context, children);
                    nodes.AddRange(children);
                }

                monitoredItems = m_monitoredItemManager.CaptureMonitoredItems(nodeIds);
            }
            detachedItems.Capacity = monitoredItems.Count;
            foreach (IMonitoredItem monitoredItem in monitoredItems)
            {
                if (!MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? itemBinding))
                {
                    failure = new NotSupportedException(
                        "The monitored item does not support lifecycle transitions.");
                    break;
                }

                try
                {
                    ServerSystemContext itemContext =
                        SystemContext.Copy(new OperationContext(monitoredItem));
                    long sourceRevision = itemBinding.SourceRevision;
                    ServiceResult result = await ReleaseMonitoredItemSourceAsync(
                        itemContext,
                        monitoredItem,
                        lifecycle,
                        sourceRevision,
                        cancellationToken).ConfigureAwait(false);
                    if (ServiceResult.IsBad(result))
                    {
                        failure = new ServiceResultException(result);
                        break;
                    }
                    detachedItems.Add(new MonitoredItemSourceRelease(monitoredItem, sourceRevision));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failure = ex;
                    break;
                }
            }

            if (failure is not null)
            {
                await RestoreReleasedSourcesAsync(
                    detachedItems,
                    CancellationToken.None).ConfigureAwait(false);
                throw failure;
            }
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);
            return detachedItems;
        }

        private async ValueTask RestoreSurvivingMonitoredItemsAsync(
            IReadOnlyList<MonitoredItemSourceRelease> monitoredItems,
            Exception deletionFailure)
        {
            var survivingItems = new List<MonitoredItemSourceRelease>(monitoredItems.Count);
            foreach (MonitoredItemSourceRelease source in monitoredItems)
            {
                if (PredefinedNodes.ContainsKey(source.Item.NodeId))
                {
                    survivingItems.Add(source);
                }
                else
                {
                    MonitoredItemBinding.Get(source.Item)
                        .TryInvalidateSource(source.Revision, terminal: false);
                }
            }
            try
            {
                await RestoreReleasedSourcesAsync(survivingItems, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception restorationFailure) when (restorationFailure is not OutOfMemoryException)
            {
                throw new AggregateException(
                    "Node deletion and monitored-item restoration failed.", deletionFailure, restorationFailure);
            }
        }

        private async ValueTask RestoreReleasedSourcesAsync(
            List<MonitoredItemSourceRelease> monitoredItems,
            CancellationToken cancellationToken)
        {
            TimeProvider clock = (Server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System;
            List<Exception>? failures = null;
            for (int ii = monitoredItems.Count - 1; ii >= 0; ii--)
            {
                try
                {
                    MonitoredItemSourceRelease source = monitoredItems[ii];
                    if (MonitoredItemBinding.Get(source.Item).SourceRevision != source.Revision)
                    {
                        continue;
                    }
                    using CancellationTokenSource timeout = clock.CreateCancellationTokenSource(TimeSpan.FromSeconds(5));
                    using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                    (ServiceResult result, _) = await AdoptMonitoredItemSourceAsync(
                        source.Item,
                        new MonitoredItemAdoption(source.Revision),
                        cancellationToken: cleanup.Token).ConfigureAwait(false);
                    if (ServiceResult.IsBad(result))
                    {
                        throw new ServiceResultException(result);
                    }
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    (failures ??= []).Add(failure);
                }
            }
            await NotifyValueMonitorsAsync(CancellationToken.None).ConfigureAwait(false);
            if (failures != null)
            {
                throw new AggregateException("Monitored-item restoration failed.", failures);
            }
        }

        /// <inheritdoc/>
        public virtual ValueTask<ServiceResult> AddReferenceAsync(
            OperationContext context,
            AddReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            if (item == null)
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadNothingToDo));
            }

            if (item.SourceNodeId.IsNull)
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadSourceNodeIdInvalid));
            }

            if (item.ReferenceTypeId.IsNull)
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid));
            }

            if (item.TargetNodeId.IsNull)
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadTargetNodeIdInvalid));
            }

            if (!PredefinedNodes.TryGetValue(item.SourceNodeId, out NodeState? source))
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadSourceNodeIdInvalid));
            }

            bool isInverse = !item.IsForward;

            if (!source.AddReferenceIfMissing(item.ReferenceTypeId, isInverse, item.TargetNodeId))
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadDuplicateReferenceNotAllowed));
            }

            // Part 3 5.x/9.32.2: the NodeVersion of the source is updated and a
            // ModelChangeEvent reported whenever one of its References is added.
            if (ModelChangeEmissionEnabled)
            {
                ModelChangeAggregator.RecordReferenceAdded(source.NodeId);
                EmitModelChange(SystemContext.Copy(context));
            }
            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <inheritdoc/>
        public virtual ValueTask<ServiceResult> DeleteReferenceAsync(
            OperationContext context,
            DeleteReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            if (item == null)
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadNothingToDo));
            }

            if (item.SourceNodeId.IsNull)
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadSourceNodeIdInvalid));
            }

            if (item.ReferenceTypeId.IsNull)
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadReferenceTypeIdInvalid));
            }

            if (!PredefinedNodes.TryGetValue(item.SourceNodeId, out NodeState? source))
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadSourceNodeIdInvalid));
            }

            bool isInverse = !item.IsForward;
            bool removed = source.RemoveReference(item.ReferenceTypeId, isInverse, item.TargetNodeId);
            if (!removed)
            {
                return new ValueTask<ServiceResult>(new ServiceResult(StatusCodes.BadNoMatch));
            }

            if (ModelChangeEmissionEnabled)
            {
                ModelChangeAggregator.RecordReferenceDeleted(source.NodeId);
                EmitModelChange(SystemContext.Copy(context));
            }

            return new ValueTask<ServiceResult>(ServiceResult.Good);
        }

        /// <summary>
        /// Creates a NodeState for an <see cref="AddNodesItem"/> based on the
        /// requested node class and any node attributes the caller provided.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// Thrown when the supplied attributes are not valid for the node class
        /// or when the node class is not supported.
        /// </exception>
        /// <summary>
        /// Mints the NodeId for a node added through the AddNodes service.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Derives it from the parent and the browse name, so that two nodes
        /// added under different parents with the same browse name stay
        /// distinct. Two added under the *same* parent with the same browse
        /// name would share one, and are rejected by the duplicate browse-name
        /// check rather than reaching registration.
        /// </para>
        /// <para>
        /// A NodeManager that assigns identifiers by a scheme of its own
        /// overrides this alongside <see cref="New"/>. Note that
        /// <see cref="AllowNodeManagement"/> is false by default, so this runs
        /// only for a NodeManager that opted into the service set.
        /// </para>
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="instance">The node being added, not yet parented.</param>
        /// <param name="parentNodeId">The NodeId of the node's parent.</param>
        /// <returns>The NodeId to give the node.</returns>
        protected virtual NodeId AllocateNodeIdForAddNodes(
            ServerSystemContext context,
            BaseInstanceState instance,
            NodeId parentNodeId)
        {
            // the factory's namespace rather than this NodeManager's first
            // one: a manager whose instance namespace is not its first rebases
            // the factory onto it, and minting into the manager's first would
            // put runtime instances in the model namespace instead.
            return m_nodeIdFactory.CreateChildNodeId(
                parentNodeId,
                instance.BrowseName,
                m_nodeIdFactory.DefaultNamespaceIndex,
                context.NamespaceUris);
        }

        /// <summary>
        /// Gives a node created by AddNodes the Mandatory InstanceDeclarations
        /// of its TypeDefinition (Part 4 5.8.2.1, Part 3 6.4.2).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The declarations are collected from the TypeDefinition and its
        /// supertypes, the most derived declaration of a BrowseName winning
        /// (an overriding InstanceDeclaration replaces the inherited one).
        /// Each Mandatory declaration is copied together with its own
        /// Mandatory descendants; Optional and placeholder declarations, and
        /// nodes without a ModellingRule, are not instantiated. A copied child
        /// is completed from its own TypeDefinition in turn, so a child whose
        /// declaration omits a Mandatory member of its type still gets it.
        /// </para>
        /// <para>
        /// The copies keep the declaration NodeIds; the caller rebases the
        /// subtree onto per-instance NodeIds once the identifier of the new
        /// node is final. Type nodes that are not available as NodeStates are
        /// skipped.
        /// </para>
        /// </remarks>
        private async ValueTask AddMandatoryInstanceDeclarationsAsync(
            ServerSystemContext context,
            NodeState instance,
            NodeId typeDefinitionId,
            int depth,
            CancellationToken cancellationToken)
        {
            if (typeDefinitionId.IsNull || depth > kMaxInstanceDeclarationDepth)
            {
                return;
            }

            var existing = new List<BaseInstanceState>();
            instance.GetChildren(context, existing);
            var browseNames = new HashSet<QualifiedName>();
            foreach (BaseInstanceState child in existing)
            {
                browseNames.Add(child.BrowseName);
            }

            var added = new List<BaseInstanceState>();
            var visitedTypes = new HashSet<NodeId>();
            NodeId typeId = typeDefinitionId;
            while (!typeId.IsNull && visitedTypes.Add(typeId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                NodeState? typeNode = await FindTypeNodeAsync(
                    context.OperationContext, typeId, cancellationToken)
                    .ConfigureAwait(false);
                if (typeNode != null)
                {
                    var declarations = new List<BaseInstanceState>();
                    typeNode.GetChildren(context, declarations);
                    foreach (BaseInstanceState declaration in declarations)
                    {
                        if (declaration.BrowseName.IsNull ||
                            !browseNames.Add(declaration.BrowseName) ||
                            declaration.ModellingRuleId != ObjectIds.ModellingRule_Mandatory)
                        {
                            // the BrowseName is claimed by the instance or by a
                            // more derived declaration even when it is not
                            // Mandatory, so the inherited one is not used.
                            continue;
                        }

                        var copy = (BaseInstanceState)declaration.Clone();
                        PrepareInstanceDeclarationCopy(context, copy);
                        instance.AddChild(copy);
                        added.Add(copy);
                    }
                }

                if (typeId == ObjectTypeIds.BaseObjectType ||
                    typeId == VariableTypeIds.BaseVariableType)
                {
                    break;
                }
                typeId = Server.TypeTree.FindSuperType(typeId);
            }

            // complete every copied node - including the descendants copied
            // with a declaration - from its own TypeDefinition.
            foreach (BaseInstanceState child in added)
            {
                await AddMandatoryInstanceDeclarationsToSubtreeAsync(
                    context, child, depth + 1, cancellationToken).ConfigureAwait(false);
            }
        }

        private async ValueTask AddMandatoryInstanceDeclarationsToSubtreeAsync(
            ServerSystemContext context,
            BaseInstanceState node,
            int depth,
            CancellationToken cancellationToken)
        {
            if (depth > kMaxInstanceDeclarationDepth || node is not (BaseObjectState or BaseVariableState))
            {
                return;
            }

            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            await AddMandatoryInstanceDeclarationsAsync(
                context, node, node.TypeDefinitionId, depth, cancellationToken).ConfigureAwait(false);
            foreach (BaseInstanceState child in children)
            {
                await AddMandatoryInstanceDeclarationsToSubtreeAsync(
                    context, child, depth + 1, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Turns a copy of an InstanceDeclaration into an instance node,
        /// keeping only its Mandatory descendants.
        /// </summary>
        /// <remarks>
        /// The copy is re-parented by <see cref="NodeState.AddChild"/>; the
        /// clones of its descendants are already parented to their copied
        /// parents. The copy still carries the declaration NodeId.
        /// </remarks>
        private static void PrepareInstanceDeclarationCopy(
            ISystemContext context,
            BaseInstanceState copy)
        {
            copy.Handle = null;
            copy.IsPartOfTypeHierarchy = false;
            copy.ModellingRuleId = NodeId.Null;
            if (copy is MethodState method && method.MethodDeclarationId.IsNull)
            {
                method.MethodDeclarationId = copy.NodeId;
            }

            var children = new List<BaseInstanceState>();
            copy.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                bool keep = child.ModellingRuleId == ObjectIds.ModellingRule_Mandatory ||
                    (copy is MethodState &&
                        (child.BrowseName.Name == BrowseNames.InputArguments ||
                            child.BrowseName.Name == BrowseNames.OutputArguments));
                if (!keep)
                {
                    copy.RemoveChild(child);
                    continue;
                }
                PrepareInstanceDeclarationCopy(context, child);
            }
        }

        private const int kMaxInstanceDeclarationDepth = 16;

        private static BaseInstanceState CreateInstanceForAddNodes(
            AddNodesItem item,
            NodeId typeDefinitionId)
        {
            switch (item.NodeClass)
            {
                case NodeClass.Variable:
                {
                    var variable = new BaseDataVariableState(null)
                    {
                        TypeDefinitionId = typeDefinitionId.IsNull
                            ? VariableTypeIds.BaseDataVariableType
                            : typeDefinitionId,
                        AccessLevel = AccessLevels.CurrentReadOrWrite,
                        UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                        DataType = DataTypeIds.BaseDataType,
                        ValueRank = ValueRanks.Scalar
                    };
                    if (!item.NodeAttributes.IsNull)
                    {
                        if (!item.NodeAttributes.TryGetValue(out VariableAttributes? attrs) || attrs == null)
                        {
                            throw new ServiceResultException(StatusCodes.BadNodeAttributesInvalid);
                        }
                        ApplyVariableAttributes(variable, attrs);
                    }
                    return variable;
                }
                case NodeClass.Object:
                {
                    var instance = new BaseObjectState(null)
                    {
                        TypeDefinitionId = typeDefinitionId.IsNull
                            ? ObjectTypeIds.BaseObjectType
                            : typeDefinitionId
                    };
                    if (!item.NodeAttributes.IsNull)
                    {
                        if (!item.NodeAttributes.TryGetValue(out ObjectAttributes? attrs) || attrs == null)
                        {
                            throw new ServiceResultException(StatusCodes.BadNodeAttributesInvalid);
                        }
                        ApplyObjectAttributes(instance, attrs);
                    }
                    return instance;
                }
                default:
                    throw new ServiceResultException(StatusCodes.BadNodeClassInvalid);
            }
        }

        /// <summary>
        /// Checks that the TypeDefinition of an AddNodes item is a known,
        /// concrete type of the matching NodeClass.
        /// </summary>
        /// <remarks>
        /// An abstract type cannot be the TypeDefinition of an instance (Part 3
        /// 5.5.2 and 5.6.5), and an Interface - every subtype of
        /// BaseInterfaceType - shall never be the TargetNode of a
        /// HasTypeDefinition Reference (Part 3 4.10.2). Both are rejected with
        /// Bad_TypeDefinitionInvalid. BaseVariableType is abstract as well, so
        /// a Variable has to use BaseDataVariableType, PropertyType or a
        /// concrete subtype.
        /// </remarks>
        private async ValueTask<ServiceResult> ValidateAddNodesTypeDefinitionAsync(
            OperationContext context,
            NodeClass nodeClass,
            NodeId typeDefinitionId,
            CancellationToken cancellationToken)
        {
            if (nodeClass is not NodeClass.Object and
                not NodeClass.Variable)
            {
                return ServiceResult.Good;
            }

            NodeId expectedBaseTypeId = nodeClass == NodeClass.Object
                ? ObjectTypeIds.BaseObjectType
                : VariableTypeIds.BaseVariableType;

            if (typeDefinitionId.IsNull)
            {
                return new ServiceResult(StatusCodes.BadTypeDefinitionInvalid);
            }

            if (typeDefinitionId == ObjectTypeIds.BaseObjectType)
            {
                return nodeClass == NodeClass.Object
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadTypeDefinitionInvalid);
            }

            // the concrete standard VariableTypes every Variable may use.
            if (typeDefinitionId == VariableTypeIds.BaseDataVariableType ||
                typeDefinitionId == VariableTypeIds.PropertyType)
            {
                return nodeClass == NodeClass.Variable
                    ? ServiceResult.Good
                    : new ServiceResult(StatusCodes.BadTypeDefinitionInvalid);
            }

            // well-known abstract roots, rejected even when the type node is
            // not available as a NodeState to read IsAbstract from.
            if (typeDefinitionId == VariableTypeIds.BaseVariableType ||
                typeDefinitionId == ObjectTypeIds.BaseEventType ||
                typeDefinitionId == ObjectTypeIds.BaseInterfaceType)
            {
                return new ServiceResult(StatusCodes.BadTypeDefinitionInvalid);
            }

            if (!Server.TypeTree.IsKnown(typeDefinitionId) ||
                !Server.TypeTree.IsTypeOf(typeDefinitionId, expectedBaseTypeId))
            {
                return new ServiceResult(StatusCodes.BadTypeDefinitionInvalid);
            }

            if (nodeClass == NodeClass.Object &&
                Server.TypeTree.IsTypeOf(typeDefinitionId, ObjectTypeIds.BaseInterfaceType))
            {
                return new ServiceResult(StatusCodes.BadTypeDefinitionInvalid);
            }

            NodeState? typeNode = await FindTypeNodeAsync(context, typeDefinitionId, cancellationToken)
                .ConfigureAwait(false);
            if (typeNode is BaseTypeState { IsAbstract: true })
            {
                return new ServiceResult(StatusCodes.BadTypeDefinitionInvalid);
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Finds the NodeState of a type, looking in this NodeManager first and
        /// then in the rest of the address space.
        /// </summary>
        private async ValueTask<NodeState?> FindTypeNodeAsync(
            OperationContext? context,
            NodeId typeId,
            CancellationToken cancellationToken)
        {
            if (typeId.IsNull)
            {
                return null;
            }
            if (PredefinedNodes.TryGetValue(typeId, out NodeState? local))
            {
                return local;
            }
            IMasterNodeManager? master = Server.TryGetNodeManager();
            if (master == null)
            {
                return null;
            }
            return await master.ResolveNodeInAddressSpaceAsync(context, typeId, cancellationToken)
                .ConfigureAwait(false);
        }

        private async ValueTask<ServiceResult> ValidateVariableAttributesAsync(
            OperationContext context,
            AddNodesItem item,
            BaseDataVariableState variable,
            CancellationToken cancellationToken)
        {
            NodeId typeDataType = DataTypeIds.BaseDataType;
            int typeValueRank = ValueRanks.Any;
            ArrayOf<uint> typeDimensions = default;
            // the standard concrete types constrain neither DataType nor ValueRank.
            if (variable.TypeDefinitionId != VariableTypeIds.BaseVariableType &&
                variable.TypeDefinitionId != VariableTypeIds.BaseDataVariableType &&
                variable.TypeDefinitionId != VariableTypeIds.PropertyType)
            {
                BaseVariableTypeState? localType = FindPredefinedNode<BaseVariableTypeState>(
                    variable.TypeDefinitionId);
                if (localType != null)
                {
                    typeDataType = localType.DataType;
                    typeValueRank = localType.ValueRank;
                    typeDimensions = localType.ArrayDimensions;
                }
                else
                {
                    (NodeHandle? handle, IAsyncNodeManager? owner) = await Server.NodeManager.ResolveManagerHandleAsync(
                        context, variable.TypeDefinitionId, cancellationToken).ConfigureAwait(false);
                    NodeMetadata? metadata = handle == null || owner == null
                        ? null
                        : await owner.GetNodeMetadataAsync(
                            context, handle, BrowseResultMask.All, cancellationToken).ConfigureAwait(false);
                    if (metadata == null || metadata.NodeClass != NodeClass.VariableType)
                    {
                        return new ServiceResult(StatusCodes.BadTypeDefinitionInvalid);
                    }
                    typeDataType = metadata.DataType;
                    typeValueRank = metadata.ValueRank;
                    typeDimensions = metadata.ArrayDimensions;
                }
            }

            item.NodeAttributes.TryGetValue(out VariableAttributes? attributes);
            uint mask = attributes?.SpecifiedAttributes ?? 0;
            if ((mask & (uint)NodeAttributesMask.DataType) == 0)
            {
                variable.DataType = typeDataType;
            }
            if ((mask & (uint)NodeAttributesMask.ValueRank) == 0)
            {
                variable.ValueRank = typeValueRank;
            }
            if ((mask & (uint)NodeAttributesMask.ArrayDimensions) == 0)
            {
                variable.ArrayDimensions = typeDimensions;
            }

            if (variable.DataType.IsNull ||
                (variable.DataType != DataTypeIds.BaseDataType &&
                    (!Server.TypeTree.IsKnown(variable.DataType) ||
                        !Server.TypeTree.IsTypeOf(variable.DataType, DataTypeIds.BaseDataType))) ||
                !Server.TypeTree.IsTypeOf(variable.DataType, typeDataType) ||
                variable.ValueRank < ValueRanks.ScalarOrOneDimension ||
                !ValueRanks.IsValid(variable.ValueRank, typeValueRank) ||
                (!variable.ArrayDimensions.IsEmpty &&
                    (variable.ValueRank <= 0 || variable.ArrayDimensions.Count != variable.ValueRank)) ||
                double.IsNaN(variable.MinimumSamplingInterval) ||
                double.IsInfinity(variable.MinimumSamplingInterval) ||
                (variable.MinimumSamplingInterval < 0 &&
                    variable.MinimumSamplingInterval != MinimumSamplingIntervals.Indeterminate))
            {
                return new ServiceResult(StatusCodes.BadNodeAttributesInvalid);
            }

            if (!typeDimensions.IsEmpty &&
                !ValueRanks.IsValid(
                    variable.ArrayDimensions.ToArray() ?? [], variable.ValueRank, typeDimensions.ToArray() ?? []))
            {
                return new ServiceResult(StatusCodes.BadNodeAttributesInvalid);
            }
            if ((mask & (uint)NodeAttributesMask.Value) != 0 &&
                (TypeInfo.IsInstanceOfDataType(
                    variable.Value, variable.DataType, variable.ValueRank,
                    Server.NamespaceUris, Server.TypeTree).IsUnknown ||
                    !AreValueDimensionsValid(variable.Value, variable.ArrayDimensions)))
            {
                return new ServiceResult(StatusCodes.BadNodeAttributesInvalid);
            }
            return ServiceResult.Good;
        }

        private static bool AreValueDimensionsValid(Variant value, ArrayOf<uint> maximumDimensions)
        {
            if (maximumDimensions.IsEmpty || value.IsNull)
            {
                return true;
            }
            if (value.TypeInfo.IsScalar)
            {
                // A scalar ByteString is also a valid one-dimensional Byte value.
                return maximumDimensions.Count == 1 &&
                    value.TryGetValue(out ByteString bytes) &&
                    (maximumDimensions[0] == 0 || bytes.Length <= maximumDimensions[0]);
            }
            return value.TypeInfo.BuiltInType switch
            {
                BuiltInType.Boolean => AreValueDimensionsValid<bool>(value, maximumDimensions),
                BuiltInType.SByte => AreValueDimensionsValid<sbyte>(value, maximumDimensions),
                BuiltInType.Byte => AreValueDimensionsValid<byte>(value, maximumDimensions),
                BuiltInType.Int16 => AreValueDimensionsValid<short>(value, maximumDimensions),
                BuiltInType.UInt16 => AreValueDimensionsValid<ushort>(value, maximumDimensions),
                BuiltInType.Int32 => AreValueDimensionsValid<int>(value, maximumDimensions),
                BuiltInType.UInt32 => AreValueDimensionsValid<uint>(value, maximumDimensions),
                BuiltInType.Int64 => AreValueDimensionsValid<long>(value, maximumDimensions),
                BuiltInType.UInt64 => AreValueDimensionsValid<ulong>(value, maximumDimensions),
                BuiltInType.Float => AreValueDimensionsValid<float>(value, maximumDimensions),
                BuiltInType.Double => AreValueDimensionsValid<double>(value, maximumDimensions),
                BuiltInType.String => AreValueDimensionsValid<string>(value, maximumDimensions),
                BuiltInType.DateTime => AreValueDimensionsValid<DateTimeUtc>(value, maximumDimensions),
                BuiltInType.Guid => AreValueDimensionsValid<Uuid>(value, maximumDimensions),
                BuiltInType.ByteString => AreValueDimensionsValid<ByteString>(value, maximumDimensions),
                BuiltInType.XmlElement => AreValueDimensionsValid<XmlElement>(value, maximumDimensions),
                BuiltInType.NodeId => AreValueDimensionsValid<NodeId>(value, maximumDimensions),
                BuiltInType.ExpandedNodeId => AreValueDimensionsValid<ExpandedNodeId>(value, maximumDimensions),
                BuiltInType.StatusCode => AreValueDimensionsValid<StatusCode>(value, maximumDimensions),
                BuiltInType.QualifiedName => AreValueDimensionsValid<QualifiedName>(value, maximumDimensions),
                BuiltInType.LocalizedText => AreValueDimensionsValid<LocalizedText>(value, maximumDimensions),
                BuiltInType.ExtensionObject => AreValueDimensionsValid<ExtensionObject>(value, maximumDimensions),
                BuiltInType.DataValue => AreValueDimensionsValid<DataValue>(value, maximumDimensions),
                BuiltInType.Variant => AreValueDimensionsValid<Variant>(value, maximumDimensions),
                BuiltInType.Enumeration => AreValueDimensionsValid<EnumValue>(value, maximumDimensions),
                _ => false
            };
        }

        private static bool AreValueDimensionsValid<T>(Variant value, ArrayOf<uint> maximumDimensions)
        {
            BuiltInType builtInType = value.TypeInfo.BuiltInType;
            if (value.TryGetArray(out ArrayOf<T> array, builtInType))
            {
                return maximumDimensions.Count == 1 &&
                    (maximumDimensions[0] == 0 || array.Count <= maximumDimensions[0]);
            }
            if (!value.TryGetMatrix(out MatrixOf<T> matrix, builtInType))
            {
                return false;
            }
            if (matrix.IsNull)
            {
                return true;
            }
            int[] dimensions = matrix.Dimensions;
            if (dimensions.Length != maximumDimensions.Count)
            {
                return false;
            }
            for (int ii = 0; ii < dimensions.Length; ii++)
            {
                if (maximumDimensions[ii] != 0 && dimensions[ii] > maximumDimensions[ii])
                {
                    return false;
                }
            }
            return true;
        }

        private static void ApplyVariableAttributes(
            BaseDataVariableState variable,
            VariableAttributes attributes)
        {
            uint mask = attributes.SpecifiedAttributes;
            if ((mask & (uint)NodeAttributesMask.DisplayName) != 0 && !attributes.DisplayName.IsNull)
            {
                variable.DisplayName = attributes.DisplayName;
            }
            if ((mask & (uint)NodeAttributesMask.Description) != 0 && !attributes.Description.IsNull)
            {
                variable.Description = attributes.Description;
            }
            if ((mask & (uint)NodeAttributesMask.DataType) != 0)
            {
                variable.DataType = attributes.DataType;
            }
            if ((mask & (uint)NodeAttributesMask.ValueRank) != 0)
            {
                variable.ValueRank = attributes.ValueRank;
            }
            if ((mask & (uint)NodeAttributesMask.ArrayDimensions) != 0)
            {
                variable.ArrayDimensions = attributes.ArrayDimensions;
            }
            if ((mask & (uint)NodeAttributesMask.AccessLevel) != 0)
            {
                variable.AccessLevel = attributes.AccessLevel;
            }
            if ((mask & (uint)NodeAttributesMask.UserAccessLevel) != 0)
            {
                variable.UserAccessLevel = attributes.UserAccessLevel;
            }
            if ((mask & (uint)NodeAttributesMask.Historizing) != 0)
            {
                variable.Historizing = attributes.Historizing;
            }
            if ((mask & (uint)NodeAttributesMask.MinimumSamplingInterval) != 0)
            {
                variable.MinimumSamplingInterval = attributes.MinimumSamplingInterval;
            }
            if ((mask & (uint)NodeAttributesMask.Value) != 0)
            {
                variable.Value = attributes.Value;
            }
        }

        private static void ApplyObjectAttributes(
            BaseObjectState instance,
            ObjectAttributes attributes)
        {
            uint mask = attributes.SpecifiedAttributes;
            if ((mask & (uint)NodeAttributesMask.DisplayName) != 0 && !attributes.DisplayName.IsNull)
            {
                instance.DisplayName = attributes.DisplayName;
            }
            if ((mask & (uint)NodeAttributesMask.Description) != 0 && !attributes.Description.IsNull)
            {
                instance.Description = attributes.Description;
            }
            if ((mask & (uint)NodeAttributesMask.EventNotifier) != 0)
            {
                instance.EventNotifier = attributes.EventNotifier;
            }
        }

        /// <summary>
        /// Returns the namespaces used by the node manager.
        /// </summary>
        /// <remarks>
        /// All NodeIds exposed by the node manager must be qualified by a namespace URI. This property
        /// returns the URIs used by the node manager. In this example all NodeIds use a single URI.
        /// </remarks>
        /// <exception cref="ArgumentNullException">The value set is <c>null</c>.</exception>
        public virtual IEnumerable<string> NamespaceUris
        {
            get => m_namespaceUris!;
#if NET5_0_OR_GREATER
            [Obsolete(AddressSpaceDeprecation.SetNamespaces,
                DiagnosticId = AddressSpaceDeprecation.DiagnosticId,
                UrlFormat = AddressSpaceDeprecation.UrlFormat)]
#else
            [Obsolete(AddressSpaceDeprecation.SetNamespaces)]
#endif
            protected set => ReplaceNamespaces([.. value ?? throw new ArgumentNullException(nameof(value))]);
        }

        /// <summary>
        /// Called after a node and its children are indexed.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Runs once per node of a registered subtree, children before their parent,
        /// for every registration: activation, the <see cref="IAddressSpaceEditor"/>
        /// (async and sync) and the AddNodes service. Override it for work that must
        /// follow every registration, such as raising per-node lifecycle notifications.
        /// </para>
        /// <para>
        /// An observer: it is synchronous because the synchronous editor can run while
        /// a caller holds a lock. Keep it short, do not call back into the server and
        /// do not edit the address space from it.
        /// </para>
        /// </remarks>
        /// <param name="context">The system context of the registration.</param>
        /// <param name="node">The indexed node, after any instance-hook replacement.</param>
        protected virtual void OnPredefinedNodeAdded(ISystemContext context, NodeState node)
        {
        }

        /// <summary>
        /// Registers a node and its children: assigns missing or colliding instance
        /// NodeIds, completes the create lifecycle, runs the instance hooks, indexes
        /// the node, registers the children and raises
        /// <see cref="OnPredefinedNodeAdded"/>. The one registration pipeline behind
        /// activation, the editor and the AddNodes service.
        /// </summary>
        /// <param name="context">The system context of the registration.</param>
        /// <param name="node">The node subtree to register.</param>
        /// <param name="registration">The registration the node is part of.</param>
        /// <param name="cancellationToken">Cancels the registration.</param>
        /// <param name="addition">Records what the registration changes, for a caller that rolls it back.</param>
        /// <returns>The registered node: <paramref name="node"/> or its replacement by an instance hook.</returns>
        internal async ValueTask<NodeState> RegisterSubtreeAsync(
            ISystemContext context,
            NodeState node,
            PredefinedNodeRegistration registration,
            CancellationToken cancellationToken,
            SubtreeAddition? addition = null)
        {
            NodeState activeRoot = await IndexForRegistrationAsync(
                context, node, registration, addition, cancellationToken).ConfigureAwait(false);

            // a node is completed after its descendants: it stays in the list of pending
            // nodes, marked as indexed, below its children.
            var children = new List<BaseInstanceState>();
            activeRoot.GetChildren(context, children);
            if (children.Count > 0)
            {
                PredefinedNodeRegistration childRegistration = registration.ForChild();
                var pending = new Stack<(NodeState Node, bool IsIndexed)>();
                PushChildrenForRegistration(activeRoot, children, pending);
                while (pending.Count > 0)
                {
                    (NodeState Node, bool IsIndexed) next = pending.Pop();
                    NodeState activeNode = next.Node;
                    if (!next.IsIndexed)
                    {
                        activeNode = await IndexForRegistrationAsync(
                            context, next.Node, childRegistration, addition, cancellationToken)
                            .ConfigureAwait(false);
                        children.Clear();
                        activeNode.GetChildren(context, children);
                        if (children.Count > 0)
                        {
                            pending.Push((activeNode, true));
                            PushChildrenForRegistration(activeNode, children, pending);
                            continue;
                        }
                    }
                    await CompleteRegistrationAsync(context, activeNode, childRegistration, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            await CompleteRegistrationAsync(context, activeRoot, registration, cancellationToken)
                .ConfigureAwait(false);
            return activeRoot;
        }

        /// <summary>
        /// Adds the children of a registered node to the pending nodes of a registration, so
        /// that the first child is registered next.
        /// </summary>
        private static void PushChildrenForRegistration(
            NodeState parent,
            List<BaseInstanceState> children,
            Stack<(NodeState Node, bool IsIndexed)> pending)
        {
            for (int ii = children.Count - 1; ii >= 0; ii--)
            {
                // Propagate type hierarchy flag from parent to children
                if (parent.IsPartOfTypeHierarchy)
                {
                    children[ii].IsPartOfTypeHierarchy = true;
                }
                pending.Push((children[ii], false));
            }
        }

        /// <summary>
        /// The part of <see cref="RegisterSubtreeAsync"/> that runs for a node before its
        /// children are registered.
        /// </summary>
        /// <returns>The indexed node: <paramref name="node"/> or its replacement by an instance hook.</returns>
        private async ValueTask<NodeState> IndexForRegistrationAsync(
            ISystemContext context,
            NodeState node,
            PredefinedNodeRegistration registration,
            SubtreeAddition? addition,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            PrepareInstanceNodeIdsForRegistration(context, node);
            CompleteLifecycleForRegistration(context, node, cancellationToken);
            NodeState? parent = (node as BaseInstanceState)?.Parent;
            NodeState activeNode = await ApplyInstanceHooksAsync(context, node, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(activeNode, node))
            {
                addition?.RecordReplacement(node, parent, activeNode);
                PrepareInstanceNodeIdsForRegistration(context, activeNode);
                CompleteLifecycleForRegistration(context, activeNode, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            using (await BorrowSuperTypeAsync(activeNode, cancellationToken).ConfigureAwait(false))
            {
                addition?.RecordIndexing(activeNode, Find(activeNode.NodeId));
                IndexPredefinedNode(activeNode, registration.ReservedNodeId);
            }
            return activeNode;
        }

        /// <summary>
        /// Adds the supertype of a type to the type tree when a raw provider has it: the type tree
        /// accepts only a type whose supertype it knows.
        /// </summary>
        /// <returns>
        /// Keeps the supertype in the type tree until it is disposed: do that once the type is
        /// registered. Null when there is nothing to keep.
        /// </returns>
        private async ValueTask<IDisposable?> BorrowSuperTypeAsync(NodeState node, CancellationToken cancellationToken)
        {
            if (node is not BaseTypeState type)
            {
                return null;
            }
            // the supertypes of this node manager are registered with the type.
            for (int depth = 0;
                depth < ProviderTypeHierarchy.MaxDepth && FindUnknownSuperType(type) is { } superType;
                depth++)
            {
                type = superType;
            }
            return type.SuperTypeId.IsNull
                ? null
                : await ProviderTypeHierarchy
                    .AddToTypeTreeAsync(Server, type.SuperTypeId, cancellationToken)
                    .ConfigureAwait(false);
        }

        /// <summary>
        /// The part of <see cref="RegisterSubtreeAsync"/> that runs for a node after its
        /// children are registered.
        /// </summary>
        private async ValueTask CompleteRegistrationAsync(
            ISystemContext context,
            NodeState activeNode,
            PredefinedNodeRegistration registration,
            CancellationToken cancellationToken)
        {
            if (NodeManagerGenerationRegistry.Of(Server).GetHost(this, out _) is { } recovery)
            {
                await recovery.ResolveUnresolvedSourcesAsync(
                    this,
                    [activeNode.NodeId],
                    cancellationToken).ConfigureAwait(false);
            }

            if (registration.NotifiesAddressSpace)
            {
                m_localAddressSpace?.NotifyAdded(activeNode);
            }
            RaisePredefinedNodeAdded(context, activeNode);
        }

        private void RaisePredefinedNodeAdded(ISystemContext context, NodeState activeNode)
        {
            using var callbackScope = new EditCallbackScope(s_editCallback.Value);
            OnPredefinedNodeAdded(context, activeNode);
        }

        /// <summary>
        /// Completes the create lifecycle of a node that was not created yet. Its create
        /// callbacks run inside the edit, so an edit they make is rejected.
        /// </summary>
        private void CompleteLifecycleForRegistration(
            ISystemContext context,
            NodeState node,
            CancellationToken cancellationToken)
        {
            if (node.IsCreated)
            {
                return;
            }
            using var callbackScope = new EditCallbackScope(s_editCallback.Value);
            NodeStateLifecycle.CompleteForRegistration(context, node, m_logger, cancellationToken);
        }

        private void PrepareInstanceNodeIdsForRegistration(
            ISystemContext context,
            NodeState node)
        {
            if (context.NodeIdFactory == null ||
                node is not BaseInstanceState instance ||
                node.IsPartOfTypeHierarchy)
            {
                return;
            }

            bool rootCollision = HasDeclarationNodeIdCollision(node);
            if (!rootCollision && !node.NodeId.IsNull && node.NodeId.NamespaceIndex == 0)
            {
                return;
            }

            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            bool requiresRebase = rootCollision ||
                node.NodeId.IsNull ||
                children.Any(child =>
                    child.NodeId.IsNull ||
                    (IsNodeIdInNamespace(node.NodeId) &&
                        !IsNodeIdInNamespace(child.NodeId)) ||
                    HasDeclarationNodeIdCollision(child));
            if (!requiresRebase)
            {
                return;
            }

            var subtree = new List<NodeState> { node };
            var mappingTable = new Dictionary<NodeId, NodeId>();
            for (int ii = 0; ii < subtree.Count; ii++)
            {
                NodeState candidate = subtree[ii];
                if (candidate.IsPartOfTypeHierarchy)
                {
                    continue;
                }

                if (RequiresInstanceNodeIdRepair(candidate))
                {
                    if (!candidate.NodeId.IsNull)
                    {
                        PredefinedNodes.TryRemove(candidate.NodeId, candidate);
                    }

                    NodeId previousNodeId = context.AssignInstanceNodeId(candidate);
                    if (!previousNodeId.IsNull &&
                        !candidate.NodeId.IsNull &&
                        !previousNodeId.Equals(candidate.NodeId))
                    {
                        mappingTable[previousNodeId] = candidate.NodeId;
                    }
                }

                children.Clear();
                candidate.GetChildren(context, children);
                subtree.AddRange(children);
            }

            if (mappingTable.Count > 0)
            {
                (instance.Parent ?? node).UpdateReferenceTargets(context, mappingTable);
            }
        }

        private bool RequiresInstanceNodeIdRepair(NodeState node)
        {
            return !node.IsPartOfTypeHierarchy &&
                (node.NodeId.IsNull ||
                    !IsNodeIdInNamespace(node.NodeId) ||
                    HasDeclarationNodeIdCollision(node));
        }

        /// <summary>
        /// Whether the node carries a namespace-0 identifier it inherited
        /// from a standard type declaration rather than one a caller chose.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A subtree materialised from a standard <c>Opc.Ua.*State</c> keeps
        /// that type's declaration ids. They live in namespace 0, so they
        /// belong to the server node manager and
        /// <see cref="HasDeclarationNodeIdCollision"/> - which looks in this
        /// manager's <c>PredefinedNodes</c> - structurally cannot see them.
        /// This is the only thing that catches them, on the root as much as
        /// on its descendants.
        /// </para>
        /// <para>
        /// Every node OPC UA defines in namespace 0 has a numeric identifier,
        /// so a namespace-0 identifier of any other kind cannot be a
        /// declaration. That is a caller naming a namespace it does not own,
        /// which <c>ValidateAuthoredNodeId</c> reports rather than silently
        /// repairing - the two look alike here but are opposite mistakes, and
        /// only one of them is the caller's.
        /// </para>
        /// </remarks>
        private static bool HasStandardDeclarationNodeId(NodeState node)
        {
            return !node.NodeId.IsNull &&
                node.NodeId.NamespaceIndex == 0 &&
                node.NodeId.IdType == IdType.Numeric;
        }

        private bool HasDeclarationNodeIdCollision(NodeState node)
        {
            return !node.NodeId.IsNull &&
                PredefinedNodes.TryGetValue(node.NodeId, out NodeState? indexedNode) &&
                !ReferenceEquals(indexedNode, node) &&
                indexedNode.IsPartOfTypeHierarchy &&
                !node.IsPartOfTypeHierarchy;
        }

        internal void AddExternalParentReferenceIfNeeded(
            ISystemContext context,
            NodeState node,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            if (node is not BaseInstanceState instance ||
                instance.Parent == null ||
                instance.Parent.NodeId.IsNull)
            {
                return;
            }

            NodeId referenceTypeId = instance.ReferenceTypeId.IsNull
                ? ReferenceTypeIds.HasComponent
                : instance.ReferenceTypeId;
            instance.ReferenceTypeId = referenceTypeId;

            if (externalReferences.TryGetValue(
                    instance.Parent.NodeId,
                    out IList<IReference>? references) &&
                references.Any(reference =>
                    reference.ReferenceTypeId == referenceTypeId &&
                    !reference.IsInverse &&
                    !reference.TargetId.IsAbsolute &&
                    ExpandedNodeId.ToNodeId(
                        reference.TargetId,
                        context.NamespaceUris) == node.NodeId))
            {
                return;
            }

            AddExternalReference(
                instance.Parent.NodeId,
                referenceTypeId,
                false,
                node.NodeId,
                externalReferences);
        }

        /// <summary>
        /// Synchronous form of <see cref="RegisterSubtreeAsync"/>, used by
        /// <see cref="IAddressSpaceEditor.AddNode"/>. Instance hooks must complete
        /// synchronously, and the resolution of monitored-item sources that other
        /// node managers left pending is skipped. Registration is idempotent.
        /// </summary>
        /// <param name="context">The system context of the registration.</param>
        /// <param name="node">The node subtree to register.</param>
        /// <param name="addition">Records what the registration changes, for the rollback.</param>
        /// <returns>The registered node: <paramref name="node"/> or its replacement by an instance hook.</returns>
        private NodeState RegisterSubtree(ISystemContext context, NodeState node, SubtreeAddition addition)
        {
            NodeState activeRoot = IndexForRegistration(context, node, addition);

            var children = new List<BaseInstanceState>();
            activeRoot.GetChildren(context, children);
            if (children.Count > 0)
            {
                var pending = new Stack<(NodeState Node, bool IsIndexed)>();
                PushChildrenForRegistration(activeRoot, children, pending);
                while (pending.Count > 0)
                {
                    (NodeState Node, bool IsIndexed) next = pending.Pop();
                    NodeState activeNode = next.Node;
                    if (!next.IsIndexed)
                    {
                        activeNode = IndexForRegistration(context, next.Node, addition);
                        children.Clear();
                        activeNode.GetChildren(context, children);
                        if (children.Count > 0)
                        {
                            pending.Push((activeNode, true));
                            PushChildrenForRegistration(activeNode, children, pending);
                            continue;
                        }
                    }
                    RaisePredefinedNodeAdded(context, activeNode);
                }
            }

            RaisePredefinedNodeAdded(context, activeRoot);
            return activeRoot;
        }

        /// <summary>
        /// Synchronous form of <see cref="IndexForRegistrationAsync"/>.
        /// </summary>
        private NodeState IndexForRegistration(ISystemContext context, NodeState node, SubtreeAddition addition)
        {
            PrepareInstanceNodeIdsForRegistration(context, node);
            CompleteLifecycleForRegistration(context, node, CancellationToken.None);
            NodeState? parent = (node as BaseInstanceState)?.Parent;
            NodeState activeNode = ApplyInstanceHooks(context, node);
            if (!ReferenceEquals(activeNode, node))
            {
                addition.RecordReplacement(node, parent, activeNode);
                PrepareInstanceNodeIdsForRegistration(context, activeNode);
                CompleteLifecycleForRegistration(context, activeNode, CancellationToken.None);
            }
            addition.RecordIndexing(activeNode, Find(activeNode.NodeId));
            IndexPredefinedNode(activeNode, NodeId.Null);
            return activeNode;
        }

        /// <summary>
        /// Indexes one node ahead of the registration of its subtree, for the 2.0.3
        /// migration shim: its per-node hooks look up the node and its parents before
        /// the subtree is added. Adding the subtree indexes the node again.
        /// </summary>
        /// <param name="context">The system context of the registration.</param>
        /// <param name="node">The node to index, without its children.</param>
        internal void IndexNodeAhead(ISystemContext context, NodeState node)
        {
            PrepareInstanceNodeIdsForRegistration(context, node);
            if (!node.NodeId.IsNull)
            {
                IndexPredefinedNode(node, NodeId.Null);
            }
        }

        /// <summary>
        /// Indexes a single (already behaviour-resolved) node into the
        /// <see cref="PredefinedNodes"/> table, the type tree, and the
        /// root-notifier set. Shared by the asynchronous and synchronous
        /// registration paths.
        /// </summary>
        /// <param name="activeNode">The node to index.</param>
        /// <param name="reservedNodeId">
        /// The NodeId an AddNodes request reserved for the subtree, or null when indexing may
        /// replace an existing node.
        /// </param>
        /// <exception cref="ServiceResultException"></exception>
        private void IndexPredefinedNode(NodeState activeNode, NodeId reservedNodeId)
        {
            if (Server is INodeIdFactoryProvider { NodeIdFactory: INodeIdFactoryPolicy policy })
            {
                policy.ValidateRegistration(
                    SystemContext, activeNode, this is IServerNodeManager);
            }

            // assign a default value to any variable in namespace 0
            if (activeNode is BaseVariableState nodeStateVar &&
                nodeStateVar.NodeId.NamespaceIndex == 0 &&
                nodeStateVar.Value.IsNull)
            {
                nodeStateVar.Value = TypeInfo.GetDefaultVariantValue(
                    nodeStateVar.DataType,
                    nodeStateVar.ValueRank,
                    Server.TypeTree);
            }

            NodeState? displaced = null;
            if (Server.TryGetManagedNodeHost() is { } managedNodes)
            {
                displaced = managedNodes.IndexManagedNode(this, SystemContext.NamespaceUris, PredefinedNodes, activeNode, reservedNodeId);
            }
            else if (!reservedNodeId.IsNull)
            {
                // a subtree added by AddNodes never replaces a node: its identifiers
                // derive from a NodeId the client may choose.
                if (!PredefinedNodes.TryAdd(activeNode.NodeId, activeNode) &&
                    (reservedNodeId == activeNode.NodeId ||
                        !PredefinedNodes.TryGetValue(activeNode.NodeId, out NodeState? existing) ||
                        !ReferenceEquals(existing, activeNode)))
                {
                    throw new ServiceResultException(StatusCodes.BadNodeIdExists);
                }
            }
            else
            {
                displaced = PredefinedNodes.AddOrReplace(activeNode.NodeId, activeNode);
            }

            // the NodeId may have been unknown, and an event verdict cached for an unknown event
            // type passed the role check: the node's permissions (initialized, not set, when a
            // generated factory built it) now apply.
            NodeState.InvalidateAddressSpaceVersion();

            // verdicts of data-change and sampled items are kept per instance, but an item that stays
            // bound to an instance replaced earlier checks its role permissions on whatever instance
            // the NodeId resolves to now: a replacement by another instance (rare, unlike
            // registering a new NodeId) therefore retires every cached verdict.
            if (displaced != null)
            {
                displaced.InvalidatePermissionVerdicts();
                NodeState.InvalidateRolePermissionsCache();
            }

            // Keep any cached component view pointing at the current instance
            // when a node is re-registered/replaced at runtime.
            RefreshComponentCache(activeNode.NodeId, activeNode);

            if (activeNode is BaseTypeState type)
            {
                AddTypesToTypeTree(type);
            }

            // update the root notifiers.
            if (RootNotifiers.TryGetValue(activeNode.NodeId, out NodeState? _))
            {
                RootNotifiers[activeNode.NodeId] = activeNode;

                // need to prevent recursion with the server object.
                if (activeNode.NodeId != ObjectIds.Server)
                {
                    activeNode.OnReportEventAsync = OnReportEventAsync;

                    activeNode.AddReferenceIfMissing(
                        ReferenceTypeIds.HasNotifier,
                        true,
                        ObjectIds.Server);
                }
            }
        }

        /// <summary>
        /// Removes a node and its descendants from the index and collects the references that
        /// other nodes hold to them. A node is completed after its descendants.
        /// </summary>
        internal async ValueTask RemovePredefinedNodeAsync(
            ISystemContext context,
            NodeState node,
            List<LocalReference> referencesToRemove,
            CancellationToken cancellationToken = default)
        {
            var children = new List<BaseInstanceState>();
            var pending = new Stack<PredefinedNodeRemoval>();
            pending.Push(new PredefinedNodeRemoval(node));
            while (pending.Count > 0)
            {
                PredefinedNodeRemoval removal = pending.Pop();
                if (removal.TypeTree == null)
                {
                    removal = await UnindexPredefinedNodeAsync(context, removal.Node, cancellationToken)
                        .ConfigureAwait(false);
                    if (removal.TypeTree == null)
                    {
                        // not (or no longer) indexed: its children are left alone.
                        continue;
                    }

                    children.Clear();
                    removal.Node.GetChildren(context, children);
                    if (children.Count > 0)
                    {
                        pending.Push(removal);
                        for (int ii = 0; ii < children.Count; ii++)
                        {
                            removal.Node.RemoveChild(children[ii]);
                        }
                        for (int ii = children.Count - 1; ii >= 0; ii--)
                        {
                            pending.Push(new PredefinedNodeRemoval(children[ii]));
                        }
                        continue;
                    }
                }

                await CompletePredefinedNodeRemovalAsync(context, removal, referencesToRemove, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A node whose removal is pending, with the state captured when it left the index.
        /// </summary>
        /// <param name="Node">The node to remove.</param>
        /// <param name="TypeTree">The type tree of the removal, or null while the node is indexed.</param>
        /// <param name="RegistrationVersion">The version of the type registration, 0 for an instance.</param>
        /// <param name="StagingServer">The staging server of the node manager, if any.</param>
        /// <param name="WasServing">Whether the node manager served requests.</param>
        /// <param name="RetainedParent">The parent the node was removed from.</param>
        private readonly record struct PredefinedNodeRemoval(
            NodeState Node,
            TypeTable? TypeTree = null,
            long RegistrationVersion = 0,
            ChangePreparer.StagingServer? StagingServer = null,
            bool WasServing = false,
            NodeState? RetainedParent = null);

        /// <summary>
        /// The part of <see cref="RemovePredefinedNodeAsync"/> that runs for a node before its
        /// children are removed.
        /// </summary>
        /// <returns>The removal to complete; without a type tree when the node is not indexed.</returns>
        private async ValueTask<PredefinedNodeRemoval> UnindexPredefinedNodeAsync(
            ISystemContext context,
            NodeState node,
            CancellationToken cancellationToken)
        {
            TypeTable typeTree = Server.TypeTree;
            long registrationVersion = node is BaseTypeState ? typeTree.GetRegistrationVersion(node.NodeId) : 0;
            ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
            bool wasServing = stagingServer is null ||
                (!stagingServer.IsStaging && !stagingServer.IsDetached);
            if (!PredefinedNodes.TryRemove(node.NodeId, node))
            {
                return new PredefinedNodeRemoval(node);
            }

            if (stagingServer?.IsStaging == true)
            {
                stagingServer.DiscardNodeReferences(node);
            }
            DiscardStagedActivationReferences(node);
            DisposeValueReadAuthorization(node);
            // Drop any cached component view so a later resolution does not
            // return the removed node.
            await InvalidateComponentCacheAsync(node.NodeId, cancellationToken).ConfigureAwait(false);

            node.UpdateChangeMasks(NodeStateChangeMasks.Deleted);
            await node.ClearChangeMasksAsync(context, false, cancellationToken).ConfigureAwait(false);
            await OnNodeRemovedAsync(node, cancellationToken).ConfigureAwait(false);

            NodeState? retainedParent = (node as BaseInstanceState)?.Parent;
            // remove from the parent.
            if (node is BaseInstanceState instance && instance.Parent != null)
            {
                instance.Parent.RemoveChild(instance);
            }

            return new PredefinedNodeRemoval(
                node, typeTree, registrationVersion, stagingServer, wasServing, retainedParent);
        }

        /// <summary>
        /// The part of <see cref="RemovePredefinedNodeAsync"/> that runs for a node after its
        /// children were removed.
        /// </summary>
        private async ValueTask CompletePredefinedNodeRemovalAsync(
            ISystemContext context,
            PredefinedNodeRemoval removal,
            List<LocalReference> referencesToRemove,
            CancellationToken cancellationToken)
        {
            NodeState node = removal.Node;

            // remove from type table.
            if (node is BaseTypeState type && removal.RegistrationVersion != 0 &&
                !await IsTypeOwnedByAnotherNodeManagerAsync(type.NodeId, cancellationToken).ConfigureAwait(false))
            {
                MasterNodeManager.RemoveTypeRegistration(
                    Server,
                    removal.TypeTree!,
                    type.NodeId,
                    removal.RegistrationVersion,
                    removal.StagingServer,
                    removal.WasServing);
            }

            // remove inverse references.
            var references = new List<IReference>();
            node.GetReferences(context, references);

            for (int ii = 0; ii < references.Count; ii++)
            {
                IReference reference = references[ii];

                if (reference.TargetId.IsAbsolute)
                {
                    continue;
                }

                var referenceToRemove = new LocalReference(
                    (NodeId)reference.TargetId,
                    reference.ReferenceTypeId,
                    !reference.IsInverse,
                    node.NodeId,
                    deletedTarget: node);

                referencesToRemove.Add(referenceToRemove);
            }
            OnPredefinedNodeRemoved(context, node);

            // the local address space announces a removal it drives itself.
            if (referencesToRemove is not UnannouncedRemovalReferences)
            {
                m_localAddressSpace?.NotifyRemoved(node.NodeId);
                if (removal.RetainedParent != null &&
                    PredefinedNodes.ContainsKey(removal.RetainedParent.NodeId))
                {
                    m_localAddressSpace?.NotifyAdded(removal.RetainedParent);
                }
            }
        }

        /// <summary>
        /// Removes local counterpart references and defers detached external references to reclamation.
        /// </summary>
        private async ValueTask RemoveNodeReferencesAsync(
            List<LocalReference> references,
            CancellationToken cancellationToken)
        {
            if (references.Count == 0)
            {
                return;
            }
            ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
            if (stagingServer?.IsStaging == true || stagingServer?.IsDetached == true)
            {
                foreach (LocalReference reference in references)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (PredefinedNodes.TryGetValue(reference.SourceId, out NodeState? source))
                    {
                        source.RemoveReference(
                            reference.ReferenceTypeId, reference.IsInverse, reference.TargetId);
                    }
                    else if (stagingServer is { IsDetached: true, IsStaging: false })
                    {
                        RecordRemovedExternalReference(reference);
                    }
                }
                return;
            }
            if (Server.TryGetManagedNodeHost() is { } managedNodes)
            {
                await managedNodes.RemoveManagedNodeReferencesAsync(this, references, null, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            await Server.NodeManager.RemoveReferencesAsync(references, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Records a detached reference once for the generation reclaimer.
        /// </summary>
        private void RecordRemovedExternalReference(LocalReference reference)
        {
            lock (m_removedExternalReferencesLock)
            {
                RecordRemovedExternalReferenceLocked(reference);
            }
        }

        /// <summary>
        /// Records a detached reference once; the caller holds the removed-reference lock.
        /// </summary>
        private void RecordRemovedExternalReferenceLocked(LocalReference reference)
        {
            if (!m_removedExternalReferences.Exists(existing =>
                existing.SourceId == reference.SourceId &&
                existing.ReferenceTypeId == reference.ReferenceTypeId &&
                existing.IsInverse == reference.IsInverse &&
                existing.TargetId == reference.TargetId))
            {
                m_removedExternalReferences.Add(reference);
            }
        }

        /// <summary>
        /// Called after a node has been deleted.
        /// </summary>
        protected virtual ValueTask OnNodeRemovedAsync(NodeState node, CancellationToken cancellationToken = default)
        {
            // overridden by the sub-class.
            return new ValueTask();
        }

        private async ValueTask<bool> IsTypeOwnedByAnotherNodeManagerAsync(NodeId typeId, CancellationToken cancellationToken)
        {
            foreach (IAsyncNodeManager nodeManager in Server.NodeManager.AsyncNodeManagers)
            {
                if (ReferenceEquals(nodeManager, this))
                {
                    continue;
                }
                if (await nodeManager.GetManagerHandleAsync(typeId, cancellationToken).ConfigureAwait(false) is not null)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Ensures that all reverse references exist.
        /// </summary>
        /// <param name="externalReferences">A list of references to add to external targets.</param>
        /// <param name="cancellationToken">The cancellation token</param>
        private protected async ValueTask AddReverseReferencesAsync(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            foreach (KeyValuePair<NodeId, NodeState> kvp in PredefinedNodes)
            {
                NodeState source = kvp.Value;
                var references = new List<IReference>();
                source.GetReferences(SystemContext, references);

                for (int ii = 0; ii < references.Count; ii++)
                {
                    IReference reference = references[ii];

                    // nothing to do with external nodes.
                    if (reference.TargetId.IsNull || reference.TargetId.IsAbsolute)
                    {
                        continue;
                    }

                    // no need to add HasSubtype references since these are handled via the type table.
                    if (reference.ReferenceTypeId == ReferenceTypeIds.HasSubtype)
                    {
                        continue;
                    }

                    var targetId = (NodeId)reference.TargetId;

                    // check for data type encoding references.
                    if (reference.IsInverse &&
                        reference.ReferenceTypeId == ReferenceTypeIds.HasEncoding)
                    {
                        Server.TypeTree.AddEncoding(targetId, source.NodeId);
                    }

                    // add inverse reference to internal targets.
                    if (PredefinedNodes.TryGetValue(targetId, out NodeState? target))
                    {
                        target.AddReferenceIfMissing(
                            reference.ReferenceTypeId,
                            !reference.IsInverse,
                            source.NodeId);

                        continue;
                    }

                    // check for inverse references to external notifiers.
                    if (reference.IsInverse &&
                        reference.ReferenceTypeId == ReferenceTypeIds.HasNotifier)
                    {
                        await AddRootNotifierAsync(source, cancellationToken).ConfigureAwait(false);
                    }

                    // nothing more to do for references to nodes managed by this manager.
                    if (IsNodeIdInNamespace(targetId))
                    {
                        continue;
                    }

                    // add external reference.
                    AddExternalReference(
                        targetId,
                        reference.ReferenceTypeId,
                        !reference.IsInverse,
                        source.NodeId,
                        externalReferences);
                }
            }
        }

        /// <summary>
        /// Adds an external reference to the dictionary if it is not
        /// already present. The if-missing semantics keep the dictionary
        /// clean when the collection pass runs more than once for the
        /// same manager (e.g. after fluent <c>Configure</c> callbacks
        /// register additional nodes).
        /// </summary>
        internal void AddExternalReference(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            // get list of references to external nodes.
            if (!externalReferences.TryGetValue(sourceId, out IList<IReference>? referencesToAdd))
            {
                externalReferences[sourceId] = referencesToAdd = [];
            }

            for (int ii = 0; ii < referencesToAdd.Count; ii++)
            {
                IReference existingReference = referencesToAdd[ii];
                if (existingReference.ReferenceTypeId == referenceTypeId &&
                    existingReference.IsInverse == isInverse &&
                    !existingReference.TargetId.IsAbsolute &&
                    (NodeId)existingReference.TargetId == targetId)
                {
                    return;
                }
            }

            // add reserve reference from external node.
            var referenceToAdd = new ReferenceNode
            {
                ReferenceTypeId = referenceTypeId,
                IsInverse = isInverse,
                TargetId = targetId
            };

            referencesToAdd.Add(referenceToAdd);
        }

        /// <summary>
        /// Adds a type to the type tree, after the supertypes of this node manager that the type
        /// tree does not know yet.
        /// </summary>
        /// <exception cref="ServiceResultException">The type is one of its own supertypes.</exception>
        protected void AddTypesToTypeTree(BaseTypeState type)
        {
            BaseTypeState? superType = FindUnknownSuperType(type);
            if (superType == null)
            {
                AddTypeToTypeTree(type);
                return;
            }

            var visited = new HashSet<NodeId> { type.NodeId };
            var types = new Stack<BaseTypeState>();
            types.Push(type);
            for (; superType != null; superType = FindUnknownSuperType(superType))
            {
                if (!visited.Add(superType.NodeId))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadTypeDefinitionInvalid,
                        "The type hierarchy contains a cycle at '{0}'.",
                        superType.NodeId);
                }
                types.Push(superType);
            }
            while (types.Count > 0)
            {
                BaseTypeState next = types.Pop();
                AddTypeToTypeTree(next);
            }
        }

        private BaseTypeState? FindUnknownSuperType(BaseTypeState type)
        {
            return !type.SuperTypeId.IsNull &&
                !Server.TypeTree.IsKnown(type.SuperTypeId) &&
                PredefinedNodes.TryGetValue(type.SuperTypeId, out NodeState? node)
                ? node as BaseTypeState
                : null;
        }

        private void AddTypeToTypeTree(BaseTypeState type)
        {
            if (type.NodeClass != NodeClass.ReferenceType)
            {
                Server.TypeTree.AddSubtype(type.NodeId, type.SuperTypeId);
            }
            else
            {
                Server.TypeTree.AddReferenceSubtype(type.NodeId, type.SuperTypeId, type.BrowseName);
            }
        }

        /// <summary>
        /// Adds a type of this node manager to the type tree, after its supertypes.
        /// </summary>
        protected void AddTypesToTypeTree(NodeId typeId)
        {
            if (!PredefinedNodes.TryGetValue(typeId, out NodeState? node))
            {
                return;
            }

            if (node is not BaseTypeState type)
            {
                return;
            }

            AddTypesToTypeTree(type);
        }

        /// <summary>
        /// Finds the specified and checks if it is of the expected type.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>Returns null if not found or not of the correct type.</returns>
        public T FindPredefinedNode<T>(NodeId nodeId) where T : NodeState
        {
            if (nodeId.IsNull)
            {
                return null!;
            }

            if (!PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
            {
                return null!;
            }

            if (typeof(T) != null && !typeof(T).IsInstanceOfType(node))
            {
                return null!;
            }

            return node is T typedNode ? typedNode : null!;
        }

        /// <summary>
        /// Searches for a method in the ObjectType hierarchy of an instance node.
        /// Per OPC UA spec Part 4 section 5.12.2.2, the ObjectType of the Object or a super type
        /// of that ObjectType may be the source of a HasComponent reference to the method.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="typeDefinitionId">The TypeDefinitionId of the object instance.</param>
        /// <param name="methodId">The NodeId of the method to find.</param>
        /// <returns>The found method state, or null if not found.</returns>
        private MethodState? FindMethodInTypeHierarchy(ISystemContext context, NodeId typeDefinitionId, NodeId methodId)
        {
            // A limit to prevent infinite loops in case of a circular type hierarchy in malformed address spaces.
            const int maxHierarchyDepth = 100;
            int depth = 0;
            NodeId typeId = typeDefinitionId;

            while (!typeId.IsNull && depth++ < maxHierarchyDepth)
            {
                NodeState typeNode = FindPredefinedNode<NodeState>(typeId);
                if (typeNode != null)
                {
                    MethodState? method = typeNode.FindMethod(context, methodId);
                    if (method != null)
                    {
                        return method;
                    }

                    // check for loose coupling via the type node.
                    if (typeNode.ReferenceExists(ReferenceTypeIds.HasComponent, false, methodId))
                    {
                        method = FindPredefinedNode<MethodState>(methodId);
                        if (method != null)
                        {
                            return method;
                        }
                    }
                }

                typeId = Server.TypeTree.FindSuperType(typeId);
            }

            return null;
        }

        /// <summary>
        /// Resolves a Method declaration found in the ObjectType hierarchy to the
        /// Method of the Object with the same BrowseName.
        /// Per OPC UA spec Part 4 section 5.12.2.2 the RolePermissions are always
        /// verified with the Method that is the target of a HasComponent from the
        /// Object, independent of the methodId of the call.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="source">The Object the method is called on.</param>
        /// <param name="declaration">The Method declaration of the ObjectType.</param>
        /// <returns>The Method of the Object, or the declaration if the Object has none.</returns>
        private MethodState FindObjectMethodForDeclaration(
            ISystemContext context,
            NodeState source,
            MethodState declaration)
        {
            if (source.FindChildWithQualifiedName(context, declaration.BrowseName) is MethodState child)
            {
                return child;
            }

            // check for loose coupling via a HasComponent reference of the Object.
            var references = new List<IReference>();
            source.GetReferences(context, references, ReferenceTypeIds.HasComponent, false);
            foreach (IReference reference in references)
            {
                if (reference.TargetId.IsNull || reference.TargetId.IsAbsolute)
                {
                    continue;
                }

                MethodState? method = FindPredefinedNode<MethodState>(
                    ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris));
                if (method != null && method.BrowseName == declaration.BrowseName)
                {
                    return method;
                }
            }

            return declaration;
        }

        /// <summary>
        /// Frees any resources allocated for the address space.
        /// </summary>
        /// <remarks>
        /// Iterates the predefined nodes and invokes <see cref="NodeState.Delete"/> on each
        /// root node so the <see cref="NodeState.OnBeforeDelete"/> and
        /// <see cref="NodeState.OnAfterDelete"/> callbacks fire and
        /// <see cref="NodeStateChangeMasks.Deleted"/> is reported to subscribers. Nodes that
        /// are children of another predefined node are skipped because they are deleted
        /// recursively by their parent (avoiding duplicate callbacks).
        /// </remarks>
        public virtual async ValueTask DeleteAddressSpaceAsync(
            CancellationToken cancellationToken = default)
        {
            List<Exception> failures = await DeactivateAsync().ConfigureAwait(false);
            try
            {
                await DeletePredefinedNodesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (failures.Count > 0 && error is not OutOfMemoryException)
            {
                failures.Add(error);
            }
            ThrowReleaseFailures(failures);
        }

        /// <summary>
        /// Preserves all release failures after every owned resource has had a cleanup attempt.
        /// </summary>
        private protected static void ThrowReleaseFailures(List<Exception> failures)
        {
            if (failures.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }
            if (failures.Count > 1)
            {
                throw new AggregateException(
                    "One or more resources of the node manager failed to release.",
                    failures);
            }
        }

        /// <summary>
        /// Deletes every predefined node and root notifier of the manager: the body of
        /// <see cref="DeleteAddressSpaceAsync"/>, also used to roll back a failed activation.
        /// </summary>
        private protected async ValueTask DeletePredefinedNodesAsync(CancellationToken cancellationToken)
        {
            NodeState[] notifiers = [.. RootNotifiers.Values];
            NodeState[] nodes = [.. PredefinedNodes.Values];
            ISystemContext context = SystemContext;
            foreach (NodeState node in nodes)
            {
                if (node is BaseInstanceState instance &&
                    instance.Parent != null &&
                    !instance.Parent.NodeId.IsNull &&
                    PredefinedNodes.ContainsKey(instance.Parent.NodeId))
                {
                    continue;
                }

                node.Delete(context);
                await RemoveRootNotifierAsync(node, cancellationToken).ConfigureAwait(false);
            }

            foreach (NodeState node in nodes)
            {
                TypeTable typeTree = Server.TypeTree;
                long registrationVersion = node is BaseTypeState ? typeTree.GetRegistrationVersion(node.NodeId) : 0;
                ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
                bool wasServing = stagingServer is null ||
                    (!stagingServer.IsStaging && !stagingServer.IsDetached);
                if (!PredefinedNodes.TryRemove(node.NodeId, node))
                {
                    continue;
                }
                DiscardStagedActivationReferences(node);

                DisposeValueReadAuthorization(node);
                await OnNodeRemovedAsync(node, cancellationToken).ConfigureAwait(false);
                if (node is BaseTypeState type && registrationVersion != 0 &&
                    !await IsTypeOwnedByAnotherNodeManagerAsync(type.NodeId, cancellationToken).ConfigureAwait(false))
                {
                    MasterNodeManager.RemoveTypeRegistration(
                        Server, typeTree, type.NodeId, registrationVersion, stagingServer, wasServing);
                }

                var references = new List<IReference>();
                node.GetReferences(context, references);
                lock (m_removedExternalReferencesLock)
                {
                    foreach (IReference reference in references)
                    {
                        if (!reference.TargetId.IsAbsolute)
                        {
                            m_removedExternalReferences.Add(new LocalReference(
                                (NodeId)reference.TargetId,
                                reference.ReferenceTypeId,
                                !reference.IsInverse,
                                node.NodeId,
                                deletedTarget: node));
                        }
                    }
                }
            }

            foreach (NodeState notifier in notifiers)
            {
                await RemoveRootNotifierAsync(notifier, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Returns a unique handle for the node.
        /// </summary>
        /// <remarks>
        /// This must efficiently determine whether the node belongs to the node manager. If it does belong to
        /// NodeManager it should return a handle that does not require the NodeId to be validated again when
        /// the handle is passed into other methods such as 'Read' or 'Write'.
        /// </remarks>
        public virtual async ValueTask<NodeHandle?> GetManagerHandleAsync(NodeId nodeId, CancellationToken cancellationToken = default)
        {
            if (UsesDefaultHandleLookup())
            {
                return await GetManagerHandleAsync(SystemContext, nodeId, null!, cancellationToken).ConfigureAwait(false);
            }

            // an overridden lookup may cache the node it found for the validation of the
            // handle (see ValidateNodeAsync): the handle carries that cache to the operation.
            var cache = new Dictionary<NodeId, NodeState>();
            NodeHandle handle = await GetManagerHandleAsync(SystemContext, nodeId, cache, cancellationToken)
                .ConfigureAwait(false);
            if (handle != null && cache.Count > 0)
            {
                handle.LookupCache = cache;
            }
            return handle;
        }

        /// <summary>
        /// Returns a unique handle for the node.
        /// </summary>
        /// <remarks>
        /// It is thread safe to call this method outside the node manager lock.
        /// </remarks>
        protected virtual ValueTask<NodeHandle> GetManagerHandleAsync(
            ServerSystemContext context,
            NodeId nodeId,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            if (!IsNodeIdInNamespace(nodeId))
            {
                return new ValueTask<NodeHandle>();
            }

            if (PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
            {
                return new ValueTask<NodeHandle>(new NodeHandle
                {
                    NodeId = nodeId,
                    Node = node,
                    Validated = true
                });
            }
            return new ValueTask<NodeHandle>();
        }

        /// <summary>
        /// This method is used to add bi-directional references to nodes from other node managers.
        /// </summary>
        /// <remarks>
        /// The additional references are optional, however, the NodeManager should support them.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="references"/> is <c>null</c>.</exception>
        public virtual async ValueTask AddReferencesAsync(
            ExternalReferences references,
            CancellationToken cancellationToken = default)
        {
            if (references == null)
            {
                throw new ArgumentNullException(nameof(references));
            }

            foreach (KeyValuePair<NodeId, IList<IReference>> current in references.Map)
            {
                // get the handle.
                NodeHandle source = await GetManagerHandleAsync(SystemContext, current.Key, null!, cancellationToken).ConfigureAwait(false);

                // only support external references to nodes that are stored in memory.
                if (source?.Node == null || !source.Validated)
                {
                    continue;
                }

                // add reference to external target.
                foreach (IReference reference in current.Value)
                {
                    source.Node.AddReferenceIfMissing(
                        reference.ReferenceTypeId,
                        reference.IsInverse,
                        reference.TargetId);
                }
            }
        }

        /// <summary>
        /// This method is used to delete bi-directional references to nodes from other node managers.
        /// </summary>
        public virtual async ValueTask<ServiceResult> DeleteReferenceAsync(
            NodeHandle sourceHandle,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            bool deleteBidirectional,
            CancellationToken cancellationToken = default)
        {
            // get the handle.
            NodeHandle? source = IsHandleInNamespace(sourceHandle);

            if (source == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            // only support external references to nodes that are stored in memory.
            if (!source.Validated || source.Node == null)
            {
                return StatusCodes.BadNotSupported;
            }

            // only support references to Source Areas.
            source.Node.RemoveReference(referenceTypeId, isInverse, targetId);

            if (deleteBidirectional)
            {
                // check if the target is also managed by this node manager.
                if (!targetId.IsAbsolute)
                {
                    NodeHandle? target = await GetManagerHandleAsync(SystemContext, (NodeId)targetId, null!, cancellationToken).ConfigureAwait(false);

                    if (target != null && target.Validated && target.Node != null)
                    {
                        target.Node.RemoveReference(referenceTypeId, !isInverse, source.NodeId);
                    }
                }
            }

            return ServiceResult.Good;
        }

        private static readonly uint[] s_nodeMetaDataAttributes =
                [
                    Attributes.WriteMask,
                    Attributes.UserWriteMask,
                    Attributes.DataType,
                    Attributes.ValueRank,
                    Attributes.ArrayDimensions,
                    Attributes.AccessLevel,
                    Attributes.UserAccessLevel,
                    Attributes.EventNotifier,
                    Attributes.Executable,
                    Attributes.UserExecutable,
                    Attributes.AccessRestrictions,
                    Attributes.RolePermissions,
                    Attributes.UserRolePermissions
                ];

        /// <summary>
        /// Returns the basic metadata for the node. Returns null if the node does not exist.
        /// </summary>
        /// <remarks>
        /// This method validates any placeholder handle.
        /// </remarks>
        public async ValueTask<NodeMetadata?> GetNodeMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);

            // check for valid handle.
            NodeHandle? handle = IsHandleInNamespace(targetHandle);

            if (handle == null)
            {
                return null;
            }

            // validate node.
            NodeState? target = await ValidateNodeAsync(systemContext, handle, null!, cancellationToken).ConfigureAwait(false);

            if (target == null)
            {
                return null;
            }

            var nodeMetadataValues = new Variant[s_nodeMetaDataAttributes.Length];

            NamespaceDefaultPermissions? permissionDefaults = RequiresDynamicPermissionReads(target)
                ? await NamespaceDefaultPermissionReader.ReadAsync(
                    Server, systemContext, target.NodeId.NamespaceIndex, cancellationToken).ConfigureAwait(false)
                : null;

            // read the attributes. Each attribute read guards itself on the node.
            PermissionReadSnapshot? unconfirmed = ReadPermissionAwareAttributes(
                target,
                systemContext,
                ref nodeMetadataValues,
                s_nodeMetaDataAttributes,
                permissionDefaults);
            if (unconfirmed != null)
            {
                (permissionDefaults, nodeMetadataValues) = await ReadPermissionsAgainAsync(
                    unconfirmed, target, nodeMetadataValues, s_nodeMetaDataAttributes, cancellationToken)
                    .ConfigureAwait(false);
            }

            // construct the meta-data object.
            var metadata = new NodeMetadata(handle, target.NodeId)
            {
                NodeClass = target.NodeClass,
                BrowseName = target.BrowseName,
                DisplayName = target.DisplayName,
                IsPartOfTypeHierarchy = target.IsPartOfTypeHierarchy
            };

            if (nodeMetadataValues[0].TryGetValue(out uint writeMask) &&
                nodeMetadataValues[1].TryGetValue(out uint userWriteMask))
            {
                metadata.WriteMask = (AttributeWriteMask)(writeMask & userWriteMask);
            }

            metadata.DataType = nodeMetadataValues[2].GetNodeId();

            if (nodeMetadataValues[3].TryGetValue(out int valueRank))
            {
                metadata.ValueRank = valueRank;
            }

            if (nodeMetadataValues[4].TryGetValue(out ArrayOf<uint> arrayDimensions))
            {
                metadata.ArrayDimensions = arrayDimensions;
            }
            if (nodeMetadataValues[5].TryGetValue(out byte accessLevel) &&
                nodeMetadataValues[6].TryGetValue(out byte userAccessLevel))
            {
                metadata.AccessLevel = (byte)(accessLevel & userAccessLevel);
            }

            if (nodeMetadataValues[7].TryGetValue(out byte eventNotifier))
            {
                metadata.EventNotifier = eventNotifier;
            }

            if (nodeMetadataValues[8].TryGetValue(out bool executeAble) &&
                nodeMetadataValues[9].TryGetValue(out bool userExecuteable))
            {
                metadata.Executable = executeAble && userExecuteable;
            }

            if (nodeMetadataValues[10].TryGetValue(out ushort accessRestrictionType))
            {
                metadata.AccessRestrictions = (AccessRestrictionType)accessRestrictionType;
            }

            if (nodeMetadataValues[11].TryGetStructure(out ArrayOf<RolePermissionType> rolePermissions))
            {
                metadata.RolePermissions = [.. rolePermissions];
            }

            if (nodeMetadataValues[12].TryGetStructure(out ArrayOf<RolePermissionType> userRolePermissions))
            {
                metadata.UserRolePermissions = [.. userRolePermissions];
            }

            await SetDefaultPermissionsAsync(
                systemContext, target, metadata, permissionDefaults, cancellationToken).ConfigureAwait(false);

            // get instance references.
            if (target is BaseInstanceState instance)
            {
                metadata.TypeDefinition = instance.TypeDefinitionId;
                metadata.ModellingRule = instance.ModellingRuleId;
            }

            // fill in the common attributes.
            return metadata;
        }

        /// <summary>
        /// Sets the AccessRestrictions, RolePermissions and UserRolePermissions values in the metadata
        /// </summary>
        /// <exception cref="ArgumentException"></exception>
        private static void SetAccessAndRolePermissions(Variant[] values, NodeMetadata metadata)
        {
            if (values.Length != 3)
            {
                throw new ArgumentException("Values need to have a length of 3 to contain Access and Rolepermissions",
                    nameof(values));
            }

            if (values[0].TryGetValue(out ushort accessRestrictions))
            {
                metadata.AccessRestrictions = (AccessRestrictionType)accessRestrictions;
            }
            if (values[1].TryGetStructure(out ArrayOf<RolePermissionType> rolePermissions))
            {
                metadata.RolePermissions = [.. rolePermissions];
            }
            if (values[2].TryGetStructure(out ArrayOf<RolePermissionType> userRolePermissions))
            {
                metadata.UserRolePermissions = [.. userRolePermissions];
            }
        }

        /// <summary>
        /// Reads and caches the Attributes used by the AccessRestrictions and RolePermission validation process
        /// </summary>
        /// <param name="uniqueNodesServiceAttributes">The cache used to save the attributes</param>
        /// <param name="systemContext">The context</param>
        /// <param name="target">The target for which the attributes are read and cached</param>
        /// <param name="key">The key representing the NodeId for which the cache is kept</param>
        /// <param name="defaults">The resolved namespace permission defaults, if available.</param>
        /// <param name="unconfirmed">Set when the caller must await
        /// <see cref="ReadPermissionsAgainAsync"/> before it uses the values.</param>
        /// <returns>The attribute values used for permission validation.</returns>
        private static Variant[] ReadAndCacheValidationAttributes(
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributes,
            ServerSystemContext systemContext,
            NodeState target,
            NodeId key,
            NamespaceDefaultPermissions? defaults,
            out PermissionReadSnapshot? unconfirmed)
        {
            long grantVersion = SecurityAdminGrantVersion;
            if (RequiresDynamicPermissionReads(target))
            {
                var values = new Variant[3];
                unconfirmed = ReadValidationAttributes(systemContext, target, ref values, defaults);
                uniqueNodesServiceAttributes.Remove(key);
                return values;
            }

            Variant[] scratch = t_validationValues ?? new Variant[3];
            t_validationValues = null;
            Variant[] cachedValues = scratch;
            unconfirmed = ReadValidationAttributes(systemContext, target, ref cachedValues, defaults);
            bool cacheable = unconfirmed == null &&
                CanCachePermissionReads(target, dynamicBefore: false, grantVersion);
            if (cacheable &&
                cachedValues.Length == 3 &&
                cachedValues[0].IsNull &&
                cachedValues[1].IsNull &&
                cachedValues[2].IsNull)
            {
                cachedValues = s_noValidationAttributes;
            }
            if (!ReferenceEquals(cachedValues, scratch))
            {
                Array.Clear(scratch, 0, scratch.Length);
                t_validationValues = scratch;
            }
            if (cacheable)
            {
                uniqueNodesServiceAttributes[key] = cachedValues;
            }
            else
            {
                uniqueNodesServiceAttributes.Remove(key);
            }
            return cachedValues;
        }

        /// <summary>
        /// The cached validation attributes of a node that has none of them; never written.
        /// </summary>
        private static readonly Variant[] s_noValidationAttributes = new Variant[3];

        /// <summary>
        /// Reads the Attributes used by the AccessRestrictions and RolePermission validation process
        /// </summary>
        /// <param name="systemContext">The context</param>
        /// <param name="target">The target for which the attributes are read and cached</param>
        /// <param name="values">The array to store the values of the attributes</param>
        /// <param name="defaults">The namespace permissions captured for this operation.</param>
        /// <returns>Not <c>null</c> when the caller must await
        /// <see cref="ReadPermissionsAgainAsync"/> before it uses the values.</returns>
        private static PermissionReadSnapshot? ReadValidationAttributes(
            ServerSystemContext systemContext,
            NodeState target,
            ref Variant[] values,
            NamespaceDefaultPermissions? defaults = null)
        {
            // This is the list of attributes to be populated by GetNodeMetadata from CustomNodeManagers.
            // The are originating from services in the context of AccessRestrictions and RolePermission validation.
            // For such calls the other attributes are ignored since reading them might trigger unnecessary callbacks
            uint[] attributeIds = RentValidationAttributeIds();
            PermissionReadSnapshot? unconfirmed = ReadPermissionAwareAttributes(
                target,
                systemContext,
                ref values,
                attributeIds,
                defaults);
            t_validationAttributeIds = attributeIds;
            return unconfirmed;
        }

        /// <summary>
        /// Returns the attributes read by <see cref="ReadValidationAttributes"/>. The array is
        /// passed to the virtual <see cref="NodeState.ReadAttributes(ISystemContext, ref Variant[], uint[])"/>,
        /// which could change it, so it is filled again for every call; one array per thread is
        /// taken for the call and given back afterwards, so a read that validates permissions
        /// again (re-entrantly) gets its own. Filling it element by element avoids the
        /// <c>RuntimeHelpers.InitializeArray</c> call of an array initializer.
        /// </summary>
        private static uint[] RentValidationAttributeIds()
        {
            uint[] attributeIds = t_validationAttributeIds ?? new uint[3];
            t_validationAttributeIds = null;
            attributeIds[0] = Attributes.AccessRestrictions;
            attributeIds[1] = Attributes.RolePermissions;
            attributeIds[2] = Attributes.UserRolePermissions;
            return attributeIds;
        }

        [ThreadStatic]
        private static uint[]? t_validationAttributeIds;

        /// <summary>
        /// The values array of a permission check that keeps no attribute cache: taken by
        /// <see cref="TryValidatePermissionsAsync"/> for the synchronous read of the attributes
        /// and given back cleared, before the check awaits anything.
        /// </summary>
        [ThreadStatic]
        private static Variant[]? t_validationValues;

        /// <summary>
        /// Browses the references from a node managed by the node manager.
        /// </summary>
        /// <remarks>
        /// The continuation point is created for every browse operation and contains the browse parameters.
        /// The node manager can store its state information in the Data and Index properties.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="continuationPoint"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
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

            ServerSystemContext systemContext = GetOperationSystemContext(context);

            // check for valid view.
            ValidateViewDescription(systemContext, continuationPoint.View!);

            // check for valid handle.
            NodeHandle handle =
                IsHandleInNamespace(continuationPoint.NodeToBrowse)
                ?? throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);

            // validate node.
            NodeState source =
                await ValidateNodeAsync(systemContext, handle, null!, cancellationToken).ConfigureAwait(false)
                ?? throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);

            using IDisposable? activity = BeginBrowseActivity(systemContext, source);

            // check if node is in the view.
            if (!IsNodeInView(systemContext, continuationPoint, source))
            {
                throw new ServiceResultException(StatusCodes.BadNodeNotInView);
            }

            // the following pages use the View membership of the first one.
            ViewMembership? membership = null;
            if (continuationPoint.Data is not BrowserContext)
            {
                membership = await ViewMembership.CreateAsync(
                    Server, systemContext, continuationPoint.View, cancellationToken).ConfigureAwait(false);
                if (membership != null &&
                    !await membership.ContainsSourceAsync(systemContext, source, cancellationToken)
                        .ConfigureAwait(false))
                {
                    throw new ServiceResultException(StatusCodes.BadNodeNotInView);
                }
            }

            if (context.Execution.RoutingSnapshot is { } referenceSnapshot)
            {
                continuationPoint.ValidateOverrideReferences(referenceSnapshot, source, systemContext);
            }

            // fetch list of references.
            if (continuationPoint.Data is not BrowserContext browserContext)
            {
                // create a new browser. The node guards the browser build itself.
                ServerSystemContext? providerTypes = ReferenceTypeFilter.CreateBrowserContext(
                    systemContext, context, continuationPoint.ReferenceTypeId, continuationPoint.IncludeSubtypes);
                INodeBrowser browser = OverrideNodeBrowser.Wrap(source.CreateBrowser(
                    providerTypes ?? systemContext,
                    continuationPoint.View,
                    continuationPoint.ReferenceTypeId,
                    continuationPoint.IncludeSubtypes,
                    continuationPoint.BrowseDirection,
                    default,
                    null,
                    false), context.Execution.RoutingSnapshot);

                continuationPoint.Data = browserContext = new BrowserContext(
                    browser, membership, hasProviderTypes: providerTypes != null);
            }

            // prevent multiple access the browser object.
            await browserContext.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                INodeBrowser browser = browserContext.Browser;
                membership = browserContext.ViewMembership;
                ReserveReferences(references, browser, continuationPoint.MaxResultsToReturn);
                bool defaultPermissionCheck = HasDefaultMember(DefaultMembers.RolePermissionCheck);
                ReferenceTypeFilter? referenceTypes = browserContext.HasProviderTypes
                    ? new ReferenceTypeFilter(
                        Server.TypeTree,
                        () => Server,
                        context,
                        continuationPoint.ReferenceTypeId,
                        continuationPoint.IncludeSubtypes,
                        m_logger)
                    : null;

                // apply filters to references.
                // Iterate through the async seam so a browser that fetches its references
                // from I/O awaits that work instead of blocking this request worker.
                for (IReference? reference = await browser.NextAsync(cancellationToken).ConfigureAwait(false);
                    reference != null;
                    reference = await browser.NextAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (referenceTypes != null &&
                        !await referenceTypes.MatchesAsync(reference.ReferenceTypeId, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        continue;
                    }
                    if (context.Execution.RoutingSnapshot is { } snapshot && continuationPoint.OverrideOwners is not null)
                    {
                        continuationPoint.ValidateOverrideTarget(snapshot, reference.TargetId);
                    }
                    ReferenceDescription description;
                    try
                    {
                        if (membership != null &&
                            !await membership.ContainsReferenceAsync(
                                systemContext, source, reference, cancellationToken).ConfigureAwait(false))
                        {
                            continue;
                        }
                        // validate Browse permission
                        var targetId = ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris);
                        ServiceResult serviceResult = defaultPermissionCheck
                            ? await ValidateRolePermissionsCoreAsync(
                                context,
                                targetId,
                                PermissionType.Browse,
                                describeDenial: false,
                                cancellationToken).ConfigureAwait(false)
                            : await ValidateRolePermissionsAsync(
                                context,
                                targetId,
                                PermissionType.Browse,
                                cancellationToken).ConfigureAwait(false);
                        if (ServiceResult.IsBad(serviceResult))
                        {
                            // ignore reference
                            continue;
                        }
                        // create the type definition reference.
                        description = await GetReferenceDescriptionCoreAsync(
                            systemContext,
                            reference,
                            continuationPoint,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (ServiceResultException exception)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        m_logger.ReferenceTargetResolutionFailed(exception, reference.TargetId);
                        continue;
                    }
                    if (description == null)
                    {
                        continue;
                    }

                    // check if limit reached.
                    if (continuationPoint.MaxResultsToReturn != 0 &&
                        references.Count >= continuationPoint.MaxResultsToReturn)
                    {
                        browser.Push(reference);
                        return continuationPoint;
                    }

                    references.Add(description);
                }
            }
            finally
            {
                browserContext.Semaphore.Release();
            }

            // release the continuation point if all done.
            continuationPoint.Dispose();

            return null!;
        }

        /// <summary>
        /// Validates the view description passed to a browse request (throws on error).
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected virtual void ValidateViewDescription(
            ServerSystemContext context,
            ViewDescription view)
        {
            if (ViewDescription.IsDefault(view))
            {
                return;
            }

            ViewDescriptionValidator.ValidateParameters(view);

            // A View may organize nodes of other node managers. The service dispatcher
            // has already checked that the View exists somewhere in the server, so a
            // View this node manager does not own is not an error here (Part 4 §5.9.2).
            // This node manager only returns current references, so a View version or
            // timestamp is rejected whichever node manager owns the View.
            if (view.Timestamp != DateTimeUtc.MinValue)
            {
                throw new ServiceResultException(StatusCodes.BadViewTimestampInvalid);
            }

            if (view.ViewVersion != 0)
            {
                throw new ServiceResultException(StatusCodes.BadViewVersionInvalid);
            }
        }

        /// <summary>
        /// Checks if the node is in the view.
        /// </summary>
        protected virtual bool IsNodeInView(
            ServerSystemContext context,
            ContinuationPoint continuationPoint,
            NodeState node)
        {
            if (continuationPoint == null || ViewDescription.IsDefault(continuationPoint.View))
            {
                return true;
            }

            return IsNodeInView(context, continuationPoint!.View!.ViewId, node);
        }

        /// <summary>
        /// Checks if the node is in the view.
        /// </summary>
        protected virtual bool IsNodeInView(
            ServerSystemContext context,
            NodeId viewId,
            NodeState node)
        {
            // Browse limits a View to the nodes accessible from the View node (see
            // ViewMembership); override to restrict a View further. A View owned by another
            // node manager (a View may organize nodes of several) must not fail here.
            return true;
        }

        /// <summary>
        /// Checks if the reference is in the view.
        /// </summary>
        protected virtual bool IsReferenceInView(
            ServerSystemContext context,
            ContinuationPoint continuationPoint,
            IReference reference)
        {
            return true;
        }

        /// <summary>
        /// Returns the references for the node that meets the criteria specified.
        /// </summary>
        protected ValueTask<ReferenceDescription> GetReferenceDescriptionAsync(
            ServerSystemContext context,
            Dictionary<NodeId, NodeState> cache,
            IReference reference,
            ContinuationPoint continuationPoint,
            CancellationToken cancellationToken = default)
        {
            return GetReferenceDescriptionCoreAsync(context, reference, continuationPoint, cancellationToken);
        }

        /// <summary>
        /// The most references <see cref="ReserveReferences"/> makes room for before any is accepted.
        /// </summary>
        private const int kMaxReservedReferences = 1024;

        /// <summary>
        /// Makes room for the references of the default browser in the result list in one step, up to
        /// <see cref="kMaxReservedReferences"/>.
        /// </summary>
        private static void ReserveReferences(
            IList<ReferenceDescription> references,
            INodeBrowser browser,
            uint maxResultsToReturn)
        {
            if (references is not List<ReferenceDescription> list || browser is not NodeBrowser nodeBrowser)
            {
                return;
            }

            long capacity = (long)list.Count + nodeBrowser.RemainingCount;
            if (maxResultsToReturn != 0)
            {
                capacity = Math.Min(capacity, maxResultsToReturn);
            }

            // the filters can reject any number of the references: beyond the limit, the list
            // grows with the references that are returned.
            capacity = Math.Min(capacity, kMaxReservedReferences);
            if (list.Capacity < capacity)
            {
                list.Capacity = (int)capacity;
            }
        }

        private async ValueTask<ReferenceDescription> GetReferenceDescriptionCoreAsync(
            ServerSystemContext context,
            IReference reference,
            ContinuationPoint continuationPoint,
            CancellationToken cancellationToken)
        {
            // create the type definition reference.
            var description = new ReferenceDescription { NodeId = reference.TargetId };
            description.SetReferenceType(
                continuationPoint.ResultMask,
                reference.ReferenceTypeId,
                !reference.IsInverse);

            // check if reference is in the view.
            if (!IsReferenceInView(context, continuationPoint, reference))
            {
                return null!;
            }

            // do not cache target parameters for remote nodes.
            if (reference.TargetId.IsAbsolute)
            {
                // only return remote references if no node class filter is specified.
                if (continuationPoint.NodeClassMask != 0)
                {
                    return null!;
                }

                return description;
            }

            if (context.OperationContext?.Execution.RoutingSnapshot?.NodeOverrides
                .ContainsKey((NodeId)reference.TargetId) == true)
            {
                description.Unfiltered = true;
                return description;
            }

            NodeState? target = null;

            // check for local reference.

            if (reference is NodeStateReference referenceInfo)
            {
                target = referenceInfo.Target;
            }

            // check for internal reference.
            target ??= FindNodeWithDefaultLookup((NodeId)reference.TargetId);
            if (target == null)
            {
                NodeHandle handle = await GetManagerHandleAsync(context, (NodeId)reference.TargetId, null!, cancellationToken).ConfigureAwait(false);

                if (handle != null)
                {
                    target = await ValidateNodeAsync(context, handle, null!, cancellationToken).ConfigureAwait(false);
                }
            }

            // the target may be a reference to a node in another node manager. In these cases
            // the target attributes must be fetched by the caller. The Unfiltered flag tells the
            // caller to do that.
            if (target == null)
            {
                description.Unfiltered = true;
                return description;
            }

            // apply node class filter.
            if (continuationPoint.NodeClassMask != 0 &&
                ((continuationPoint.NodeClassMask & (uint)target.NodeClass) == 0))
            {
                return null!;
            }

            // check if target is in the view.
            if (!IsNodeInView(context, continuationPoint, target))
            {
                return null!;
            }

            // look up the type definition.
            NodeId typeDefinition = default;

            if (target is BaseInstanceState instance)
            {
                typeDefinition = instance.TypeDefinitionId;
            }

            // set target attributes.
            description.SetTargetAttributes(
                continuationPoint.ResultMask,
                target.NodeClass,
                target.BrowseName,
                target.DisplayName,
                typeDefinition);

            return description;
        }

        /// <summary>
        /// Returns the target of the specified browse path fragment(s).
        /// </summary>
        /// <remarks>
        /// If reference exists but the node manager does not know the browse name it must
        /// return the NodeId as an unresolvedTargetIds. The caller will try to check the
        /// browse name.
        /// </remarks>
        public virtual async ValueTask TranslateBrowsePathAsync(
            OperationContext context,
            NodeHandle sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();

            // check for valid handle.
            NodeHandle? handle = IsHandleInNamespace(sourceHandle);

            if (handle == null)
            {
                return;
            }

            // validate node.
            NodeState source = await ValidateNodeAsync(systemContext, handle, operationCache, cancellationToken).ConfigureAwait(false);

            if (source == null)
            {
                return;
            }

            using IDisposable? activity = BeginBrowseActivity(systemContext, source);

            // get list of references that relative path. The node guards the browser build itself.
            ServerSystemContext? providerTypes = ReferenceTypeFilter.CreateBrowserContext(
                systemContext, context, relativePath.ReferenceTypeId, relativePath.IncludeSubtypes);
            ReferenceTypeFilter? referenceTypes = providerTypes == null
                ? null
                : new ReferenceTypeFilter(
                    Server.TypeTree,
                    () => Server,
                    context,
                    relativePath.ReferenceTypeId,
                    relativePath.IncludeSubtypes,
                    m_logger);
            INodeBrowser browser = OverrideNodeBrowser.Wrap(source.CreateBrowser(
                providerTypes ?? systemContext,
                null,
                relativePath.ReferenceTypeId,
                relativePath.IncludeSubtypes,
                relativePath.IsInverse ? BrowseDirection.Inverse : BrowseDirection.Forward,
                context.Execution.RoutingSnapshot?.NodeOverrides.Count > 0 ? default : relativePath.TargetName,
                null,
                false), context.Execution.RoutingSnapshot);

            // check the browse names.
            try
            {
                for (IReference? reference = await browser.NextAsync(cancellationToken).ConfigureAwait(false);
                    reference != null;
                    reference = await browser.NextAsync(cancellationToken).ConfigureAwait(false))
                {
                    // ignore unknown external references.
                    if (reference.TargetId.IsAbsolute)
                    {
                        continue;
                    }

                    if (referenceTypes != null &&
                        !await referenceTypes.MatchesAsync(reference.ReferenceTypeId, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        continue;
                    }

                    if (context.Execution.RoutingSnapshot?.NodeOverrides.ContainsKey((NodeId)reference.TargetId) == true)
                    {
                        unresolvedTargetIds.Add((NodeId)reference.TargetId);
                        continue;
                    }

                    NodeState? target = null;

                    // check for local reference.

                    if (reference is NodeStateReference referenceInfo)
                    {
                        target = referenceInfo.Target;
                    }

                    if (target == null)
                    {
                        var targetId = (NodeId)reference.TargetId;

                        // the target may be a reference to a node in another node manager.
                        if (!IsNodeIdInNamespace(targetId))
                        {
                            unresolvedTargetIds.Add((NodeId)reference.TargetId);
                            continue;
                        }

                        // look up the target manually.
                        try
                        {
                            NodeHandle targetHandle = await GetManagerHandleAsync(
                                systemContext,
                                targetId,
                                operationCache,
                                cancellationToken).ConfigureAwait(false);
                            if (targetHandle == null)
                            {
                                continue;
                            }
                            target = await ValidateNodeAsync(
                                systemContext, targetHandle, operationCache, cancellationToken).ConfigureAwait(false);
                        }
                        catch (ServiceResultException exception)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            m_logger.ReferenceTargetResolutionFailed(exception, reference.TargetId);
                            continue;
                        }

                        if (target == null)
                        {
                            continue;
                        }
                    }

                    // check browse name.
                    if (target.BrowseName == relativePath.TargetName &&
                        !targetIds.Contains(reference.TargetId))
                    {
                        targetIds.Add(reference.TargetId);
                    }
                }
            }
            finally
            {
                if (browser is IAsyncDisposable asynchronous)
                {
                    await asynchronous.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    browser.Dispose();
                }
            }
        }

        /// <summary>
        /// Begins optional activity accounting for a resolved browse source.
        /// The returned scope is disposed after browsing or translating the relative path finishes.
        /// </summary>
        /// <param name="context">The requesting session context.</param>
        /// <param name="source">The resolved source node.</param>
        /// <returns>The activity scope, or null when no accounting is needed.</returns>
        protected virtual IDisposable? BeginBrowseActivity(ISystemContext context, NodeState source)
        {
            return null;
        }

        /// <summary>
        /// Reads the value for the specified attribute.
        /// </summary>
        /// <remarks>
        /// An in-memory node is read and its timestamps are stamped with the read time; a
        /// node whose handle still has to be validated is validated with
        /// <see cref="ValidateNodeAsync"/> and read from the underlying source. The Value of
        /// a variable with an <see cref="ExternalValueSource"/> is read with one
        /// <see cref="IValueIo.ReadAsync"/> call per value I/O, unless
        /// <paramref name="maxAge"/> is greater than 0 and the server received the cached
        /// value of the variable from its source (a <see cref="MonitoredValue.ReportAsync"/>
        /// or an accepted write) no more than <paramref name="maxAge"/> milliseconds ago
        /// (any age from <see cref="int.MaxValue"/>): then the cached value is returned, with
        /// that receive time as its ServerTimestamp. The values
        /// are not charged against the response byte budget, the dispatcher charges them;
        /// the read stops early once its values exceed
        /// <see cref="RequestExecutionState.ResponseBytesRemaining"/>.
        /// </remarks>
        public virtual async ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            AttributeMiddleware[]? middleware = Volatile.Read(ref m_middleware);

            // The cache shares the nodes resolved for one operation with the others of the
            // request; created by the first validation.
            IDictionary<NodeId, NodeState>? operationCache = null;

            // The Value reads of variables with an external source, batched by provider.
            List<ExternalReadOperation>? externalReads = null;

            // a read whose values exceed the response byte budget fails as a whole, so the
            // remaining nodes are not read.
            long responseBytesLeft = context.Execution.ResponseBytesRemaining;
            long responseBytes = 0;

            for (int ii = 0; ii < operations.Length; ii++)
            {
                ReadOperation operation = operations.Span[ii];
                ReadValueId nodeToRead = operation.Request;
                NumericRange indexRange = operation.IndexRange;

                // create an initial value (default ctor already sets
                // WrappedValue = Variant.Null, ServerTimestamp /
                // SourceTimestamp = DateTimeUtc.MinValue, StatusCode = Good).
                var value = new DataValue();
                ServiceResult? error;

                NodeState? node = operation.Node;
                BaseVariableState? variable;
                if (node == null)
                {
                    if (operation.Handle is not { } handle)
                    {
                        continue;
                    }

                    // validates the node (reads the value from the underlying data source if required).
                    (NodeState? source, ServiceResult? validationError) = await ValidateNodeForOperationAsync(
                        systemContext,
                        handle,
                        operationCache ??= new Dictionary<NodeId, NodeState>(),
                        cancellationToken).ConfigureAwait(false);

                    if (source == null)
                    {
                        operation.SetResult(value, validationError ?? StatusCodes.BadNodeIdUnknown);
                        continue;
                    }

                    variable = nodeToRead.AttributeId == Attributes.Value ? source as BaseVariableState : null;
                    // the value of a validated node is read without stamping its timestamps.
                    (error, value) = await ReadNodeAttributeAsync(
                        systemContext, middleware, source, nodeToRead, indexRange, value, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    // Capture the read time before dispatching to the node so a
                    // value produced live during this read (its SourceTimestamp is
                    // at or after this instant) can be told apart from a
                    // stored/static value.
                    DateTimeUtc readTime = DateTimeUtc.Now;
                    DateTimeUtc servedFromCacheAt = DateTimeUtc.MinValue;

                    variable = nodeToRead.AttributeId == Attributes.Value ? node as BaseVariableState : null;
                    if (variable?.ValueSource is ExternalValueSource external &&
                        variable.Middleware.Count == 0)
                    {
                        // checked now, read with the other values of the provider below.
                        var access = new AttributeAccess(
                            new NodeCallbackContext(systemContext, cancellationToken),
                            variable,
                            Attributes.Value,
                            indexRange,
                            nodeToRead.DataEncoding);
                        ServiceResult? denied = middleware != null
                            ? AttributeMiddlewarePipeline.OnReading(middleware, access)
                            : null;
                        denied ??= variable.CheckValueReadable(systemContext);
                        if (denied == null)
                        {
                            ValueReadRequest request = variable.CreateValueReadRequest(
                                indexRange, nodeToRead.DataEncoding);
                            if (!IsCachedValueFresh(request.CachedAt, maxAge, readTime))
                            {
                                (externalReads ??= []).Add(new ExternalReadOperation(
                                    ii, readTime, external, request, access));
                                continue;
                            }

                            // the cache is young enough for the MaxAge: no read of the source.
                            // The value is stamped as verified when the server received it
                            // from the source, so its ServerTimestamp shows its age.
                            ServiceResult cachedResult;
                            (cachedResult, value) = variable.CompleteValueRead(
                                systemContext, request, new ValueReadResult(request.CachedValue), value);
                            AttributeMiddlewarePipeline.OnRead(middleware, access, ref value, ref cachedResult);
                            error = cachedResult;
                            readTime = request.CachedAt;
                            servedFromCacheAt = request.CachedAt;
                        }
                        else
                        {
                            ServiceResult deniedResult = denied;
                            value = value.WithStatus(deniedResult.StatusCode);
                            AttributeMiddlewarePipeline.OnRead(middleware, access, ref value, ref deniedResult);
                            error = deniedResult;
                        }
                    }
                    else
                    {
                        // read the attribute value.
                        (error, value) = await ReadNodeAttributeAsync(
                            systemContext, middleware, node, nodeToRead, indexRange, value, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    value = StampReadTimestamps(nodeToRead.AttributeId, value, error, readTime);
                    if (servedFromCacheAt != DateTimeUtc.MinValue)
                    {
                        // a cached value shows when the server received it, also when the
                        // clock of the source is ahead of the server.
                        value = value.WithServerTimestamp(servedFromCacheAt);
                    }
                }

                responseBytes += SetReadResult(context, operation, variable, value, error, responseBytesLeft);
#if DEBUG
                if (nodeToRead.AttributeId == Attributes.Value)
                {
                    m_logger.Read(nodeToRead.NodeId, value.WrappedValue, nodeToRead.IndexRange);
                }
#endif

                if (responseBytesLeft >= 0 && responseBytes > responseBytesLeft)
                {
                    return;
                }
            }

            if (externalReads != null)
            {
                await ReadExternalValuesAsync(
                    context,
                    systemContext,
                    middleware,
                    operations,
                    externalReads,
                    responseBytesLeft >= 0 ? responseBytesLeft - responseBytes : -1,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Whether the cached value of a variable with an external source answers a Read
        /// with <paramref name="maxAge"/>: a MaxAge of 0 always reads the source, a value
        /// the server did not receive from the source (<paramref name="cachedAt"/> is
        /// <see cref="DateTimeUtc.MinValue"/>) is never served, and a MaxAge of
        /// <see cref="int.MaxValue"/> or more accepts the cache whatever its age.
        /// </summary>
        /// <param name="cachedAt">When the server received the cached value
        /// (<see cref="ValueReadRequest.CachedAt"/>).</param>
        /// <param name="maxAge">The MaxAge of the Read, in milliseconds.</param>
        /// <param name="readTime">When the read started.</param>
        private static bool IsCachedValueFresh(DateTimeUtc cachedAt, double maxAge, DateTimeUtc readTime)
        {
            if (maxAge <= 0 || cachedAt == DateTimeUtc.MinValue)
            {
                return false;
            }
            return maxAge >= int.MaxValue || (readTime - cachedAt).TotalMilliseconds <= maxAge;
        }

        /// <summary>
        /// Reads one attribute of a node through the middleware of the node manager.
        /// </summary>
        private ValueTask<(ServiceResult Result, DataValue Value)> ReadNodeAttributeAsync(
            ServerSystemContext systemContext,
            AttributeMiddleware[]? middleware,
            NodeState node,
            ReadValueId nodeToRead,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken)
        {
            if (middleware == null)
            {
                return ReadConfigurationPermissionAttributeAsync(
                    Server,
                    node,
                    systemContext,
                    nodeToRead.AttributeId,
                    indexRange,
                    nodeToRead.DataEncoding,
                    value,
                    cancellationToken);
            }
            return ReadNodeAttributeWithMiddlewareAsync(
                systemContext, middleware, node, nodeToRead, indexRange, value, cancellationToken);
        }

        /// <summary>
        /// Reads one attribute of a node between the phases of the node manager middleware.
        /// </summary>
        private async ValueTask<(ServiceResult Result, DataValue Value)> ReadNodeAttributeWithMiddlewareAsync(
            ServerSystemContext systemContext,
            AttributeMiddleware[] middleware,
            NodeState node,
            ReadValueId nodeToRead,
            NumericRange indexRange,
            DataValue value,
            CancellationToken cancellationToken)
        {
            var access = new AttributeAccess(
                new NodeCallbackContext(systemContext, cancellationToken),
                node,
                nodeToRead.AttributeId,
                indexRange,
                nodeToRead.DataEncoding);
            ServiceResult? result = AttributeMiddlewarePipeline.OnReading(middleware, access);
            if (result != null)
            {
                value = value.WithWrappedValue(Variant.Null).WithStatus(result.StatusCode);
            }
            else
            {
                (result, value) = await ReadConfigurationPermissionAttributeAsync(
                    Server,
                    node,
                    systemContext,
                    nodeToRead.AttributeId,
                    indexRange,
                    nodeToRead.DataEncoding,
                    value,
                    cancellationToken).ConfigureAwait(false);
            }
            result ??= ServiceResult.Good;
            AttributeMiddlewarePipeline.OnRead(middleware, access, ref value, ref result);
            return (result, value);
        }

        /// <summary>
        /// Sets the timestamps of a value read from an in-memory node.
        /// </summary>
        /// <remarks>
        /// ServerTimestamp reflects when the Server verified the value. A value whose
        /// SourceTimestamp was produced as part of this read (e.g. ServerStatus children)
        /// keeps ServerTimestamp aligned with SourceTimestamp (issue #2771); a
        /// stored/static value is verified now, so ServerTimestamp is stamped with the
        /// current read time to keep it within the requested MaxAge.
        /// A failed read gets no SourceTimestamp the source did not report: it is no sample of
        /// the value, and an aggregate monitored item that samples through this read reports it
        /// as a sampling error instead of passing it to its calculator. A value with a Bad
        /// StatusCode has the SourceTimestamp of the variable.
        /// </remarks>
        private static DataValue StampReadTimestamps(
            uint attributeId,
            DataValue value,
            ServiceResult? error,
            DateTimeUtc readTime)
        {
            if (attributeId == Attributes.Value)
            {
                if (value.SourceTimestamp == DateTimeUtc.MinValue)
                {
                    if (ServiceResult.IsBad(error))
                    {
                        return value.WithServerTimestamp(readTime);
                    }

                    value = value.WithSourceTimestamp(readTime);
                }
                return value.WithServerTimestamp(
                    value.SourceTimestamp >= readTime ? value.SourceTimestamp : readTime);
            }
            if (value.ServerTimestamp == DateTimeUtc.MinValue)
            {
                // For non-value attributes, only ServerTimestamp is relevant.
                return value.WithServerTimestamp(readTime);
            }
            return value;
        }

        private long SetReadResult(
            OperationContext context,
            ReadOperation operation,
            BaseVariableState? variable,
            in DataValue value,
            ServiceResult? error,
            long limit)
        {
            if (limit >= 0 && variable?.OmitValueOnResponseOverflow == true &&
                ServiceResult.IsGoodOrUncertain(error) && StatusCode.IsNotBad(value.StatusCode) &&
                !value.WrappedValue.IsNull)
            {
                DataValue translated = NodeManagerServiceDispatcher.TranslateValue(Server, context, value);
                operation.SetOptionalResult(translated, error, Server.MessageContext, limit);
                // Even a reduced result retains its DataValue encoding mask.
                return 1;
            }
            operation.SetResult(value, error);
            return limit >= 0 ? ResponseSizeEstimator.EstimateValue(value) : 0;
        }

        /// <summary>
        /// Batches external reads by provider and completes them in request order. Optional
        /// results waiting for an earlier provider share a bounded read-ahead allowance.
        /// </summary>
        private async ValueTask ReadExternalValuesAsync(
            OperationContext context,
            ServerSystemContext systemContext,
            AttributeMiddleware[]? middleware,
            ReadOnlyMemory<ReadOperation> operations,
            List<ExternalReadOperation> externalReads,
            long responseBytesLeft,
            CancellationToken cancellationToken)
        {
            var callbackContext = new NodeCallbackContext(systemContext, cancellationToken);
            var results = new ValueReadResult[externalReads.Count];
            // Zero is unread, -1 needs no reservation, positive entries reserve the
            // maximum size of an optional result waiting behind another provider.
            var reservations = new long[externalReads.Count];
            long responseBytes = 0;
            int next = 0;
            while (next < externalReads.Count)
            {
                // the reads of one value I/O, in request order.
                IValueIo provider = externalReads[next].Source.Io;
                var indexes = new List<int>();
                bool gap = false;
                for (int jj = next; jj < externalReads.Count; jj++)
                {
                    if (reservations[jj] != 0)
                    {
                        continue;
                    }
                    ExternalReadOperation read = externalReads[jj];
                    if (!ReferenceEquals(read.Source.Io, provider))
                    {
                        gap = true;
                        continue;
                    }
                    long reservation = -1;
                    if (gap && responseBytesLeft >= 0 &&
                        read.Access.Node is BaseVariableState { OmitValueOnResponseOverflow: true } variable)
                    {
                        reservation = ReadAheadSize(variable);
                        if (!operations.Span[read.Index].TryReserveReadAhead(
                            reservation, responseBytesLeft - responseBytes))
                        {
                            break;
                        }
                    }
                    indexes.Add(jj);
                    reservations[jj] = reservation;
                }

                var batch = new ValueIoRead[indexes.Count];
                for (int jj = 0; jj < batch.Length; jj++)
                {
                    ExternalReadOperation read = externalReads[indexes[jj]];
                    batch[jj] = new ValueIoRead(
                        (BaseVariableState)read.Access.Node, read.Source.Address, read.Request);
                }

                try
                {
                    await provider.ReadAsync(callbackContext, batch).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException ||
                    !cancellationToken.IsCancellationRequested)
                {
                    ServiceResult error = ServiceResult.Create(
                        e, StatusCodes.BadUnexpectedError, "Failed to read the external values.");
                    for (int jj = 0; jj < batch.Length; jj++)
                    {
                        batch[jj].Result = ValueReadResult.FromError(error);
                    }
                }

                for (int jj = 0; jj < batch.Length; jj++)
                {
                    results[indexes[jj]] = batch[jj].Result;
                    batch[jj] = default;
                }

                while (next < externalReads.Count && reservations[next] != 0)
                {
                    ExternalReadOperation read = externalReads[next];
                    ReadOperation operation = operations.Span[read.Index];
                    if (reservations[next] > 0)
                    {
                        operation.ReleaseReadAhead(reservations[next]);
                    }
                    var variable = (BaseVariableState)read.Access.Node;
                    (ServiceResult error, DataValue value) = variable.CompleteValueRead(
                        systemContext, read.Request, results[next], new DataValue());
                    results[next++] = default;
                    AttributeMiddlewarePipeline.OnRead(middleware, read.Access, ref value, ref error);
                    value = StampReadTimestamps(Attributes.Value, value, error, read.ReadTime);
                    responseBytes += SetReadResult(
                        context, operation, variable, value, error, responseBytesLeft);
                    if (responseBytesLeft >= 0 && responseBytes > responseBytesLeft)
                    {
                        return;
                    }
                }
            }
        }

        private long ReadAheadSize(BaseVariableState variable)
        {
            // Cached lengths are not bounds on the next sample. Fixed-width scalars
            // occupy at most a Guid plus the Variant tag. For variable-length data
            // reserve the encoding quota, or defer if there is no finite bound.
            if (variable.ValueRank == ValueRanks.Scalar)
            {
                BuiltInType type = TypeInfo.GetBuiltInType(variable.DataType);
                if (TypeInfo.IsValueType(type) || type == BuiltInType.Enumeration)
                {
                    return 1 + 16;
                }
                int maximum = type switch
                {
                    BuiltInType.String => Server.MessageContext.MaxStringLength,
                    BuiltInType.ByteString => Server.MessageContext.MaxByteStringLength,
                    _ => 0
                };
                if (maximum > 0)
                {
                    return 1L + sizeof(int) + maximum;
                }
            }
            return long.MaxValue;
        }

        /// <summary>
        /// A Value read of a variable with an external source, deferred to the batch of
        /// its provider.
        /// </summary>
        private readonly record struct ExternalReadOperation(
            int Index,
            DateTimeUtc ReadTime,
            ExternalValueSource Source,
            ValueReadRequest Request,
            AttributeAccess Access);

        /// <summary>
        /// Adds a middleware to the attribute pipeline of the nodes of this node manager.
        /// It runs on the Read and Write services, outside the middleware of the node, after
        /// the middleware added before it. The pipeline starts with
        /// <see cref="InstrumentRangeMiddleware"/>.
        /// </summary>
        /// <param name="middleware">The middleware.</param>
        /// <exception cref="ArgumentNullException"><paramref name="middleware"/> is <c>null</c>.</exception>
        public void UseMiddleware(AttributeMiddleware middleware)
        {
            if (middleware == null)
            {
                throw new ArgumentNullException(nameof(middleware));
            }
            AttributeMiddleware[]? current;
            do
            {
                current = Volatile.Read(ref m_middleware);
            }
            while (Interlocked.CompareExchange(
                ref m_middleware,
                AttributeMiddlewarePipeline.Append(current, middleware),
                current) != current);
        }

        /// <summary>
        /// Removes a middleware from the attribute pipeline of the node manager.
        /// </summary>
        /// <param name="middleware">The middleware.</param>
        /// <returns><c>true</c> if the middleware was removed.</returns>
        public bool RemoveMiddleware(AttributeMiddleware middleware)
        {
            AttributeMiddleware[]? current;
            AttributeMiddleware[]? updated;
            do
            {
                current = Volatile.Read(ref m_middleware);
                if (current == null || Array.IndexOf(current, middleware) < 0)
                {
                    return false;
                }
                updated = [.. current.Where(m => !ReferenceEquals(m, middleware))];
                if (updated.Length == 0)
                {
                    updated = null;
                }
            }
            while (Interlocked.CompareExchange(ref m_middleware, updated, current) != current);
            return true;
        }

        /// <summary>
        /// The middleware of the node manager, in the order it runs.
        /// </summary>
        public IReadOnlyList<AttributeMiddleware> Middleware =>
            (IReadOnlyList<AttributeMiddleware>?)Volatile.Read(ref m_middleware) ?? [];

        /// <summary>
        /// The attribute pipeline of the node manager; <c>null</c> when empty.
        /// </summary>
        private AttributeMiddleware[]? m_middleware = [InstrumentRangeMiddleware.Instance];

        /// <summary>
        /// Returns the handle of an operation handle the dispatcher routed to this node
        /// manager: the handle itself, or a validated handle of an in-memory node routed
        /// by the default handle lookup. Creates the handle only for an operation that
        /// needs one (a monitored item or a history hook keeps it).
        /// </summary>
        private static NodeHandle? GetOperationHandle(NodeHandle? handle, NodeState? node)
        {
            return handle ?? (node != null ? new NodeHandle(node.NodeId, node) : null);
        }

        /// <summary>
        /// Returns the in-memory node <paramref name="nodeId"/> of this node manager without
        /// allocating a <see cref="NodeHandle"/>, or <c>null</c> when it is not one of the
        /// <see cref="PredefinedNodes"/> or the node manager resolves its handles itself.
        /// </summary>
        /// <remarks>
        /// For a node of <see cref="PredefinedNodes"/>, the
        /// <see cref="GetManagerHandleAsync(ServerSystemContext, NodeId, IDictionary{NodeId, NodeState}, CancellationToken)"/>
        /// of this class and of <see cref="Fluent.FluentNodeManagerBase"/> returns a validated handle
        /// of the node, which <see cref="ValidateNodeAsync"/> resolves to that node again. A
        /// node manager that overrides a member of that lookup gets <c>null</c>, so its callers
        /// take the handle path.
        /// </remarks>
        internal NodeState? FindNodeWithDefaultLookup(NodeId nodeId)
        {
            if (!UsesDefaultHandleLookup() || !IsNodeIdInNamespace(nodeId))
            {
                return null;
            }

            return PredefinedNodes.TryGetValue(nodeId, out NodeState? node) ? node : null;
        }

        /// <summary>
        /// Whether the node manager resolves handles with the members of this class and of
        /// <see cref="Fluent.FluentNodeManagerBase"/> only (see <see cref="FindNodeWithDefaultLookup"/>).
        /// </summary>
        private bool UsesDefaultHandleLookup()
        {
            int state = Volatile.Read(ref m_defaultHandleLookup);
            if (state == 0)
            {
                // the delegates bind to the overrides of the type.
                state = IsDefaultLookupMember(new Func<NodeId, CancellationToken, ValueTask<NodeHandle?>>(
                        GetManagerHandleAsync).Method) &&
                    IsDefaultLookupMember(new Func<NodeId, CancellationToken, ValueTask<NodeHandle?>>(
                        ((IAsyncNodeManager)this).GetManagerHandleAsync).Method) &&
                    IsDefaultLookupMember(new Func<ServerSystemContext, NodeId, IDictionary<NodeId, NodeState>, CancellationToken, ValueTask<NodeHandle>>(
                        GetManagerHandleAsync).Method) &&
                    IsDefaultLookupMember(new Func<NodeId, bool>(IsNodeIdInNamespace).Method) &&
                    IsDefaultLookupMember(new Func<NodeHandle?, NodeHandle?>(IsHandleInNamespace).Method) &&
                    IsDefaultLookupMember(new Func<ServerSystemContext, NodeHandle, IDictionary<NodeId, NodeState>, CancellationToken, ValueTask<NodeState>>(
                        ValidateNodeAsync).Method) &&
                    IsDefaultLookupMember(new Func<ServerSystemContext, NodeHandle, IDictionary<NodeId, NodeState>, CancellationToken, ValueTask<NodeState>>(
                        FindNodeInCacheAsync).Method)
                    ? 1
                    : 2;
                Volatile.Write(ref m_defaultHandleLookup, state);
            }
            return state == 1;
        }

        /// <summary>
        /// Whether a Browse can take the attributes of a target from <paramref name="target"/>, a node
        /// <see cref="FindNodeWithDefaultLookup"/> returned, with the same outcome as
        /// <see cref="GetNodeMetadataAsync"/>, which reads all metadata attributes.
        /// </summary>
        internal async ValueTask<bool> IsNodeMetadataInMemoryAsync(
            OperationContext context,
            NodeState target,
            CancellationToken cancellationToken)
        {
            if (!HasDefaultMember(DefaultMembers.NodeMetadata) ||
                !target.HasDefaultAttributeReads ||
                RequiresDynamicPermissionReads(target))
            {
                return false;
            }

            // unreadable namespace defaults fail the metadata read.
            NamespaceDefaultPermissions defaults = await NamespaceDefaultPermissionReader.ReadAsync(
                Server,
                GetOperationSystemContext(context),
                target.NodeId.NamespaceIndex,
                cancellationToken).ConfigureAwait(false);
            return StatusCode.IsGood(defaults.Status);
        }

        /// <summary>
        /// Whether the node manager has the implementation of this class for <paramref name="member"/>.
        /// </summary>
        private bool HasDefaultMember(DefaultMembers member)
        {
            int members = Volatile.Read(ref m_defaultMembers);
            if (members == 0)
            {
                // the delegates bind to the overrides of the type.
                DefaultMembers found = DefaultMembers.Checked;
                if (new Func<OperationContext, NodeId, PermissionType, CancellationToken, ValueTask<ServiceResult>>(
                    ValidateRolePermissionsAsync).Method.DeclaringType == typeof(AsyncCustomNodeManager))
                {
                    found |= DefaultMembers.RolePermissionCheck;
                }
                if (new Func<OperationContext, NodeHandle, BrowseResultMask, CancellationToken, ValueTask<NodeMetadata?>>(
                    ((IAsyncNodeManager)this).GetNodeMetadataAsync).Method.DeclaringType ==
                    typeof(AsyncCustomNodeManager))
                {
                    found |= DefaultMembers.NodeMetadata;
                }
                members = (int)found;
                Volatile.Write(ref m_defaultMembers, members);
            }
            return ((DefaultMembers)members & member) != 0;
        }

        /// <summary>
        /// The members a derived node manager can replace that a Browse otherwise shortcuts.
        /// </summary>
        [Flags]
        private enum DefaultMembers
        {
            /// <summary>
            /// The type of the node manager was not checked yet.
            /// </summary>
            None = 0,

            /// <summary>
            /// The type of the node manager was checked.
            /// </summary>
            Checked = 1,

            /// <summary>
            /// <see cref="ValidateRolePermissionsAsync"/> is not overridden.
            /// </summary>
            RolePermissionCheck = 2,

            /// <summary>
            /// <see cref="IAsyncNodeManager.GetNodeMetadataAsync"/> is not implemented again.
            /// </summary>
            NodeMetadata = 4
        }

        /// <summary>
        /// The <see cref="DefaultMembers"/> of the type, or 0 until they are checked.
        /// </summary>
        private int m_defaultMembers;

        /// <summary>
        /// Whether a member of the handle lookup is the implementation of this class or of
        /// <see cref="Fluent.FluentNodeManagerBase"/>.
        /// </summary>
        private static bool IsDefaultLookupMember(MethodInfo method)
        {
            Type? declaringType = method.DeclaringType;
            return declaringType == typeof(AsyncCustomNodeManager) ||
                declaringType == typeof(Fluent.FluentNodeManagerBase);
        }

        /// <summary>
        /// 0 until <see cref="UsesDefaultHandleLookup"/> checked the type, then 1 for the
        /// default lookup and 2 for an overridden one.
        /// </summary>
        private int m_defaultHandleLookup;

        /// <summary>
        /// Finds a node in the dynamic cache.
        /// </summary>
        /// <param name="context">The current context.</param>
        /// <param name="handle">The node handle.</param>
        /// <param name="cache">The cache to search.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The node if found. Null otherwise.</returns>
        protected virtual ValueTask<NodeState> FindNodeInCacheAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            // not valid if no root.
            if (handle == null)
            {
                return default;
            }

            // check if previously validated.
            if (handle.Validated)
            {
                return new ValueTask<NodeState>(handle.Node);
            }

            // construct id for root node.
            NodeId rootId = handle.RootId;

            if (cache != null)
            {
                // lookup component in local cache for request.
                if (cache.TryGetValue(handle.NodeId, out NodeState? target))
                {
                    return new ValueTask<NodeState>(target);
                }

                // lookup root in local cache for request.
                if (!string.IsNullOrEmpty(handle.ComponentPath) &&
                    cache.TryGetValue(rootId, out target))
                {
                    NodeState? child = target.FindChildBySymbolicName(
                        context,
                        handle.ComponentPath);

                    // component exists.
                    if (child != null)
                    {
                        return new ValueTask<NodeState>(child);
                    }
                }
            }

            // lookup component in shared cache.
            return new ValueTask<NodeState>(LookupNodeInComponentCache(context, handle)!);
        }

        /// <summary>
        /// Marks the handle as validated and saves the node in the dynamic cache.
        /// </summary>
        protected virtual NodeState ValidationComplete(
            ServerSystemContext context,
            NodeHandle handle,
            NodeState node,
            IDictionary<NodeId, NodeState> cache)
        {
            handle.Node = node;
            handle.Validated = true;

            if (cache != null && handle != null)
            {
                cache[handle.NodeId] = node;
            }

            return node;
        }

        /// <summary>
        /// Returns the node of a handle, which <see cref="ValidateNodeAsync"/> provides when the
        /// node is not in memory, and the context of this node manager for the operation.
        /// </summary>
        internal async ValueTask<(NodeState? Node, ServerSystemContext Context)> ResolveHandleAsync(
            OperationContext? context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context!);
            NodeState? node = handle.Node;
            if (node == null)
            {
                var cache = new Dictionary<NodeId, NodeState>();
                TakeLookupCache(handle, cache);
                node = await ValidateNodeAsync(systemContext, handle, cache, cancellationToken)
                    .ConfigureAwait(false);
            }
            return (node, systemContext);
        }

        /// <summary>
        /// Verifies that the specified node exists.
        /// </summary>
        protected virtual async ValueTask<NodeState> ValidateNodeAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            // lookup in cache.
            NodeState target = await FindNodeInCacheAsync(context, handle, cache, cancellationToken).ConfigureAwait(false);

            if (target != null)
            {
                handle.Node = target;
                handle.Validated = true;
                return handle.Node;
            }

            // return default.
            return handle.Node;
        }

        /// <summary>
        /// Writes the value for the specified attributes.
        /// </summary>
        /// <remarks>
        /// An in-memory node is written with the range, OptionSet and audit handling of the
        /// node manager; a node whose handle still has to be validated is validated with
        /// <see cref="ValidateNodeAsync"/> and written to the underlying system.
        /// </remarks>
        public virtual async ValueTask WriteAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            AttributeMiddleware[]? middleware = Volatile.Read(ref m_middleware);

            // The cache shares the nodes resolved for one operation with the others of the
            // request; created by the first validation.
            IDictionary<NodeId, NodeState>? operationCache = null;

            // Value writes of external variables, written with one call of each value I/O.
            List<ExternalWriteOperation>? externalWrites = null;

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            for (int ii = 0; ii < operations.Length; ii++)
            {
                WriteOperation operation = operations.Span[ii];
                WriteValue nodeToWrite = operation.Request;
                NumericRange indexRange = operation.IndexRange;

                // index range is not supported.
                if (nodeToWrite.AttributeId != Attributes.Value &&
                    !string.IsNullOrEmpty(nodeToWrite.IndexRange))
                {
                    operation.SetError(StatusCodes.BadWriteNotSupported);
                    continue;
                }

                NodeState? node = operation.Node;
                bool inMemory = node != null;
                if (node == null)
                {
                    if (operation.Handle is not { } handle)
                    {
                        continue;
                    }

                    // validates the node and writes the value to the underlying system.
                    (NodeState? source, ServiceResult? error) = await ValidateNodeForOperationAsync(
                        systemContext,
                        handle,
                        operationCache ??= new Dictionary<NodeId, NodeState>(),
                        cancellationToken).ConfigureAwait(false);

                    if (source == null)
                    {
                        operation.SetError(error ?? StatusCodes.BadNodeIdUnknown);
                        continue;
                    }
                    node = source;
                }

                // the middleware of the node manager runs around the write.
                DataValue valueToWrite = nodeToWrite.Value;
                AttributeAccess access = default;
                if (middleware != null)
                {
                    access = new AttributeAccess(
                        new NodeCallbackContext(systemContext, cancellationToken),
                        node,
                        nodeToWrite.AttributeId,
                        indexRange,
                        QualifiedName.Null);
                    ServiceResult? rejected = AttributeMiddlewarePipeline.OnWriting(
                        middleware, access, ref valueToWrite);
                    if (rejected != null)
                    {
                        AttributeMiddlewarePipeline.OnWritten(middleware, access, valueToWrite, rejected);
                        operation.SetError(rejected);
                        continue;
                    }
                }

                // a Value write of an external variable goes into the batch of its value I/O.
                // An OptionSet write merges with the cached bits, so it stays on the node's
                // serialized path where each merge sees the value the previous write committed.
                if (nodeToWrite.AttributeId == Attributes.Value &&
                    node is BaseVariableState { ValueSource: ExternalValueSource { Writable: true } external } variable &&
                    variable.Middleware.Count == 0 &&
                    node is not PropertyState &&
                    !(inMemory && OptionSetWriteMerge.MayMerge(valueToWrite.WrappedValue)))
                {
                    ExternalWriteOperation? deferred = await PrepareExternalWriteAsync(
                        systemContext,
                        operation,
                        ii,
                        inMemory,
                        variable,
                        external,
                        valueToWrite,
                        access,
                        middleware,
                        cancellationToken).ConfigureAwait(false);
                    if (deferred != null)
                    {
                        (externalWrites ??= []).Add(deferred);
                    }
                    continue;
                }

                // operations on one node are serialized; different nodes are written concurrently.
                ServiceResult? result;
                NodeOperationLocks.Releaser nodeLock = RequiresNodeWriteLock(node, nodeToWrite, valueToWrite)
                    ? await m_nodeWriteLocks.AcquireAsync(node.NodeId, cancellationToken).ConfigureAwait(false)
                    : default;
                using (nodeLock)
                {
                    if (inMemory)
                    {
                        result = await WriteNodeAsync(systemContext, nodeToWrite, indexRange, valueToWrite, node, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        // Async path — see ReadAsync for the locking rationale.
                        result = await node.WriteAttributeAsync(
                            systemContext,
                            nodeToWrite.AttributeId,
                            indexRange,
                            valueToWrite,
                            cancellationToken).ConfigureAwait(false);

                        // updates to source finished - report changes to monitored items.
                        await node.ClearChangeMasksAsync(systemContext, false, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                AttributeMiddlewarePipeline.OnWritten(middleware, access, valueToWrite, result ?? ServiceResult.Good);
                operation.SetError(result);
            }

            if (externalWrites != null)
            {
                await WriteExternalValuesAsync(
                    systemContext, middleware, operations, externalWrites, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Whether a write must hold the lock of its node. A plain write of a stored Value
        /// commits atomically inside the variable and needs none; everything that reads
        /// before it writes does: an index range or OptionSet merge, the old value of an
        /// audit event, the semantic-change check of a Property, a callback or middleware
        /// of the node (which may assume writes of its node never overlap), and every
        /// other attribute.
        /// </summary>
        private bool RequiresNodeWriteLock(NodeState node, WriteValue nodeToWrite, DataValue valueToWrite)
        {
            return !(nodeToWrite.AttributeId == Attributes.Value &&
                node is BaseVariableState { ValueSource: StoredValueSource } variable &&
                node is not PropertyState &&
                variable.Middleware.Count == 0 &&
                string.IsNullOrEmpty(nodeToWrite.IndexRange) &&
                valueToWrite.WrappedValue.TypeInfo.BuiltInType != BuiltInType.ExtensionObject &&
                Server?.Auditing != true);
        }

        /// <summary>
        /// Runs the checks of a Value write of an external variable before its value I/O is
        /// called: the OptionSet merge, the old value for the audit event and the checks of the
        /// variable. Completes the operation when the write is rejected.
        /// </summary>
        /// <returns>The prepared write, or <c>null</c> when the operation is complete.</returns>
        private async ValueTask<ExternalWriteOperation?> PrepareExternalWriteAsync(
            ServerSystemContext systemContext,
            WriteOperation operation,
            int index,
            bool inMemory,
            BaseVariableState variable,
            ExternalValueSource external,
            DataValue valueToWrite,
            AttributeAccess access,
            AttributeMiddleware[]? middleware,
            CancellationToken cancellationToken)
        {
            WriteValue nodeToWrite = operation.Request;
            NumericRange indexRange = operation.IndexRange;
            Variant oldValue = default;
            if (inMemory)
            {
                // an OptionSet write is validated and merged with the stored bits (Part 3 8.40).
                ServiceResult? optionSetResult = OptionSetWriteMerge.Apply(
                    systemContext,
                    variable,
                    indexRange,
                    ref valueToWrite);
                if (optionSetResult != null)
                {
                    AttributeMiddlewarePipeline.OnWritten(middleware, access, valueToWrite, optionSetResult);
                    operation.SetError(optionSetResult);
                    return null;
                }

                if (Server?.Auditing == true)
                {
                    // the old value for the audit event, read before the batch.
                    (_, DataValue oldDataValue) = await variable.ReadAttributeAsync(
                        systemContext,
                        Attributes.Value,
                        indexRange,
                        QualifiedName.Null,
                        new DataValue(),
                        cancellationToken).ConfigureAwait(false);
                    oldValue = oldDataValue.WrappedValue;
                }
            }

            ServiceResult? rejected = variable.PrepareValueWrite(
                systemContext,
                indexRange,
                valueToWrite,
                out ValueWriteRequest request,
                out Action? afterCommit);
            if (rejected != null)
            {
                if (inMemory)
                {
                    Server?.ReportAuditWriteUpdateEvent(
                        systemContext, nodeToWrite, oldValue, rejected.StatusCode, m_logger);
                }
                AttributeMiddlewarePipeline.OnWritten(middleware, access, valueToWrite, rejected);
                operation.SetError(rejected);
                return null;
            }

            return new ExternalWriteOperation(
                index, inMemory, variable, external, request, afterCommit, valueToWrite, oldValue, access);
        }

        /// <summary>
        /// Writes the values of the external variables with one call of each value I/O, then
        /// completes their operations in request order: stores the accepted values, reports
        /// the audit events and the changes to monitored items.
        /// </summary>
        private async ValueTask WriteExternalValuesAsync(
            ServerSystemContext systemContext,
            AttributeMiddleware[]? middleware,
            ReadOnlyMemory<WriteOperation> operations,
            List<ExternalWriteOperation> externalWrites,
            CancellationToken cancellationToken)
        {
            var callbackContext = new NodeCallbackContext(systemContext, cancellationToken);
            var results = new AttributeWriteResult[externalWrites.Count];
            long[] tickets = new long[externalWrites.Count];
            var done = new bool[externalWrites.Count];
            for (int ii = 0; ii < externalWrites.Count; ii++)
            {
                if (done[ii])
                {
                    continue;
                }

                // the writes of one value I/O, in request order.
                IValueIo io = externalWrites[ii].Source.Io;
                var indexes = new List<int>();
                for (int jj = ii; jj < externalWrites.Count; jj++)
                {
                    if (!done[jj] && ReferenceEquals(externalWrites[jj].Source.Io, io))
                    {
                        indexes.Add(jj);
                        done[jj] = true;
                    }
                }

                var batch = new ValueIoWrite[indexes.Count];
                for (int jj = 0; jj < batch.Length; jj++)
                {
                    ExternalWriteOperation write = externalWrites[indexes[jj]];
                    batch[jj] = new ValueIoWrite(write.Variable, write.Source.Address, write.Request);
                }

                try
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        // a cancelled request starts no further value I/O.
                        for (int jj = 0; jj < batch.Length; jj++)
                        {
                            batch[jj].Result = new AttributeWriteResult(StatusCodes.BadRequestCancelledByClient);
                        }
                    }
                    else
                    {
                        await io.WriteAsync(callbackContext, batch).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // the writes the value I/O accepted before the cancellation are on the
                    // device and still complete below; the others are cancelled.
                    for (int jj = 0; jj < batch.Length; jj++)
                    {
                        if (!ServiceResult.IsGood(batch[jj].Result.Result))
                        {
                            batch[jj].Result = new AttributeWriteResult(StatusCodes.BadRequestCancelledByClient);
                        }
                    }
                }
                catch (Exception e)
                {
                    ServiceResult error = ServiceResult.Create(
                        e, StatusCodes.BadUnexpectedError, "Failed to write the external values.");
                    for (int jj = 0; jj < batch.Length; jj++)
                    {
                        batch[jj].Result = new AttributeWriteResult(error);
                    }
                }

                for (int jj = 0; jj < batch.Length; jj++)
                {
                    results[indexes[jj]] = batch[jj].Result;
                    // the order the source accepted the writes in: a commit of this request
                    // after other value I/O never replaces a value the source took later.
                    tickets[indexes[jj]] = batch[jj].Variable.TakeSourceTicket();
                }
            }

            for (int ii = 0; ii < externalWrites.Count; ii++)
            {
                ExternalWriteOperation write = externalWrites[ii];
                WriteOperation operation = operations.Span[write.Index];
                ServiceResult result = write.Variable.CompleteDeferredValueWrite(
                    write.Request, results[ii], write.AfterCommit, tickets[ii]);
                if (write.InMemory)
                {
                    Server?.ReportAuditWriteUpdateEvent(
                        systemContext,
                        operation.Request,
                        write.OldValue,
                        result.StatusCode,
                        m_logger);
                }

                if (ServiceResult.IsGood(result))
                {
                    // updates to source finished - report changes to monitored items, also
                    // when the request was cancelled meanwhile: the value is on the device.
                    await write.Variable.ClearChangeMasksAsync(systemContext, write.InMemory, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                AttributeMiddlewarePipeline.OnWritten(middleware, write.Access, write.Value, result);
                operation.SetError(result);
            }
        }

        /// <summary>
        /// A Value write of a variable with an external source, deferred to the batch of its
        /// value I/O.
        /// </summary>
        private sealed record class ExternalWriteOperation(
            int Index,
            bool InMemory,
            BaseVariableState Variable,
            ExternalValueSource Source,
            ValueWriteRequest Request,
            Action? AfterCommit,
            DataValue Value,
            Variant OldValue,
            AttributeAccess Access);

        /// <summary>
        /// Writes one attribute of an in-memory node: merges an OptionSet, audits the
        /// write and reports semantic and value changes. The middleware of the node
        /// manager (with the InstrumentRange check of an AnalogItem) ran before.
        /// </summary>
        /// <returns>The result of the write.</returns>
        private async ValueTask<ServiceResult?> WriteNodeAsync(
            ServerSystemContext systemContext,
            WriteValue nodeToWrite,
            NumericRange indexRange,
            DataValue valueToWrite,
            NodeState node,
            CancellationToken cancellationToken)
        {
            // an OptionSet write is validated and merged with the stored bits (Part 3 8.40).
            if (nodeToWrite.AttributeId == Attributes.Value &&
                node is BaseVariableState variableToWrite)
            {
                ServiceResult? optionSetResult = OptionSetWriteMerge.Apply(
                    systemContext,
                    variableToWrite,
                    indexRange,
                    ref valueToWrite);

                if (optionSetResult != null)
                {
                    return optionSetResult;
                }
            }

#if DEBUG
            m_logger.Write(nodeToWrite.NodeId, nodeToWrite.Value.WrappedValue, nodeToWrite.IndexRange);
#endif
            var propertyState = node as PropertyState;
            Variant previousPropertyValue = propertyState?.Value ?? default;
            Variant oldValue = default;

            if (Server?.Auditing == true)
            {
                //current server supports auditing
                // read the old value for the purpose of auditing
                var oldDataValue = new DataValue();
                (_, oldDataValue) = await node.ReadAttributeAsync(
                    systemContext,
                    nodeToWrite.AttributeId,
                    indexRange,
                    QualifiedName.Null,
                    oldDataValue,
                    cancellationToken).ConfigureAwait(false);
                oldValue = oldDataValue.WrappedValue;
            }

            // write the attribute value.
            ServiceResult? error = await node.WriteAttributeAsync(
                systemContext,
                nodeToWrite.AttributeId,
                indexRange,
                valueToWrite,
                cancellationToken).ConfigureAwait(false);

            // report the write value audit event
            Server.ReportAuditWriteUpdateEvent(
                systemContext,
                nodeToWrite,
                oldValue,
                error?.StatusCode ?? StatusCodes.Good,
                m_logger);

            if (!ServiceResult.IsGood(error))
            {
                return error;
            }

            if (propertyState != null && nodeToWrite.AttributeId == Attributes.Value)
            {
                // compare the stored value after the write: the written DataValue
                // (possibly an IndexRange slice) is not comparable with the old value.
                CheckIfSemanticsHaveChanged(
                    systemContext,
                    propertyState,
                    propertyState.Value,
                    previousPropertyValue);
            }

            // updates to source finished - report changes to pushed monitored items (sampled
            // items see the change at their next sample).
            await node.ClearChangeMasksAsync(systemContext, true, cancellationToken)
                .ConfigureAwait(false);

            return error;
        }

        /// <summary>
        /// Reports that server or application code changed the value of a Property, so that
        /// a change of a Property with semantic meaning is handled like a change made through
        /// the Write service (Part 3 5.6.2): a SemanticChangeEvent is raised and the
        /// SemanticsChanged bit is set on the next value notification of the monitored items
        /// of the Property's owner.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Assigning a Property value directly (for example <c>analogItem.EURange.Value = ...</c>)
        /// does not raise a SemanticChangeEvent by itself. Call this method after such an
        /// assignment, passing the value the Property had before.
        /// </para>
        /// <para>
        /// A change is reported only if the value differs from
        /// <paramref name="previousValue"/> and the Property has semantic meaning: its
        /// AccessLevelEx has the SemanticChange bit set, or it is one of the Properties that
        /// Part 8 defines as semantic for the owning DataItem (EURange, EngineeringUnits,
        /// InstrumentRange, Title, AxisDefinition, X/Y/ZAxisDefinition, TrueState, FalseState,
        /// EnumStrings). Use <see cref="ReportSemanticChange(ISystemContext, PropertyState)"/>
        /// to report a change unconditionally.
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the change; the node manager's context if <c>null</c>.</param>
        /// <param name="property">The Property whose value was changed.</param>
        /// <param name="previousValue">The value of the Property before the change.</param>
        /// <returns><c>true</c> if a semantic change was reported.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="property"/> is <c>null</c>.</exception>
        public bool ReportPropertyValueChanged(
            ISystemContext? context,
            PropertyState property,
            Variant previousValue)
        {
            if (property == null)
            {
                throw new ArgumentNullException(nameof(property));
            }

            return CheckIfSemanticsHaveChanged(
                context ?? SystemContext,
                property,
                property.Value,
                previousValue,
                force: false);
        }

        /// <summary>
        /// Reports unconditionally that the semantics of the owner of
        /// <paramref name="property"/> changed (Part 3 5.6.2): a SemanticChangeEvent is raised
        /// for the owner and the SemanticsChanged bit is set on the next value notification of
        /// the monitored items of the owner's Value.
        /// </summary>
        /// <param name="context">The context of the change; the node manager's context if <c>null</c>.</param>
        /// <param name="property">The Property whose change altered the semantics of its owner.</param>
        /// <exception cref="ArgumentNullException"><paramref name="property"/> is <c>null</c>.</exception>
        public void ReportSemanticChange(ISystemContext? context, PropertyState property)
        {
            if (property == null)
            {
                throw new ArgumentNullException(nameof(property));
            }

            CheckIfSemanticsHaveChanged(
                context ?? SystemContext,
                property,
                default,
                default,
                force: true);
        }

        private bool CheckIfSemanticsHaveChanged(
            ISystemContext systemContext,
            PropertyState property,
            Variant newPropertyValue,
            Variant previousPropertyValue,
            bool force = false)
        {
            // check if the changed property is one that can trigger semantic changes
            string? propertyName = property.BrowseName.Name;
            bool hasSemanticChangeFlag = force || HasSemanticChangeFlag(property);

            if (!hasSemanticChangeFlag &&
                propertyName is not BrowseNames.EURange
                    and not BrowseNames.InstrumentRange
                    and not BrowseNames.EngineeringUnits
                    and not BrowseNames.Title
                    and not BrowseNames.AxisDefinition
                    and not BrowseNames.FalseState
                    and not BrowseNames.TrueState
                    and not BrowseNames.EnumStrings
                    and not BrowseNames.XAxisDefinition
                    and not BrowseNames.YAxisDefinition
                    and not BrowseNames.ZAxisDefinition)
            {
                return false;
            }

            // ceck if property value changed
            if (!force && Utils.IsEqual(newPropertyValue, previousPropertyValue))
            {
                return false;
            }

            // the SemanticChangeEvent is raised once per change, whether or not the
            // owning node is monitored (Part 3 5.6.2).
            NodeState? changedNode = property.Parent;
            if (changedNode != null &&
                !hasSemanticChangeFlag &&
                !IsSemanticChangeProperty(changedNode, propertyName))
            {
                return false;
            }

            foreach (KeyValuePair<uint, IMonitoredItem> kvp in MonitoredItems)
            {
                if (kvp.Value.DataChangeItem is not { } monitoredItem ||
                    monitoredItem.AttributeId != Attributes.Value)
                {
                    continue;
                }

                // Try to get the node from the handle
                if (monitoredItem.ManagerHandle is not { } handle || handle.Node == null)
                {
                    continue;
                }

                NodeState node = handle.Node;
                BaseInstanceState? propertyState = node.FindChild(
                    systemContext,
                    property.BrowseName);

                if (propertyState != null &&
                    propertyState.NodeId == property.NodeId &&
                    (hasSemanticChangeFlag || IsSemanticChangeProperty(node, propertyName)))
                {
                    m_monitoredItemManager.TryQueueSemanticResample(node, monitoredItem);

                    changedNode ??= node;
                }
            }

            if (changedNode != null)
            {
                RaiseSemanticChangeEvent(systemContext, changedNode, property);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Returns true if the property's AccessLevel(Ex) has the SemanticChange bit set;
        /// a change of such a property raises a SemanticChangeEvent (Part 3 5.6.2).
        /// </summary>
        internal static bool HasSemanticChangeFlag(PropertyState property)
        {
            return (property.AccessLevelEx & AccessLevels.SemanticChange) != 0;
        }

        /// <summary>
        /// Returns true if a change of the named property changes the semantics of the node.
        /// </summary>
        internal static bool IsSemanticChangeProperty(NodeState node, string? propertyName)
        {
            return (
                    node is AnalogItemState &&
                    (propertyName == BrowseNames.EURange ||
                        propertyName == BrowseNames.EngineeringUnits)
                ) ||
                (
                    node is TwoStateDiscreteState &&
                    (propertyName == BrowseNames.FalseState ||
                        propertyName == BrowseNames.TrueState)
                ) ||
                (node is MultiStateDiscreteState &&
                    (propertyName == BrowseNames.EnumStrings)) ||
                (
                    node is ArrayItemState &&
                    (
                        propertyName == BrowseNames.InstrumentRange ||
                        propertyName == BrowseNames.EURange ||
                        propertyName == BrowseNames.EngineeringUnits ||
                        propertyName == BrowseNames.Title)
                ) ||
                (
                    (node is YArrayItemState || node is XYArrayItemState) &&
                    (
                        propertyName == BrowseNames.InstrumentRange ||
                        propertyName == BrowseNames.EURange ||
                        propertyName == BrowseNames.EngineeringUnits ||
                        propertyName == BrowseNames.Title ||
                        propertyName == BrowseNames.XAxisDefinition)
                ) ||
                (
                    node is ImageItemState &&
                    (
                        propertyName == BrowseNames.InstrumentRange ||
                        propertyName == BrowseNames.EURange ||
                        propertyName == BrowseNames.EngineeringUnits ||
                        propertyName == BrowseNames.Title ||
                        propertyName == BrowseNames.XAxisDefinition ||
                        propertyName == BrowseNames.YAxisDefinition)
                ) ||
                (
                    node is CubeItemState &&
                    (
                        propertyName == BrowseNames.InstrumentRange ||
                        propertyName == BrowseNames.EURange ||
                        propertyName == BrowseNames.EngineeringUnits ||
                        propertyName == BrowseNames.Title ||
                        propertyName == BrowseNames.XAxisDefinition ||
                        propertyName == BrowseNames.YAxisDefinition ||
                        propertyName == BrowseNames.ZAxisDefinition)
                ) ||
                (
                    node is NDimensionArrayItemState &&
                    (
                        propertyName == BrowseNames.InstrumentRange ||
                        propertyName == BrowseNames.EURange ||
                        propertyName == BrowseNames.EngineeringUnits ||
                        propertyName == BrowseNames.Title ||
                        propertyName == BrowseNames.AxisDefinition));
        }

        /// <summary>
        /// Raises a semantic change event to notify clients that the structure or meaning of a node has changed.
        /// </summary>
        protected void RaiseSemanticChangeEvent(ISystemContext systemContext, NodeState node, PropertyState property)
        {
            var e = new SemanticChangeEventState(null);

            var message = new TranslationInfo(
                "SemanticChangeEvent",
                "en-US",
                "SemanticChangeEvent.");

            e.Initialize(systemContext, null, EventSeverity.Min, new LocalizedText(message));

            e.SetChildValue(
                systemContext,
                BrowseNames.SourceNode,
                ObjectIds.Server,
                false);
            e.SetChildValue(systemContext, BrowseNames.SourceName, "Server", false);

            e.CreateOrReplaceChanges(systemContext, null);

            e!.Changes!.Value = new[]
                            {
                                new SemanticChangeStructureDataType
                                {
                                    Affected = node.NodeId,
                                    AffectedType = (node as BaseInstanceState)?.TypeDefinitionId ?? NodeId.Null
                                }
                            }.ToArrayOf();

            Server.ReportEvent(e);
        }

        /// <summary>
        /// Raises a GeneralModelChangeEvent to notify clients that nodes or references
        /// have been added or removed in the address space.
        /// </summary>
        /// <remarks>
        /// Per Part 5 §9.32.2 only nodes that carry a <c>NodeVersion</c>
        /// property may trigger a <c>ModelChangeEvent</c>. When
        /// <see cref="RequireNodeVersionForModelChange"/> is <c>true</c>
        /// (the default), entries whose Affected node is owned by this
        /// node manager and lacks a <c>NodeVersion</c> are dropped. The
        /// affected nodes that survive the filter have their NodeVersion
        /// bumped. Set <see cref="RequireNodeVersionForModelChange"/> to
        /// <c>false</c> to opt back into the legacy unconditional
        /// behaviour.
        /// </remarks>
        protected void RaiseGeneralModelChangeEvent(
            ISystemContext systemContext,
            ArrayOf<ModelChangeStructureDataType> changes)
        {
            if (changes.Count == 0)
            {
                return;
            }

            if (RequireNodeVersionForModelChange)
            {
                changes = FilterChangesByNodeVersion(systemContext, changes);
                if (changes.Count == 0)
                {
                    return;
                }
            }

            var e = new GeneralModelChangeEventState(null);

            var message = new TranslationInfo(
                "GeneralModelChangeEvent",
                "en-US",
                "Address space model changed.");

            e.Initialize(systemContext, null, EventSeverity.Low, new LocalizedText(message));

            e.SetChildValue(
                systemContext,
                BrowseNames.SourceNode,
                ObjectIds.Server,
                false);
            e.SetChildValue(systemContext, BrowseNames.SourceName, "Server", false);

            e.CreateOrReplaceChanges(systemContext, null);
            e!.Changes!.Value = changes;

            Server.ReportEvent(e);
        }

        /// <summary>
        /// Raises a <c>BaseModelChangeEvent</c> for the supplied source
        /// node — used when something about the address space changed
        /// but the framework cannot describe the change as a list of
        /// <c>ModelChangeStructureDataType</c> entries (Part 5 §9.32.5).
        /// </summary>
        /// <remarks>
        /// The default source is <see cref="ObjectIds.Server"/> per
        /// Part 5 §9.32.3, which models the whole address space as the
        /// default View.
        /// </remarks>
        protected void RaiseBaseModelChangeEvent(
            ISystemContext systemContext,
            NodeId sourceNode = default)
        {
            NodeId effectiveSource = sourceNode.IsNull ? ObjectIds.Server : sourceNode;

            var e = new BaseModelChangeEventState(null);

            var message = new TranslationInfo(
                "BaseModelChangeEvent",
                "en-US",
                "Address space model changed.");

            e.Initialize(systemContext, null, EventSeverity.Low, new LocalizedText(message));

            e.SetChildValue(systemContext, BrowseNames.SourceNode, effectiveSource, false);
            e.SetChildValue(systemContext, BrowseNames.SourceName, "Server", false);

            Server.ReportEvent(e);
        }

        /// <summary>
        /// Returns a new <see cref="ArrayOf{T}"/> containing only those
        /// <see cref="ModelChangeStructureDataType"/> entries whose
        /// Affected node carries a <c>NodeVersion</c> property — when
        /// the node is owned by this node manager. Affected nodes that
        /// belong to a different node manager (or that cannot be
        /// resolved) pass through unchanged. Bumps the NodeVersion of
        /// every entry that is kept.
        /// </summary>
        private ArrayOf<ModelChangeStructureDataType> FilterChangesByNodeVersion(
            ISystemContext systemContext,
            ArrayOf<ModelChangeStructureDataType> changes)
        {
            var kept = new List<ModelChangeStructureDataType>(changes.Count);
            for (int ii = 0; ii < changes.Count; ii++)
            {
                ModelChangeStructureDataType entry = changes[ii];
                NodeId affected = entry.Affected;

                if (affected.IsNull)
                {
                    continue;
                }

                if (!PredefinedNodes.TryGetValue(affected, out NodeState? affectedNode))
                {
                    // Not owned by this manager — pass through unchanged.
                    kept.Add(entry);
                    continue;
                }

                if (!affectedNode.HasNodeVersion())
                {
                    continue;
                }

                affectedNode.BumpNodeVersion(systemContext);
                kept.Add(entry);
            }

            return new ArrayOf<ModelChangeStructureDataType>([.. kept]);
        }

        /// <summary>
        /// The model change aggregator used by the <see cref="AddressSpace"/> editor
        /// to batch address-space changes per publish cycle.
        /// </summary>
        protected ModelChangeAggregator ModelChangeAggregator { get; }
            = new ModelChangeAggregator();

        /// <summary>
        /// Gets or sets whether the framework automatically emits
        /// <c>GeneralModelChangeEventType</c> from <see cref="AddressSpace"/> edits
        /// and the node management services.
        /// Default: <c>true</c>.
        /// </summary>
        public bool ModelChangeEmissionEnabled { get; set; } = true;

        /// <summary>
        /// Gets or sets whether <see cref="RaiseGeneralModelChangeEvent"/>
        /// and the auto-emit paths require the affected node to carry a
        /// <c>NodeVersion</c> property (per Part 5 §9.32.2). When
        /// <c>true</c> (the default) nodes without a NodeVersion neither
        /// appear in the emitted <c>Changes[]</c> array nor cause a
        /// <c>GeneralModelChangeEvent</c> to be raised on their own.
        /// Set to <c>false</c> to opt back into the legacy
        /// unconditional behaviour.
        /// </summary>
        public bool RequireNodeVersionForModelChange { get; set; } = true;

        /// <summary>
        /// Marks <paramref name="node"/> as eligible to trigger
        /// <c>ModelChangeEvents</c> by attaching a <c>NodeVersion</c>
        /// property in this manager's primary namespace if none is
        /// present, and wiring an <c>OnWriteValue</c> handler that
        /// posts a <c>BaseModelChangeEvent</c> whenever the property is
        /// written by an external client (Part 5 §9.32.2). Idempotent.
        /// </summary>
        /// <param name="node">The node to enable tracking on.</param>
        /// <param name="namespaceIndex">
        /// Optional namespace index for the new NodeVersion property.
        /// Defaults to this manager's <see cref="NamespaceIndex"/>.
        /// </param>
        /// <returns>The existing or newly attached NodeVersion property.</returns>
        public PropertyState<string> EnableModelChangeTrackingFor(NodeState node, ushort? namespaceIndex = null)
        {
            return node.EnableModelChangeTracking(
                namespaceIndex ?? NamespaceIndex,
                (ctx, owner) => RaiseBaseModelChangeEvent(ctx, owner.NodeId));
        }

        /// <summary>
        /// Drains the <see cref="ModelChangeAggregator"/> and emits a
        /// single <c>GeneralModelChangeEvent</c>. No-op when no changes
        /// are pending.
        /// </summary>
        protected void EmitModelChange(ISystemContext systemContext)
        {
            if (!ModelChangeAggregator.HasPending)
            {
                return;
            }
            ArrayOf<ModelChangeStructureDataType> changes = ModelChangeAggregator.Drain();
            RaiseGeneralModelChangeEvent(systemContext, changes);
        }

        /// <summary>
        /// Reads the history for the specified nodes.
        /// </summary>
        public virtual async ValueTask HistoryReadAsync(
            OperationContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ReadOnlyMemory<HistoryReadOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToProcess = new List<(HistoryReadOperation Operation, NodeHandle Handle)>();
            List<(HistoryReadOperation Operation, NodeHandle Handle)>? deferred = null;

            for (int ii = 0; ii < operations.Length; ii++)
            {
                HistoryReadOperation operation = operations.Span[ii];
                NodeHandle? handle = operation.Handle;
                NodeState? node = operation.Node;
                if (handle == null && node == null)
                {
                    continue;
                }

                // create an initial result.
                var result = new HistoryReadResult
                {
                    HistoryData = default,
                    ContinuationPoint = default,
                    StatusCode = StatusCodes.Good
                };

                // check if the node is a area in memory.
                if (node == null)
                {
                    operation.SetResult(result, StatusCodes.BadNodeIdUnknown);

                    // must validate node in a separate operation
                    nodesToProcess.Add((operation, handle!));
                    (deferred ??= []).Add((operation, handle!));

                    continue;
                }

                operation.SetResult(result, StatusCodes.BadHistoryOperationUnsupported);

                // check for data history variable.

                if (node is BaseVariableState variable &&
                    (variable.AccessLevel & AccessLevels.HistoryRead) != 0)
                {
                    // enforce the effective user access level for the current
                    // session: a node may advertise HistoryRead in AccessLevel
                    // but deny it to the current user via UserAccessLevel.
                    ServiceResult access = await ValidateHistoryVariableAccessAsync(
                        systemContext,
                        variable,
                        AccessLevels.HistoryRead,
                        PermissionType.ReadHistory,
                        cancellationToken).ConfigureAwait(false);
                    if (ServiceResult.IsBad(access))
                    {
                        operation.SetError(access);
                        continue;
                    }

                    nodesToProcess.Add((operation, handle ?? new NodeHandle(node.NodeId, node)));
                    continue;
                }

                // check for event history object.

                if (node is BaseObjectState notifier &&
                    (notifier.EventNotifier & EventNotifiers.HistoryRead) != 0)
                {
                    nodesToProcess.Add((operation, handle ?? new NodeHandle(node.NodeId, node)));
                }
            }

            // the access checks above need the node: apply them to the handles
            // that are resolved only now.
            await ValidateDeferredAnnotationsAccessAsync(
                systemContext,
                deferred,
                nodesToProcess,
                AccessLevels.HistoryRead,
                static _ => PermissionType.ReadHistory,
                static (operation, error) => operation.SetError(error),
                operationCache,
                cancellationToken).ConfigureAwait(false);

            // check for nothing to do.
            if (nodesToProcess.Count == 0)
            {
                return;
            }

            // validates the nodes (reads values from the underlying data source if required).
            await HistoryReadAsync(
                systemContext,
                details,
                timestampsToReturn,
                releaseContinuationPoints,
                nodesToProcess,
                operationCache,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Returns the historian provider for a node. The default
        /// implementation returns the historian of the <see cref="Definition"/>,
        /// or <c>null</c> when it has none, which causes the dispatcher to fall back to the server-wide
        /// <see cref="IHistorianProviderRegistry"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Subclasses can override this to bind a specific
        /// <see cref="IHistorianProvider"/> to nodes owned by this node
        /// manager — for example a database-backed historian for variables
        /// in this manager's namespace, while the server-wide registry
        /// covers everything else.
        /// </para>
        /// </remarks>
        protected virtual IHistorianProvider? GetHistorianProvider(NodeState node)
        {
            return Definition.HistorianSelector?.Invoke(node);
        }

        /// <summary>
        /// Allows a derived manager to handle a history read before the
        /// historian provider pipeline is consulted.
        /// </summary>
        protected virtual bool TryHandleHistoryRead(
            ISystemContext context,
            NodeState source,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            HistoryReadValueId nodeToRead,
            HistoryReadResult result,
            out ServiceResult status)
        {
            status = ServiceResult.Good;
            return false;
        }

        /// <summary>
        /// Allows a derived manager to handle a history update before the
        /// historian provider pipeline is consulted.
        /// </summary>
        protected virtual bool TryHandleHistoryUpdate(
            ISystemContext context,
            NodeState source,
            HistoryUpdateDetails nodeToUpdate,
            HistoryUpdateResult result,
            out ServiceResult status)
        {
            status = ServiceResult.Good;
            return false;
        }

        /// <summary>
        /// The historian of the <see cref="Definition"/>, or <c>null</c> when it has none or the
        /// manager is not defined yet.
        /// </summary>
        internal IHistorianProvider? DefinedHistorian => Volatile.Read(ref m_definition)?.Historian;

        /// <summary>
        /// The historian of a node of this manager: the one the manager selects, or else the one
        /// of the historian registry of the server.
        /// </summary>
        internal IHistorianProvider? ResolveHistorianProvider(NodeState node)
        {
            return HistorianDispatcher.ResolveProvider(Server, node, SelectHistorianProvider(node));
        }

        /// <summary>
        /// The historian the manager itself selects for one of its nodes; null leaves the choice to
        /// the historian registry of the server.
        /// </summary>
        internal IHistorianProvider? SelectHistorianProvider(NodeState node)
        {
            return GetHistorianProvider(node);
        }

        /// <summary>
        /// Resolves a data historian only for a variable node.
        /// </summary>
        private bool TryResolveDataHistorianProvider(
            NodeState node,
            [NotNullWhen(true)] out IHistorianProvider? provider)
        {
            provider = node is BaseVariableState ? ResolveHistorianProvider(node) : null;
            return provider != null;
        }

        /// <summary>
        /// Resolves the historian provider for a history read, preferring the provider restored with the continuation
        /// point being resumed over the currently registered provider.
        /// </summary>
        /// <param name="context">The system context of the current operation.</param>
        /// <param name="node">The node being read.</param>
        /// <returns>The provider to use, or null if the node has no historian.</returns>
        private IHistorianProvider? ResolveHistoryReadProvider(ServerSystemContext context, NodeState node)
        {
            OperationContext? operation = context.OperationContext;
            return SessionContinuationPoints.Resolve(operation?.Session?.ContinuationPoints)?
                .GetRestoredHistoryProvider(node.NodeId, operation!.Execution.HistoryFlow) ?? ResolveHistorianProvider(node);
        }

        /// <summary>
        /// Checks that the user may run a history operation on a variable: the effective
        /// user access level of the variable must include the operation. An operation on
        /// an Annotations property is routed to the annotations of the parent variable,
        /// so the user access level, role permissions and access restrictions of that
        /// variable apply in addition to those of the property.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateHistoryVariableAccessAsync(
            ServerSystemContext context,
            BaseVariableState variable,
            byte requiredAccessLevel,
            PermissionType requiredPermission,
            CancellationToken cancellationToken)
        {
            ServiceResult access = HistorianDispatcher.ValidateUserAccessLevel(
                context, variable, requiredAccessLevel);
            if (ServiceResult.IsBad(access))
            {
                return access;
            }

            if (!HistorianDispatcher.IsAnnotationsProperty(variable) ||
                HistorianDispatcher.GetAnnotationsParent(variable) is not { } parent)
            {
                return ServiceResult.Good;
            }

            access = HistorianDispatcher.ValidateUserAccessLevel(context, parent, requiredAccessLevel);
            if (ServiceResult.IsBad(access))
            {
                return access;
            }

            if (context.OperationContext is not { } operationContext)
            {
                return ServiceResult.Good;
            }

            return await ValidatePermissionsAsync(
                operationContext,
                parent.NodeId,
                parent,
                requiredPermission,
                null,
                permissionsOnly: true,
                logger: null,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Applies the access checks of an Annotations property to the handles whose
        /// node was not known when the request was scanned. A handle that resolves to
        /// an Annotations property the user may not access is removed from the nodes
        /// to process, so that it never reaches a history hook or provider.
        /// </summary>
        /// <typeparam name="TOperation">The history operation type.</typeparam>
        /// <param name="context">The system context of the operation.</param>
        /// <param name="deferred">The handles without a node; may be null.</param>
        /// <param name="nodesToProcess">The handles passed on to the history hooks.</param>
        /// <param name="requiredAccessLevel">The access level the history operation requires.</param>
        /// <param name="requiredPermission">The permission an operation requires.</param>
        /// <param name="setError">Sets the result of an operation.</param>
        /// <param name="cache">The node cache of the operation.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private async ValueTask ValidateDeferredAnnotationsAccessAsync<TOperation>(
            ServerSystemContext context,
            List<(TOperation Operation, NodeHandle Handle)>? deferred,
            List<(TOperation Operation, NodeHandle Handle)> nodesToProcess,
            byte requiredAccessLevel,
            Func<TOperation, PermissionType> requiredPermission,
            Action<TOperation, ServiceResult> setError,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken)
        {
            if (deferred == null)
            {
                return;
            }

            foreach ((TOperation operation, NodeHandle handle) in deferred)
            {
                NodeState? source;
                TakeLookupCache(handle, cache);
                try
                {
                    source = await ValidateNodeAsync(context, handle, cache, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException exception)
                {
                    // a handle that could not be resolved was not checked: it must
                    // not reach a history hook that may resolve it on a second try.
                    setError(operation, new ServiceResult(exception));
                    RemoveHandle(nodesToProcess, handle);
                    continue;
                }

                if (source == null)
                {
                    // same for a handle that resolves to no node: the error set
                    // when the request was scanned (BadNodeIdUnknown) stands.
                    RemoveHandle(nodesToProcess, handle);
                    continue;
                }

                if (source is not BaseVariableState variable ||
                    !HistorianDispatcher.IsAnnotationsProperty(variable))
                {
                    continue;
                }

                ServiceResult access = await ValidateHistoryVariableAccessAsync(
                    context,
                    variable,
                    requiredAccessLevel,
                    requiredPermission(operation),
                    cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(access))
                {
                    setError(operation, access);
                    RemoveHandle(nodesToProcess, handle);
                }
            }

            static void RemoveHandle(List<(TOperation Operation, NodeHandle Handle)> nodes, NodeHandle handle)
            {
                for (int ii = 0; ii < nodes.Count; ii++)
                {
                    if (ReferenceEquals(nodes[ii].Handle, handle))
                    {
                        nodes.RemoveAt(ii);
                        return;
                    }
                }
            }
        }

        /// <summary>
        /// Validates the node of a history read with <see cref="ValidateNodeAsync"/>; a
        /// failure of the validation becomes the result of the operation.
        /// </summary>
        private async ValueTask<NodeState?> ValidateHistoryNodeAsync(
            ServerSystemContext context,
            HistoryReadOperation operation,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken)
        {
            (NodeState? node, ServiceResult? error) = await ValidateNodeForOperationAsync(
                context, handle, cache, cancellationToken).ConfigureAwait(false);
            if (error != null)
            {
                operation.SetError(error);
            }
            return node;
        }

        /// <summary>
        /// Validates the node of a history update with <see cref="ValidateNodeAsync"/>; a
        /// failure of the validation becomes the result of the operation.
        /// </summary>
        private async ValueTask<NodeState?> ValidateHistoryNodeAsync(
            ServerSystemContext context,
            HistoryUpdateOperation operation,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken)
        {
            (NodeState? node, ServiceResult? error) = await ValidateNodeForOperationAsync(
                context, handle, cache, cancellationToken).ConfigureAwait(false);
            if (error != null)
            {
                operation.SetError(error);
            }
            return node;
        }

        /// <summary>
        /// Returns whether history services are wired for the specified node.
        /// </summary>
        /// <remarks>
        /// The default implementation honors the node-manager override and the
        /// server-wide historian registry. Subclasses can override this when
        /// history is provided by an implementation-specific route that is not
        /// visible through either provider model.
        /// </remarks>
        protected virtual bool HasHistorianProvider(NodeState node)
        {
            NodeState? providerNode = node;
            if (HistorianDispatcher.IsAnnotationsProperty(node))
            {
                providerNode = HistorianDispatcher.GetAnnotationsParent(node);
            }

            return providerNode != null && ResolveHistorianProvider(providerNode) != null;
        }

        /// <summary>
        /// Clears historical-access advertisement from variables that do not
        /// have a historian wired.
        /// </summary>
        internal void ReconcileHistoricalAccessAdvertisement()
        {
            foreach (NodeState node in PredefinedNodes.Values)
            {
                ReconcileHistoricalAccessAdvertisement(node);
            }
        }

        private void ReconcileHistoricalAccessAdvertisement(NodeState node)
        {
            if (node is not BaseVariableState variable ||
                !HasHistoricalAccessAdvertisement(variable) ||
                HasHistorianProvider(variable))
            {
                return;
            }

            byte accessLevel = variable.AccessLevel;
            byte userAccessLevel = variable.UserAccessLevel;
            variable.Historizing = false;
            variable.AccessLevel = ClearHistoryAccess(accessLevel);
            variable.UserAccessLevel = ClearHistoryAccess(userAccessLevel);
            MaskHistoricalAccessReadCallbacks(variable);

            m_logger.HistoryAdvertisementCleared(variable.NodeId);
        }

        private static void MaskHistoricalAccessReadCallbacks(BaseVariableState variable)
        {
            NodeAttributeEventHandler<byte>? onReadAccessLevel = variable.OnReadAccessLevel;
            variable.OnReadAccessLevel = (context, node, ref value) =>
            {
                ServiceResult result = onReadAccessLevel?.Invoke(context, node, ref value) ?? ServiceResult.Good;
                if (ServiceResult.IsGood(result))
                {
                    value = ClearHistoryAccess(value);
                }
                return result;
            };

            NodeAttributeEventHandler<byte>? onReadUserAccessLevel = variable.OnReadUserAccessLevel;
            variable.OnReadUserAccessLevel = (context, node, ref value) =>
            {
                ServiceResult result = onReadUserAccessLevel?.Invoke(context, node, ref value) ?? ServiceResult.Good;
                if (ServiceResult.IsGood(result))
                {
                    value = ClearHistoryAccess(value);
                }
                return result;
            };

            NodeAttributeEventHandler<uint>? onReadAccessLevelEx = variable.OnReadAccessLevelEx;
            variable.OnReadAccessLevelEx = (context, node, ref value) =>
            {
                ServiceResult result = onReadAccessLevelEx?.Invoke(context, node, ref value) ?? ServiceResult.Good;
                if (ServiceResult.IsGood(result))
                {
                    value = ClearHistoryAccess(value);
                }
                return result;
            };

            NodeAttributeEventHandler<bool>? onReadHistorizing = variable.OnReadHistorizing;
            variable.OnReadHistorizing = (context, node, ref value) =>
            {
                ServiceResult result = onReadHistorizing?.Invoke(context, node, ref value) ?? ServiceResult.Good;
                if (ServiceResult.IsGood(result))
                {
                    value = false;
                }
                return result;
            };
        }

        private static bool HasHistoricalAccessAdvertisement(BaseVariableState variable)
        {
            return variable.Historizing ||
                (variable.AccessLevel & kHistoryAccessMask) != 0 ||
                (variable.UserAccessLevel & kHistoryAccessMask) != 0;
        }

        private static byte ClearHistoryAccess(byte accessLevel)
        {
            return (byte)(accessLevel & ~kHistoryAccessMask);
        }

        private static uint ClearHistoryAccess(uint accessLevel)
        {
            return accessLevel & ~(uint)kHistoryAccessMask;
        }

        /// <summary>
        /// Releases the continuation points.
        /// </summary>
        protected virtual async ValueTask HistoryReleaseContinuationPointsAsync(
            ServerSystemContext context,
            IReadOnlyList<(HistoryReadOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryReadOperation operation, NodeHandle handle) = nodesToProcess[ii];

                // validate node.
                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);

                if (source == null)
                {
                    continue;
                }

                operation.SetError(await HistorianDispatcher
                    .ReleaseContinuationPointAsync(
                        context,
                        operation.Request,
                        cancellationToken)
                    .ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Reads raw history data.
        /// </summary>
        protected virtual async ValueTask HistoryReadRawModifiedAsync(
            ServerSystemContext context,
            ReadRawModifiedDetails details,
            TimestampsToReturn timestampsToReturn,
            IReadOnlyList<(HistoryReadOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryReadOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryRead(
                    context,
                    source,
                    details,
                    timestampsToReturn,
                    false,
                    operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                // Route HistoryRead on an Annotations property to the
                // parent variable's annotation provider (Part 11 §5.2.7).
                if (HistorianDispatcher.IsAnnotationsProperty(source))
                {
                    BaseVariableState? parent = HistorianDispatcher.GetAnnotationsParent(source);
                    if (parent == null)
                    {
                        operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                        continue;
                    }

                    IHistorianProvider? annotationProvider = ResolveHistoryReadProvider(context, parent);
                    if (annotationProvider == null)
                    {
                        operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                        continue;
                    }

                    operation.SetError(await HistorianDispatcher.DispatchAnnotationReadAsync(
                        context,
                        annotationProvider,
                        parent,
                        operation.Request,
                        details,
                        timestampsToReturn,
                        operation.Result!,
                        cancellationToken).ConfigureAwait(false));
                    continue;
                }

                if (source is not BaseVariableState)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                IHistorianProvider? provider = ResolveHistoryReadProvider(context, source);
                if (provider == null)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchRawReadAsync(
                    context,
                    provider,
                    source,
                    operation.Request,
                    details,
                    timestampsToReturn,
                    operation.Result!,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Reads processed history data.
        /// </summary>
        protected virtual async ValueTask HistoryReadProcessedAsync(
            ServerSystemContext context,
            ReadProcessedDetails details,
            TimestampsToReturn timestampsToReturn,
            IReadOnlyList<(HistoryReadOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryReadOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryRead(
                    context,
                    source,
                    details,
                    timestampsToReturn,
                    false,
                    operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                if (source is not BaseVariableState)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                IHistorianProvider? provider = ResolveHistoryReadProvider(context, source);
                if (provider == null)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                NodeId aggregateId = !details.AggregateType.IsNull && details.AggregateType.Count > 0
                    ? (operation.Index < details.AggregateType.Count
                        ? details.AggregateType[operation.Index]
                        : details.AggregateType[0])
                    : NodeId.Null;

                operation.SetError(await HistorianDispatcher.DispatchProcessedReadAsync(
                    context,
                    provider,
                    source,
                    operation.Request,
                    details,
                    aggregateId,
                    timestampsToReturn,
                    operation.Result!,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Reads history data at specified times.
        /// </summary>
        protected virtual async ValueTask HistoryReadAtTimeAsync(
            ServerSystemContext context,
            ReadAtTimeDetails details,
            TimestampsToReturn timestampsToReturn,
            IReadOnlyList<(HistoryReadOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryReadOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryRead(
                    context,
                    source,
                    details,
                    timestampsToReturn,
                    false,
                    operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                if (source is not BaseVariableState)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                IHistorianProvider? provider = ResolveHistoryReadProvider(context, source);
                if (provider == null)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchAtTimeReadAsync(
                    context,
                    provider,
                    source,
                    operation.Request,
                    details,
                    timestampsToReturn,
                    operation.Result!,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Reads history events.
        /// </summary>
        protected virtual async ValueTask HistoryReadEventsAsync(
            ServerSystemContext context,
            ReadEventDetails details,
            TimestampsToReturn timestampsToReturn,
            IReadOnlyList<(HistoryReadOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryReadOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryRead(
                    context,
                    source,
                    details,
                    timestampsToReturn,
                    false,
                    operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                IHistorianProvider? provider = ResolveHistoryReadProvider(context, source);
                if (provider == null)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchEventReadAsync(
                    context, provider, source, operation.Request,
                    details, timestampsToReturn, operation.Result!,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Validates the nodes and reads the values from the underlying source.
        /// </summary>
        /// <remarks>
        /// The dispatcher checks that a <see cref="ReadProcessedDetails"/> has one aggregate
        /// per operation of the request; the aggregate of an operation is the one at its
        /// <see cref="HistoryReadOperation.Index"/>.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        protected virtual async ValueTask HistoryReadAsync(
            ServerSystemContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            IReadOnlyList<(HistoryReadOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            // check if continuation points are being released.
            if (releaseContinuationPoints)
            {
                var providerNodes = new List<(HistoryReadOperation Operation, NodeHandle Handle)>(nodesToProcess.Count);
                foreach ((HistoryReadOperation operation, NodeHandle handle) in nodesToProcess)
                {
                    NodeState? source = await ValidateHistoryNodeAsync(
                        context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                    if (source == null)
                    {
                        continue;
                    }

                    if (TryHandleHistoryRead(
                        context,
                        source,
                        details,
                        timestampsToReturn,
                        true,
                        operation.Request,
                        operation.Result!,
                        out ServiceResult status))
                    {
                        operation.SetError(status);
                    }
                    else
                    {
                        providerNodes.Add((operation, handle));
                    }
                }

                if (providerNodes.Count > 0)
                {
                    await HistoryReleaseContinuationPointsAsync(
                        context,
                        providerNodes,
                        cache,
                        cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            // Historical event reads ignore TimestampsToReturn and therefore
            // accept Neither. Historical data reads require Source, Server or
            // Both.
            bool timestampsInvalid = details is ReadEventDetails
                ? timestampsToReturn is not TimestampsToReturn.Source and
                    not TimestampsToReturn.Server and
                    not TimestampsToReturn.Both and
                    not TimestampsToReturn.Neither
                : timestampsToReturn is < TimestampsToReturn.Source or
                    >= TimestampsToReturn.Neither;
            if (timestampsInvalid)
            {
                throw new ServiceResultException(StatusCodes.BadTimestampsToReturnInvalid);
            }

            // If any node-to-read carries a continuation point the dispatcher
            // will restore the saved request (including its original
            // timestamps and NumValuesPerNode). Continuation-point reads
            // therefore commonly arrive with MinValue/MinValue timestamps
            // and NumValuesPerNode = 0 — skip the timestamp validation in
            // that case so subsequent pages aren't rejected.
            bool hasContinuationPoint = false;
            for (int idx = 0; idx < nodesToProcess.Count; idx++)
            {
                if (!nodesToProcess[idx].Operation.Request.ContinuationPoint.IsEmpty)
                {
                    hasContinuationPoint = true;
                    break;
                }
            }

            // handle raw data request.

            if (details is ReadRawModifiedDetails readRawModifiedDetails)
            {
                if (!hasContinuationPoint)
                {
                    // at least one must be provided.
                    if (readRawModifiedDetails.StartTime == DateTimeUtc.MinValue &&
                        readRawModifiedDetails.EndTime == DateTimeUtc.MinValue)
                    {
                        // Fewer than two of {startTime, endTime, numValuesPerNode} were
                        // specified: the details are invalid (OPC UA Part 11 6.5.3.2),
                        // which is reported with Bad_HistoryOperationInvalid.
                        throw new ServiceResultException(StatusCodes.BadHistoryOperationInvalid);
                    }

                    // if one is null the num values must be provided.
                    if (readRawModifiedDetails.StartTime == DateTimeUtc.MinValue ||
                        readRawModifiedDetails.EndTime == DateTimeUtc.MinValue)
                    {
                        if (readRawModifiedDetails.NumValuesPerNode == 0)
                        {
                            throw new ServiceResultException(StatusCodes.BadHistoryOperationInvalid);
                        }
                    }
                }

                await HistoryReadRawModifiedAsync(
                    context,
                    readRawModifiedDetails,
                    timestampsToReturn,
                    nodesToProcess,
                    cache,
                    cancellationToken).ConfigureAwait(false);

                return;
            }

            // handle processed data request.

            if (details is ReadProcessedDetails readProcessedDetails)
            {
                if (!hasContinuationPoint)
                {
                    // check start/end time.
                    if (readProcessedDetails.StartTime == DateTimeUtc.MinValue ||
                        readProcessedDetails.EndTime == DateTimeUtc.MinValue)
                    {
                        throw new ServiceResultException(StatusCodes.BadInvalidTimestampArgument);
                    }
                }

                await HistoryReadProcessedAsync(
                    context,
                    readProcessedDetails,
                    timestampsToReturn,
                    nodesToProcess,
                    cache,
                    cancellationToken).ConfigureAwait(false);

                return;
            }

            // handle raw data at time request.

            if (details is ReadAtTimeDetails readAtTimeDetails)
            {
                await HistoryReadAtTimeAsync(
                    context,
                    readAtTimeDetails,
                    timestampsToReturn,
                    nodesToProcess,
                    cache,
                    cancellationToken).ConfigureAwait(false);

                return;
            }

            // handle read events request.

            if (details is ReadEventDetails readEventDetails)
            {
                var validNodes = new List<(HistoryReadOperation Operation, NodeHandle Handle)>(nodesToProcess.Count);
                ServiceResult validation = ServiceResult.Good;
                bool validated = false;
                foreach ((HistoryReadOperation operation, NodeHandle handle) in nodesToProcess)
                {
                    if (!operation.Request.ContinuationPoint.IsEmpty)
                    {
                        validNodes.Add((operation, handle));
                        continue;
                    }
                    if (!validated)
                    {
                        bool startMissing = readEventDetails.StartTime == DateTimeUtc.MinValue;
                        bool endMissing = readEventDetails.EndTime == DateTimeUtc.MinValue;
                        if (readEventDetails.NumValuesPerNode == 0
                            ? startMissing || endMissing
                            : startMissing && endMissing)
                        {
                            validation = StatusCodes.BadInvalidTimestampArgument;
                        }
                        else
                        {
                            EventFilter.Result filterResult = readEventDetails.Filter.Validate(
                                new FilterContext(Server.NamespaceUris, Server.TypeTree, context, Server.Telemetry));
                            validation = filterResult.Status;

                            // HistoryRead has no per-clause filter result, so keep rejecting
                            // a filter with any invalid select clause.
                            if (ServiceResult.IsGood(validation) && filterResult.HasSelectClauseErrors)
                            {
                                validation = StatusCodes.BadEventFilterInvalid;
                            }
                        }
                        validated = true;
                    }
                    if (ServiceResult.IsBad(validation))
                    {
                        operation.SetError(validation);
                        operation.Result!.StatusCode = validation.StatusCode;
                    }
                    else
                    {
                        validNodes.Add((operation, handle));
                    }
                }

                if (validNodes.Count != 0)
                {
                    await HistoryReadEventsAsync(
                        context,
                        readEventDetails,
                        timestampsToReturn,
                        validNodes,
                        cache,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Updates the history for the specified nodes.
        /// </summary>
        public virtual async ValueTask HistoryUpdateAsync(
            OperationContext context,
            Type detailsType,
            ReadOnlyMemory<HistoryUpdateOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToProcess = new List<(HistoryUpdateOperation Operation, NodeHandle Handle)>();
            List<(HistoryUpdateOperation Operation, NodeHandle Handle)>? deferred = null;

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            // No manager-wide lock: classifying the operations reads only the nodes, and the
            // history provider orders the updates of a node (the historian locks per node).
            {
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    HistoryUpdateOperation operation = operations.Span[ii];
                    HistoryUpdateDetails nodeToUpdate = operation.Request;

                    if (nodeToUpdate.GetType() != detailsType)
                    {
                        continue;
                    }

                    NodeHandle? handle = operation.Handle;
                    NodeState? node = operation.Node;
                    if (handle == null && node == null)
                    {
                        continue;
                    }

                    // create an initial result.
                    var result = new HistoryUpdateResult { StatusCode = StatusCodes.Good };

                    // check if the node is a area in memory.
                    if (node == null)
                    {
                        operation.SetResult(result, StatusCodes.BadNodeIdUnknown);

                        // must validate node in a separate operation
                        nodesToProcess.Add((operation, handle!));
                        (deferred ??= []).Add((operation, handle!));
                        continue;
                    }

                    operation.SetResult(result, StatusCodes.BadHistoryOperationUnsupported);

                    // check for data history variable.

                    if (node is BaseVariableState variable &&
                        (variable.AccessLevel & AccessLevels.HistoryWrite) != 0)
                    {
                        ServiceResult access = await ValidateHistoryVariableAccessAsync(
                            systemContext,
                            variable,
                            AccessLevels.HistoryWrite,
                            NodeManagerRequestValidation.DetermineHistoryAccessPermission(nodeToUpdate),
                            cancellationToken).ConfigureAwait(false);
                        if (ServiceResult.IsBad(access))
                        {
                            operation.SetError(access);
                            continue;
                        }

                        nodesToProcess.Add((operation, handle ?? new NodeHandle(node.NodeId, node)));
                        continue;
                    }

                    // a Variable with a history archive (collecting or paused) whose AccessLevel
                    // does not allow history updates.
                    if (node is BaseVariableState readOnlyHistory &&
                        (readOnlyHistory.AccessLevel & AccessLevels.HistoryRead) != 0 &&
                        ResolveHistorianProvider(readOnlyHistory) is IHistorianProvider archive &&
                        await archive.IsHistorizingAsync(readOnlyHistory.NodeId, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        operation.SetResult(result, StatusCodes.BadNotWritable);
                        continue;
                    }

                    // check for event history object.

                    if (node is BaseObjectState notifier &&
                        (notifier.EventNotifier & EventNotifiers.HistoryWrite) != 0)
                    {
                        nodesToProcess.Add((operation, handle ?? new NodeHandle(node.NodeId, node)));
                    }
                }

                // check for nothing to do.
                if (nodesToProcess.Count == 0)
                {
                    return;
                }
            }

            // the access checks above need the node: apply them to the handles
            // that are resolved only now.
            await ValidateDeferredAnnotationsAccessAsync(
                systemContext,
                deferred,
                nodesToProcess,
                AccessLevels.HistoryWrite,
                static operation => NodeManagerRequestValidation.DetermineHistoryAccessPermission(operation.Request),
                static (operation, error) => operation.SetError(error),
                operationCache,
                cancellationToken).ConfigureAwait(false);
            if (nodesToProcess.Count == 0)
            {
                return;
            }

            // validates the nodes and updates.
            await HistoryUpdateAsync(
                systemContext,
                detailsType,
                nodesToProcess,
                operationCache,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Validates the nodes and updates the history.
        /// </summary>
        /// <remarks>
        /// Every operation of <paramref name="nodesToProcess"/> has details of
        /// <paramref name="detailsType"/>.
        /// </remarks>
        protected virtual ValueTask HistoryUpdateAsync(
            ServerSystemContext context,
            Type detailsType,
            IReadOnlyList<(HistoryUpdateOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken)
        {
            // handle update data request.
            if (detailsType == typeof(UpdateDataDetails))
            {
                return HistoryUpdateDataAsync(context, nodesToProcess, cache, cancellationToken);
            }

            // handle update structure data request.
            if (detailsType == typeof(UpdateStructureDataDetails))
            {
                return HistoryUpdateStructureDataAsync(context, nodesToProcess, cache, cancellationToken);
            }

            // handle update events request.
            if (detailsType == typeof(UpdateEventDetails))
            {
                return HistoryUpdateEventsAsync(context, nodesToProcess, cache, cancellationToken);
            }

            // handle delete raw data request.
            if (detailsType == typeof(DeleteRawModifiedDetails))
            {
                return HistoryDeleteRawModifiedAsync(context, nodesToProcess, cache, cancellationToken);
            }

            // handle delete at time request.
            if (detailsType == typeof(DeleteAtTimeDetails))
            {
                return HistoryDeleteAtTimeAsync(context, nodesToProcess, cache, cancellationToken);
            }

            // handle delete events request.
            if (detailsType == typeof(DeleteEventDetails))
            {
                return HistoryDeleteEventsAsync(context, nodesToProcess, cache, cancellationToken);
            }

            return default;
        }

        /// <summary>
        /// Updates the data history for one or more nodes.
        /// </summary>
        protected virtual async ValueTask HistoryUpdateDataAsync(
            ServerSystemContext context,
            IReadOnlyList<(HistoryUpdateOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryUpdateOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryUpdate(
                    context,
                    source,
                    (UpdateDataDetails)operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchUpdateDataAsync(
                    context,
                    provider,
                    source,
                    (UpdateDataDetails)operation.Request,
                    operation.Result!,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Updates StructuredHistoryData or Annotations for one or more
        /// historical nodes.
        /// </summary>
        protected virtual async ValueTask HistoryUpdateStructureDataAsync(
            ServerSystemContext context,
            IReadOnlyList<(HistoryUpdateOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryUpdateOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryUpdate(
                    context,
                    source,
                    (UpdateStructureDataDetails)operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                if (HistorianDispatcher.IsAnnotationsProperty(source))
                {
                    BaseVariableState? parent =
                        HistorianDispatcher.GetAnnotationsParent(source);
                    if (parent == null)
                    {
                        operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                        continue;
                    }

                    IHistorianProvider? annotationProvider =
                        ResolveHistorianProvider(parent);
                    if (annotationProvider == null)
                    {
                        operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                        continue;
                    }

                    operation.SetError(await HistorianDispatcher.DispatchAnnotationUpdateAsync(
                            context,
                            annotationProvider,
                            parent,
                            (UpdateStructureDataDetails)operation.Request,
                            operation.Result!,
                            cancellationToken).ConfigureAwait(false));
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchStructuredDataUpdateAsync(
                    context,
                    provider,
                    source,
                    (UpdateStructureDataDetails)operation.Request,
                    operation.Result!,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Updates the event history for one or more nodes.
        /// </summary>
        protected virtual async ValueTask HistoryUpdateEventsAsync(
            ServerSystemContext context,
            IReadOnlyList<(HistoryUpdateOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryUpdateOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryUpdate(
                    context,
                    source,
                    (UpdateEventDetails)operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                IHistorianProvider? provider = ResolveHistorianProvider(source);
                if (provider == null)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchUpdateEventAsync(
                    context, provider, source, (UpdateEventDetails)operation.Request,
                    operation.Result!, cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Deletes the data history for one or more nodes.
        /// </summary>
        protected virtual async ValueTask HistoryDeleteRawModifiedAsync(
            ServerSystemContext context,
            IReadOnlyList<(HistoryUpdateOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryUpdateOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryUpdate(
                    context,
                    source,
                    (DeleteRawModifiedDetails)operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchDeleteRawAsync(
                    context,
                    provider,
                    source,
                    (DeleteRawModifiedDetails)operation.Request,
                    operation.Result!,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Deletes the data history at specified timestamps for one or more nodes.
        /// </summary>
        protected virtual async ValueTask HistoryDeleteAtTimeAsync(
            ServerSystemContext context,
            IReadOnlyList<(HistoryUpdateOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryUpdateOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryUpdate(
                    context,
                    source,
                    (DeleteAtTimeDetails)operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchDeleteAtTimeAsync(
                    context,
                    provider,
                    source,
                    (DeleteAtTimeDetails)operation.Request,
                    operation.Result!,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Deletes the event history for one or more nodes.
        /// </summary>
        protected virtual async ValueTask HistoryDeleteEventsAsync(
            ServerSystemContext context,
            IReadOnlyList<(HistoryUpdateOperation Operation, NodeHandle Handle)> nodesToProcess,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                (HistoryUpdateOperation operation, NodeHandle handle) = nodesToProcess[ii];

                NodeState? source = await ValidateHistoryNodeAsync(context, operation, handle, cache, cancellationToken).ConfigureAwait(false);
                if (source == null)
                {
                    continue;
                }

                if (TryHandleHistoryUpdate(
                    context,
                    source,
                    (DeleteEventDetails)operation.Request,
                    operation.Result!,
                    out ServiceResult status))
                {
                    operation.SetError(status);
                    continue;
                }

                IHistorianProvider? provider = ResolveHistorianProvider(source);
                if (provider == null)
                {
                    operation.SetError(StatusCodes.BadHistoryOperationUnsupported);
                    continue;
                }

                operation.SetError(await HistorianDispatcher.DispatchDeleteEventsAsync(
                    context, provider, source, (DeleteEventDetails)operation.Request,
                    operation.Result!, cancellationToken).ConfigureAwait(false));
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Validates <paramref name="objectHandle"/> when the routing did not resolve the in-memory
        /// object, rejects an object that is not an Object or ObjectType with
        /// <see cref="StatusCodes.BadNodeIdInvalid"/> and resolves the method with
        /// <see cref="FindMethodState(ServerSystemContext, NodeState, CallMethodRequest)"/>.
        /// </remarks>
        public virtual async ValueTask<MethodState?> FindMethodStateAsync(
            OperationContext context,
            CallMethodRequest methodToCall,
            NodeHandle? objectHandle,
            NodeState? objectNode,
            CancellationToken cancellationToken = default)
        {
            if (methodToCall == null || methodToCall.MethodId.IsNull)
            {
                return null;
            }

            ServerSystemContext systemContext = GetOperationSystemContext(context);
            NodeState? source = objectNode;
            if (source == null && objectHandle != null)
            {
                source = objectHandle.Validated
                    ? objectHandle.Node
                    : await ValidateNodeAsync(
                        systemContext,
                        objectHandle,
                        new Dictionary<NodeId, NodeState>(),
                        cancellationToken).ConfigureAwait(false);
            }

            if (source == null)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            }

            // OPC 10000-4 Table 61: the ObjectId must be an Object or an ObjectType.
            if (source.NodeClass is not NodeClass.Object and not NodeClass.ObjectType)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNodeIdInvalid,
                    "The ObjectId of a call must be an Object or an ObjectType.");
            }

            return FindMethodState(systemContext, source, methodToCall);
        }

        /// <summary>
        /// Resolves the method a call executes on an Object or ObjectType of this node manager.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The result is the Method that is the HasComponent target of <paramref name="source"/>,
        /// which decides the RolePermissions of the call (OPC 10000-4 §5.12.2.2): a MethodId that
        /// names the declaration on the type definition of an Object resolves to the Method of the
        /// Object with the same BrowseName.
        /// </para>
        /// <para>
        /// OPC 10000-4 Table 59: on an ObjectType only a Method without a ModellingRule can be
        /// called; an instance declaration (for example a Mandatory or Optional Method) is
        /// rejected by returning <c>null</c>.
        /// </para>
        /// </remarks>
        /// <param name="context">The system context of the call.</param>
        /// <param name="source">The Object or ObjectType the method is called on.</param>
        /// <param name="methodToCall">The call.</param>
        /// <returns>The method, or <c>null</c> when <paramref name="source"/> has no such method.</returns>
        protected virtual MethodState? FindMethodState(
            ServerSystemContext context,
            NodeState source,
            CallMethodRequest methodToCall)
        {
            MethodState? method = source.FindMethod(context, methodToCall.MethodId);

            if (method == null &&
                source.ReferenceExists(ReferenceTypeIds.HasComponent, false, methodToCall.MethodId))
            {
                method = FindPredefinedNode<MethodState>(methodToCall.MethodId);
            }

            if (source.NodeClass == NodeClass.ObjectType)
            {
                return method != null && method.ModellingRuleId.IsNull ? method : null;
            }

            if (method == null && source is BaseInstanceState instanceState)
            {
                method = FindMethodInTypeHierarchy(context, instanceState.TypeDefinitionId, methodToCall.MethodId);
                if (method != null)
                {
                    method = FindObjectMethodForDeclaration(context, source, method);
                }
            }

            return method;
        }

        /// <summary>
        /// Asynchronously calls a method defined on an object.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Each operation carries the object and the method the dispatcher resolved
        /// (<see cref="CallOperation.Node"/>, <see cref="CallOperation.Method"/>) and the
        /// dispatcher already checked the Call permission of a client request, so the
        /// operations are executed without another lookup or permission check. An operation
        /// without a method is answered with <see cref="StatusCodes.BadMethodInvalid"/>.
        /// </para>
        /// <para>
        /// The call fails as a whole once its results exceed the response byte budget, so
        /// the remaining methods are not called.
        /// </para>
        /// </remarks>
        public virtual async ValueTask CallAsync(
            OperationContext context,
            ReadOnlyMemory<CallOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);

            for (int ii = 0; ii < operations.Length; ii++)
            {
                // the call fails as a whole once its results exceed the response byte budget.
                if (context.Execution.ResponseBudgetExceeded)
                {
                    break;
                }

                CallOperation operation = operations.Span[ii];
                if (operation.Handle == null && operation.Node == null)
                {
                    continue;
                }

                MethodState? method = operation.Method;
                if (method == null)
                {
                    operation.SetError(StatusCodes.BadMethodInvalid);
                    continue;
                }

                // call the method.
                var result = new CallMethodResult();
                ServiceResult error = await CallAsync(
                    systemContext,
                    operation.Request,
                    method,
                    result,
                    cancellationToken).ConfigureAwait(false);
                if (method.OnResponseBudgetFallback is { } fallback &&
                    ServiceResult.IsGoodOrUncertain(error) && !result.OutputArguments.IsEmpty &&
                    context.Execution.ResponseBytesRemaining >= 0)
                {
                    MethodCallResultBuilder.RetainOutputs(
                        context, operation, result, fallback, Server.MessageContext, m_logger);
                }
                operation.SetResult(result, error);
            }
        }

        /// <summary>
        /// Asynchronously calls a method on an object.
        /// </summary>
        /// <param name="context">The context for the method invocation.</param>
        /// <param name="methodToCall">The requested receiver, method and input arguments.</param>
        /// <param name="method">The resolved method state.</param>
        /// <param name="result">The result populated for the Call service response.</param>
        /// <param name="cancellationToken">The caller's cancellation token.</param>
        protected virtual async ValueTask<ServiceResult> CallAsync(
            ISystemContext context,
            CallMethodRequest methodToCall,
            MethodState method,
            CallMethodResult result,
            CancellationToken cancellationToken = default)
        {
            var systemContext = context as ServerSystemContext;
            var argumentErrors = new List<ServiceResult>();
            var outputArguments = new List<Variant>();

            ServiceResult callResult = await method.CallAsync(
               context,
               methodToCall.ObjectId,
               methodToCall.InputArguments,
               argumentErrors,
               outputArguments,
               cancellationToken
            ).ConfigureAwait(false);

            return MethodCallResultBuilder.Apply(
                callResult, argumentErrors, outputArguments, result, systemContext?.OperationContext, m_logger,
                method.OnResponseBudgetFallback != null);
        }

        /// <summary>
        /// Subscribes or unsubscribes to events produced by the specified source.
        /// </summary>
        /// <remarks>
        /// This method is called when a event subscription is created or deletes. The node manager
        /// must  start/stop reporting events for the specified object and all objects below it in
        /// the notifier hierarchy.
        /// </remarks>
        public virtual async ValueTask<ServiceResult> SubscribeToEventsAsync(
            OperationContext context,
            NodeHandle sourceId,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);

            // check for valid handle.
            NodeHandle? handle = IsHandleInNamespace(sourceId);

            if (handle == null)
            {
                return StatusCodes.BadNodeIdInvalid;
            }

            // check for valid node.
            NodeState source = await ValidateNodeAsync(systemContext, handle, null!, cancellationToken).ConfigureAwait(false);

            if (source == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            // subscribe to events.
            return await SubscribeToEventsAsync(
                systemContext, source, monitoredItem, unsubscribe, rootChange: null, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Subscribes or unsubscribes to events produced by all event sources for one logical binding.
        /// </summary>
        /// <remarks>
        /// This method is called when a event subscription is created or deleted. The node
        /// manager must start/stop reporting events for all objects that it manages.
        /// </remarks>
        /// <param name="context">The operation context.</param>
        /// <param name="subscriptionId">The subscription that owns the monitored item.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="unsubscribe">Whether to stop reporting the events.</param>
        /// <param name="binding">The logical owner of the change, or <c>null</c> for a direct call.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Any error.</returns>
        public virtual ValueTask<ServiceResult> SubscribeToAllEventsAsync(
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken = default)
        {
            return SubscribeToAllEventsCoreAsync(context, monitoredItem, unsubscribe, binding, cancellationToken);
        }

        private async ValueTask<ServiceResult> SubscribeToAllEventsCoreAsync(
            OperationContext context,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsBinding? binding,
            CancellationToken cancellationToken)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            (AllEventsSubscription subscription, AllEventsOwner owner, NodeState[] sources) =
                await PrepareAllEventsChangeAsync(monitoredItem, unsubscribe, binding, cancellationToken)
                    .ConfigureAwait(false);
            ServiceResult firstError = ServiceResult.Good;

            foreach (NodeState source in sources)
            {
                ServiceResult result;
                try
                {
                    result = await ChangeAllEventsRootAsync(
                        systemContext, source, monitoredItem, subscription, owner, unsubscribe,
                        cancellationToken).ConfigureAwait(false) ??
                        ServiceResult.Good;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (unsubscribe && exception is not OutOfMemoryException)
                {
                    m_logger.NodeManagerDeferredCleanupFailed(exception);
                    result = exception is ServiceResultException serviceException
                        ? new ServiceResult(serviceException)
                        : ServiceResult.Create(exception, StatusCodes.BadUnexpectedError,
                            "The event source could not complete subscription cleanup.");
                }
                if ((result.StatusCode == StatusCodes.BadNotSupported && !CanSubscribeToEvents(source)) ||
                    (unsubscribe && result.StatusCode == StatusCodes.BadNodeIdUnknown))
                {
                    continue;
                }
                if (ServiceResult.IsBad(result))
                {
                    if (!unsubscribe)
                    {
                        return result;
                    }
                    if (ServiceResult.IsGood(firstError))
                    {
                        firstError = result;
                    }
                }
            }

            return firstError;
        }

        /// <summary>
        /// Adds a root notifier.
        /// </summary>
        /// <param name="notifier">The notifier.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <remarks>
        /// A root notifier is a notifier owned by the NodeManager that is not the target of a
        /// HasNotifier reference. These nodes need to be linked directly to the Server object.
        /// </remarks>
        protected virtual async ValueTask AddRootNotifierAsync(NodeState notifier, CancellationToken cancellationToken = default)
        {
            AddRootNotifierSynchronously(notifier);
            if (!await PublishRootNotifierReferenceAsync(notifier, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "The root notifier is no longer registered by a published manager.");
            }

            // subscribe to existing events.
            ChangePreparer.StagingServer? staging = ChangePreparer.GetServer(this);
            bool canAttachExistingSubscriptions = staging is null ||
                Server.TryGetRootNotifierHost() is not { } rootNotifiers ||
                rootNotifiers.GetPublishedRootNotifierOwner(this) is not null;
            if (!SuppressExistingEventSubscriptions &&
                canAttachExistingSubscriptions &&
                (staging is null ||
                    (!staging.IsStaging && !staging.IsDetached)) &&
                Server.TryGetEventManager() is { } eventManager)
            {
                IList<IEventMonitoredItem> monitoredItems = eventManager
                    .GetMonitoredItems();

                for (int ii = 0; ii < monitoredItems.Count; ii++)
                {
                    if (monitoredItems[ii].MonitoringAllEvents)
                    {
                        IEventMonitoredItem item = monitoredItems[ii];
                        await ChangeAllEventsRootAsync(
                            SystemContext, notifier, item, subscription: null, owner: null, unsubscribe: false,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// Gets whether a node is already registered as a root notifier.
        /// </summary>
        /// <remarks>
        /// Used by fluent registration so that teardown removes only a registration it
        /// actually added. Removing one that was already there would strip the node's
        /// event callback and notifier reference from whoever does own it.
        /// </remarks>
        internal bool IsRootNotifier(NodeId nodeId)
        {
            return !nodeId.IsNull && RootNotifiers.TryGetValue(nodeId, out _);
        }

        /// <summary>
        /// Gets whether the exact node instance remains registered as a root notifier.
        /// </summary>
        internal bool IsCurrentRootNotifier(NodeState notifier)
        {
            return RootNotifiers.TryGetValue(notifier.NodeId, out NodeState? current) &&
                ReferenceEquals(current, notifier);
        }

        /// <summary>
        /// Removes an alarm root notifier only if the registered notifier is the same node instance.
        /// </summary>
        /// <param name="notifier">The alarm root notifier to remove if it is still registered.</param>
        internal ValueTask RemoveAlarmRootNotifierAsync(NodeState notifier)
        {
            return RootNotifiers.TryGetValue(notifier.NodeId, out NodeState? current) &&
                ReferenceEquals(current, notifier)
                    ? RemoveRootNotifierAsync(notifier, CancellationToken.None)
                    : default;
        }

        /// <summary>
        /// Synchronously registers a root event notifier owned by this node manager.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="notifier"/> is <c>null</c>.</exception>
        protected internal void AddRootNotifierSynchronously(NodeState notifier)
        {
            if (notifier == null)
            {
                throw new ArgumentNullException(nameof(notifier));
            }

            RootNotifiers.AddOrUpdate(notifier.NodeId, notifier, (key, _) => notifier);

            // need to prevent recursion with the server object.
            if (notifier.NodeId != ObjectIds.Server)
            {
                notifier.OnReportEventAsync = OnReportEventAsync;

                notifier.AddReferenceIfMissing(
                    ReferenceTypeIds.HasNotifier,
                    true,
                    ObjectIds.Server);

                // The matching forward reference on the Server Object belongs
                // to whichever node manager owns it, so it is published
                // through PublishRootNotifierReferenceAsync rather than being
                // written into the shared ServerObjectState from here.
            }
        }

        /// <summary>
        /// Publishes forward Server-object references for the registered root notifiers.
        /// </summary>
        internal async ValueTask PublishRootNotifierReferencesAsync(
            CancellationToken cancellationToken = default)
        {
            ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
            if (stagingServer?.RegisteredFacade is { } facade && Server.TryGetRootNotifierHost() is { } rootNotifiers)
            {
                foreach (NodeId notifierId in stagingServer.GetWithdrawnRootNotifierReferences())
                {
                    await rootNotifiers.RemoveWithdrawnRootNotifierReferenceAsync(
                        this, facade, notifierId, cancellationToken).ConfigureAwait(false);
                    stagingServer.ForgetWithdrawnRootNotifierReference(notifierId);
                }
            }
            foreach (NodeState notifier in RootNotifiers.Values)
            {
                await PublishRootNotifierReferenceAsync(notifier, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private async ValueTask<bool> PublishRootNotifierReferenceAsync(
            NodeState notifier,
            CancellationToken cancellationToken)
        {
            if (notifier.NodeId == ObjectIds.Server)
            {
                return true;
            }

            ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
            if (stagingServer?.IsDetached == true)
            {
                throw new ObjectDisposedException(nameof(AsyncCustomNodeManager));
            }
            if (stagingServer?.TryStageRootNotifierReference(notifier) == true)
            {
                return true;
            }

            if (Server.TryGetRootNotifierHost() is { } rootNotifiers)
            {
                IAsyncNodeManager? facade = rootNotifiers.GetPublishedRootNotifierOwner(this);
                if (facade is not null)
                {
                    return await rootNotifiers.PublishManagedRootNotifierReferenceAsync(
                        this, facade, notifier, cancellationToken).ConfigureAwait(false);
                }
                if (stagingServer is not null)
                {
                    // Reconciliation publishes roots added before the routing swap.
                    return true;
                }
            }

            ServerObjectState? serverObject = Server.TryGetServerObject();
            if (serverObject != null &&
                serverObject.ReferenceExists(
                    ReferenceTypeIds.HasNotifier,
                    false,
                    notifier.NodeId))
            {
                return true;
            }

            IList<IReference> references =
            [
                new ReferenceNode
                {
                    ReferenceTypeId = ReferenceTypeIds.HasNotifier,
                    IsInverse = false,
                    TargetId = notifier.NodeId
                }
            ];

            await Server.NodeManager.AddReferencesAsync(
                ObjectIds.Server,
                references,
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Removes a root notifier previously added with AddRootNotifier.
        /// </summary>
        /// <param name="notifier">The notifier.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ServiceResultException">An event subscription cannot be detached.</exception>
        /// <exception cref="AggregateException">One or more event-source cleanup callbacks fail.</exception>
        protected virtual async ValueTask RemoveRootNotifierAsync(
            NodeState notifier,
            CancellationToken cancellationToken = default)
        {
            ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(this);
            if (RootNotifiers.TryRemove(notifier.NodeId, notifier))
            {
                if (stagingServer?.IsStaging == true)
                {
                    stagingServer.UnstageRootNotifierReference(notifier);
                }
                var detached = new List<MonitoredNode2>();
                using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                {
                    if (m_monitoredItemManager.MonitoredNodes.TryGetValue(
                        notifier.NodeId, out MonitoredNode2? monitored))
                    {
                        foreach (IEventMonitoredItem item in monitored.GetEventItems())
                        {
                            if (!item.MonitoringAllEvents)
                            {
                                continue;
                            }
                            (MonitoredNode2? removed, ServiceResult result) = m_monitoredItemManager
                                .SubscribeToEvents(SystemContext, notifier, item, unsubscribe: true);
                            if (ServiceResult.IsBad(result))
                            {
                                throw new ServiceResultException(result);
                            }
                            notifier.SetAreEventsMonitored(SystemContext, false, true);
                            if (removed != null)
                            {
                                detached.Add(removed);
                            }
                        }
                    }
                    if (notifier.OnReportEventAsync == OnReportEventAsync)
                    {
                        notifier.OnReportEventAsync = null;
                    }
                }

                notifier.RemoveReference(
                    ReferenceTypeIds.HasNotifier,
                    true,
                    ObjectIds.Server);

                if (stagingServer is { IsDetached: true, IsStaging: false } &&
                    notifier.NodeId != ObjectIds.Server)
                {
                    RecordRemovedExternalReference(new LocalReference(
                        ObjectIds.Server, ReferenceTypeIds.HasNotifier, false, notifier.NodeId));
                }

                if (stagingServer?.IsStaging != true &&
                    stagingServer?.IsDetached != true &&
                    notifier.NodeId != ObjectIds.Server)
                {
                    if (stagingServer is not null && Server.TryGetManagedNodeHost() is { } managedNodes)
                    {
                        await managedNodes.RemoveManagedNodeReferencesAsync(
                            this,
                            [
                                new LocalReference(
                                    ObjectIds.Server, ReferenceTypeIds.HasNotifier, false, notifier.NodeId)
                            ],
                            null,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else if (Server.TryGetServerObject() is { } serverObject &&
                        serverObject.ReferenceExists(
                            ReferenceTypeIds.HasNotifier,
                            false,
                            notifier.NodeId))
                    {
                        serverObject.RemoveReference(
                            ReferenceTypeIds.HasNotifier,
                            false,
                            notifier.NodeId);
                    }
                }
                List<Exception>? failures = null;
                foreach (MonitoredNode2 monitored in detached)
                {
                    try
                    {
                        await OnSubscribeToEventsAsync(
                            SystemContext, monitored, true, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        (failures ??= []).Add(failure);
                    }
                }
                if (failures != null)
                {
                    throw new AggregateException("Root event subscription cleanup failed.", failures);
                }
            }
        }

        /// <summary>
        /// Reports an event for a root notifier.
        /// </summary>
        protected virtual void OnReportEvent(
            ISystemContext context,
            NodeState node,
            IFilterTarget e)
        {
            Server.ReportEvent(context, e);
        }

        /// <summary>
        /// Asynchronously reports an event for a root notifier, awaiting the server report so the
        /// producing thread is never blocked. This is the sink wired to the root notifier; the
        /// synchronous <see cref="OnReportEvent"/> is retained for compatibility.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="node">The notifier node.</param>
        /// <param name="e">The event.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected virtual async ValueTask OnReportEventAsync(
            ISystemContext context,
            NodeState node,
            IFilterTarget e,
            CancellationToken cancellationToken = default)
        {
            bool admitted = NodeManagerEventSources.TryCaptureSourceEmission(Server, this, out var emission, context: context);
            if (!admitted)
            {
                return;
            }
            using NodeManagerEventSources.SourceEmissionOrigin? origin = emission?.TransferToOrigin();
            await Server.ReportEventAsync(origin?.CreateContext(context) ?? context, e, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Subscribes to events of one source.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="source">The source.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="unsubscribe">if set to <c>true</c> [unsubscribe].</param>
        /// <param name="rootChange">
        /// The all-events root change this call applies, or <c>null</c> when the call subscribes the source
        /// directly. An override passes it unchanged to the base implementation.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Any error code.</returns>
        protected virtual ValueTask<ServiceResult> SubscribeToEventsAsync(
            ServerSystemContext context,
            NodeState source,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsRootChange? rootChange,
            CancellationToken cancellationToken = default)
        {
            return SubscribeToEventsCoreAsync(context, source, monitoredItem, unsubscribe, rootChange, cancellationToken);
        }

        private async ValueTask<ServiceResult> SubscribeToEventsCoreAsync(
            ServerSystemContext context,
            NodeState source,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe,
            AllEventsRootChange? rootChange,
            CancellationToken cancellationToken)
        {
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            AllEventsRootChange? change = rootChange?.Matches(source, monitoredItem, unsubscribe) == true
                ? rootChange
                : null;
            if (unsubscribe && change is not null)
            {
                return await ReleaseAllEventsRootAsync(context, source, monitoredItem, change, cancellationToken)
                    .ConfigureAwait(false);
            }
            MonitoredNode2? monitoredNode;
            ServiceResult serviceResult;
            bool wasSubscribed;
            using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
            {
                if (change is not null &&
                    (!IsCurrentRootNotifier(source) ||
                        (change.Owner is { Active: false }) ||
                        (change.Owner is null &&
                        m_allEventsSubscriptions.TryGetValue(monitoredItem, out AllEventsSubscription? current) &&
                        current.ActiveOwnerCount == 0)))
                {
                    return ServiceResult.Good;
                }
                wasSubscribed = m_monitoredItemManager.MonitoredNodes.TryGetValue(
                    source.NodeId,
                    out MonitoredNode2? existingMonitoredNode) &&
                    existingMonitoredNode.ContainsEventItem(
                        monitoredItem.Id);
                (monitoredNode, serviceResult) = m_monitoredItemManager!
                    .SubscribeToEvents(
                        context,
                        source,
                        monitoredItem,
                        unsubscribe);
                if (ServiceResult.IsBad(serviceResult))
                {
                    return serviceResult;
                }
                if (wasSubscribed == unsubscribe)
                {
                    source.SetAreEventsMonitored(context, !unsubscribe, true);
                }
            }

            // Signal event-source registries without holding the monitored-item semaphore.
            if (ServiceResult.IsGood(serviceResult) &&
                monitoredNode != null)
            {
                try
                {
                    await OnSubscribeToEventsAsync(context, monitoredNode, unsubscribe, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    if (!unsubscribe && !wasSubscribed)
                    {
                        var compensationFailures = new List<Exception>();
                        bool removed = false;
                        // This operation was already admitted. Rollback must also work after
                        // cancellation or shutdown has closed admission for new operations.
                        await m_monitoredItemSemaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            if (monitoredNode.TryGetEventItem(
                                    monitoredItem.Id, out IEventMonitoredItem? registered) &&
                                ReferenceEquals(registered, monitoredItem))
                            {
                                (_, ServiceResult removeResult) = m_monitoredItemManager.SubscribeToEvents(
                                    context, source, monitoredItem, unsubscribe: true);
                                if (ServiceResult.IsBad(removeResult))
                                {
                                    compensationFailures.Add(new ServiceResultException(removeResult));
                                }
                                source.SetAreEventsMonitored(context, false, true);
                                removed = true;
                                if (!monitoredNode.HasMonitoredItems)
                                {
                                    monitoredNode.Dispose();
                                }
                            }
                        }
                        catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                        {
                            compensationFailures.Add(cleanupFailure);
                        }
                        finally
                        {
                            m_monitoredItemSemaphore.Release();
                        }
                        if (removed)
                        {
                            try
                            {
                                await CompensateEventSubscriptionAsync(
                                    context, monitoredNode, true).ConfigureAwait(false);
                            }
                            catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                            {
                                compensationFailures.Add(cleanupFailure);
                            }
                        }
                        if (compensationFailures.Count > 0)
                        {
                            compensationFailures.Insert(0, exception);
                            throw new AggregateException(
                                "Event subscription creation and compensation both failed.",
                                compensationFailures);
                        }
                    }
                    throw;
                }
            }

            return serviceResult;
        }

        private async ValueTask CompensateEventSubscriptionAsync(
            ServerSystemContext context,
            MonitoredNode2 monitoredNode,
            bool unsubscribe)
        {
            TimeProvider clock = (Server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System;
            using CancellationTokenSource cleanup = clock.CreateCancellationTokenSource(TimeSpan.FromSeconds(5));
            await OnSubscribeToEventsAsync(context, monitoredNode, unsubscribe, cleanup.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// Called after subscribing/unsubscribing to events.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="monitoredNode">The monitored node.</param>
        /// <param name="unsubscribe">if set to <c>true</c> unsubscribing.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <remarks>
        /// Reconcile provider state with the monitored node's current membership and make unsubscribe idempotent.
        /// A release can race a pending subscribe callback; cleanup can unsubscribe again after
        /// that callback completes.
        /// </remarks>
        protected virtual ValueTask OnSubscribeToEventsAsync(
            ServerSystemContext context,
            MonitoredNode2 monitoredNode,
            bool unsubscribe,
            CancellationToken cancellationToken = default)
        {
            // defined by the sub-class
            return new ValueTask();
        }

        /// <summary>
        /// Tells the node manager to refresh any conditions associated with the specified monitored items.
        /// </summary>
        /// <remarks>
        /// This method is called when the condition refresh method is called for a subscription.
        /// The node manager must create a refresh event for each condition monitored by the subscription.
        /// </remarks>
        public virtual async ValueTask<ServiceResult> ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);

            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                // the IEventMonitoredItem should always be MonitoredItems since they are created by the MasterNodeManager.
                IEventMonitoredItem monitoredItem = monitoredItems[ii];

                if (monitoredItem == null)
                {
                    continue;
                }

                // each node to refresh with the registration of the item on it.
                var nodesToRefresh = new List<(NodeState Node, MonitoredNode2? Notifier)>();

                using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
                using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
                {
                    // check for server subscription.
                    if (monitoredItem.NodeId == ObjectIds.Server)
                    {
                        foreach (NodeState root in RootNotifiers.Values)
                        {
                            nodesToRefresh.Add((root, FindRefreshNotifier(root, monitoredItem)));
                        }
                    }
                    else
                    {
                        // check if monitored Item is managed by this node manager
                        if (!MonitoredItems.ContainsKey(monitoredItem.Id))
                        {
                            continue;
                        }

                        // get the refresh events.
                        if (monitoredItem.ManagerHandle is { } handle)
                        {
                            nodesToRefresh.Add((handle.Node, FindRefreshNotifier(handle.Node, monitoredItem)));
                        }
                    }
                }

                // the events are admitted only for the session and user of the request.
                var admission = EventDeliveryAdmission.From(context);
                var events = new List<IFilterTarget>();
                foreach ((NodeState node, MonitoredNode2? notifier) in nodesToRefresh)
                {
                    // block and wait for the refresh.
                    events.Clear();
                    node.ConditionRefresh(systemContext, events, true);

                    // queue the events through the event delivery engine, with the checks of
                    // an event reported on the notifier they were collected from.
                    for (int jj = 0; jj < events.Count; jj++)
                    {
                        await EventDeliveryEngine.DeliverAsync(
                            Server,
                            this,
                            events[jj],
                            monitoredItem,
                            notifier,
                            admission,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            // all done.
            return ServiceResult.Good;
        }

        /// <summary>
        /// The notifier registration that checks the events refreshed from
        /// <paramref name="node"/> for <paramref name="monitoredItem"/>: the item's registration
        /// on that notifier (as <see cref="IMonitoredItemManager.SubscribeToEvents"/> makes it
        /// for a Server subscription), else the notifier its handle links, else null.
        /// </summary>
        private MonitoredNode2? FindRefreshNotifier(NodeState node, IEventMonitoredItem monitoredItem)
        {
            return FindEventNotifier(node.NodeId, monitoredItem.Id) ?? monitoredItem.ManagerHandle?.MonitoredNode;
        }

        /// <summary>
        /// The registration of the all-events item <paramref name="monitoredItem"/> on the
        /// root notifiers of this node manager: the only one, or the one whose notifier has
        /// every effective access restriction of the others. A notifier without its own
        /// AccessRestrictions has the DefaultAccessRestrictions of its namespace, read with the
        /// subscriber context the delivery check uses. <c>Ambiguous</c> is set when no registration covers
        /// all restrictions, or when the namespace defaults cannot be read. A registration
        /// chosen among several comes with the root restrictions it was chosen by, which must
        /// still hold when the event is queued.
        /// </summary>
        internal async ValueTask<(MonitoredNode2? Registration, bool Ambiguous, RootRestrictionSnapshot? Roots)>
            FindRootEventNotifierAsync(
            IEventMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            List<MonitoredNode2>? registrations = null;
            foreach (NodeState root in RootNotifiers.Values)
            {
                if (FindEventNotifier(root.NodeId, monitoredItem.Id) is { } registration)
                {
                    (registrations ??= []).Add(registration);
                }
            }
            if (registrations == null)
            {
                return (null, false, null);
            }
            if (registrations.Count == 1)
            {
                return (registrations[0], false, null);
            }
            var nodes = new NodeState[registrations.Count];
            for (int ii = 0; ii < nodes.Length; ii++)
            {
                nodes[ii] = registrations[ii].Node;
            }
            var snapshot = new RootRestrictionSnapshot(Server, monitoredItem, nodes);
            var effective = new AccessRestrictionType[registrations.Count];
            AccessRestrictionType all = AccessRestrictionType.None;
            OperationContext? operationContext = null;
            try
            {
                ServerSystemContext? systemContext = null;
                for (int ii = 0; ii < registrations.Count; ii++)
                {
                    NodeState node = registrations[ii].Node;
                    if (node.AccessRestrictions is { } restrictions)
                    {
                        effective[ii] = restrictions;
                    }
                    else
                    {
                        // the subscriber's accepted-channel context, as the delivery check
                        // reads the namespace defaults with it.
                        operationContext ??= MonitoredReadAuthorization.CreateContext(monitoredItem);
                        systemContext ??= new ServerSystemContext(Server, operationContext);
                        NamespaceDefaultPermissions defaults = await NamespaceDefaultPermissionReader.ReadAsync(
                            Server, systemContext, node.NodeId.NamespaceIndex, cancellationToken).ConfigureAwait(false);
                        if (ServiceResult.IsBad(defaults.Status))
                        {
                            return (null, true, null);
                        }
                        effective[ii] = defaults.DefaultAccessRestrictions;
                    }
                    all |= effective[ii];
                }
            }
            finally
            {
                operationContext?.Dispose();
            }
            snapshot.Complete(effective);
            for (int ii = 0; ii < registrations.Count; ii++)
            {
                if (effective[ii] == all)
                {
                    return (registrations[ii], false, snapshot);
                }
            }
            return (null, true, null);
        }

        /// <summary>
        /// The <see cref="MonitoredNode2"/> of the notifier <paramref name="notifierId"/> when
        /// the event item <paramref name="monitoredItemId"/> is registered on it, otherwise null.
        /// </summary>
        internal MonitoredNode2? FindEventNotifier(NodeId notifierId, uint monitoredItemId)
        {
            return !notifierId.IsNull &&
                m_monitoredItemManager.MonitoredNodes.TryGetValue(notifierId, out MonitoredNode2? monitoredNode) &&
                monitoredNode.ContainsEventItem(monitoredItemId)
                ? monitoredNode
                : null;
        }

        /// <summary>
        /// Restore a set of monitored items after a restart.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="itemsToRestore"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"></exception>
        public virtual async ValueTask RestoreMonitoredItemsAsync(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity,
            CancellationToken cancellationToken = default)
        {
            if (itemsToRestore == null)
            {
                throw new ArgumentNullException(nameof(itemsToRestore));
            }

            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }

            if (Server.IsRunning)
            {
                throw new InvalidOperationException(
                    "Subscription restore can only occur on startup");
            }

            ServerSystemContext systemContext = SystemContext.Copy();
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToValidate = new List<NodeHandle>();
            var restoredItems = new List<IMonitoredItem>();

            for (int ii = 0; ii < itemsToRestore.Count; ii++)
            {
                IStoredMonitoredItem itemToCreate = itemsToRestore[ii];

                // skip items that have already been processed.
                if (itemToCreate.IsRestored)
                {
                    continue;
                }

                // check for valid handle.
                NodeHandle handle = await GetManagerHandleAsync(
                    systemContext,
                    itemToCreate.NodeId,
                    operationCache,
                    cancellationToken).ConfigureAwait(false);

                if (handle == null)
                {
                    continue;
                }

                // owned by this node manager.
                itemToCreate.IsRestored = true;

                handle.Index = ii;
                nodesToValidate.Add(handle);
            }

            // check for nothing to do.
            if (nodesToValidate.Count == 0)
            {
                return;
            }
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
            {
                // validates the nodes (reads values from the underlying data source if required).
                for (int ii = 0; ii < nodesToValidate.Count; ii++)
                {
                    NodeHandle handle = nodesToValidate[ii];

                    NodeState source;
                    try
                    {
                        source = await ValidateNodeAsync(
                            systemContext, handle, operationCache, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ServiceResultException exception)
                    {
                        m_logger.MonitoredItemRestoreFailed(exception, handle.NodeId);
                        continue;
                    }

                    if (source == null)
                    {
                        continue;
                    }

                    bool success;
                    IMonitoredItem? monitoredItem = null;

                    try
                    {
                        IStoredMonitoredItem itemToCreate = itemsToRestore[handle.Index];

                        // create monitored item.
                        success = RestoreMonitoredItem(
                            systemContext,
                            handle,
                            itemToCreate,
                            savedOwnerIdentity,
                            out monitoredItem);

                        if (!success)
                        {
                            continue;
                        }

                        // save the monitored item.
                        monitoredItems[handle.Index] = monitoredItem!;
                        restoredItems.Add(monitoredItem!);
                        monitoredItem = null; // ownership transferred
                    }
                    finally
                    {
                        (monitoredItem as IDisposable)?.Dispose();
                    }
                }

                m_monitoredItemManager.ApplyChanges();
            }

            // tell the value sources which values are monitored now.
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);

            // do any post processing.
            OnCreateMonitoredItemsComplete(systemContext, monitoredItems);
            await OnCreateMonitoredItemsCompleteAsync(
                systemContext,
                restoredItems,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Restore a single monitored Item after a restart
        /// </summary>
        /// <returns>true if sucesfully restored</returns>
        protected virtual bool RestoreMonitoredItem(
            ServerSystemContext context,
            NodeHandle handle,
            IStoredMonitoredItem storedMonitoredItem,
            IUserIdentity savedOwnerIdentity,
            out IMonitoredItem? monitoredItem)
        {
            monitoredItem = null;

            // validate attribute.
            if (!Attributes.IsValid(handle.Node.NodeClass, storedMonitoredItem.AttributeId))
            {
                return false;
            }

            // put an upper limit on queue size.
            storedMonitoredItem.QueueSize = SubscriptionManager.CalculateRevisedQueueSize(
                storedMonitoredItem.IsDurable,
                storedMonitoredItem.QueueSize,
                MaxQueueSize,
                MaxDurableQueueSize);

            bool success = m_monitoredItemManager.RestoreMonitoredItem(
                Server,
                this,
                context,
                handle,
                storedMonitoredItem,
                savedOwnerIdentity,
                AddNodeToComponentCache,
                out ISampledDataChangeMonitoredItem restoredItem);

            monitoredItem = restoredItem;

            if (success)
            {
                bool created = false;
                try
                {
                    OnMonitoredItemCreated(context, handle, restoredItem);
                    created = true;
                }
                finally
                {
                    if (!created)
                    {
                        // release the item so that a retry of the restore can recreate it.
                        DeleteFailedMonitoredItem(
                            context,
                            handle,
                            restoredItem,
                            HoldsComponentCacheReference(restoredItem));
                        monitoredItem = null;
                    }
                }
            }

            return success;
        }

        /// <summary>
        /// Creates a new set of monitored items for a set of variables.
        /// </summary>
        /// <remarks>
        /// This method only handles data change subscriptions. Event subscriptions are created by the SDK.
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
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var createdItems = new List<IMonitoredItem>();
            bool batched = !IsCreateMonitoredItemOverridden;
            List<PreparedMonitoredItemCreate>? prepared = null;

            // Resolve providers and acquire initial values without holding the registry semaphore.
            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemCreateOperation operation = operations.Span[ii];
                NodeHandle? handle = GetOperationHandle(operation.Handle, operation.Node);
                if (handle == null)
                {
                    continue;
                }

                (NodeState? source, ServiceResult? validationError) = await ValidateNodeForOperationAsync(
                    systemContext, handle, operationCache, cancellationToken).ConfigureAwait(false);

                if (source == null)
                {
                    operation.SetError(validationError ?? StatusCodes.BadNodeIdUnknown);
                    continue;
                }

                if (batched)
                {
                    // Validated now; created and committed with the other items of the request.
                    (ServiceResult? refused, PreparedMonitoredItemCreate? item) = await PrepareMonitoredItemCreateAsync(
                        systemContext,
                        handle,
                        subscriptionId,
                        publishingInterval,
                        context.DiagnosticsMask,
                        timestampsToReturn,
                        operation.Request,
                        createDurable,
                        monitoredItemIdFactory,
                        cancellationToken).ConfigureAwait(false);
                    if (item == null)
                    {
                        operation.SetFilterResult(null);
                        operation.SetError(refused);
                        continue;
                    }
                    item.Operation = operation;
                    (prepared ??= new List<PreparedMonitoredItemCreate>(operations.Length - ii)).Add(item);
                    continue;
                }

                // The node resolved; cancellation during admission must not retain the lookup placeholder.
                operation.SetError(ServiceResult.Good);
                (ServiceResult error, MonitoringFilterResult? filterResult, IMonitoredItem? monitoredItem) =
                    await CreateMonitoredItemAsync(
                        systemContext,
                        handle,
                        subscriptionId,
                        publishingInterval,
                        context.DiagnosticsMask,
                        timestampsToReturn,
                        operation.Request,
                        createDurable,
                        monitoredItemIdFactory,
                        cancellationToken).ConfigureAwait(false);

                operation.SetFilterResult(filterResult);

                if (ServiceResult.IsBad(error))
                {
                    operation.SetError(error);
                    continue;
                }

                operation.SetResult(monitoredItem!, error);
                createdItems.Add(monitoredItem!);
            }

            if (prepared != null)
            {
                await CreatePreparedMonitoredItemsAsync(prepared, createdItems, cancellationToken).ConfigureAwait(false);
            }

            using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
            {
                m_monitoredItemManager.ApplyChanges();
            }

            // tell the value sources which values are monitored now.
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);

            // do any post processing.
            OnCreateMonitoredItemsComplete(systemContext, createdItems);
            await OnCreateMonitoredItemsCompleteAsync(
                systemContext,
                createdItems,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Called when a batch of monitored items has been created.
        /// </summary>
        protected virtual void OnCreateMonitoredItemsComplete(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            // defined by the sub-class
        }

        /// <summary>
        /// Called asynchronously after a batch of monitored items has been
        /// created and committed to the monitored-item manager.
        /// </summary>
        protected virtual ValueTask OnCreateMonitoredItemsCompleteAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            // defined by the sub-class
            return default;
        }

        /// <summary>
        /// Called before the stack creates a data-change monitored item.
        /// </summary>
        protected virtual ValueTask<MonitoredItemCreateDecision>
            OnCreatingMonitoredItemAsync(
                MonitoredItemCreateContext context,
                CancellationToken cancellationToken = default)
        {
            return new ValueTask<MonitoredItemCreateDecision>(
                MonitoredItemCreateDecision.UseDefault());
        }

        /// <summary>
        /// Creates a new set of monitored items for a set of variables.
        /// </summary>
        /// <remarks>
        /// This method only handles data change subscriptions. Event subscriptions are created by the SDK.
        /// </remarks>
        protected virtual async ValueTask<(ServiceResult error, MonitoringFilterResult? filterResult, IMonitoredItem? monitoredItem)> CreateMonitoredItemAsync(
            ServerSystemContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemId,
            CancellationToken cancellationToken = default)
        {
            (ServiceResult? refused, PreparedMonitoredItemCreate? prepared) = await PrepareMonitoredItemCreateAsync(
                context,
                handle,
                subscriptionId,
                publishingInterval,
                diagnosticsMasks,
                timestampsToReturn,
                itemToCreate,
                createDurable,
                monitoredItemId,
                cancellationToken).ConfigureAwait(false);
            if (prepared == null)
            {
                return (refused!, null, null);
            }

            using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
            {
                CreatePreparedMonitoredItem(prepared);
            }
            if (prepared.Item == null)
            {
                return (prepared.Error, prepared.FilterResult, null);
            }

            try
            {
                await ReadPreparedInitialValueAsync(prepared, cancellationToken).ConfigureAwait(false);
                using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CommitPreparedMonitoredItem(prepared);
                }
            }
            catch
            {
                using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                {
                    DeleteUncommittedMonitoredItem(prepared);
                }
                throw;
            }
            return (prepared.Error, prepared.FilterResult, prepared.Committed ? prepared.Item : null);
        }

        /// <summary>
        /// Whether a subclass overrides <see cref="CreateMonitoredItemAsync"/>. Batched
        /// creation runs the stages of the base implementation for all items of a request at
        /// once, so it is only used while the base implementation creates every item. Where the
        /// override cannot be determined, the items are created one by one.
        /// </summary>
        private bool IsCreateMonitoredItemOverridden
        {
            get
            {
                int state = Volatile.Read(ref m_createMonitoredItemOverride);
                if (state == 0)
                {
                    Func<ServerSystemContext, NodeHandle, uint, double, DiagnosticsMasks, TimestampsToReturn,
                        MonitoredItemCreateRequest, bool, MonitoredItemIdFactory, CancellationToken,
                        ValueTask<(ServiceResult, MonitoringFilterResult?, IMonitoredItem?)>> create = CreateMonitoredItemAsync;
                    try
                    {
                        state = create.Method.DeclaringType == typeof(AsyncCustomNodeManager) ? 1 : 2;
                    }
                    catch (NotSupportedException)
                    {
                        state = 2;
                    }
                    Volatile.Write(ref m_createMonitoredItemOverride, state);
                }
                return state != 1;
            }
        }

        /// <summary>
        /// Creates the data-change monitored items of a request in stages, so the monitored-item
        /// semaphore is taken twice per request instead of twice per item: every item is
        /// validated, all are created under one acquisition, every initial value is read, and
        /// all are committed under a second acquisition. Concurrent requests of many sessions
        /// otherwise queue on the semaphore once per item and hand it over through the thread pool.
        /// </summary>
        private async ValueTask CreatePreparedMonitoredItemsAsync(
            List<PreparedMonitoredItemCreate> prepared,
            List<IMonitoredItem> createdItems,
            CancellationToken cancellationToken)
        {
            try
            {
                using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
                {
                    for (int ii = 0; ii < prepared.Count; ii++)
                    {
                        CreatePreparedMonitoredItem(prepared[ii]);
                    }
                }

                for (int ii = 0; ii < prepared.Count; ii++)
                {
                    if (prepared[ii].Item != null)
                    {
                        await ReadPreparedInitialValueAsync(prepared[ii], cancellationToken).ConfigureAwait(false);
                    }
                }

                using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int ii = 0; ii < prepared.Count; ii++)
                    {
                        PreparedMonitoredItemCreate item = prepared[ii];
                        if (item.Item != null)
                        {
                            CommitPreparedMonitoredItem(item);
                        }

                        // Publish each result before the next commit: an item committed before a
                        // later commit throws stays registered, so the dispatcher must hand it
                        // to the subscription.
                        item.Operation.SetFilterResult(item.FilterResult);
                        if (item.Committed)
                        {
                            item.Operation.SetResult(item.Item!, item.Error);
                            createdItems.Add(item.Item!);
                        }
                        else
                        {
                            item.Operation.SetError(item.Error);
                        }
                    }
                }
            }
            catch
            {
                // Uncommitted items keep the lookup placeholder, which the dispatcher reports
                // as the cancellation or failure of the request.
                using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                {
                    for (int ii = 0; ii < prepared.Count; ii++)
                    {
                        DeleteUncommittedMonitoredItem(prepared[ii]);
                    }
                }
                throw;
            }
        }

        /// <summary>
        /// Validates a data-change monitored item without holding the monitored-item semaphore:
        /// the creation decision, the attribute, the permissions, and the revised sampling
        /// interval, queue size and filter.
        /// </summary>
        /// <returns>The prepared item, or the error that refuses it.</returns>
        private async ValueTask<(ServiceResult? Error, PreparedMonitoredItemCreate? Prepared)> PrepareMonitoredItemCreateAsync(
            ServerSystemContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemId,
            CancellationToken cancellationToken)
        {
            var createContext = new MonitoredItemCreateContext(
                context,
                handle,
                subscriptionId,
                publishingInterval,
                diagnosticsMasks,
                timestampsToReturn,
                itemToCreate,
                createDurable);
            MonitoredItemCreateDecision decision =
                await OnCreatingMonitoredItemAsync(
                    createContext,
                    cancellationToken).ConfigureAwait(false);
            if (decision.Kind == MonitoredItemCreateDecisionKind.Refuse)
            {
                return (decision.Error!, null);
            }

            // validate parameters.
            MonitoringParameters parameters = itemToCreate.RequestedParameters;

            // validate attribute.
            if (!Attributes.IsValid(handle.Node.NodeClass, itemToCreate.ItemToMonitor.AttributeId))
            {
                return (StatusCodes.BadAttributeIdInvalid, null);
            }

            ServiceResult readAuthorization = await ValidateRolePermissionsAsync(
                context.OperationContext!,
                handle.NodeId,
                MonitoredReadAuthorization.PermissionFor(itemToCreate.ItemToMonitor.AttributeId),
                cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(readAuthorization))
            {
                return (readAuthorization, null);
            }
            readAuthorization = await ValidateMonitoredReadAsync(
                context, handle.Node, itemToCreate.ItemToMonitor.AttributeId, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(readAuthorization))
            {
                return (readAuthorization, null);
            }

            // determine the sampling interval.
            double samplingInterval = SubscriptionManager.CalculateRevisedSamplingInterval(
                itemToCreate.RequestedParameters.SamplingInterval,
                publishingInterval,
                handle.Node,
                itemToCreate.ItemToMonitor.AttributeId,
                MinSupportedSamplingInterval);

            // put an upper limit on queue size.
            uint revisedQueueSize = SubscriptionManager.CalculateRevisedQueueSize(
                createDurable,
                itemToCreate.RequestedParameters.QueueSize,
                MaxQueueSize,
                MaxDurableQueueSize);

            // validate the monitoring filter against the sampling interval the item gets,
            // so the revised processing interval is at least twice it (Part 4 7.22.4).
            ValidateMonitoringFilterResult validateMonitoringFilterResult = await ValidateMonitoringFilterAsync(
                context,
                handle,
                itemToCreate.ItemToMonitor.AttributeId,
                GetGroupSamplingInterval(handle.Node, itemToCreate.ItemToMonitor.AttributeId, samplingInterval),
                revisedQueueSize,
                parameters.Filter,
                cancellationToken).ConfigureAwait(false);

            if (ServiceResult.IsBad(validateMonitoringFilterResult.StatusCode))
            {
                return (validateMonitoringFilterResult.StatusCode, null);
            }

            return (null, new PreparedMonitoredItemCreate(
                context,
                handle,
                subscriptionId,
                publishingInterval,
                diagnosticsMasks,
                timestampsToReturn,
                itemToCreate,
                createDurable,
                monitoredItemId,
                decision,
                samplingInterval,
                revisedQueueSize,
                validateMonitoringFilterResult));
        }

        /// <summary>
        /// Creates a prepared monitored item in the monitored-item manager. The caller holds
        /// the monitored-item semaphore.
        /// </summary>
        private void CreatePreparedMonitoredItem(PreparedMonitoredItemCreate prepared)
        {
            MonitoredItemCreateDecision decision = prepared.Decision;
            ValidateMonitoringFilterResult filter = prepared.FilterValidation;
            if (decision.Kind == MonitoredItemCreateDecisionKind.Custom)
            {
                bool admitted = NodeManagerEventSources.TryBeginCustomSourceCreation(Server, this, out var admission);
                using var creationAdmission = admission;
                if (!admitted || m_monitoredItemManager is not ICustomMonitoredItemManager customManager)
                {
                    prepared.Error = StatusCodes.BadNotSupported;
                    return;
                }

                prepared.Item = customManager.CreateCustomMonitoredItem(
                    Server,
                    this,
                    prepared.Context,
                    prepared.Handle,
                    prepared.SubscriptionId,
                    prepared.PublishingInterval,
                    prepared.DiagnosticsMasks,
                    prepared.TimestampsToReturn,
                    prepared.Request,
                    filter.Range,
                    filter.FilterToUse,
                    prepared.SamplingInterval,
                    prepared.QueueSize,
                    prepared.CreateDurable,
                    prepared.MonitoredItemId,
                    AddNodeToComponentCache,
                    RemoveNodeFromComponentCache,
                    decision.Factory!,
                    decision.QueueInitialValue);
            }
            else
            {
                prepared.Item = m_monitoredItemManager.CreateMonitoredItem(
                    Server,
                    this,
                    prepared.Context,
                    prepared.Handle,
                    prepared.SubscriptionId,
                    prepared.PublishingInterval,
                    prepared.DiagnosticsMasks,
                    prepared.TimestampsToReturn,
                    prepared.Request,
                    filter.Range,
                    filter.FilterToUse,
                    prepared.SamplingInterval,
                    prepared.QueueSize,
                    prepared.CreateDurable,
                    prepared.MonitoredItemId,
                    AddNodeToComponentCache);
            }

            // pushed items hold a component-cache reference, sampled items do not.
            prepared.ComponentCacheReferenceAdded = HoldsComponentCacheReference(prepared.Item);
        }

        /// <summary>
        /// Reads or primes the initial value of a created monitored item without holding the
        /// monitored-item semaphore. A failure that fails creation marks the item for deletion
        /// at commit.
        /// </summary>
        private async ValueTask ReadPreparedInitialValueAsync(
            PreparedMonitoredItemCreate prepared,
            CancellationToken cancellationToken)
        {
            MonitoredItemCreateDecision decision = prepared.Decision;
            ISampledDataChangeMonitoredItem item = prepared.Item!;
            if (decision.QueueInitialValue &&
                (item.MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) != 0)
            {
                prepared.Error = StatusCodes.BadConfigurationError;
                prepared.FailCreation = true;
                return;
            }

            prepared.Error = ServiceResult.Good;
            if (decision.Kind != MonitoredItemCreateDecisionKind.Custom ||
                decision.QueueInitialValue)
            {
                InitialValueReadResult initialValue =
                    await ReadInitialValueAsync(
                        prepared.Context,
                        prepared.Handle,
                        item,
                        prepared.FilterValidation.FilterToUse,
                        cancellationToken).ConfigureAwait(false);
                prepared.Error = initialValue.Error;
                if (ServiceResult.IsBad(initialValue.Error))
                {
                    if (initialValue.FailCreation ||
                        IsFatalInitialReadError(initialValue.Error))
                    {
                        prepared.FailCreation = true;
                        return;
                    }
                    prepared.Error = StatusCodes.Good;
                }
            }
        }

        /// <summary>
        /// Commits a created monitored item, or deletes it when its initial value failed
        /// creation. The caller holds the monitored-item semaphore.
        /// </summary>
        private void CommitPreparedMonitoredItem(PreparedMonitoredItemCreate prepared)
        {
            ISampledDataChangeMonitoredItem item = prepared.Item!;
            if (prepared.FailCreation)
            {
                DeleteUncommittedMonitoredItem(prepared);
                return;
            }

            if (!MonitoredItems.TryGetValue(item.Id, out IMonitoredItem? current) ||
                !ReferenceEquals(current, item) ||
                !ReferenceEquals(item.ManagerHandle, prepared.Handle))
            {
                prepared.Error = StatusCodes.BadMonitoredItemIdInvalid;
                return;
            }

            ServiceResult completion = item.CompleteInitialValue();
            if (ServiceResult.IsBad(completion))
            {
                prepared.Error = completion;
                DeleteUncommittedMonitoredItem(prepared);
                return;
            }

            OnMonitoredItemCreated(prepared.Context, prepared.Handle, item);
            prepared.Committed = true;
        }

        /// <summary>
        /// Deletes a created monitored item that was not committed. The caller holds the
        /// monitored-item semaphore.
        /// </summary>
        private void DeleteUncommittedMonitoredItem(PreparedMonitoredItemCreate prepared)
        {
            if (prepared.Item == null || prepared.Committed || prepared.Deleted)
            {
                return;
            }
            prepared.Deleted = true;
            DeleteFailedMonitoredItem(
                prepared.Context,
                prepared.Handle,
                prepared.Item,
                prepared.ComponentCacheReferenceAdded);
        }

        /// <summary>
        /// A data-change monitored item on its way through the creation stages.
        /// </summary>
        private sealed class PreparedMonitoredItemCreate
        {
            public PreparedMonitoredItemCreate(
                ServerSystemContext context,
                NodeHandle handle,
                uint subscriptionId,
                double publishingInterval,
                DiagnosticsMasks diagnosticsMasks,
                TimestampsToReturn timestampsToReturn,
                MonitoredItemCreateRequest request,
                bool createDurable,
                MonitoredItemIdFactory monitoredItemId,
                MonitoredItemCreateDecision decision,
                double samplingInterval,
                uint queueSize,
                ValidateMonitoringFilterResult filterValidation)
            {
                Context = context;
                Handle = handle;
                SubscriptionId = subscriptionId;
                PublishingInterval = publishingInterval;
                DiagnosticsMasks = diagnosticsMasks;
                TimestampsToReturn = timestampsToReturn;
                Request = request;
                CreateDurable = createDurable;
                MonitoredItemId = monitoredItemId;
                Decision = decision;
                SamplingInterval = samplingInterval;
                QueueSize = queueSize;
                FilterValidation = filterValidation;
                FilterResult = filterValidation.FilterResult;
                Error = ServiceResult.Good;
            }

            public ServerSystemContext Context { get; }
            public NodeHandle Handle { get; }
            public uint SubscriptionId { get; }
            public double PublishingInterval { get; }
            public DiagnosticsMasks DiagnosticsMasks { get; }
            public TimestampsToReturn TimestampsToReturn { get; }
            public MonitoredItemCreateRequest Request { get; }
            public bool CreateDurable { get; }
            public MonitoredItemIdFactory MonitoredItemId { get; }
            public MonitoredItemCreateDecision Decision { get; }
            public double SamplingInterval { get; }
            public uint QueueSize { get; }
            public ValidateMonitoringFilterResult FilterValidation { get; }
            public MonitoringFilterResult? FilterResult { get; }

            /// <summary>Whether the created item holds a component-cache reference (pushed items).</summary>
            public bool ComponentCacheReferenceAdded { get; set; }

            /// <summary>The operation of a batched request; default for a single item.</summary>
            public MonitoredItemCreateOperation Operation { get; set; }

            /// <summary>The created item, or <c>null</c> until it is created or when creation failed.</summary>
            public ISampledDataChangeMonitoredItem? Item { get; set; }

            /// <summary>The operation result.</summary>
            public ServiceResult Error { get; set; }

            /// <summary>The initial value failed creation: the item is deleted at commit.</summary>
            public bool FailCreation { get; set; }

            /// <summary>The item was committed and belongs to the subscription.</summary>
            public bool Committed { get; set; }

            /// <summary>The uncommitted item was deleted.</summary>
            public bool Deleted { get; set; }
        }

        private void DeleteFailedMonitoredItem(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            bool componentCacheReferenceAdded)
        {
            if (!MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? current) ||
                !ReferenceEquals(current, monitoredItem) ||
                !ReferenceEquals(monitoredItem.ManagerHandle, handle))
            {
                return;
            }
            StatusCode statusCode = m_monitoredItemManager.DeleteMonitoredItem(
                context,
                monitoredItem,
                handle);
            if (StatusCode.IsGood(statusCode) &&
                componentCacheReferenceAdded)
            {
                RemoveNodeFromComponentCache(context, handle);
            }
            monitoredItem.Dispose();
            m_monitoredItemManager.ApplyChanges();
        }

        /// <summary>
        /// Result of reading or priming the initial monitored-item value.
        /// </summary>
        protected readonly record struct InitialValueReadResult(
            ServiceResult Error,
            bool FailCreation = false);

        /// <summary>
        /// Reads the initial value for a monitored item.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The item handle.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="filter">The revised monitoring filter.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected virtual async ValueTask<InitialValueReadResult>
            ReadInitialValueAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringFilter? filter,
            CancellationToken cancellationToken = default)
        {
            if (monitoredItem.AttributeId != Attributes.Value ||
                filter is not ServerAggregateFilter aggregateFilter)
            {
                return await ReadCurrentValueAsync(
                    context, handle, monitoredItem, cancellationToken).ConfigureAwait(false);
            }

            DateTimeUtc utcNow = ((Server as ITimeProviderProvider)?.TimeProvider ??
                TimeProvider.System).GetUtcNow().UtcDateTime;
            if (aggregateFilter.StartTime >= utcNow ||
                context.OperationContext == null)
            {
                return await ReadCurrentValueAsync(
                    context, handle, monitoredItem, cancellationToken).ConfigureAwait(false);
            }

            IHistorianProvider? provider =
                aggregateFilter.HistorianProvider ??
                ResolveHistorianProvider(handle.Node);
            if (provider is not IHistorianDataProvider dataProvider ||
                ServiceResult.IsBad(await ValidateHistoryAccessAsync(
                    context, handle, cancellationToken).ConfigureAwait(false)))
            {
                return await ReadCurrentValueAsync(
                    context, handle, monitoredItem, cancellationToken).ConfigureAwait(false);
            }

            HistorianNodeCapabilities? capabilities =
                ReferenceEquals(provider, aggregateFilter.HistorianProvider)
                    ? aggregateFilter.HistorianCapabilities
                    : null;
            if (capabilities == null)
            {
                try
                {
                    capabilities = await provider
                        .GetCapabilitiesAsync(handle.NodeId, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is ServiceResultException or
                    TimeoutException or
                    IOException)
                {
                    return QueueInitialHistoryFailure(
                        monitoredItem,
                        utcNow,
                        CreateInitialHistoryError(exception));
                }
            }
            if (!capabilities.ReadRawData)
            {
                return await ReadCurrentValueAsync(
                    context, handle, monitoredItem, cancellationToken).ConfigureAwait(false);
            }
            if (!m_prevalidatedInitialValueRequests.TryGetValue(
                aggregateFilter,
                out _))
            {
                ServiceResult requestValidation = await ValidateInitialValueRequestAsync(
                    context,
                    handle,
                    monitoredItem,
                    cancellationToken).ConfigureAwait(false);
                if (IsFatalInitialReadError(requestValidation))
                {
                    return new InitialValueReadResult(
                        requestValidation,
                        FailCreation: true);
                }
            }

            var historianContext = new HistorianOperationContext(
                context,
                context.OperationContext,
                handle.Node,
                HistoryUpdateType.Insert);
            var request = new HistorianRawReadRequest
            {
                NodeId = handle.NodeId,
                StartTime = aggregateFilter.StartTime,
                EndTime = utcNow,
                MaxValues = capabilities.MaxReturnDataValues,
                // Never let the provider materialise more than the priming cap in one
                // page: MaxReturnDataValues may be zero (no provider limit).
                PageLimit = capabilities.MaxReturnDataValues > 0
                    ? Math.Min(capabilities.MaxReturnDataValues, kMaxInitialHistoryPageLimit)
                    : kMaxInitialHistoryPageLimit,
                IsForward = true,
                ReturnBounds = true
            };
            HistorianResumeToken token = default;
            int valueCount = 0;
            try
            {
                for (int pageCount = 0;
                    pageCount < kMaxInitialHistoryPages;
                    pageCount++)
                {
                    HistorianPage<HistoricalDataValue> page =
                        await dataProvider.ReadRawAsync(
                            historianContext,
                            request,
                            token,
                            cancellationToken).ConfigureAwait(false);
                    ServiceResult authorization = await ValidateRolePermissionsAsync(
                        context.OperationContext!, handle.NodeId, PermissionType.Read, cancellationToken)
                        .ConfigureAwait(false);
                    if (!ServiceResult.IsBad(authorization))
                    {
                        authorization = await MonitoredReadAuthorization.ValidateAsync(
                            this, handle.Node, context, Attributes.Value, cancellationToken).ConfigureAwait(false);
                    }
                    if (ServiceResult.IsBad(authorization))
                    {
                        return QueueInitialHistoryFailure(monitoredItem, utcNow, authorization);
                    }
                    foreach (HistoricalDataValue historicalValue in page.Values)
                    {
                        // the priming window is client controlled (StartTime and
                        // ProcessingInterval), so bound the history scanned inline.
                        if (++valueCount > kMaxInitialHistoryValues)
                        {
                            return QueueInitialHistoryFailure(
                                monitoredItem,
                                utcNow,
                                new ServiceResult(
                                    StatusCodes.BadTimeout,
                                    new LocalizedText(
                                        "Initial historical value priming exceeded the value limit.")));
                        }
                        if (historicalValue.IsBound &&
                            historicalValue.Value.SourceTimestamp > utcNow)
                        {
                            continue;
                        }
                        (DataValue value, ServiceResult valueError) =
                            ApplyMonitoredItemRangeAndEncoding(
                                context,
                                monitoredItem,
                                historicalValue.Value);
                        if (IsFatalInitialReadError(valueError))
                        {
                            return QueueInitialHistoryFailure(
                                monitoredItem,
                                utcNow,
                                valueError,
                                failCreation: true);
                        }
                        QueueInitialValue(
                            monitoredItem,
                            value,
                            valueError,
                            ignoreFilters: false,
                            context: context.OperationContext);
                    }

                    if (page.IsFinal)
                    {
                        return new InitialValueReadResult(
                            ServiceResult.Good);
                    }
                    if (page.NextToken == token)
                    {
                        return QueueInitialHistoryFailure(
                            monitoredItem,
                            utcNow,
                            new ServiceResult(
                                StatusCodes.BadContinuationPointInvalid,
                                new LocalizedText(
                                    "The historian returned a continuation token that did not advance.")));
                    }
                    token = page.NextToken;
                }

                return QueueInitialHistoryFailure(
                    monitoredItem,
                    utcNow,
                    new ServiceResult(
                        StatusCodes.BadTimeout,
                        new LocalizedText(
                            "Initial historical value priming exceeded the page limit.")));
            }
            catch (Exception exception) when (
                exception is ServiceResultException or
                TimeoutException or
                IOException)
            {
                return QueueInitialHistoryFailure(
                    monitoredItem,
                    utcNow,
                    CreateInitialHistoryError(exception));
            }
        }

        private static (DataValue Value, ServiceResult Error)
            ApplyMonitoredItemRangeAndEncoding(
            ISystemContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            in DataValue historicalValue)
        {
            Variant value = historicalValue.WrappedValue.Copy();
            ServiceResult result =
                BaseVariableState.ApplyIndexRangeAndDataEncoding(
                    context,
                    monitoredItem.IndexRange,
                    monitoredItem.DataEncoding,
                    ref value);
            if (ServiceResult.IsBad(result))
            {
                return (
                    new DataValue(
                        Variant.Null,
                        result.StatusCode,
                        historicalValue.SourceTimestamp,
                        historicalValue.ServerTimestamp),
                    result);
            }
            return (
                new DataValue(
                    value,
                    historicalValue.StatusCode,
                    historicalValue.SourceTimestamp,
                    historicalValue.ServerTimestamp),
                ServiceResult.Good);
        }

        private async ValueTask<InitialValueReadResult> ReadCurrentValueAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            (ServiceResult error, DataValue value) = await ReadMonitoredValueAsync(
                context, handle, monitoredItem, cancellationToken).ConfigureAwait(false);
            QueueInitialValue(
                monitoredItem, value, error, ignoreFilters: true,
                context: context.OperationContext);
            return new InitialValueReadResult(error);
        }

        private async ValueTask<(ServiceResult, DataValue)> ReadMonitoredValueAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            var initialValue = new DataValue(
                Variant.Null,
                StatusCodes.BadWaitingForInitialData,
                DateTimeUtc.MinValue,
                ((Server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime);
            cancellationToken.ThrowIfCancellationRequested();
            (ServiceResult error, DataValue value) = await handle.Node.ReadAttributeAsync(
                context,
                monitoredItem.AttributeId,
                monitoredItem.IndexRange,
                monitoredItem.DataEncoding,
                initialValue,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ISession? session = monitoredItem.Session ?? context.OperationContext?.Session;
            if (session != null && !ReferenceEquals(context.UserIdentity, session.EffectiveIdentity))
            {
                return (StatusCodes.BadUserAccessDenied, DataValue.FromStatusCode(StatusCodes.BadUserAccessDenied));
            }
            using OperationContext? current = session == null ? null : MonitoredReadAuthorization.CreateContext(session);
            ServerSystemContext subscriberContext = current != null
                ? SystemContext.Copy(current)
                : context;
            ServiceResult authorization = await ValidateRolePermissionsAsync(
                subscriberContext.OperationContext!,
                handle.NodeId,
                MonitoredReadAuthorization.PermissionFor(monitoredItem.AttributeId),
                cancellationToken).ConfigureAwait(false);
            if (!ServiceResult.IsBad(authorization))
            {
                authorization = await MonitoredReadAuthorization.ValidateAsync(
                    this, handle.Node, subscriberContext, monitoredItem.AttributeId, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (ServiceResult.IsBad(authorization))
            {
                return (authorization, DataValue.FromStatusCode(authorization.StatusCode));
            }
            value = await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                this, subscriberContext.OperationContext!, handle.NodeId, monitoredItem.AttributeId, value,
                cancellationToken).ConfigureAwait(false);
            return (error, value);
        }

        /// <summary>
        /// Checks that the session may read the history used to prime an
        /// aggregate or to count its annotations, applying the same AccessLevel, UserAccessLevel and
        /// ReadHistory permission checks as the HistoryRead service.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateHistoryAccessAsync(
            ServerSystemContext context,
            NodeHandle handle,
            CancellationToken cancellationToken)
        {
            if (handle.Node is not BaseVariableState variable ||
                (variable.AccessLevel & AccessLevels.HistoryRead) == 0)
            {
                return StatusCodes.BadUserAccessDenied;
            }

            ServiceResult userAccess = HistorianDispatcher.ValidateUserAccessLevel(
                context, variable, AccessLevels.HistoryRead);
            if (ServiceResult.IsBad(userAccess))
            {
                return userAccess;
            }

            NodeMetadata? metadata = await GetNodeMetadataAsync(
                context.OperationContext!,
                handle,
                BrowseResultMask.All,
                cancellationToken).ConfigureAwait(false);
            return metadata == null
                ? StatusCodes.BadUserAccessDenied
                : NodeManagerRequestValidation.ValidateRolePermissions(
                    Server,
                    context.OperationContext!,
                    metadata,
                    PermissionType.ReadHistory);
        }

        private async ValueTask<ServiceResult> ValidateInitialValueRequestAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            (ServiceResult error, _) = await ReadMonitoredValueAsync(
                context, handle, monitoredItem, cancellationToken).ConfigureAwait(false);
            return error;
        }

        private static ServiceResult CreateInitialHistoryError(
            Exception exception)
        {
            return exception switch
            {
                ServiceResultException serviceException =>
                    new ServiceResult(serviceException),
                TimeoutException =>
                    new ServiceResult(StatusCodes.BadTimeout, exception),
                _ => new ServiceResult(
                    StatusCodes.BadCommunicationError,
                    exception)
            };
        }

        private static InitialValueReadResult QueueInitialHistoryFailure(
            ISampledDataChangeMonitoredItem monitoredItem,
            DateTimeUtc serverTimestamp,
            ServiceResult error,
            bool failCreation = false)
        {
            // an error has no SourceTimestamp: with one, an aggregate monitored item would take
            // it for a raw value with a Bad StatusCode and pass it to its calculator.
            DataValue value = DataValue.FromStatusCode(error.StatusCode, serverTimestamp);
            QueueInitialValue(
                monitoredItem,
                value,
                error,
                ignoreFilters: true);
            return new InitialValueReadResult(error, failCreation);
        }

        private static void QueueInitialValue(
            ISampledDataChangeMonitoredItem monitoredItem,
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters,
            OperationContext? context = null)
        {
            if (MonitoredItemFastPath.TryGetNative(monitoredItem, out DataChangeMonitoredItem? concreteItem) && context != null)
            {
                concreteItem.QueueValueIfCurrent(context, value, error, ignoreFilters, initialValue: true);
                return;
            }
            monitoredItem.QueueInitialValue(value, error, ignoreFilters);
        }

        /// <summary>
        /// Called after creating a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        protected virtual void OnMonitoredItemCreated(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            ArrayOf<NodeManagerObserver> observers = Definition.Observers;
            for (int ii = 0; ii < observers.Count; ii++)
            {
                try
                {
                    observers[ii].OnMonitoredItemCreated(context, handle, monitoredItem);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    m_logger.ObserverFailed(exception, observers[ii].GetType().Name);
                }
            }
        }

        /// <summary>
        /// Validates Role permissions for the specified NodeId
        /// </summary>
        /// <remarks>
        /// A NodeId that no node manager resolves, or whose node has no metadata, imposes no
        /// restriction and the result is Good. This check also gates event delivery
        /// (ReceiveEvents on the EventType and the SourceNode, Part 3 §8.55), where the
        /// SourceNode can lie outside the address space; refusing such events would drop them
        /// for every client. Service requests are checked by the master node manager first,
        /// which refuses unknown nodes for client requests.
        /// </remarks>
        public virtual ValueTask<ServiceResult> ValidateRolePermissionsAsync(
            OperationContext operationContext,
            NodeId nodeId,
            PermissionType requestedPermission,
            CancellationToken cancellationToken = default)
        {
            return ValidateRolePermissionsCoreAsync(
                operationContext, nodeId, requestedPermission, describeDenial: true, cancellationToken);
        }

        /// <summary>
        /// Same as <see cref="ValidateRolePermissionsAsync"/>. Without <paramref name="describeDenial"/>
        /// a denial may carry the status code only.
        /// </summary>
        private ValueTask<ServiceResult> ValidateRolePermissionsCoreAsync(
            OperationContext operationContext,
            NodeId nodeId,
            PermissionType requestedPermission,
            bool describeDenial,
            CancellationToken cancellationToken)
        {
            return ValidateTargetPermissionsAsync(
                Server,
                operationContext,
                nodeId,
                requestedPermission,
                describeDenial,
                validateAccessRestrictions: false,
                requireNode: false,
                cancellationToken);
        }

        /// <summary>
        /// Checks the role permissions, and with <paramref name="validateAccessRestrictions"/> the
        /// AccessRestrictions, of a node of any node manager. A Browse hides the reference targets
        /// this check denies, so every node manager applies it to the references it returns.
        /// </summary>
        /// <remarks>
        /// An unknown node passes unless <paramref name="requireNode"/> is set: a Browse returns
        /// references whose target is gone, and an event may name a source that is no node.
        /// </remarks>
        internal static async ValueTask<ServiceResult> ValidateTargetPermissionsAsync(
            IServerInternal server,
            OperationContext operationContext,
            NodeId nodeId,
            PermissionType requestedPermission,
            bool describeDenial,
            bool validateAccessRestrictions,
            bool requireNode,
            CancellationToken cancellationToken)
        {
            if (requestedPermission == PermissionType.None)
            {
                // no permission is required hence the validation passes.
                return StatusCodes.Good;
            }

            (NodeHandle? nodeHandle, IAsyncNodeManager? nodeManager, NodeState? node) = await server.NodeManager
                .ResolveNodeAsync(operationContext, nodeId, cancellationToken).ConfigureAwait(false);

            if (node != null)
            {
                var owner = (AsyncCustomNodeManager)nodeManager!;
                return await owner.ValidateNodePermissionsAsync(
                    operationContext,
                    owner.GetOperationSystemContext(operationContext),
                    nodeId,
                    node,
                    requestedPermission,
                    null,
                    permissionsOnly: true,
                    logger: null,
                    validateAccessRestrictions,
                    validateRolePermissions: true,
                    cancellationToken,
                    describeDenial).ConfigureAwait(false);
            }

            if (nodeHandle == null || nodeManager == null)
            {
                // ignore unknown nodes.
                return requireNode ? StatusCodes.BadNodeIdUnknown : StatusCodes.Good;
            }

            // Browse validates every reference target: read only the permission
            // attributes instead of the full node metadata.
            if (nodeManager is AsyncCustomNodeManager customNodeManager)
            {
                (bool handled, ServiceResult? verdict) = await customNodeManager.TryValidatePermissionsAsync(
                    operationContext,
                    nodeHandle,
                    requestedPermission,
                    null,
                    permissionsOnly: true,
                    logger: null,
                    validateAccessRestrictions,
                    cancellationToken).ConfigureAwait(false);
                if (handled)
                {
                    return verdict!;
                }
            }

            NodeMetadata? nodeMetadata = await nodeManager.GetNodeMetadataAsync(
                operationContext,
                nodeHandle,
                BrowseResultMask.All,
                cancellationToken).ConfigureAwait(false);
            if (nodeMetadata == null && requireNode)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            ServiceResult result = NodeManagerRequestValidation.ValidateRolePermissions(
                server,
                operationContext,
                nodeMetadata,
                requestedPermission);
            return validateAccessRestrictions && nodeMetadata != null && ServiceResult.IsGood(result)
                ? NodeManagerRequestValidation.ValidateAccessRestrictions(
                    operationContext, nodeMetadata, requestedPermission)
                : result;
        }

        /// <summary>
        /// Validates if the specified event monitored item has enough permissions to receive the specified event
        /// </summary>
        public async ValueTask<ServiceResult> ValidateEventRolePermissionsAsync(
            IEventMonitoredItem monitoredItem,
            IFilterTarget filterTarget,
            CancellationToken cancellationToken = default)
        {
            NodeId eventTypeId = default;
            NodeId sourceNodeId = default;
            var baseEventState = filterTarget as BaseEventState;

            if (baseEventState == null && filterTarget is InstanceStateSnapshot snapshot)
            {
                // try to get the event instance from snapshot object
                baseEventState = snapshot.Handle as BaseEventState;
            }

            if (baseEventState != null)
            {
                eventTypeId = baseEventState.EventType?.Value ?? default;
                sourceNodeId = baseEventState.SourceNode?.Value ?? default;
            }

            using var operationContext = new OperationContext(monitoredItem);

            return await ValidateEventReceivePermissionsAsync(
                operationContext,
                eventTypeId,
                sourceNodeId,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Validates <see cref="PermissionType.ReceiveEvents"/> on both the
        /// event type node and the source node of an event. Spec reference
        /// Part 3 §8.55 (PermissionType bit 11): "A Client only receives an
        /// Event if this bit is set on the Node identified by the
        /// EventTypeId field and on the Node identified by the SourceNode
        /// field." Exposed so callers that have already extracted the two
        /// NodeIds (for example a per-monitored-item cache) can avoid the
        /// extra event-state inspection that
        /// <see cref="ValidateEventRolePermissionsAsync"/> performs.
        /// </summary>
        public async ValueTask<ServiceResult> ValidateEventReceivePermissionsAsync(
            OperationContext operationContext,
            NodeId eventTypeId,
            NodeId sourceNodeId,
            CancellationToken cancellationToken = default)
        {
            // validate the event type id permissions as specified
            ServiceResult result = await ValidateRolePermissionsAsync(
                operationContext,
                eventTypeId,
                PermissionType.ReceiveEvents,
                cancellationToken).ConfigureAwait(false);

            if (ServiceResult.IsBad(result))
            {
                return result;
            }

            // validate the source node id permissions as specified
            return await ValidateRolePermissionsAsync(
                operationContext,
                sourceNodeId,
                PermissionType.ReceiveEvents,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Represents the result of validating a monitoring filter, including the filter to use, the applicable range,
        /// and the result of the filter evaluation.
        /// </summary>
        /// <remarks>This class encapsulates the necessary information to determine which monitoring
        /// filter is applicable and the outcome of its evaluation within a specified range.</remarks>
        public class ValidateMonitoringFilterResult
        {
            /// <summary>
            /// The Status of the Validation.
            /// </summary>
            public StatusCode StatusCode { get; set; }

            /// <summary>
            /// The filter to use
            /// </summary>
            public MonitoringFilter FilterToUse { get; set; } = null!;

            /// <summary>
            /// The range to use
            /// </summary>
            public Range Range { get; set; } = null!;

            /// <summary>
            /// The filter result
            /// </summary>
            public MonitoringFilterResult FilterResult { get; set; } = null!;
        }

        /// <summary>
        /// Validates the monitoring filter specified by the client.
        /// </summary>
        protected virtual async ValueTask<ValidateMonitoringFilterResult> ValidateMonitoringFilterAsync(
            ServerSystemContext context,
            NodeHandle handle,
            uint attributeId,
            double samplingInterval,
            uint queueSize,
            ExtensionObject filter,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MonitoringFilterValidator> validators = Definition.FilterValidators;
            for (int ii = 0; !filter.IsNull && ii < validators.Count; ii++)
            {
                StatusCode refused = await validators[ii](
                    context, handle, attributeId, filter, cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(refused))
                {
                    return new ValidateMonitoringFilterResult { StatusCode = refused };
                }
            }

            ValidateMonitoringFilterResult result = MonitoredItemFilterValidation.Validate(
                Server, context, handle.Node, attributeId, filter);
            if (StatusCode.IsGood(result.StatusCode) && result.FilterToUse is ServerAggregateFilter aggregate)
            {
                StatusCode status = await ReviseAggregateFilterAsync(
                    context,
                    handle,
                    samplingInterval,
                    queueSize,
                    aggregate,
                    cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(status))
                {
                    return new ValidateMonitoringFilterResult { StatusCode = status };
                }
                result.FilterResult = MonitoredItemFilterValidation.CreateAggregateResult(aggregate);
            }
            return result;
        }

        /// <summary>
        /// Returns the sampling interval a data item with the revised sampling interval gets
        /// once a sampling group rounds it to a supported rate.
        /// </summary>
        private double GetGroupSamplingInterval(NodeState? node, uint attributeId, double samplingInterval)
        {
            return m_monitoredItemManager switch
            {
                ValueMonitoringManager monitoring =>
                    monitoring.GetGroupSamplingInterval(node, attributeId, samplingInterval),
                SamplingGroupMonitoredItemManager samplingGroups =>
                    samplingGroups.GetGroupSamplingInterval(samplingInterval),
                _ => samplingInterval
            };
        }

        /// <summary>
        /// Returns the sampling interval an existing item gets for the revised sampling
        /// interval: rounded to a sampling group rate when the shared sampler polls it.
        /// </summary>
        private double GetGroupSamplingInterval(IMonitoredItem item, double samplingInterval)
        {
            return m_monitoredItemManager switch
            {
                ValueMonitoringManager monitoring when monitoring.IsSampledItem(item) &&
                    monitoring.Sampler is { } sampler =>
                    sampler.GetGroupSamplingInterval(samplingInterval),
                SamplingGroupMonitoredItemManager samplingGroups =>
                    samplingGroups.GetGroupSamplingInterval(samplingInterval),
                _ => samplingInterval
            };
        }

        /// <summary>
        /// Revises an aggregate filter (may require knowledge of the variable being used).
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle.</param>
        /// <param name="samplingInterval">The sampling interval for the monitored item.</param>
        /// <param name="queueSize">The queue size for the monitored item.</param>
        /// <param name="filterToUse">The filter to revise.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Good if the </returns>
        protected virtual async ValueTask<StatusCode> ReviseAggregateFilterAsync(
            ServerSystemContext context,
            NodeHandle handle,
            double samplingInterval,
            uint queueSize,
            ServerAggregateFilter filterToUse,
            CancellationToken cancellationToken = default)
        {
            IHistorianProvider? provider = ResolveHistorianProvider(handle.Node);
            filterToUse.HistorianProvider = null;
            filterToUse.HistorianCapabilities = null;
            filterToUse.HistorianKeySelector =
                TimestampStructuredDataKeySelector.Instance;
            if (provider == null)
            {
                MonitoredItemFilterValidation.ReviseDefaultAggregate(
                    Server, samplingInterval, queueSize, filterToUse);
                return StatusCodes.Good;
            }

            HistorianNodeCapabilities capabilities;
            try
            {
                capabilities = await provider
                    .GetCapabilitiesAsync(handle.NodeId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                return exception.StatusCode;
            }
            catch (TimeoutException)
            {
                return StatusCodes.BadTimeout;
            }
            catch (IOException)
            {
                return StatusCodes.BadCommunicationError;
            }
            filterToUse.HistorianProvider = provider;
            filterToUse.HistorianCapabilities = capabilities;
            if (provider is IHistorianStructuredDataProvider structuredProvider)
            {
                try
                {
                    filterToUse.HistorianKeySelector = await structuredProvider
                        .GetKeySelectorAsync(
                            handle.NodeId,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException exception)
                {
                    return exception.StatusCode;
                }
                catch (TimeoutException)
                {
                    return StatusCodes.BadTimeout;
                }
                catch (IOException)
                {
                    return StatusCodes.BadCommunicationError;
                }
            }
            double providerInterval =
                GetHistorianAggregateInterval(capabilities);
            filterToUse.Stepped = capabilities.Stepped;
            if (filterToUse.AggregateConfiguration.UseServerCapabilitiesDefaults)
            {
                filterToUse.AggregateConfiguration =
                    CloneAggregateConfiguration(
                        capabilities.DefaultAggregateConfiguration);
            }

            filterToUse.ReviseProcessingInterval(
                samplingInterval,
                Server.AggregateManager.MinimumProcessingInterval,
                providerInterval);

            DateTimeUtc utcNow = ((Server as ITimeProviderProvider)?.TimeProvider ??
                TimeProvider.System).GetUtcNow().UtcDateTime;
            filterToUse.ReviseStartTime(utcNow, queueSize);

            return StatusCodes.Good;
        }

        private static double GetHistorianAggregateInterval(
            HistorianNodeCapabilities capabilities)
        {
            if (capabilities.MinTimeInterval > 0 &&
                capabilities.MinTimeInterval.IsFinite())
            {
                return capabilities.MinTimeInterval;
            }
            if (capabilities.MaxTimeInterval > 0 &&
                capabilities.MaxTimeInterval.IsFinite())
            {
                return capabilities.MaxTimeInterval;
            }
            return 0;
        }

        private static AggregateConfiguration CloneAggregateConfiguration(
            AggregateConfiguration source)
        {
            return new AggregateConfiguration
            {
                PercentDataBad = source.PercentDataBad,
                PercentDataGood = source.PercentDataGood,
                TreatUncertainAsBad = source.TreatUncertainAsBad,
                UseSlopedExtrapolation = source.UseSlopedExtrapolation,
                UseServerCapabilitiesDefaults = false
            };
        }

        /// <summary>
        /// Modifies the parameters for a set of monitored items.
        /// </summary>
        public virtual async ValueTask ModifyMonitoredItemsAsync(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            ReadOnlyMemory<MonitoredItemModifyOperation> operations,
            CancellationToken cancellationToken = default)
        {
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            var modifiedItems = new List<IMonitoredItem>();

            try
            {
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    MonitoredItemModifyOperation operation = operations.Span[ii];
                    IMonitoredItem monitoredItem = operation.MonitoredItem;

                    // check handle.
                    NodeHandle? handle = IsHandleInNamespace(monitoredItem.ManagerHandle);
                    if (handle == null)
                    {
                        continue;
                    }

                    (ServiceResult error, MonitoringFilterResult? filterResult) = await ModifyMonitoredItemAsync(
                        systemContext,
                        context.DiagnosticsMask,
                        timestampsToReturn,
                        monitoredItem,
                        operation.Request,
                        handle,
                        cancellationToken).ConfigureAwait(false);
                    operation.SetError(error);
                    operation.SetFilterResult(filterResult);

                    if (ServiceResult.IsGood(error))
                    {
                        modifiedItems.Add(monitoredItem);
                    }
                }
            }
            finally
            {
                using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
                {
                    m_monitoredItemManager.ApplyChanges();
                }
            }

            // tell the value sources which values are monitored now.
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);

            // do any post processing.
            await OnModifyMonitoredItemsCompleteAsync(systemContext, modifiedItems, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Called when a batch of monitored items has been modified.
        /// </summary>
        protected virtual ValueTask OnModifyMonitoredItemsCompleteAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            // defined by the sub-class
            return new ValueTask();
        }

        /// <summary>
        /// Modifies the parameters for a monitored item.
        /// </summary>
        protected virtual async ValueTask<(ServiceResult error, MonitoringFilterResult? filterResult)> ModifyMonitoredItemAsync(
            ServerSystemContext context,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            IMonitoredItem monitoredItem,
            MonitoredItemModifyRequest itemToModify,
            NodeHandle handle,
            CancellationToken cancellationToken = default)
        {
            // check for valid monitored item.
            ISampledDataChangeMonitoredItem? datachangeItem = monitoredItem.DataChangeItem;

            // validate parameters.
            MonitoringParameters parameters = itemToModify.RequestedParameters;

            // a negative sampling interval selects the publishing interval of the
            // subscription (Part 4 7.21), not the previous sampling interval.
            double defaultSamplingInterval = datachangeItem!.SamplingInterval;
            if (monitoredItem.SubscriptionCallback is ISubscription subscription)
            {
                defaultSamplingInterval = subscription.PublishingInterval;
            }

            // check if the variable needs to be sampled.
            double samplingInterval = SubscriptionManager.CalculateRevisedSamplingInterval(
                itemToModify.RequestedParameters.SamplingInterval,
                defaultSamplingInterval,
                handle.Node,
                datachangeItem.AttributeId,
                MinSupportedSamplingInterval);

            // put an upper limit on queue size.
            uint revisedQueueSize = SubscriptionManager.CalculateRevisedQueueSize(
                monitoredItem.IsDurable,
                itemToModify.RequestedParameters.QueueSize,
                MaxQueueSize,
                MaxDurableQueueSize);

            // validate the monitoring filter against the sampling interval the item gets,
            // so the revised processing interval is at least twice it (Part 4 7.22.4).
            ValidateMonitoringFilterResult validateMonitoringFilterResult = await ValidateMonitoringFilterAsync(
                context,
                handle,
                datachangeItem.AttributeId,
                GetGroupSamplingInterval(monitoredItem, samplingInterval),
                revisedQueueSize,
                parameters.Filter,
                cancellationToken).ConfigureAwait(false);

            if (ServiceResult.IsBad(validateMonitoringFilterResult.StatusCode))
            {
                return (validateMonitoringFilterResult.StatusCode, validateMonitoringFilterResult.FilterResult);
            }

            var aggregateFilter =
                validateMonitoringFilterResult.FilterToUse as
                    ServerAggregateFilter;
            MonitoredItemFastPath.TryGetNative(datachangeItem, out DataChangeMonitoredItem? concreteItem);
            AggregationFilterHandler.Modification? preparation = null;
            bool prevalidationRegistered = false;
            bool initialValueCompleted = false;

            try
            {
                if (aggregateFilter is { PrimeInitialValue: true } &&
                    concreteItem != null)
                {
                    preparation = concreteItem.PrepareAggregateModification(
                        aggregateFilter);
                    if (preparation == null ||
                        !preparation.RequiresInitialValue)
                    {
                        aggregateFilter.PrimeInitialValue = false;
                    }
                }

                if (aggregateFilter is { PrimeInitialValue: true })
                {
                    ServiceResult initialValueValidation =
                        await ValidateInitialValueRequestAsync(
                            context,
                            handle,
                            datachangeItem,
                            cancellationToken).ConfigureAwait(false);
                    if (IsFatalInitialReadError(initialValueValidation))
                    {
                        if (preparation != null)
                        {
                            concreteItem!.CancelPreparedAggregateModification(
                                preparation);
                        }
                        return (
                            initialValueValidation,
                            validateMonitoringFilterResult.FilterResult);
                    }
                    m_prevalidatedInitialValueRequests.Add(
                        aggregateFilter,
                        aggregateFilter);
                    prevalidationRegistered = true;
                }

                // modify the monitored item parameters.
                ServiceResult? error;
                using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
                {
                    error = MonitoredItems.TryGetValue(datachangeItem.Id, out IMonitoredItem? current) &&
                        ReferenceEquals(current, datachangeItem) &&
                        ReferenceEquals(datachangeItem.ManagerHandle, handle)
                        ? m_monitoredItemManager.ModifyMonitoredItem(
                            context,
                            diagnosticsMasks,
                            timestampsToReturn,
                            validateMonitoringFilterResult.FilterToUse,
                            validateMonitoringFilterResult.Range,
                            samplingInterval,
                            revisedQueueSize,
                            datachangeItem,
                            itemToModify)
                        : new ServiceResult(StatusCodes.BadMonitoredItemIdInvalid);
                }

                if (ServiceResult.IsBad(error))
                {
                    if (prevalidationRegistered)
                    {
                        m_prevalidatedInitialValueRequests.Remove(
                            aggregateFilter!);
                    }
                    if (preparation != null)
                    {
                        if (preparation.IsCommitted)
                        {
                            _ = CompleteInitialValuePriming(datachangeItem);
                        }
                        else
                        {
                            concreteItem!.CancelPreparedAggregateModification(
                                preparation);
                        }
                    }
                    return (
                        error!,
                        validateMonitoringFilterResult.FilterResult);
                }

                if (aggregateFilter is { PrimeInitialValue: true })
                {
                    // The modification is committed; priming failures are reported through the item.
                    try
                    {
                        _ = await ReadInitialValueAsync(
                                context,
                                handle,
                                datachangeItem,
                                aggregateFilter,
                                cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        m_prevalidatedInitialValueRequests.Remove(
                            aggregateFilter);
                        prevalidationRegistered = false;
                        initialValueCompleted = true;
                        _ = CompleteInitialValuePriming(datachangeItem);
                    }
                    error = ServiceResult.Good;
                }

                // report change after buffered live values have been released.
                await OnMonitoredItemModifiedAsync(
                    context,
                    handle,
                    datachangeItem,
                    cancellationToken).ConfigureAwait(false);

                return (
                    error!,
                    validateMonitoringFilterResult.FilterResult);
            }
            catch
            {
                if (prevalidationRegistered)
                {
                    m_prevalidatedInitialValueRequests.Remove(
                        aggregateFilter!);
                }
                if (preparation != null)
                {
                    if (preparation.IsCommitted)
                    {
                        if (!initialValueCompleted)
                        {
                            _ = CompleteInitialValuePriming(datachangeItem);
                        }
                    }
                    else
                    {
                        concreteItem!.CancelPreparedAggregateModification(
                            preparation);
                    }
                }
                throw;
            }
        }

        private ServiceResult CompleteInitialValuePriming(
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            ServiceResult completion = monitoredItem.CompleteInitialValue();
            if (ServiceResult.IsBad(completion))
            {
                DateTimeUtc utcNow =
                    ((Server as ITimeProviderProvider)?.TimeProvider ??
                        TimeProvider.System).GetUtcNow().UtcDateTime;
                QueueInitialHistoryFailure(
                    monitoredItem,
                    utcNow,
                    completion);
            }
            return completion;
        }

        /// <summary>
        /// Called after modifying a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected virtual ValueTask OnMonitoredItemModifiedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken = default)
        {
            return NotifyObserversAsync(
                (context, handle, monitoredItem),
                static (observer, item, ct) => observer.OnMonitoredItemModifiedAsync(
                    item.context, item.handle, item.monitoredItem, ct),
                cancellationToken);
        }

        /// <summary>
        /// Deletes a set of monitored items.
        /// </summary>
        public virtual async ValueTask DeleteMonitoredItemsAsync(
            OperationContext context,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            var deletedItems = new List<IMonitoredItem>();

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
            {
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    MonitoredItemOperation operation = operations.Span[ii];
                    IMonitoredItem monitoredItem = operation.MonitoredItem;

                    // check handle.
                    NodeHandle? handle = IsHandleInNamespace(monitoredItem.ManagerHandle);
                    if (handle == null)
                    {
                        continue;
                    }

                    // only pushed items hold a component-cache reference; items of the
                    // shared sampler never took one (see create).
                    bool holdsComponentCacheReference = HoldsComponentCacheReference(monitoredItem);
                    ServiceResult error = await DeleteMonitoredItemAsync(systemContext,
                                                                         monitoredItem,
                                                                         handle,
                                                                         cancellationToken).ConfigureAwait(false);
                    operation.SetError(error);

                    // save the modified item.
                    if (ServiceResult.IsGood(error))
                    {
                        deletedItems.Add(monitoredItem);

                        if (holdsComponentCacheReference)
                        {
                            RemoveNodeFromComponentCache(systemContext, handle);
                        }
                    }
                }
                m_monitoredItemManager.ApplyChanges();
            }

            // tell the value sources which values are monitored now.
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);

            // do any post processing.
            await OnDeleteMonitoredItemsCompleteAsync(systemContext, deletedItems, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Called when a batch of monitored items has been modified.
        /// </summary>
        protected virtual ValueTask OnDeleteMonitoredItemsCompleteAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            // defined by the sub-class
            return new ValueTask();
        }

        /// <summary>
        /// Deletes a monitored item.
        /// </summary>
        protected virtual async ValueTask<ServiceResult> DeleteMonitoredItemAsync(
            ServerSystemContext context,
            IMonitoredItem monitoredItem,
            NodeHandle handle,
            CancellationToken cancellationToken = default)
        {
            ISampledDataChangeMonitoredItem? sampledDataChangeMonitoredItem = monitoredItem.DataChangeItem;

            StatusCode statusCode = m_monitoredItemManager.DeleteMonitoredItem(
                context,
                sampledDataChangeMonitoredItem!,
                handle);

            // report change.
            await OnMonitoredItemDeletedAsync(context, handle, sampledDataChangeMonitoredItem!, cancellationToken).ConfigureAwait(false);

            return statusCode;
        }

        /// <summary>
        /// Called after deleting a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected virtual ValueTask OnMonitoredItemDeletedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken = default)
        {
            return NotifyObserversAsync(
                (context, handle, monitoredItem),
                static (observer, item, ct) => observer.OnMonitoredItemDeletedAsync(
                    item.context, item.handle, item.monitoredItem, ct),
                cancellationToken);
        }

        /// <summary>
        /// Transfers a set of monitored items.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="sendInitialValues">Whether the subscription should send initial values after transfer.</param>
        /// <param name="operations">The monitored items this node manager owns.</param>
        /// <param name="transferOptions">Options that describe the transfer execution.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public virtual async ValueTask TransferMonitoredItemsAsync(
            OperationContext context,
            bool sendInitialValues,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            MonitoredItemTransferOptions transferOptions,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            var transferredItems = new List<IMonitoredItem>();
            bool deferInitialValues = transferOptions.DeferInitialValues;

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            using (await AcquireSemaphoreAsync(m_monitoredItemSemaphore, cancellationToken).ConfigureAwait(false))
            {
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    MonitoredItemOperation operation = operations.Span[ii];
                    IMonitoredItem monitoredItem = operation.MonitoredItem;

                    // check handle.
                    if (IsHandleInNamespace(monitoredItem.ManagerHandle) == null)
                    {
                        continue;
                    }

                    transferredItems.Add(monitoredItem);
                    if (sendInitialValues &&
                        !deferInitialValues)
                    {
                        monitoredItem.SetupResendDataTrigger();
                    }
                    operation.SetError(ServiceResult.Good);
                }
            }

            // tell the value sources which values are monitored now.
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);

            // do any post processing.
            await OnMonitoredItemsTransferredAsync(systemContext, transferredItems, cancellationToken).ConfigureAwait(false);

            if (transferredItems.Count == 0 || Definition.Observers.Count == 0)
            {
                return;
            }
            var transferred = transferredItems.ToArrayOf();
            // a sub-class can keep its items elsewhere; they do not count as deleted.
            HashSet<IMonitoredItem> kept = [.. transferredItems.Where(item => !IsMonitored(item))];
            NodeId destination = context.SessionId;
            if (transferOptions.Committed is { } committed)
            {
                // the items still belong to the old session, and the transfer can fail.
                committed.Enqueue(NotifyTransferredAsync);
            }
            else
            {
                await NotifyTransferredAsync(cancellationToken).ConfigureAwait(false);
            }

            async ValueTask NotifyTransferredAsync(CancellationToken ct)
            {
                try
                {
                    using NodeManagerOperation notification = BeginNodeManagerOperation();
                    await NotifyObserversAsync(
                        (systemContext, transferred),
                        (observer, items, token) =>
                        {
                            // another request, or an observer that was told before, can have deleted
                            // them or moved them on.
                            ArrayOf<IMonitoredItem> current = items.transferred.Filter(IsCurrent);
                            return current.Count == 0
                                ? default
                                : observer.OnMonitoredItemsTransferredAsync(items.systemContext, current, token);
                        },
                        ct).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // the manager is gone, and its items with it.
                }
            }

            bool IsCurrent(IMonitoredItem item)
            {
                if (kept.Contains(item)
                    ? MonitoredItemBinding.TryGet(item, out IMonitoredItemGenerationBinding? binding) &&
                        (binding.IsRemoved || binding.IsDisposed)
                    : !IsMonitored(item))
                {
                    return false;
                }
                // a caller that does not tell when it commits still has the items in the old session.
                return transferOptions.Committed == null ||
                    transferOptions.KeepsSession ||
                    (item.Session?.Id ?? NodeId.Null) == destination;
            }

            bool IsMonitored(IMonitoredItem item)
            {
                return m_monitoredItemManager.MonitoredItems.TryGetValue(item.Id, out IMonitoredItem? current) &&
                    ReferenceEquals(current, item);
            }
        }

        /// <summary>
        /// Called after transfer of MonitoredItems.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="monitoredItems">The transferred monitored items.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected virtual ValueTask OnMonitoredItemsTransferredAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            // defined by the sub-class
            return new ValueTask();
        }

        /// <summary>
        /// Changes the monitoring mode for a set of monitored items.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="monitoringMode">The monitoring mode.</param>
        /// <param name="operations">The monitored items this node manager owns.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public virtual async ValueTask SetMonitoringModeAsync(
            OperationContext context,
            MonitoringMode monitoringMode,
            ReadOnlyMemory<MonitoredItemOperation> operations,
            CancellationToken cancellationToken = default)
        {
            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = GetOperationSystemContext(context);
            var changedItems = new List<IMonitoredItem>();
            bool owned = false;

            for (int ii = 0; ii < operations.Length; ii++)
            {
                MonitoredItemOperation operation = operations.Span[ii];
                IMonitoredItem monitoredItem = operation.MonitoredItem;

                // check handle.
                NodeHandle? handle = IsHandleInNamespace(monitoredItem.ManagerHandle);
                if (handle == null)
                {
                    continue;
                }

                owned = true;
                ServiceResult error = await SetMonitoringModeAsync(
                    systemContext,
                    monitoredItem,
                    monitoringMode,
                    handle,
                    cancellationToken).ConfigureAwait(false);
                operation.SetError(error);
                if (ServiceResult.IsGood(error))
                {
                    changedItems.Add(monitoredItem);
                }
            }

            if (!owned)
            {
                return;
            }

            using (await AcquireMonitoredItemCommitAsync().ConfigureAwait(false))
            {
                m_monitoredItemManager.ApplyChanges();
            }

            // tell the value sources which values are monitored now.
            await NotifyValueMonitorsAsync(cancellationToken).ConfigureAwait(false);

            // do any post processing.
            await OnSetMonitoringModeCompleteAsync(systemContext, changedItems, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Called when a batch of monitored items has their monitoring mode changed.
        /// </summary>
        protected virtual ValueTask OnSetMonitoringModeCompleteAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            // defined by the sub-class
            return new ValueTask();
        }

        /// <summary>
        /// Changes the monitoring mode for an item.
        /// </summary>
        protected virtual async ValueTask<ServiceResult> SetMonitoringModeAsync(
            ServerSystemContext context,
            IMonitoredItem monitoredItem,
            MonitoringMode monitoringMode,
            NodeHandle handle,
            CancellationToken cancellationToken = default)
        {
            if (monitoredItem.DataChangeItem is not { } sampledDataChangeMonitoredItem ||
                !MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? current) ||
                !ReferenceEquals(current, monitoredItem) ||
                !ReferenceEquals(monitoredItem.ManagerHandle, handle))
            {
                return StatusCodes.BadMonitoredItemIdInvalid;
            }

            (ServiceResult result, MonitoringMode? previousMode) = await m_monitoredItemManager
                .SetMonitoringModeAsync(
                    context,
                    sampledDataChangeMonitoredItem!,
                    monitoringMode,
                    handle,
                    cancellationToken).ConfigureAwait(false);

            // report change.
            if (ServiceResult.IsGood(result) && previousMode != monitoringMode)
            {
                await OnMonitoringModeChangedAsync(
                    context,
                    handle,
                    sampledDataChangeMonitoredItem!,
                    (MonitoringMode)previousMode!,
                    monitoringMode,
                    cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        /// <summary>
        /// Called after changing the MonitoringMode for a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="previousMode">The previous monitoring mode.</param>
        /// <param name="monitoringMode">The current monitoring mode.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected virtual ValueTask OnMonitoringModeChangedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode,
            CancellationToken cancellationToken = default)
        {
            return NotifyObserversAsync(
                (context, handle, monitoredItem, previousMode, monitoringMode),
                static (observer, item, ct) => observer.OnMonitoringModeChangedAsync(
                    item.context, item.handle, item.monitoredItem, item.previousMode, item.monitoringMode, ct),
                cancellationToken);
        }

        /// <summary>
        /// Called when a session is closed, awaiting registered session-resource cleanup.
        /// </summary>
        /// <remarks>
        /// Overrides must await this base implementation, including when subscriptions are retained.
        /// </remarks>
        public virtual ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            ArrayOf<NodeManagerObserver> observers = Definition.Observers;
            if (observers.Count == 0)
            {
                return InvokeSessionClosingHandlersAsync(sessionId, cancellationToken);
            }
            return NotifySessionClosingAsync(observers, context, sessionId, deleteSubscriptions, cancellationToken);
        }

        private async ValueTask NotifySessionClosingAsync(
            ArrayOf<NodeManagerObserver> observers,
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken)
        {
            // each of them releases resources of the session, so one that fails does not stop the others.
            List<Exception>? errors = null;
            try
            {
                await InvokeSessionClosingHandlersAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (AggregateException exception)
            {
                errors = [.. exception.InnerExceptions];
            }
            for (int ii = 0; ii < observers.Count; ii++)
            {
                try
                {
                    await observers[ii]
                        .OnSessionClosingAsync(context, sessionId, deleteSubscriptions, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    (errors ??= []).Add(exception);
                }
            }
            if (errors != null)
            {
                throw new AggregateException("Session-resource cleanup failed.", errors);
            }
        }

        /// <summary>
        /// Calls the observers of the definition in registration order. What they are told about has
        /// happened already, so one that fails stops neither the others nor the request.
        /// </summary>
        /// <typeparam name="TEvent">What happened; passed on, so the callback needs no closure.</typeparam>
        private ValueTask NotifyObserversAsync<TEvent>(
            TEvent reported,
            Func<NodeManagerObserver, TEvent, CancellationToken, ValueTask> notify,
            CancellationToken cancellationToken)
        {
            ArrayOf<NodeManagerObserver> observers = Definition.Observers;
            return observers.Count == 0
                ? default
                : NotifyAllAsync(m_logger, observers, reported, notify, cancellationToken);

            static async ValueTask NotifyAllAsync(
                ILogger logger,
                ArrayOf<NodeManagerObserver> observers,
                TEvent reported,
                Func<NodeManagerObserver, TEvent, CancellationToken, ValueTask> notify,
                CancellationToken cancellationToken)
            {
                for (int ii = 0; ii < observers.Count; ii++)
                {
                    try
                    {
                        await notify(observers[ii], reported, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        logger.ObserverFailed(exception, observers[ii].GetType().Name);
                    }
                }
            }
        }

        /// <summary>
        /// Called when a session is activated and the user identity has changed.
        /// Invalidates cached role permissions for all monitored items belonging to the session
        /// so that permissions are re-evaluated on the next data change notification.
        /// </summary>
        public virtual ValueTask SessionActivatedAsync(
            OperationContext context,
            NodeId sessionId,
            CancellationToken cancellationToken = default)
        {
            foreach (MonitoredNode2 monitoredNode in MonitoredNodes.Values)
            {
                monitoredNode.InvalidatePermissionCacheForSession(sessionId);
            }

            return default;
        }

        /// <summary>
        /// Returns true if a node is in a view.
        /// </summary>
        /// <remarks>
        /// Delegates to <see cref="IsNodeInView(ServerSystemContext, NodeId, NodeState)"/>,
        /// which sub-classes override to implement view membership.
        /// </remarks>
        public virtual ValueTask<bool> IsNodeInViewAsync(
            OperationContext context,
            NodeId viewId,
            NodeHandle nodeHandle,
            CancellationToken cancellationToken = default)
        {
            if (nodeHandle is not { } handle)
            {
                return new ValueTask<bool>(false);
            }

            if (handle.Node != null)
            {
                return new ValueTask<bool>(
                    IsNodeInView(GetOperationSystemContext(context), viewId, handle.Node));
            }

            return new ValueTask<bool>(false);
        }

        /// <summary>
        /// Returns the metadata containing the AccessRestrictions, RolePermissions and UserRolePermissions for the node.
        /// Returns null if the node does not exist.
        /// </summary>
        /// <remarks>
        /// This method validates any placeholder handle.
        /// </remarks>
        public async ValueTask<NodeMetadata?> GetPermissionMetadataAsync(
            OperationContext context,
            NodeHandle targetHandle,
            BrowseResultMask resultMask,
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            CancellationToken cancellationToken = default)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);

            // check for valid handle.
            NodeHandle? handle = IsHandleInNamespace(targetHandle);

            if (handle == null)
            {
                return null;
            }

            // validate node.
            NodeState? target = await ValidateNodeAsync(systemContext, handle, null!, cancellationToken).ConfigureAwait(false);

            if (target == null)
            {
                return null;
            }

            NamespaceDefaultPermissions? permissionDefaults = RequiresDynamicPermissionReads(target)
                ? await NamespaceDefaultPermissionReader.ReadAsync(
                    Server, systemContext, target.NodeId.NamespaceIndex, cancellationToken).ConfigureAwait(false)
                : null;

            // construct the meta-data object.
            var metadata = new NodeMetadata(handle, target.NodeId)
            {
                IsPartOfTypeHierarchy = target.IsPartOfTypeHierarchy
            };
            PermissionReadSnapshot? unconfirmed = null;
            Variant[]? values = null;

            // Treat the case of calls originating from the optimized services that use the cache (Read, Browse and Call services)
            if (uniqueNodesServiceAttributesCache != null)
            {
                NodeId key = handle.NodeId;
                if (!uniqueNodesServiceAttributesCache.TryGetValue(key, out values) ||
                    values.Length != 3 || RequiresDynamicPermissionReads(target))
                {
                    values = ReadAndCacheValidationAttributes(
                        uniqueNodesServiceAttributesCache,
                        systemContext,
                        target,
                        key,
                        permissionDefaults,
                        out unconfirmed);
                }
            } // All other calls that do not use the cache
            else if (permissionsOnly || RequiresDynamicPermissionReads(target))
            {
                values = new Variant[3];
                unconfirmed = ReadValidationAttributes(systemContext, target, ref values, permissionDefaults);
            }

            if (unconfirmed != null)
            {
                (permissionDefaults, values) = await ReadPermissionsAgainAsync(
                    unconfirmed, target, values!, RentValidationAttributeIds(), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (values != null)
            {
                SetAccessAndRolePermissions(values, metadata);
            }

            await SetDefaultPermissionsAsync(
                systemContext, target, metadata, permissionDefaults, cancellationToken).ConfigureAwait(false);

            return metadata;
        }

        /// <summary>
        /// Set the metadata default permission values for DefaultAccessRestrictions, DefaultRolePermissions and DefaultUserRolePermissions
        /// </summary>
        private async ValueTask SetDefaultPermissionsAsync(
            ServerSystemContext systemContext,
            NodeState target,
            NodeMetadata metadata,
            NamespaceDefaultPermissions? permissionDefaults = null,
            CancellationToken cancellationToken = default)
        {
            NamespaceDefaultPermissions defaults = permissionDefaults ??
                await NamespaceDefaultPermissionReader.ReadAsync(
                    Server, systemContext, target.NodeId.NamespaceIndex, cancellationToken).ConfigureAwait(false);
            if (!StatusCode.IsGood(defaults.Status))
            {
                throw new ServiceResultException(defaults.Status);
            }
            metadata.DefaultAccessRestrictions = target.AccessRestrictions.HasValue
                ? AccessRestrictionType.None : defaults.DefaultAccessRestrictions;
            metadata.DefaultRolePermissions = defaults.DefaultRolePermissions;
            metadata.DefaultUserRolePermissions = defaults.DefaultUserRolePermissions;
        }

        /// <summary>
        /// Registers a request-time grant without modifying the node's explicit permissions.
        /// </summary>
        internal static void RegisterSecurityAdminCallPermissions(AsyncCustomNodeManager owner, NodeState node)
        {
            lock (s_securityAdminGrantLock)
            {
                if (owner.m_disposed)
                {
                    throw new ObjectDisposedException(nameof(AsyncCustomNodeManager));
                }
                if (s_securityAdminCallPermissions.TryGetValue(node, out SecurityAdminCallPermissionGrant? existing))
                {
                    if (existing.Owner.TryGetTarget(out AsyncCustomNodeManager? currentOwner) &&
                        ReferenceEquals(currentOwner, owner) &&
                        node.OnReadRolePermissions == existing.ReadRolePermissions)
                    {
                        return;
                    }
                    existing.Retire(node);
                    s_securityAdminCallPermissions.Remove(node);
                }

                var grant = new SecurityAdminCallPermissionGrant(owner, node.OnReadRolePermissions);
                Interlocked.Increment(ref s_securityAdminGrantVersion);
                s_securityAdminCallPermissions.Add(node, grant);
                node.OnReadRolePermissions = grant.ReadRolePermissions;
                owner.m_securityAdminGrantedNodes.Add(new WeakReference<NodeState>(node));
            }
        }

        /// <summary>
        /// Removes this manager's grants without removing a newer binding's permissions.
        /// </summary>
        internal void RevokeSecurityAdminCallPermissions()
        {
            lock (s_securityAdminGrantLock)
            {
                foreach (WeakReference<NodeState> reference in m_securityAdminGrantedNodes)
                {
                    if (reference.TryGetTarget(out NodeState? node) &&
                        s_securityAdminCallPermissions.TryGetValue(node, out SecurityAdminCallPermissionGrant? grant) &&
                        grant.Owner.TryGetTarget(out AsyncCustomNodeManager? owner) && ReferenceEquals(owner, this))
                    {
                        grant.Retire(node);
                    }
                }
                m_securityAdminGrantedNodes.Clear();
            }
        }

        /// <summary>
        /// Returns whether a node needs fresh permission reads, including after a configuration grant is
        /// retired while another RolePermissions callback stays installed.
        /// </summary>
        /// <remarks>
        /// This runs several times per read and per permission check of every node, so a node without a
        /// RolePermissions callback (the common case) must not pay the grant table lookup: a grant always
        /// installs a callback, and a node without one behaves exactly as before any grant.
        /// </remarks>
        internal static bool RequiresDynamicPermissionReads(NodeState node)
        {
            NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? handler = node.OnReadRolePermissions;
            if (handler is null)
            {
                return false;
            }
            return handler.Target is SecurityAdminCallPermissionGrant ||
                s_securityAdminCallPermissions.TryGetValue(node, out _);
        }

        /// <summary>
        /// Gets the count of grant installs and retirements, which permission caches capture before a read.
        /// </summary>
        internal static long SecurityAdminGrantVersion => Volatile.Read(ref s_securityAdminGrantVersion);

        /// <summary>
        /// Returns whether permission values read since <paramref name="grantVersion"/> may be cached.
        /// </summary>
        /// <remarks>
        /// A grant retired while the values were read leaves the node static afterwards, so the node alone
        /// cannot tell that the values still include the grant. The read is cacheable only when the node
        /// was static before and after it and no grant was installed or retired in between.
        /// </remarks>
        internal static bool CanCachePermissionReads(NodeState node, bool dynamicBefore, long grantVersion)
        {
            return !dynamicBefore &&
                !RequiresDynamicPermissionReads(node) &&
                SecurityAdminGrantVersion == grantVersion;
        }

        /// <summary>
        /// Resolves inherited permissions before an asynchronous attribute read without blocking its callback.
        /// </summary>
        internal static ValueTask<(ServiceResult Result, DataValue Value)>
            ReadConfigurationPermissionAttributeAsync(
            IServerInternal server,
            NodeState node,
            ServerSystemContext context,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            DataValue value,
            CancellationToken cancellationToken)
        {
            // the common case returns the node's own read without a second async state machine.
            if (attributeId != Attributes.RolePermissions || !RequiresDynamicPermissionReads(node))
            {
                return node.ReadAttributeAsync(
                    context, attributeId, indexRange, dataEncoding, value, cancellationToken);
            }
            return ReadDynamicPermissionAttributeAsync(
                server, node, context, attributeId, indexRange, dataEncoding, value, cancellationToken);
        }

        /// <summary>
        /// Reads RolePermissions of a node with a configuration grant against one namespace defaults snapshot.
        /// </summary>
        private static async ValueTask<(ServiceResult Result, DataValue Value)>
            ReadDynamicPermissionAttributeAsync(
            IServerInternal server,
            NodeState node,
            ServerSystemContext context,
            uint attributeId,
            NumericRange indexRange,
            QualifiedName dataEncoding,
            DataValue value,
            CancellationToken cancellationToken)
        {
            NamespaceDefaultPermissions defaults = await NamespaceDefaultPermissionReader.ReadAsync(
                server, context, node.NodeId.NamespaceIndex, cancellationToken).ConfigureAwait(false);

            PermissionReadSnapshot? previous = s_permissionReadSnapshot.Value;
            var snapshot = new PermissionReadSnapshot(context, defaults);
            s_securityAdminCallPermissions.TryGetValue(node, out SecurityAdminCallPermissionGrant? grant);
            bool activeGrant = grant?.IsCurrent(node) == true;
            s_permissionReadSnapshot.Value = snapshot;
            try
            {
                (ServiceResult result, DataValue readValue) = await node.ReadAttributeAsync(
                    context, attributeId, indexRange, dataEncoding, value, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsGood(result) && snapshot.UsedDefaults &&
                    defaults.Generation != NamespaceDefaultPermissionReader.Generation)
                {
                    NamespaceDefaultPermissions current = await NamespaceDefaultPermissionReader.ReadAsync(
                        server, context, defaults.NamespaceIndex, cancellationToken).ConfigureAwait(false);
                    StatusCode status = GetPermissionSnapshotStatus(snapshot.Defaults, current);
                    if (!StatusCode.IsGood(status))
                    {
                        return (new ServiceResult(status),
                            readValue.WithWrappedValue(Variant.Null).WithStatus(status));
                    }
                }
                if (ServiceResult.IsGood(result) && activeGrant && !grant!.IsCurrent(node))
                {
                    return (new ServiceResult(StatusCodes.BadInvalidState),
                        readValue.WithWrappedValue(Variant.Null).WithStatus(StatusCodes.BadInvalidState));
                }
                return (result, readValue);
            }
            finally
            {
                snapshot.Dispose();
                s_permissionReadSnapshot.Value = previous;
            }
        }

        /// <summary>
        /// Reads registered nodes' permission attributes without discarding callback failures.
        /// </summary>
        /// <returns>
        /// <c>null</c> when the values can be used, otherwise the snapshot of defaults that were retired
        /// during the read: the caller must await <see cref="ReadPermissionsAgainAsync"/> before it uses
        /// the values. The current defaults may need an asynchronous lookup, which this method cannot do.
        /// </returns>
        private static PermissionReadSnapshot? ReadPermissionAwareAttributes(
            NodeState target,
            ServerSystemContext context,
            ref Variant[] values,
            uint[] attributeIds,
            NamespaceDefaultPermissions? defaults = null)
        {
            if (!RequiresDynamicPermissionReads(target))
            {
                target.ReadAttributes(context, ref values, attributeIds);
                return null;
            }

            PermissionReadSnapshot? previous = s_permissionReadSnapshot.Value;
            PermissionReadSnapshot? snapshot = defaults.HasValue
                ? new PermissionReadSnapshot(context, defaults.Value) : null;
            s_securityAdminCallPermissions.TryGetValue(target, out SecurityAdminCallPermissionGrant? grant);
            bool activeGrant = grant?.IsCurrent(target) == true;
            s_permissionReadSnapshot.Value = snapshot;
            try
            {
                ReadRegisteredPermissionAttributes(target, context, ref values, attributeIds);
                // a callback of the read can end the grant, or install one the read did not start with.
                s_securityAdminCallPermissions.TryGetValue(target, out SecurityAdminCallPermissionGrant? installed);
                if (!ReferenceEquals(installed, grant) || (activeGrant && !grant!.IsCurrent(target)))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                if (snapshot != null &&
                    snapshot.Defaults.Generation != NamespaceDefaultPermissionReader.Generation)
                {
                    snapshot.Grant = activeGrant ? grant : null;
                    return snapshot;
                }
                return null;
            }
            finally
            {
                snapshot?.Dispose();
                s_permissionReadSnapshot.Value = previous;
            }
        }

        /// <summary>
        /// Repeats a permission read whose namespace defaults were retired meanwhile, for example by
        /// another namespace or another server of the process, with defaults that are awaited again.
        /// </summary>
        /// <remarks>
        /// The values of the first read are discarded: the node, its grant and the roles of the caller can
        /// change while the defaults are awaited. Nothing is awaited between the last read of the node and
        /// the return, and the returned defaults are the detached copy that read used, so the caller must
        /// decide with both without awaiting. The read fails when the defaults of the namespace changed or
        /// cannot be read, when the grant of the previous read ended, or when the defaults are retired
        /// during every attempt.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        private static async ValueTask<(NamespaceDefaultPermissions Defaults, Variant[] Values)>
            ReadPermissionsAgainAsync(
            PermissionReadSnapshot snapshot,
            NodeState target,
            Variant[] values,
            uint[] attributeIds,
            CancellationToken cancellationToken)
        {
            ServerSystemContext context = snapshot.Context;
            for (int attempt = 0; attempt < kMaxPermissionReadAttempts; attempt++)
            {
                NamespaceDefaultPermissions current = await NamespaceDefaultPermissionReader.ReadAsync(
                    context.Server, context, snapshot.Defaults.NamespaceIndex, cancellationToken)
                    .ConfigureAwait(false);
                StatusCode status = GetPermissionSnapshotStatus(snapshot.Defaults, current);
                if (!StatusCode.IsGood(status))
                {
                    throw new ServiceResultException(status);
                }
                if (snapshot.Grant?.IsCurrent(target) == false)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }

                // equal to the current defaults, and detached from entries that can change in place.
                NamespaceDefaultPermissions defaults = snapshot.Defaults.WithGeneration(current.Generation);
                PermissionReadSnapshot? retired = ReadPermissionAwareAttributes(
                    target, context, ref values, attributeIds, defaults);
                if (retired != null)
                {
                    snapshot = retired;
                }
                else if (defaults.Generation == NamespaceDefaultPermissionReader.Generation)
                {
                    return (defaults, values);
                }
            }
            throw new ServiceResultException(StatusCodes.BadInvalidState);
        }

        /// <summary>
        /// How often a permission read is repeated while the namespace defaults are retired.
        /// </summary>
        private const int kMaxPermissionReadAttempts = 64;

        /// <summary>
        /// Revalidates only this namespace's policy after request-cache invalidation.
        /// </summary>
        private static StatusCode GetPermissionSnapshotStatus(
            NamespaceDefaultPermissions snapshot,
            NamespaceDefaultPermissions current)
        {
            if (!StatusCode.IsGood(current.Status))
            {
                return current.Status;
            }
            return snapshot.NamespaceIndex == current.NamespaceIndex &&
                snapshot.DefaultAccessRestrictions == current.DefaultAccessRestrictions &&
                PermissionListsEqual(snapshot.DefaultRolePermissions, current.DefaultRolePermissions) &&
                PermissionListsEqual(snapshot.DefaultUserRolePermissions, current.DefaultUserRolePermissions)
                ? StatusCodes.Good : StatusCodes.BadInvalidState;
        }

        /// <summary>
        /// Compares decoded policy entries; null and empty lists both inherit under existing authorization semantics.
        /// </summary>
        private static bool PermissionListsEqual(
            ArrayOf<RolePermissionType> left,
            ArrayOf<RolePermissionType> right)
        {
            if (left.Count != right.Count)
            {
                return false;
            }
            for (int index = 0; index < left.Count; index++)
            {
                if (left[index].RoleId != right[index].RoleId ||
                    left[index].Permissions != right[index].Permissions)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Reads registered attributes and distinguishes unsupported attributes from failed permission callbacks.
        /// </summary>
        private static void ReadRegisteredPermissionAttributes(
            NodeState target,
            ServerSystemContext context,
            ref Variant[] values,
            uint[] attributeIds)
        {
            DateTimeUtc sourceTimestamp = DateTimeUtc.MinValue;
            for (int index = 0; index < attributeIds.Length; index++)
            {
                uint attributeId = attributeIds[index];
                values[index] = Variant.Null;
                ServiceResult result;
                try
                {
                    result = target.ReadAttribute(context, attributeId, ref values[index], ref sourceTimestamp);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (ServiceResultException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    throw new ServiceResultException(StatusCodes.BadInternalError, exception);
                }
                bool absentAttribute = attributeId switch
                {
                    Attributes.RolePermissions => target.RolePermissions.IsNull && target.OnReadRolePermissions == null,
                    Attributes.UserRolePermissions =>
                        target.UserRolePermissions.IsNull && target.OnReadUserRolePermissions == null,
                    Attributes.AccessRestrictions =>
                        !target.AccessRestrictions.HasValue && target.OnReadAccessRestrictions == null,
                    _ => false
                };
                if ((attributeId is Attributes.RolePermissions or Attributes.UserRolePermissions or
                    Attributes.AccessRestrictions) && !ServiceResult.IsGood(result) &&
                    (result.StatusCode != StatusCodes.BadAttributeIdInvalid || !absentAttribute))
                {
                    throw new ServiceResultException(result);
                }
                if (ServiceResult.IsGood(result) && !values[index].IsNull)
                {
                    if ((attributeId is Attributes.RolePermissions or Attributes.UserRolePermissions) &&
                        !values[index].TryGetStructure(out ArrayOf<RolePermissionType> _))
                    {
                        throw new ServiceResultException(StatusCodes.BadTypeMismatch);
                    }
                    if (attributeId == Attributes.AccessRestrictions)
                    {
                        StatusCode status = NamespaceDefaultPermissionReader.DecodeAccessRestrictions(
                            values[index], out AccessRestrictionType restrictions);
                        if (!StatusCode.IsGood(status))
                        {
                            throw new ServiceResultException(status);
                        }
                        values[index] = (ushort)restrictions;
                    }
                }
            }
        }

        /// <summary>
        /// Adds SecurityAdmin Browse and Call only when the effective permission list restricts access.
        /// </summary>
        private static ArrayOf<RolePermissionType> AddSecurityAdminCallPermissions(
            ArrayOf<RolePermissionType> permissions)
        {
            if (permissions.IsEmpty)
            {
                return permissions;
            }

            const uint addedPermissions = (uint)PermissionMetadata.SecurityAdminGrant;
            NodeId roleId = ObjectIds.WellKnownRole_SecurityAdmin;
            bool foundSecurityAdmin = false;
            for (int index = 0; index < permissions.Count; index++)
            {
                if (permissions[index].RoleId == roleId)
                {
                    foundSecurityAdmin = true;
                    break;
                }
            }

            var updated = new RolePermissionType[permissions.Count + (foundSecurityAdmin ? 0 : 1)];
            for (int index = 0; index < permissions.Count; index++)
            {
                RolePermissionType permission = permissions[index];
                updated[index] = new RolePermissionType
                {
                    RoleId = permission.RoleId,
                    Permissions = permission.Permissions | (permission.RoleId == roleId ? addedPermissions : 0)
                };
            }
            if (!foundSecurityAdmin)
            {
                updated[permissions.Count] = new RolePermissionType
                {
                    RoleId = roleId,
                    Permissions = addedPermissions
                };
            }
            return ArrayOf.Wrapped(updated);
        }

        /// <summary>
        /// Marks a node whose configuration operations require SecurityAdmin access.
        /// </summary>
        private sealed class SecurityAdminCallPermissionGrant
        {
            /// <summary>
            /// Captures the binding owner and the callback that the grant must preserve.
            /// </summary>
            public SecurityAdminCallPermissionGrant(
                AsyncCustomNodeManager owner,
                NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? original)
            {
                Owner = new WeakReference<AsyncCustomNodeManager>(owner);
                m_original = original;
                ReadRolePermissions = Read;
            }

            /// <summary>
            /// Gets the manager whose lifetime controls this grant.
            /// </summary>
            public WeakReference<AsyncCustomNodeManager> Owner { get; }

            /// <summary>
            /// Gets the installed callback used for both advertised and enforced permissions.
            /// </summary>
            public NodeAttributeEventHandler<ArrayOf<RolePermissionType>> ReadRolePermissions { get; }

            /// <summary>
            /// Gets whether the grant extends the result of another callback.
            /// </summary>
            public bool HasOriginalCallback => m_original != null;

            /// <summary>
            /// Returns whether this grant is still installed and owned by a live binding.
            /// </summary>
            public bool IsCurrent(NodeState node)
            {
                return Volatile.Read(ref m_active) != 0 &&
                    Owner.TryGetTarget(out AsyncCustomNodeManager? owner) && !owner.m_disposed &&
                    s_securityAdminCallPermissions.TryGetValue(node, out SecurityAdminCallPermissionGrant? current) &&
                    ReferenceEquals(current, this) && node.OnReadRolePermissions == ReadRolePermissions;
            }

            /// <summary>
            /// Restores the original callback unless another component replaced it.
            /// </summary>
            public void Retire(NodeState node)
            {
                Interlocked.Exchange(ref m_active, 0);
                // before the callback is restored: a permission read that saw the grant must not be cached.
                Interlocked.Increment(ref s_securityAdminGrantVersion);
                if (node.OnReadRolePermissions == ReadRolePermissions)
                {
                    node.OnReadRolePermissions = m_original;
                }
            }

            /// <summary>
            /// Reports the effective live permissions, including the binding's SecurityAdmin grant.
            /// </summary>
            private ServiceResult Read(
                ISystemContext context,
                NodeState node,
                ref ArrayOf<RolePermissionType> value)
            {
                bool wasActive = Volatile.Read(ref m_active) != 0;
                ServiceResult result = m_original?.Invoke(context, node, ref value) ?? ServiceResult.Good;
                if (!ServiceResult.IsGood(result))
                {
                    return result;
                }
                if (!wasActive)
                {
                    return result;
                }
                if (Volatile.Read(ref m_active) == 0 ||
                    !Owner.TryGetTarget(out AsyncCustomNodeManager? owner) || owner.m_disposed ||
                    !s_securityAdminCallPermissions.TryGetValue(node, out SecurityAdminCallPermissionGrant? current) ||
                    !ReferenceEquals(current, this) || node.OnReadRolePermissions != ReadRolePermissions)
                {
                    return StatusCodes.BadInvalidState;
                }
                if (value.IsEmpty)
                {
                    if (context is not ServerSystemContext serverContext)
                    {
                        return StatusCodes.BadInternalError;
                    }
                    PermissionReadSnapshot? snapshot = s_permissionReadSnapshot.Value;
                    bool useSnapshot = snapshot?.IsActive == true &&
                        ReferenceEquals(snapshot.Context, context) &&
                        snapshot.Defaults.NamespaceIndex == node.NodeId.NamespaceIndex;
                    if (useSnapshot)
                    {
                        snapshot!.UsedDefaults = true;
                    }
                    NamespaceDefaultPermissions defaults = useSnapshot
                        ? snapshot!.Defaults
                        : NamespaceDefaultPermissionReader.Read(
                            owner.Server, serverContext, node.NodeId.NamespaceIndex);
                    if (!StatusCode.IsGood(defaults.Status))
                    {
                        return defaults.Status;
                    }
                    value = defaults.DefaultRolePermissions.IsEmpty
                        ? ArrayOf<RolePermissionType>.Empty : defaults.DefaultRolePermissions;
                }
                value = AddSecurityAdminCallPermissions(value);
                if (Volatile.Read(ref m_active) == 0 || owner.m_disposed ||
                    !s_securityAdminCallPermissions.TryGetValue(node, out current) ||
                    !ReferenceEquals(current, this) || node.OnReadRolePermissions != ReadRolePermissions)
                {
                    value = default;
                    return StatusCodes.BadInvalidState;
                }
                return result;
            }

            /// <summary>
            /// The callback supplied before this binding installed its grant.
            /// </summary>
            private readonly NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? m_original;

            /// <summary>
            /// Whether this binding still admits permission reads.
            /// </summary>
            private int m_active = 1;
        }

        /// <summary>
        /// Shares one resolved default snapshot with synchronous callbacks during an attribute read.
        /// </summary>
        private sealed class PermissionReadSnapshot : IDisposable
        {
            /// <summary>
            /// Retains resolved defaults for the current caller's attribute read.
            /// </summary>
            public PermissionReadSnapshot(ServerSystemContext context, NamespaceDefaultPermissions defaults)
            {
                Context = context;
                Defaults = new NamespaceDefaultPermissions(
                    defaults.NamespaceIndex,
                    defaults.DefaultAccessRestrictions,
                    CopyPermissionList(defaults.DefaultRolePermissions),
                    CopyPermissionList(defaults.DefaultUserRolePermissions),
                    defaults.Generation,
                    defaults.Status,
                    defaults.HasDefaultAccessRestrictions,
                    defaults.HasDefaultRolePermissions,
                    defaults.HasDefaultUserRolePermissions);
            }

            /// <summary>
            /// Gets the caller for which the defaults were resolved.
            /// </summary>
            public ServerSystemContext Context { get; }

            /// <summary>
            /// Gets the resolved namespace defaults.
            /// </summary>
            public NamespaceDefaultPermissions Defaults { get; }

            /// <summary>
            /// Gets or sets whether the RolePermissions callback inherited this snapshot's defaults.
            /// </summary>
            public bool UsedDefaults { get; set; }

            /// <summary>
            /// Gets or sets the grant that must still be installed when the defaults are confirmed.
            /// </summary>
            public SecurityAdminCallPermissionGrant? Grant { get; set; }

            /// <summary>
            /// Gets whether the owning read has not completed.
            /// </summary>
            public bool IsActive => Volatile.Read(ref m_active) != 0;

            /// <summary>
            /// Prevents a callback's captured execution context from reusing this snapshot after the read.
            /// </summary>
            public void Dispose()
            {
                Interlocked.Exchange(ref m_active, 0);
            }

            /// <summary>
            /// Detaches mutable role entries so an in-place policy change cannot modify the comparison snapshot.
            /// </summary>
            private static ArrayOf<RolePermissionType> CopyPermissionList(ArrayOf<RolePermissionType> permissions)
            {
                if (permissions.IsEmpty)
                {
                    return permissions;
                }
                var copy = new RolePermissionType[permissions.Count];
                for (int index = 0; index < copy.Length; index++)
                {
                    copy[index] = new RolePermissionType
                    {
                        RoleId = permissions[index].RoleId,
                        Permissions = permissions[index].Permissions
                    };
                }
                return ArrayOf.Wrapped(copy);
            }

            /// <summary>
            /// Whether the owning attribute read is active.
            /// </summary>
            private int m_active = 1;
        }

        /// <summary>
        /// Validates the role permissions and access restrictions of a node for the requested
        /// permission, reading the same attributes as <see cref="GetPermissionMetadataAsync"/>
        /// without materializing a <see cref="NodeMetadata"/>.
        /// </summary>
        /// <returns>
        /// <c>Handled</c> is <c>false</c> when the handle does not resolve to a node of this
        /// node manager; the caller then takes the <see cref="NodeMetadata"/> path, which has
        /// the fallbacks for that case.
        /// </returns>
        internal ValueTask<(bool Handled, ServiceResult? Result)> TryValidatePermissionsAsync(
            OperationContext context,
            NodeHandle targetHandle,
            PermissionType requestedPermission,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            ILogger? logger,
            bool validateAccessRestrictions,
            CancellationToken cancellationToken = default)
        {
            return TryValidatePermissionsCoreAsync(
                context, targetHandle, requestedPermission, uniqueNodesServiceAttributesCache, permissionsOnly,
                logger, validateAccessRestrictions, validateRolePermissions: true, cancellationToken);
        }

        /// <summary>
        /// Validates the role permissions and access restrictions of a node that
        /// <see cref="FindNodeWithDefaultLookup"/> returned, like
        /// <see cref="TryValidatePermissionsAsync(OperationContext, NodeHandle, PermissionType, Dictionary{NodeId, Variant[]}?, bool, ILogger?, bool, CancellationToken)"/>
        /// with the handle the lookup would have returned for it. A
        /// <see cref="ServiceResultException"/> becomes the result, as in the dispatcher's
        /// validation of a handle.
        /// </summary>
        internal async ValueTask<ServiceResult> ValidatePermissionsAsync(
            OperationContext context,
            NodeId nodeId,
            NodeState target,
            PermissionType requestedPermission,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            ILogger? logger,
            CancellationToken cancellationToken = default)
        {
            try
            {
                return await ValidateNodePermissionsAsync(
                        context, GetOperationSystemContext(context), nodeId, target, requestedPermission,
                        uniqueNodesServiceAttributesCache, permissionsOnly, logger, validateAccessRestrictions: true,
                        validateRolePermissions: true, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException exception)
            {
                return new ServiceResult(exception);
            }
        }

        /// <summary>
        /// Validates permissions, optionally against a retained source rather than current address-space routing.
        /// </summary>
        private async ValueTask<(bool Handled, ServiceResult? Result)> TryValidatePermissionsCoreAsync(
            OperationContext context,
            NodeHandle targetHandle,
            PermissionType requestedPermission,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            ILogger? logger,
            bool validateAccessRestrictions,
            bool validateRolePermissions,
            CancellationToken cancellationToken,
            bool exactSource = false)
        {
            ServerSystemContext systemContext = GetOperationSystemContext(context);

            NodeHandle? handle = IsHandleInNamespace(targetHandle);
            if (handle == null)
            {
                return (false, null);
            }

            NodeState? target = exactSource
                ? handle.Node
                : await ValidateNodeAsync(systemContext, handle, null!, cancellationToken).ConfigureAwait(false);
            if (target == null)
            {
                return (false, null);
            }

            return (true, await ValidateNodePermissionsAsync(
                    context, systemContext, handle.NodeId, target, requestedPermission,
                    uniqueNodesServiceAttributesCache, permissionsOnly, logger, validateAccessRestrictions,
                    validateRolePermissions, cancellationToken)
                .ConfigureAwait(false));
        }

        /// <summary>
        /// Validates the permissions of a resolved node; <paramref name="key"/> is the node id
        /// of the request, which keys the attribute cache.
        /// </summary>
        private async ValueTask<ServiceResult> ValidateNodePermissionsAsync(
            OperationContext context,
            ServerSystemContext systemContext,
            NodeId key,
            NodeState target,
            PermissionType requestedPermission,
            Dictionary<NodeId, Variant[]>? uniqueNodesServiceAttributesCache,
            bool permissionsOnly,
            ILogger? logger,
            bool validateAccessRestrictions,
            bool validateRolePermissions,
            CancellationToken cancellationToken,
            bool describeDenial = true)
        {
            NamespaceDefaultPermissions? permissionDefaults = RequiresDynamicPermissionReads(target)
                ? await NamespaceDefaultPermissionReader.ReadAsync(
                    Server, systemContext, target.NodeId.NamespaceIndex, cancellationToken).ConfigureAwait(false)
                : null;
            if (permissionDefaults.HasValue && !StatusCode.IsGood(permissionDefaults.Value.Status))
            {
                return new ServiceResult(permissionDefaults.Value.Status);
            }

            PermissionReadSnapshot? unconfirmed = null;
            Variant[]? values = null;
            if (uniqueNodesServiceAttributesCache != null)
            {
                if (!uniqueNodesServiceAttributesCache.TryGetValue(key, out values) ||
                    values.Length != 3 || RequiresDynamicPermissionReads(target))
                {
                    values = ReadAndCacheValidationAttributes(
                        uniqueNodesServiceAttributesCache,
                        systemContext,
                        target,
                        key,
                        permissionDefaults,
                        out unconfirmed);
                }
            }
            AccessRestrictionType accessRestrictions = AccessRestrictionType.None;
            ArrayOf<RolePermissionType> rolePermissions = default;
            ArrayOf<RolePermissionType> userRolePermissions = default;
            bool grantsSecurityAdmin = false;
            Variant[]? scratch = null;
            NamespaceDefaultPermissions? resolvedDefaults = permissionDefaults;
            if (uniqueNodesServiceAttributesCache == null &&
                (permissionsOnly || RequiresDynamicPermissionReads(target)))
            {
                // the permissions taken from the node are its live entries. They are only used when
                // nothing can await or call the application until the verdict: a permission callback, a
                // lookup of the defaults or an identity of the application could change them meanwhile.
                NamespaceDefaultPermissions remembered = permissionDefaults ?? default;
                if (CanTakePermissionsWithoutRead(target, permissionDefaults.HasValue) &&
                    NodeManagerRequestValidation.HasStoredRoles(context.UserIdentity) &&
                    (permissionDefaults.HasValue ||
                        NamespaceDefaultPermissionReader.TryGetRemembered(
                            Server, systemContext, target.NodeId.NamespaceIndex, out remembered)) &&
                    TryGetPermissionsWithoutRead(
                        target,
                        remembered,
                        permissionDefaults.HasValue,
                        out accessRestrictions,
                        out rolePermissions,
                        out userRolePermissions,
                        out grantsSecurityAdmin))
                {
                    resolvedDefaults = remembered;
                }
                else
                {
                    // nothing keeps the values beyond this method: read them into the array of
                    // the thread. The read copies the entries; the defaults and the roles of the user
                    // are read after it.
                    values = scratch = t_validationValues ?? new Variant[3];
                    t_validationValues = null;
                    unconfirmed = ReadValidationAttributes(systemContext, target, ref values, permissionDefaults);
                }
            }

            if (unconfirmed != null)
            {
                // the array of the thread is not used beyond an await.
                scratch = null;
                (NamespaceDefaultPermissions currentDefaults, values) = await ReadPermissionsAgainAsync(
                    unconfirmed, target, values!, RentValidationAttributeIds(), cancellationToken)
                    .ConfigureAwait(false);
                resolvedDefaults = currentDefaults;
            }

            // the same conversions as SetAccessAndRolePermissions; the arrays are only read
            // for the verdict, so they are not copied.
            if (values != null)
            {
                if (values[0].TryGetValue(out ushort restrictions))
                {
                    accessRestrictions = (AccessRestrictionType)restrictions;
                }
                if (values[1].TryGetStructure(out ArrayOf<RolePermissionType> roles))
                {
                    rolePermissions = roles;
                }
                if (values[2].TryGetStructure(out ArrayOf<RolePermissionType> userRoles))
                {
                    userRolePermissions = userRoles;
                }
            }

            if (scratch != null)
            {
                Array.Clear(scratch, 0, scratch.Length);
                t_validationValues = scratch;
            }

            NamespaceDefaultPermissions defaults = resolvedDefaults ??
                await NamespaceDefaultPermissionReader.ReadAsync(
                    Server, systemContext, target.NodeId.NamespaceIndex, cancellationToken).ConfigureAwait(false);
            if (!StatusCode.IsGood(defaults.Status))
            {
                return new ServiceResult(defaults.Status);
            }

            var permissions = new PermissionMetadata(
                target.NodeId,
                target.IsPartOfTypeHierarchy,
                accessRestrictions,
                target.AccessRestrictions.HasValue
                    ? AccessRestrictionType.None : defaults.DefaultAccessRestrictions,
                rolePermissions,
                defaults.DefaultRolePermissions,
                userRolePermissions,
                defaults.DefaultUserRolePermissions,
                grantsSecurityAdmin);

            ServiceResult result = validateRolePermissions
                ? NodeManagerRequestValidation.ValidateRolePermissions(
                    Server, context, permissions, requestedPermission, logger, describeDenial)
                : ServiceResult.Good;
            return validateAccessRestrictions && ServiceResult.IsGood(result)
                ? NodeManagerRequestValidation.ValidateAccessRestrictions(context, permissions, requestedPermission)
                : result;
        }

        /// <summary>
        /// Whether <see cref="TryGetPermissionsWithoutRead"/> can succeed for a node. Any other node is
        /// read first: its callbacks run before the namespace defaults are looked up.
        /// </summary>
        private static bool CanTakePermissionsWithoutRead(NodeState target, bool requiresGrant)
        {
            return target.HasStoredPermissionReads(ignoreRoleCallback: requiresGrant) &&
                (!requiresGrant ||
                    target.OnReadRolePermissions?.Target is
                        SecurityAdminCallPermissionGrant { HasOriginalCallback: false });
        }

        /// <summary>
        /// Gets the permission attributes a check needs from the node, when reading them would return
        /// exactly these values. Reading them copies every role permission more than once.
        /// </summary>
        /// <remarks>
        /// The values are taken from the node for every check, so a check always sees the current
        /// permissions. Returns <c>false</c>, and the caller reads the attributes, whenever the outcome
        /// of the read can differ: other callbacks, middleware, overridden attribute reads, a
        /// configuration grant that is being retired or namespace defaults that changed meanwhile.
        /// </remarks>
        /// <param name="target">The node.</param>
        /// <param name="defaults">The namespace defaults the check uses.</param>
        /// <param name="requiresGrant">Whether the node has a configuration grant
        /// (see <see cref="RequiresDynamicPermissionReads"/>).</param>
        /// <param name="accessRestrictions">The access restrictions of the node.</param>
        /// <param name="rolePermissions">The role permissions of the node.</param>
        /// <param name="userRolePermissions">The user role permissions of the node.</param>
        /// <param name="grantsSecurityAdmin">Whether the role permissions also grant
        /// <see cref="PermissionMetadata.SecurityAdminGrant"/>.</param>
        private static bool TryGetPermissionsWithoutRead(
            NodeState target,
            in NamespaceDefaultPermissions defaults,
            bool requiresGrant,
            out AccessRestrictionType accessRestrictions,
            out ArrayOf<RolePermissionType> rolePermissions,
            out ArrayOf<RolePermissionType> userRolePermissions,
            out bool grantsSecurityAdmin)
        {
            grantsSecurityAdmin = false;
            if (!requiresGrant)
            {
                // the defaults were read before the node: they must not have changed meanwhile.
                if (target.TryGetStoredPermissions(
                        out AccessRestrictionType? restrictions, out rolePermissions, out userRolePermissions) &&
                    defaults.Generation == NamespaceDefaultPermissionReader.Generation)
                {
                    accessRestrictions = restrictions ?? AccessRestrictionType.None;
                    return true;
                }
            }
            else if (target.OnReadRolePermissions?.Target is SecurityAdminCallPermissionGrant { HasOriginalCallback: false } grant &&
                grant.IsCurrent(target) &&
                defaults.NamespaceIndex == target.NodeId.NamespaceIndex &&
                target.TryGetStoredPermissionsIgnoringRoleCallback(
                    out AccessRestrictionType? grantedRestrictions, out rolePermissions, out userRolePermissions) &&
                ((ushort)(grantedRestrictions ?? AccessRestrictionType.None) &
                    ~NamespaceDefaultPermissionReader.kKnownAccessRestrictionBits) == 0)
            {
                // same result as the callback of the grant.
                if (rolePermissions.IsEmpty)
                {
                    rolePermissions = defaults.DefaultRolePermissions;
                }

                // checked last: neither the grant nor the defaults changed while they were used.
                if (defaults.Generation == NamespaceDefaultPermissionReader.Generation &&
                    grant.IsCurrent(target))
                {
                    accessRestrictions = grantedRestrictions ?? AccessRestrictionType.None;
                    grantsSecurityAdmin = true;
                    return true;
                }
            }

            accessRestrictions = AccessRestrictionType.None;
            rolePermissions = default;
            userRolePermissions = default;
            return false;
        }

        /// <summary>
        /// Stores a reference count for entries in the component cache.
        /// </summary>
        private class CacheEntry
        {
            public int RefCount;
            public NodeState? Entry;
        }

        /// <summary>
        /// Looks up a component in cache.
        /// </summary>
        protected NodeState? LookupNodeInComponentCache(ISystemContext context, NodeHandle handle)
        {
            if (m_componentCache == null)
            {
                return null;
            }

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            using (AcquireSemaphore(m_componentCacheSemaphore))
            {
                CacheEntry? entry = null;

                if (!string.IsNullOrEmpty(handle.ComponentPath))
                {
                    if (m_componentCache.TryGetValue(handle.RootId, out entry))
                    {
                        return entry.Entry!.FindChildBySymbolicName(context, handle.ComponentPath);
                    }
                }
                else if (m_componentCache.TryGetValue(handle.NodeId, out entry))
                {
                    return entry.Entry;
                }

                return null;
            }
        }

        /// <summary>
        /// Removes a reference to a component in thecache.
        /// </summary>
        protected void RemoveNodeFromComponentCache(ISystemContext context, NodeHandle handle)
        {
            if (handle == null)
            {
                return;
            }

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            using (AcquireSemaphore(m_componentCacheSemaphore))
            {
                if (m_componentCache != null)
                {
                    NodeId nodeId = handle.NodeId;

                    if (!string.IsNullOrEmpty(handle.ComponentPath))
                    {
                        nodeId = handle.RootId;
                    }

                    if (m_componentCache.TryGetValue(nodeId, out CacheEntry? entry))
                    {
                        entry.RefCount--;

                        if (entry.RefCount == 0)
                        {
                            m_componentCache.Remove(nodeId);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Adds a node to the component cache.
        /// </summary>
        protected NodeState AddNodeToComponentCache(
            ISystemContext context,
            NodeHandle handle,
            NodeState node)
        {
            if (handle == null)
            {
                return node;
            }

            using NodeManagerOperation nodeOperation = JoinNodeManagerOperation();
            using (AcquireSemaphore(m_componentCacheSemaphore))
            {
                m_componentCache ??= [];

                // check if a component is actually specified.
                if (!string.IsNullOrEmpty(handle.ComponentPath))
                {
                    if (m_componentCache.TryGetValue(handle.RootId, out CacheEntry? entry))
                    {
                        entry.RefCount++;

                        if (!string.IsNullOrEmpty(handle.ComponentPath))
                        {
                            return entry.Entry!
                                .FindChildBySymbolicName(context, handle.ComponentPath)!;
                        }

                        return entry.Entry!;
                    }

                    NodeState root = node.GetHierarchyRoot();

                    if (root != null)
                    {
                        entry = new CacheEntry { RefCount = 1, Entry = root };
                        m_componentCache.Add(handle.RootId, entry);
                    }
                }
                // simply add the node to the cache.
                else
                {
                    if (m_componentCache.TryGetValue(handle.NodeId, out CacheEntry? entry))
                    {
                        entry.RefCount++;
                        return entry.Entry!;
                    }

                    entry = new CacheEntry { RefCount = 1, Entry = node };
                    m_componentCache.Add(handle.NodeId, entry);
                }

                return node;
            }
        }

        /// <summary>
        /// Forcibly evicts the component-cache entry for a node id, ignoring
        /// its reference count. Used when a node is deleted at runtime so a
        /// subsequent Browse/Read/Call re-validates against the current
        /// address space instead of resolving the stale, removed node.
        /// </summary>
        /// <param name="nodeId">The node id whose cached view to evict.</param>
        /// <param name="cancellationToken">The token used to cancel the operation.</param>
        private async ValueTask InvalidateComponentCacheAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            if (nodeId.IsNull || m_componentCache == null)
            {
                return;
            }

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            using (await AcquireSemaphoreAsync(m_componentCacheSemaphore, cancellationToken).ConfigureAwait(false))
            {
                m_componentCache.Remove(nodeId);
            }
        }

        /// <summary>
        /// Updates the cached instance for a node id when the address-space
        /// entry has been replaced at runtime, preserving the existing
        /// reference count. No-op when the node is not cached or the cached
        /// instance is already current.
        /// </summary>
        /// <remarks>
        /// Invoked from the synchronous registration and upgrade paths, so it
        /// uses the same synchronous cache synchronization as the other
        /// synchronous component-cache helpers on this type.
        /// </remarks>
        /// <param name="nodeId">The node id whose cached instance to refresh.</param>
        /// <param name="node">The current node state instance.</param>
        private void RefreshComponentCache(NodeId nodeId, NodeState node)
        {
            if (nodeId.IsNull || node == null || m_componentCache == null)
            {
                return;
            }

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            using (AcquireSemaphore(m_componentCacheSemaphore))
            {
                if (m_componentCache.TryGetValue(nodeId, out CacheEntry? entry) &&
                    !ReferenceEquals(entry.Entry, node))
                {
                    entry.Entry = node;
                }
            }
        }

        /// <summary>
        /// Refreshes the cached component view of a parent node after one of
        /// its children was added or removed at runtime, so a Browse issued
        /// after the change reflects the committed child set.
        /// </summary>
        /// <param name="parentId">The parent node id.</param>
        /// <param name="cancellationToken">The token used to cancel the operation.</param>
        private async ValueTask RefreshParentComponentCacheAsync(
            NodeId parentId,
            CancellationToken cancellationToken = default)
        {
            if (parentId.IsNull ||
                m_componentCache == null ||
                !PredefinedNodes.TryGetValue(parentId, out NodeState? parent))
            {
                return;
            }

            using NodeManagerOperation nodeOperation = BeginNodeManagerOperation();
            using (await AcquireSemaphoreAsync(m_componentCacheSemaphore, cancellationToken).ConfigureAwait(false))
            {
                if (m_componentCache.TryGetValue(parentId, out CacheEntry? entry) &&
                    !ReferenceEquals(entry.Entry, parent))
                {
                    entry.Entry = parent;
                }
            }
        }

        /// <summary>
        /// Validates the node of a handle with <see cref="ValidateNodeAsync"/>.
        /// </summary>
        /// <returns>The node, or <c>null</c> and the failure of the validation, if any.</returns>
        private async ValueTask<(NodeState? Node, ServiceResult? Error)> ValidateNodeForOperationAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken)
        {
            TakeLookupCache(handle, cache);
            try
            {
                return (await ValidateNodeAsync(context, handle, cache, cancellationToken).ConfigureAwait(false), null);
            }
            catch (ServiceResultException exception)
            {
                return (null, new ServiceResult(exception));
            }
        }

        /// <summary>
        /// Moves the nodes the handle lookup cached for the handle into the operation cache.
        /// </summary>
        private static void TakeLookupCache(NodeHandle handle, IDictionary<NodeId, NodeState> cache)
        {
            if (handle.LookupCache is not { } lookupCache)
            {
                return;
            }
            handle.LookupCache = null;
            foreach (KeyValuePair<NodeId, NodeState> entry in lookupCache)
            {
                if (!cache.ContainsKey(entry.Key))
                {
                    cache[entry.Key] = entry.Value;
                }
            }
        }

        private IReadOnlyList<string>? m_namespaceUris;
        private ushort[] m_namespaceIndexes;
        private NodeIdDictionary<CacheEntry>? m_componentCache;

        /// <summary>
        /// Retains grants by node identity without keeping removed nodes alive.
        /// </summary>
        private static readonly ConditionalWeakTable<NodeState, SecurityAdminCallPermissionGrant>
            s_securityAdminCallPermissions = new();

        /// <summary>
        /// Counts grant installs and retirements; see <see cref="CanCachePermissionReads"/>.
        /// </summary>
        private static long s_securityAdminGrantVersion;

        /// <summary>
        /// Serializes binding replacement and callback restoration.
        /// </summary>
        private static readonly Lock s_securityAdminGrantLock = new();

        /// <summary>
        /// Supplies the resolved namespace defaults only during the current synchronous attribute read.
        /// </summary>
        // Ambient (keep): crosses the public NodeState.OnReadRolePermissions delegate, which only receives the system
        // context.
        private static readonly AsyncLocal<PermissionReadSnapshot?> s_permissionReadSnapshot = new();

        /// <summary>
        /// Tracks this manager's grants without retaining nodes owned by another manager.
        /// </summary>
        private readonly List<WeakReference<NodeState>> m_securityAdminGrantedNodes = [];

        private readonly SemaphoreSlim m_componentCacheSemaphore = new(1, 1);

        /// <summary>
        /// A logger to use
        /// </summary>
#pragma warning disable IDE1006 // Naming Styles
        protected ILogger m_logger { get; }
#pragma warning restore IDE1006 // Naming Styles

        /// <summary>
        /// A wrapper that serializes access to a resumable browser.
        /// </summary>
        private class BrowserContext : IDisposable
        {
            /// <summary>
            /// Gets the browser retained by the continuation point.
            /// </summary>
            public INodeBrowser Browser { get; }

            /// <summary>
            /// Gets the membership of the requested View, or <c>null</c> when nothing is filtered.
            /// </summary>
            public ViewMembership? ViewMembership { get; }

            /// <summary>
            /// Gets whether the browser also returns references whose type the type tree does not know,
            /// so a <see cref="ReferenceTypeFilter"/> has to check them.
            /// </summary>
            public bool HasProviderTypes { get; }

            /// <summary>
            /// Gets the semaphore that serializes access to this browser's continuation state.
            /// </summary>
            public SemaphoreSlim Semaphore { get; } = new(1, 1);

            /// <summary>
            /// Takes ownership of a browser and its continuation-state synchronization lifetime.
            /// </summary>
            public BrowserContext(INodeBrowser browser, ViewMembership? viewMembership, bool hasProviderTypes)
            {
                Browser = browser;
                ViewMembership = viewMembership;
                HasProviderTypes = hasProviderTypes;
            }

            /// <summary>
            /// Releases the retained browser and its continuation-state semaphore.
            /// </summary>
            public void Dispose()
            {
                Browser.Dispose();
                Semaphore.Dispose();
            }
        }

        /// <summary>
        /// the monitored item manager of the NodeManager
        /// </summary>
        protected IMonitoredItemManager m_monitoredItemManager;
        private readonly ConditionalWeakTable<ServerAggregateFilter, object>
            m_prevalidatedInitialValueRequests =
#if NETFRAMEWORK
                new();
#else
                [];
#endif
        private readonly Lock m_removedExternalReferencesLock = new();
        private readonly List<LocalReference> m_removedExternalReferences = [];
        private volatile bool m_disposed;

        /// <summary>Whether new roots skip existing event subscriptions.</summary>
        private bool m_suppressExistingEventSubscriptions;

        /// <summary>
        /// Protects closing operation admission and teardown-context activation.
        /// </summary>
        private readonly Lock m_operationLifetimeLock = new();

        /// <summary>
        /// Completes once every admitted operation has exited. The disposal sets it when it begins to
        /// wait, see <see cref="DrainOperationsAsync"/>.
        /// </summary>
        private TaskCompletionSource<bool>? m_operationsDrained;

        /// <summary>
        /// Publishes the shared cleanup result awaited by every asynchronous disposal caller.
        /// </summary>
        private readonly TaskCompletionSource<bool> m_disposalCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Identifies execution flowing through the subclass's asynchronous teardown callback.
        /// </summary>
        // Ambient (keep): admits calls a DisposeAsyncCore override makes through the public, context-free manager
        // API.
        private readonly AsyncLocal<object?> m_disposeAsyncCoreContext = new();

        /// <summary>
        /// Limits teardown access to the callback's lifetime, rejecting captured contexts afterward.
        /// </summary>
        private object? m_teardownCallback;

        /// <summary>
        /// Counts admitted operations until their semaphore work and deferred callbacks finish.
        /// </summary>
        private readonly StripedCounter m_operationCount = new();

        /// <summary>
        /// Counts the operations admitted under the lock after disposal started.
        /// </summary>
        private int m_lockedOperationCount;

        /// <summary>
        /// The slot of an operation counted in <see cref="m_lockedOperationCount"/>.
        /// </summary>
        private const int kLockedOperationSlot = -1;

        /// <summary>The admitted operation inherited by nested callbacks.</summary>
        // Ambient (keep): re-entrant calls from overrides and NodeState callbacks join the admitted operation; the
        // API has no token.
        private readonly AsyncLocal<NodeManagerOperationContext?> m_operationContext = new();
        /// <summary>
        /// The per-node locks of Write: operations on the same node are serialized, writes
        /// of different nodes run concurrently. There is no manager-wide write lock.
        /// </summary>
        private readonly NodeOperationLocks m_nodeWriteLocks = new();

        /// <summary>
        /// The synchronaization primitive used to protect access to operations affecting the MonitoredItems owned by the NodeManager.
        /// </summary>
        protected SemaphoreSlim m_monitoredItemSemaphore = new(1, 1);

        /// <summary>
        /// Whether <see cref="CreateMonitoredItemAsync"/> is overridden: 0 not yet known,
        /// 1 not overridden, 2 overridden.
        /// </summary>
        private int m_createMonitoredItemOverride;

        /// <summary>
        /// Set of <see cref="NodeId"/>s that opt into concurrent delivery to independent event
        /// monitored items. A single channel reader still preserves notification order.
        /// </summary>
        internal NodeIdDictionary<bool> MultiConsumerNodeIds { get; } = [];

        /// <summary>
        /// Assigns NodeIds to nodes created at runtime.
        /// </summary>
        private IRebasableNodeIdFactory m_nodeIdFactory;
        private PredefinedNodesAddressSpace? m_localAddressSpace;

        /// <summary>
        /// The references collected by a removal the local address space drives. The list
        /// travels through <see cref="RemovePredefinedNodeAsync"/> to every node of the
        /// subtree and tells it not to announce the removal, which the address space
        /// announces once for the root.
        /// </summary>
        private sealed class UnannouncedRemovalReferences : List<LocalReference>
        {
        }

        /// <summary>
        /// Retains AddNodes identifiers until asynchronous registration and reference publication have finished.
        /// </summary>
        private readonly NodeIdDictionary<byte> m_addNodesReservations = [];

        /// <summary>
        /// Retains the (parent, BrowseName, ReferenceType) keys of in-flight AddNodes operations
        /// so that concurrent adds cannot create two children with the same BrowseName and
        /// relationship; the ReferenceType is null for local parents (see AddNodeCoreAsync).
        /// </summary>
        private readonly ConcurrentDictionary<(NodeId, QualifiedName, NodeId), byte> m_addNodesBrowseNameReservations = new();

        private const byte kHistoryAccessMask = AccessLevels.HistoryRead | AccessLevels.HistoryWrite;
        private const int kMaxInitialHistoryPages = 100_000;

        /// <summary>
        /// How often an item is validated in a row for an adoption when a client modifies it each time.
        /// </summary>
        private const int kMaxAdoptions = 10;

        private const int kMaxInitialHistoryValues = 100_000;

        /// <summary>
        /// One value more than the priming cap, so a page that reaches it still trips the cap.
        /// </summary>
        private const uint kMaxInitialHistoryPageLimit = kMaxInitialHistoryValues + 1;
    }

    /// <summary>
    /// Source-generated diagnostics for asynchronous node management.
    /// </summary>
    internal static partial class AsyncCustomNodeManagerLog
    {
        /// <summary>
        /// Reports a cleanup failure that is retained in the shared asynchronous disposal result.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager, Level = LogLevel.Error,
            Message = "Deferred node-manager resource cleanup failed.")]
        public static partial void NodeManagerDeferredCleanupFailed(this ILogger logger, Exception exception);

        /// <summary>
        /// Reports a rollback of a failed activation that failed itself; the activation's
        /// own error still propagates.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 3, Level = LogLevel.Warning,
            Message = "Rolling back the failed activation of {NodeManager} failed; the activation failed with: {Error}")]
        public static partial void ActivationRollbackFailed(
            this ILogger logger, Exception exception, string nodeManager, string error);

        /// <summary>
        /// Reports a rollback of a failed add that failed itself; the add's own error
        /// still propagates.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 4, Level = LogLevel.Error,
            Message = "Rolling back the failed add of node {NodeId} failed; the add failed with: {Error}")]
        public static partial void AddRollbackFailed(
            this ILogger logger, Exception exception, NodeId nodeId, string error);

        /// <summary>
        /// Reports an observer that failed without aborting the request or the other observers.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 7, Level = LogLevel.Error,
            Message = "The observer {Observer} of the node manager failed.")]
        public static partial void ObserverFailed(this ILogger logger, Exception exception, string observer);

        /// <summary>
        /// Reports an item-level restoration failure without aborting the remaining stored items.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 1, Level = LogLevel.Error,
            Message = "Could not restore monitored item for node {NodeId}.")]
        public static partial void MonitoredItemRestoreFailed(this ILogger logger, Exception exception, NodeId nodeId);

        /// <summary>
        /// Logs a reference target resolution failure while remaining references continue to be processed.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="exception">The exception that caused the failure.</param>
        /// <param name="targetId">The identifier of the reference target that could not be resolved.</param>
        [LoggerMessage(EventId = ServerEventIds.AsyncCustomNodeManager + 2, Level = LogLevel.Warning,
            Message = "Could not resolve referenced target {TargetId}; continuing with the remaining references.")]
        public static partial void ReferenceTargetResolutionFailed(
            this ILogger logger, Exception exception, ExpandedNodeId targetId);
    }
}
