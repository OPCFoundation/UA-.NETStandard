// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Reads managers of a server without failing outside the lifetime they are
    /// bound for.
    /// </summary>
    /// <remarks>
    /// <see cref="ServerInternalData"/> throws when one of its guarded managers is
    /// read before it is bound or after the server shut down. Code that may run in
    /// that window, such as a transport callback, a node manager that starts before
    /// the event manager exists, or a monitored item torn down with the server, uses
    /// these instead. A staging facade of a candidate node manager is read through
    /// to the server it forwards to. Any other server is read as it is.
    /// </remarks>
    internal static class ServerInternalBinding
    {
        /// <summary>
        /// The session manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ISessionManager? TryGetSessionManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundSessionManager : serving.SessionManager;
        }

        /// <summary>
        /// The resource manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ResourceManager? TryGetResourceManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundResourceManager : serving.ResourceManager;
        }

        /// <summary>
        /// The request manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static RequestManager? TryGetRequestManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundRequestManager : serving.RequestManager;
        }

        /// <summary>
        /// The subscription manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ISubscriptionManager? TryGetSubscriptionManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundSubscriptionManager : serving.SubscriptionManager;
        }

        /// <summary>
        /// The subscription store, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ISubscriptionStore? TryGetSubscriptionStore(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundSubscriptionStore : serving.SubscriptionStore;
        }

        /// <summary>
        /// The store for the UrisVersion, or <see langword="null"/> when the server has none.
        /// </summary>
        public static IUrisVersionStore? TryGetUrisVersionStore(this IServerInternal server)
        {
            return (Serving(server) as ServerInternalData)?.UrisVersionStore;
        }

        /// <summary>
        /// The least UrisVersion the server may start with, or 0.
        /// </summary>
        public static uint GetFirstUrisVersion(this IServerInternal server)
        {
            return (Serving(server) as ServerInternalData)?.FirstUrisVersion ?? 0;
        }

        /// <summary>
        /// The master node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IMasterNodeManager? TryGetNodeManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundNodeManager : serving.NodeManager;
        }

        /// <summary>
        /// The capabilities of the server's bound master node manager, or <see langword="null"/>.
        /// </summary>
        /// <remarks>
        /// The stack's master node manager registers its <see cref="IMasterNodeManagerServices"/> under its own
        /// identity when it is created, so they resolve without depending on the master's class. They are looked
        /// up for the server's bound <see cref="IServerInternal.NodeManager"/>, so other masters created for the
        /// same server never displace them. A server whose master is a
        /// custom <see cref="IMasterNodeManager"/> gets <see langword="null"/>, and callers fall back to the public
        /// <see cref="IMasterNodeManager"/> members: such a server has no managed-node reservation table, no
        /// root-notifier routing, no source-generation routing and no history continuation admission.
        /// </remarks>
        public static IMasterNodeManagerServices? TryGetMasterServices(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            if (serving is ServerInternalData data)
            {
                return data.BoundMasterServices;
            }
            return NodeManagerGenerationRegistry.ServicesOf(serving.NodeManager);
        }

        /// <summary>
        /// The server-wide NodeId reservation table and managed-node index, or <see langword="null"/>.
        /// </summary>
        public static IManagedNodeHost? TryGetManagedNodeHost(this IServerInternal server)
        {
            return server.TryGetMasterServices();
        }

        /// <summary>
        /// The Server object's root-notifier routing, or <see langword="null"/>.
        /// </summary>
        public static IRootNotifierHost? TryGetRootNotifierHost(this IServerInternal server)
        {
            return server.TryGetMasterServices();
        }

        /// <summary>
        /// The history continuation admission of the serving routing view, or <see langword="null"/>.
        /// </summary>
        public static IHistoryContinuationAdmission? TryGetHistoryContinuationAdmission(this IServerInternal server)
        {
            return server.TryGetMasterServices();
        }

        /// <summary>
        /// The source-generation routing of monitored items and events, or <see langword="null"/>.
        /// </summary>
        public static ISourceGenerationRouting? TryGetSourceGenerationRouting(this IServerInternal server)
        {
            return server.TryGetMasterServices();
        }

        /// <summary>
        /// The pooled Read path, or <see langword="null"/>.
        /// </summary>
        public static IPooledReadHost? TryGetPooledReadHost(this IServerInternal server)
        {
            return server.TryGetMasterServices();
        }

        /// <summary>
        /// The per-generation session activation callbacks, or <see langword="null"/>.
        /// </summary>
        public static ISessionActivationHost? TryGetSessionActivationHost(this IServerInternal server)
        {
            return server.TryGetMasterServices();
        }

        /// <summary>
        /// The node materialization query, or <see langword="null"/>.
        /// </summary>
        public static INodeMaterializationQuery? TryGetNodeMaterializationQuery(this IServerInternal server)
        {
            return server.TryGetMasterServices();
        }

        /// <summary>
        /// The server node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IServerNodeManager? TryGetServerNodeManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundServerNodeManager : serving.ServerNodeManager;
        }

        /// <summary>
        /// The server diagnostics service, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IServerDiagnostics? TryGetDiagnostics(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundDiagnostics : serving.Diagnostics;
        }

        /// <summary>
        /// The server capabilities registry, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IServerCapabilitiesRegistry? TryGetCapabilities(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundCapabilities : serving.Capabilities;
        }

        /// <summary>
        /// The aggregate manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static AggregateManager? TryGetAggregateManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundAggregateManager : serving.AggregateManager;
        }

        /// <summary>
        /// The event manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static EventManager? TryGetEventManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundEventManager : serving.EventManager;
        }

        /// <summary>
        /// The Server object, or <see langword="null"/> before it is created.
        /// </summary>
        public static ServerObjectState? TryGetServerObject(this IServerContext server)
        {
            IServerContext serving = server is IServerInternal inner ? Serving(inner) : server;
            return serving is ServerInternalData data ? data.BoundServerObject : serving.ServerObject;
        }

        /// <summary>
        /// The server a staging facade forwards to. Its own getters forward to the
        /// serving server's guarded getters, so the facade is read through instead.
        /// </summary>
        private static IServerInternal Serving(IServerInternal server)
        {
            while (server is ChangePreparer.StagingServer staging)
            {
                server = staging.ServingServer;
            }
            return server;
        }
    }
}
