// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// What one start of the server gives session establishment: the server
    /// internal data and the settings and services the server resolved before
    /// creating it. The server binds a new instance each time it creates its
    /// internal data and unbinds it when it releases them, so a request reads
    /// all of them from the same start.
    /// </summary>
    /// <param name="Server">The server internal data of this start.</param>
    /// <param name="CertificateManager">
    /// The certificate manager the server validates client certificates with and
    /// loads its own certificates from.
    /// </param>
    /// <param name="MaxMessageSize">The maximum message size of the server.</param>
    /// <param name="MinNonceLength">The minimum length of a client nonce.</param>
    internal sealed record SessionEstablishmentRuntime(
        IServerInternal Server,
        CertificateManager? CertificateManager,
        int MaxMessageSize,
        int MinNonceLength);
}
