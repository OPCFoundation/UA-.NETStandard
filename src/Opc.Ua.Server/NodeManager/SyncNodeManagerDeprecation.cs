// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// Messages and the diagnostic id of the <c>[Obsolete]</c> attributes that
    /// deprecate the synchronous node manager API in favour of the asynchronous seam
    /// (<see cref="IAsyncNodeManager"/>, <see cref="IAsyncNodeManagerFactory"/>,
    /// <see cref="AsyncCustomNodeManager"/>).
    /// </summary>
    /// <remarks>
    /// On .NET 5 and later the deprecation is reported as <c>UA0031</c> so that callers can
    /// suppress exactly this deprecation. On .NET Framework the attribute carries no diagnostic
    /// id and the compiler reports <c>CS0618</c>. Code that has to keep using the synchronous
    /// API therefore suppresses both: <c>#pragma warning disable CS0618, UA0031</c>.
    /// </remarks>
    internal static class SyncNodeManagerDeprecation
    {
        /// <summary>
        /// The diagnostic id reported for every member of the synchronous node manager API.
        /// </summary>
        public const string DiagnosticId = "UA0031";

        /// <summary>
        /// The help link for <see cref="DiagnosticId"/>.
        /// </summary>
        public const string UrlFormat =
            "https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/migrate/2.0.3/node-managers.md#ua0031";

        private const string kSee = " See docs/migrate/2.0.3/node-managers.md.";

        /// <summary>
        /// Message for <see cref="INodeManager"/>, <see cref="INodeManager2"/> and <see cref="INodeManager3"/>.
        /// </summary>
        public const string INodeManager =
            "The synchronous INodeManager interfaces are deprecated. Implement IAsyncNodeManager and the " +
            "per-service capability interfaces (IReadAsyncNodeManager, ...), or derive from AsyncCustomNodeManager." + kSee;
    }
}
