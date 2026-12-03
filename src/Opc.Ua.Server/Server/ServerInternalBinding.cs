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
    /// these instead. Any other server is read as it is.
    /// </remarks>
    internal static class ServerInternalBinding
    {
        /// <summary>
        /// The session manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ISessionManager? TryGetSessionManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundSessionManager : server.SessionManager;
        }

        /// <summary>
        /// The resource manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ResourceManager? TryGetResourceManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundResourceManager : server.ResourceManager;
        }

        /// <summary>
        /// The request manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static RequestManager? TryGetRequestManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundRequestManager : server.RequestManager;
        }

        /// <summary>
        /// The subscription manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ISubscriptionManager? TryGetSubscriptionManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundSubscriptionManager : server.SubscriptionManager;
        }

        /// <summary>
        /// The subscription store, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ISubscriptionStore? TryGetSubscriptionStore(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundSubscriptionStore : server.SubscriptionStore;
        }

        /// <summary>
        /// The master node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IMasterNodeManager? TryGetNodeManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundNodeManager : server.NodeManager;
        }

        /// <summary>
        /// The diagnostics node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IDiagnosticsNodeManager? TryGetDiagnosticsNodeManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundDiagnosticsNodeManager : server.DiagnosticsNodeManager;
        }

        /// <summary>
        /// The core node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static ICoreNodeManager? TryGetCoreNodeManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundCoreNodeManager : server.CoreNodeManager;
        }

        /// <summary>
        /// The configuration node manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static IConfigurationNodeManager? TryGetConfigurationNodeManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundConfigurationNodeManager : server.ConfigurationNodeManager;
        }

        /// <summary>
        /// The aggregate manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static AggregateManager? TryGetAggregateManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundAggregateManager : server.AggregateManager;
        }

        /// <summary>
        /// The event manager, or <see langword="null"/> when it is not bound.
        /// </summary>
        public static EventManager? TryGetEventManager(this IServerInternal server)
        {
            return server is ServerInternalData data ? data.BoundEventManager : server.EventManager;
        }

        /// <summary>
        /// The Server object, or <see langword="null"/> before it is created.
        /// </summary>
        public static ServerObjectState? TryGetServerObject(this IServerContext server)
        {
            return server is ServerInternalData data ? data.BoundServerObject : server.ServerObject;
        }
    }
}
