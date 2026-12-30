// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Fluent;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The 2.0.3 diagnostics node manager, restored as a
    /// <see cref="ServerNodeManager"/> without Part 12 server configuration.
    /// </summary>
    /// <remarks>
    /// The constructors keep their 2.0.3 shapes. The members of the 2.0.3
    /// <c>IDiagnosticsNodeManager</c> interface forward to
    /// <see cref="ServerNodeManager.Diagnostics"/> and
    /// <see cref="ServerNodeManager.Capabilities"/>, so a 2.0.3 subclass that
    /// calls them builds. The diagnostics hooks a 2.0.3 subclass could
    /// override (<c>OnReadDiagnosticsArray</c>, <c>OnBeforeReadDiagnostics</c>)
    /// are not restored.
    /// </remarks>
    [Obsolete(MigrationShim.Removed +
        "Derive from ServerNodeManager, which has the same constructors." +
        MigrationShim.ServerNodeManagerGuide)]
    public class DiagnosticsNodeManager : ServerNodeManager
    {
        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        public DiagnosticsNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : this(
                  server,
                  configuration,
                  server.Telemetry.CreateLogger<DiagnosticsNodeManager>(),
                  timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        public DiagnosticsNodeManager(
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
        /// <param name="timeProvider">The time provider of the diagnostics
        /// scan, or <see langword="null"/> for the server's.</param>
        public DiagnosticsNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider)
            : base(server.AsNodeProviderContext(), configuration, logger, timeProvider)
        {
        }

        /// <summary>
        /// Initializes the node manager with alias-name options and Part 12
        /// push configuration.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">The time provider, or
        /// <see langword="null"/> for the server's.</param>
        /// <param name="aliasNameOptions">The alias-name options, or
        /// <see langword="null"/>.</param>
        /// <param name="pushConfiguration">The push configuration, or
        /// <see langword="null"/> to host no server configuration.</param>
        protected DiagnosticsNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider,
            AliasNameServerOptions? aliasNameOptions,
            PushConfigurationDependencies? pushConfiguration)
            : base(server.AsNodeProviderContext(), configuration, logger, timeProvider, aliasNameOptions, pushConfiguration)
        {
        }

        /// <summary>
        /// The server the node manager runs in.
        /// </summary>
        [Obsolete(MigrationShim.Removed +
            "Use Context, the INodeProviderContext of the node manager." +
            MigrationShim.NodeManagerGuide)]
        public new IServerInternal Server => base.Server;

        /// <summary>
        /// Whether the server diagnostics are enabled.
        /// </summary>
        [Obsolete(kDiagnostics)]
        public bool DiagnosticsEnabled => ServerNodeManagerShims.Diagnostics(this).DiagnosticsEnabled;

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
            return ServerNodeManagerShims.Diagnostics(this).SetDiagnosticsEnabledAsync(
                context, enabled, cancellationToken);
        }

        /// <summary>
        /// Updates the diagnostics nodes on the next scan.
        /// </summary>
        [Obsolete(kDiagnostics)]
        public void ForceDiagnosticsScan()
        {
            ServerNodeManagerShims.Diagnostics(this).ForceDiagnosticsScan();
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
            return ServerNodeManagerShims.Diagnostics(this).CreateServerDiagnosticsAsync(
                systemContext, diagnostics, ServerNodeManagerShims.Convert(updateCallback)!, cancellationToken);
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
            return ServerNodeManagerShims.Diagnostics(this).CreateSessionDiagnosticsAsync(
                systemContext,
                diagnostics,
                ServerNodeManagerShims.Convert(updateCallback)!,
                securityDiagnostics,
                ServerNodeManagerShims.Convert(updateSecurityCallback)!,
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
            return ServerNodeManagerShims.Diagnostics(this).CreateSubscriptionDiagnosticsAsync(
                systemContext, diagnostics, ServerNodeManagerShims.Convert(updateCallback)!, cancellationToken);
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
            return ServerNodeManagerShims.Diagnostics(this).DeleteSessionDiagnosticsAsync(
                systemContext, nodeId, cancellationToken);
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
            return ServerNodeManagerShims.Diagnostics(this).DeleteSubscriptionDiagnosticsAsync(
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
            return ServerNodeManagerShims.Capabilities(this).AddAggregateFunctionAsync(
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
            return ServerNodeManagerShims.Capabilities(this).AddModellingRuleAsync(
                modellingRuleId, modellingRuleName, cancellationToken);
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
            return ServerNodeManagerShims.Capabilities(this).PublishConformanceUnitsAsync(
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
            return ServerNodeManagerShims.Capabilities(this).GetDefaultHistoryCapabilitiesAsync(cancellationToken);
        }

        /// <summary>
        /// Updates the EventNotifier of the Server object.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        [Obsolete(kCapabilities)]
        public ValueTask UpdateServerEventNotifierAsync(CancellationToken cancellationToken = default)
        {
            return ServerNodeManagerShims.Capabilities(this).UpdateServerEventNotifierAsync(cancellationToken);
        }

        private const string kDiagnostics = MigrationShim.Removed +
            "Use ServerNodeManager.Diagnostics (IServerDiagnostics)." +
            MigrationShim.ServerNodeManagerGuide;

        private const string kCapabilities = MigrationShim.Removed +
            "Use ServerNodeManager.Capabilities (IServerCapabilitiesRegistry)." +
            MigrationShim.ServerNodeManagerGuide;
    }
}
