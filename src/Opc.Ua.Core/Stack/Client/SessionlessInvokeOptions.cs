// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// How a <see cref="SessionlessClient"/> invokes Services (OPC 10000-4 §6.3).
    /// </summary>
    public sealed record SessionlessInvokeOptions
    {
        /// <summary>
        /// The locales for the response, the preferred one first. Empty to leave the choice to
        /// the Server.
        /// </summary>
        public ArrayOf<string> LocaleIds { get; init; } = [];

        /// <summary>
        /// Whether requests refer to a version of the Server's NamespaceArray and ServerArray
        /// instead of listing the URIs of the namespaces and servers (OPC 10000-4 §6.3.1).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The default lists the URIs in every request and response. A single call needs
        /// nothing else.
        /// </para>
        /// <para>
        /// Set this for a series of calls: the client reads the two arrays and their version
        /// before the first call, and leaves the URIs out of all requests and responses. It
        /// reads them again when the Server refuses the version because the arrays changed. The
        /// URIs are listed as well when the Server has no version.
        /// </para>
        /// </remarks>
        public bool UseUrisVersion { get; init; }
    }
}
