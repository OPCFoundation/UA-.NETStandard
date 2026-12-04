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
        /// The master node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IMasterNodeManager? TryGetNodeManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundNodeManager : serving.NodeManager;
        }

        /// <summary>
        /// The diagnostics node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IDiagnosticsNodeManager? TryGetDiagnosticsNodeManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundDiagnosticsNodeManager : serving.DiagnosticsNodeManager;
        }

        /// <summary>
        /// The core node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ICoreNodeManager? TryGetCoreNodeManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundCoreNodeManager : serving.CoreNodeManager;
        }

        /// <summary>
        /// The configuration node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IConfigurationNodeManager? TryGetConfigurationNodeManager(this IServerInternal server)
        {
            IServerInternal serving = Serving(server);
            return serving is ServerInternalData data ? data.BoundConfigurationNodeManager : serving.ConfigurationNodeManager;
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
