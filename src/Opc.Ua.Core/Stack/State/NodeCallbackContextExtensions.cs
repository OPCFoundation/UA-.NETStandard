// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// Session members of <see cref="NodeCallbackContext"/>.
    /// </summary>
    public static class NodeCallbackContextExtensions
    {
        extension(NodeCallbackContext context)
        {
            /// <summary>
            /// The session of the operation, or <see cref="NodeId.Null"/> for an operation without one.
            /// </summary>
            public NodeId SessionId =>
                (context.SystemContext as ISessionSystemContext)?.SessionId ?? NodeId.Null;

            /// <summary>
            /// The identity of the user of the operation, or <c>null</c> when not available.
            /// </summary>
            public IUserIdentity? UserIdentity => (context.SystemContext as ISessionSystemContext)?.UserIdentity;
        }
    }
}
