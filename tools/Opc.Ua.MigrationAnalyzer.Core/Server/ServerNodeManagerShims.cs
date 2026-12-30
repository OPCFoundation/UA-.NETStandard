// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Migration shims for the core, diagnostics and configuration node
    /// managers that 2.1 merged into <see cref="IServerNodeManager"/>.
    /// </summary>
    /// <remarks>
    /// The <c>DiagnosticsNodeManager</c> and <c>ConfigurationNodeManager</c>
    /// accessors of <see cref="IServerInternal"/> and
    /// <see cref="IMasterNodeManager"/> return the
    /// <see cref="IServerNodeManager"/>. The members of the 2.0.3
    /// <c>IDiagnosticsNodeManager</c> and <c>IConfigurationNodeManager</c>
    /// interfaces are restored on <see cref="IServerNodeManager"/> and
    /// forward to <see cref="IServerNodeManager.Diagnostics"/>,
    /// <see cref="IServerNodeManager.Capabilities"/>,
    /// <see cref="IServerNodeManager.ServerConfiguration"/> and
    /// <see cref="IServerNodeManager.NamespaceMetadata"/>. The configuration
    /// members throw <see cref="InvalidOperationException"/> when the server
    /// node manager hosts no Part 12 server configuration. The interfaces
    /// themselves are not restored: declare the variables as
    /// <see cref="IServerNodeManager"/> or <c>var</c>.
    /// </remarks>
    public static class ServerNodeManagerShims
    {
        private const string kAccessor = MigrationShim.Removed +
            "One ServerNodeManager replaces the core, diagnostics and configuration node managers; " +
            "use ServerNodeManager, or the Diagnostics, Capabilities, ServerConfiguration and " +
            "NamespaceMetadata services it exposes." +
            MigrationShim.ServerNodeManagerGuide;

        private const string kDiagnostics = MigrationShim.Removed +
            "The diagnostics moved to IServerNodeManager.Diagnostics (IServerDiagnostics); " +
            "use serverNodeManager.Diagnostics or IServerInternal.Diagnostics." +
            MigrationShim.ServerNodeManagerGuide;

        private const string kCapabilities = MigrationShim.Removed +
            "The server capabilities moved to IServerNodeManager.Capabilities (IServerCapabilitiesRegistry); " +
            "use serverNodeManager.Capabilities or IServerInternal.Capabilities." +
            MigrationShim.ServerNodeManagerGuide;

        private const string kConfiguration = MigrationShim.Removed +
            "The Part 12 server configuration moved to IServerNodeManager.ServerConfiguration " +
            "(IServerConfigurationService, null without push configuration); " +
            "use serverNodeManager.ServerConfiguration or IServerInternal.ServerConfiguration." +
            MigrationShim.ServerNodeManagerGuide;

        private const string kNamespaceMetadata = MigrationShim.Removed +
            "The namespace metadata moved to IServerNodeManager.NamespaceMetadata (INamespaceMetadataService); " +
            "use serverNodeManager.NamespaceMetadata or IServerInternal.NamespaceMetadata." +
            MigrationShim.ServerNodeManagerGuide;

        extension(IServerInternal server)
        {
            /// <summary>
            /// The node manager that hosts the server diagnostics.
            /// </summary>
            [Obsolete(kAccessor)]
            public IServerNodeManager DiagnosticsNodeManager => Require(server).ServerNodeManager;

            /// <summary>
            /// The node manager that hosts the server configuration.
            /// </summary>
            [Obsolete(kAccessor)]
            public IServerNodeManager ConfigurationNodeManager => Require(server).ServerNodeManager;
        }

        extension(IMasterNodeManager master)
        {
            /// <summary>
            /// The node manager that hosts the server diagnostics, or
            /// <see langword="null"/> before it is created.
            /// </summary>
            [Obsolete(kAccessor)]
            public IServerNodeManager? DiagnosticsNodeManager => Require(master).ServerNodeManager;

            /// <summary>
            /// The node manager that hosts the server configuration, or
            /// <see langword="null"/> before it is created.
            /// </summary>
            [Obsolete(kAccessor)]
            public IServerNodeManager? ConfigurationNodeManager => Require(master).ServerNodeManager;
        }

        extension(IMainNodeManagerFactory factory)
        {
            /// <summary>
            /// Creates the node manager that hosts the server configuration.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use IMainNodeManagerFactory.CreateServerNodeManager()." +
                MigrationShim.ServerNodeManagerGuide)]
            public IServerNodeManager CreateConfigurationNodeManager()
            {
                return Require(factory).CreateServerNodeManager();
            }
        }

        extension(IServerNodeManager manager)
        {
            /// <summary>
            /// Whether the server diagnostics are enabled.
            /// </summary>
            [Obsolete(kDiagnostics)]
            public bool DiagnosticsEnabled => Diagnostics(manager).DiagnosticsEnabled;

            /// <summary>
            /// Enables or disables the server diagnostics.
            /// </summary>
            /// <param name="context">The system context.</param>
            /// <param name="enabled">Whether to enable the diagnostics.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kDiagnostics)]
            public ValueTask SetDiagnosticsEnabledAsync(
                ServerSystemContext context,
                bool enabled,
                CancellationToken cancellationToken = default)
            {
                return Diagnostics(manager).SetDiagnosticsEnabledAsync(context, enabled, cancellationToken);
            }

            /// <summary>
            /// Updates the diagnostics nodes on the next scan.
            /// </summary>
            [Obsolete(kDiagnostics)]
            public void ForceDiagnosticsScan()
            {
                Diagnostics(manager).ForceDiagnosticsScan();
            }

            /// <summary>
            /// Creates the server diagnostics summary.
            /// </summary>
            /// <param name="systemContext">The system context.</param>
            /// <param name="diagnostics">The diagnostics summary.</param>
            /// <param name="updateCallback">Updates the summary before a read.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kDiagnostics)]
            public ValueTask CreateServerDiagnosticsAsync(
                ServerSystemContext systemContext,
                ServerDiagnosticsSummaryDataType diagnostics,
                NodeValueSimpleEventHandler updateCallback,
                CancellationToken cancellationToken = default)
            {
                return Diagnostics(manager).CreateServerDiagnosticsAsync(
                    systemContext, diagnostics, Convert(updateCallback)!, cancellationToken);
            }

            /// <summary>
            /// Creates the diagnostics of a session.
            /// </summary>
            /// <param name="systemContext">The system context.</param>
            /// <param name="diagnostics">The session diagnostics.</param>
            /// <param name="updateCallback">Updates the diagnostics before a read.</param>
            /// <param name="securityDiagnostics">The session security diagnostics.</param>
            /// <param name="updateSecurityCallback">Updates the security diagnostics before a read.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            /// <returns>The NodeId of the session diagnostics object.</returns>
            [Obsolete(kDiagnostics)]
            public ValueTask<NodeId> CreateSessionDiagnosticsAsync(
                ServerSystemContext systemContext,
                SessionDiagnosticsDataType diagnostics,
                NodeValueSimpleEventHandler updateCallback,
                SessionSecurityDiagnosticsDataType securityDiagnostics,
                NodeValueSimpleEventHandler updateSecurityCallback,
                CancellationToken cancellationToken = default)
            {
                return Diagnostics(manager).CreateSessionDiagnosticsAsync(
                    systemContext,
                    diagnostics,
                    Convert(updateCallback)!,
                    securityDiagnostics,
                    Convert(updateSecurityCallback)!,
                    cancellationToken);
            }

            /// <summary>
            /// Creates the diagnostics of a subscription.
            /// </summary>
            /// <param name="systemContext">The system context.</param>
            /// <param name="diagnostics">The subscription diagnostics.</param>
            /// <param name="updateCallback">Updates the diagnostics before a read.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            /// <returns>The NodeId of the subscription diagnostics variable.</returns>
            [Obsolete(kDiagnostics)]
            public ValueTask<NodeId> CreateSubscriptionDiagnosticsAsync(
                ServerSystemContext systemContext,
                SubscriptionDiagnosticsDataType diagnostics,
                NodeValueSimpleEventHandler updateCallback,
                CancellationToken cancellationToken = default)
            {
                return Diagnostics(manager).CreateSubscriptionDiagnosticsAsync(
                    systemContext, diagnostics, Convert(updateCallback)!, cancellationToken);
            }

            /// <summary>
            /// Deletes the diagnostics of a session.
            /// </summary>
            /// <param name="systemContext">The system context.</param>
            /// <param name="nodeId">The NodeId of the session diagnostics object.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kDiagnostics)]
            public ValueTask DeleteSessionDiagnosticsAsync(
                ServerSystemContext systemContext,
                NodeId nodeId,
                CancellationToken cancellationToken = default)
            {
                return Diagnostics(manager).DeleteSessionDiagnosticsAsync(systemContext, nodeId, cancellationToken);
            }

            /// <summary>
            /// Deletes the diagnostics of a subscription.
            /// </summary>
            /// <param name="systemContext">The system context.</param>
            /// <param name="nodeId">The NodeId of the subscription diagnostics variable.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kDiagnostics)]
            public ValueTask DeleteSubscriptionDiagnosticsAsync(
                ServerSystemContext systemContext,
                NodeId nodeId,
                CancellationToken cancellationToken = default)
            {
                return Diagnostics(manager).DeleteSubscriptionDiagnosticsAsync(
                    systemContext, nodeId, cancellationToken);
            }

            /// <summary>
            /// Adds an aggregate function to the server capabilities.
            /// </summary>
            /// <param name="aggregateId">The aggregate function NodeId.</param>
            /// <param name="aggregateName">The aggregate function name.</param>
            /// <param name="isHistorical">Whether the aggregate supports history reads.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kCapabilities)]
            public ValueTask AddAggregateFunctionAsync(
                NodeId aggregateId,
                string aggregateName,
                bool isHistorical,
                CancellationToken cancellationToken = default)
            {
                return Capabilities(manager).AddAggregateFunctionAsync(
                    aggregateId, aggregateName, isHistorical, cancellationToken);
            }

            /// <summary>
            /// Adds a modelling rule to the server capabilities.
            /// </summary>
            /// <param name="modellingRuleId">The modelling rule NodeId.</param>
            /// <param name="modellingRuleName">The modelling rule name.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kCapabilities)]
            public ValueTask AddModellingRuleAsync(
                NodeId modellingRuleId,
                string modellingRuleName,
                CancellationToken cancellationToken = default)
            {
                return Capabilities(manager).AddModellingRuleAsync(modellingRuleId, modellingRuleName, cancellationToken);
            }

            /// <summary>
            /// Publishes the conformance units and server profiles.
            /// </summary>
            /// <param name="conformanceUnits">The conformance units.</param>
            /// <param name="serverProfiles">The server profile URIs.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kCapabilities)]
            public ValueTask PublishConformanceUnitsAsync(
                ArrayOf<QualifiedName> conformanceUnits,
                ArrayOf<string> serverProfiles,
                CancellationToken cancellationToken = default)
            {
                return Capabilities(manager).PublishConformanceUnitsAsync(
                    conformanceUnits, serverProfiles, cancellationToken);
            }

            /// <summary>
            /// Returns the default history capabilities object.
            /// </summary>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kCapabilities)]
            public ValueTask<HistoryServerCapabilitiesState> GetDefaultHistoryCapabilitiesAsync(
                CancellationToken cancellationToken = default)
            {
                return Capabilities(manager).GetDefaultHistoryCapabilitiesAsync(cancellationToken);
            }

            /// <summary>
            /// Updates the EventNotifier of the Server object.
            /// </summary>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kCapabilities)]
            public ValueTask UpdateServerEventNotifierAsync(CancellationToken cancellationToken = default)
            {
                return Capabilities(manager).UpdateServerEventNotifierAsync(cancellationToken);
            }

            /// <summary>
            /// Creates the namespace metadata object of a namespace.
            /// </summary>
            /// <param name="namespaceUri">The namespace URI.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kNamespaceMetadata)]
            public ValueTask<NamespaceMetadataState?> CreateNamespaceMetadataStateAsync(
                string namespaceUri,
                CancellationToken cancellationToken = default)
            {
                return NamespaceMetadata(manager).CreateNamespaceMetadataStateAsync(namespaceUri, cancellationToken);
            }

            /// <summary>
            /// Returns the namespace metadata object of a namespace.
            /// </summary>
            /// <param name="namespaceUri">The namespace URI.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kNamespaceMetadata)]
            public ValueTask<NamespaceMetadataState?> GetNamespaceMetadataStateAsync(
                string namespaceUri,
                CancellationToken cancellationToken = default)
            {
                return NamespaceMetadata(manager).GetNamespaceMetadataStateAsync(namespaceUri, cancellationToken);
            }

            /// <summary>
            /// Returns the namespace metadata object of a namespace.
            /// </summary>
            /// <param name="namespaceIndex">The namespace index.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kNamespaceMetadata)]
            public ValueTask<NamespaceMetadataState?> GetNamespaceMetadataStateAsync(
                ushort namespaceIndex,
                CancellationToken cancellationToken = default)
            {
                return NamespaceMetadata(manager).GetNamespaceMetadataStateAsync(namespaceIndex, cancellationToken);
            }

            /// <summary>
            /// Creates the Part 12 ServerConfiguration object synchronously,
            /// blocking on
            /// <see cref="IServerConfigurationService.CreateServerConfigurationAsync"/>.
            /// </summary>
            /// <param name="systemContext">The system context.</param>
            /// <param name="configuration">The application configuration.</param>
            [Obsolete(MigrationShim.Removed +
                "Use await serverNodeManager.ServerConfiguration.CreateServerConfigurationAsync(...)." +
                MigrationShim.ServerNodeManagerGuide)]
            public void CreateServerConfiguration(
                ServerSystemContext systemContext,
                ApplicationConfiguration configuration)
            {
                MigrationShim.Wait(ServerConfiguration(manager).CreateServerConfigurationAsync(
                    systemContext, configuration));
            }

            /// <summary>
            /// Binds the KeyCredential push methods of a subject.
            /// </summary>
            /// <param name="subject">The push subject.</param>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kConfiguration)]
            public ValueTask BindKeyCredentialPushAsync(
                KeyCredentialPushSubject subject,
                CancellationToken cancellationToken = default)
            {
                return ServerConfiguration(manager).BindKeyCredentialPushAsync(subject, cancellationToken);
            }

            /// <summary>
            /// Throws when the caller has no secure administrative access.
            /// </summary>
            /// <param name="context">The system context.</param>
            [Obsolete(kConfiguration)]
            public void HasApplicationSecureAdminAccess(ISystemContext context)
            {
                ServerConfiguration(manager).HasApplicationSecureAdminAccess(context);
            }

            /// <summary>
            /// Throws when the caller has no secure administrative access to
            /// a trust list.
            /// </summary>
            /// <param name="context">The system context.</param>
            /// <param name="trustedStore">The trusted store.</param>
            [Obsolete(kConfiguration)]
            public void HasApplicationSecureAdminAccess(
                ISystemContext context,
                CertificateStoreIdentifier trustedStore)
            {
                ServerConfiguration(manager).HasApplicationSecureAdminAccess(context, trustedStore);
            }

            /// <summary>
            /// Starts the certificate expiration alarm monitoring.
            /// </summary>
            /// <param name="interval">The check interval.</param>
            [Obsolete(kConfiguration)]
            public void StartAlarmMonitoring(TimeSpan interval)
            {
                ServerConfiguration(manager).StartAlarmMonitoring(interval);
            }

            /// <summary>
            /// Stops the certificate expiration alarm monitoring.
            /// </summary>
            [Obsolete(kConfiguration)]
            public void StopAlarmMonitoring()
            {
                ServerConfiguration(manager).StopAlarmMonitoring();
            }

            /// <summary>
            /// The delay between the ApplyChanges response and the
            /// reconfiguration it triggers.
            /// </summary>
            [Obsolete(kConfiguration)]
            public TimeSpan ApplyChangesGracePeriod
            {
                get => ServerConfiguration(manager).ApplyChangesGracePeriod;
                set => ServerConfiguration(manager).ApplyChangesGracePeriod = value;
            }

            /// <summary>
            /// Waits until the pending ApplyChanges reconfigurations ran.
            /// </summary>
            /// <param name="cancellationToken">The cancellation token.</param>
            [Obsolete(kConfiguration)]
            public Task DrainPendingApplyChangesAsync(CancellationToken cancellationToken = default)
            {
                return ServerConfiguration(manager).DrainPendingApplyChangesAsync(cancellationToken);
            }
        }

        internal static DiagnosticsUpdateHandler? Convert(NodeValueSimpleEventHandler? handler)
        {
            return handler == null ? null : handler.Invoke;
        }

        internal static IServerDiagnostics Diagnostics(IServerNodeManager manager)
        {
            return Require(manager).Diagnostics;
        }

        internal static IServerCapabilitiesRegistry Capabilities(IServerNodeManager manager)
        {
            return Require(manager).Capabilities;
        }

        internal static IServerConfigurationService ServerConfiguration(IServerNodeManager manager)
        {
            return Require(manager).ServerConfiguration ??
                throw new InvalidOperationException(
                    "The server node manager hosts no Part 12 server configuration. " +
                    "Pass PushConfigurationDependencies to the ServerNodeManager or MainNodeManagerFactory.");
        }

        internal static INamespaceMetadataService NamespaceMetadata(IServerNodeManager manager)
        {
            return Require(manager).NamespaceMetadata ??
                throw new InvalidOperationException(
                    "The server node manager hosts no namespace metadata.");
        }

        private static T Require<T>(T value) where T : class
        {
            return value ?? throw new ArgumentNullException(nameof(value));
        }
    }
}
