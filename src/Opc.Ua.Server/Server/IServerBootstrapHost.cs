// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Bindings;
using Opc.Ua.Identity;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// What <see cref="ServerBootstrapper"/> needs from the server it starts, stops and
    /// reloads: the state the startup creates and binds, the configuration the server
    /// was started with, and the protected (virtual) hooks of the server.
    /// </summary>
    /// <remarks>
    /// <see cref="StandardServer"/> implements this explicitly and forwards each hook to
    /// its protected (virtual) member of the same name, so derived servers keep
    /// overriding those and the bootstrapper calls the overrides.
    /// </remarks>
    internal interface IServerBootstrapHost
    {
        /// <summary>
        /// The server internals of the running server, or <c>null</c> while it is stopped.
        /// </summary>
        ServerInternalData? ServerInternal { get; set; }

        /// <summary>
        /// The dynamic host bound with the master node manager of <see cref="ServerInternal"/>.
        /// </summary>
        IDynamicNodeManagerHost? NodeManagerHost { get; set; }

        /// <summary>
        /// The configuration the server was started with.
        /// </summary>
        ApplicationConfiguration? Configuration { get; }

        /// <summary>
        /// The properties the server reports in its build info.
        /// </summary>
        ServerProperties? ServerProperties { get; }

        /// <summary>
        /// The message context of the server.
        /// </summary>
        IServiceMessageContext MessageContext { get; }

        /// <summary>
        /// The time provider of the server.
        /// </summary>
        TimeProvider TimeProvider { get; }

        /// <summary>
        /// The security policies the server supports.
        /// </summary>
        ISecurityPolicyRegistry? SecurityPolicyRegistry { get; }

        /// <summary>
        /// The certificate manager of the server.
        /// </summary>
        CertificateManager? CertificateManager { get; }

        /// <summary>
        /// The role permissions of a node in a namespace without default role permissions.
        /// </summary>
        ArrayOf<RolePermissionType> NamespaceDefaultRolePermissions { get; }

        /// <summary>
        /// The NodeId factory the node managers of the server mint NodeIds with.
        /// </summary>
        IRebasableNodeIdFactory? NodeIdFactory { get; }

        /// <summary>
        /// Whether the node managers refuse a NodeId they gave another browse path.
        /// </summary>
        bool? DetectNodeIdCollisions { get; }

        /// <summary>
        /// The user-token authenticators registered before the start.
        /// </summary>
        IReadOnlyList<IUserTokenAuthenticator> PreStartAuthenticators { get; }

        /// <summary>
        /// The identity augmenters registered before the start.
        /// </summary>
        IReadOnlyList<IIdentityAugmenter> PreStartIdentityAugmenters { get; }

        /// <summary>
        /// The historian providers registered before the start.
        /// </summary>
        IReadOnlyList<StandardServer.HistorianProviderRegistration> HistorianProviders { get; }

        /// <summary>
        /// The tasks that run when the server internals exist, before the address space.
        /// </summary>
        IReadOnlyList<Hosting.IServerPreStartupTask> PreStartupTasks { get; }

        /// <summary>
        /// The error of a failed startup, or <c>null</c>.
        /// </summary>
        ServiceResult ServerError { get; set; }

        /// <summary>
        /// The application description of the server.
        /// </summary>
        ApplicationDescription? ServerDescription { get; }

        /// <summary>
        /// The discovery URLs of the base addresses of the server.
        /// </summary>
        List<Uri?> GetBaseDiscoveryUrls();

        /// <summary>
        /// The transport listeners of the server.
        /// </summary>
        IReadOnlyList<ITransportListener> GetTransportListeners();

        /// <summary>
        /// The endpoints the server advertises.
        /// </summary>
        ArrayOf<EndpointDescription> GetEndpoints();

        /// <summary>
        /// The state the server enters once it is started.
        /// </summary>
        ServerState StartupServerState { get; }

        /// <summary>
        /// Signals the listener of a session channel that its session is still active.
        /// </summary>
        void OnSessionChannelKeepAlive(ISession session, SessionEventReason reason);

        /// <summary>
        /// Binds what this start created to session establishment.
        /// </summary>
        void BindSessionEstablishment(ServerInternalData serverInternal);

        /// <summary>
        /// Releases the runtime of session establishment once the server internals are released.
        /// </summary>
        void UnbindSessionEstablishment();

        /// <summary>
        /// Creates the master node manager.
        /// </summary>
        ValueTask<IMasterNodeManager> CreateMasterNodeManagerAsync(
            IServerInternal server,
            ApplicationConfiguration configuration,
            CancellationToken cancellationToken);

        /// <summary>
        /// Called after the node managers have been started.
        /// </summary>
        void OnNodeManagerStarted(IServerInternal server);

        /// <summary>
        /// Called after the node managers have been started, before connections are served.
        /// </summary>
        ValueTask OnNodeManagerStartedAsync(IServerInternal server, CancellationToken cancellationToken);

        /// <summary>
        /// Publishes the NamespaceMetadata Objects of the namespaces of the server.
        /// </summary>
        ValueTask PublishNamespaceMetadataAsync(IServerInternal server, CancellationToken cancellationToken);

        /// <summary>
        /// Updates the server state.
        /// </summary>
        ValueTask SetServerStateAsync(ServerState state, CancellationToken cancellationToken);

        /// <summary>
        /// Called after the server has been started.
        /// </summary>
        void OnServerStarted(IServerInternal server);

        /// <summary>
        /// Stops the server through its (virtual) stop.
        /// </summary>
        ValueTask StopAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Stops the server through the <see cref="ServerBase"/> implementation, the
        /// lifetime owner the startup hands to a dynamic node manager host.
        /// </summary>
        ValueTask StopBaseAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Stops admitting requests and drains the executing ones.
        /// </summary>
        ValueTask StopRequestQueueAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reloads the configuration after its file changed.
        /// </summary>
        Task OnConfigurationChangedAsync(ConfigurationWatcherEventArgs args, CancellationToken cancellationToken);

        /// <summary>
        /// Applies a reloaded configuration.
        /// </summary>
        ValueTask OnUpdateConfigurationAsync(ApplicationConfiguration configuration, CancellationToken cancellationToken);

        /// <summary>
        /// Fans an application certificate update out to the endpoints and listeners.
        /// </summary>
        void OnCertificateUpdate(CertificateUpdateEventArgs args);

        /// <summary>
        /// Releases the resources of <see cref="ServerBase"/>.
        /// </summary>
        void DisposeBaseResources();

        /// <summary>
        /// Detaches the resource isolation provider of the server.
        /// </summary>
        void ClearResourceIsolationProvider();

        /// <summary>
        /// Enters the server lock that serializes startup, shutdown, configuration
        /// updates and the service calls that read the server state.
        /// </summary>
        /// <param name="cancellationToken">Cancels waiting for the lock.</param>
        Task EnterServerLockAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Exits the server lock entered with <see cref="EnterServerLockAsync"/>.
        /// </summary>
        void ExitServerLock();

        /// <summary>
        /// Releases the server lock once the server is disposed.
        /// </summary>
        void DisposeServerLock();
    }
}
