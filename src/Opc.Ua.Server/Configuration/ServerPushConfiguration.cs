// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The push configuration engine of OPC 10000-12 §7.10: it owns the push state (certificate
    /// groups and stores, transaction coordinator, pending key store, key generator, the
    /// ApplyChanges lock and shutdown lifetime) and composes the push components:
    /// <see cref="ServerCertificatePush"/> (certificate methods),
    /// <see cref="PushConfigurationApplyChanges"/> (ApplyChanges, CancelChanges and
    /// ResetToServerDefaults), <see cref="PushConfigurationTrustMaterial"/> (§7.10.9 TrustList
    /// effects) and, for an independently managed application, <see cref="ManagedApplicationPush"/>.
    /// </summary>
    /// <remarks>
    /// The engine does not host nodes. <see cref="ServerConfigurationService"/> composes one
    /// engine for the server's own ServerConfiguration Object, and
    /// <see cref="ApplicationConfigurationPushBinding"/> composes one per managed
    /// ApplicationConfiguration instance. Both hand the engine the nodes to wire and the node
    /// manager that owns their SecurityAdmin call grants.
    /// </remarks>
    internal sealed class ServerPushConfiguration : IServerPushContext, IDisposable
    {
        /// <summary>
        /// Creates the push engine for <paramref name="configuration"/>.
        /// </summary>
        /// <param name="server">The server hosting the push surface.</param>
        /// <param name="configuration">The application configuration being managed.</param>
        /// <param name="logger">The push logger.</param>
        /// <param name="systemContext">The context used for deferred work and alarms.</param>
        /// <param name="timeProvider">
        /// The timer and delay provider, or <see langword="null"/> to use the server's provider
        /// when available and <see cref="TimeProvider.System"/> otherwise.
        /// </param>
        /// <param name="coordinator">The shared transaction coordinator, or <see langword="null"/>.</param>
        /// <param name="pendingKeyStore">The pending signing-request key store, or <see langword="null"/>.</param>
        /// <param name="keyGenerator">The signing-request key generator, or <see langword="null"/>.</param>
        /// <param name="trustListEffectHandler">The §7.10.9 effect handler, or <see langword="null"/>.</param>
        /// <param name="options">The optional ServerConfiguration surface, or <see langword="null"/>.</param>
        /// <param name="applicationTarget">
        /// The managed application's effects provider, or <see langword="null"/> for the hosting
        /// server's own ServerConfiguration.
        /// </param>
        public ServerPushConfiguration(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            ServerSystemContext systemContext,
            TimeProvider? timeProvider,
            IPushConfigurationTransactionCoordinator? coordinator,
            IPendingCertificateKeyStore? pendingKeyStore,
            IPushCertificateKeyGenerator? keyGenerator,
            IPushConfigurationTrustListEffectHandler? trustListEffectHandler,
            ServerConfigurationOptions? options,
            IApplicationConfigurationPushTarget? applicationTarget = null)
        {
            Server = server ?? throw new ArgumentNullException(nameof(server));
            Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            Logger = logger ?? throw new ArgumentNullException(nameof(logger));
            m_systemContext = systemContext ?? throw new ArgumentNullException(nameof(systemContext));
            TimeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            Coordinator = coordinator
                ?? new PushConfigurationTransactionCoordinator(server.Telemetry, TimeProvider);
            PendingKeyStore = pendingKeyStore ?? new DirectoryPendingCertificateKeyStore();
            KeyGenerator = keyGenerator ?? new AdditionalEntropyCertificateKeyGenerator();
            Options = options ?? new ServerConfigurationOptions();
            CertificateStoreIdentifier? rejectedStore =
                configuration.SecurityConfiguration.RejectedCertificateStore;
            if (!string.IsNullOrEmpty(rejectedStore?.StorePath))
            {
                // Preserves a configured custom StoreType, like the group
                // stores below - the validator writes rejected certificates
                // through the configured store, so GetRejectedList must read
                // through the same store implementation.
                RejectedStore = CreateGroupStoreIdentifier(rejectedStore!);
            }
            m_certificateGroups = CreateCertificateGroups(configuration);
            AlarmScheduler = new CertificateAlarmScheduler(
                TimeProvider, Logger, () => Configuration.CertificateManager);
            m_backgroundWork = new BackgroundTaskScope(nameof(ServerPushConfiguration), AmbientMessageContext.Telemetry);

            Applications = applicationTarget != null ? new ManagedApplicationPush(this, applicationTarget) : null;
            CertificatePush = new ServerCertificatePush(this);
            TrustMaterial = new PushConfigurationTrustMaterial(
                this,
                trustListEffectHandler ?? new PushConfigurationTrustListEffectHandler(server.Telemetry),
                Applications);
            ApplyChanges = new PushConfigurationApplyChanges(this, TrustMaterial, Applications);
        }

        /// <inheritdoc/>
        public IServerInternal Server { get; }

        /// <inheritdoc/>
        public ILogger Logger { get; }

        /// <inheritdoc/>
        public TimeProvider TimeProvider { get; }

        /// <inheritdoc/>
        public ApplicationConfiguration Configuration { get; }

        /// <inheritdoc/>
        public ServerConfigurationOptions Options { get; }

        /// <inheritdoc/>
        /// <remarks>Settable for tests that replace the coordinator before nodes are wired.</remarks>
        public IPushConfigurationTransactionCoordinator Coordinator { get; internal set; }

        /// <inheritdoc/>
        /// <remarks>Settable for tests that replace the store after construction.</remarks>
        public IPendingCertificateKeyStore PendingKeyStore { get; internal set; }

        /// <inheritdoc/>
        public IPushCertificateKeyGenerator KeyGenerator { get; }

        /// <inheritdoc/>
        public IReadOnlyList<ServerCertificateGroup> CertificateGroups => m_certificateGroups;

        /// <inheritdoc/>
        public CertificateStoreIdentifier? RejectedStore { get; }

        /// <inheritdoc/>
        public ISystemContext SystemContext => m_systemContext;

        /// <inheritdoc/>
        public CertificateAlarmScheduler AlarmScheduler { get; }

        /// <inheritdoc/>
        public Lock PendingApplyChangesLock { get; } = new();

        /// <inheritdoc/>
        public IApplicationConfigurationPushTarget? ApplicationPushTarget => Applications?.Target;

        /// <inheritdoc/>
        public ArrayOf<EndpointDescription> PushEndpoints =>
            Applications != null
                ? Applications.Target.Endpoints
                : Server is IServerEndpointRegistryProvider provider ? provider.ServerEndpoints : default;

        /// <inheritdoc/>
        public ISecurityPolicyRegistry? PushSecurityPolicies =>
            Applications != null
                ? Applications.Target.SecurityPolicies
                : (Server as ISecurityPolicyRegistryProvider)?.SecurityPolicyRegistry;

        /// <summary>The certificate push methods (OPC 10000-12 §7.10.5-§7.10.10).</summary>
        internal ServerCertificatePush CertificatePush { get; }

        /// <summary>ApplyChanges, CancelChanges and ResetToServerDefaults.</summary>
        internal PushConfigurationApplyChanges ApplyChanges { get; }

        /// <summary>The §7.10.9 TrustList effects and the trust-material enforcement pump.</summary>
        internal PushConfigurationTrustMaterial TrustMaterial { get; }

        /// <summary>The managed-application part, or <see langword="null"/> for the hosting server.</summary>
        internal ManagedApplicationPush? Applications { get; }

        /// <summary>The ConfigurationFile handler of the hosting server's ServerConfiguration.</summary>
        internal ApplicationConfigurationFile? ConfigurationFile => m_configurationFile;

        /// <summary>
        /// The delay between the ApplyChanges response and its channel and session effects.
        /// </summary>
        public TimeSpan ApplyChangesGracePeriod
        {
            get => ApplyChanges.GracePeriod;
            set => ApplyChanges.GracePeriod = value;
        }

        /// <summary>
        /// Wires the push surface of the hosting server's ServerConfiguration Object and
        /// registers <paramref name="permissionOwner"/>'s SecurityAdmin call grants.
        /// </summary>
        internal void ConfigureServerConfiguration(
            ServerSystemContext systemContext,
            ServerConfigurationState configNode,
            AsyncCustomNodeManager permissionOwner)
        {
            m_serverConfigurationNode = configNode;
            ConfigurePushMethodNodes(configNode);
            ConfigureOptionalServerConfigurationSurface(configNode);
            m_configurationFile = ConfigureConfigurationFile(systemContext, configNode);
            GrantSecurityAdminCallPermissions(systemContext, configNode, permissionOwner);

            configNode.ClearChangeMasks(systemContext, true);
            UpdateTransactionDiagnostics(systemContext);
            foreach (ServerCertificateGroup certGroup in m_certificateGroups)
            {
                ConfigurePushTrustList(systemContext, certGroup, certGroup.Node);
            }

            TrustMaterial.Subscribe();
            AlarmScheduler.UpdateAndEvaluate(systemContext, emitEvents: false);
        }

        /// <summary>
        /// Wires the managed application's push surface on its first attachment.
        /// </summary>
        internal ApplicationPushAttachment BindApplicationConfiguration(
            ServerSystemContext context,
            ApplicationConfigurationState node,
            ApplicationConfigurationPushBinding binding,
            AsyncCustomNodeManager permissionOwner)
        {
            ManagedApplicationPush applications = Applications ??
                throw new InvalidOperationException("The engine has no managed application target.");
            ApplicationPushAttachment attachment = applications.Attach(context, node, binding, permissionOwner);
            try
            {
                TrustMaterial.Subscribe();
                return attachment;
            }
            catch
            {
                attachment.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Seeds the mandatory ServerConfiguration Properties and binds the push Methods.
        /// </summary>
        internal void ConfigurePushMethodNodes(ServerConfigurationState configNode)
        {
            ServerConfiguration serverConfiguration = Configuration.ServerConfiguration ?? new ServerConfiguration();
            configNode.ServerCapabilities!.Value =
            [
                .. serverConfiguration.ServerCapabilities
            ];
            configNode.ServerCapabilities.ValueRank = ValueRanks.OneDimension;
            configNode.SupportedPrivateKeyFormats!.Value =
            [
                .. serverConfiguration.SupportedPrivateKeyFormats
            ];
            configNode.SupportedPrivateKeyFormats.ValueRank = ValueRanks
                .OneDimension;
            // OPC 10000-12 §8.4.5: MaxTrustListSize is the maximum TrustList
            // size, in bytes, a Client may write (0 = unlimited). The server
            // bounds actual enforcement by a resource-protection safety ceiling,
            // so advertise the honest effective limit — the value the TrustList
            // handlers actually enforce — instead of a raw 0 while a hidden cap
            // is in force.
            int effectiveMaxTrustListSize = TrustList.ComputeEffectiveMaxTrustListSize(
                serverConfiguration.MaxTrustListSize,
                Options.MaxTrustListSizeSafetyCeiling);
            configNode.MaxTrustListSize!.Value = (uint)effectiveMaxTrustListSize;
            configNode.MulticastDnsEnabled!.Value = serverConfiguration
                .MultiCastDnsEnabled;

            configNode.UpdateCertificate!.OnCall = (c, m, o, groupId, typeId, certificate, issuers, keyFormat, key) =>
                CertificatePush.UpdateCertificateAsync(
                    c.SystemContext, m, o, groupId, typeId, certificate, issuers, keyFormat, key, c.CancellationToken);
            configNode.CreateSigningRequest!.OnCall = (c, m, o, groupId, typeId, subject, regenerate, nonce) =>
                CertificatePush.CreateSigningRequestAsync(
                    c.SystemContext, m, o, groupId, typeId, subject, regenerate, nonce, c.CancellationToken);
            configNode.CreateSelfSignedCertificate?.OnCall =
                (c, m, o, groupId, typeId, subject, dns, ips, lifetime, keySize) =>
                    CertificatePush.CreateSelfSignedCertificateAsync(
                        c.SystemContext, m, o, groupId, typeId, subject, dns, ips, lifetime, keySize, c.CancellationToken);
            configNode.DeleteCertificate?.OnCall = (c, m, o, groupId, typeId) =>
                CertificatePush.DeleteCertificateAsync(c.SystemContext, m, o, groupId, typeId, c.CancellationToken);
            configNode.ApplyChanges!.OnCall = (c, call) =>
                ApplyChanges.ApplyChangesAsync(c.SystemContext, call.Method, call.ObjectId, c.CancellationToken);
            configNode.CancelChanges?.OnCall = (c, call) =>
                ApplyChanges.CancelChangesAsync(c.SystemContext, call.Method, call.ObjectId, c.CancellationToken);
            configNode.GetRejectedList!.OnCall = (c, m, o) =>
            {
                ArrayOf<ByteString> certificates = default;
                ServiceResult result = CertificatePush.GetRejectedList(c.SystemContext, m, o, ref certificates);
                return new ValueTask<GetRejectedListMethodStateResult>(
                    new GetRejectedListMethodStateResult { ServiceResult = result, Certificates = certificates });
            };
            configNode.GetCertificates!.OnCall = (c, m, o, groupId) =>
            {
                ArrayOf<NodeId> certificateTypeIds = default;
                ArrayOf<ByteString> certificates = default;
                ServiceResult result = CertificatePush.GetCertificates(
                    c.SystemContext, m, o, groupId, ref certificateTypeIds, ref certificates);
                return new ValueTask<GetCertificatesMethodStateResult>(
                    new GetCertificatesMethodStateResult
                    {
                        ServiceResult = result,
                        CertificateTypeIds = certificateTypeIds,
                        Certificates = certificates
                    });
            };
            configNode.SupportsTransactions?.Value = true;
        }

        /// <summary>
        /// Creates the TrustList handler of <paramref name="certGroup"/> on its group node.
        /// </summary>
        internal void ConfigurePushTrustList(
            ServerSystemContext systemContext,
            ServerCertificateGroup certGroup,
            CertificateGroupState groupNode)
        {
            groupNode.CertificateTypes!.Value = certGroup.CertificateTypes;
            TrustList? trustList = null;
            try
            {
                trustList = new TrustList(
                    groupNode.TrustList!,
                    certGroup.TrustedStore,
                    certGroup.IssuerStore,
                    new TrustList.SecureAccess(TrustList.AuthorizeReadByPolicy),
                    new TrustList.SecureAccess(TrustList.AuthorizeWriteByPolicy),
                    Server.Telemetry,
                    Coordinator,
                    Configuration.ServerConfiguration?.MaxTrustListSize ?? 0,
                    Options.MaxTrustListSizeSafetyCeiling,
                    Configuration.CertificateManager as ICertificateStoreResolver);
                if (Options.PushAuthorization != null)
                {
                    trustList.SetWriteAuthorization((context, _, ct) =>
                        AuthorizePushAsync(context, ServerAuthorizationDecision.TrustListWrite, ct));
                    if (Applications != null)
                    {
                        trustList.SetReadAuthorization((context, _, ct) =>
                            AuthorizePushAsync(context, ServerAuthorizationDecision.TrustListRead, ct));
                    }
                }
                if (IsApplicationCertificateGroup(certGroup))
                {
                    trustList.SetCertificateValidation(Configuration.SecurityConfiguration);
                }
                trustList.SetAuditEventServer(Server);
                groupNode.TrustList!.Handle = trustList;
                trustList = null;
            }
            finally
            {
                trustList?.Dispose();
            }
            groupNode.ClearChangeMasks(systemContext, true);
        }

        /// <summary>
        /// Configures the Optional OPC 10000-12 §7.10.3
        /// <c>ServerConfigurationType</c> surface on the configuration node:
        /// the identity Properties (always known from the
        /// <see cref="ApplicationConfiguration"/>), the <c>HasSecureElement</c>
        /// and <c>InApplicationSetup</c> Properties (when a value is
        /// configured), the <c>ResetToServerDefaults</c> Method (§7.10.13) and
        /// the <c>ConfigurationFile</c> Object (§7.10.20) (each when a provider
        /// is configured). Only members whose address-space nodes were added
        /// are seeded/wired, so the optional-child suppression is preserved.
        /// </summary>
        internal void ConfigureOptionalServerConfigurationSurface(ServerConfigurationState configNode)
        {
            configNode.ApplicationUri?.Value = Configuration.ApplicationUri ?? string.Empty;
            configNode.ProductUri?.Value = Configuration.ProductUri ?? string.Empty;
            configNode.ApplicationType?.Value = Configuration.ApplicationType;
            if (configNode.ApplicationNames != null)
            {
                configNode.ApplicationNames.Value = string.IsNullOrEmpty(Configuration.ApplicationName)
                    ? []
                    : ArrayOf.Wrapped(new LocalizedText(Configuration.ApplicationName));
                configNode.ApplicationNames.ValueRank = ValueRanks.OneDimension;
            }

            if (configNode.HasSecureElement != null &&
                Options.HasSecureElement is bool hasSecureElement)
            {
                configNode.HasSecureElement.Value = hasSecureElement;
            }
            if (configNode.InApplicationSetup != null &&
                Options.InApplicationSetup is bool inApplicationSetup)
            {
                configNode.InApplicationSetup.Value = inApplicationSetup;
            }

            if (configNode.ResetToServerDefaults != null &&
                Options.ResetProvider != null)
            {
                configNode.ResetToServerDefaults.OnCall = (c, call) =>
                    ApplyChanges.ResetToServerDefaultsAsync(c.SystemContext, call.Method, call.ObjectId, c.CancellationToken);
            }
        }

        /// <summary>
        /// Instantiates and wires the <see cref="ApplicationConfigurationFile"/>
        /// handler onto the <c>ConfigurationFile</c> node (§7.10.20) when a
        /// provider is configured and the optional node was materialised.
        /// </summary>
        internal ApplicationConfigurationFile? ConfigureConfigurationFile(
            ServerSystemContext systemContext,
            ServerConfigurationState configNode,
            ApplicationConfigurationFileState? previousFile = null)
        {
            if (Options.ConfigurationFileProvider is not { } fileProvider ||
                configNode.ConfigurationFile is not { } fileNode)
            {
                return null;
            }

            // Read provider state only for the initial attachment. A staged successor
            // takes its initial values from the predecessor's nodes.
            uint currentVersion = previousFile == null
                ? fileProvider.CurrentVersion : previousFile.CurrentVersion!.Value;
            DateTimeUtc lastUpdateTime = previousFile == null
                ? new DateTimeUtc(fileProvider.LastUpdateTime) : previousFile.LastUpdateTime!.Value;
            var file = new ApplicationConfigurationFile(
                fileNode,
                fileProvider,
                new ApplicationConfigurationFile.SecureAccess(
                    ctx => AuthorizePush(ctx, requireEncryptedChannel: true)),
                new ApplicationConfigurationFile.SecureAccess(
                    ctx => AuthorizePush(ctx, requireEncryptedChannel: false)),
                Server.Telemetry,
                Coordinator,
                TimeProvider,
                Options.ConfigurationFileActivityTimeout,
                Applications?.Operations);

            fileNode.ActivityTimeout?.Value = Options.ConfigurationFileActivityTimeout;
            fileNode.CurrentVersion?.Value = currentVersion;
            fileNode.LastUpdateTime?.Value = lastUpdateTime;
            fileNode.SupportedDataType?.Value = DataTypeIds.ApplicationConfigurationDataType;
            fileNode.Writable?.Value = true;
            fileNode.UserWritable?.Value = true;
            fileNode.OpenCount?.Value = 0;

            fileNode.ClearChangeMasks(systemContext, true);
            return file;
        }

        /// <summary>
        /// Registers SecurityAdmin Browse and Call permissions without materializing namespace defaults.
        /// </summary>
        private void GrantSecurityAdminCallPermissions(
            ServerSystemContext context,
            NodeState node,
            AsyncCustomNodeManager owner)
        {
            owner.RevokeSecurityAdminCallPermissions();
            ValidateSecurityAdminPermissionDefaults(context, node);
            RegisterSecurityAdminCallPermissions(context, node, owner);
        }

        /// <summary>
        /// Preserves asynchronous startup's default-policy validation before registering live grants.
        /// </summary>
        internal async ValueTask GrantSecurityAdminCallPermissionsAsync(
            ServerSystemContext context,
            NodeState node,
            AsyncCustomNodeManager owner,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            owner.RevokeSecurityAdminCallPermissions();
            await ValidateSecurityAdminPermissionDefaultsAsync(context, node, cancellationToken).ConfigureAwait(false);
            RegisterSecurityAdminCallPermissions(context, node, owner);
        }

        /// <summary>
        /// Preserves synchronous startup's default-policy validation without storing inherited permissions.
        /// </summary>
        internal void ValidateSecurityAdminPermissionDefaults(ServerSystemContext context, NodeState node)
        {
            if (node is MethodState or BaseObjectState && node.RolePermissions.IsEmpty)
            {
                NamespaceDefaultPermissions defaults = NamespaceDefaultPermissionReader.Read(
                    Server, context, node.NodeId.NamespaceIndex);
                if (defaults.Status != StatusCodes.BadWouldBlock && !StatusCode.IsGood(defaults.Status))
                {
                    throw new ServiceResultException(defaults.Status);
                }
            }

            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                ValidateSecurityAdminPermissionDefaults(context, child);
            }
        }

        /// <summary>
        /// Rejects unresolved or failed inherited policies during asynchronous configuration.
        /// </summary>
        private async ValueTask ValidateSecurityAdminPermissionDefaultsAsync(
            ServerSystemContext context,
            NodeState node,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is MethodState or BaseObjectState && node.RolePermissions.IsEmpty)
            {
                NamespaceDefaultPermissions defaults = await NamespaceDefaultPermissionReader.ReadAsync(
                    Server, context, node.NodeId.NamespaceIndex, cancellationToken).ConfigureAwait(false);
                if (!StatusCode.IsGood(defaults.Status))
                {
                    throw new ServiceResultException(defaults.Status);
                }
            }

            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                await ValidateSecurityAdminPermissionDefaultsAsync(context, child, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Registers the current configuration tree's SecurityAdmin grants under <paramref name="owner"/>.
        /// </summary>
        internal static void RegisterSecurityAdminCallPermissions(
            ISystemContext context, NodeState node, AsyncCustomNodeManager owner)
        {
            if (node is MethodState or BaseObjectState)
            {
                AsyncCustomNodeManager.RegisterSecurityAdminCallPermissions(owner, node);
            }

            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                RegisterSecurityAdminCallPermissions(context, child, owner);
            }
        }

        /// <summary>
        /// Recovers a durable ConfigurationFile update before the server serves requests.
        /// </summary>
        internal ValueTask RecoverConfigurationFileUpdateAsync(CancellationToken cancellationToken)
        {
            return m_configurationFile?.RecoverPendingUpdateAsync(
                m_systemContext, cancellationToken) ??
                default;
        }

        /// <summary>
        /// Cancels the closing Session's transaction (OPC 10000-12 §7.10.2) and abandons its
        /// open TrustList and ConfigurationFile handles.
        /// </summary>
        internal void SessionClosing(NodeId sessionId)
        {
            Coordinator.CancelForSessionClose(sessionId);
            UpdateTransactionDiagnostics(SystemContext);

            foreach (ServerCertificateGroup certificateGroup in m_certificateGroups)
            {
                if (certificateGroup.Node?.TrustList?.Handle is TrustList trustList)
                {
                    trustList.NotifySessionClosing(sessionId);
                }
            }

            // §7.10.20: an abandoned Session must not leave the ConfigurationFile
            // permanently open for writing (which would block ApplyChanges).
            m_configurationFile?.NotifySessionClosing(sessionId);
        }

        /// <inheritdoc/>
        public void AuthorizePush(ISystemContext context, bool requireEncryptedChannel)
        {
            ServiceResult result = AuthorizationPolicy.Authorize(context, GetPushDecision(requireEncryptedChannel));
            if (ServiceResult.IsBad(result))
            {
                throw new ServiceResultException(result);
            }
        }

        /// <inheritdoc/>
        public ValueTask AuthorizePushMutationAsync(
            ISystemContext context,
            bool requireEncryptedChannel,
            CancellationToken cancellationToken)
        {
            return AuthorizePushAsync(context, GetPushDecision(requireEncryptedChannel), cancellationToken);
        }

        /// <inheritdoc/>
        public async ValueTask AuthorizePushAsync(
            ISystemContext context,
            ServerAuthorizationDecision decision,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ServiceResult result = await AuthorizationPolicy
                .AuthorizeAsync(context, decision, cancellationToken)
                .ConfigureAwait(false);
            if (ServiceResult.IsBad(result))
            {
                throw new ServiceResultException(result);
            }
            if (Options.PushAuthorization is { } pushAuthorization)
            {
                await pushAuthorization.AuthorizeAsync(context, cancellationToken).ConfigureAwait(false);
            }
        }

        private static ServerAuthorizationDecision GetPushDecision(bool requireEncryptedChannel)
        {
            return requireEncryptedChannel
                ? ServerAuthorizationDecision.CertificatePushEncrypted
                : ServerAuthorizationDecision.CertificatePush;
        }

        /// <summary>
        /// The authorization policy of the owning server.
        /// </summary>
        private IServerAuthorizationPolicy AuthorizationPolicy =>
            ServerAuthorizationPolicy.ResolveServer(Server);

        /// <summary>
        /// Extracts the owning Session's NodeId from <paramref name="context"/>,
        /// or <see cref="NodeId.Null"/> when the context is not
        /// Session-bound (for example, an internal call).
        /// </summary>
        internal static NodeId GetSessionId(ISystemContext context)
        {
            return (context as ISessionSystemContext)?.SessionId ?? NodeId.Null;
        }

        /// <summary>
        /// Refreshes the <c>TransactionDiagnostics</c> address-space node
        /// from the coordinator's current snapshot, applying the OPC 10000-12
        /// §7.10.17 DataValue status semantics. Called after every
        /// <c>ApplyChanges</c>, <c>CancelChanges</c>, Session-close
        /// cancellation, and after a staged operation starts/continues a
        /// transaction so a Client reading the node while a transaction is
        /// active observes <see cref="StatusCodes.BadInvalidState"/> on
        /// <c>Result</c>.
        /// </summary>
        /// <remarks>
        /// §7.10.17: when no transaction has ever started, every Variable
        /// reads with a status of <see cref="StatusCodes.BadOutOfService"/>.
        /// While a transaction is active, <c>StartTime</c> is Good,
        /// <c>EndTime</c> is <see cref="DateTime.MinValue"/>, and
        /// <c>Result</c> reads <see cref="StatusCodes.BadInvalidState"/>. Once
        /// the transaction completes, <c>Result</c> is Good and carries the
        /// outcome <see cref="StatusCode"/> (the <c>ApplyChanges</c> result,
        /// or <see cref="StatusCodes.BadRequestCancelledByClient"/> for
        /// <c>CancelChanges</c>).
        /// </remarks>
        public void UpdateTransactionDiagnostics(ISystemContext context)
        {
            UpdateTransactionDiagnostics(context, m_serverConfigurationNode?.TransactionDiagnostics);
            Applications?.UpdateDiagnostics(context);
        }

        internal void UpdateTransactionDiagnostics(
            ISystemContext context,
            TransactionDiagnosticsState? diagnosticsNode)
        {
            if (diagnosticsNode == null)
            {
                return;
            }

            PushConfigurationTransactionSnapshot snapshot = Coordinator.GetSnapshot();
            DateTime now = TimeProvider.GetUtcNow().UtcDateTime;

            if (snapshot.State == PushConfigurationTransactionState.None)
            {
                // §7.10.17: before any transaction has started every Variable
                // reads with a status of Bad_OutOfService.
                SetDiagnosticVariableStatus(diagnosticsNode.StartTime, StatusCodes.BadOutOfService, now);
                SetDiagnosticVariableStatus(diagnosticsNode.EndTime, StatusCodes.BadOutOfService, now);
                SetDiagnosticVariableStatus(diagnosticsNode.Result, StatusCodes.BadOutOfService, now);
                SetDiagnosticVariableStatus(diagnosticsNode.AffectedTrustLists, StatusCodes.BadOutOfService, now);
                SetDiagnosticVariableStatus(diagnosticsNode.AffectedCertificateGroups, StatusCodes.BadOutOfService, now);
                SetDiagnosticVariableStatus(diagnosticsNode.Errors, StatusCodes.BadOutOfService, now);
                diagnosticsNode.ClearChangeMasks(context, true);
                return;
            }

            bool active = snapshot.State == PushConfigurationTransactionState.Active;

            if (diagnosticsNode.StartTime != null)
            {
                // StartTime is Good once a transaction has started.
                diagnosticsNode.StartTime.Value = snapshot.StartTime;
                diagnosticsNode.StartTime.StatusCode = StatusCodes.Good;
                diagnosticsNode.StartTime.Timestamp = now;
            }

            if (diagnosticsNode.EndTime != null)
            {
                // EndTime keeps the value DateTime.MinValue until the
                // transaction completes.
                diagnosticsNode.EndTime.Value = active ? DateTime.MinValue : snapshot.EndTime;
                diagnosticsNode.EndTime.StatusCode = StatusCodes.Good;
                diagnosticsNode.EndTime.Timestamp = now;
            }

            if (diagnosticsNode.Result != null)
            {
                // Result status is Bad_InvalidState while a transaction is in
                // flight; once completed the status is Good and the value is
                // the ApplyChanges/CancelChanges outcome StatusCode.
                diagnosticsNode.Result.Value = active ? StatusCodes.Good : snapshot.Result;
                diagnosticsNode.Result.StatusCode = active ? StatusCodes.BadInvalidState : StatusCodes.Good;
                diagnosticsNode.Result.Timestamp = now;
            }

            if (diagnosticsNode.AffectedTrustLists != null)
            {
                diagnosticsNode.AffectedTrustLists.Value = snapshot.AffectedTrustLists;
                diagnosticsNode.AffectedTrustLists.StatusCode = StatusCodes.Good;
                diagnosticsNode.AffectedTrustLists.Timestamp = now;
            }

            if (diagnosticsNode.AffectedCertificateGroups != null)
            {
                diagnosticsNode.AffectedCertificateGroups.Value = snapshot.AffectedCertificateGroups;
                diagnosticsNode.AffectedCertificateGroups.StatusCode = StatusCodes.Good;
                diagnosticsNode.AffectedCertificateGroups.Timestamp = now;
            }

            if (diagnosticsNode.Errors != null)
            {
                diagnosticsNode.Errors.Value = snapshot.Errors;
                diagnosticsNode.Errors.StatusCode = StatusCodes.Good;
                diagnosticsNode.Errors.Timestamp = now;
            }

            diagnosticsNode.ClearChangeMasks(context, true);
        }

        /// <summary>
        /// Sets the DataValue status (and source timestamp) of a single
        /// <c>TransactionDiagnostics</c> Variable, tolerating a
        /// <see langword="null"/> Variable (optional children).
        /// </summary>
        private static void SetDiagnosticVariableStatus(
            BaseVariableState? variable,
            StatusCode statusCode,
            DateTime timestamp)
        {
            if (variable != null)
            {
                variable.StatusCode = statusCode;
                variable.Timestamp = timestamp;
            }
        }

        /// <inheritdoc/>
        public void RegisterPendingRotation(NodeId certificateType, Certificate oldCertificateWithKey)
        {
            ApplyChanges.RegisterPendingRotation(certificateType, oldCertificateWithKey);
        }

        /// <inheritdoc/>
        public bool TryGetShutdownToken(out CancellationToken shutdownToken)
        {
            try
            {
                shutdownToken = m_shutdownCts.Token;
            }
            catch (ObjectDisposedException)
            {
                shutdownToken = default;
                return false;
            }
            return !shutdownToken.IsCancellationRequested;
        }

        /// <inheritdoc/>
        public bool RunBackground(string operation, Func<CancellationToken, ValueTask> work)
        {
            return m_backgroundWork.Run(operation, work);
        }

        /// <summary>
        /// Determines whether <paramref name="certificateGroup"/>'s Purpose
        /// is <c>ApplicationCertificateType</c> per OPC 10000-12 §7.10.5,
        /// i.e. whether it is the standard <c>DefaultApplicationGroup</c>
        /// used for the Server's own ApplicationInstance Certificates, as
        /// opposed to a group used for another purpose (HTTPS, user
        /// credentials).
        /// </summary>
        internal static bool IsApplicationCertificateGroup(ServerCertificateGroup certificateGroup)
        {
            return certificateGroup.BrowseName == BrowseNames.DefaultApplicationGroup;
        }

        /// <summary>
        /// Builds the certificate group's private store identifier from the
        /// configured trust list, preserving the configured
        /// <see cref="CertificateStoreIdentifier.StoreType"/>. Re-inferring
        /// the type from the path alone (the single-argument constructor)
        /// would silently downgrade a configured custom store type to a
        /// directory store, making the push path write through a different
        /// store implementation than the validator reads. The TrustList uses
        /// the configured manager's optional <see cref="ICertificateStoreResolver"/>
        /// to resolve this metadata through instance-scoped providers. Without
        /// that capability, identifier-based built-in store access is retained.
        /// </summary>
        internal static CertificateStoreIdentifier CreateGroupStoreIdentifier(
            CertificateStoreIdentifier source)
        {
            return string.IsNullOrEmpty(source.StoreType)
                ? new CertificateStoreIdentifier(source.StorePath!)
                : new CertificateStoreIdentifier(source.StorePath!, source.StoreType!);
        }

        /// <inheritdoc/>
        public ICertificateStore OpenGroupStore(CertificateStoreIdentifier identifier)
        {
            return (Configuration.CertificateManager is ICertificateStoreResolver resolver
                ? resolver.OpenCertificateStore(identifier.StorePath!, identifier.StoreType)
                : identifier.OpenStore(Server.Telemetry)) ??
                throw ServiceResultException.ConfigurationError("Failed to open certificate group store.");
        }

        /// <inheritdoc/>
        public ServerCertificateGroup VerifyGroupId(NodeId certificateGroupId)
        {
            if (certificateGroupId.IsNull)
            {
                certificateGroupId = m_certificateGroups
                    .First(group => group.BrowseName == BrowseNames.DefaultApplicationGroup).NodeId;
            }

            return m_certificateGroups.FirstOrDefault(
                group => Utils.IsEqual(group.NodeId, certificateGroupId))
                ?? throw new ServiceResultException(
                    StatusCodes.BadInvalidArgument,
                    "Certificate group invalid.");
        }

        /// <inheritdoc/>
        public ServerCertificateGroup VerifyGroupAndTypeId(
            NodeId certificateGroupId,
            NodeId certificateTypeId)
        {
            // verify typeid must be set
            if (certificateTypeId.IsNull)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidArgument,
                    "Certificate type not specified.");
            }

            ServerCertificateGroup certificateGroup = VerifyGroupId(certificateGroupId);

            // verify certificate type
            bool foundCertType = certificateGroup.CertificateTypes
                .Any(t => Utils.IsEqual(t, certificateTypeId));
            if (!foundCertType)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidArgument,
                    "Certificate type not valid for certificate group.");
            }

            return certificateGroup;
        }

        /// <summary>
        /// Stops alarm monitoring, signals deferred effects to stop and stops the
        /// ConfigurationFile handler: the first half of shutdown, before host services go.
        /// </summary>
        internal async ValueTask StopAsync()
        {
            AlarmScheduler.Stop();
            CancelPendingWork();
            if (m_configurationFile != null)
            {
                await m_configurationFile.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Waits for the deferred ApplyChanges effects and the in-flight trust-material
        /// enforcement pass: the second half of shutdown.
        /// </summary>
        internal async ValueTask DrainAsync()
        {
            Task pending = ApplyChanges.PendingApplyChangesTask;
            Task pumpPending = TrustMaterial.PumpTask;

            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A faulted deferred apply is already logged where it runs;
                // never let it abort the shutdown drain.
                Logger.DeferredApplyChangesFaultedDuringShutdown(ex);
            }

            try
            {
                // Drain any in-flight trust-material enforcement pass so it
                // never runs against listeners/sessions being torn down. The
                // shutdown token cancelled above makes it bail out promptly.
                await pumpPending.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.DeferredApplyChangesFaultedDuringShutdown(ex);
            }
        }

        /// <summary>
        /// Stops and drains all push work.
        /// </summary>
        internal async ValueTask PrepareForShutdownAsync()
        {
            await StopAsync().ConfigureAwait(false);
            await DrainAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Signals any in-flight deferred <c>ApplyChanges</c> effects to stop,
        /// tolerating an already-disposed cancellation source.
        /// </summary>
        internal void CancelPendingWork()
        {
            try
            {
                m_shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed; nothing to cancel.
            }
            ApplyChanges.ReleaseDeferredWork();
        }

        /// <summary>
        /// Releases the push state. Signals deferred work first, then tears down the
        /// handlers, stores and transaction state it uses.
        /// </summary>
        public void Dispose()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;

            // Signal any in-flight deferred ApplyChanges and trust-material
            // enforcement pass to stop FIRST, before any member they use is
            // torn down below. PrepareForShutdownAsync drains those tasks
            // deterministically during the async server shutdown; Dispose
            // only signals (it must never block on async work).
            CancelPendingWork();

            // Stop reacting to trust-material changes before the
            // listeners/session manager are torn down. An enforcement
            // pass already in flight bails out on the shutdown token
            // cancelled above.
            TrustMaterial.Dispose();

            // Signal only: Dispose is synchronous. A deferred apply already
            // running stops at its next await once the token trips.
            m_backgroundWork.Dispose();

            // Dispose the TrustList handlers and the rejected store
            // instance held open for reuse across operations.
            foreach (ServerCertificateGroup certGroup in m_certificateGroups)
            {
                (certGroup.Node?.TrustList?.Handle as IDisposable)?.Dispose();
            }
            CertificatePush.Dispose();

            m_serverConfigurationNode = null;

            // Releases the ConfigurationFile handler (§7.10.20): cancels any
            // pending confirm/revert timer, disposes the open write stream
            // and the activity timer.
            m_configurationFile?.Dispose();
            m_configurationFile = null;

            // Cancels and disposes any transaction still active
            // (staged certificate/TrustList operations) so their
            // captured certificates and streams do not leak. Any
            // rotations produced by a commit are always drained and
            // handled (disposed or scheduled) by that same ApplyChanges
            // call before it returns, so there is no separate global
            // rotation list to clean up here.
            Coordinator.Reset();

            // The shutdown source was cancelled at the top of this
            // method; only the disposal remains.
            m_shutdownCts.Dispose();

            AlarmScheduler.Dispose();

            // Disposed LAST: a deferred apply that raced past the
            // cancellation above may still write the self-notification
            // flag from its own thread; disposing the ThreadLocal any
            // earlier would fault that task with ObjectDisposedException
            // and skip its remaining effect application.
            TrustMaterial.DisposeNotificationFlag();
        }

        /// <summary>
        /// Creates the default certificate groups from the configured trust stores and assigns
        /// each application certificate to exactly one group.
        /// </summary>
        private static List<ServerCertificateGroup> CreateCertificateGroups(ApplicationConfiguration configuration)
        {
            var certificateGroups = new List<ServerCertificateGroup>();
            // TODO: configure cert groups in configuration
            var defaultApplicationGroup = new ServerCertificateGroup
            {
                NodeId = ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup,
                BrowseName = BrowseNames.DefaultApplicationGroup,
                CertificateTypes = [],
                ApplicationCertificates = [],
                IssuerStore = CreateGroupStoreIdentifier(
                    configuration.SecurityConfiguration.TrustedIssuerCertificates),
                TrustedStore = CreateGroupStoreIdentifier(
                    configuration.SecurityConfiguration.TrustedPeerCertificates)
            };
            certificateGroups.Add(defaultApplicationGroup);

            if (configuration.SecurityConfiguration.UserIssuerCertificates != null &&
                configuration.SecurityConfiguration.TrustedUserCertificates != null)
            {
                var defaultUserGroup = new ServerCertificateGroup
                {
                    NodeId = ObjectIds.ServerConfiguration_CertificateGroups_DefaultUserTokenGroup,
                    BrowseName = BrowseNames.DefaultUserTokenGroup,
                    CertificateTypes = [],
                    ApplicationCertificates = [],
                    IssuerStore = CreateGroupStoreIdentifier(
                        configuration.SecurityConfiguration.UserIssuerCertificates),
                    TrustedStore = CreateGroupStoreIdentifier(
                        configuration.SecurityConfiguration.TrustedUserCertificates)
                };

                certificateGroups.Add(defaultUserGroup);
            }
            ServerCertificateGroup? defaultHttpsGroup = null;
            if (configuration.SecurityConfiguration.HttpsIssuerCertificates != null &&
                configuration.SecurityConfiguration.TrustedHttpsCertificates != null)
            {
                defaultHttpsGroup = new ServerCertificateGroup
                {
                    NodeId = ObjectIds.ServerConfiguration_CertificateGroups_DefaultHttpsGroup,
                    BrowseName = BrowseNames.DefaultHttpsGroup,
                    CertificateTypes = [],
                    ApplicationCertificates = [],
                    IssuerStore = CreateGroupStoreIdentifier(
                        configuration.SecurityConfiguration.HttpsIssuerCertificates),
                    TrustedStore = CreateGroupStoreIdentifier(
                        configuration.SecurityConfiguration.TrustedHttpsCertificates)
                };

                certificateGroups.Add(defaultHttpsGroup);
            }

            // Each certificate in ApplicationCertificates belongs to exactly one
            // CertificateGroup (OPC 10000-12 §7.8.3): an HttpsCertificateType
            // certificate to DefaultHttpsGroup, every other type to
            // DefaultApplicationGroup, whose CertificateTypes are
            // ApplicationCertificateType subtypes. Without a DefaultHttpsGroup
            // (no Https stores configured) an HttpsCertificateType certificate
            // stays manageable through DefaultApplicationGroup as before.
            foreach (CertificateIdentifier cert in configuration.SecurityConfiguration
                .ApplicationCertificates)
            {
                ServerCertificateGroup group =
                    cert.CertificateType == ObjectTypeIds.HttpsCertificateType && defaultHttpsGroup != null
                        ? defaultHttpsGroup
                        : defaultApplicationGroup;
                if (!group.CertificateTypes.Contains(cert.CertificateType))
                {
                    group.CertificateTypes =
                    [
                        .. group.CertificateTypes,
                        .. new NodeId[] { cert.CertificateType }
                    ];
                }
                group.ApplicationCertificates = group.ApplicationCertificates.AddItem(cert);
            }

            return certificateGroups;
        }

#pragma warning disable CA2213 // The configuration node is owned by the address space, not by the engine.
        private ServerConfigurationState? m_serverConfigurationNode;
#pragma warning restore CA2213
        private ApplicationConfigurationFile? m_configurationFile;
        private readonly List<ServerCertificateGroup> m_certificateGroups;
        private readonly ServerSystemContext m_systemContext;
        private readonly CancellationTokenSource m_shutdownCts = new();
        private readonly BackgroundTaskScope m_backgroundWork;
        private bool m_disposed;
    }
}
