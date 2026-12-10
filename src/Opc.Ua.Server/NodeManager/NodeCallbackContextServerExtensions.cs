// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Server members of <see cref="NodeCallbackContext"/>.
    /// </summary>
    public static class NodeCallbackContextServerExtensions
    {
        extension(NodeCallbackContext context)
        {
            /// <summary>
            /// The server context of the operation, or <c>null</c> when the operation does
            /// not run in a server (a node used outside a node manager).
            /// </summary>
            public ServerSystemContext? ServerContext => context.SystemContext as ServerSystemContext;

            /// <summary>
            /// The server of the operation, or <c>null</c> when the operation does not run
            /// in a server.
            /// </summary>
            public IServerInternal? Server => (context.SystemContext as ServerSystemContext)?.Server;

            /// <summary>
            /// The operation context of the service call, or <c>null</c> for an internal
            /// operation.
            /// </summary>
            public OperationContext? RequestContext =>
                (context.SystemContext as ServerSystemContext)?.OperationContext;

            /// <summary>
            /// The session of the service call, or <c>null</c> for an operation without one.
            /// </summary>
            public ISession? Session =>
                (context.SystemContext as ServerSystemContext)?.OperationContext?.Session;
        }
    }
}
