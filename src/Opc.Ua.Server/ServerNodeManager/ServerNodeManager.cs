// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server.AliasNames;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server node manager: the single owner of namespace 0 and of the server's diagnostics
    /// namespace. It loads namespace 0, binds the ns0 methods it implements (LockServer,
    /// SetSubscriptionDurable, GetMonitoredItems, ResendData, RequestServerStateChange,
    /// ConditionRefresh) and hosts the
    /// server features as typed services: the diagnostics (<see cref="ServerDiagnosticsService"/>),
    /// the capabilities (<see cref="ServerCapabilitiesService"/>), the server configuration
    /// (<see cref="ServerConfigurationService"/>) and the namespace metadata
    /// (<see cref="NamespaceMetadataService"/>).
    /// </summary>
    public partial class ServerNodeManager : AsyncCustomNodeManager, IServerNodeManager, IServerNodeManagerHost
    {
        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        public ServerNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : this(
                  server,
                  configuration,
                  server.Telemetry.CreateLogger<ServerNodeManager>(),
                  timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        public ServerNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger)
            : this(server, configuration, logger, timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the node manager with an explicit
        /// <see cref="TimeProvider"/>.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">
        /// Optional <see cref="TimeProvider"/> used by the diagnostics-scan
        /// and sampling timers and for the scan-throttle wall-clock checks.
        /// When <c>null</c>, the time provider exposed by the server
        /// (via <see cref="ITimeProviderProvider"/>) is used, falling back
        /// to <see cref="TimeProvider.System"/>.
        /// </param>
        /// <param name="aliasNameOptions">
        /// The alias-name address-space options, or <see langword="null"/> to leave
        /// materialization disabled.
        /// </param>
        /// <param name="pushConfiguration">
        /// The collaborators of the push configuration engine, or <see langword="null"/> to host
        /// no <see cref="ServerConfigurationService"/>.
        /// </param>
        public ServerNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider,
            AliasNameServerOptions? aliasNameOptions = null,
            PushConfigurationDependencies? pushConfiguration = null)
            : base(server, configuration, logger)
        {
            TimeProvider diagnosticsTimeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            AliasRoot = "Core";

            string[] namespaceUris =
            [
                Ua.Namespaces.OpcUa,
                Ua.Namespaces.OpcUa + "Diagnostics"
            ];
            SetNamespaces(namespaceUris);

            m_namespaceIndex = Server.NamespaceUris.GetIndexOrAppend(namespaceUris[1]);

            // counter identifiers in the diagnostics namespace rather than
            // the first one, which is the OPC UA namespace this manager only
            // reads. Session and subscription diagnostics come and go under
            // repeating browse names, so browse paths would collide.
            NodeIdFactory = NodeIdFactory
                .WithMode(NodeIdAssignmentMode.Counter)
                .WithDefaultNamespaceIndex(m_namespaceIndex);
            m_diagnostics = new ServerDiagnosticsService(this, diagnosticsTimeProvider, m_logger);
            m_capabilities = new ServerCapabilitiesService(this, m_logger);
            m_durableSubscriptionsEnabled = configuration.ServerConfiguration?
                .DurableSubscriptionsEnabled ??
                false;
            m_aliasNameOptions = aliasNameOptions ?? new AliasNameServerOptions();
            m_namespaceMetadata = new NamespaceMetadataService(this, m_logger);
            if (pushConfiguration != null)
            {
                m_serverConfiguration = new ServerConfigurationService(
                    this,
                    configuration,
                    m_logger,
                    timeProvider,
                    pushConfiguration);
            }
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_diagnostics.Dispose();

                // OPC UA Part 17 — unsubscribe from the alias-name
                // registry so the registry does not hold a stale handler
                // reference into a disposed manager.
                UnwireStandardAliasMethods();

                m_serverConfiguration?.Dispose();
                m_namespaceMetadata.Detach();
            }

            base.Dispose(disposing);
        }

        /// <inheritdoc/>
        protected override async ValueTask DisposeAsyncCore()
        {
            m_diagnostics.StopSampling();
            if (m_aliasRefresh != null)
            {
                await m_aliasRefresh.DisposeAsync().ConfigureAwait(false);
            }
            await m_diagnostics.EnterFinalTransitionAsync().ConfigureAwait(false);
            try
            {
                await m_modifyAddressSpaceSemaphoreSlim.WaitAsync().ConfigureAwait(false);
                try
                {
                    m_capabilities.ClearHistoryCapabilities();
                }
                finally
                {
                    m_modifyAddressSpaceSemaphoreSlim.Release();
                    m_modifyAddressSpaceSemaphoreSlim.Dispose();
                }
            }
            finally
            {
                m_diagnostics.ExitFinalTransition();
            }
            await base.DisposeAsyncCore().ConfigureAwait(false);
        }

        /// <summary>
        /// Does any initialization required before the address space can be used.
        /// </summary>
        /// <remarks>
        /// The externalReferences is an out parameter that allows the node manager to link to nodes
        /// in other node managers. For example, the 'Objects' node is managed by the server node manager (<see cref="ServerNodeManager"/>) and
        /// should have a reference to the root folder node(s) exposed by this node manager.
        /// </remarks>
        public override async ValueTask CreateAddressSpaceAsync(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            await base.CreateAddressSpaceAsync(externalReferences, cancellationToken).ConfigureAwait(false);

            // OPC UA Part 17 — wire the standard well-known Aliases /
            // TagVariables / Topics methods through the server-wide
            // IAliasNameStoreRegistry. See ServerNodeManager.AliasNames.cs.
            WireStandardAliasMethods();

            if (m_aliasNameOptions.MaterializeAliasNodes)
            {
                await MaterializeRegisteredAliasNameNodesAsync(externalReferences, cancellationToken)
                    .ConfigureAwait(false);
                if (m_aliasNameOptions.RefreshAliasNodesOnChange)
                {
                    EnableAliasNameRefresh();
                }
            }

            m_namespaceMetadata.Attach(SystemContext);

            if (m_serverConfiguration != null)
            {
                await m_serverConfiguration
                    .CreateCertificateAlarmsAsync(SystemContext, externalReferences, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Called when a client sets a subscription as durable.
        /// </summary>
        protected ServiceResult OnSetSubscriptionDurable(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint subscriptionId,
            uint lifetimeInHours,
            ref uint revisedLifetimeInHours)
        {
            return Server.SubscriptionManager.SetSubscriptionDurable(
                context,
                subscriptionId,
                lifetimeInHours,
                out revisedLifetimeInHours);
        }

        /// <summary>
        /// Called when a client gets the monitored items of a subscription.
        /// </summary>
        protected ValueTask<GetMonitoredItemsMethodStateResult> OnGetMonitoredItems(
            NodeCallbackContext context,
            GetMonitoredItemsMethodState method,
            NodeId objectId,
            uint subscriptionId)
        {
            if (!Server.SubscriptionManager.TryGetSubscription(subscriptionId, out ISubscription? subscription))
            {
                return new ValueTask<GetMonitoredItemsMethodStateResult>(StatusCodes.BadSubscriptionIdInvalid);
            }

            NodeId sessionId = context.SessionId;
            if (sessionId.IsNull ||
                subscription.SessionId.IsNull ||
                !subscription.SessionId.Equals(sessionId))
            {
                // user tries to access subscription of different session
                return new ValueTask<GetMonitoredItemsMethodStateResult>(StatusCodes.BadUserAccessDenied);
            }

            subscription.GetMonitoredItems(
                out ArrayOf<uint> serverHandles,
                out ArrayOf<uint> clientHandles);

            return new ValueTask<GetMonitoredItemsMethodStateResult>(
                new GetMonitoredItemsMethodStateResult
                {
                    ServerHandles = serverHandles,
                    ClientHandles = clientHandles
                });
        }

        /// <summary>
        /// Called when a client initiates resending of all data monitored items in a Subscription.
        /// </summary>
        protected ValueTask<ResendDataMethodStateResult> OnResendData(
            NodeCallbackContext context,
            ResendDataMethodState method,
            NodeId objectId,
            uint subscriptionId)
        {
            if (!Server.SubscriptionManager.TryGetSubscription(subscriptionId, out ISubscription? subscription))
            {
                return new ValueTask<ResendDataMethodStateResult>(StatusCodes.BadSubscriptionIdInvalid);
            }

            if (context.SystemContext is not ServerSystemContext session ||
                (subscription.SessionId != null! && !subscription.SessionId.Equals(session.SessionId)))
            {
                // user tries to access subscription of different session
                return new ValueTask<ResendDataMethodStateResult>(StatusCodes.BadUserAccessDenied);
            }

            subscription.ResendData(session.OperationContext!);

            return new ValueTask<ResendDataMethodStateResult>(ServiceResult.Good);
        }

        /// <summary>
        /// The default handler of <c>Server.RequestServerStateChange</c> (OPC 10000-5 §9.4).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The caller needs administrator access (<see cref="RoleAuthorizationGate.CheckAdmin"/>).
        /// The core server cannot move itself into a state that stops request processing (every
        /// state other than Running and NoConfiguration halts the service gate, so the server could
        /// not be brought back by a later call), it cannot restart itself, and it does not enter
        /// or leave NoConfiguration on request because that state belongs to application setup
        /// (OPC 10000-12 Annex G.2). It therefore accepts only a request for the state it is in
        /// when that state serves requests and rejects everything else with
        /// <c>Bad_InvalidState</c>, which §9.4 defines for a state the server does not accept.
        /// An accepted Running request publishes <c>EstimatedReturnTime</c> as null; an accepted
        /// NoConfiguration request publishes the supplied time.
        /// </para>
        /// <para>
        /// Hosts that support further states replace this handler, for example with the
        /// <c>AddRequestServerStateChange</c> wiring of the redundancy package, which assigns
        /// <see cref="RequestServerStateChangeMethodState.OnCall"/> once the server has started.
        /// </para>
        /// </remarks>
        protected ValueTask<RequestServerStateChangeMethodStateResult> OnRequestServerStateChange(
            NodeCallbackContext context,
            RequestServerStateChangeMethodState method,
            NodeId objectId,
            ServerState state,
            DateTimeUtc estimatedReturnTime,
            uint secondsTillShutdown,
            LocalizedText reason,
            bool restart)
        {
            ServiceResult access = RoleAuthorizationGate.CheckAdmin(context.SystemContext);
            if (ServiceResult.IsBad(access))
            {
                return new ValueTask<RequestServerStateChangeMethodStateResult>(access);
            }

            if (restart)
            {
                return new ValueTask<RequestServerStateChangeMethodStateResult>(ServiceResult.Create(
                    StatusCodes.BadInvalidState,
                    "The server cannot restart itself."));
            }

            ServerState currentState = Server.CurrentState;
            if (state != currentState || state is not (ServerState.Running or ServerState.NoConfiguration))
            {
                return new ValueTask<RequestServerStateChangeMethodStateResult>(ServiceResult.Create(
                    StatusCodes.BadInvalidState,
                    "The server does not accept a change to the requested state."));
            }

            // OPC 10000-5 §9.4: estimatedReturnTime is ignored and published as null for Running.
            DateTimeUtc publishedReturnTime = state == ServerState.Running
                ? DateTimeUtc.MinValue
                : estimatedReturnTime;
            if (Server.ServerObject?.EstimatedReturnTime is { } estimatedReturnTimeNode &&
                estimatedReturnTimeNode.Value != publishedReturnTime)
            {
                estimatedReturnTimeNode.Value = publishedReturnTime;
                estimatedReturnTimeNode.ClearChangeMasks(SystemContext, false);
            }

            return new ValueTask<RequestServerStateChangeMethodStateResult>(ServiceResult.Good);
        }

        /// <summary>
        /// Called when a client locks the server.
        /// </summary>
        public ServiceResult OnLockServer(
            ISystemContext context,
            MethodState method,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            var systemContext = context as ServerSystemContext;

            if (m_serverLockHolder != null! && !m_serverLockHolder.IsNull && !m_serverLockHolder.Equals(systemContext?.SessionId))
            {
                return StatusCodes.BadSessionIdInvalid;
            }

            m_serverLockHolder = systemContext?.SessionId ?? NodeId.Null;

            return ServiceResult.Good;
        }

        /// <summary>
        /// Called when a client locks the server.
        /// </summary>
        protected ServiceResult OnUnlockServer(
            ISystemContext context,
            MethodState method,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments)
        {
            var systemContext = context as ServerSystemContext;

            if (m_serverLockHolder != null! && !m_serverLockHolder.IsNull && !m_serverLockHolder.Equals(systemContext?.SessionId))
            {
                return StatusCodes.BadSessionIdInvalid;
            }

            m_serverLockHolder = default;

            return ServiceResult.Good;
        }

        /// <summary>
        /// Loads a node set from a file or resource and adds them to the set of predefined nodes.
        /// </summary>
        protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(
            ISystemContext context,
            CancellationToken cancellationToken = default)
        {
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUa(context);

            AddSdkImplementedOptionalChildren(context, nodes);

            return new ValueTask<NodeStateCollection>(nodes);
        }

        /// <summary>
        /// Programmatically adds Optional children of the well-known
        /// singletons that this SDK implements. Hook for subclasses that
        /// override <see cref="LoadPredefinedNodesAsync"/> — call after the
        /// base collection is built to preserve SDK-visible behaviour.
        /// </summary>
        protected virtual void AddSdkImplementedOptionalChildren(
            ISystemContext context,
            NodeStateCollection nodes)
        {
            foreach (NodeState node in nodes)
            {
                switch (node)
                {
                    case ServerObjectState serverObject:
                        AddServerSdkOptionalChildren(context, serverObject);
                        break;
                    case HistoryServerCapabilitiesState historyCaps:
                        AddHistoryCapabilitiesSdkOptionalChildren(context, historyCaps);
                        break;
                    case RoleState roleState:
                        AddWellKnownRoleSdkOptionalChildren(context, roleState);
                        break;
                    case NamespaceMetadataState metadataState:
                        AddOpcUaNamespaceMetadataSdkOptionalChildren(context, metadataState);
                        break;
                    case AliasNameCategoryState aliasCategory:
                        AddAliasNameCategorySdkOptionalChildren(context, aliasCategory);
                        break;
                }
            }
        }

        private void AddServerSdkOptionalChildren(
            ISystemContext context,
            ServerObjectState serverObject)
        {
            serverObject
                .AddGetMonitoredItems(context)
                .AddResendData(context)
                .AddSetSubscriptionDurable(context,
                    m_durableSubscriptionsEnabled,
                    _ => { })
                .AddNamespaces(context)
                .AddUrisVersion(context)
                .AddEstimatedReturnTime(context)
                .AddRequestServerStateChange(context)
                .AddLocalTime(context);

            if (serverObject.ServerCapabilities != null)
            {
                AddServerCapabilitiesSdkOptionalChildren(
                    context, serverObject.ServerCapabilities);
            }
            // The base ServerRedundancyType only declares the optional
            // RedundantServerArray. The mode-specific subtype
            // (TransparentRedundancyType / NonTransparentRedundancyType) and
            // its generated children (CurrentServerId / ServerUriArray) are
            // materialised from the configured RedundancySupport mode at
            // server startup by Opc.Ua.Redundancy.Server, which promotes this
            // node to the correct subtype while preserving the well-known
            // RedundantServerArray NodeId assigned here.
            serverObject.ServerRedundancy?.AddRedundantServerArray(context);
        }

        private static void AddServerCapabilitiesSdkOptionalChildren(
            ISystemContext context,
            ServerCapabilitiesState serverCapabilities)
        {
            serverCapabilities
                .AddMaxArrayLength(context)
                .AddMaxStringLength(context)
                .AddMaxByteStringLength(context)
                .AddMaxSessions(context)
                .AddMaxSubscriptions(context)
                .AddMaxMonitoredItems(context)
                .AddMaxSubscriptionsPerSession(context)
                .AddMaxMonitoredItemsPerSubscription(context)
                .AddMaxSelectClauseParameters(context)
                .AddMaxWhereClauseParameters(context)
                .AddMaxMonitoredItemsQueueSize(context)
                .AddConformanceUnits(context)
                .AddRoleSet(context)
                .AddOperationLimits(context)
                .OperationLimits!
                    .AddMaxNodesPerRead(context)
                    .AddMaxNodesPerHistoryReadData(context)
                    .AddMaxNodesPerHistoryReadEvents(context)
                    .AddMaxNodesPerWrite(context)
                    .AddMaxNodesPerHistoryUpdateData(context)
                    .AddMaxNodesPerHistoryUpdateEvents(context)
                    .AddMaxNodesPerMethodCall(context)
                    .AddMaxNodesPerBrowse(context)
                    .AddMaxNodesPerRegisterNodes(context)
                    .AddMaxNodesPerTranslateBrowsePathsToNodeIds(context)
                    .AddMaxNodesPerNodeManagement(context)
                    .AddMaxMonitoredItemsPerCall(context);
        }

        private static void AddHistoryCapabilitiesSdkOptionalChildren(
            ISystemContext context,
            HistoryServerCapabilitiesState historyCaps)
        {
            historyCaps.AddServerTimestampSupported(context);
        }

        private static void AddOpcUaNamespaceMetadataSdkOptionalChildren(
            ISystemContext context,
            NamespaceMetadataState metadataState)
        {
            if (metadataState.NodeId.IdType != IdType.Numeric ||
                metadataState.NodeId.NamespaceIndex != 0 ||
                !metadataState.NodeId.TryGetValue(out uint numericId) ||
                numericId != Objects.OPCUANamespaceMetadata)
            {
                return;
            }
            metadataState
                .AddDefaultRolePermissions(context)
                .AddDefaultUserRolePermissions(context)
                .AddDefaultAccessRestrictions(context);
        }

        private static void AddAliasNameCategorySdkOptionalChildren(
            ISystemContext context,
            AliasNameCategoryState category)
        {
            if (category.NodeId.IdType != IdType.Numeric ||
                category.NodeId.NamespaceIndex != 0 ||
                !category.NodeId.TryGetValue(out uint numericId) ||
                numericId != Objects.Aliases)
            {
                return;
            }
            category.AddLastChange(context);
        }

        /// <summary>
        /// Programmatically re-adds the Optional RoleType children for the
        /// six modifiable well-known roles (Observer, Operator, Engineer,
        /// Supervisor, ConfigureAdmin, SecurityAdmin)
        /// so <see cref="RoleStateBinding"/> finds them and
        /// can wire OnCallAsync delegates and OnWriteValue handlers.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The three immutable roles (Anonymous, AuthenticatedUser,
        /// TrustedApplication) do not have well-known instance NodeIds for
        /// the Optional methods/properties.
        /// </para>
        /// </remarks>
        private static void AddWellKnownRoleSdkOptionalChildren(
            ISystemContext context,
            RoleState roleState)
        {
            if (roleState.NodeId.IdType != IdType.Numeric ||
                roleState.NodeId.NamespaceIndex != 0 ||
                !roleState.NodeId.TryGetValue(out uint numericId))
            {
                return;
            }
            switch (numericId)
            {
                case Objects.WellKnownRole_Observer:
                case Objects.WellKnownRole_Operator:
                case Objects.WellKnownRole_Engineer:
                case Objects.WellKnownRole_Supervisor:
                case Objects.WellKnownRole_ConfigureAdmin:
                case Objects.WellKnownRole_SecurityAdmin:
                    AddWellKnownRoleChildren(context, roleState);
                    break;
            }
        }

        private static void AddWellKnownRoleChildren(
            ISystemContext context,
            RoleState role)
        {
            role
                .AddApplications(context)
                .AddApplicationsExclude(context)
                .AddEndpoints(context)
                .AddEndpointsExclude(context)
                .AddCustomConfiguration(context)
                .AddAddIdentity(context)
                .AddRemoveIdentity(context)
                .AddAddApplication(context)
                .AddRemoveApplication(context)
                .AddAddEndpoint(context)
                .AddRemoveEndpoint(context);
        }

        /// <summary>
        /// Replaces the generic node with a node specific to the model.
        /// </summary>
        protected override async ValueTask<NodeState> AddBehaviourToPredefinedNodeAsync(
            ISystemContext context,
            NodeState predefinedNode,
            CancellationToken cancellationToken = default)
        {
            if (m_serverConfiguration != null &&
                predefinedNode is BaseObjectState configurationNode &&
                m_serverConfiguration.ReplacePredefinedNode(context, configurationNode) is { } activeConfigurationNode)
            {
                return activeConfigurationNode;
            }

            if (predefinedNode is not BaseObjectState passiveNode)
            {
                if (predefinedNode is not MethodState passiveMethod)
                {
                    return predefinedNode;
                }

                if (passiveMethod.NodeId == MethodIds.ConditionType_ConditionRefresh)
                {
                    var activeNode = (ConditionRefreshMethodState)passiveMethod;

                    activeNode.OnCall = (c, m, o, subscriptionId) =>
                        new ValueTask<ConditionRefreshMethodStateResult>(OnConditionRefresh(c.SystemContext, m, o, subscriptionId));
                }
                else if (passiveMethod.NodeId == MethodIds.ConditionType_ConditionRefresh2)
                {
                    var activeNode = (ConditionRefresh2MethodState)passiveMethod;

                    activeNode.OnCall = (c, m, o, subscriptionId, monitoredItemId) =>
                        new ValueTask<ConditionRefresh2MethodStateResult>(
                            OnConditionRefresh2(c.SystemContext, m, o, subscriptionId, monitoredItemId));
                }
                else if (passiveMethod.NodeId == MethodIds.Server_SetSubscriptionDurable)
                {
                    var activeNode = (SetSubscriptionDurableMethodState)passiveMethod;
                    if (m_durableSubscriptionsEnabled)
                    {
                        activeNode.OnCall = (c, m, o, subscriptionId, lifetimeInHours) =>
                        {
                            uint revisedLifetimeInHours = 0;
                            ServiceResult result = OnSetSubscriptionDurable(
                                c.SystemContext, m, o, subscriptionId, lifetimeInHours, ref revisedLifetimeInHours);
                            return new ValueTask<SetSubscriptionDurableMethodStateResult>(
                                new SetSubscriptionDurableMethodStateResult
                                {
                                    ServiceResult = result,
                                    RevisedLifetimeInHours = revisedLifetimeInHours
                                });
                        };
                    }
                }
                else if (passiveMethod.NodeId == MethodIds.Server_GetMonitoredItems)
                {
                    var activeNode = (GetMonitoredItemsMethodState)passiveMethod;
                    activeNode.OnCall = OnGetMonitoredItems;
                }
                else if (passiveMethod.NodeId == MethodIds.Server_ResendData)
                {
                    var activeNode = (ResendDataMethodState)passiveMethod;
                    activeNode.OnCall = OnResendData;
                }
                else if (passiveMethod.NodeId == MethodIds.Server_RequestServerStateChange)
                {
                    var activeNode = (RequestServerStateChangeMethodState)passiveMethod;
                    activeNode.OnCall = OnRequestServerStateChange;
                }

                return predefinedNode;
            }

            NodeId typeId = passiveNode.TypeDefinitionId;

            if (!IsNodeIdInNamespace(typeId) || !typeId.TryGetValue(out uint numericId))
            {
                return predefinedNode;
            }

            switch (numericId)
            {
                case ObjectTypes.ServerType:
                    // add the server object as the root notifier.
                    await AddRootNotifierAsync(passiveNode, cancellationToken).ConfigureAwait(false);
                    return passiveNode;
            }

            return predefinedNode;
        }

        /// <summary>
        /// Handles a request to refresh conditions for a subscription.
        /// </summary>
        protected ServiceResult OnConditionRefresh(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint subscriptionId)
        {
            ServerSystemContext systemContext = context as ServerSystemContext ?? SystemContext;

            Server.ConditionRefresh(systemContext.OperationContext!, subscriptionId);

            return ServiceResult.Good;
        }

        /// <summary>
        /// Handles a request to refresh conditions for a subscription and specific monitored item.
        /// </summary>
        protected ServiceResult OnConditionRefresh2(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint subscriptionId,
            uint monitoredItemId)
        {
            ServerSystemContext systemContext = context as ServerSystemContext ?? SystemContext;

            Server.ConditionRefresh2(
                systemContext.OperationContext!,
                subscriptionId,
                monitoredItemId);

            return ServiceResult.Good;
        }

        /// <summary>
        /// Validates the view description passed to a browse request (throws on error).
        /// </summary>
        protected override void ValidateViewDescription(
            ServerSystemContext context,
            ViewDescription view)
        {
            // always accept all views so the root nodes appear in the view, but
            // still reject inconsistent timestamp/version parameters.
            ViewDescriptionValidator.ValidateParameters(view);
        }

        /// <summary>
        /// Called after creating a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        protected override void OnMonitoredItemCreated(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            m_diagnostics.OnMonitoredItemCreated(handle, monitoredItem);
        }

        /// <summary>
        /// Called after deleting a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected override ValueTask OnMonitoredItemDeletedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken = default)
        {
            m_diagnostics.OnMonitoredItemDeleted(handle, monitoredItem);
            return new ValueTask();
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
        protected override ValueTask OnMonitoringModeChangedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode,
            CancellationToken cancellationToken = default)
        {
            m_diagnostics.OnMonitoringModeChanged(handle, previousMode, monitoringMode);
            return default;
        }

        /// <inheritdoc/>
        IServerInternal IServerNodeManagerHost.Server => Server;

        /// <inheritdoc/>
        IAsyncNodeManager IServerNodeManagerHost.NodeManager => this;

        /// <inheritdoc/>
        ServerSystemContext IServerNodeManagerHost.SystemContext => SystemContext;

        /// <inheritdoc/>
        ushort IServerNodeManagerHost.DiagnosticsNamespaceIndex => m_namespaceIndex;

        /// <inheritdoc/>
        T IServerNodeManagerHost.FindPredefinedNode<T>(NodeId nodeId)
        {
            return FindPredefinedNode<T>(nodeId);
        }

        /// <inheritdoc/>
        bool IServerNodeManagerHost.ContainsPredefinedNode(NodeId nodeId)
        {
            return PredefinedNodes.ContainsKey(nodeId);
        }

        /// <inheritdoc/>
        ValueTask<NodeId> IServerNodeManagerHost.CreateNodeAsync(
            ServerSystemContext context,
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance,
            CancellationToken cancellationToken)
        {
            return CreateNodeAsync(context, parentId, referenceTypeId, browseName, instance, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask IServerNodeManagerHost.AddPredefinedNodeAsync(NodeState node, CancellationToken cancellationToken)
        {
            return AddPredefinedNodeAsync(node, cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask<bool> IServerNodeManagerHost.DeleteNodeAsync(
            ServerSystemContext context,
            NodeId nodeId,
            CancellationToken cancellationToken)
        {
            return DeleteNodeAsync(context, nodeId, cancellationToken);
        }

        /// <inheritdoc/>
        HostOperation IServerNodeManagerHost.BeginOperation()
        {
            return HostOperation.Begin(this);
        }

        /// <inheritdoc/>
        ValueTask<HostOperation> IServerNodeManagerHost.EnterAddressSpaceAsync(CancellationToken cancellationToken)
        {
            return HostOperation.EnterAsync(this, cancellationToken);
        }

        /// <inheritdoc/>
        void IServerNodeManagerHost.ExitAddressSpace()
        {
            m_modifyAddressSpaceSemaphoreSlim.Release();
        }

        /// <inheritdoc/>
        void IServerNodeManagerHost.ReleaseServerLock(NodeId sessionId)
        {
            if (m_serverLockHolder == sessionId)
            {
                m_serverLockHolder = default;
            }
        }

        /// <summary>
        /// An operation of the server node manager tracked for a hosted service; disposing it
        /// completes the operation.
        /// </summary>
        internal readonly struct HostOperation : IDisposable
        {
            private HostOperation(NodeManagerOperation operation)
            {
                m_operation = operation;
            }

            /// <summary>
            /// Tracks an operation without acquiring address-space access.
            /// </summary>
            internal static HostOperation Begin(ServerNodeManager owner)
            {
                return new HostOperation(owner.BeginNodeManagerOperation());
            }

            /// <summary>
            /// Tracks a diagnostics operation and acquires address-space access unless the node manager is stopping.
            /// </summary>
            internal static async ValueTask<HostOperation> EnterAsync(ServerNodeManager owner, CancellationToken ct)
            {
                NodeManagerOperation operation = owner.BeginNodeManagerOperation();
                bool acquired = false;
                try
                {
                    await owner.m_modifyAddressSpaceSemaphoreSlim.WaitAsync(ct).ConfigureAwait(false);
                    acquired = true;
                    owner.ThrowIfNodeManagerStopping();
                    return new HostOperation(operation);
                }
                catch
                {
                    if (acquired)
                    {
                        owner.m_modifyAddressSpaceSemaphoreSlim.Release();
                    }
                    operation.Dispose();
                    throw;
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                m_operation.Dispose();
            }

            private readonly NodeManagerOperation m_operation;
        }

        private readonly SemaphoreSlim m_modifyAddressSpaceSemaphoreSlim = new(1, 1);
        private readonly ServerDiagnosticsService m_diagnostics;
        private readonly ServerCapabilitiesService m_capabilities;
        private readonly ushort m_namespaceIndex;
        private readonly bool m_durableSubscriptionsEnabled;
        private NodeId m_serverLockHolder;
    }

    /// <summary>
    /// Source-generated log messages for ServerNodeManager and the services it hosts.
    /// </summary>
    internal static partial class ServerNodeManagerLog
    {
        /// <summary>
        /// Logs an unexpected exception while scanning server diagnostics.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.ServerNodeManager + 0, Level = LogLevel.Error,
            Message = "Unexpected error during diagnostics scan.")]
        public static partial void UnexpectedErrorDuringDiagnosticsScan(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs a provider skipped while aggregating historian capabilities.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.ServerNodeManager + 1,
            Level = LogLevel.Warning,
            Message = "Historian capability rollup skipped provider {ProviderType}.")]
        public static partial void HistorianCapabilityRollupFailed(
            this ILogger logger,
            string providerType,
            Exception exception);
    }
}
