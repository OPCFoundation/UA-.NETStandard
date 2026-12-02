// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The Server Configuration Node Manager. It owns the OPC 10000-12 <c>ServerConfiguration</c>,
    /// <c>KeyCredentialConfiguration</c> and <c>UserManagement</c> subtrees of the OPC UA
    /// namespace; the <see cref="DiagnosticsNodeManager"/> hosts the rest of that namespace and
    /// the diagnostics namespace. Push configuration (certificate methods, ApplyChanges, TrustList
    /// effects, KeyCredential push) is not implemented here: this manager composes one
    /// <c>ServerPushConfiguration</c> engine and hands it the ServerConfiguration nodes to wire.
    /// This file holds construction, address-space setup, node hosting and lifecycle; certificate
    /// alarms and namespace metadata live in the sibling <c>ConfigurationNodeManager.*.cs</c> files.
    /// </summary>
    public partial class ConfigurationNodeManager :
        AsyncCustomNodeManager,
        IConfigurationNodeManager,
        INodeManagerShutdown,
        IKeyCredentialPushHost
    {
        /// <summary>
        /// Initializes the configuration and diagnostics manager.
        /// </summary>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : this(server, configuration, server.Telemetry.CreateLogger<ConfigurationNodeManager>(), timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the configuration and diagnostics manager.
        /// </summary>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger)
            : this(server, configuration, logger, timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the configuration and diagnostics manager with an
        /// explicit <see cref="TimeProvider"/>.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">
        /// Optional <see cref="TimeProvider"/> used by the certificate-alarm
        /// timer and by the "apply changes" delay. When <c>null</c>, the time
        /// provider exposed by the server (via <see cref="ITimeProviderProvider"/>)
        /// is used, falling back to <see cref="TimeProvider.System"/>.
        /// </param>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider)
            : this(server, configuration, logger, timeProvider, coordinator: null, pendingKeyStore: null)
        {
        }

        /// <summary>
        /// Initializes the configuration and diagnostics manager with an
        /// explicit PushManagement transaction coordinator and pending-key
        /// store, replacing the defaults this manager would otherwise
        /// create for itself.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">
        /// Optional <see cref="TimeProvider"/> used by the certificate-alarm
        /// timer and by the "apply changes" delay. When <c>null</c>, the time
        /// provider exposed by the server (via <see cref="ITimeProviderProvider"/>)
        /// is used, falling back to <see cref="TimeProvider.System"/>.
        /// </param>
        /// <param name="coordinator">
        /// The shared PushManagement transaction coordinator (OPC 10000-12
        /// §§7.10.2-7.10.11). When <see langword="null"/>, a private
        /// <see cref="PushConfigurationTransactionCoordinator"/> is created.
        /// </param>
        /// <param name="pendingKeyStore">
        /// The store used to persist regenerated signing-request private
        /// keys (§7.10.10). When <see langword="null"/>, a private
        /// <see cref="DirectoryPendingCertificateKeyStore"/> is created.
        /// </param>
        /// <param name="keyGenerator">
        /// The generator that creates the regenerated signing-request key,
        /// genuinely incorporating the caller-supplied nonce entropy
        /// (§7.10.10). When <see langword="null"/>, a private
        /// <see cref="AdditionalEntropyCertificateKeyGenerator"/> is created.
        /// </param>
        /// <param name="trustListEffectHandler">
        /// Applies the post-<c>ApplyChanges</c> TrustList effects of
        /// §7.10.9 (force affected SecureChannels to renegotiate; close
        /// Sessions/Subscriptions whose certificate user identity is no
        /// longer valid). When <see langword="null"/>, a private
        /// <see cref="PushConfigurationTrustListEffectHandler"/> is created.
        /// </param>
        /// <param name="serverConfigurationOptions">
        /// Configures the Optional <c>ServerConfigurationType</c> surface of
        /// OPC 10000-12 §7.10.3: the <c>HasSecureElement</c> and
        /// <c>InApplicationSetup</c> Properties, the
        /// <c>ResetToServerDefaults</c> Method (§7.10.13), and the
        /// <c>ConfigurationFile</c> Object (§7.10.20). Each member is only
        /// exposed when configured; when <see langword="null"/> none of those
        /// Optional members are exposed. The identity Properties
        /// (<c>ApplicationUri</c>, <c>ProductUri</c>, <c>ApplicationType</c>,
        /// <c>ApplicationNames</c>) are always exposed from the
        /// <see cref="ApplicationConfiguration"/>.
        /// </param>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider,
            IPushConfigurationTransactionCoordinator? coordinator,
            IPendingCertificateKeyStore? pendingKeyStore,
            IPushCertificateKeyGenerator? keyGenerator = null,
            IPushConfigurationTrustListEffectHandler? trustListEffectHandler = null,
            ServerConfigurationOptions? serverConfigurationOptions = null)
            : base(server, configuration, logger, Ua.Namespaces.OpcUa, Ua.Namespaces.OpcUa + "Diagnostics")
        {
            m_configuration = configuration;

            // New nodes (certificate-group alarms, namespace metadata, KeyCredential
            // services) are created in the diagnostics namespace, as before the split.
            // They take string browse-path identifiers, which cannot collide with the
            // numeric counter identifiers the diagnostics node manager assigns there.
            // The mode is set explicitly: an inherited numeric (hashed) mode could collide
            // with those counters, and an inherited None mode would mint no identifiers.
            NodeIdFactory = NodeIdFactory
                .WithMode(NodeIdAssignmentMode.String)
                .WithDefaultNamespaceIndex(
                    Server.NamespaceUris.GetIndexOrAppend(Ua.Namespaces.OpcUa + "Diagnostics"));
            m_namespaceMetadata = new NamespaceMetadataRegistry(this, m_logger);
            m_push = new ServerPushConfiguration(
                server,
                configuration,
                m_logger,
                SystemContext,
                timeProvider,
                coordinator,
                pendingKeyStore,
                keyGenerator,
                trustListEffectHandler,
                serverConfigurationOptions);
            m_keyCredentialPush = new KeyCredentialPushBinder(this, m_push);
        }

        /// <inheritdoc/>
        public TimeSpan ApplyChangesGracePeriod
        {
            get => m_push.ApplyChangesGracePeriod;
            set => m_push.ApplyChangesGracePeriod = value;
        }

        /// <summary>
        /// The composed push configuration engine.
        /// </summary>
        internal ServerPushConfiguration PushConfiguration => m_push;

        /// <summary>
        /// The certificate push methods composed by this node manager.
        /// </summary>
        internal ServerCertificatePush CertificatePush => m_push.CertificatePush;

        /// <summary>
        /// Replaces the generic node with a node specific to the model.
        /// </summary>
        protected override async ValueTask<NodeState> AddBehaviourToPredefinedNodeAsync(
            ISystemContext context,
            NodeState predefinedNode,
            CancellationToken cancellationToken = default)
        {
            if (predefinedNode is BaseObjectState passiveNode)
            {
                NodeId typeId = passiveNode.TypeDefinitionId;
                if (IsNodeIdInNamespace(typeId) && typeId.TryGetValue(out uint numericId))
                {
                    switch (numericId)
                    {
                        case ObjectTypes.ServerConfigurationType:
                        {
                            var activeNode = (ServerConfigurationState)passiveNode;

                            activeNode
                                .AddGetCertificates(context)
                                .AddCreateSelfSignedCertificate(context)
                                .AddDeleteCertificate(context)
                                .AddCancelChanges(context)
                                .AddSupportsTransactions(context)
                                .AddTransactionDiagnostics(context);

                            // OPC 10000-12 §7.10.3 identity Properties are always
                            // known from the ApplicationConfiguration and are
                            // therefore always exposed.
                            activeNode
                                .AddApplicationUri(context)
                                .AddProductUri(context)
                                .AddApplicationType(context)
                                .AddApplicationNames(context);

                            // The remaining Optional members are only exposed
                            // when configured (provider/value supplied); otherwise
                            // the optional child is suppressed.
                            ServerConfigurationOptions options = m_push.Options;
                            if (options.HasSecureElement.HasValue)
                            {
                                activeNode.AddHasSecureElement(context);
                            }
                            if (options.InApplicationSetup.HasValue)
                            {
                                activeNode.AddInApplicationSetup(context);
                            }
                            if (options.ResetProvider != null)
                            {
                                activeNode.AddResetToServerDefaults(context);
                            }
                            if (options.ConfigurationFileProvider != null)
                            {
                                activeNode.AddConfigurationFile(context);
                            }

                            m_serverConfigurationNode = activeNode;

                            return activeNode;
                        }
                        case ObjectTypes.CertificateGroupFolderType:
                        {
                            // The standard nodeset contains CertificateGroupFolderType
                            // instances under several types (e.g. ServerConfigurationType,
                            // ApplicationConfigurationType, ProvisionableDeviceType). Only
                            // the Server's own ServerConfiguration certificate groups folder
                            // is managed here; the others must keep their loaded structure.
                            if (passiveNode.NodeId != ObjectIds.ServerConfiguration_CertificateGroups)
                            {
                                break;
                            }

                            var activeNode = (CertificateGroupFolderState)passiveNode;
                            IReadOnlyList<ServerCertificateGroup> certificateGroups = m_push.CertificateGroups;

                            ServerCertificateGroup? applicationGroup =
                                certificateGroups.FirstOrDefault(m => m.BrowseName == BrowseNames.DefaultApplicationGroup);

                            applicationGroup!.Node = activeNode.DefaultApplicationGroup!;

                            ServerCertificateGroup? httpsGroup =
                                certificateGroups.FirstOrDefault(m => m.BrowseName == BrowseNames.DefaultHttpsGroup);
                            if (httpsGroup != null)
                            {
                                activeNode.AddDefaultHttpsGroup(context);
                                httpsGroup.Node = activeNode.DefaultHttpsGroup!;
                            }

                            ServerCertificateGroup? userTokenGroup =
                                certificateGroups.FirstOrDefault(m => m.BrowseName == BrowseNames.DefaultUserTokenGroup);
                            if (userTokenGroup != null)
                            {
                                activeNode.AddDefaultUserTokenGroup(context);
                                userTokenGroup.Node = activeNode.DefaultUserTokenGroup!;
                            }

                            return activeNode;
                        }
                    }
                }
            }
            return await base.AddBehaviourToPredefinedNodeAsync(context, predefinedNode, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // The engine signals its deferred ApplyChanges and trust-material
                // work to stop before it tears down the handlers and state they use.
                m_push.Dispose();

                DiagnosticsNodeManager? diagnostics = Interlocked.Exchange(ref m_diagnostics, null);
                if (diagnostics?.ServerNamespacesChanged == OnServerNamespacesChangedAsync)
                {
                    diagnostics.ServerNamespacesChanged = null;
                }
                m_namespaceMetadata.Detach();
                Volatile.Write(ref m_typeDeclarationOwner, null);

                // m_serverConfigurationNode is owned by the address space, not by this manager
                m_serverConfigurationNode = null;
                m_userManagementBinding?.Dispose();
                m_userManagementBinding = null;
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// The roots of the OPC UA namespace this manager owns: <c>ServerConfiguration</c>,
        /// <c>KeyCredentialConfiguration</c> and <c>UserManagement</c>, with their subtrees.
        /// </summary>
        private static readonly NodeId[] s_configurationRoots =
        [
            ObjectIds.ServerConfiguration,
            ObjectIds.KeyCredentialConfiguration,
            new NodeId(Objects.UserManagement)
        ];

        /// <summary>
        /// Whether <paramref name="nodeId"/> is a root of the OPC UA namespace that the
        /// configuration node manager owns instead of the diagnostics node manager.
        /// </summary>
        internal static bool IsConfigurationRoot(NodeId nodeId)
        {
            return Array.IndexOf(s_configurationRoots, nodeId) >= 0;
        }

        /// <summary>
        /// Loads the <c>ServerConfiguration</c>, <c>KeyCredentialConfiguration</c> and
        /// <c>UserManagement</c> subtrees of the OPC UA namespace.
        /// </summary>
        /// <remarks>
        /// The diagnostics node manager creates its address space first. It loads the OPC UA
        /// namespace and sets these subtrees aside, so they are taken from it instead of
        /// generating the namespace a second time. The namespace is only loaded here when
        /// no such diagnostics node manager is present.
        /// </remarks>
        protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(
            ISystemContext context,
            CancellationToken cancellationToken = default)
        {
            IDiagnosticsNodeManager? diagnostics = Server.DiagnosticsNodeManager;
            Volatile.Write(
                ref m_typeDeclarationOwner,
                ReferenceEquals(diagnostics, this) ? null : diagnostics as AsyncCustomNodeManager);
            if ((diagnostics as DiagnosticsNodeManager)?.TakeConfigurationRoots() is { } roots)
            {
                Volatile.Write(ref m_foreignDeclarations, null);
                return new ValueTask<NodeStateCollection>(roots);
            }

            NodeStateCollection nodes = new NodeStateCollection().AddOpcUa(context);

            // The OPC UA namespace types stay with the diagnostics node manager; remember
            // their instance declarations so runtime instances created here never keep them.
            var declarations = new HashSet<NodeId>();
            var pending = new Stack<NodeState>();
            var children = new List<BaseInstanceState>();
            foreach (NodeState node in nodes)
            {
                if (node is not BaseTypeState)
                {
                    continue;
                }
                pending.Push(node);
                while (pending.Count > 0)
                {
                    children.Clear();
                    pending.Pop().GetChildren(context, children);
                    foreach (BaseInstanceState child in children)
                    {
                        declarations.Add(child.NodeId);
                        pending.Push(child);
                    }
                }
            }
            m_foreignDeclarations = declarations;

            nodes.RemoveAll(static node => !IsConfigurationRoot(node.NodeId));
            return new ValueTask<NodeStateCollection>(nodes);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The OPC UA namespace types are loaded by the diagnostics node manager. Instances
        /// created here at runtime, such as the certificate-group alarms, get their own
        /// NodeIds instead of keeping the instance-declaration NodeIds of those types.
        /// </remarks>
        private protected override bool IsForeignTypeDeclarationNodeId(NodeId nodeId)
        {
            if (nodeId.NamespaceIndex != 0)
            {
                return false;
            }
            if (Volatile.Read(ref m_foreignDeclarations) is { } declarations)
            {
                return declarations.Contains(nodeId);
            }
            return Volatile.Read(ref m_typeDeclarationOwner) is { } owner &&
                owner.IsTypeHierarchyNode(nodeId);
        }

        /// <summary>
        /// Loads the configuration subtrees, imports them into the core node manager like the
        /// rest of the OPC UA namespace, follows the namespace references of the diagnostics
        /// node manager, and then creates the optional per-certificate-group alarm instances
        /// (<c>CertificateExpired</c> and <c>TrustListOutOfDate</c>,
        /// OPC 10000-12 §7.8.3). The alarm nodes are created here - once the
        /// certificate-group nodes exist - and initialized in an inactive,
        /// event-free state. Periodic monitoring is started later, after the
        /// server is fully running (see <see cref="StartAlarmMonitoring"/>).
        /// </summary>
        /// <param name="externalReferences">The external references collection.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public override async ValueTask CreateAddressSpaceAsync(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            await base.CreateAddressSpaceAsync(externalReferences, cancellationToken)
                .ConfigureAwait(false);

            // Like the diagnostics node manager, register the OPC UA namespace nodes with
            // the core node manager as well.
            if (Server.CoreNodeManager is { } core)
            {
                await core.ImportNodesAsync(SystemContext, PredefinedNodes.Values, true, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Server/Namespaces is hosted by the diagnostics node manager; follow its
            // reference changes so the namespace-metadata lookups stay current.
            if (Server.DiagnosticsNodeManager is DiagnosticsNodeManager diagnostics &&
                !ReferenceEquals(diagnostics, this))
            {
                m_diagnostics = diagnostics;
                diagnostics.ServerNamespacesChanged = OnServerNamespacesChangedAsync;
            }

            await CreateCertificateAlarmsAsync(
                SystemContext,
                externalReferences,
                cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Drains any deferred post-<c>ApplyChanges</c> effects (OPC UA Part 12
        /// §7.10.9) before the address space is torn down, integrating with the
        /// async server shutdown lifecycle
        /// (<see cref="MasterNodeManager.ShutdownAsync"/>). The pending effects
        /// are first signalled to stop - so a long grace period does not delay
        /// shutdown and no effect runs against a listener/manager that is about
        /// to be disposed - and then awaited to completion.
        /// </summary>
        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            await PrepareForShutdownAsync().ConfigureAwait(false);
            await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        ValueTask INodeManagerShutdown.PrepareForShutdownAsync()
        {
            return PrepareForShutdownAsync();
        }

        /// <summary>
        /// Stops alarm and user-management work and drains deferred configuration effects before teardown.
        /// </summary>
        private async ValueTask PrepareForShutdownAsync()
        {
            await m_push.StopAsync().ConfigureAwait(false);

            UserManagement.UserManagementBinding? userManagement =
                Volatile.Read(ref m_userManagementBinding);
            if (userManagement != null)
            {
                await userManagement.DisposeAsync().ConfigureAwait(false);
                Interlocked.CompareExchange(ref m_userManagementBinding, null, userManagement);
            }

            await m_push.DrainAsync().ConfigureAwait(false);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Per OPC UA Part 12 §7.10.2, an abandoned PushManagement
        /// transaction must not block every other Session indefinitely.
        /// When the closing Session owns the active transaction, it is
        /// cancelled (staged operations discarded, never applied) and
        /// every TrustList's open write handle owned by this Session is
        /// closed.
        /// </remarks>
        public override async ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            m_push.SessionClosing(sessionId);

            await base.SessionClosingAsync(context, sessionId, deleteSubscriptions, cancellationToken)
                .ConfigureAwait(false);
        }

        ///<inheritdoc/>
        public void CreateServerConfiguration(
            ServerSystemContext systemContext,
            ApplicationConfiguration configuration)
        {
            m_push.ConfigureServerConfiguration(systemContext, m_serverConfigurationNode!, this);

            // Namespace metadata and user management belong to the hosting server,
            // not to independently managed ApplicationConfiguration instances.
            m_namespaceMetadata.Attach(systemContext);

            if (Server.UserManagement != null)
            {
                m_userManagementBinding?.Dispose();
                m_userManagementBinding = UserManagement.UserManagementBinding.Bind(
                    this,
                    Server.UserManagement,
                    Server.SessionManager);
            }
            else
            {
                m_userManagementBinding?.Dispose();
                m_userManagementBinding = null;
                DeleteNodeAsync(systemContext, new NodeId(Objects.UserManagement))
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Creates the server configuration and resolves namespace permissions asynchronously.
        /// </summary>
        /// <param name="systemContext">The server system context.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        internal async ValueTask CreateServerConfigurationAsync(
            ServerSystemContext systemContext,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            m_push.ConfigureServerConfiguration(systemContext, m_serverConfigurationNode!, this);
            await m_push.GrantSecurityAdminCallPermissionsAsync(
                systemContext,
                m_serverConfigurationNode!,
                this,
                cancellationToken).ConfigureAwait(false);

            // Namespace metadata and user management belong to the hosting server,
            // not to independently managed ApplicationConfiguration instances.
            m_namespaceMetadata.Attach(systemContext);

            if (Server.UserManagement != null)
            {
                m_userManagementBinding?.Dispose();
                m_userManagementBinding = UserManagement.UserManagementBinding.Bind(
                    this,
                    Server.UserManagement,
                    Server.SessionManager);
            }
            else
            {
                m_userManagementBinding?.Dispose();
                m_userManagementBinding = null;
                await DeleteNodeAsync(systemContext, new NodeId(Objects.UserManagement), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Recovers a durable ConfigurationFile update after its address-space
        /// handler has been configured and before the server starts serving requests.
        /// </summary>
        /// <param name="cancellationToken">A token used to cancel recovery.</param>
        public ValueTask RecoverConfigurationFileUpdateAsync(CancellationToken cancellationToken = default)
        {
            return m_push.RecoverConfigurationFileUpdateAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public void HasApplicationSecureAdminAccess(ISystemContext context)
        {
            HasApplicationSecureAdminAccess(context, null!);
        }

        /// <inheritdoc/>
        public void HasApplicationSecureAdminAccess(
            ISystemContext context,
            CertificateStoreIdentifier trustedStore)
        {
            // The generic ServerConfiguration / TrustList (§7.8) access path
            // requires an encrypted SecureChannel. Individual Push methods
            // that do not transfer private-key material relax this to an
            // authenticated channel.
            m_push.AuthorizePush(context, requireEncryptedChannel: true);
        }

        /// <inheritdoc/>
        public Task DrainPendingApplyChangesAsync(CancellationToken cancellationToken = default)
        {
            return m_push.ApplyChanges.DrainPendingApplyChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Awaits completion of any pending deferred <c>ResetToServerDefaults</c> work.
        /// </summary>
        internal Task DrainPendingResetAsync(CancellationToken cancellationToken = default)
        {
            return m_push.ApplyChanges.DrainPendingResetAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask BindKeyCredentialPushAsync(
            KeyCredentialPushSubject subject,
            CancellationToken cancellationToken = default)
        {
            return m_keyCredentialPush.BindAsync(subject, cancellationToken);
        }

        /// <summary>
        /// Identifies pending-key ownership without exposing or sharing the host's store.
        /// </summary>
        internal bool UsesPendingKeyStore(IPendingCertificateKeyStore store)
        {
            return ReferenceEquals(m_push.PendingKeyStore, store);
        }

        /// <summary>
        /// Excludes the host's provider from independently managed application configuration.
        /// </summary>
        internal bool UsesConfigurationFileProvider(IApplicationConfigurationFileProvider provider)
        {
            return ReferenceEquals(m_push.Options.ConfigurationFileProvider, provider);
        }

        /// <summary>
        /// Checks against the host engine's actual configuration rather than relying on a caller's descriptor.
        /// </summary>
        internal void ValidateManagedApplicationIsolation(ApplicationConfiguration application)
        {
            ApplicationConfigurationPushBinding.ValidateIsolation(application, m_configuration);
        }

        /// <inheritdoc/>
        ServerSystemContext IKeyCredentialPushHost.SystemContext => SystemContext;

        /// <inheritdoc/>
        NodeState? IKeyCredentialPushHost.FindPredefinedNode(NodeId nodeId)
        {
            return FindPredefinedNode<NodeState>(nodeId);
        }

        /// <inheritdoc/>
        ValueTask IKeyCredentialPushHost.AddPredefinedNodeAsync(NodeState node, CancellationToken cancellationToken)
        {
            return AddPredefinedNodeAsync(node, cancellationToken);
        }

        /// <inheritdoc/>
        async ValueTask IKeyCredentialPushHost.DeleteNodeAsync(NodeState node, CancellationToken cancellationToken)
        {
            await DeleteNodeAsync(SystemContext, node.NodeId, cancellationToken).ConfigureAwait(false);
        }

#pragma warning disable CA2213 // m_serverConfigurationNode is owned by the address space, not by this manager.
        private ServerConfigurationState? m_serverConfigurationNode;
        private UserManagement.UserManagementBinding? m_userManagementBinding;
#pragma warning restore CA2213
        private readonly ApplicationConfiguration m_configuration;
        private readonly NamespaceMetadataRegistry m_namespaceMetadata;

        /// <summary>
        /// The diagnostics node manager that hosts <c>Server/Namespaces</c>, once resolved.
        /// </summary>
        private DiagnosticsNodeManager? m_diagnostics;

        /// <summary>
        /// The instance-declaration NodeIds of the OPC UA namespace types, which the
        /// diagnostics node manager indexes.
        /// </summary>
        private HashSet<NodeId>? m_foreignDeclarations;
        private AsyncCustomNodeManager? m_typeDeclarationOwner;

        /// <summary>
        /// The push configuration engine bound to the ServerConfiguration nodes.
        /// </summary>
        private readonly ServerPushConfiguration m_push;

        /// <summary>
        /// Binds KeyCredential push subjects to this manager's KeyCredentialConfiguration folder.
        /// </summary>
        private readonly KeyCredentialPushBinder m_keyCredentialPush;
    }

    internal static partial class ConfigurationNodeManagerLog
    {
        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 0, Level = LogLevel.Warning,
            Message = "A deferred ApplyChanges task faulted while draining during shutdown.")]
        public static partial void DeferredApplyChangesFaultedDuringShutdown(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 1, Level = LogLevel.Warning,
            Message = "ResetToServerDefaults requested by session {SessionId}; scheduling reset to server defaults.")]
        public static partial void ResetToServerDefaultsRequested(this ILogger logger, NodeId sessionId);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 2, Level = LogLevel.Error,
            Message = "ResetToServerDefaults failed. Server could be in a faulted state.")]
        public static partial void ResetToServerDefaultsFailed(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 3, Level = LogLevel.Warning,
            Message = "Failed to advertise pending shutdown for ResetToServerDefaults.")]
        public static partial void FailedToAdvertisePendingShutdown(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 5, Level = LogLevel.Information,
            Message = "Delete application certificate {Thumbprint}")]
        public static partial void DeleteApplicationCertificate(
            this ILogger logger,
            [ApplicationIdentity] string? thumbprint);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 6, Level = LogLevel.Information,
            Message = "Add application certificate {Certificate}")]
        public static partial void AddApplicationCertificate(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 7, Level = LogLevel.Warning,
            Message = "Restored the previous application certificate for {Type} after " +
                "the replacement failed to commit.")]
        public static partial void RestoredPreviousCertificateAfterReplacementFailed(
            this ILogger logger,
            NodeId type);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 8, Level = LogLevel.Critical,
            Message = "Failed to restore the previous application certificate for {Type} after " +
                "the replacement failed to commit. Server configuration may be inconsistent.")]
        public static partial void FailedToRestorePreviousCertificateAfterReplacementFailed(
            this ILogger logger,
            Exception ex,
            NodeId type);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 9, Level = LogLevel.Warning,
            Message = "Restored the previous application certificate for {Type} after " +
                "importing its issuer chain failed to commit.")]
        public static partial void RestoredPreviousCertificateAfterIssuerImportFailed(
            this ILogger logger,
            NodeId type);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 10, Level = LogLevel.Critical,
            Message = "Failed to restore the previous application certificate for {Type} after " +
                "importing its issuer chain failed to commit. Server configuration may be inconsistent.")]
        public static partial void FailedToRestorePreviousCertificateAfterIssuerImportFailed(
            this ILogger logger,
            Exception ex,
            NodeId type);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 11, Level = LogLevel.Critical,
            Message = "Failed to remove a newly staged issuer certificate {Thumbprint} from {Group} " +
                "while rolling back a PushManagement operation. Server configuration may be inconsistent.")]
        public static partial void FailedToRemoveStagedIssuerCertificate(
            this ILogger logger,
            Exception ex,
            [ApplicationIdentity] string thumbprint,
            NodeId group);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 12, Level = LogLevel.Error,
            Message = "Failed to verify integrity of the new certificate {Certificate} against " +
                "the certificate group's TrustList.")]
        public static partial void FailedToVerifyIntegrityAgainstTrustList(
            this ILogger logger,
            Exception ex,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 13, Level = LogLevel.Error,
            Message = "Failed to verify integrity of the new certificate {Certificate} and the issuer list.")]
        public static partial void FailedToVerifyIntegrityAndIssuerList(
            this ILogger logger,
            Exception ex,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 14, Level = LogLevel.Information,
            Message = "Staged self-signed certificate {Subject} for {Group}/{Type}.")]
        public static partial void StagedSelfSignedCertificate(
            this ILogger logger,
            [ApplicationIdentity] string subject,
            NodeId group,
            NodeId type);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 15, Level = LogLevel.Information,
            Message = "Create signing request {Certificate}")]
        public static partial void CreateSigningRequest(
            this ILogger logger,
            [ApplicationIdentity] Certificate certificate);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 16, Level = LogLevel.Warning,
            Message = "Certificate-alarm re-evaluation after ApplyChanges commit failed.")]
        public static partial void CertificateAlarmReevaluationAfterCommitFailed(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 17, Level = LogLevel.Information,
            Message = "Apply Changes for application certificate scheduled in {Grace} ms...")]
        public static partial void ApplyChangesScheduled(this ILogger logger, double grace);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 18, Level = LogLevel.Information,
            Message = "Apply Changes running...")]
        public static partial void ApplyChangesRunning(this ILogger logger);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 19, Level = LogLevel.Warning,
            Message = "Listener {Listener} failed to close channels for {CertType}.")]
        public static partial void ListenerFailedToCloseChannels(
            this ILogger logger,
            Exception ex,
            string listener,
            NodeId certType);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 20, Level = LogLevel.Information,
            Message = "Apply Changes for application certificate completed: {Count} SecureChannel(s) cut.")]
        public static partial void ApplyChangesCompleted(this ILogger logger, int count);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 21, Level = LogLevel.Warning,
            Message = "Certificate-alarm re-evaluation after ApplyChanges failed.")]
        public static partial void CertificateAlarmReevaluationFailed(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 22, Level = LogLevel.Critical,
            Message = "Apply Changes for application certificate update failed. " +
                "Server could be in a faulted state.")]
        public static partial void ApplyChangesUpdateFailed(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 30, Level = LogLevel.Warning,
            Message = "Failed to create certificate alarms for group {Group}.")]
        public static partial void FailedToCreateCertificateAlarms(
            this ILogger logger,
            Exception ex,
            string group);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 31, Level = LogLevel.Warning,
            Message = "Failed to notify the certificate manager of the TrustList change for scope {Scope}.")]
        public static partial void TrustListChangeNotificationFailed(
            this ILogger logger,
            Exception ex,
            string scope);

        [LoggerMessage(EventId = ServerEventIds.ConfigurationNodeManager + 32, Level = LogLevel.Warning,
            Message = "Trust-material change enforcement pass failed.")]
        public static partial void TrustMaterialEnforcementFailed(
            this ILogger logger,
            Exception ex);
    }
}
