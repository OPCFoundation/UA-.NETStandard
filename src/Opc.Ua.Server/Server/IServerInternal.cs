// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Identity;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The interface that a server exposes to objects that it contains.
    /// </summary>
    /// <remarks>
    /// Components that only need to observe the server and act on it should take
    /// <see cref="IServerContext"/> instead. This interface additionally hands out the
    /// server's subsystems, which a component should ask for by constructor injection
    /// rather than reach for through an ambient handle.
    /// </remarks>
    public interface IServerInternal : IServerContext, IAuditEventServer, IDisposable
    {
        /// <summary>
        /// The endpoint addresses used by the server.
        /// </summary>
        /// <value>The endpoint addresses.</value>
        IEnumerable<Uri> EndpointAddresses { get; }

        /// <summary>
        /// The table of namespace uris known to the server.
        /// </summary>
        /// <value>The namespace URIs.</value>
        NamespaceTable NamespaceUris { get; }

        /// <summary>
        /// The table of remote server uris known to the server.
        /// </summary>
        /// <value>The server URIs.</value>
        StringTable ServerUris { get; }

        /// <summary>
        /// The factory used to create encodeable objects that the server understands.
        /// </summary>
        /// <value>The factory.</value>
        IEncodeableFactory Factory { get; }

        /// <summary>
        /// The datatypes, object types and variable types known to the server.
        /// </summary>
        /// <value>The type tree.</value>
        /// <remarks>
        /// The type tree table is a global object that all components of a server have access to.
        /// Node managers must populate this table with all types that they define.
        /// This object is thread safe.
        /// </remarks>
        TypeTable TypeTree { get; }

        /// <summary>
        /// The factory which helps creating main
        /// node managers used by the server.
        /// </summary>
        IMainNodeManagerFactory MainNodeManagerFactory { get; }

        /// <summary>
        /// The master node manager for the server.
        /// </summary>
        /// <value>The node manager.</value>
        IMasterNodeManager NodeManager { get; }


        /// <summary>
        /// The server node manager: the single owner of namespace 0, which hosts the server
        /// diagnostics, capabilities, configuration and namespace metadata.
        /// </summary>
        /// <value>The server node manager.</value>
        IServerNodeManager ServerNodeManager { get; }

        /// <summary>
        /// The server, session and subscription diagnostics hosted by the server node manager.
        /// </summary>
        IServerDiagnostics Diagnostics { get; }

        /// <summary>
        /// The server capabilities hosted by the server node manager.
        /// </summary>
        IServerCapabilitiesRegistry Capabilities { get; }

        /// <summary>
        /// The server configuration (push management, OPC 10000-12 §7.10) hosted by the
        /// server node manager, or <see langword="null"/> before the address space is created.
        /// </summary>
        IServerConfigurationService? ServerConfiguration { get; }

        /// <summary>
        /// The namespace metadata of <c>Server/Namespaces</c> hosted by the server node manager,
        /// or <see langword="null"/> before the address space is created.
        /// </summary>
        INamespaceMetadataService? NamespaceMetadata { get; }

        /// <summary>
        /// The manager for events that all components use to queue events that occur.
        /// </summary>
        /// <value>The event manager.</value>
        EventManager EventManager { get; }

        /// <summary>
        /// A manager for localized resources that components can use to localize text.
        /// </summary>
        /// <value>The resource manager.</value>
        ResourceManager ResourceManager { get; }

        /// <summary>
        /// A manager for outstanding requests that allows components to receive notifications if the timeout or are cancelled.
        /// </summary>
        /// <value>The request manager.</value>
        RequestManager RequestManager { get; }

        /// <summary>
        /// A manager for aggregate calculators supported by the server.
        /// </summary>
        /// <value>The aggregate manager.</value>
        AggregateManager AggregateManager { get; }

        /// <summary>
        /// The manager for active sessions.
        /// </summary>
        /// <value>The session manager.</value>
        ISessionManager SessionManager { get; }

        /// <summary>
        /// The manager for role identity / application / endpoint mapping rules
        /// per OPC UA Part 18 §6.4. <c>null</c> only on stripped-down server hosts
        /// that don't expose Server.ServerCapabilities.RoleSet. Integrators override
        /// the default in-memory implementation through
        /// <see cref="ServerComponentResolver.CreateRoleManager"/> or by registering one in
        /// the service container.
        /// </summary>
        IRoleManager RoleManager { get; }

        /// <summary>
        /// The registry that validates user identity tokens. Integrators
        /// add authenticators to the default registry rather than replacing it;
        /// see <c>ServerIdentityRegistryExtensions.RegisterDefaultAuthenticators</c>.
        /// </summary>
        IServerIdentityRegistry IdentityRegistry { get; }

        /// <summary>
        /// The manager for the OPC UA Part 18 §5 user-management model.
        /// <c>null</c> when the server doesn't expose
        /// <c>ServerConfiguration.UserManagement</c>. Integrators supply a concrete
        /// instance through <see cref="ServerComponentResolver.CreateUserManagement"/> or by
        /// registering one in the service container.
        /// </summary>
        UserManagement.IUserManagement? UserManagement { get; }

        /// <summary>
        /// The manager for active subscriptions.
        /// </summary>
        ISubscriptionManager SubscriptionManager { get; }

        /// <summary>
        /// The factory for (durable) monitored item queues
        /// </summary>
        IMonitoredItemQueueFactory MonitoredItemQueueFactory { get; }

        /// <summary>
        /// The store to persist and retrieve subscriptions
        /// </summary>
        ISubscriptionStore SubscriptionStore { get; }

        /// <summary>
        /// The factory the server was configured with to mint the NodeIds of nodes created at
        /// runtime, or <see langword="null"/> to let each node manager use its own default.
        /// </summary>
        IRebasableNodeIdFactory? NodeIdFactory { get; }

        /// <summary>
        /// Whether the node managers refuse to mint a NodeId they already gave a different
        /// browse path, or <see langword="null"/> to leave each factory on its own default.
        /// </summary>
        bool? DetectNodeIdCollisions { get; }

        /// <summary>
        /// The server-wide registry of Part 11 historian providers; never <see langword="null"/>.
        /// </summary>
        IHistorianProviderRegistry HistorianRegistry { get; }

        /// <summary>
        /// The server-wide registry of Part 17 alias-name stores; never <see langword="null"/>.
        /// </summary>
        IAliasNameStoreRegistry AliasNameStoreRegistry { get; }

        /// <summary>
        /// The server's telemetry context
        /// </summary>
        ITelemetryContext Telemetry { get; }

        /// <summary>
        /// Whether the server is currently running.
        /// </summary>
        /// <value>
        /// 	<c>true</c> if this instance is running; otherwise, <c>false</c>.
        /// </value>
        /// <remarks>
        /// This flag is set to false when the server shuts down. Threads running should check this flag whenever
        /// they return from a blocking operation. If it is false the thread should clean up and terminate.
        /// </remarks>
        bool IsRunning { get; }

        /// <summary>
        /// Called by any component to report a global event.
        /// </summary>
        /// <param name="e">The event.</param>
        void ReportEvent(IFilterTarget e);

        /// <summary>
        /// Called by any component to report a global event.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="e">The event.</param>
        void ReportEvent(ISystemContext context, IFilterTarget e);

        /// <summary>
        /// Asynchronously reports a global event, awaiting an asynchronous report sink so the caller
        /// is never blocked.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="e">The event.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask ReportEventAsync(
            ISystemContext context,
            IFilterTarget e,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Updates the server status safely.
        /// </summary>
        /// <param name="action">Action to perform on the server status object.</param>
        void UpdateServerStatus(Action<ServerStatusValue> action);
    }
}
