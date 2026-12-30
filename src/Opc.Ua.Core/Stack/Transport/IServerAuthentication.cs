// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua
{
    /// <summary>
    /// A channel that cannot always use the certificate validator of its settings.
    /// </summary>
    /// <remarks>
    /// The WebSocket client of .NET Framework has no callback for the TLS certificate, and trusts
    /// what the operating system does. A Session checks the certificate of the server itself, but
    /// nothing else does for a client without one.
    /// </remarks>
    internal interface IServerAuthentication
    {
        /// <summary>
        /// Whether only a server that the certificate validator trusts can read the requests. Valid
        /// once the channel has its settings.
        /// </summary>
        bool AuthenticatesServer { get; }
    }
}
