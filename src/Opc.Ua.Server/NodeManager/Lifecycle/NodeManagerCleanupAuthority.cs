// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Identifies the host adapters bound to a lifecycle before server startup.
    /// </summary>
    /// <param name="authorization">The trusted host authorization policy, when configured.</param>
    /// <param name="verifier">The trusted exact-resource cleanup verifier, when configured.</param>
    /// <param name="audit">The trusted host audit adapter, when configured.</param>
    internal sealed class NodeManagerCleanupAuthority(
        INodeManagerCleanupAuthorization? authorization,
        INodeManagerCleanupVerifier? verifier,
        INodeManagerCleanupAudit? audit)
    {
        /// <summary>
        /// Gets the trusted host authorization policy, if configured.
        /// </summary>
        internal INodeManagerCleanupAuthorization? Authorization { get; } = authorization;

        /// <summary>
        /// Gets the trusted cleanup verifier, if configured.
        /// </summary>
        internal INodeManagerCleanupVerifier? Verifier { get; } = verifier;

        /// <summary>
        /// Gets the trusted host audit adapter, if configured.
        /// </summary>
        internal INodeManagerCleanupAudit? Audit { get; } = audit;

        /// <summary>
        /// Checks that another binding refers to exactly the same host adapters.
        /// </summary>
        internal bool Matches(NodeManagerCleanupAuthority other)
        {
            return ReferenceEquals(Authorization, other.Authorization) &&
                ReferenceEquals(Verifier, other.Verifier) &&
                ReferenceEquals(Audit, other.Audit);
        }
    }
}
