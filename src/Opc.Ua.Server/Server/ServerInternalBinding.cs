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
    /// that window, such as a transport callback or a monitored item torn down with
    /// the server, uses these instead. Any other <see cref="IServerInternal"/> is read
    /// as it is.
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
    }
}
