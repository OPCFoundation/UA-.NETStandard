// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618, UA0031 // The master still accepts, routes and unwraps legacy synchronous node managers.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <inheritdoc/>
    public partial class MasterNodeManager :
        IDisposable,
        IAsyncDisposable,
        IMasterNodeManager,
        IMonitoredItemTransferCoordinator,
        IDynamicNodeManagerHost
    {
        /// <summary>
        /// Creates the system slots without hosted application factories.
        /// </summary>
        /// <param name="server">The server hosting the NodeManagers.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="dynamicNamespaceUri">The dynamic namespace URI, or null.</param>
        public MasterNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            string? dynamicNamespaceUri)
            : this(server, configuration, dynamicNamespaceUri, (null, null))
        {
        }

        /// <summary>
        /// Creates system slots after reserving configured application namespace declarations in startup order.
        /// </summary>
        /// <param name="server">The server hosting the NodeManagers.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="dynamicNamespaceUri">The dynamic namespace URI, or null.</param>
        /// <param name="initialFactories">The application factories to publish through the initial Add pipeline.</param>
        public MasterNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            string? dynamicNamespaceUri,
            ArrayOf<IAsyncNodeManagerFactory> initialFactories)
            : this(server, configuration, dynamicNamespaceUri, (null, null), initialFactories)
        {
        }

        /// <summary>
        /// Initializes the object with default values.
        /// </summary>
        /// <param name="server">The server hosting the NodeManagers.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="dynamicNamespaceUri">The dynamic NodeManager namespace URI, or <c>null</c>.</param>
        /// <param name="additionalManagers">The synchronous NodeManagers to add.</param>
        [Obsolete("Preconstructed managers support standalone dispatch only. Use InitialFactories for hosted managers.")]
        public MasterNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            string? dynamicNamespaceUri,
            params INodeManager[] additionalManagers)
            : this(server, configuration, dynamicNamespaceUri, (null, additionalManagers))
        {
        }

        /// <summary>
        /// Initializes the object with default values.
        /// </summary>
        /// <param name="server">The server hosting the NodeManagers.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="dynamicNamespaceUri">The dynamic NodeManager namespace URI, or <c>null</c>.</param>
        /// <param name="additionalManagers">The asynchronous NodeManagers to add.</param>
        [Obsolete("Preconstructed managers support standalone dispatch only. Use InitialFactories for hosted managers.")]
        public MasterNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            string? dynamicNamespaceUri,
            params IAsyncNodeManager[] additionalManagers)
            : this(server, configuration, dynamicNamespaceUri, (additionalManagers, null))
        {
        }

        /// <summary>
        /// Initializes the object with default values.
        /// </summary>
        /// <param name="server">The server hosting the NodeManagers.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="dynamicNamespaceUri">The dynamic NodeManager namespace URI, or <c>null</c>.</param>
        /// <param name="additionalManagers">The asynchronous NodeManagers to add, or <c>null</c>.</param>
        /// <param name="additionalSyncManagers">The synchronous NodeManagers to add, or <c>null</c>.</param>
        [Obsolete("Preconstructed managers support standalone dispatch only. Use InitialFactories for hosted managers.")]
        public MasterNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            string? dynamicNamespaceUri,
            IEnumerable<IAsyncNodeManager>? additionalManagers,
            IEnumerable<INodeManager>? additionalSyncManagers)
            : this(server, configuration, dynamicNamespaceUri, (additionalManagers, additionalSyncManagers))
        {
        }

        /// <summary>
        /// Creates system routing with an explicitly supplied routing owner.
        /// </summary>
        /// <param name="server">The hosting server.</param>
        /// <param name="configuration">The server configuration.</param>
        /// <param name="routingTable">The routing table owned by this master.</param>
        internal MasterNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            NodeManagerRoutingTable routingTable)
            : this(server, configuration, null, (null, null), default,
                routingTable ?? throw new ArgumentNullException(nameof(routingTable)))
        {
        }

        /// <summary>
        /// Creates a host with construction-time publication and dispatch observation.
        /// </summary>
        internal MasterNodeManager(
            INodeManagerHostBoundary hostBoundary,
            IServerInternal server,
            ApplicationConfiguration configuration,
            string? dynamicNamespaceUri,
            ArrayOf<IAsyncNodeManagerFactory> initialFactories)
            : this(server, configuration, dynamicNamespaceUri, initialFactories)
        {
            m_hostBoundary = hostBoundary ?? throw new ArgumentNullException(nameof(hostBoundary));
        }

        /// <summary>
        /// Initializes system routing and optional standalone compatibility managers.
        /// </summary>
        /// <param name="server">The hosting server.</param>
        /// <param name="configuration">The server configuration.</param>
        /// <param name="dynamicNamespaceUri">The dynamic namespace URI, or null.</param>
        /// <param name="additionalManagers">Preconstructed managers for standalone dispatch only.</param>
        /// <param name="initialFactories">The configured factories whose declarations precede system namespaces.</param>
        /// <param name="routingTable">The explicit routing owner, or null to create one.</param>
        private MasterNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            string? dynamicNamespaceUri,
            (IEnumerable<IAsyncNodeManager>? Async, IEnumerable<INodeManager>? Sync) additionalManagers,
            ArrayOf<IAsyncNodeManagerFactory> initialFactories = default,
            NodeManagerRoutingTable? routingTable = null)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            Server = server ?? throw new ArgumentNullException(nameof(server));
            m_logger = server.Telemetry.CreateLogger<MasterNodeManager>();
            GenerationReconciler = new GenerationReconciler(server);

            m_nodeManagers = routingTable ?? [];
            NodeManagerGenerationRegistry.BindHost(server, m_nodeManagers);
            m_maxContinuationPointsPerBrowse = (uint)configuration.ServerConfiguration!
                .MaxBrowseContinuationPoints;

            // ensure the dynamic namespace uris.
            int dynamicNamespaceIndex = 1;

            if (!string.IsNullOrEmpty(dynamicNamespaceUri))
            {
                dynamicNamespaceIndex = server.NamespaceUris.GetIndex(dynamicNamespaceUri!);

                if (dynamicNamespaceIndex == -1)
                {
                    dynamicNamespaceIndex = server.NamespaceUris.Append(dynamicNamespaceUri!);
                }
            }

            InitialFactories = initialFactories;
            foreach (IAsyncNodeManagerFactory initialFactory in initialFactories)
            {
                if (initialFactory is null)
                {
                    throw new ArgumentException("An initial factory cannot be null.", nameof(initialFactories));
                }
                if (initialFactory is LifecycleChangeExtensions.SyncFactoryAdapter)
                {
                    foreach (string namespaceUri in initialFactory.NamespacesUris)
                    {
                        server.NamespaceUris.GetIndexOrAppend(namespaceUri);
                    }
                }
            }
            foreach (IAsyncNodeManagerFactory initialFactory in initialFactories)
            {
                if (initialFactory is not LifecycleChangeExtensions.SyncFactoryAdapter)
                {
                    foreach (string namespaceUri in initialFactory.NamespacesUris)
                    {
                        server.NamespaceUris.GetIndexOrAppend(namespaceUri);
                    }
                }
            }

            // need to build a table of NamespaceIndexes and their NodeManagers.
            List<IAsyncNodeManager> registeredManagers;
            var namespaceManagers = new Dictionary<int, List<IAsyncNodeManager>>
            {
                [0] = [],
                [1] = registeredManagers = []
            };

            // the diagnostics node manager and the configuration node manager start the list.
            // The configuration node manager owns the ServerConfiguration,
            // KeyCredentialConfiguration and UserManagement subtrees of the OPC UA namespace;
            // the diagnostics node manager hosts the rest of it. A factory that returns no
            // diagnostics node manager either keeps a configuration node manager that also
            // serves as the diagnostics node manager, or predates the split and gets the
            // default diagnostics node manager.
            IConfigurationNodeManager configurationManager
                = server.MainNodeManagerFactory.CreateConfigurationNodeManager();
            IDiagnosticsNodeManager? diagnosticsManager =
                server.MainNodeManagerFactory.CreateDiagnosticsNodeManager();
            if (diagnosticsManager == null &&
                configurationManager is ConfigurationNodeManager &&
                configurationManager is not IDiagnosticsNodeManager)
            {
#pragma warning disable CA2000 // Registered below; the master disposes its node managers.
                diagnosticsManager = new DiagnosticsNodeManager(server, configuration);
#pragma warning restore CA2000
            }

            // the diagnostics node manager creates its address space first: it loads the
            // OPC UA namespace once and hands the configuration subtrees to the
            // configuration node manager, which also resolves the type declarations of its
            // runtime instances against it.
            bool separateDiagnostics = diagnosticsManager != null &&
                !ReferenceEquals(diagnosticsManager, configurationManager);
            if (separateDiagnostics)
            {
                RegisterNodeManager(
                    diagnosticsManager!,
                    registeredManagers,
                    namespaceManagers);
            }

            RegisterNodeManager(
                configurationManager,
                registeredManagers,
                namespaceManagers);
            m_configurationSlot =
                Generations.GetOrCreate(configurationManager).Slot;
            m_diagnosticsSlot = separateDiagnostics
                ? Generations.GetOrCreate(diagnosticsManager!).Slot
                : m_configurationSlot;

            // add the core node manager second because the diagnostics node manager takes priority.
            // always add the core node manager to the second of the list.
            ICoreNodeManager coreNodeManager = server.MainNodeManagerFactory.CreateCoreNodeManager((ushort)dynamicNamespaceIndex);

            m_nodeManagers.AddInitial(coreNodeManager);
            m_coreSlot = Generations.GetOrCreate(coreNodeManager).Slot;

            // register core node manager for default UA namespace.
            namespaceManagers[0].Add(coreNodeManager);

            // register core node manager for built-in server namespace.
            namespaceManagers[1].Add(coreNodeManager);

            // add the custom NodeManagers provided by the application.
            if (additionalManagers.Async != null)
            {
                foreach (IAsyncNodeManager nodeManager in additionalManagers.Async)
                {
                    RegisterNodeManager(nodeManager, registeredManagers, namespaceManagers);
                }
            }
            if (additionalManagers.Sync != null)
            {
                foreach (INodeManager nodeManager in additionalManagers.Sync)
                {
                    IAsyncNodeManager asyncNodeManager = nodeManager.ToAsyncNodeManager();
                    RegisterNodeManager(
                        asyncNodeManager,
                        registeredManagers,
                        namespaceManagers);
                }
            }

            // Publish the initial manager and namespace routing snapshot.
            var factory = server.Factory as EncodeableFactory;
            m_nodeManagers.Initialize(
                namespaceManagers,
                server.TypeTree,
                factory);

            // Hosted managers reach this host through their slot, never by type-testing the server.
            foreach (NodeManagerGeneration generation in m_nodeManagers.Revision.Generations)
            {
                generation.Slot.BindHost(this);
            }

            m_serviceDispatch = new NodeManagerServiceDispatcher(
                this, m_nodeManagers, server, configuration.ServerConfiguration, m_logger);
        }

        /// <summary>
        /// Registers the node manager with the master node manager.
        /// </summary>
        private void RegisterNodeManager(
            IAsyncNodeManager nodeManager,
            List<IAsyncNodeManager> registeredManagers,
            Dictionary<int, List<IAsyncNodeManager>> namespaceManagers)
        {
            m_nodeManagers.AddInitial(nodeManager);

            // ensure the NamespaceUris supported by the NodeManager are in the Server's NamespaceTable.
            if (nodeManager.NamespaceUris != null)
            {
                foreach (string namespaceUri in nodeManager.NamespaceUris)
                {
                    // look up the namespace uri.
                    int index = Server.NamespaceUris.GetIndex(namespaceUri);

                    if (index == -1)
                    {
                        index = Server.NamespaceUris.Append(namespaceUri);
                    }

                    // add manager to list for the namespace.
                    if (!namespaceManagers.TryGetValue(index, out registeredManagers!))
                    {
                        namespaceManagers[index] = registeredManagers = [];
                    }

                    registeredManagers.Add(nodeManager);
                }
            }
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing)
            {
                return;
            }
            lock (m_disposalLock)
            {
                if (m_disposed)
                {
                    return;
                }
                if (Volatile.Read(ref m_lifetimeOwner) is { } owner && !owner.CanDispose())
                {
                    throw new InvalidOperationException(
                        "The master NodeManager is owned by the server; stop the server before disposing it.");
                }
                m_disposed = true;
                m_disposalTask = DisposeNodeManagersAsync();
            }
        }

        /// <summary>
        /// Disposes the owned node managers and waits for their admitted operations to drain.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            Dispose();
            Task disposal;
            lock (m_disposalLock)
            {
                disposal = m_disposalTask;
            }
            await disposal.ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Drains and disposes owned node managers, collecting failures before releasing lifecycle resources.
        /// </summary>
        private async Task DisposeNodeManagersAsync()
        {
            await StopDeferredReferenceDrainAsync().ConfigureAwait(false);
            await PrepareNodeManagersForShutdownAsync().ConfigureAwait(false);
            await m_startupShutdownSemaphoreSlim.WaitAsync().ConfigureAwait(false);
            var errors = new List<Exception>();
            try
            {
                List<IAsyncNodeManager> nodeManagers = [.. m_nodeManagers];
                m_nodeManagers.Clear();
                m_dynamicExternalReferences = new(RefEqualityComparer.Default);

                foreach (IAsyncNodeManager nodeManager in nodeManagers)
                {
                    try
                    {
                        if (nodeManager is IAsyncDisposable asyncDisposable)
                        {
                            ChangePreparer.Detach(nodeManager);
                            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        }
                        else
                        {
                            ChangePreparer.Detach(nodeManager);
                            (nodeManager as IDisposable)?.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        m_logger.NodeManagerDeferredCleanupFailed(ex);
                        errors.Add(ex);
                    }
                }
            }
            finally
            {
                m_startupShutdownSemaphoreSlim.Release();
                m_startupShutdownSemaphoreSlim.Dispose();
                m_dynamicMutationSemaphore.Dispose();
                m_namespaceRegistrationSemaphore.Dispose();
                m_deferredReferenceDrainCancellation.Dispose();
                m_addReferenceSemaphore.Dispose();
            }
            if (errors.Count > 0)
            {
                throw new AggregateException("Node-manager disposal failed.", errors);
            }
        }

        /// <summary>
        /// Stops the deferred deletion drain and releases the queued owners before disposal.
        /// </summary>
        private async Task StopDeferredReferenceDrainAsync()
        {
            Task drain;
            lock (m_deferredReferenceDrainLock)
            {
                m_deferredReferenceDrainStopped = true;
                drain = m_deferredReferenceDrain;
            }
            m_deferredReferenceDrainCancellation.Cancel();
            try
            {
                await drain.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.DeferredReferenceRemovalFailed(ex);
            }
            while (m_deferredReferencePrunes.TryDequeue(out _))
            {
            }
            while (m_deferredServingRemovals.TryDequeue(out _))
            {
            }
            while (m_deferredTypeRemovals.TryDequeue(out _))
            {
            }
        }

        /// <summary>
        /// Adds a reference to the table of external references.
        /// </summary>
        /// <remarks>
        /// This is a convenience function used by custom NodeManagers.
        /// </remarks>
        public static void CreateExternalReference(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId)
        {
            var reference = new ReferenceNode
            {
                ReferenceTypeId = referenceTypeId,
                IsInverse = isInverse,
                TargetId = targetId
            };

            if (!externalReferences.TryGetValue(sourceId, out IList<IReference>? references))
            {
                externalReferences[sourceId] = references = [];
            }

            references!.Add(reference);
        }

        /// <inheritdoc/>
        public ICoreNodeManager? CoreNodeManager => m_coreSlot.Current?.NodeManager as ICoreNodeManager;

        /// <inheritdoc/>
        public IDiagnosticsNodeManager? DiagnosticsNodeManager
            => m_diagnosticsSlot.Current?.NodeManager as IDiagnosticsNodeManager;

        /// <inheritdoc/>
        public IConfigurationNodeManager? ConfigurationNodeManager
            => m_configurationSlot.Current?.NodeManager as IConfigurationNodeManager;

        /// <summary>
        /// Gets the application factories that server startup publishes as initial Add changes.
        /// </summary>
        public ArrayOf<IAsyncNodeManagerFactory> InitialFactories { get; }

        /// <inheritdoc/>
        void IDynamicNodeManagerHost.ValidateStartupFactories()
        {
            if (m_nodeManagers.Any(manager =>
                !ReferenceEquals(manager, m_configurationSlot.Current?.NodeManager) &&
                !ReferenceEquals(manager, m_diagnosticsSlot.Current?.NodeManager) &&
                !ReferenceEquals(manager, m_coreSlot.Current?.NodeManager)))
            {
                throw new InvalidOperationException(
                    "Hosted application NodeManagers must be registered through InitialFactories, not preconstructed.");
            }
        }

        /// <inheritdoc/>
        public virtual async ValueTask StartupAsync(CancellationToken cancellationToken = default)
        {
            await m_startupShutdownSemaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                m_shutdownCompletedNodeManagers.Clear();
                Volatile.Write(ref m_shutdownCompletedNodeManagerCount, 0);
                m_logger.MasterNodeManagerStartupNodeManagersCount(m_nodeManagers.Count);

                // create the address spaces.
                var externalReferences = new Dictionary<NodeId, IList<IReference>>();

                foreach (IAsyncNodeManager nodeManager in m_nodeManagers)
                {
                    try
                    {
                        await nodeManager.CreateAddressSpaceAsync(externalReferences, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        m_logger.UnexpectedErrorCreatingAddressSpaceForNodeManager(e, nodeManager.GetType().Name);
                        throw;
                    }
                }

                foreach (IAsyncNodeManager nodeManager in m_nodeManagers)
                {
                    if (nodeManager is AsyncCustomNodeManager customNodeManager)
                    {
                        customNodeManager.ReconcileHistoricalAccessAdvertisement();
                    }
                }

                // update external references.
                foreach (IAsyncNodeManager nodeManager in m_nodeManagers)
                {
                    try
                    {
                        await nodeManager.AddReferencesAsync(externalReferences, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        m_logger.UnexpectedErrorAddingReferencesForNodeManagerNodeManager(e, nodeManager.GetType().Name);
                        throw;
                    }
                }

                // Retain them: a NodeManager added later may own a Node that one
                // of these references targets, and a reference to a Node that is
                // not yet in the address space is dropped rather than queued.
                // Startup gets away with collecting first and applying second, so
                // order does not matter here; the dynamic path has no such second
                // phase and replays these instead.
                m_foundationExternalReferences = externalReferences;
            }
            finally
            {
                m_startupShutdownSemaphoreSlim.Release();
            }
        }

        /// <inheritdoc/>
        public virtual async ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            NodeManagerCallbackPermit? callerPermit = GetExplicitCallbackPermit(context);
            using INodeManagerBatchAdmission admission =
                await ((IDynamicNodeManagerBatchHost)this).AcquireCommitAdmissionAsync(
                    callerPermit, cancellationToken)
                    .ConfigureAwait(false);
            NodeManagerAdmissionCapability callbackCapabilities = GetAdmissionCapabilities(admission);
            IAsyncNodeManager[] activeNodeManagers = [.. m_nodeManagers];
            NotificationDispatchLease[] dispatches =
                GetSessionNotificationDispatches(activeNodeManagers);
            try
            {
                foreach (NotificationDispatchLease dispatch in dispatches)
                {
                    try
                    {
                        bool closed = await GenerationReconciler.CloseSessionAsync(
                            dispatch.Generation,
                            sessionId,
                            cancellationToken,
                            deleteSubscriptions,
                            (sessionContext, callbackToken) => InvokeSessionClosingAsync(
                                dispatch.NodeManager,
                                sessionContext,
                                callbackCapabilities,
                                callerPermit,
                                sessionId,
                                deleteSubscriptions,
                                callbackToken)).ConfigureAwait(false);
                        if (!closed)
                        {
                            await InvokeSessionClosingAsync(
                                dispatch.NodeManager,
                                context,
                                callbackCapabilities,
                                callerPermit,
                                sessionId,
                                deleteSubscriptions,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception e)
                    {
                        m_logger.UnexpectedErrorClosingSessionForNodeManagerNodeManager(
                            e,
                            dispatch.NodeManager.GetType().Name);
                    }
                }
            }
            finally
            {
                DisposeNotificationDispatches(dispatches);
            }
        }

        /// <summary>
        /// Invokes one manager's session-closing callback with an explicit, revocable callback permit.
        /// </summary>
        /// <remarks>
        /// The permit travels in the <see cref="OperationContext"/> passed to the callback. A callback re-enters
        /// lifecycle or node management under the closing admission by passing that context, or a context that
        /// called <see cref="OperationContext.InheritNodeManagerAdmission"/> with it, to the context-taking APIs
        /// (for example <see cref="INodeManagerCallbackLifecycle.PrepareFromCallbackAsync"/> or
        /// <see cref="AddNodesAsync"/>). The permit expires when the callback returns.
        /// </remarks>
        private async ValueTask InvokeSessionClosingAsync(
            IAsyncNodeManager nodeManager,
            OperationContext context,
            NodeManagerAdmissionCapability capabilities,
            NodeManagerCallbackPermit? callerPermit,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken)
        {
            var permit = new NodeManagerCallbackPermit(capabilities, callerPermit, m_nodeManagementHostId);
            // Internal callers close sessions without a request; the callback still needs a carrier.
            using OperationContext? closingRequest = context is null
                ? new OperationContext(new RequestHeader(), null, RequestType.CloseSession, RequestLifetime.None)
                : null;
            try
            {
                using var callbackContext = new OperationContext(context ?? closingRequest!, permit);
                await nodeManager.SessionClosingAsync(
                    callbackContext,
                    sessionId,
                    deleteSubscriptions,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await permit.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public virtual ValueTask SessionActivatedAsync(
            OperationContext context,
            NodeId sessionId,
            CancellationToken cancellationToken = default)
        {
            return NotifySessionActivatedAsync(context, sessionId, protocolSession: null, cancellationToken);
        }

        /// <summary>
        /// Notifies managers of the exact session that the stock activation path just validated.
        /// </summary>
        internal ValueTask NotifyRegisteredSessionActivatedAsync(
            OperationContext context,
            ISession session,
            CancellationToken cancellationToken)
        {
            return NotifySessionActivatedAsync(context, session.Id, session, cancellationToken);
        }

        private async ValueTask NotifySessionActivatedAsync(
            OperationContext context,
            NodeId sessionId,
            ISession? protocolSession,
            CancellationToken cancellationToken)
        {
            IAsyncNodeManager[] activeNodeManagers = [.. m_nodeManagers];
            NotificationDispatchLease[] dispatches =
                GetSessionNotificationDispatches(activeNodeManagers);
            try
            {
                ISessionManager sessions = Server.SessionManager;
                ISession? activatedSession;
                if (protocolSession is not null)
                {
                    if (SessionTermination.IsClosingOrClaimed(protocolSession) ||
                        !SessionManager.ContainsRegisteredSession(sessions, protocolSession))
                    {
                        return;
                    }
                    activatedSession = protocolSession;
                }
                else
                {
                    activatedSession = sessions.GetSessions().FirstOrDefault(current => current.Id == sessionId);
                }
                if (activatedSession is null &&
                    !sessionId.IsNull &&
                    context.ActivationTargetSessionId == sessionId)
                {
                    // The protocol target was removed after StandardServer's activation check.
                    return;
                }

                foreach (NotificationDispatchLease dispatch in dispatches)
                {
                    try
                    {
                        if (activatedSession is not null)
                        {
                            await GenerationReconciler.ActivateSessionAsync(
                                dispatch.Generation,
                                activatedSession,
                                cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await dispatch.NodeManager.SessionActivatedAsync(
                                context,
                                sessionId,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception e)
                    {
                        m_logger.UnexpectedErrorNotifyingNodeManagerOfSession(
                            e,
                            dispatch.NodeManager.GetType().Name);
                    }
                }
            }
            finally
            {
                DisposeNotificationDispatches(dispatches);
            }
        }

        /// <inheritdoc/>
        public virtual async ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref m_lifetimeOwner) is { } owner)
            {
                await owner.Shutdown(cancellationToken).ConfigureAwait(false);
                return;
            }
            await PrepareNodeManagersForShutdownAsync().ConfigureAwait(false);
            await m_startupShutdownSemaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                IAsyncNodeManager[] nodeManagers = [.. m_nodeManagers];
                m_logger.MasterNodeManagerShutdownNodeManagersCount(nodeManagers.Length);
                var failures = new List<Exception>();
                OperationCanceledException? cancellationException = null;

                foreach (IAsyncNodeManager nodeManager in nodeManagers)
                {
                    if (m_shutdownCompletedNodeManagers.Contains(nodeManager))
                    {
                        continue;
                    }

                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ChangePreparer.Detach(nodeManager);
                        await nodeManager.DeleteAddressSpaceAsync(cancellationToken)
                            .ConfigureAwait(false);
                        m_shutdownCompletedNodeManagers.Add(nodeManager);
                        Interlocked.Increment(ref m_shutdownCompletedNodeManagerCount);
                    }
                    catch (OperationCanceledException ex) when (
                        cancellationToken.IsCancellationRequested)
                    {
                        cancellationException = ex;
                        break;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        failures.Add(
                            new InvalidOperationException(
                                $"NodeManager '{nodeManager.GetType().Name}' failed to delete its address space during shutdown.",
                                ex));
                    }
                }

                if (cancellationException is not null)
                {
                    throw cancellationException;
                }
                if (failures.Count > 0)
                {
                    throw new AggregateException(
                        "One or more NodeManagers failed to delete their address spaces during shutdown.",
                        failures);
                }
            }
            finally
            {
                m_startupShutdownSemaphoreSlim.Release();
            }
        }

        /// <summary>
        /// Lets participating node managers drain accepted work before serialized address-space teardown.
        /// </summary>
        private async ValueTask PrepareNodeManagersForShutdownAsync()
        {
            foreach (IAsyncNodeManager nodeManager in m_nodeManagers)
            {
                if (nodeManager is INodeManagerShutdown)
                {
                    await Generations.GetOrCreate(nodeManager).PrepareForShutdownAsync()
                        .ConfigureAwait(false);
                }
            }
        }

        async ValueTask<PreparedNodeManager> IDynamicNodeManagerHost.PrepareAsync(
            IAsyncNodeManager nodeManager,
            NodeManagerGeneration generation,
            IAsyncNodeManager? replacedNodeManager,
            CancellationToken ct)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            ct.ThrowIfCancellationRequested();
            IAsyncNodeManager suppressionOwner = GetReferenceOwnerIdentity(nodeManager);
            var candidate = new PreparedNodeManager(nodeManager, [], generation, replacedNodeManager);
            candidate.ValidateForPublication();
            generation.Slot.BindHost(this);
            bool prepared = false;
            bool preparationStarted = false;
            try
            {
                if (m_nodeManagers.Contains(nodeManager))
                {
                    throw new NodeManagerAlreadyRegisteredException();
                }
                preparationStarted = true;
                SetPreparing(nodeManager, preparing: true);
                SetExistingEventSubscriptionSuppression(suppressionOwner, suppress: true);
                Dictionary<NodeId, IList<IReference>> externalReferences = candidate.ExternalReferences;
                ChangePreparer.StagingServer? stagingServer = ChangePreparer.GetServer(nodeManager);
                stagingServer?.TrackExternalReferences(externalReferences);
                await nodeManager
                    .CreateAddressSpaceAsync(externalReferences, ct)
                    .ConfigureAwait(false);
                ChangePreparer.ValidateHistorianReadiness(nodeManager);
                stagingServer?.AppendRootNotifierReferences(externalReferences);
                stagingServer?.PruneStagedExternalReferences();
                stagingServer?.CaptureExternalReferences(externalReferences);
                prepared = true;
                return candidate;
            }
            catch (Exception ex) when (
                ex is not OutOfMemoryException and
                    not NodeManagerAlreadyRegisteredException)
            {
                if (preparationStarted)
                {
                    candidate.PreparationFailure = ex;
                    return candidate;
                }
                throw;
            }
            finally
            {
                if (preparationStarted && !prepared)
                {
                    SetPreparing(nodeManager, preparing: false);
                }
                if (preparationStarted)
                {
                    SetExistingEventSubscriptionSuppression(
                        suppressionOwner,
                        suppress: false);
                }
            }
        }

        /// <inheritdoc/>
        async ValueTask IDynamicNodeManagerHost.DestroyAddressSpaceAsync(
            IAsyncNodeManager nodeManager,
            CancellationToken ct)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            await FinalizeRetiredGenerationNotificationsAsync(nodeManager, ct)
                .ConfigureAwait(false);
            if (nodeManager is INodeManagerShutdown)
            {
                await Generations.GetOrCreate(nodeManager).PrepareForShutdownAsync()
                    .ConfigureAwait(false);
            }
            // The lifecycle owns this detached generation. Its deletion may remove
            // dependent NodeManagers, so it must not serialize against their preparation.
            ChangePreparer.Detach(nodeManager);
            await nodeManager.DeleteAddressSpaceAsync(ct).ConfigureAwait(false);
        }

        async ValueTask IDynamicNodeManagerHost.RemoveDestroyedExternalReferencesAsync(
            IAsyncNodeManager nodeManager,
            CancellationToken ct)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            // Reclamation exclusively owns this detached manager's removed-reference list.
            // Reference callbacks may publish dependencies, so no publication semaphore may be held.
            IAsyncNodeManager resourceOwner = GetReferenceOwnerIdentity(nodeManager);
            List<LocalReference> referencesToRemove = resourceOwner switch
            {
                AsyncCustomNodeManager asyncCustomNodeManager =>
                    asyncCustomNodeManager.GetRemovedExternalReferences(),
                _ when resourceOwner.SyncNodeManager is
                    CustomNodeManager2 customNodeManager =>
                    customNodeManager.GetRemovedExternalReferences(),
                _ => []
            };
            if (!m_destroyedReferenceCleanup.TryGetValue(nodeManager, out DestroyedReferenceCleanupPlan? cleanup))
            {
                if (m_inheritedReferenceCleanup.TryGetValue(
                    nodeManager, out Dictionary<(NodeId, NodeId, bool, NodeId), LocalReference>? inherited))
                {
                    foreach (LocalReference reference in referencesToRemove)
                    {
                        inherited[(reference.SourceId, reference.ReferenceTypeId,
                            reference.IsInverse, reference.TargetId)] = reference;
                    }
                    referencesToRemove = [.. inherited.Values];
                }
                // Publication already reconciled these exact contributions. Replaying their removal could erase a
                // replacement's same-identifier reference or invalidate an independent transaction's preparation.
                ChangePreparer.GetServer(nodeManager)?.ExcludePreparedReferences(referencesToRemove);
                if (referencesToRemove.Count > 0)
                {
                    cleanup = await PrepareDestroyedReferenceCleanupAsync(referencesToRemove, ct).ConfigureAwait(false);
                    m_destroyedReferenceCleanup.Add(nodeManager, cleanup);
                }
            }
            if (cleanup is not null)
            {
                await cleanup.CompleteAsync(ct).ConfigureAwait(false);
                m_destroyedReferenceCleanup.Remove(nodeManager);
                cleanup.Dispose();
            }
            m_inheritedReferenceCleanup.Remove(nodeManager);
            if (resourceOwner is AsyncCustomNodeManager asyncManagerToClear)
            {
                asyncManagerToClear.ClearRemovedExternalReferences();
            }
            else if (resourceOwner.SyncNodeManager is
                CustomNodeManager2 syncManagerToClear)
            {
                syncManagerToClear.ClearRemovedExternalReferences();
            }
            ChangePreparer.GetServer(nodeManager)?.ReleaseCapturedReferences();
        }

        /// <summary>
        /// Removes a published manager's references and forgets its deleted-node contributions.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Node deletion must not wait for mutation admission: a lifecycle mutation that holds admission
        /// or a decision window can await a deletion running on another flow. When admission is not
        /// immediately available, the contribution pruning is queued before any await, so the next
        /// publication or admitted mutation sees it. The queued pruning names the exact registered facade
        /// rather than the resource, so a later generation of the same resource keeps its contribution.
        /// </para>
        /// <para>
        /// A published owner then removes its serving references at once. A source node reserved by a
        /// pending publication rejects a removal with <see cref="NodeReferencesReservedException"/> and
        /// would reinstall its prepared references when the decision completes. Those references are
        /// queued for a background drain that enters admission after the decision window closes. Any other
        /// failure is returned to the caller. If the queued pruning has not been applied, it is withdrawn,
        /// so the contribution stays registered and retirement cleanup still owns the references, as when
        /// the admitted path fails. If publication already applied the pruning, the references that were
        /// not removed are queued for the drain before the failure is returned.
        /// </para>
        /// </remarks>
        /// <param name="owner">The manager that owned the deleted nodes.</param>
        /// <param name="referencesToRemove">The references to remove.</param>
        /// <param name="callbackPermit">
        /// The admission of the internal flow that calls this method while it holds mutation admission, if any.
        /// </param>
        /// <param name="cancellationToken">The cancellation token for the deleting operation.</param>
        internal async ValueTask RemoveManagedNodeReferencesAsync(
            AsyncCustomNodeManager owner,
            List<LocalReference> referencesToRemove,
            NodeManagerCallbackPermit? callbackPermit,
            CancellationToken cancellationToken)
        {
            using BatchAdmission? admission = AcquireAdmissionForServingRemoval(callbackPermit);
            if (admission is null)
            {
                ChangePreparer.StagingServer? staging = ChangePreparer.GetServer(owner);
                var prune = new DeferredReferencePrune(
                    staging?.RegisteredFacade ?? GetPublishedRootNotifierOwner(owner),
                    staging,
                    [.. referencesToRemove]);
                m_deferredReferencePrunes.Enqueue(prune);
                try
                {
                    if (GetPublishedRootNotifierOwner(owner) is null)
                    {
                        owner.RetainRemovedExternalReferences(referencesToRemove);
                        return;
                    }
                    var pendingRemovals = new List<DeferredServingReference>();
                    try
                    {
                        await RemoveServingReferencesAsync(owner, referencesToRemove, pendingRemovals, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception) when (!prune.TryWithdraw())
                    {
                        EnqueueDeferredServingRemoval(owner, pendingRemovals, recheckAfterPublication: true);
                        throw;
                    }
                    EnqueueDeferredServingRemoval(owner, pendingRemovals, recheckAfterPublication: true);
                }
                finally
                {
                    // Applies the queued pruning at once when no other flow holds admission now.
                    using (BatchAdmission? settled = TryAcquireDynamicMutationAdmission(null))
                    {
                        if (settled is not null)
                        {
                            ApplyDeferredReferencePrunes();
                        }
                    }
                    ScheduleDeferredReferenceDrain();
                }
                return;
            }

            ApplyDeferredReferencePrunes();
            IAsyncNodeManager? registeredFacade = GetPublishedRootNotifierOwner(owner);
            if (registeredFacade is null)
            {
                owner.RetainRemovedExternalReferences(referencesToRemove);
                return;
            }
            var admittedRemovals = new List<DeferredServingReference>();
            await RemoveServingReferencesAsync(owner, referencesToRemove, admittedRemovals, cancellationToken)
                .ConfigureAwait(false);
            PruneDynamicExternalReferences(registeredFacade, referencesToRemove);
            ChangePreparer.GetServer(owner)?.DiscardCapturedReferences(referencesToRemove);
            EnqueueDeferredServingRemoval(owner, admittedRemovals);
            if (!m_deferredServingRemovals.IsEmpty)
            {
                ScheduleDeferredReferenceDrain();
            }
        }

        /// <summary>
        /// Removes serving references from each published source owner and records unfinished removals.
        /// </summary>
        /// <param name="owner">The manager that owned the target nodes.</param>
        /// <param name="references">The references to remove.</param>
        /// <param name="pendingRemovals">
        /// Receives the source-specific work, including completed entries needed to avoid repeating callbacks.
        /// </param>
        /// <param name="cancellationToken">The cancellation token for the deleting operation.</param>
        private async ValueTask RemoveServingReferencesAsync(
            AsyncCustomNodeManager owner,
            List<LocalReference> references,
            List<DeferredServingReference> pendingRemovals,
            CancellationToken cancellationToken)
        {
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.DeleteReferences, RequestLifetime.None);
            context.PinRouting(m_nodeManagers);
            NodeManagerRoutingTable.RoutingSnapshot view = context.RoutingSnapshot!;
            var pending = new List<DeferredServingReference>();
            foreach (LocalReference reference in references)
            {
                NodeState? target = reference.DeletedTarget is null ? owner.Find(reference.TargetId) : null;
                foreach (IAsyncNodeManager source in GetReferenceSourceOwners(view, reference.SourceId))
                {
                    if (NodeManagerServiceDispatcher.CanDispatchTo(view, source, null))
                    {
                        pending.Add(new DeferredServingReference(
                            reference, target, source, view.GetGeneration(source)));
                    }
                }
            }

            pendingRemovals.AddRange(pending);
            await ConfigureLegacyReferenceSourcesAsync(context, pending, cancellationToken).ConfigureAwait(false);
            IAsyncNodeManager ownerIdentity = GetReferenceOwnerIdentity(owner);
            for (int ii = 0; ii < pending.Count; ii++)
            {
                if (pending[ii].Completed)
                {
                    continue;
                }
                try
                {
                    pending[ii].RecheckAfterPublication = !await RemoveServingReferenceAsync(
                        context, owner, ownerIdentity, pending[ii], cancellationToken).ConfigureAwait(false);
                    pending[ii].Completed = true;
                }
                catch (NodeReferencesReservedException)
                {
                    pending[ii].Completed = false;
                }
            }
        }

        /// <summary>
        /// Queues serving removals for the drain with the target node instance each one was captured for.
        /// </summary>
        private void EnqueueDeferredServingRemoval(
            AsyncCustomNodeManager owner,
            List<DeferredServingReference> references,
            bool recheckAfterPublication = false)
        {
            if (recheckAfterPublication)
            {
                foreach (DeferredServingReference reference in references)
                {
                    if (reference.RecheckAfterPublication)
                    {
                        reference.Completed = false;
                    }
                }
            }
            if (references.Count == 0 ||
                (!recheckAfterPublication && references.All(reference => reference.Completed)))
            {
                return;
            }
            m_deferredServingRemovals.Enqueue(new DeferredServingRemoval(owner, references));
        }

        /// <summary>
        /// Gets the published source routes for a reference.
        /// </summary>
        private static IReadOnlyList<IAsyncNodeManager> GetReferenceSourceOwners(
            NodeManagerRoutingTable.RoutingSnapshot view,
            NodeId sourceId)
        {
            if (view.VisibleNamespaceManagers.TryGetValue(
                sourceId.NamespaceIndex, out IReadOnlyList<IAsyncNodeManager>? owners))
            {
                return owners;
            }
            return NodeManagerRoutingTable.FindCoreNodeManager(view.VisibleNodeManagers) is { } core ? [core] : [];
        }

        /// <summary>
        /// Schedules removal of a type registration reserved by a lifecycle decision.
        /// </summary>
        internal void DeferTypeRemoval(NodeId typeId, long registrationVersion)
        {
            lock (m_deferredReferenceDrainLock)
            {
                if (m_deferredReferenceDrainStopped)
                {
                    throw new ObjectDisposedException(nameof(MasterNodeManager));
                }
                m_deferredTypeRemovals.Enqueue(new DeferredTypeRemoval(typeId, registrationVersion));
            }
            ScheduleDeferredReferenceDrain();
        }

        /// <summary>
        /// Removes a captured type registration or queues it until the serving publication completes.
        /// </summary>
        internal static void RemoveTypeRegistration(
            IServerInternal server,
            TypeTable typeTree,
            NodeId typeId,
            long registrationVersion,
            ChangePreparer.StagingServer? staging,
            bool wasServing)
        {
            if (typeTree.TryRemoveRegistration(typeId, registrationVersion))
            {
                return;
            }
            if ((wasServing || staging is { IsStaging: false, IsDetached: false }) &&
                server.NodeManager is MasterNodeManager master)
            {
                master.DeferTypeRemoval(typeId, registrationVersion);
                return;
            }
            if (!typeTree.TryRemoveRegistration(typeId, registrationVersion))
            {
                throw new InvalidOperationException(
                    "The type table has a pending publication and cannot be changed.");
            }
        }

        /// <summary>
        /// Selects whether a deletion removes serving references while holding mutation admission.
        /// </summary>
        /// <remarks>
        /// Serving removal invokes the source owners' released <see cref="IAsyncNodeManager.DeleteReferenceAsync"/>
        /// callbacks. A callback can re-enter context-free, for example to add a replacement reference, and such
        /// a call cannot borrow admission from the deleting flow, so it would wait for that flow forever. Only a
        /// flow that supplies its own explicit admission keeps holding it across the callbacks; a context-free
        /// deletion applies the already queued pruning, releases admission and takes the unadmitted path, whose
        /// pruning is applied right after the removal when admission is free and otherwise by the drain.
        /// </remarks>
        /// <param name="callbackPermit">The calling flow's explicit admission, if any.</param>
        /// <returns>The admission to hold across serving removal, or null for the unadmitted path.</returns>
        private BatchAdmission? AcquireAdmissionForServingRemoval(NodeManagerCallbackPermit? callbackPermit)
        {
            BatchAdmission? admission = TryAcquireDynamicMutationAdmission(callbackPermit);
            if (admission is null || callbackPermit is not null)
            {
                return admission;
            }
            using (admission)
            {
                ApplyDeferredReferencePrunes();
            }
            return null;
        }

        /// <summary>
        /// Enters mutation admission without waiting for another holder or a pending lifecycle decision.
        /// </summary>
        /// <param name="callbackPermit">The calling flow's explicit admission, if any.</param>
        /// <returns>The admission, or null if obtaining it would require a wait.</returns>
        private BatchAdmission? TryAcquireDynamicMutationAdmission(NodeManagerCallbackPermit? callbackPermit)
        {
            if (Volatile.Read(ref m_lifecycleDecisionWindow) is not null)
            {
                return null;
            }
            NodeManagerCallbackPermit? permit = FindActiveCallbackPermit(callbackPermit);
            if (permit is not null &&
                (permit.Capabilities & NodeManagerAdmissionCapability.AddressSpaceMutation) != 0)
            {
                NodeManagerCallbackPermit.Borrow? borrow = permit.TryBorrow(permit.Capabilities);
                try
                {
                    if (borrow is null)
                    {
                        return null;
                    }
                    var admission = new BatchAdmission(null, null, borrow);
                    borrow = null;
                    return admission;
                }
                finally
                {
                    borrow?.Dispose();
                }
            }
            if (!m_dynamicMutationSemaphore.Wait(0, CancellationToken.None))
            {
                return null;
            }
            if (Volatile.Read(ref m_lifecycleDecisionWindow) is not null)
            {
                m_dynamicMutationSemaphore.Release();
                return null;
            }
            return new BatchAdmission(m_dynamicMutationSemaphore, null);
        }

        /// <summary>
        /// Applies contribution pruning queued by deletions that could not enter mutation admission.
        /// </summary>
        /// <remarks>
        /// The caller must hold mutation admission or run inside the exclusive publication callback.
        /// An entry is applied only to the exact facade that registered the contribution, and only if the
        /// deleting flow has not withdrawn it after a failed removal. An entry whose facade is no longer
        /// registered is dropped, so the queue does not keep a retired facade alive.
        /// </remarks>
        private void ApplyDeferredReferencePrunes()
        {
            while (m_deferredReferencePrunes.TryDequeue(out DeferredReferencePrune? prune))
            {
                if (prune.TryGetFacade(out IAsyncNodeManager? facade) &&
                    m_dynamicExternalReferences.ContainsKey(facade) &&
                    prune.TryComplete())
                {
                    PruneDynamicExternalReferences(facade, prune.References);
                    prune.DiscardCapturedReferences();
                }
                else
                {
                    prune.TryComplete();
                }
            }
        }

        /// <summary>
        /// Starts one background drain of deferred deletion work unless one is already running.
        /// </summary>
        /// <remarks>
        /// The drain starts without the caller's execution context, so it never inherits a callback
        /// permit or a lifecycle decision from the deleting flow. A request made while a drain is running
        /// is recorded, so that drain runs another pass instead of stopping after a failed one.
        /// </remarks>
        private void ScheduleDeferredReferenceDrain()
        {
            lock (m_deferredReferenceDrainLock)
            {
                if (m_deferredReferenceDrainStopped)
                {
                    return;
                }
                if (m_deferredReferenceDrainScheduled)
                {
                    m_deferredReferenceDrainRequested = true;
                    return;
                }
                m_deferredReferenceDrainScheduled = true;
                CancellationToken cancellationToken = m_deferredReferenceDrainCancellation.Token;
                bool restoreFlow = !ExecutionContext.IsFlowSuppressed();
                try
                {
                    if (restoreFlow)
                    {
                        ExecutionContext.SuppressFlow();
                    }
                    m_deferredReferenceDrain = Task.Run(
                        () => DrainDeferredReferenceChangesAsync(cancellationToken),
                        CancellationToken.None);
                }
                finally
                {
                    if (restoreFlow)
                    {
                        ExecutionContext.RestoreFlow();
                    }
                }
            }
        }

        /// <summary>
        /// Enters mutation admission after any decision window closes and applies the deferred deletion work.
        /// </summary>
        /// <remarks>
        /// A removal still rejected by a reserved source node is retried after a delay that doubles up to
        /// one second. Any other failure is logged and its removal stays queued. The drain then stops
        /// unless a deletion or publication requested a drain during the failed pass; that request gets
        /// another pass. Every exit clears the scheduled flag, and an exit caused by an unexpected
        /// exception starts a new drain for a request it would otherwise drop.
        /// </remarks>
        /// <param name="cancellationToken">Cancelled when the node managers are disposed.</param>
        private async Task DrainDeferredReferenceChangesAsync(CancellationToken cancellationToken)
        {
            bool scheduled = true;
            bool restart = false;
            try
            {
                TimeSpan delay = TimeSpan.Zero;
                while (true)
                {
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    }
                    lock (m_deferredReferenceDrainLock)
                    {
                        // This pass covers every request made before it starts.
                        m_deferredReferenceDrainRequested = false;
                    }
                    DeferredReferenceDrainOutcome outcome =
                        await ApplyDeferredReferenceChangesAsync(cancellationToken).ConfigureAwait(false);
                    lock (m_deferredReferenceDrainLock)
                    {
                        if (m_deferredReferenceDrainStopped ||
                            (m_deferredReferencePrunes.IsEmpty &&
                                m_deferredServingRemovals.IsEmpty &&
                                m_deferredTypeRemovals.IsEmpty) ||
                            (outcome == DeferredReferenceDrainOutcome.Faulted && !m_deferredReferenceDrainRequested))
                        {
                            m_deferredReferenceDrainScheduled = false;
                            m_deferredReferenceDrainRequested = false;
                            scheduled = false;
                            return;
                        }
                    }
                    delay = outcome == DeferredReferenceDrainOutcome.Reserved
                        ? TimeSpan.FromMilliseconds(Math.Min(
                            Math.Max(delay.TotalMilliseconds * 2, kDeferredReferenceRetryDelayMs),
                            kDeferredReferenceMaxRetryDelayMs))
                        : TimeSpan.Zero;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.DeferredReferenceRemovalFailed(ex);
            }
            finally
            {
                if (scheduled)
                {
                    lock (m_deferredReferenceDrainLock)
                    {
                        m_deferredReferenceDrainScheduled = false;
                        restart = m_deferredReferenceDrainRequested && !m_deferredReferenceDrainStopped;
                        m_deferredReferenceDrainRequested = false;
                    }
                    if (restart)
                    {
                        ScheduleDeferredReferenceDrain();
                    }
                }
            }
        }

        /// <summary>
        /// Applies queued contribution pruning and retries the queued serving removals.
        /// </summary>
        /// <remarks>
        /// Pruning and type removals run under mutation admission. The serving removals invoke the source owners'
        /// released <see cref="IAsyncNodeManager.DeleteReferenceAsync"/> callbacks, which can re-enter context-free
        /// and wait for admission, so they are retried after admission is released, like the unadmitted deletion
        /// path. A source reserved by a pending publication rejects the removal and it stays queued.
        /// </remarks>
        /// <param name="cancellationToken">Cancelled when the node managers are disposed.</param>
        /// <returns>Whether every queued removal completed, or why some remain queued.</returns>
        private async Task<DeferredReferenceDrainOutcome> ApplyDeferredReferenceChangesAsync(
            CancellationToken cancellationToken)
        {
            var outcome = DeferredReferenceDrainOutcome.Completed;
            var removals = new List<DeferredServingRemoval>();
            using (await AcquireDynamicMutationAdmissionAsync(null, cancellationToken).ConfigureAwait(false))
            {
                ApplyDeferredReferencePrunes();
                if (m_deferredServingRemovals.IsEmpty && m_deferredTypeRemovals.IsEmpty)
                {
                    return DeferredReferenceDrainOutcome.Completed;
                }
                var retainedTypes = new List<DeferredTypeRemoval>();
                try
                {
                    while (m_deferredTypeRemovals.TryDequeue(out DeferredTypeRemoval? typeRemoval))
                    {
                        bool completed = false;
                        try
                        {
                            if (!Server.TypeTree.TryRemoveRegistration(
                                typeRemoval.TypeId, typeRemoval.RegistrationVersion))
                            {
                                retainedTypes.Add(typeRemoval);
                                outcome = DeferredReferenceDrainOutcome.Reserved;
                            }
                            completed = true;
                        }
                        finally
                        {
                            if (!completed)
                            {
                                m_deferredTypeRemovals.Enqueue(typeRemoval);
                            }
                        }
                    }
                }
                finally
                {
                    foreach (DeferredTypeRemoval typeRemoval in retainedTypes)
                    {
                        m_deferredTypeRemovals.Enqueue(typeRemoval);
                    }
                }
                while (m_deferredServingRemovals.TryDequeue(out DeferredServingRemoval? removal))
                {
                    removals.Add(removal);
                }
            }

            var retained = new List<DeferredServingRemoval>();
            int next = 0;
            try
            {
                for (; next < removals.Count; next++)
                {
                    (DeferredServingRemoval? remaining, bool faulted) =
                        await RetryDeferredServingRemovalAsync(removals[next], cancellationToken).ConfigureAwait(false);
                    if (remaining is not null)
                    {
                        retained.Add(remaining);
                        if (faulted)
                        {
                            outcome = DeferredReferenceDrainOutcome.Faulted;
                        }
                        else if (outcome == DeferredReferenceDrainOutcome.Completed)
                        {
                            outcome = DeferredReferenceDrainOutcome.Reserved;
                        }
                    }
                }
            }
            finally
            {
                foreach (DeferredServingRemoval removal in retained)
                {
                    m_deferredServingRemovals.Enqueue(removal);
                }
                for (; next < removals.Count; next++)
                {
                    m_deferredServingRemovals.Enqueue(removals[next]);
                }
            }
            return outcome;
        }

        /// <summary>
        /// Retries one queued serving removal and returns the part that must stay queued.
        /// </summary>
        /// <remarks>
        /// A reference is skipped when its target is no longer the node incarnation it was queued for:
        /// the owner holds a different node under the identifier, a removed root notifier was registered
        /// again, a deleted target was added again, or the identifier now routes to another resource.
        /// </remarks>
        /// <param name="removal">The queued removal.</param>
        /// <param name="cancellationToken">Cancelled when the node managers are disposed.</param>
        /// <returns>The references to keep queued and whether a failure other than a reservation occurred.</returns>
        private async ValueTask<(DeferredServingRemoval? Remaining, bool Faulted)> RetryDeferredServingRemovalAsync(
            DeferredServingRemoval removal,
            CancellationToken cancellationToken)
        {
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.DeleteReferences, RequestLifetime.None);
            context.PinRouting(m_nodeManagers);
            NodeManagerRoutingTable.RoutingSnapshot view = context.RoutingSnapshot!;
            Dictionary<LocalReference, List<DeferredServingReference>> groups =
                GroupServingReferences(removal.References);
            foreach (List<DeferredServingReference> group in groups.Values)
            {
                DeferredServingReference captured = group[0];
                if (captured.LegacyGroup)
                {
                    continue;
                }
                foreach (IAsyncNodeManager source in GetReferenceSourceOwners(view, captured.Reference.SourceId))
                {
                    NodeManagerGeneration generation = view.GetGeneration(source);
                    if (NodeManagerServiceDispatcher.CanDispatchTo(view, source, null) &&
                        !group.Exists(candidate =>
                            ReferenceEquals(candidate.Source, source) &&
                            ReferenceEquals(candidate.Generation, generation)))
                    {
                        var addition = new DeferredServingReference(
                            captured.Reference, captured.Target, source, generation);
                        group.Add(addition);
                        removal.References.Add(addition);
                    }
                }
            }
            try
            {
                await ConfigureLegacyReferenceSourcesAsync(context, removal.References, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (NodeReferencesReservedException)
            {
                return (removal, false);
            }
            catch (Exception ex) when (
                ex is not OutOfMemoryException &&
                !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                m_logger.DeferredReferenceRemovalFailed(ex);
                return (removal, true);
            }
            IAsyncNodeManager ownerIdentity = GetReferenceOwnerIdentity(removal.Owner);
            bool faulted = false;
            foreach (DeferredServingReference pending in removal.References)
            {
                if (pending.Completed)
                {
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await RemoveServingReferenceAsync(
                        context, removal.Owner, ownerIdentity, pending, cancellationToken).ConfigureAwait(false);
                    pending.Completed = true;
                }
                catch (NodeReferencesReservedException)
                {
                    pending.Completed = false;
                }
                catch (Exception ex) when (
                    ex is not OutOfMemoryException &&
                    !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    m_logger.DeferredReferenceRemovalFailed(ex);
                    faulted = true;
                }
            }
            return (removal.References.All(reference => reference.Completed) ? null : removal, faulted);
        }

        /// <summary>
        /// Retains first-owner routing when a source exposes an opaque handle.
        /// </summary>
        private static async ValueTask ConfigureLegacyReferenceSourcesAsync(
            OperationContext context,
            List<DeferredServingReference> references,
            CancellationToken cancellationToken)
        {
            NodeManagerRoutingTable.RoutingSnapshot view = context.RoutingSnapshot!;
            Dictionary<LocalReference, List<DeferredServingReference>> groups = GroupServingReferences(references);
            foreach (List<DeferredServingReference> group in groups.Values)
            {
                if (group[0].LegacyGroup)
                {
                    continue;
                }
                DeferredServingReference? first = null;
                bool opaque = false;
                foreach (DeferredServingReference candidate in group)
                {
                    if (!Array.Exists(view.VisibleNodeManagers, manager => ReferenceEquals(manager, candidate.Source)) ||
                        !ReferenceEquals(view.GetGeneration(candidate.Source), candidate.Generation) ||
                        !NodeManagerServiceDispatcher.CanDispatchTo(view, candidate.Source, null))
                    {
                        continue;
                    }
                    if (!candidate.Generation.Gate.TryEnter(out int slot))
                    {
                        throw new InvalidOperationException("A reference source retired during discovery.");
                    }
                    try
                    {
                        object? handle = await candidate.Source.GetManagerHandleAsync(
                            candidate.Reference.SourceId, cancellationToken).ConfigureAwait(false);
                        if (handle is null)
                        {
                            continue;
                        }
                        first ??= candidate;
                        if (handle is not NodeHandle { Validated: true, Node: not null })
                        {
                            opaque = true;
                            break;
                        }
                    }
                    finally
                    {
                        candidate.Generation.Gate.Exit(slot);
                    }
                }
                if (opaque && first is not null)
                {
                    foreach (DeferredServingReference candidate in group)
                    {
                        candidate.LegacyGroup = true;
                        candidate.UseLegacyRouting = ReferenceEquals(candidate, first);
                        if (!candidate.UseLegacyRouting)
                        {
                            candidate.Completed = true;
                            candidate.RecheckAfterPublication = false;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Groups source work by the captured reference instance.
        /// </summary>
        private static Dictionary<LocalReference, List<DeferredServingReference>> GroupServingReferences(
            List<DeferredServingReference> references)
        {
            var groups = new Dictionary<LocalReference, List<DeferredServingReference>>(RefEqualityComparer.Default);
            foreach (DeferredServingReference reference in references)
            {
                if (!groups.TryGetValue(reference.Reference, out List<DeferredServingReference>? group))
                {
                    groups.Add(reference.Reference, group = []);
                }
                group.Add(reference);
            }
            return groups;
        }

        /// <summary>
        /// Removes a reference through the exact source facade captured for the removal.
        /// </summary>
        /// <returns>False when an absent source may need to be checked after publication.</returns>
        private async ValueTask<bool> RemoveServingReferenceAsync(
            OperationContext context,
            AsyncCustomNodeManager owner,
            IAsyncNodeManager ownerIdentity,
            DeferredServingReference pending,
            CancellationToken cancellationToken)
        {
            NodeManagerRoutingTable.RoutingSnapshot view = context.RoutingSnapshot!;
            if (pending.UseLegacyRouting)
            {
                if (!await IsDeferredServingTargetCurrentAsync(
                    context, owner, ownerIdentity, pending, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
                LocalReference reference = pending.Reference;
                (object? handle, IAsyncNodeManager? source) = await m_serviceDispatch.GetManagerHandleAsync(
                    context, reference.SourceId, cancellationToken).ConfigureAwait(false);
                if (handle is null || source is null)
                {
                    return false;
                }
                ServiceResult result = await source.DeleteReferenceAsync(
                    handle,
                    reference.ReferenceTypeId,
                    reference.IsInverse,
                    reference.TargetId,
                    false,
                    cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result))
                {
                    throw new ServiceResultException(result);
                }
                return true;
            }
            if (!Array.Exists(view.VisibleNodeManagers, manager => ReferenceEquals(manager, pending.Source)) ||
                !ReferenceEquals(view.GetGeneration(pending.Source), pending.Generation))
            {
                return true;
            }
            if (!pending.Generation.Gate.TryEnter(out int slot))
            {
                throw new InvalidOperationException("The reference source retired during removal.");
            }
            try
            {
                if (!await IsDeferredServingTargetCurrentAsync(
                        context, owner, ownerIdentity, pending, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }

                LocalReference reference = pending.Reference;
                object? handle = await pending.Source.GetManagerHandleAsync(reference.SourceId, cancellationToken)
                    .ConfigureAwait(false);
                if (handle is null)
                {
                    return false;
                }
                if (pending.SourceHandle is null)
                {
                    pending.SourceHandle = handle;
                    pending.SourceNode = handle is NodeHandle { Validated: true, Node: { } node } ? node : null;
                }
                else if (pending.SourceNode is { } captured &&
                    (handle is not NodeHandle { Validated: true, Node: { } current } ||
                        !ReferenceEquals(captured, current)))
                {
                    return true;
                }
                if (!await IsDeferredServingTargetCurrentAsync(
                        context, owner, ownerIdentity, pending, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
                if (pending.SourceNode is { } source &&
                    !source.ReferenceExists(reference.ReferenceTypeId, reference.IsInverse, reference.TargetId))
                {
                    return false;
                }

                try
                {
                    ServiceResult result = await pending.Source.DeleteReferenceAsync(
                        pending.SourceHandle ?? handle,
                        reference.ReferenceTypeId,
                        reference.IsInverse,
                        reference.TargetId,
                        false,
                        cancellationToken).ConfigureAwait(false);
                    if (ServiceResult.IsBad(result))
                    {
                        throw new ServiceResultException(result);
                    }
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    try
                    {
                        await RestoreReplacementReferenceAsync(owner, pending).ConfigureAwait(false);
                    }
                    catch (Exception restoration) when (restoration is not OutOfMemoryException)
                    {
                        throw new AggregateException(
                            "Reference removal and replacement restoration both failed.", failure, restoration);
                    }
                    throw;
                }
                await RestoreReplacementReferenceAsync(owner, pending).ConfigureAwait(false);
                return true;
            }
            finally
            {
                pending.Generation.Gate.Exit(slot);
            }
        }

        /// <summary>
        /// Restores a replacement's reciprocal reference if it was added during a removal callback.
        /// </summary>
        private async ValueTask RestoreReplacementReferenceAsync(
            AsyncCustomNodeManager owner,
            DeferredServingReference pending)
        {
            LocalReference reference = pending.Reference;
            if (reference.DeletedTarget is not { } deleted)
            {
                return;
            }
            await RestoreReplacementReferenceAsync(
                owner, deleted, reference, pending.Source, pending.SourceNode).ConfigureAwait(false);
        }

        /// <summary>
        /// Restores a replacement's source reference after a callback removed it.
        /// </summary>
        private async ValueTask RestoreReplacementReferenceAsync(
            AsyncCustomNodeManager owner,
            NodeState deleted,
            LocalReference reference,
            IAsyncNodeManager sourceOwner,
            NodeState? source)
        {
            bool replacementOwnsReference = ReplacementOwnsReference(owner, deleted, reference);
            bool currentContributionOwnsReference =
                ReferenceEquals(owner.Find(reference.TargetId), deleted) &&
                deleted.ReferenceExists(
                    reference.ReferenceTypeId, !reference.IsInverse, reference.SourceId) &&
                HasReferenceContribution(reference);
            if (!replacementOwnsReference && !currentContributionOwnsReference)
            {
                return;
            }
            if (source is not null)
            {
                object? current = await sourceOwner.GetManagerHandleAsync(reference.SourceId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (current is not NodeHandle { Validated: true, Node: { } currentNode } ||
                    !ReferenceEquals(currentNode, source) ||
                    source.ReferenceExists(reference.ReferenceTypeId, reference.IsInverse, reference.TargetId))
                {
                    return;
                }
            }
            await sourceOwner.AddReferencesAsync(
                CreateReferenceAddition(reference), CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks whether a queued removal still targets the node incarnation it was queued for.
        /// </summary>
        private async ValueTask<bool> IsDeferredServingTargetCurrentAsync(
            OperationContext context,
            AsyncCustomNodeManager owner,
            IAsyncNodeManager ownerIdentity,
            DeferredServingReference pending,
            CancellationToken cancellationToken)
        {
            LocalReference reference = pending.Reference;
            if (!ReferenceEquals(owner.Find(reference.TargetId), pending.Target))
            {
                return false;
            }
            if (pending.Target is not null &&
                reference.SourceId == ObjectIds.Server &&
                reference.ReferenceTypeId == ReferenceTypeIds.HasNotifier &&
                !reference.IsInverse &&
                owner.IsCurrentRootNotifier(pending.Target))
            {
                return false;
            }
            (object? targetHandle, IAsyncNodeManager? targetManager) =
                await m_serviceDispatch.GetManagerHandleAsync(context, reference.TargetId, cancellationToken)
                    .ConfigureAwait(false);
            if (pending.Target is null)
            {
                return targetHandle is null;
            }
            return targetHandle is not null &&
                ReferenceEquals(GetReferenceOwnerIdentity(targetManager!), ownerIdentity);
        }

        /// <summary>
        /// Contribution pruning queued by a deletion that could not enter mutation admission.
        /// </summary>
        /// <remarks>
        /// The entry refers to the exact registered facade weakly, so a queued entry never keeps a retired
        /// facade or its resource alive. A registered facade is held strongly by its contribution.
        /// </remarks>
        private sealed class DeferredReferencePrune
        {
            /// <summary>
            /// Creates an entry for the facade that registered the deleted references.
            /// </summary>
            /// <param name="facade">The registered facade, or null when the owner has none.</param>
            /// <param name="staging">The server that captured the contribution, if any.</param>
            /// <param name="references">A copy of the deleted references.</param>
            public DeferredReferencePrune(
                IAsyncNodeManager? facade,
                ChangePreparer.StagingServer? staging,
                List<LocalReference> references)
            {
                m_facade = facade is null ? null : new WeakReference<IAsyncNodeManager>(facade);
                m_staging = staging is null ? null : new WeakReference<ChangePreparer.StagingServer>(staging);
                References = references;
            }

            /// <summary>
            /// Gets the deleted references to prune from the contribution.
            /// </summary>
            public List<LocalReference> References { get; }

            /// <summary>
            /// Gets the registered facade if it is still alive.
            /// </summary>
            public bool TryGetFacade([NotNullWhen(true)] out IAsyncNodeManager? facade)
            {
                facade = null;
                return m_facade?.TryGetTarget(out facade) == true;
            }

            /// <summary>
            /// Discards captured references after their registered contribution is pruned.
            /// </summary>
            public void DiscardCapturedReferences()
            {
                if (m_staging?.TryGetTarget(out ChangePreparer.StagingServer? staging) == true)
                {
                    staging.DiscardCapturedReferences(References);
                }
            }

            /// <summary>
            /// Marks the entry as applied or dropped unless the deleting flow withdrew it first.
            /// </summary>
            /// <returns>True when this call settled the entry.</returns>
            public bool TryComplete()
            {
                return Interlocked.CompareExchange(ref m_state, kCompleted, kPending) == kPending;
            }

            /// <summary>
            /// Withdraws the entry after a failed removal unless it was already applied or dropped.
            /// </summary>
            /// <returns>True when the contribution stays registered.</returns>
            public bool TryWithdraw()
            {
                return Interlocked.CompareExchange(ref m_state, kWithdrawn, kPending) == kPending;
            }

            private const int kPending = 0;
            private const int kCompleted = 1;
            private const int kWithdrawn = 2;
            private readonly WeakReference<IAsyncNodeManager>? m_facade;
            private readonly WeakReference<ChangePreparer.StagingServer>? m_staging;
            private int m_state;
        }

        /// <summary>
        /// Serving removals that must be retried after a pending publication or a failed retry.
        /// </summary>
        /// <param name="Owner">The manager whose deleted nodes the references target.</param>
        /// <param name="References">The references to remove with their captured targets.</param>
        private sealed record DeferredServingRemoval(
            AsyncCustomNodeManager Owner,
            List<DeferredServingReference> References);

        /// <summary>
        /// A serving removal bound to its source generation and target incarnation.
        /// </summary>
        private sealed class DeferredServingReference(
            LocalReference reference,
            NodeState? target,
            IAsyncNodeManager source,
            NodeManagerGeneration generation)
        {
            /// <summary>
            /// Gets the reference to remove.
            /// </summary>
            public LocalReference Reference { get; } = reference;

            /// <summary>
            /// Gets the owner's target when queued, or null when it was deleted.
            /// </summary>
            public NodeState? Target { get; } = target;

            /// <summary>
            /// Gets the exact source facade.
            /// </summary>
            public IAsyncNodeManager Source { get; } = source;

            /// <summary>
            /// Gets the source generation captured by the routing view.
            /// </summary>
            public NodeManagerGeneration Generation { get; } = generation;

            /// <summary>
            /// Gets or sets the source handle captured before the first removal attempt.
            /// </summary>
            public object? SourceHandle { get; set; }

            /// <summary>
            /// Gets or sets the physical source node, when exposed by the handle.
            /// </summary>
            public NodeState? SourceNode { get; set; }

            /// <summary>
            /// Gets or sets whether this source has completed its removal.
            /// </summary>
            public bool Completed { get; set; }

            /// <summary>
            /// Gets or sets whether an absent source needs checking after publication.
            /// </summary>
            public bool RecheckAfterPublication { get; set; }

            /// <summary>
            /// Gets or sets whether this reference uses the opaque-owner routing path.
            /// </summary>
            public bool LegacyGroup { get; set; }

            /// <summary>
            /// Gets or sets whether this entry performs the legacy first-owner removal.
            /// </summary>
            public bool UseLegacyRouting { get; set; }
        }

        /// <summary>
        /// Identifies a captured type registration without retaining its node manager.
        /// </summary>
        private sealed record DeferredTypeRemoval(NodeId TypeId, long RegistrationVersion);

        /// <summary>
        /// Describes the result of one deferred deletion pass.
        /// </summary>
        private enum DeferredReferenceDrainOutcome
        {
            /// <summary>Every queued removal completed or was skipped.</summary>
            Completed,

            /// <summary>A reserved source node rejected at least one removal.</summary>
            Reserved,

            /// <summary>At least one removal failed for another reason.</summary>
            Faulted
        }

        /// <summary>
        /// Removes deleted references from a registered owner's contributions without mutating the published copy.
        /// </summary>
        private void PruneDynamicExternalReferences(
            IAsyncNodeManager registeredOwner,
            List<LocalReference> referencesToRemove)
        {
            if (!m_dynamicExternalReferences.TryGetValue(
                registeredOwner, out Dictionary<NodeId, IList<IReference>>? contributed))
            {
                return;
            }
            var removed = new Dictionary<
                (NodeId SourceId, NodeId ReferenceTypeId, bool IsInverse, NodeId TargetId),
                List<LocalReference>>();
            foreach (LocalReference reference in referencesToRemove)
            {
                var key = (reference.SourceId, reference.ReferenceTypeId, reference.IsInverse, reference.TargetId);
                if (!removed.TryGetValue(key, out List<LocalReference>? matches))
                {
                    removed.Add(key, matches = []);
                }
                matches.Add(reference);
            }

            var remaining = new Dictionary<NodeId, IList<IReference>>(contributed.Count);
            bool changed = false;
            foreach (KeyValuePair<NodeId, IList<IReference>> source in contributed)
            {
                var retained = new List<IReference>(source.Value.Count);
                foreach (IReference reference in source.Value)
                {
                    if (!reference.TargetId.IsAbsolute &&
                        removed.TryGetValue(
                            (source.Key, reference.ReferenceTypeId, reference.IsInverse,
                                (NodeId)reference.TargetId),
                            out List<LocalReference>? matches) &&
                        matches.Exists(removedReference =>
                            removedReference.DeletedTarget is null ||
                            reference is not OwnedExternalReference owned ||
                            ReferenceEquals(removedReference.DeletedTarget, owned.TargetNode)))
                    {
                        changed = true;
                    }
                    else
                    {
                        retained.Add(reference);
                    }
                }
                remaining.Add(source.Key, retained);
            }
            if (changed)
            {
                m_dynamicExternalReferences =
                    new Dictionary<IAsyncNodeManager, Dictionary<NodeId, IList<IReference>>>(
                        m_dynamicExternalReferences, RefEqualityComparer.Default)
                    {
                        [registeredOwner] = remaining
                    };
            }
        }

        /// <summary>
        /// Publishes a current root's Server reference under address-space mutation admission.
        /// </summary>
        internal async ValueTask<bool> PublishManagedRootNotifierReferenceAsync(
            AsyncCustomNodeManager owner,
            IAsyncNodeManager registeredFacade,
            NodeState notifier,
            CancellationToken cancellationToken)
        {
            using (await AcquireDynamicMutationAdmissionAsync(null, cancellationToken).ConfigureAwait(false))
            {
                if (!IsPublishedNodeManager(registeredFacade) || !owner.IsCurrentRootNotifier(notifier))
                {
                    return false;
                }
                if (Server.ServerObject?.ReferenceExists(
                    ReferenceTypeIds.HasNotifier, false, notifier.NodeId) == true)
                {
                    return true;
                }

                await AddReferencesAsync(
                    ObjectIds.Server,
                    [
                        new ReferenceNode
                        {
                            ReferenceTypeId = ReferenceTypeIds.HasNotifier,
                            IsInverse = false,
                            TargetId = notifier.NodeId
                        }
                    ],
                    cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        /// <summary>
        /// Removes a withdrawn private root reference without disturbing another published owner.
        /// </summary>
        internal async ValueTask RemoveWithdrawnRootNotifierReferenceAsync(
            AsyncCustomNodeManager owner,
            IAsyncNodeManager registeredFacade,
            NodeId notifierId,
            CancellationToken cancellationToken)
        {
            using (INodeManagerBatchAdmission admission = await AcquireDynamicMutationAdmissionAsync(
                null, cancellationToken).ConfigureAwait(false))
            {
                ApplyDeferredReferencePrunes();
                if (!IsPublishedNodeManager(registeredFacade) || owner.IsRootNotifier(notifierId) ||
                    HasOtherRootNotifierContribution(registeredFacade, notifierId))
                {
                    return;
                }

                (object? handle, IAsyncNodeManager? currentOwner) =
                    await LookupManagerHandleAsync(notifierId, cancellationToken).ConfigureAwait(false);
                if ((handle is not null && !ReferenceEquals(currentOwner, registeredFacade)) ||
                    owner.IsRootNotifier(notifierId) ||
                    Server.ServerObject?.ReferenceExists(
                        ReferenceTypeIds.HasNotifier, false, notifierId) != true)
                {
                    return;
                }
                // The removal borrows this flow's admission explicitly instead of deferring behind it.
                var permit = new NodeManagerCallbackPermit(GetAdmissionCapabilities(admission));
                try
                {
                    await RemoveManagedNodeReferencesAsync(
                        owner,
                        [new LocalReference(ObjectIds.Server, ReferenceTypeIds.HasNotifier, false, notifierId)],
                        permit,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await permit.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Checks whether another contribution still owns the Server reference.
        /// </summary>
        private bool HasOtherRootNotifierContribution(IAsyncNodeManager registeredFacade, NodeId notifierId)
        {
            if (ContainsRootNotifierContribution(m_foundationExternalReferences, notifierId))
            {
                return true;
            }
            foreach (KeyValuePair<IAsyncNodeManager, Dictionary<NodeId, IList<IReference>>> contribution in
                m_dynamicExternalReferences)
            {
                if (!ReferenceEquals(contribution.Key, registeredFacade) &&
                    ContainsRootNotifierContribution(contribution.Value, notifierId))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Finds a Server-object notifier reference in a contribution set.
        /// </summary>
        private static bool ContainsRootNotifierContribution(
            Dictionary<NodeId, IList<IReference>>? contributions,
            NodeId notifierId)
        {
            if (contributions is null ||
                !contributions.TryGetValue(ObjectIds.Server, out IList<IReference>? references))
            {
                return false;
            }
            foreach (IReference reference in references)
            {
                if (reference.ReferenceTypeId == ReferenceTypeIds.HasNotifier &&
                    !reference.IsInverse &&
                    !reference.TargetId.IsAbsolute &&
                    (NodeId)reference.TargetId == notifierId)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Gets whether the exact candidate facade appears in the published routing view.
        /// </summary>
        internal bool IsPublishedNodeManager(IAsyncNodeManager nodeManager)
        {
            NodeManagerRoutingTable.RoutingSnapshot snapshot = m_nodeManagers.Revision;
            foreach (IAsyncNodeManager published in snapshot.VisibleNodeManagers)
            {
                if (ReferenceEquals(published, nodeManager))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Resolves a root's published owner while preserving exact prepared-facade ownership.
        /// </summary>
        internal IAsyncNodeManager? GetPublishedRootNotifierOwner(AsyncCustomNodeManager owner)
        {
            NodeManagerRoutingTable.RoutingSnapshot snapshot = m_nodeManagers.Revision;
            ChangePreparer.StagingServer? staging = ChangePreparer.GetServer(owner);
            if (staging is not null)
            {
                IAsyncNodeManager? registeredFacade = staging.RegisteredFacade;
                foreach (IAsyncNodeManager published in snapshot.VisibleNodeManagers)
                {
                    if (ReferenceEquals(published, registeredFacade))
                    {
                        return published;
                    }
                }
                return null;
            }

            IAsyncNodeManager identity = GetReferenceOwnerIdentity(owner);
            IAsyncNodeManager? registered = null;
            foreach (IAsyncNodeManager published in snapshot.VisibleNodeManagers)
            {
                if (!ReferenceEquals(GetReferenceOwnerIdentity(published), identity))
                {
                    continue;
                }
                if (registered is not null)
                {
                    throw new InvalidOperationException(
                        "More than one published NodeManager facade owns the root-notifier resource.");
                }
                registered = published;
            }
            return registered;
        }

        /// <summary>
        /// Resolves the resource behind a registered facade for reference cleanup.
        /// </summary>
        internal static IAsyncNodeManager GetReferenceOwnerIdentity(IAsyncNodeManager manager)
        {
            IAsyncNodeManager identity = NodeManagerGenerationRegistry.GetIdentity(manager);
            return identity.SyncNodeManager is SyncNodeManagerAdapter synchronous
                ? NodeManagerGenerationRegistry.GetIdentity(synchronous.AsyncNodeManager)
                : identity;
        }

        async ValueTask IDynamicNodeManagerHost.AbortAsync(
            PreparedNodeManager prepared,
            CancellationToken ct)
        {
            if (prepared is null)
            {
                throw new ArgumentNullException(nameof(prepared));
            }
            if (m_nodeManagers.Contains(prepared.NodeManager))
            {
                throw new InvalidOperationException("A serving NodeManager cannot be aborted.");
            }
            if (!prepared.TryBeginAbort())
            {
                return;
            }
            if (ChangePreparer.GetServer(prepared.NodeManager)?.IsStaging != true)
            {
                m_nodeManagers.RemoveNamespaceManager(prepared.NodeManager);
            }
            SetPreparing(prepared.NodeManager, preparing: false);

            try
            {
                await ((IDynamicNodeManagerHost)this)
                    .DestroyAddressSpaceAsync(prepared.NodeManager, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (prepared.Generation.Gate.State == NodeManagerGenerationState.Prepared)
                {
                    prepared.Generation.Gate.Abort();
                }
                ((IDynamicNodeManagerHost)this).Release(
                    prepared.NodeManager);
            }
        }

        void IDynamicNodeManagerHost.Release(IAsyncNodeManager nodeManager)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            if (m_dynamicExternalReferences.ContainsKey(nodeManager))
            {
                var remaining =
                    new Dictionary<IAsyncNodeManager, Dictionary<NodeId, IList<IReference>>>(
                        m_dynamicExternalReferences, RefEqualityComparer.Default);
                remaining.Remove(nodeManager);
                m_dynamicExternalReferences = remaining;
                m_nodeManagers.Remove(nodeManager);
            }
        }

        void IDynamicNodeManagerHost.SetRetiredGenerationDrainObserver(Action? observer)
        {
            m_retiredGenerationDrainObserver = observer;
        }

        /// <summary>
        /// Signals the lifecycle drain observer that a retired generation may have released
        /// its last monitored item. Service dispatch calls this instead of touching the
        /// lifecycle-owned observer field directly.
        /// </summary>
        internal void NotifyRetiredGenerationDrainObserver()
        {
            m_retiredGenerationDrainObserver?.Invoke();
        }

        async ValueTask IDynamicNodeManagerHost
            .FinalizeRetiredGenerationNotificationsAsync(
                IAsyncNodeManager nodeManager,
                CancellationToken ct)
        {
            await FinalizeRetiredGenerationNotificationsAsync(nodeManager, ct)
                .ConfigureAwait(false);
        }

        private async ValueTask FinalizeRetiredGenerationNotificationsAsync(
            IAsyncNodeManager nodeManager,
            CancellationToken ct)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            NodeManagerGeneration generation = Generations.GetOrCreate(nodeManager);
            if (generation.Gate.State == NodeManagerGenerationState.Prepared)
            {
                generation.Gate.Abort();
            }
            else
            {
                generation.Gate.Retire();
            }
            await generation.Gate.WaitForDrainAsync().WaitAsync(ct).ConfigureAwait(false);
            await GenerationReconciler.ReleaseRetiredEventsAsync(generation, ct).ConfigureAwait(false);
        }

        private NotificationDispatchLease[] GetSessionNotificationDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers)
        {
            return GetActiveNotificationDispatches(activeNodeManagers, []);
        }

        /// <summary>
        /// Acquires generation admissions for all-events callbacks on currently serving managers only.
        /// </summary>
        /// <param name="activeNodeManagers">The managers captured by the operation's routing view.</param>
        internal NotificationDispatchLease[] GetAllEventNotificationDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers)
        {
            return GetActiveNotificationDispatches(activeNodeManagers, []);
        }

        /// <summary>
        /// Acquires generation admissions for condition refresh on currently serving managers only.
        /// </summary>
        /// <param name="activeNodeManagers">The managers captured by the operation's routing view.</param>
        /// <param name="monitoredItems">The monitored items included in the operation.</param>
        internal NotificationDispatchLease[] GetConditionRefreshDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers,
            IList<IEventMonitoredItem> monitoredItems)
        {
            return GetActiveNotificationDispatches(activeNodeManagers, [.. monitoredItems]);
        }

        /// <summary>
        /// Acquires generation admissions for all-events unsubscribe on currently serving managers.
        /// Retiring generations are handled separately through their exact event binding records.
        /// </summary>
        internal NotificationDispatchLease[] GetAllEventUnsubscribeDispatches()
        {
            return GetActiveNotificationDispatches([.. m_nodeManagers], []);
        }

        private NotificationDispatchLease[] GetActiveNotificationDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers,
            IEventMonitoredItem[] monitoredItems)
        {
            var dispatches = new List<NotificationDispatchLease>(activeNodeManagers.Count);
            NodeManagerRoutingTable.RoutingSnapshot revision = m_nodeManagers.Revision;
            try
            {
                foreach (IAsyncNodeManager nodeManager in activeNodeManagers)
                {
                    if (revision.TryGetGeneration(nodeManager, out NodeManagerGeneration? generation) &&
                        generation!.Gate.TryEnter(out int slot))
                    {
                        var dispatch = new NotificationDispatchLease(
                            this, nodeManager, generation, monitoredItems, slot);
                        try
                        {
                            dispatches.Add(dispatch);
                        }
                        catch
                        {
                            dispatch.Dispose();
                            throw;
                        }
                    }
                }
                return [.. dispatches];
            }
            catch
            {
                DisposeNotificationDispatches(dispatches);
                throw;
            }
        }

        /// <summary>
        /// Releases all notification dispatch leases in the supplied collection.
        /// </summary>
        /// <param name="dispatches">The notification dispatch leases associated with the operation.</param>
        internal static void DisposeNotificationDispatches(
            IReadOnlyList<NotificationDispatchLease> dispatches)
        {
            foreach (NotificationDispatchLease dispatch in dispatches)
            {
                dispatch.Dispose();
            }
        }

        /// <inheritdoc/>
        ValueTask IDynamicNodeManagerHost.ResolveUnresolvedSourcesAsync(
            IAsyncNodeManager nodeManager,
            IReadOnlyCollection<NodeId>? nodeIds,
            CancellationToken cancellationToken)
        {
            if (!Server.IsRunning ||
                GetLiveGeneration(nodeManager) is not { } generation)
            {
                return default;
            }
            return ResolveUnresolvedSourcesAsync(generation, nodeIds, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask IDynamicNodeManagerHost.ResolvePublishedSourcesAsync(
            NodeManagerGeneration generation,
            CancellationToken cancellationToken)
        {
            return ReferenceEquals(GetLiveGeneration(generation.NodeManager), generation)
                ? ResolveUnresolvedSourcesAsync(generation, null, cancellationToken)
                : default;
        }

        private async ValueTask ResolveUnresolvedSourcesAsync(
            NodeManagerGeneration generation,
            IReadOnlyCollection<NodeId>? nodeIds,
            CancellationToken cancellationToken)
        {
            await ResolveMonitoredItemSourcesAsync(
                generation.NodeManager,
                GetUnresolvedMonitoredItems(generation.Slot, nodeIds),
                unresolvedOnly: false,
                generation,
                cancellationToken).ConfigureAwait(false);
            if (Generations.TryGetOwnerlessSlot(out NodeManagerSlot? ownerless))
            {
                await ResolveMonitoredItemSourcesAsync(
                    generation.NodeManager,
                    GetUnresolvedMonitoredItems(ownerless, nodeIds),
                    unresolvedOnly: true,
                    generation,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Selects unresolved items owned by the specified stable slot.
        /// </summary>
        /// <param name="slot">The stable slot that owns the unresolved items.</param>
        /// <param name="nodeIds">The nodes being added, or null to check every unresolved item.</param>
        /// <returns>A stable item snapshot, without inspecting unrelated subscriptions or other servers.</returns>
        private static IMonitoredItem[] GetUnresolvedMonitoredItems(
            NodeManagerSlot slot,
            IReadOnlyCollection<NodeId>? nodeIds)
        {
            if (slot.UnresolvedItems.IsEmpty || nodeIds is { Count: 0 })
            {
                return [];
            }
            KeyValuePair<IMonitoredItem, ISubscription>[] items = slot.UnresolvedItems.ToArray();
            if (nodeIds is null)
            {
                return [.. items.Select(entry => entry.Key)];
            }
            var requestedNodes = new HashSet<NodeId>(nodeIds, NodeIdComparer.Default);
            return [.. items.Where(entry => requestedNodes.Contains(entry.Key.NodeId)).Select(entry => entry.Key)];
        }

        /// <summary>
        /// Detaches monitored items from their current owners and recovers them on the visible node manager.
        /// </summary>
        /// <param name="nodeManager">The node manager associated with the operation.</param>
        /// <param name="monitoredItems">The monitored items included in the operation.</param>
        /// <param name="cancellationToken">The token used to cancel the operation.</param>
        internal ValueTask ResolveMonitoredItemSourcesAsync(
            IAsyncNodeManager nodeManager,
            IReadOnlyList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return ResolveMonitoredItemSourcesAsync(
                nodeManager, monitoredItems, unresolvedOnly: false, expectedGeneration: null, cancellationToken);
        }

        /// <summary>
        /// Resolves sources without detaching items that were rebound after an ownerless snapshot.
        /// </summary>
        /// <param name="nodeManager">The node manager associated with the operation.</param>
        /// <param name="monitoredItems">The monitored items included in the operation.</param>
        /// <param name="unresolvedOnly">Whether to skip items rebound since the recovery snapshot was taken.</param>
        /// <param name="expectedGeneration">The exact target when recovering on behalf of publication.</param>
        /// <param name="cancellationToken">The token used to cancel the operation.</param>
        private async ValueTask ResolveMonitoredItemSourcesAsync(
            IAsyncNodeManager nodeManager,
            IReadOnlyList<IMonitoredItem> monitoredItems,
            bool unresolvedOnly,
            NodeManagerGeneration? expectedGeneration,
            CancellationToken cancellationToken)
        {
            NodeManagerGeneration? generation = GetLiveGeneration(nodeManager);
            if (generation?.NodeManager is not INodeManagerMonitoredItemSource nodeManagerLifecycle ||
                (expectedGeneration is not null && !ReferenceEquals(generation, expectedGeneration)))
            {
                return;
            }

            var failures = new List<Exception>();
            foreach (IMonitoredItem monitoredItem in monitoredItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var itemLifecycle = (IMonitoredItemGenerationBinding)monitoredItem;
                long sourceRevision = itemLifecycle.SourceRevision;
                if (unresolvedOnly &&
                    (!itemLifecycle.IsSourceUnavailable ||
                        itemLifecycle.IsDisposed ||
                        itemLifecycle.IsRemoved ||
                        itemLifecycle.IsTerminal))
                {
                    continue;
                }
                if (!unresolvedOnly && !itemLifecycle.IsSourceUnavailable)
                {
                    if (monitoredItem.NodeManager is not
                        INodeManagerMonitoredItemSource currentLifecycle)
                    {
                        failures.Add(new InvalidOperationException(
                            "The current NodeManager cannot detach a deleted monitored item."));
                        continue;
                    }

                    ServiceResult detachResult = await currentLifecycle
                        .ReleaseSourceAsync(monitoredItem, itemLifecycle.SourceRevision, cancellationToken)
                        .ConfigureAwait(false);
                    if (ServiceResult.IsBad(detachResult))
                    {
                        failures.Add(new ServiceResultException(detachResult));
                        continue;
                    }
                }

                var binding = (IMonitoredItemGenerationBinding)monitoredItem;
                var adoption = new MonitoredItemAdoption(unresolvedOnly ? sourceRevision : binding.SourceRevision);
                ServiceResult attachResult;
                try
                {
                    attachResult = await nodeManagerLifecycle
                        .AdoptSourceAsync(monitoredItem, adoption, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    try
                    {
                        binding.TryInvalidateSource(adoption.SourceRevision, terminal: false);
                    }
                    catch (Exception finalizationFailure) when (finalizationFailure is not OutOfMemoryException)
                    {
                        throw new AggregateException(
                            "Source recovery and lost-node finalization both failed.", failure, finalizationFailure);
                    }
                    throw;
                }
                if (ServiceResult.IsGood(attachResult))
                {
                    continue;
                }

                binding.TryInvalidateSource(adoption.SourceRevision, terminal: false);
                if (!IsExpectedRecoveryFailure(attachResult))
                {
                    failures.Add(new ServiceResultException(attachResult));
                }
            }

            if (failures.Count > 0)
            {
                throw new AggregateException(
                    "One or more monitored items could not be recovered.",
                    failures);
            }
        }

        private static bool IsExpectedRecoveryFailure(ServiceResult result)
        {
            StatusCode statusCode = result.StatusCode;
            return statusCode == StatusCodes.BadNodeIdUnknown ||
                statusCode == StatusCodes.BadAttributeIdInvalid ||
                statusCode == StatusCodes.BadDataEncodingInvalid ||
                statusCode == StatusCodes.BadDataEncodingUnsupported ||
                statusCode == StatusCodes.BadFilterNotAllowed ||
                statusCode == StatusCodes.BadFilterOperandInvalid ||
                statusCode == StatusCodes.BadFilterOperatorInvalid ||
                statusCode == StatusCodes.BadFilterOperatorUnsupported ||
                statusCode == StatusCodes.BadFilterOperandCountMismatch ||
                statusCode == StatusCodes.BadFilterElementInvalid ||
                statusCode == StatusCodes.BadFilterLiteralInvalid;
        }

        private NodeManagerGeneration? GetLiveGeneration(IAsyncNodeManager nodeManager)
        {
            return m_nodeManagers.Revision.TryGetGeneration(nodeManager, out NodeManagerGeneration? generation) &&
                generation!.Gate.State == NodeManagerGenerationState.Live
                    ? generation
                    : null;
        }

        /// <inheritdoc/>
#if NET5_0_OR_GREATER
        [Obsolete(SyncNodeManagerDeprecation.MasterSyncNodeManager,
            DiagnosticId = SyncNodeManagerDeprecation.DiagnosticId,
            UrlFormat = SyncNodeManagerDeprecation.UrlFormat)]
#else
        [Obsolete(SyncNodeManagerDeprecation.MasterSyncNodeManager)]
#endif
        public void RegisterNamespaceManager(string namespaceUri, INodeManager nodeManager)
        {
            RegisterNamespaceManager(namespaceUri, nodeManager.ToAsyncNodeManager());
        }

        /// <inheritdoc/>
        public void RegisterNamespaceManager(string namespaceUri, IAsyncNodeManager nodeManager)
        {
            if (string.IsNullOrEmpty(namespaceUri))
            {
                throw new ArgumentNullException(nameof(namespaceUri));
            }

            if (nodeManager == null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            IAsyncNodeManager? preparingNodeManager =
                GetPreparingNodeManager(nodeManager);
            ChangePreparer.StagingServer? staging = ChangePreparer.GetServer(preparingNodeManager ?? nodeManager);
            if (staging is { IsStaging: true })
            {
                staging.NamespaceUris.GetIndexOrAppend(namespaceUri);
                staging.StageNamespaceRegistration(namespaceUri);
                return;
            }

            ThrowIfNamespaceRegistrationFromGetter();
            ChangeNamespaceRegistration(
                namespaceUri, preparingNodeManager ?? nodeManager,
                register: true, visible: preparingNodeManager is null);

            ServerUrisVersion.Update(Server);
        }

        /// <inheritdoc/>
#if NET5_0_OR_GREATER
        [Obsolete(SyncNodeManagerDeprecation.MasterSyncNodeManager,
            DiagnosticId = SyncNodeManagerDeprecation.DiagnosticId,
            UrlFormat = SyncNodeManagerDeprecation.UrlFormat)]
#else
        [Obsolete(SyncNodeManagerDeprecation.MasterSyncNodeManager)]
#endif
        public bool UnregisterNamespaceManager(string namespaceUri, INodeManager nodeManager)
        {
            return UnregisterNamespaceManager(namespaceUri, null, nodeManager);
        }

        /// <inheritdoc/>
        public bool UnregisterNamespaceManager(string namespaceUri, IAsyncNodeManager nodeManager)
        {
            return UnregisterNamespaceManager(namespaceUri, nodeManager, null);
        }

        private bool UnregisterNamespaceManager(
            string namespaceUri,
            IAsyncNodeManager? asyncNodeManager,
            INodeManager? nodeManager)
        {
            if (string.IsNullOrEmpty(namespaceUri))
            {
                throw new ArgumentNullException(nameof(namespaceUri));
            }

            if (nodeManager == null && asyncNodeManager == null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            IAsyncNodeManager candidate = asyncNodeManager ?? nodeManager!.ToAsyncNodeManager();
            ChangePreparer.StagingServer? staging =
                ChangePreparer.GetServer(GetPreparingNodeManager(candidate, nodeManager) ?? candidate);
            if (staging is { IsStaging: true })
            {
                return staging.UnstageNamespaceRegistration(namespaceUri);
            }

            ThrowIfNamespaceRegistrationFromGetter();
            return ChangeNamespaceRegistration(namespaceUri, candidate, register: false, visible: true);
        }

        /// <summary>
        /// Applies unrelated aliases to both reserved images and waits only for conflicting namespace changes.
        /// </summary>
        private bool ChangeNamespaceRegistration(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            bool register,
            bool visible)
        {
            while (true)
            {
                SemaphoreSlim released;
                NamespacePublication waiting;
                m_namespaceRegistrationSemaphore.Wait();
                try
                {
                    if (TryChangeNamespaceRegistration(
                        namespaceUri, nodeManager, register, visible, out bool changed,
                        out NamespacePublication? publication))
                    {
                        return changed;
                    }
                    waiting = publication;
                    released = waiting.AddWaiter();
                }
                finally
                {
                    m_namespaceRegistrationSemaphore.Release();
                }
                using (released)
                {
                    try
                    {
                        released.Wait();
                    }
                    finally
                    {
                        m_namespaceRegistrationSemaphore.Wait();
                        try
                        {
                            waiting.RemoveWaiter(released);
                        }
                        finally
                        {
                            m_namespaceRegistrationSemaphore.Release();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Applies namespace changes asynchronously, without borrowing a thread for a conflicting decision wait.
        /// </summary>
        private async ValueTask<bool> ChangeNamespaceRegistrationAsync(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            bool register,
            bool visible,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                Task released;
                await m_namespaceRegistrationSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (TryChangeNamespaceRegistration(
                        namespaceUri, nodeManager, register, visible, out bool changed,
                        out NamespacePublication? publication))
                    {
                        return changed;
                    }
                    released = publication.WhenReleased;
                }
                finally
                {
                    m_namespaceRegistrationSemaphore.Release();
                }
                await released.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Attempts one namespace mutation or identifies the exact publication whose release makes it admissible.
        /// </summary>
        private bool TryChangeNamespaceRegistration(
            string namespaceUri,
            IAsyncNodeManager nodeManager,
            bool register,
            bool visible,
            out bool changed,
            [NotNullWhen(false)] out NamespacePublication? blockingPublication)
        {
            NamespacePublication? publication = m_namespacePublication;
            int namespaceIndex = Server.NamespaceUris.GetIndex(namespaceUri);
            if (publication is not null &&
                (publication.ReservedUris.Contains(namespaceUri) ||
                    publication.Routes.ConflictsWithNamespace(namespaceIndex, nodeManager)))
            {
                changed = false;
                blockingPublication = publication;
                return false;
            }
            blockingPublication = null;
            if (register && namespaceIndex < 0)
            {
                namespaceIndex = publication is not null
                    ? publication.Namespaces.GetIndexOrAppend(namespaceUri)
                    : Server.NamespaceUris.GetIndexOrAppend(namespaceUri);
            }
            if (namespaceIndex < 0)
            {
                changed = false;
            }
            else if (publication is not null)
            {
                changed = publication.Routes.ChangeNamespace(namespaceIndex, nodeManager, register, visible);
            }
            else if (register)
            {
                m_nodeManagers.RegisterNamespace(namespaceIndex, nodeManager, visible);
                changed = true;
            }
            else
            {
                changed = m_nodeManagers.UnregisterNamespace(namespaceIndex, nodeManager, null);
            }
            return true;
        }

        private static void ValidatePreparedNodeManager(PreparedNodeManager prepared)
        {
            if (prepared is null)
            {
                throw new ArgumentNullException(nameof(prepared));
            }
            prepared.ValidateForPublication();
        }

        private static void SetExistingEventSubscriptionSuppression(
            IAsyncNodeManager resourceOwner,
            bool suppress)
        {
            if (resourceOwner is AsyncCustomNodeManager asyncCustomNodeManager)
            {
                asyncCustomNodeManager.SuppressExistingEventSubscriptions = suppress;
            }
            else if (resourceOwner.SyncNodeManager is CustomNodeManager2 customNodeManager)
            {
                customNodeManager.SuppressExistingEventSubscriptions = suppress;
            }
        }

        /// <summary>
        /// Determines whether the exact facade is present in the current routing view.
        /// </summary>
        internal bool IsExactlyRegisteredNodeManager(IAsyncNodeManager nodeManager)
        {
            return m_nodeManagers.Revision.NodeManagers.Any(candidate => ReferenceEquals(candidate, nodeManager));
        }

        private IAsyncNodeManager? GetPreparingNodeManager(
            IAsyncNodeManager nodeManager,
            INodeManager? legacyNodeManager = null)
        {
            lock (m_preparingNodeManagersLock)
            {
                IAsyncNodeManager identity = NodeManagerGenerationRegistry.GetGenerationIdentity(nodeManager);
                IAsyncNodeManager? exact = m_preparingNodeManagers.FirstOrDefault(candidate =>
                    ReferenceEquals(NodeManagerGenerationRegistry.GetGenerationIdentity(candidate), identity));
                if (exact is not null || legacyNodeManager is null)
                {
                    return exact;
                }

                // Only an explicit legacy call may match a candidate through its synchronous view.
                IAsyncNodeManager? legacyMatch = null;
                foreach (IAsyncNodeManager candidate in m_preparingNodeManagers)
                {
                    if (!ReferenceEquals(candidate.SyncNodeManager, legacyNodeManager))
                    {
                        continue;
                    }
                    if (legacyMatch is not null)
                    {
                        return null;
                    }
                    legacyMatch = candidate;
                }
                return legacyMatch;
            }
        }

        private void SetPreparing(
            IAsyncNodeManager nodeManager,
            bool preparing)
        {
            lock (m_preparingNodeManagersLock)
            {
                if (preparing)
                {
                    m_preparingNodeManagers.Add(nodeManager);
                }
                else
                {
                    m_preparingNodeManagers.RemoveAll(candidate =>
                        ReferenceEquals(candidate, nodeManager));
                }
            }
        }

        /// <summary>
        /// The server that the node manager belongs to.
        /// </summary>
        protected IServerInternal Server { get; }

        /// <summary>
        /// Gets the server-owned reconciler shared by lifecycle and request binding dispatch.
        /// </summary>
        internal GenerationReconciler GenerationReconciler { get; }

        /// <inheritdoc/>
        GenerationReconciler IDynamicNodeManagerHost.GenerationReconciler => GenerationReconciler;

        /// <inheritdoc/>
        ArrayOf<NodeManagerSlot> IDynamicNodeManagerHost.SystemSlots =>
            ReferenceEquals(m_diagnosticsSlot, m_configurationSlot)
                ? [m_configurationSlot, m_coreSlot]
                : [m_diagnosticsSlot, m_configurationSlot, m_coreSlot];

        /// <inheritdoc/>
        void IDynamicNodeManagerHost.SetLifetimeOwner(
            Func<CancellationToken, ValueTask> shutdown,
            Func<bool> canDispose)
        {
            if (shutdown is null)
            {
                throw new ArgumentNullException(nameof(shutdown));
            }
            if (canDispose is null)
            {
                throw new ArgumentNullException(nameof(canDispose));
            }
            var owner = new HostedLifetimeOwner(shutdown, canDispose);
            if (Interlocked.CompareExchange(ref m_lifetimeOwner, owner, null) is not null)
            {
                throw new InvalidOperationException("The master NodeManager already has a shutdown owner.");
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<IAsyncNodeManager> AsyncNodeManagers => [.. m_nodeManagers];

        /// <summary>
        /// Gets the number of node managers whose shutdown has completed.
        /// </summary>
        internal int ShutdownCompletedNodeManagerCount =>
            Volatile.Read(ref m_shutdownCompletedNodeManagerCount);

        /// <inheritdoc/>
#if NET5_0_OR_GREATER
        [Obsolete(SyncNodeManagerDeprecation.MasterSyncNodeManager,
            DiagnosticId = SyncNodeManagerDeprecation.DiagnosticId,
            UrlFormat = SyncNodeManagerDeprecation.UrlFormat)]
#else
        [Obsolete(SyncNodeManagerDeprecation.MasterSyncNodeManager)]
#endif
        public IReadOnlyList<INodeManager> NodeManagers
            => [.. m_nodeManagers.Select(manager => manager.SyncNodeManager)];

        /// <summary>
        /// The namespace managers being managed
        /// </summary>
        internal IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> NamespaceManagers
            => m_nodeManagers.NamespaceManagers;

        /// <summary>
        /// Attempts to resolve the exact generation in the current address-space view.
        /// </summary>
        /// <param name="nodeManager">The manager expected in the current view.</param>
        /// <param name="generation">The exact current generation, when present.</param>
        /// <returns><c>true</c> when the current view contains the manager.</returns>
        internal bool TryGetCurrentGeneration(
            IAsyncNodeManager nodeManager,
            out NodeManagerGeneration? generation)
        {
            return m_nodeManagers.Revision.TryGetGeneration(nodeManager, out generation);
        }

        /// <summary>
        /// Retains an admitted node-manager generation while a control-plane callback is dispatched.
        /// </summary>
        internal sealed class NotificationDispatchLease : IDisposable
        {
            /// <summary>
            /// Captures one generation admission and the monitored items covered by the dispatch.
            /// </summary>
            /// <param name="owner">The master node manager responsible for releasing this dispatch lease.</param>
            /// <param name="nodeManager">The exact routed manager receiving the callback.</param>
            /// <param name="generation">The generation admitted by the lease.</param>
            /// <param name="monitoredItems">The monitored items included in the operation.</param>
            /// <param name="slot">The striped generation gate slot released by this lease.</param>
            public NotificationDispatchLease(
                MasterNodeManager owner,
                IAsyncNodeManager nodeManager,
                NodeManagerGeneration generation,
                IEventMonitoredItem[] monitoredItems,
                int slot)
            {
                m_nodeManager = nodeManager;
                Generation = generation;
                MonitoredItems = monitoredItems;
                var emission = new SourceEmissionAdmission(owner, generation, slot);
                m_origin = emission.TransferToOrigin();
            }

            /// <summary>
            /// Gets the node manager receiving the notification dispatch.
            /// </summary>
            /// <exception cref="ObjectDisposedException">The notification dispatch lease has been released.</exception>
            public IAsyncNodeManager NodeManager => Volatile.Read(ref m_nodeManager) ??
                throw new ObjectDisposedException(nameof(NotificationDispatchLease));

            /// <summary>
            /// Gets the exact generation protected by this lease.
            /// </summary>
            public NodeManagerGeneration Generation { get; }

            /// <summary>
            /// Gets the monitored items included in this dispatch.
            /// </summary>
            public IEventMonitoredItem[] MonitoredItems { get; }

            /// <summary>
            /// Gets whether the lease still retains its dispatch owner.
            /// </summary>
            public bool IsActive => m_origin.IsActive;

            /// <summary>
            /// Creates invocation-scoped targets that carry this dispatch's exact source admission.
            /// </summary>
            /// <param name="context">The request identity that authorized the refresh.</param>
            /// <returns>The event targets for this callback.</returns>
            internal IEventMonitoredItem[] CreateRefreshTargets(OperationContext context)
            {
                var targets = new IEventMonitoredItem[MonitoredItems.Length];
                for (int ii = 0; ii < targets.Length; ii++)
                {
                    targets[ii] = new ConditionRefreshTarget(
                        MonitoredItems[ii], m_origin, context.Session, context.NotificationAuthorization);
                }
                return targets;
            }

            /// <inheritdoc />
            public void Dispose()
            {
                try
                {
                    m_origin.Dispose();
                }
                finally
                {
                    Interlocked.Exchange(ref m_nodeManager, null);
                }
            }

            /// <summary>
            /// The routed callback owner, released when the dispatch ends.
            /// </summary>
            private IAsyncNodeManager? m_nodeManager;

            /// <summary>
            /// Owns the dispatch admission and revokes any escaped refresh targets.
            /// </summary>
            private readonly SourceEmissionOrigin m_origin;
        }

        /// <summary>
        /// Atomically binds hosted shutdown and physical disposal admission to the same owner.
        /// </summary>
        /// <param name="Shutdown">Joins the owner's shared server stop attempt.</param>
        /// <param name="CanDispose">Checks whether all owned generations have completed cleanup.</param>
        private sealed record HostedLifetimeOwner(
            Func<CancellationToken, ValueTask> Shutdown,
            Func<bool> CanDispose);

        /// <summary>
        /// Acquires mutation admission without retaining it while a durable lifecycle decision is pending.
        /// </summary>
        /// <param name="callbackPermit">The callback's exact host admission, if it is still active.</param>
        /// <param name="cancellationToken">The cancellation token for the waiting service operation.</param>
        /// <returns>The owned or borrowed address-space mutation admission.</returns>
        private async ValueTask<INodeManagerBatchAdmission> AcquireDynamicMutationAdmissionAsync(
            NodeManagerCallbackPermit? callbackPermit,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                Task? pendingDecision = Volatile.Read(ref m_lifecycleDecisionWindow)?.Completion.Task;
                if (pendingDecision is not null)
                {
                    await pendingDecision.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                INodeManagerBatchAdmission admission = await AcquireHostAdmissionAsync(
                    callbackPermit,
                    NodeManagerAdmissionCapability.AddressSpaceMutation,
                    cancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref m_lifecycleDecisionWindow) is null)
                {
                    return admission;
                }
                admission.Dispose();
            }
        }

        /// <summary>
        /// Waits for an active lifecycle decision without serializing reference-only mutations.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token for the waiting service operation.</param>
        private async ValueTask WaitForLifecycleDecisionAsync(CancellationToken cancellationToken)
        {
            while (Volatile.Read(ref m_lifecycleDecisionWindow)?.Completion.Task is { } pending)
            {
                await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Opens the mutation-admission window before releasing lifecycle semaphores for a durable decision.
        /// </summary>
        /// <param name="reservation">The reservation that owns the durable decision.</param>
        private void BeginLifecycleDecisionWindow(LifecycleWriter.Mutation.DecisionWindow reservation)
        {
            var window = new LifecycleDecisionWindow(reservation);
            if (Interlocked.CompareExchange(ref m_lifecycleDecisionWindow, window, null) is not null)
            {
                throw new InvalidOperationException("A lifecycle decision window is already active.");
            }
        }

        /// <summary>
        /// Closes the mutation-admission window after prepared routes and references are released.
        /// </summary>
        /// <exception cref="InvalidOperationException">There is no active decision window.</exception>
        private void EndLifecycleDecisionWindow()
        {
            LifecycleDecisionWindow window = Interlocked.Exchange(ref m_lifecycleDecisionWindow, null) ??
                throw new InvalidOperationException("No lifecycle decision window is active.");
            window.Completion.TrySetResult(true);
        }

        /// <summary>
        /// Rejects serving namespace mutation from a legacy namespace getter.
        /// </summary>
        private void ThrowIfNamespaceRegistrationFromGetter()
        {
            if (Volatile.Read(ref m_namespacePublicationOwner)?.IsRoutePreparationThread == true)
            {
                throw new InvalidOperationException(
                    "Namespace registration cannot change serving routes from a lifecycle publication callback.");
            }
        }

        /// <summary>
        /// Rejects address-space mutation from the exact decision whose reservation it would wait for.
        /// </summary>
        internal void ThrowIfDecisionReservesAddressSpace(NodeManagerDecisionContext? context)
        {
            if (IsDecisionReservingAddressSpace(context))
            {
                throw new InvalidOperationException(
                    "The address space cannot change from the durable decision callback.");
            }
        }

        private bool IsDecisionReservingAddressSpace(NodeManagerDecisionContext? context)
        {
            return context is not null &&
                Volatile.Read(ref m_lifecycleDecisionWindow)?.Reservation.Includes(context) == true;
        }

        /// <summary>
        /// Checks whether an active callback permit grants the requested lifecycle capability.
        /// </summary>
        /// <param name="permit">The callback permit captured by the prepared batch.</param>
        /// <param name="capability">The lifecycle capability to check.</param>
        /// <returns>True when the current callback may re-enter lifecycle publication.</returns>
        private static bool HasActiveCallbackPermit(
            NodeManagerCallbackPermit? permit,
            NodeManagerAdmissionCapability capability)
        {
            for (; permit is not null; permit = permit.Previous)
            {
                if (permit.IsActive &&
                    (permit.Capabilities & capability) == capability)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Captures the capabilities that remain owned by an admission.
        /// </summary>
        /// <param name="admission">The admission to inspect.</param>
        /// <returns>The capabilities that a nested callback may pass to its children.</returns>
        private static NodeManagerAdmissionCapability GetAdmissionCapabilities(INodeManagerBatchAdmission admission)
        {
            NodeManagerAdmissionCapability capabilities = NodeManagerAdmissionCapability.None;
            if (admission.Includes(NodeManagerAdmissionCapability.AddressSpaceMutation))
            {
                capabilities |= NodeManagerAdmissionCapability.AddressSpaceMutation;
            }
            if (admission.Includes(NodeManagerAdmissionCapability.ServerLifecycle))
            {
                capabilities |= NodeManagerAdmissionCapability.ServerLifecycle;
            }
            return capabilities;
        }

        /// <summary>
        /// Accepts only a permit issued by this host; foreign contexts carry no admission here.
        /// </summary>
        internal NodeManagerCallbackPermit? GetExplicitCallbackPermit(OperationContext? context)
        {
            NodeManagerCallbackPermit? permit = context?.NodeManagerCallbackPermit;
            return permit?.HostId == m_nodeManagementHostId ? permit : null;
        }

        private readonly ILogger m_logger;
        private readonly SemaphoreSlim m_dynamicMutationSemaphore = new(1, 1);

        /// <summary>The first delay before retrying a removal rejected by a reserved source node.</summary>
        private const double kDeferredReferenceRetryDelayMs = 10;

        /// <summary>The longest delay between retries of a removal rejected by a reserved source node.</summary>
        private const double kDeferredReferenceMaxRetryDelayMs = 1000;

        /// <summary>Contribution pruning deferred by deletions that could not enter mutation admission.</summary>
        private readonly ConcurrentQueue<DeferredReferencePrune> m_deferredReferencePrunes = new();

        /// <summary>Serving removals that a reserved source node or a failed retry left unfinished.</summary>
        private readonly ConcurrentQueue<DeferredServingRemoval> m_deferredServingRemovals = new();

        /// <summary>Type removals waiting for a lifecycle publication decision.</summary>
        private readonly ConcurrentQueue<DeferredTypeRemoval> m_deferredTypeRemovals = new();

        /// <summary>Guards scheduling and stopping of the deferred deletion drain.</summary>
        private readonly Lock m_deferredReferenceDrainLock = new();

        /// <summary>Cancels the deferred deletion drain when the node managers are disposed.</summary>
        private readonly CancellationTokenSource m_deferredReferenceDrainCancellation = new();

        /// <summary>The most recently started deferred deletion drain.</summary>
        private Task m_deferredReferenceDrain = Task.CompletedTask;

        /// <summary>True while a deferred deletion drain is running or about to run.</summary>
        private bool m_deferredReferenceDrainScheduled;

        /// <summary>True when a drain was requested while one was running, after its current pass began.</summary>
        private bool m_deferredReferenceDrainRequested;

        /// <summary>True once disposal stopped the deferred deletion drain.</summary>
        private bool m_deferredReferenceDrainStopped;

        private readonly SemaphoreSlim m_startupShutdownSemaphoreSlim = new(1, 1);
        private readonly SemaphoreSlim m_namespaceRegistrationSemaphore = new(1, 1);

        /// <summary>The exact reservation accepting unrelated aliases while its durable decision is pending.</summary>
        private NamespacePublication? m_namespacePublication;

        /// <summary>
        /// Serializes the AddReferences data-model checks with the reference mutations they guard.
        /// </summary>
        private readonly SemaphoreSlim m_addReferenceSemaphore = new(1, 1);

        /// <summary>
        /// Gets the generation registry of this server, owned by its routing table.
        /// </summary>
        internal NodeManagerGenerationRegistry Generations => m_nodeManagers.Generations;

        private readonly NodeManagerRoutingTable m_nodeManagers;

        /// <summary>The boundary supplied before the host is bound to the server.</summary>
        private readonly INodeManagerHostBoundary? m_hostBoundary;
        private readonly Guid m_nodeManagementHostId = Guid.NewGuid();
        private LifecycleDecisionWindow? m_lifecycleDecisionWindow;

        /// <summary>The publication owning namespace admission, including before the decision starts.</summary>
        private LifecycleWriter.Mutation.DecisionWindow? m_namespacePublicationOwner;

        /// <summary>
        /// Couples the published host wait with the exact decision owner until reservations are released.
        /// </summary>
        /// <param name="reservation">The reservation that owns the durable decision.</param>
        private sealed class LifecycleDecisionWindow(LifecycleWriter.Mutation.DecisionWindow reservation)
        {
            /// <summary>
            /// The reservation owning this window.
            /// </summary>
            public LifecycleWriter.Mutation.DecisionWindow Reservation { get; } = reservation;

            /// <summary>
            /// Completes after the host releases the window.
            /// </summary>
            public TaskCompletionSource<bool> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// Identifies the system configuration role across view changes.
        /// </summary>
        private readonly NodeManagerSlot m_configurationSlot;

        /// <summary>
        /// Identifies the system diagnostics role; the configuration slot when one manager
        /// serves both roles.
        /// </summary>
        private readonly NodeManagerSlot m_diagnosticsSlot;

        /// <summary>
        /// Identifies the core system role independently of manager enumeration order.
        /// </summary>
        private readonly NodeManagerSlot m_coreSlot;

        /// <summary>The canonical hosted lifetime; null only for standalone compatibility construction.</summary>
        private HostedLifetimeOwner? m_lifetimeOwner;

        private readonly HashSet<object> m_shutdownCompletedNodeManagers =
            new(RefEqualityComparer.Default);

        private int m_shutdownCompletedNodeManagerCount;
        private readonly List<IAsyncNodeManager> m_preparingNodeManagers = [];
        private readonly Lock m_preparingNodeManagersLock = new();

        private volatile Dictionary<IAsyncNodeManager, Dictionary<NodeId, IList<IReference>>>
            m_dynamicExternalReferences = new(RefEqualityComparer.Default);
        private Dictionary<NodeId, IList<IReference>>? m_foundationExternalReferences;

        private readonly Lock m_retiringEventGenerationsLock = new();
        private NodeManagerGeneration[] m_retiringEventGenerations = [];
        private volatile Action? m_retiredGenerationDrainObserver;

        private bool m_disposed;

        /// <summary>
        /// Protects publication of the single node-manager disposal task.
        /// </summary>
        private readonly Lock m_disposalLock = new();

        /// <summary>
        /// Allows repeated asynchronous disposal calls to await the same cleanup work.
        /// </summary>
        private Task m_disposalTask = Task.CompletedTask;

        /// <summary>
        /// Keeps namespace admission and its synchronous waiters attached to one exact routing publication.
        /// </summary>
        private sealed class NamespacePublication
        {
            /// <summary>
            /// Captures the reserved route image, string-table owner and unpublished namespace suffix.
            /// </summary>
            public NamespacePublication(
                NodeManagerRoutingTable.PreparedRoutes routes,
                StringTable.Publication namespaces,
                IEnumerable<string> reservedUris)
            {
                Routes = routes;
                Namespaces = namespaces;
                ReservedUris = new HashSet<string>(reservedUris, StringComparer.Ordinal);
            }

            /// <summary>
            /// Gets the exact routing reservation that accepts permitted alias mutations.
            /// </summary>
            public NodeManagerRoutingTable.PreparedRoutes Routes { get; }

            /// <summary>
            /// Gets the exact namespace reservation that preserves staged namespace indices.
            /// </summary>
            public StringTable.Publication Namespaces { get; }

            /// <summary>
            /// Gets the unpublished URI suffix whose registration must await the decision.
            /// </summary>
            public HashSet<string> ReservedUris { get; }

            /// <summary>
            /// Gets completion after all reservations belonging to the decision have been released.
            /// </summary>
            public Task WhenReleased => m_released.Task;

            /// <summary>
            /// Creates a synchronous compatibility waiter owned and disposed by its registration call.
            /// </summary>
            public SemaphoreSlim AddWaiter()
            {
                var waiter = new SemaphoreSlim(0, 1);
                m_waiters.Add(waiter);
                return waiter;
            }

            /// <summary>
            /// Removes a completed or interrupted compatibility waiter before its caller disposes it.
            /// </summary>
            public void RemoveWaiter(SemaphoreSlim waiter)
            {
                m_waiters.Remove(waiter);
            }

            /// <summary>
            /// Releases conflicting registration calls after publication or abandonment has released all reservations.
            /// </summary>
            public void ReleaseWaiters()
            {
                foreach (SemaphoreSlim waiter in m_waiters)
                {
                    waiter.Release();
                }
                m_waiters.Clear();
                m_released.TrySetResult(true);
            }

            /// <summary>Waiters accessed only within the host's short namespace mutation admission.</summary>
            private readonly List<SemaphoreSlim> m_waiters = [];

            /// <summary>Completion for cancellable asynchronous namespace admission.</summary>
            private readonly TaskCompletionSource<bool> m_released =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>
    /// Stores a reference between NodeManagers that is needs to be created or deleted.
    /// </summary>
    public class LocalReference
    {
        /// <summary>
        /// Initializes the reference.
        /// </summary>
        public LocalReference(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId)
            : this(sourceId, referenceTypeId, isInverse, targetId, deletedTarget: null)
        {
        }

        /// <summary>
        /// Captures a reference removed with its target node.
        /// </summary>
        internal LocalReference(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId,
            NodeState? deletedTarget)
        {
            SourceId = sourceId;
            ReferenceTypeId = referenceTypeId;
            IsInverse = isInverse;
            TargetId = targetId;
            DeletedTarget = deletedTarget;
        }

        /// <summary>
        /// The source of the reference.
        /// </summary>
        public NodeId SourceId { get; }

        /// <summary>
        /// The type of reference.
        /// </summary>
        public NodeId ReferenceTypeId { get; }

        /// <summary>
        /// True if the reference is an inverse reference.
        /// </summary>
        public bool IsInverse { get; }

        /// <summary>
        /// The target of the reference.
        /// </summary>
        public NodeId TargetId { get; }

        /// <summary>
        /// Gets the exact target removed when this cleanup was captured, if known.
        /// </summary>
        internal NodeState? DeletedTarget { get; }
    }

    /// <summary>
    /// Retains the exact target that owns an external-reference contribution.
    /// </summary>
    internal sealed class OwnedExternalReference : NodeStateReference
    {
        /// <summary>
        /// Creates a contribution without exposing its target as local source storage.
        /// </summary>
        internal OwnedExternalReference(NodeId referenceTypeId, bool isInverse, NodeState target)
            : base(referenceTypeId, isInverse, target.NodeId)
        {
            TargetNode = target;
        }

        /// <summary>
        /// Gets the target instance that registered this contribution.
        /// </summary>
        internal NodeState TargetNode { get; }
    }

    /// <summary>
    /// Represents a generator for unique monitored item ids.
    /// Call next() to retrieve the next valid monitoredItemId.
    /// </summary>
    /// <remarks>This class provides a mechanism to generate sequential ids for monitored
    /// items. It is designed to ensure thread-safe incrementation of the identifier.</remarks>
    public class MonitoredItemIdFactory
    {
        /// <summary>
        /// Advances the identifier floor without moving the current identifier backwards during restoration.
        /// </summary>
        /// <param name="firstId"></param>
        public void SetStartValue(uint firstId)
        {
            Utils.SetIdentifierToAtLeast(ref m_lastMonitoredItemId, firstId);
        }

        /// <summary>
        /// Get the next unique monitored item id.
        /// </summary>
        /// <returns>an uint that can be used as an id for a monitored item</returns>
        public uint GetNextId()
        {
            return Utils.IncrementIdentifier(ref m_lastMonitoredItemId);
        }

        private uint m_lastMonitoredItemId;
    }

    /// <summary>
    /// Source-generated log messages for MasterNodeManager.
    /// </summary>
    internal static partial class MasterNodeManagerLog
    {
        /// <summary>
        /// Logs the number of node managers participating in startup.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="count">The number of affected items.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 0, Level = LogLevel.Information,
            Message = "MasterNodeManager.Startup - NodeManagers={Count}")]
        public static partial void MasterNodeManagerStartupNodeManagersCount(this ILogger logger, int count);

        /// <summary>
        /// Logs an unexpected node-manager address-space creation failure.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="nodeManager">The node manager associated with the operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 1, Level = LogLevel.Error,
            Message = "Unexpected error creating address space for NodeManager ={NodeManager}.")]
        public static partial void UnexpectedErrorCreatingAddressSpaceForNodeManager(
            this ILogger logger,
            Exception ex,
            string nodeManager);

        /// <summary>
        /// Logs an unexpected failure while a node manager adds references.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="nodeManager">The node manager associated with the operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 2, Level = LogLevel.Error,
            Message = "Unexpected error adding references for NodeManager ={NodeManager}.")]
        public static partial void UnexpectedErrorAddingReferencesForNodeManagerNodeManager(
            this ILogger logger,
            Exception ex,
            string nodeManager);

        /// <summary>
        /// Logs an unexpected failure while notifying a node manager of session closure.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="nodeManager">The node manager associated with the operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 3, Level = LogLevel.Error,
            Message = "Unexpected error closing session for NodeManager ={NodeManager}.")]
        public static partial void UnexpectedErrorClosingSessionForNodeManagerNodeManager(
            this ILogger logger,
            Exception ex,
            string nodeManager);

        /// <summary>
        /// Logs an unexpected failure while notifying a node manager of session activation.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="nodeManager">The node manager associated with the operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 4, Level = LogLevel.Error,
            Message = "Unexpected error notifying node manager of session activation for NodeManager={NodeManager}.")]
        public static partial void UnexpectedErrorNotifyingNodeManagerOfSession(
            this ILogger logger,
            Exception ex,
            string nodeManager);

        /// <summary>
        /// Logs the number of node managers participating in shutdown.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="count">The number of affected items.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 5, Level = LogLevel.Information,
            Message = "MasterNodeManager.Shutdown - NodeManagers={Count}")]
        public static partial void MasterNodeManagerShutdownNodeManagersCount(this ILogger logger, int count);

        /// <summary>
        /// Logs a bad status returned when mirroring an inverse reference to its owning node manager.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="refType">The reference type involved in the failed operation.</param>
        /// <param name="source">The source node or reference source involved in the operation.</param>
        /// <param name="target">The reference target involved in the failed operation.</param>
        /// <param name="status">The status returned by the failed operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 6, Level = LogLevel.Warning,
            Message = "AddReferences: failed to mirror inverse edge {RefType} from {Source} to {Target} on " +
                "owning NodeManager: {Status}")]
        public static partial void AddReferencesFailedToMirrorInverseEdgeRefType(
            this ILogger logger,
            NodeId refType,
            NodeId source,
            ExpandedNodeId target,
            StatusCode status);

        /// <summary>
        /// Logs an exception thrown when mirroring an inverse reference to its owning node manager.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="refType">The reference type involved in the failed operation.</param>
        /// <param name="source">The source node or reference source involved in the operation.</param>
        /// <param name="target">The reference target involved in the failed operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 7, Level = LogLevel.Warning,
            Message = "AddReferences: failed to mirror inverse edge {RefType} from {Source} to {Target} on " +
                "owning NodeManager.")]
        public static partial void AddReferencesFailedToMirrorInverseEdgeRefType2(
            this ILogger logger,
            Exception ex,
            NodeId refType,
            NodeId source,
            ExpandedNodeId target);

        /// <summary>
        /// Logs a bad status returned when mirroring an inverse reference deletion.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="refType">The reference type involved in the failed operation.</param>
        /// <param name="source">The source node or reference source involved in the operation.</param>
        /// <param name="target">The reference target involved in the failed operation.</param>
        /// <param name="status">The status returned by the failed operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 8, Level = LogLevel.Warning,
            Message = "DeleteReferences: failed to mirror inverse delete {RefType} from {Source} to {Target} " +
                "on owning NodeManager: {Status}")]
        public static partial void DeleteReferencesFailedToMirrorInverseDeleteRefType(
            this ILogger logger,
            NodeId refType,
            NodeId source,
            ExpandedNodeId target,
            StatusCode status);

        /// <summary>
        /// Logs an exception thrown when mirroring an inverse reference deletion.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="refType">The reference type involved in the failed operation.</param>
        /// <param name="source">The source node or reference source involved in the operation.</param>
        /// <param name="target">The reference target involved in the failed operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 9, Level = LogLevel.Warning,
            Message = "DeleteReferences: failed to mirror inverse delete {RefType} from {Source} to {Target} " +
                "on owning NodeManager.")]
        public static partial void DeleteReferencesFailedToMirrorInverseDeleteRefType2(
            this ILogger logger,
            Exception ex,
            NodeId refType,
            NodeId source,
            ExpandedNodeId target);

        /// <summary>
        /// Logs the number of nodes submitted for registration.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="count">The number of affected items.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 10, Level = LogLevel.Trace,
            Message = "MasterNodeManager.RegisterNodes - Count={Count}")]
        public static partial void MasterNodeManagerRegisterNodesCountCount(this ILogger logger, int count);

        /// <summary>
        /// Logs the number of nodes submitted for unregistration.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="count">The number of affected items.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 11, Level = LogLevel.Trace,
            Message = "MasterNodeManager.UnregisterNodes - Count={Count}")]
        public static partial void MasterNodeManagerUnregisterNodesCountCount(this ILogger logger, int count);

        /// <summary>
        /// Logs an unexpected browse-path translation failure.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 12, Level = LogLevel.Error,
            Message = "Unexpected error translating browse path.")]
        public static partial void UnexpectedErrorTranslatingBrowsePath(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs the number of node values submitted for reading.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="count">The number of affected items.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 13, Level = LogLevel.Trace,
            Message = "MasterNodeManager.Read - Count={Count}")]
        public static partial void MasterNodeManagerReadCountCount(this ILogger logger, int count);

        /// <summary>
        /// Logs failure of a node manager's asynchronous condition refresh.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 14, Level = LogLevel.Error,
            Message = "Error calling ConditionRefreshAsync on AsyncNodeManager.")]
        public static partial void ErrorCallingConditionRefreshAsyncOnAsyncNodeManager(
            this ILogger logger,
            Exception ex);

        /// <summary>
        /// Logs an exception thrown when a node manager subscribes to all events.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="nodeManager">The node manager associated with the operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 15, Level = LogLevel.Error,
            Message = "NodeManager threw an exception subscribing to all events. NodeManager={NodeManager}")]
        public static partial void NodeManagerThrewAnExceptionSubscribingToAll(
            this ILogger logger,
            Exception ex,
            string nodeManager);

        /// <summary>
        /// Logs failure to populate a monitored item's initial queue.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="monitoredItemId">The identifier of the affected monitored item.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 16, Level = LogLevel.Error,
            Message = "Failed to pre-hydrate queue for monitored item with id {MonitoredItemId}")]
        public static partial void FailedToPreHydrateQueueForMonitored(
            this ILogger logger,
            Exception ex,
            uint monitoredItemId);

        /// <summary>
        /// Logs a node-manager exception during monitored-item transfer.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="nodeManager">The node manager associated with the operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 23, Level = LogLevel.Error,
            Message = "NodeManager threw an exception transferring monitored items. NodeManager={NodeManager}")]
        public static partial void MonitoredItemTransferFailedForNodeManager(
            this ILogger logger,
            Exception ex,
            string nodeManager);

        /// <summary>
        /// Reports a monitored-item operation failure in its owning node manager.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 24, Level = LogLevel.Error,
            Message = "NodeManager failed a monitored-item operation. NodeManager={NodeManager}")]
        public static partial void MonitoredItemOwnerDispatchFailed(
            this ILogger logger,
            Exception ex,
            string nodeManager);

        /// <summary>
        /// Logs a failed node-management operation.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 25, Level = LogLevel.Error,
            Message = "NodeManager failed a node-management operation.")]
        public static partial void NodeManagementOperationFailed(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs a failure while removing serving references deferred by a node deletion.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 26, Level = LogLevel.Error,
            Message = "Removing references deferred by a node deletion failed.")]
        public static partial void DeferredReferenceRemovalFailed(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs an authorization check in which the current user has no granted role.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 17, Level = LogLevel.Debug,
            Message = "Current user has no granted role.")]
        public static partial void CurrentUserHasNoGrantedRole(this ILogger logger);

        /// <summary>
        /// Logs a node permission check that the user's granted permissions do not satisfy.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="nodeId">The identifier of the affected source node.</param>
        /// <param name="requestedPermission">The permission required by the operation.</param>
        /// <param name="userPermissions">The permissions granted to the current user.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 18, Level = LogLevel.Debug,
            Message = "Role permissions validation failed for node {NodeId}. Requested: {RequestedPermission}, " +
                "User has: {UserPermissions}")]
        public static partial void RolePermissionsValidationFailedForNodeNodeId(
            this ILogger logger,
            NodeId nodeId,
            PermissionType requestedPermission,
            PermissionType userPermissions);

        /// <summary>
        /// Logs a bad status returned when rolling back an added reference.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="refType">The reference type involved in the failed operation.</param>
        /// <param name="source">The source node or reference source involved in the operation.</param>
        /// <param name="target">The reference target involved in the failed operation.</param>
        /// <param name="status">The status returned by the failed operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 19, Level = LogLevel.Error,
            Message = "AddReferences: failed to roll back {RefType} from {Source} to {Target}: {Status}")]
        public static partial void AddReferencesRollbackFailed(
            this ILogger logger,
            NodeId refType,
            NodeId source,
            ExpandedNodeId target,
            StatusCode status);

        /// <summary>
        /// Logs an exception thrown when rolling back an added reference.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="refType">The reference type involved in the failed operation.</param>
        /// <param name="source">The source node or reference source involved in the operation.</param>
        /// <param name="target">The reference target involved in the failed operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 20, Level = LogLevel.Error,
            Message = "AddReferences: failed to roll back {RefType} from {Source} to {Target}.")]
        public static partial void AddReferencesRollbackFailed2(
            this ILogger logger,
            Exception ex,
            NodeId refType,
            NodeId source,
            ExpandedNodeId target);

        /// <summary>
        /// Logs a bad status returned when restoring a deleted reference.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="refType">The reference type involved in the failed operation.</param>
        /// <param name="source">The source node or reference source involved in the operation.</param>
        /// <param name="target">The reference target involved in the failed operation.</param>
        /// <param name="status">The status returned by the failed operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 21, Level = LogLevel.Error,
            Message = "DeleteReferences: failed to restore {RefType} from {Source} to {Target}: {Status}")]
        public static partial void DeleteReferencesRollbackFailed(
            this ILogger logger,
            NodeId refType,
            NodeId source,
            ExpandedNodeId target,
            StatusCode status);

        /// <summary>
        /// Logs an exception thrown when restoring a deleted reference.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        /// <param name="refType">The reference type involved in the failed operation.</param>
        /// <param name="source">The source node or reference source involved in the operation.</param>
        /// <param name="target">The reference target involved in the failed operation.</param>
        [LoggerMessage(EventId = ServerEventIds.MasterNodeManager + 22, Level = LogLevel.Error,
            Message = "DeleteReferences: failed to restore {RefType} from {Source} to {Target}.")]
        public static partial void DeleteReferencesRollbackFailed2(
            this ILogger logger,
            Exception ex,
            NodeId refType,
            NodeId source,
            ExpandedNodeId target);
    }
}
