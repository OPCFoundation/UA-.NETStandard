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
    /// The OPC UA Part 12 configuration of the server, hosted by the server node manager that owns
    /// namespace 0. It composes one <see cref="ServerPushConfiguration"/> engine and binds it to the
    /// <c>ServerConfiguration</c> nodes, binds KeyCredential push subjects to the
    /// <c>KeyCredentialConfiguration</c> folder and Part 18 user management to the
    /// <c>UserManagement</c> object. It owns no nodes: the host gives it the nodes to bind and
    /// registers the alarm instances it creates. Certificate alarms live in the sibling
    /// <c>ServerConfigurationService.CertificateAlarms.cs</c>.
    /// </summary>
    public sealed partial class ServerConfigurationService : IServerConfigurationService, IDisposable
    {
        /// <summary>
        /// Creates the configuration of the server whose namespace 0 is owned by <paramref name="host"/>.
        /// </summary>
        /// <param name="host">The server node manager that owns the configuration nodes.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">
        /// The provider of the certificate-alarm timer and the ApplyChanges delay, or
        /// <see langword="null"/> to use the server's provider and otherwise <see cref="TimeProvider.System"/>.
        /// </param>
        /// <param name="dependencies">The replaceable collaborators of the push engine.</param>
        internal ServerConfigurationService(
            DiagnosticsNodeManager host,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider,
            PushConfigurationDependencies dependencies)
        {
            m_host = host;
            m_configuration = configuration;
            m_logger = logger;
            m_push = new ServerPushConfiguration(
                host.Server,
                configuration,
                logger,
                host.SystemContext,
                timeProvider,
                dependencies.Coordinator,
                dependencies.PendingKeyStore,
                dependencies.KeyGenerator,
                dependencies.TrustListEffectHandler,
                dependencies.Options);
            m_keyCredentialPush = new KeyCredentialPushBinder(host, m_push);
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
        /// The certificate push methods of the engine.
        /// </summary>
        internal ServerCertificatePush CertificatePush => m_push.CertificatePush;

        /// <summary>
        /// Replaces a loaded configuration node with its active node class: the server's
        /// <c>ServerConfiguration</c> object and its <c>CertificateGroups</c> folder.
        /// </summary>
        /// <returns>The active node, or <see langword="null"/> when the node is not a configuration node.</returns>
        internal NodeState? ReplacePredefinedNode(ISystemContext context, BaseObjectState passiveNode)
        {
            NodeId typeId = passiveNode.TypeDefinitionId;
            if (typeId.NamespaceIndex != 0 || !typeId.TryGetValue(out uint numericId))
            {
                return null;
            }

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
                        return null;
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
                default:
                    return null;
            }
        }

        /// <summary>
        /// Stops the push engine's deferred work and tears down its handlers.
        /// </summary>
        public void Dispose()
        {
            // The engine signals its deferred ApplyChanges and trust-material
            // work to stop before it tears down the handlers and state they use.
            m_push.Dispose();

            // m_serverConfigurationNode is owned by the address space, not by this service
            m_serverConfigurationNode = null;
            m_userManagementBinding?.Dispose();
            m_userManagementBinding = null;
        }

        /// <summary>
        /// Stops alarm and user-management work and drains deferred configuration effects before
        /// the host tears down its address space (OPC UA Part 12 §7.10.9). The pending effects are
        /// first signalled to stop, so a long grace period does not delay shutdown and no effect runs
        /// against a listener or manager that is about to be disposed, and then awaited.
        /// </summary>
        internal async ValueTask PrepareForShutdownAsync()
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

        /// <summary>
        /// Cancels the PushManagement transaction of a closing Session and closes its TrustList
        /// write handles, so an abandoned transaction does not block every other Session
        /// (OPC UA Part 12 §7.10.2).
        /// </summary>
        internal void SessionClosing(NodeId sessionId)
        {
            m_push.SessionClosing(sessionId);
        }

        /// <inheritdoc/>
        public async ValueTask CreateServerConfigurationAsync(
            ServerSystemContext systemContext,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken = default)
        {
            m_push.ConfigureServerConfiguration(systemContext, m_serverConfigurationNode!, m_host);
            await m_push.GrantSecurityAdminCallPermissionsAsync(
                systemContext,
                m_serverConfigurationNode!,
                m_host,
                cancellationToken).ConfigureAwait(false);

            IServerInternal server = m_host.Server;
            if (server.UserManagement != null)
            {
                m_userManagementBinding?.Dispose();
                m_userManagementBinding = UserManagement.UserManagementBinding.Bind(
                    m_host,
                    server.UserManagement,
                    server.SessionManager);
            }
            else
            {
                m_userManagementBinding?.Dispose();
                m_userManagementBinding = null;
                await m_host.DeleteNodeAsync(systemContext, new NodeId(Objects.UserManagement), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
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

#pragma warning disable CA2213 // m_serverConfigurationNode and m_host are owned by the address space, not by this service.
        private ServerConfigurationState? m_serverConfigurationNode;
        private UserManagement.UserManagementBinding? m_userManagementBinding;
        private readonly DiagnosticsNodeManager m_host;
#pragma warning restore CA2213
        private readonly ApplicationConfiguration m_configuration;
        private readonly ILogger m_logger;

        /// <summary>
        /// The push configuration engine bound to the ServerConfiguration nodes.
        /// </summary>
        private readonly ServerPushConfiguration m_push;

        /// <summary>
        /// Binds KeyCredential push subjects to the host's KeyCredentialConfiguration folder.
        /// </summary>
        private readonly KeyCredentialPushBinder m_keyCredentialPush;
    }

    internal static partial class ServerConfigurationServiceLog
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
