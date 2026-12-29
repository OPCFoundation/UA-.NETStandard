// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Identity;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The bootstrap of a <see cref="StandardServer"/>: the startup that builds the server
    /// internals, managers and address space on top of the transport start of
    /// <see cref="ServerBase"/>, the cleanup of a failed startup, the staged shutdown that
    /// retains completed stages across stop attempts, the disposal stages, the
    /// configuration hot-reload and the reverse connect lifecycle.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The server keeps the service-set surface and its protected (virtual) startup hooks;
    /// the bootstrapper calls those through <see cref="IServerBootstrapHost"/>, so the
    /// overrides of derived servers run at the same points of the sequence as before. The
    /// subsystems come from <see cref="ServerComponentResolver"/>.
    /// </para>
    /// <para>
    /// The order of the start sequence: the server internals, the identity and historian
    /// registrations, the pre-startup tasks, the role, user, authorization and audit
    /// components, the session manager, the resource and request managers, the master node
    /// manager and the initial node manager publication, the server object, the aggregate,
    /// modelling rule and conformance unit managers, the namespace metadata, the monitored
    /// item queue factory, the subscription and history stores, the subscription manager,
    /// the discovery registration; then, outside the server lock, the readiness of the
    /// initial publication, the startup server state, the transport and endpoint registries,
    /// reverse connect, <c>OnServerStarted</c>, the certificate alarms and the configuration
    /// watcher. The listeners accept connections only after
    /// <see cref="ServerBase.StartApplicationAsync"/> returned (see
    /// <see cref="ServerBase.AcceptConnectionsOnStart"/>).
    /// </para>
    /// </remarks>
    internal sealed class ServerBootstrapper
    {
        /// <summary>
        /// Creates the bootstrapper of a server.
        /// </summary>
        /// <param name="host">The server that is started, stopped and reloaded.</param>
        /// <param name="components">Resolves the subsystems of the server.</param>
        /// <param name="nodeManagerLifecycle">The node manager lifecycle of the server.</param>
        /// <param name="discoveryRegistration">The discovery server registration of the server.</param>
        /// <param name="admission">The session admission of the server.</param>
        /// <param name="reverseConnect">The reverse connect lifecycle of the server.</param>
        /// <param name="logger">The logger of the server.</param>
        public ServerBootstrapper(
            IServerBootstrapHost host,
            ServerComponentResolver components,
            NodeManagerLifecycle nodeManagerLifecycle,
            DiscoveryRegistration discoveryRegistration,
            SessionAdmission admission,
            ServerReverseConnect reverseConnect,
            ILogger logger)
        {
            m_host = host;
            m_components = components;
            m_nodeManagerLifecycle = nodeManagerLifecycle;
            m_discoveryRegistration = discoveryRegistration;
            m_admission = admission;
            m_reverseConnect = reverseConnect;
            m_logger = logger;
            m_sessionChannelKeepAlive = host.OnSessionChannelKeepAlive;
            m_configurationReload = new ServerConfigurationReload(host, logger);
        }

        /// <summary>
        /// The configuration hot-reload of the server.
        /// </summary>
        public ServerConfigurationReload ConfigurationReload => m_configurationReload;

        /// <summary>
        /// The reverse connect lifecycle of the server.
        /// </summary>
        public ServerReverseConnect ReverseConnect => m_reverseConnect;

        /// <summary>
        /// Applies a reloaded configuration: the trust lists and the certificate manager
        /// first, then reverse connect.
        /// </summary>
        /// <param name="configuration">The updated configuration.</param>
        /// <param name="cancellationToken">Cancels waiting for the server lock.</param>
        public async ValueTask ApplyConfigurationAsync(
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken)
        {
            await m_configurationReload.ApplyAsync(configuration, cancellationToken).ConfigureAwait(false);
            m_reverseConnect.Reload(configuration);
        }

        /// <summary>
        /// Starts the server application after the transport-independent part of
        /// <see cref="ServerBase.StartApplicationAsync"/> completed: creates the
        /// server internals and managers, starts the address space, publishes the
        /// initial node managers and starts the subscription and session managers.
        /// A failed startup releases what it created.
        /// </summary>
        /// <param name="configuration">The configuration of the server.</param>
        /// <param name="cancellationToken">Cancels the startup.</param>
        [SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "The managers are bound to the server internals, which own them; " +
                "CleanupFailedStartupAsync releases those a failed startup did not bind.")]
        public async ValueTask StartAsync(ApplicationConfiguration configuration, CancellationToken cancellationToken)
        {
            m_nodeManagerLifecycle.PrepareForStartup();
            await m_host.EnterServerLockAsync(cancellationToken).ConfigureAwait(false);
            // The managers belong to the datastore once registered with it; until then a
            // failed startup must release them itself.
            SessionManager? unregisteredSessionManager = null;
            // bound to the datastore before the node managers start; a failed
            // startup still has to shut it down.
            SessionManager? boundSessionManager = null;
            SubscriptionManager? unregisteredSubscriptionManager = null;
            // bound and started: a startup that fails later (e.g. in the discovery
            // setup) still has to shut it down before the datastore is disposed.
            SubscriptionManager? boundSubscriptionManager = null;
            // a registered instance stays with its owner and is only shut down.
            bool ownsSessionManager = true;
            bool ownsSubscriptionManager = true;
            NodeManagerLifecycle.InitialPublication? initialPublication = null;
            try
            {
                m_nodeManagerLifecycle.BeginStartup();
                m_logger.ServerStartApplicationApplicationName(configuration.ApplicationName);

                // The nonce length is per server: SessionManager takes the
                // length of the Session nonces it issues, and CreateSession the
                // minimum client nonce length, from this configuration. The
                // process wide Nonce.SetMinNonceValue is not called, so a
                // second server in the process cannot change this one's.

                // create the datastore for the instance; its host is bound with its master below.
                m_host.NodeManagerHost = null;
                m_host.ServerInternal = new ServerInternalData(
                    m_host.ServerProperties!,
                    configuration,
                    m_host.MessageContext,
                    m_host.TimeProvider,
                    m_host.SecurityPolicyRegistry)
                {
                    // the validator CreateSession checks client certificates
                    // with; ActivateSession validates an embedded user token
                    // signing certificate with it.
                    CertificateValidator = m_host.CertificateManager,
                    NamespaceDefaultRolePermissions = m_host.NamespaceDefaultRolePermissions
                };
                m_host.BindSessionEstablishment(m_host.ServerInternal);

                foreach (IUserTokenAuthenticator authenticator in m_host.PreStartAuthenticators)
                {
                    m_host.ServerInternal.IdentityRegistry.Register(authenticator);
                }
                foreach (IIdentityAugmenter augmenter in m_host.PreStartIdentityAugmenters)
                {
                    m_host.ServerInternal.IdentityRegistry.RegisterAugmenter(augmenter);
                }

                m_host.ServerInternal.SetNodeIdFactory(m_host.NodeIdFactory);
                m_host.ServerInternal.SetNodeIdCollisionDetection(m_host.DetectNodeIdCollisions);
                if (m_host.NodeIdFactory is Hosting.IServerPreStartupTask factoryInitialization)
                {
                    await factoryInitialization.OnServerStartingAsync(
                        m_host.ServerInternal,
                        cancellationToken).ConfigureAwait(false);
                }

                var historianRegistry =
                    (Historian.HistorianProviderRegistry)
                        m_host.ServerInternal.HistorianRegistry;
                foreach (StandardServer.HistorianProviderRegistration registration in
                    m_host.HistorianProviders)
                {
                    historianRegistry.RegisterDefault(
                        registration.Provider,
                        registration.OwnsProvider);
                }
                foreach (Hosting.IServerPreStartupTask task in m_host.PreStartupTasks)
                {
                    await task.OnServerStartingAsync(
                        m_host.ServerInternal,
                        cancellationToken).ConfigureAwait(false);
                }

                if (m_components.CreateRoleManager(m_host.ServerInternal, configuration, out bool ownsRoleManager) is { } roleManager)
                {
                    m_host.ServerInternal.SetRoleManager(roleManager, ownsRoleManager);
                }

                if (m_components.CreateUserManagement(m_host.ServerInternal, configuration) is { } userManagement)
                {
                    m_host.ServerInternal.SetUserManagement(userManagement);
                }

                m_host.ServerInternal.SetAuthorizationPolicy(
                    m_components.CreateAuthorizationPolicy(m_host.ServerInternal, configuration));
                m_host.ServerInternal.SetAuditEventSink(
                    m_components.CreateAuditEventSink(
                        m_host.ServerInternal,
                        m_host.ServerInternal.AuditEventSink));
                if (m_components.CreateUrisVersionStore(m_host.ServerInternal, configuration) is { } urisVersionStore)
                {
                    m_host.ServerInternal.SetUrisVersionStore(
                        urisVersionStore,
                        await ServerUrisVersion.LoadNextAsync(
                            urisVersionStore,
                            m_host.ServerInternal.Telemetry,
                            cancellationToken).ConfigureAwait(false));
                }

                if (m_host.ServerInternal.Factory is not EncodeableFactory)
                {
                    throw new NotSupportedException("The server factory does not support prepared publication.");
                }

                // start the session manager and bind it before any node manager is
                // created, so node manager constructors and startup callbacks see a
                // bound SessionManager. It does not depend on the address space.
                m_logger.ServerCreateSessionManager();
                SessionManager sessionManager = m_components.CreateSessionManager(
                    m_host.ServerInternal,
                    configuration,
                    out ownsSessionManager);
                unregisteredSessionManager = sessionManager;
                await sessionManager.StartupAsync(cancellationToken)
                    .ConfigureAwait(false);

                // use event to trigger channel that should not be closed.
                sessionManager.SessionChannelKeepAlive += m_sessionChannelKeepAlive;
                m_host.ServerInternal.BindSessionManager(sessionManager, ownsSessionManager);
                boundSessionManager = sessionManager;
                unregisteredSessionManager = null;

                // create the manager responsible for providing localized string resources.
                m_logger.ServerCreateResourceManager();
                ResourceManager resourceManager = m_components.CreateResourceManager(
                    m_host.ServerInternal,
                    configuration,
                    out bool ownsResourceManager);

                // create the manager responsible for incoming requests.
                m_logger.ServerCreateRequestManager();
                RequestManager requestManager = ServerComponentResolver.CreateRequestManager(m_host.ServerInternal);

                // bound before the node managers are created, like the session manager.
                m_host.ServerInternal.BindRequestManagers(resourceManager, requestManager, ownsResourceManager);

                //create the main node manager factory
                IMainNodeManagerFactory mainNodeManagerFactory = m_components.CreateMainNodeManagerFactory(m_host.ServerInternal, configuration);

                m_host.ServerInternal.SetMainNodeManagerFactory(mainNodeManagerFactory);

                // create the master node manager.
                m_logger.ServerCreateMasterNodeManager();
                IMasterNodeManager masterNodeManager = await m_host.CreateMasterNodeManagerAsync(
                    m_host.ServerInternal,
                    configuration,
                    cancellationToken).ConfigureAwait(false);

                // add the node manager to the datastore.
                m_host.ServerInternal.SetNodeManager(masterNodeManager);

                // Bind the dynamic host once, at the composition root that created the master.
                // CreateMasterNodeManagerAsync is an extensibility point returning the public
                // IMasterNodeManager, so this is the single place the internal capability is
                // resolved; the lifecycle and hosted NodeManagers receive it explicitly.
                IDynamicNodeManagerHost? host = masterNodeManager as IDynamicNodeManagerHost;
                m_host.NodeManagerHost = host;
                if (host is not null)
                {
                    m_nodeManagerLifecycle.InitializeSystemSlots(m_host.ServerInternal, host);
                    host.SetLifetimeOwner(
                        m_host.StopBaseAsync,
                        () => !m_nodeManagerLifecycle.HasPendingShutdownCleanup);
                    host.ValidateStartupFactories();
                }

                // put the node manager into a state that allows it to be used by other objects.
                await masterNodeManager.StartupAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (host is not null)
                {
                    initialPublication = await m_nodeManagerLifecycle
                        .BeginInitialPublicationAsync(
                            m_host.ServerInternal, host.InitialFactories, cancellationToken)
                        .ConfigureAwait(false);
                }

                // create the manager responsible for handling events.
                m_logger.ServerCreateEventManager();
                EventManager eventManager = m_components.CreateEventManager(m_host.ServerInternal, configuration);

                // creates the server object.
                await m_host.ServerInternal.CreateServerObjectAsync(
                    eventManager,
                    resourceManager,
                    requestManager,
                    cancellationToken).ConfigureAwait(false);

                // do any additional processing now that the node manager is up and running.
                m_host.OnNodeManagerStarted(m_host.ServerInternal);

                // run asynchronous post-address-space initialization (e.g. runtime
                // complex-type loading) before the server begins accepting connections.
                await m_host.OnNodeManagerStartedAsync(m_host.ServerInternal, cancellationToken)
                    .ConfigureAwait(false);

                // create the manager responsible for aggregates.
                m_logger.ServerCreateAggregateManager();
                AggregateManager aggregateManager = await ServerComponentResolver.CreateAggregateManagerAsync(
                    m_host.ServerInternal,
                    cancellationToken).ConfigureAwait(false);
                if (configuration.ServerConfiguration is { } serverConfiguration)
                {
                    aggregateManager.MaxMonitoredItemRawValues =
                        serverConfiguration.MaxMonitoredItemAggregateRawValues;
                    aggregateManager.MaxProcessedHistoryRawValues =
                        serverConfiguration.MaxProcessedHistoryRawValues;
                }
                m_host.ServerInternal.SetAggregateManager(aggregateManager);

                // create the manager responsible for modelling rules.
                m_logger.ServerCreateModellingRulesManager();
                m_host.ServerInternal.SetModellingRulesManager(
                    await ServerComponentResolver.CreateModellingRulesManagerAsync(m_host.ServerInternal, cancellationToken).ConfigureAwait(false));

                // create the manager responsible for conformance units / server profiles.
                m_logger.ServerCreateConformanceUnitsManager();
                m_host.ServerInternal.SetConformanceUnitsManager(
                    await ServerComponentResolver.CreateConformanceUnitsManagerAsync(m_host.ServerInternal, cancellationToken).ConfigureAwait(false));

                // describe every namespace the server exposes with a
                // NamespaceMetadata Object (OPC 10000-5) so clients can
                // version-check the models they cache.
                await m_host.PublishNamespaceMetadataAsync(m_host.ServerInternal, cancellationToken)
                    .ConfigureAwait(false);

                //create the MonitoredItemQueueFactory
                IMonitoredItemQueueFactory monitoredItemQueueFactory
                    = m_components.CreateMonitoredItemQueueFactory(
                    m_host.ServerInternal,
                    configuration,
                    out bool ownsMonitoredItemQueueFactory);

                //add the MonitoredItemQueueFactory to the datastore; a factory the server
                //does not own (e.g. supplied by the caller) survives restarts.
                m_host.ServerInternal.SetMonitoredItemQueueFactory(
                    monitoredItemQueueFactory,
                    ownsFactory: ownsMonitoredItemQueueFactory);

                //create the SubscriptionStore
                ISubscriptionStore? subscriptionStore = m_components.CreateSubscriptionStore(
                    m_host.ServerInternal,
                    configuration);

                //add the SubscriptionStore to the datastore
                m_host.ServerInternal.SetSubscriptionStore(subscriptionStore!);

                IHistoryContinuationPointStore? historyContinuationPointStore =
                    m_components.CreateHistoryContinuationPointStore(
                        m_host.ServerInternal,
                        configuration,
                        subscriptionStore);
                if (historyContinuationPointStore != null)
                {
                    m_host.ServerInternal.SetHistoryContinuationPointStore(
                        historyContinuationPointStore);
                }

                // start the subscription manager.
                m_logger.ServerCreateSubscriptionManager();
                (SubscriptionManager subscriptionManager, ownsSubscriptionManager) =
                    await m_components.CreateSubscriptionManagerAsync(
                        m_host.ServerInternal,
                        configuration).ConfigureAwait(false);
                unregisteredSubscriptionManager = subscriptionManager;
                await subscriptionManager.StartupAsync(cancellationToken)
                    .ConfigureAwait(false);

                // add the subscription manager to the datastore, next to the session manager.
                m_host.ServerInternal.SetSessionManager(sessionManager, subscriptionManager, ownsSubscriptionManager);
                boundSubscriptionManager = subscriptionManager;
                unregisteredSubscriptionManager = null;

                // every subsystem is bound; refuse any further binding so nothing can
                // rewire a running server.
                m_host.ServerInternal.CompleteBindPhase();

                m_host.ServerError = null!;

                // setup registration information.
                await m_discoveryRegistration
                    .ConfigureAsync(
                        configuration,
                        m_host.ServerDescription!,
                        m_host.GetBaseDiscoveryUrls())
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException cancellation)
                when (cancellationToken.IsCancellationRequested)
            {
                Exception? publicationFailure = await CleanupFailedStartupAsync(
                    initialPublication,
                    unregisteredSessionManager,
                    boundSessionManager,
                    unregisteredSubscriptionManager,
                    boundSubscriptionManager,
                    ownsSessionManager,
                    ownsSubscriptionManager).ConfigureAwait(false);
                if (publicationFailure is not null)
                {
                    throw new AggregateException(
                        "Startup cancellation and initial-publication cleanup failed.", cancellation, publicationFailure);
                }
                throw;
            }
            catch (Exception e)
            {
                const string message = "Unexpected error starting application";
                m_logger.Message(e, message);
                Exception? publicationFailure = await CleanupFailedStartupAsync(
                    initialPublication,
                    unregisteredSessionManager,
                    boundSessionManager,
                    unregisteredSubscriptionManager,
                    boundSubscriptionManager,
                    ownsSessionManager,
                    ownsSubscriptionManager).ConfigureAwait(false);
                Exception failure = publicationFailure is null
                    ? e
                    : new AggregateException("Startup and initial-publication cleanup failed.", e, publicationFailure);
                var error = new ServiceResultException(
                    failure is ServiceResultException serviceFailure
                        ? serviceFailure.StatusCode
                        : StatusCodes.BadInternalError,
                    message,
                    failure);
                m_host.ServerError = error.Result;
                throw error;
            }
            finally
            {
                m_host.ExitServerLock();
            }

            try
            {
                if (initialPublication is not null)
                {
                    await initialPublication.CompleteAsync().ConfigureAwait(false);
                }
                // later URI changes each raise UrisVersion, also while requests are halted.
                if (m_host.ServerInternal is { } startedServer)
                {
                    await ServerUrisVersion.MarkStartedAsync(startedServer, cancellationToken)
                        .ConfigureAwait(false);
                }
                // Application setup servers enter NoConfiguration (OPC 10000-12 G.2).
                await m_host.SetServerStateAsync(m_host.StartupServerState, cancellationToken)
                    .ConfigureAwait(false);
                m_discoveryRegistration.StartAfterReadiness();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.Message(ex, "A NodeManager failed during startup readiness.");
                Exception? cleanupFailure = initialPublication is null
                    ? null
                    : await initialPublication.AbortAsync().ConfigureAwait(false);
                if (ReferenceEquals(cleanupFailure, ex))
                {
                    cleanupFailure = null;
                }
                try
                {
                    await m_host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                    if (ServiceResult.IsBad(m_host.ServerError))
                    {
                        Exception failure = new ServiceResultException(m_host.ServerError);
                        cleanupFailure = cleanupFailure is null
                            ? failure
                            : new AggregateException(cleanupFailure, failure);
                    }
                }
                catch (Exception cleanupException) when (cleanupException is not OutOfMemoryException)
                {
                    cleanupFailure = cleanupFailure is null
                        ? cleanupException
                        : new AggregateException(cleanupFailure, cleanupException);
                }
                if (cleanupFailure is not null)
                {
                    var failure = new AggregateException(
                        "NodeManager startup readiness and server cleanup failed.", ex, cleanupFailure);
                    m_host.ServerError = new ServiceResult(failure);
                    throw failure;
                }
                m_host.ServerError = new ServiceResult(ex);
                throw;
            }

            // all initialization is complete.
            m_logger.ServerStarted();

            // Surface the live transport listener registry through the
            // ITransportListenerRegistryProvider so consumers such as
            // ServerConfigurationService can drive post-response channel
            // cuts after ApplyChanges (OPC UA Part 12 §7.10.9).
            m_host.ServerInternal.SetTransportListenerRegistry(m_host.GetTransportListeners());

            // Surface the advertised endpoints through the
            // IServerEndpointRegistryProvider so ServerConfigurationService can
            // reject deleting a certificate still referenced by an
            // EndpointDescription (OPC UA Part 12 §7.10.7).
            m_host.ServerInternal.SetServerEndpoints(m_host.GetEndpoints());

            // Endpoint-dependent contributors cannot advertise security profiles during the earlier address-space pass.
            await m_host.ServerInternal.ConformanceUnitsManager.PublishAsync(cancellationToken).ConfigureAwait(false);

            // the reverse connections skip their ticks until the server accepts connections.
            m_reverseConnect.Start(configuration);

            m_host.OnServerStarted(m_host.ServerInternal);

            // OPC 10000-12 §7.8.3: start periodic certificate-expiration and
            // TrustList-staleness alarm monitoring now that the server is
            // running and the subscription/event infrastructure is ready, so
            // alarm transition events can be reported safely.
            m_host.ServerInternal.ServerConfiguration?
                .StartAlarmMonitoring(kCertificateAlarmMonitoringInterval);

            m_configurationReload.Start(configuration);
        }

        /// <summary>
        /// Releases the session and subscription managers that a failed startup
        /// created but did not register with the datastore. The session manager
        /// is shut down so its monitor stops; the subscription manager is only
        /// disposed, so nothing is stored.
        /// </summary>
        private async ValueTask DisposeUnregisteredManagersAsync(
            SessionManager? sessionManager,
            SessionManager? ownedSessionManager,
            SubscriptionManager? subscriptionManager,
            List<Exception> failures)
        {
            if (sessionManager is not null)
            {
                try
                {
                    await sessionManager.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    m_logger.ReleasingManagerOfFailedStartupFailed(e);
                    failures.Add(e);
                }
                try
                {
                    ownedSessionManager?.Dispose();
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    m_logger.ReleasingManagerOfFailedStartupFailed(e);
                    failures.Add(e);
                }
            }

            try
            {
                if (subscriptionManager is IAsyncDisposable asyncSubscriptionManager)
                {
                    await asyncSubscriptionManager.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    subscriptionManager?.Dispose();
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                m_logger.ReleasingManagerOfFailedStartupFailed(e);
                failures.Add(e);
            }
        }

        /// <summary>
        /// Joins the initial commit before reclaiming a partially initialized address space.
        /// </summary>
        /// <returns>The cleanup failures to surface together with the original startup failure.</returns>
        private async ValueTask<Exception?> CleanupFailedStartupAsync(
            NodeManagerLifecycle.InitialPublication? initialPublication,
            SessionManager? sessionManager,
            SessionManager? boundSessionManager,
            SubscriptionManager? subscriptionManager,
            SubscriptionManager? boundSubscriptionManager,
            bool ownsSessionManager,
            bool ownsSubscriptionManager)
        {
            var failures = new List<Exception>();
            if (initialPublication is not null &&
                await initialPublication.AbortAsync().ConfigureAwait(false) is { } publicationFailure)
            {
                failures.Add(publicationFailure);
            }
            await DisposeUnregisteredManagersAsync(
                sessionManager,
                ownsSessionManager ? sessionManager : null,
                ownsSubscriptionManager ? subscriptionManager : null,
                failures).ConfigureAwait(false);
            // the consumer stages this cleanup completed; a failed one retains the
            // datastore and its dependencies for StopAsync to retry, as a failed stop does.
            ShutdownStage stoppedConsumers = ShutdownStage.None;
            bool consumerFailed = false;
            if (boundSubscriptionManager is not null)
            {
                // started and bound, but a later step failed: stop it before its session
                // manager and the datastore it depends on; the datastore disposes it if owned.
                try
                {
                    await boundSubscriptionManager.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
                    stoppedConsumers |= ShutdownStage.Subscriptions;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    m_logger.ReleasingManagerOfFailedStartupFailed(e);
                    failures.Add(e);
                    consumerFailed = true;
                }
            }
            if (boundSessionManager is not null)
            {
                // bound before the node managers started: the datastore disposes it if
                // owned, the startup stops it.
                boundSessionManager.SessionChannelKeepAlive -= m_sessionChannelKeepAlive;
                try
                {
                    await boundSessionManager.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
                    stoppedConsumers |= ShutdownStage.Sessions;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    m_logger.ReleasingManagerOfFailedStartupFailed(e);
                    failures.Add(e);
                    consumerFailed = true;
                }
            }
            ServerInternalData? serverInternal = m_host.ServerInternal;
            if (serverInternal is not null && consumerFailed)
            {
                // a manager may still use the address space and the stores: keep them,
                // and let StopAsync retry only the consumer stages that failed.
                m_shutdownProgress
                    .GetValue(serverInternal, static _ => new ShutdownProgress())
                    .CompletedStages |= stoppedConsumers;
            }
            else if (serverInternal is not null)
            {
                await RunShutdownStageAsync(failures, serverInternal.DrainRoleStateBindingAsync).ConfigureAwait(false);
                if (serverInternal.BoundNodeManager is not null)
                {
                    await RunShutdownStageAsync(
                        failures,
                        () => m_nodeManagerLifecycle
                            .BeginShutdownAsync(serverInternal, CancellationToken.None)).ConfigureAwait(false);
                    await CompleteNodeManagerShutdownAsync(serverInternal, failures).ConfigureAwait(false);
                }
                if (!m_nodeManagerLifecycle.HasPendingShutdownCleanup)
                {
                    await RunShutdownStageAsync(failures, serverInternal.DisposeAsync).ConfigureAwait(false);
                    m_host.ServerInternal = null;
                    m_host.UnbindSessionEstablishment();
                    ReleaseNodeManagerHost();
                }
            }
            return failures.Count == 0
                ? null
                : new AggregateException("Failed startup address-space cleanup failed.", failures);
        }

        /// <summary>
        /// Stops the server application in stages: the shutdown delay, the LDS
        /// registration, the configuration watcher and certificate subscription, and
        /// the server internals. Completed stages are retained so a later stop attempt
        /// only retries the stages that failed.
        /// </summary>
        /// <param name="cancellationToken">Cancels the consumer drains and the wait for the
        /// <see cref="IUrisVersionStore"/>.</param>
        public async ValueTask StopAsync(CancellationToken cancellationToken)
        {
            m_logger.ServerStopping();
            ServerInternalData? serverInternal = m_host.ServerInternal;
            ShutdownProgress progress = serverInternal is null
                ? new ShutdownProgress()
                : m_shutdownProgress.GetValue(serverInternal, static _ => new ShutdownProgress());
            var failures = new List<Exception>();
            m_discoveryRegistration.RequestShutdown();
            await RunShutdownStageOnceAsync(
                progress, ShutdownStage.Delay, failures, () => WaitForShutdownDelayAsync(cancellationToken))
                .ConfigureAwait(false);
            await RunShutdownStageOnceAsync(
                progress, ShutdownStage.Registration, failures, m_discoveryRegistration.StopAsync).ConfigureAwait(false);
            await RunShutdownStageOnceAsync(
                progress, ShutdownStage.ConfigurationWatcher, failures, m_configurationReload.StopAsync)
                .ConfigureAwait(false);
            await RunShutdownStageOnceAsync(progress, ShutdownStage.CertificateSubscription, failures, () =>
            {
                m_configurationReload.DisposeCertificateManagerSubscription();
                return default;
            }).ConfigureAwait(false);
            if ((progress.CompletedStages & ShutdownStage.Registration) != 0)
            {
                await RunShutdownStageOnceAsync(progress, ShutdownStage.Discovery, failures,
                    () => m_discoveryRegistration.UnregisterAsync(cancellationToken)).ConfigureAwait(false);
            }

            if (serverInternal is not null)
            {
                await TearDownServerInternalAsync(serverInternal, progress, failures, cancellationToken)
                    .ConfigureAwait(false);
                if ((progress.CompletedStages & ShutdownStage.Internals) != 0)
                {
                    await m_host.EnterServerLockAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        if (ReferenceEquals(m_host.ServerInternal, serverInternal))
                        {
                            m_host.ServerInternal = null;
                            m_host.UnbindSessionEstablishment();
                            ReleaseNodeManagerHost();
                        }
                    }
                    finally
                    {
                        m_host.ExitServerLock();
                    }
                }
            }
            if (failures.Count != 0)
            {
                throw new AggregateException("One or more server shutdown stages failed.", failures);
            }
        }

        /// <summary>
        /// Stops consumers before retiring their address-space dependencies.
        /// </summary>
        /// <remarks>
        /// Request admission stops and executing requests drain before subscription and session shutdown.
        /// Failed consumer drains retain the address space; independent registration failures do not skip
        /// application cleanup. Successful stages are retained for a later stop attempt. A subsequent
        /// <see cref="ServerBase.StartAsync(ApplicationConfiguration, CancellationToken, System.Uri[])"/>
        /// re-creates the request queue and server internals.
        /// </remarks>
        /// <param name="serverInternal">The server instance being stopped.</param>
        /// <param name="progress">The completed shutdown stages for this server instance.</param>
        /// <param name="failures">The failures to report after independent stages have been attempted.</param>
        /// <param name="cancellationToken">The token used to cancel consumer drains.</param>
        private async Task TearDownServerInternalAsync(
            ServerInternalData serverInternal,
            ShutdownProgress progress,
            List<Exception> failures,
            CancellationToken cancellationToken)
        {
            await RunShutdownStageOnceAsync(
                    progress, ShutdownStage.RequestQueue, failures,
                    () => m_host.StopRequestQueueAsync(cancellationToken))
                .ConfigureAwait(false);
            if ((progress.CompletedStages & ShutdownStage.RequestQueue) == 0)
            {
                // An executing request may still use the address space, so do not retire any of its dependencies.
                return;
            }
            await RunShutdownStageOnceAsync(
                    progress, ShutdownStage.RoleBinding, failures,
                    serverInternal.DrainRoleStateBindingAsync)
                .ConfigureAwait(false);
            await RunShutdownStageOnceAsync(
                    progress, ShutdownStage.LifecyclePreparation, failures,
                    () => m_nodeManagerLifecycle.BeginShutdownAsync(serverInternal, cancellationToken))
                .ConfigureAwait(false);

            await RunShutdownStageOnceAsync(progress, ShutdownStage.Subscriptions, failures, async () =>
            {
                if (SubscriptionManager.Resolve(serverInternal.TryGetSubscriptionManager()) is { } subscriptionManager)
                {
                    await subscriptionManager.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            await RunShutdownStageOnceAsync(progress, ShutdownStage.Sessions, failures, async () =>
            {
                if (SessionManager.Resolve(serverInternal.BoundSessionManager) is { } sessionManager)
                {
                    sessionManager.SessionChannelKeepAlive -= m_sessionChannelKeepAlive;
                    await sessionManager.ShutdownAsync(cancellationToken).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            const ShutdownStage consumers = ShutdownStage.RequestQueue |
                ShutdownStage.RoleBinding |
                ShutdownStage.LifecyclePreparation |
                ShutdownStage.Subscriptions |
                ShutdownStage.Sessions |
                ShutdownStage.ConfigurationWatcher |
                ShutdownStage.CertificateSubscription;
            if ((progress.CompletedStages & consumers) != consumers)
            {
                // Application registrations do not depend on session or subscription teardown; system managers,
                // the core and sessions stay in place until the retry completes the consumer stages.
                if ((progress.CompletedStages & ShutdownStage.LifecyclePreparation) != 0)
                {
                    await RunShutdownStageOnceAsync(
                        progress, ShutdownStage.ApplicationManagers, failures,
                        () => m_nodeManagerLifecycle.CompleteShutdownAsync(
                            serverInternal, retireSystems: false, CancellationToken.None))
                        .ConfigureAwait(false);
                }
            }
            else
            {
                if ((progress.CompletedStages & ShutdownStage.NodeManagers) == 0)
                {
                    // the next run starts with a greater value than the last one saved. If the
                    // wait is cancelled, the address space stays for a later stop attempt: its
                    // cleanup may wait for the same save and cannot be cancelled.
                    int previousFailures = failures.Count;
                    await RunShutdownStageAsync(
                        failures,
                        () => new ValueTask(ServerUrisVersion.WhenSavedAsync(serverInternal, cancellationToken)))
                        .ConfigureAwait(false);
                    if (failures.Count == previousFailures)
                    {
                        await CompleteNodeManagerShutdownAsync(serverInternal, failures).ConfigureAwait(false);
                        if (failures.Count == previousFailures && !m_nodeManagerLifecycle.HasPendingShutdownCleanup)
                        {
                            progress.CompletedStages |= ShutdownStage.NodeManagers;
                        }
                    }
                }
                const ShutdownStage internals = ShutdownStage.NodeManagers |
                    ShutdownStage.Registration |
                    ShutdownStage.Discovery;
                if ((progress.CompletedStages & internals) == internals)
                {
                    await RunShutdownStageOnceAsync(
                        progress, ShutdownStage.Internals, failures, serverInternal.DisposeAsync).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Retries unfinished shutdown stages without replaying successful cleanup.
        /// </summary>
        /// <param name="progress">The shutdown stages completed for the current server internals.</param>
        /// <param name="stage">The stage to run if it has not completed.</param>
        /// <param name="failures">The failures to report after independent stages have been attempted.</param>
        /// <param name="shutdown">The cleanup operation.</param>
        /// <returns>A task completed after the stage succeeds or its failure is recorded.</returns>
        private static async Task RunShutdownStageOnceAsync(
            ShutdownProgress progress,
            ShutdownStage stage,
            List<Exception> failures,
            Func<ValueTask> shutdown)
        {
            if ((progress.CompletedStages & stage) != 0)
            {
                return;
            }
            int previousFailures = failures.Count;
            await RunShutdownStageAsync(failures, shutdown).ConfigureAwait(false);
            if (failures.Count == previousFailures)
            {
                progress.CompletedStages |= stage;
            }
        }

        /// <summary>
        /// Records successful shutdown work for one server instance.
        /// </summary>
        private sealed class ShutdownProgress
        {
            /// <summary>
            /// Gets or sets the stages that completed without failure.
            /// </summary>
            internal ShutdownStage CompletedStages { get; set; }
        }

        /// <summary>
        /// Identifies shutdown stages whose successful completion is retained for retries.
        /// </summary>
        [Flags]
        private enum ShutdownStage
        {
            /// <summary>No shutdown stage has completed.</summary>
            None = 0,

            /// <summary>The connected-client shutdown delay.</summary>
            Delay = 1,

            /// <summary>The discovery registration worker.</summary>
            Registration = 2,

            /// <summary>The configuration watcher.</summary>
            ConfigurationWatcher = 4,

            /// <summary>The certificate change subscription.</summary>
            CertificateSubscription = 8,

            /// <summary>The discovery-server unregistration.</summary>
            Discovery = 16,

            /// <summary>The request queue drain.</summary>
            RequestQueue = 32,

            /// <summary>The role-state binding drain.</summary>
            RoleBinding = 64,

            /// <summary>The accepted NodeManager work drain and shutdown preparation.</summary>
            LifecyclePreparation = 128,

            /// <summary>The subscription workers and subscription cleanup.</summary>
            Subscriptions = 256,

            /// <summary>The session worker and remaining session cleanup.</summary>
            Sessions = 512,

            /// <summary>The application and system NodeManager cleanup.</summary>
            NodeManagers = 1024,

            /// <summary>The server internals disposal.</summary>
            Internals = 2048,

            /// <summary>The application-only NodeManager cleanup performed while consumers are still failing.</summary>
            ApplicationManagers = 4096
        }

        /// <summary>
        /// Reclaims the address space through the same ownership path during shutdown and failed startup.
        /// </summary>
        private async ValueTask CompleteNodeManagerShutdownAsync(
            ServerInternalData serverInternal,
            List<Exception> failures)
        {
            await RunShutdownStageAsync(
                failures,
                () => m_nodeManagerLifecycle
                    .CompleteShutdownAsync(serverInternal, retireSystems: true, CancellationToken.None))
                .ConfigureAwait(false);
            if (!m_nodeManagerLifecycle.HasPendingShutdownCleanup &&
                serverInternal.TryGetNodeManager() is { } master &&
                !ReferenceEquals(master, m_host.NodeManagerHost))
            {
                await RunShutdownStageAsync(
                    failures,
                    () => master.ShutdownAsync(CancellationToken.None)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Drops the host binding once the server internals that own it are released, so a stopped
        /// server does not keep its old master NodeManager and server internals alive. Callers invoke it
        /// only when they clear <c>m_serverInternal</c> for the internals they tore down; every start
        /// resets the binding before creating new internals, so the binding always belongs to them. It
        /// does not depend on <see cref="ServerInternalData.NodeManager"/>, which a failed disposal may
        /// already have cleared before a retried stop gets here.
        /// </summary>
        private void ReleaseNodeManagerHost()
        {
            m_host.NodeManagerHost = null;
        }

        /// <summary>Retains successful shutdown stages without extending a stopped server's lifetime.</summary>
        private readonly ConditionalWeakTable<ServerInternalData, ShutdownProgress> m_shutdownProgress = new();

        /// <summary>
        /// Stops the server when it is stopped: reverse connect first, then the staged shutdown.
        /// </summary>
        /// <param name="cancellationToken">Cancels the consumer drains.</param>
        public ValueTask OnServerStoppingAsync(CancellationToken cancellationToken)
        {
            m_reverseConnect.Stop();
            return StopAsync(cancellationToken);
        }

        /// <summary>
        /// Performs orderly shutdown before releasing registration, configuration and owned server resources.
        /// </summary>
        public async Task DisposeAsync()
        {
            m_reverseConnect.Close();
            var failures = new List<Exception>();
            await RunShutdownStageAsync(failures, () => new ValueTask(LifecycleWaitDiagnostics.WaitAsync(
                m_host.StopAsync(CancellationToken.None).AsTask(),
                m_host.TimeProvider,
                LifecycleWaitDiagnostics.WarningThreshold,
                elapsed => m_logger.LifecycleWaitExceeded(
                    "server StopAsync during disposal",
                    elapsed,
                    "Server resources remain owned until orderly shutdown completes."))))
                .ConfigureAwait(false);

            ServerInternalData? serverInternal = m_host.ServerInternal;
            bool internalsDisposed = serverInternal is null;

            m_discoveryRegistration.RequestShutdown();
            await RunShutdownStageAsync(failures, m_discoveryRegistration.StopAsync).ConfigureAwait(false);
            await RunShutdownStageAsync(failures, m_configurationReload.StopAsync).ConfigureAwait(false);
            RunShutdownStage(failures, m_configurationReload.DisposeCertificateManagerSubscription);

            if (internalsDisposed)
            {
                RunShutdownStage(failures, () => m_nodeManagerLifecycle.Dispose());
                RunShutdownStage(failures, m_admission.DisposeOwnedRateLimiterProvider);
                RunShutdownStage(failures, m_host.DisposeBaseResources);
                try
                {
                    m_admission.ResetOwnedResourceIsolation();
                    m_host.ClearResourceIsolationProvider();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failures.Add(ex);
                }
                RunShutdownStage(failures, m_host.DisposeServerLock);
            }

            ThrowShutdownFailures(failures);
        }

        /// <summary>
        /// Runs a shutdown stage and records its failure, so independent stages still run.
        /// </summary>
        /// <param name="failures">The failures to report after independent stages have been attempted.</param>
        /// <param name="stage">The cleanup operation.</param>
        internal static async Task RunShutdownStageAsync(
            List<Exception> failures,
            Func<ValueTask> stage)
        {
            try
            {
                await stage().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures.Add(ex);
            }
        }

        private static void RunShutdownStage(List<Exception> failures, Action stage)
        {
            try
            {
                stage();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures.Add(ex);
            }
        }

        private static void ThrowShutdownFailures(List<Exception> failures)
        {
            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }
            if (failures.Count > 1)
            {
                throw new AggregateException("One or more server disposal stages failed.", failures);
            }
        }

        /// <summary>
        /// Lets connected clients observe shutdown without blocking the server's asynchronous stop operation.
        /// </summary>
        /// <param name="cancellationToken">The token used to cancel the countdown.</param>
        /// <returns>A task completed when the countdown expires or all clients disconnect.</returns>
        private async ValueTask WaitForShutdownDelayAsync(CancellationToken cancellationToken)
        {
            if (m_host.ServerInternal is not { } server || !BeginShutdownCountdown(server))
            {
                return;
            }
            for (int remaining = m_host.Configuration!.ServerConfiguration!.ShutdownDelay; remaining > 0; remaining--)
            {
                if (!UpdateShutdownCountdown(server, remaining))
                {
                    break;
                }
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Announces shutdown to connected clients before their sessions are terminated.
        /// </summary>
        /// <param name="server">The server whose connected clients should observe shutdown.</param>
        /// <returns>True when connected clients need the configured countdown.</returns>
        private static bool BeginShutdownCountdown(IServerInternal server)
        {
            if (server.SessionManager.GetSessions().Count == 0)
            {
                return false;
            }
            server.UpdateServerStatus(status =>
            {
                status.Value.ShutdownReason = new LocalizedText("en-US", "Application is shutting down.");
                ServerStatusState variable = status!.Variable!;
                variable.ShutdownReason!.Value = new LocalizedText("en-US", "Application is shutting down.");
                status.Value.State = ServerState.Shutdown;
                variable.State!.Value = ServerState.Shutdown;
                variable.ClearChangeMasks(server.DefaultSystemContext, true);
            });
            return true;
        }

        /// <summary>
        /// Publishes the countdown while clients remain connected.
        /// </summary>
        /// <param name="server">The server being stopped.</param>
        /// <param name="remaining">The seconds remaining before session termination.</param>
        /// <returns>True when at least one session is still connected.</returns>
        private bool UpdateShutdownCountdown(IServerInternal server, int remaining)
        {
            server.UpdateServerStatus(status =>
            {
                status.Value.SecondsTillShutdown = (uint)remaining;
                status!.Variable!.SecondsTillShutdown!.Value = (uint)remaining;
                status.Variable.ClearChangeMasks(server.DefaultSystemContext, true);
            });
            int sessionCount = server.SessionManager.GetSessions().Count;
            if (sessionCount == 0)
            {
                return false;
            }
            m_logger.SessionCountActiveSessionsSecondsUntilShutdown(sessionCount, remaining);
            return true;
        }

        /// <summary>
        /// The interval at which the <see cref="ServerConfigurationService"/>
        /// re-evaluates the certificate-expiration and TrustList-staleness
        /// alarms (OPC 10000-12 §7.8.3) once the server is running.
        /// </summary>
        private static readonly TimeSpan kCertificateAlarmMonitoringInterval = TimeSpan.FromSeconds(60);

        private readonly IServerBootstrapHost m_host;
        private readonly ServerComponentResolver m_components;
        private readonly NodeManagerLifecycle m_nodeManagerLifecycle;
        private readonly DiscoveryRegistration m_discoveryRegistration;
        private readonly SessionAdmission m_admission;
        private readonly ServerReverseConnect m_reverseConnect;
        private readonly ServerConfigurationReload m_configurationReload;
        private readonly ILogger m_logger;
        private readonly SessionEventHandler m_sessionChannelKeepAlive;
    }
}
