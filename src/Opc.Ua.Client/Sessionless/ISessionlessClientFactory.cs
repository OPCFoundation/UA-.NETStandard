// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Connects clients that invoke Services without a Session (OPC 10000-4 §6.3).
    /// </summary>
    /// <remarks>
    /// <c>AddClient</c> registers the factory. Without dependency injection, use
    /// <see cref="SessionlessClientFactory"/>.
    /// </remarks>
    public interface ISessionlessClientFactory
    {
        /// <summary>
        /// Connects to an endpoint without creating a Session.
        /// </summary>
        /// <param name="endpoint">The endpoint. Its channel has to be encrypted. It is updated
        /// from the Server first if <see cref="ConfiguredEndpoint.UpdateBeforeConnect"/> is set.</param>
        /// <param name="options">How to invoke the Services; <c>null</c> for the defaults.</param>
        /// <param name="checkDomain">Whether to refuse a Server whose certificate does not have
        /// the host name of the endpoint. Keep it set to send access tokens.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The client. The caller disposes it.</returns>
        /// <exception cref="ServiceResultException">The Server could not be reached or is refused.
        /// The status is <see cref="StatusCodes.BadCertificateHostNameInvalid"/> if its certificate
        /// has another host name, and <see cref="StatusCodes.BadConfigurationError"/> if the
        /// endpoint is encrypted and no CertificateManager can authenticate the Server.</exception>
        Task<SessionlessClient> CreateAsync(
            ConfiguredEndpoint endpoint,
            SessionlessInvokeOptions? options = null,
            bool checkDomain = true,
            CancellationToken ct = default);
    }
}
